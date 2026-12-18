import unittest
import sys
from pathlib import Path
from types import ModuleType, SimpleNamespace
from unittest.mock import MagicMock, patch

from shop_auth_codes.collector import (
    CollectionError,
    StoreAccessDenied,
    StoreNeedsVerification,
    ZiniaoAgentCollector,
    extract_code_from_text,
)
from shop_auth_codes.config import StoreSettings
from shop_auth_codes.core import StoreCode


class CollectorTests(unittest.TestCase):
    def collect_from_mock_page(self, collector, page):
        browser = MagicMock()
        browser.contexts = [SimpleNamespace(pages=[page])]
        playwright = MagicMock()
        playwright.chromium.connect_over_cdp.return_value = browser
        with patch("playwright.sync_api.sync_playwright") as factory:
            factory.return_value.__enter__.return_value = playwright
            return collector._collect_from_page(9515)

    def test_only_forbidden_settings_use_post_sales(self):
        for initial_status, code_error in ((403, None), (200, StoreAccessDenied("HTTP 403")), (200, None)):
            with self.subTest(initial_status=initial_status, code_error=code_error):
                collector = ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")
                page = MagicMock()
                page.url = "https://vendedores.mercadolivre.com.br/preferencias-de-venda"
                page.goto.return_value.status = initial_status
                with (
                    patch.object(collector, "_read_authorization_code", return_value="A1B2C3D4", side_effect=code_error),
                    patch.object(collector, "_read_post_sales_code", return_value="E5F6G7H8", create=True) as fallback,
                ):
                    result = self.collect_from_mock_page(collector, page)
                if initial_status == 403 or code_error:
                    self.assertEqual("E5F6G7H8", result)
                    fallback.assert_called_once_with(page)
                else:
                    self.assertEqual("A1B2C3D4", result)
                    fallback.assert_not_called()

    def test_post_sales_reads_only_one_valid_return_code(self):
        collector = ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")
        for code, count in (("A1B2C3D4", 1), ("bad", 1), ("A1B2C3D4", 2)):
            with self.subTest(code=code, count=count):
                page = MagicMock()
                page.url = "https://vendedores.mercadolivre.com.br/post-purchase/post-sales"
                page.goto.return_value.status = 200
                field = page.locator.return_value
                field.count.return_value = count
                field.first.inner_text.return_value = code
                if count == 1 and code == "A1B2C3D4":
                    self.assertEqual(code, collector._read_post_sales_code(page))
                    self.assertIn("return-code-text-", page.locator.call_args.args[0])
                else:
                    with self.assertRaises(CollectionError):
                        collector._read_post_sales_code(page)

    def test_post_sales_still_rejects_forbidden_and_login(self):
        collector = ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")
        for status, url, error in (
            (403, "https://www.mercadolivre.com.br/post-purchase/post-sales", StoreAccessDenied),
            (200, "https://www.mercadolivre.com.br/login/challenges", StoreNeedsVerification),
            (500, "https://vendedores.mercadolivre.com.br/post-purchase/post-sales", CollectionError),
        ):
            with self.subTest(status=status, url=url):
                page = MagicMock()
                page.url = url
                page.goto.return_value.status = status
                with self.assertRaises(error):
                    collector._read_post_sales_code(page)
                page.locator.assert_not_called()

    def authorization_page(self, *, new_page=False, status=200, code="A1B2C3D4", guide=False):
        page = MagicMock()
        page.url = "https://vendedores.mercadolivre.com.br/preferencias-de-venda/codigo-de-autorizacao/contas-vinculadas"
        fields = MagicMock()
        fields.count.side_effect = [0, 1]
        fields.first.inner_text.return_value = code
        old_button = MagicMock()
        new_entry = MagicMock()
        new_entry.is_visible.return_value = new_page
        old_button.or_.return_value = old_button
        old_button.count.return_value = 1
        tutorial = MagicMock()
        tutorial.count.return_value = int(guide)
        page.locator.side_effect = lambda selector: (
            fields if "handshake-authorization-code-token" in selector
            else new_entry if "sc-settings-row__wrapper-content" in selector
            else tutorial if "coach-marks" in selector else old_button
        )
        page.get_by_role.return_value = old_button
        page.expect_navigation.return_value.__enter__.return_value.value.status = status
        return page, fields, old_button, new_entry, tutorial

    def test_reads_new_authorization_page(self):
        page, fields, old_button, new_entry, _ = self.authorization_page(new_page=True)
        self.assertEqual("A1B2C3D4", ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")._read_authorization_code(page))
        new_entry.click.assert_called_once()
        old_button.click.assert_not_called()

    def test_keeps_legacy_page_and_dismisses_onboarding(self):
        page, _, old_button, new_entry, tutorial = self.authorization_page(guide=True)
        self.assertEqual("A1B2C3D4", ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")._read_authorization_code(page))
        tutorial.click.assert_called_once()
        old_button.click.assert_called_once()
        new_entry.click.assert_not_called()

    def test_new_page_forbidden_requires_same_store_account_fallback(self):
        page, fields, _, _, _ = self.authorization_page(new_page=True, status=403)
        with self.assertRaisesRegex(StoreAccessDenied, "403"):
            ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")._read_authorization_code(page)
        fields.first.inner_text.assert_not_called()

    def test_rejects_invalid_or_ambiguous_displayed_codes(self):
        for code, count in (("invalid", 1), ("A1B2C3D4", 2)):
            with self.subTest(code=code, count=count):
                page, fields, _, _, _ = self.authorization_page(code=code)
                fields.count.side_effect = [count, count]
                with self.assertRaises(CollectionError):
                    ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")._read_authorization_code(page)

    def test_extracts_one_authorization_code_from_page_text(self):
        text = "Código de autorização\nA1B2C3D4\nObter código"
        self.assertEqual(
            extract_code_from_text(text, r"^[A-Z0-9]{8}$"),
            "A1B2C3D4",
        )

    def test_rejects_ambiguous_page_text(self):
        with self.assertRaises(ValueError):
            extract_code_from_text(
                "Código\nA1B2C3D4\nE5F6G7H8",
                r"^[A-Z0-9]{8}$",
            )

    def test_marks_mercado_libre_login_challenge_as_verification(self):
        challenge_url = "https://www.mercadolivre.com.br/login/challenges?platform_id=ml"

        class Page:
            url = ""

            def goto(self, *args, **kwargs):
                self.url = challenge_url

        page = Page()
        browser = SimpleNamespace(
            contexts=[SimpleNamespace(pages=[page])],
            close=lambda: None,
        )
        chromium = SimpleNamespace(connect_over_cdp=lambda _, **kwargs: browser)

        class Playwright:
            def __enter__(self):
                self.chromium = chromium
                return self

            def __exit__(self, *args):
                return False

        playwright_module = ModuleType("playwright")
        sync_api_module = ModuleType("playwright.sync_api")
        sync_api_module.sync_playwright = Playwright
        playwright_module.sync_api = sync_api_module

        with patch.dict(sys.modules, {
            "playwright": playwright_module,
            "playwright.sync_api": sync_api_module,
        }):
            collector = ZiniaoAgentCollector((), r"^[A-Z0-9]{8}$")
            with self.assertRaisesRegex(CollectionError, "requires verification"):
                collector._collect_from_page(9515)

    def test_selects_each_child_account_before_its_same_store_main_account(self):
        expected = {
            "ECO AVENTURA LTDA": ["Eco Aventura 店铺1-子账号", "Eco Aventura 店铺1"],
            "SANY INTERNACIONAL": ["Sany店铺2-子账号", "Sany 店铺2"],
            "SMARTECH VARIEDADES LTDA": ["Smartech 店铺3-子账号", "Smartech 店铺3"],
            "APOLOTECH VARIEDADES LTDA": ["Apolotech 店铺6-子账号", "Apolotech 店铺6"],
            "Planetechnology": ["Planetechnology 店铺7-子账号", "Planetechnology 店铺7"],
            "Mastertrade": ["Mastertrade 店铺8-子账号", "Mastertrade 店铺8"],
        }
        browser_list = [
            {
                "storeName": name,
                "storeId": f"store-{index}",
                "ip": "127.0.0.1",
                "platformName": "Mercado Livre",
            }
            for index, name in enumerate(
                [name for pair in expected.values() for name in pair], start=1
            )
        ]
        stores = tuple(
            StoreSettings(name, "", Path("."), "https://www.mercadolivre.com.br/")
            for name in expected
        )
        collector = ZiniaoAgentCollector(stores, r"^[A-Z0-9]{8}$")

        with (
            patch("shop_auth_codes.collector.ZINIAO_CLI", Path(__file__)),
            patch.object(collector, "_cli", return_value={"items": browser_list}),
        ):
            selected = collector._selected_stores()

        actual = {
            store_name: [
                item["storeName"]
                for item in (items if isinstance(items, (list, tuple)) else [items])
            ]
            for store_name, items in selected.items()
        }
        self.assertEqual(expected, actual)

    def test_retries_main_only_after_child_login_verification(self):
        store = StoreSettings(
            "SMARTECH VARIEDADES LTDA",
            "",
            Path("."),
            "https://www.mercadolivre.com.br/",
        )
        accounts = [
            {
                "storeName": "Smartech 店铺3-子账号",
                "storeId": "child-id",
                "ip": "127.0.0.1",
                "platformName": "Mercado Livre",
            },
            {
                "storeName": "Smartech 店铺3",
                "storeId": "main-id",
                "ip": "127.0.0.1",
                "platformName": "Mercado Livre",
            },
        ]

        def collect_with(outcomes):
            collector = ZiniaoAgentCollector((store,), r"^[A-Z0-9]{8}$")
            events = []

            def fake_cli(*args):
                if args[1] in {"start", "close"}:
                    events.append((args[1], args[3]))
                return {}

            with (
                patch.object(collector, "_selected_stores", return_value={store.name: accounts}),
                patch.object(collector, "_cli", side_effect=fake_cli),
                patch.object(collector, "_find_debug_port", side_effect=lambda store_id: 9515),
                patch.object(collector, "_collect_from_page", side_effect=outcomes),
            ):
                try:
                    return collector.collect(), events
                except CollectionError as exc:
                    return exc, events

        result, events = collect_with([
            StoreNeedsVerification("login challenge"),
            "A1B2C3D4",
        ])
        self.assertEqual([StoreCode(store.name, "A1B2C3D4")], result)
        self.assertEqual(
            [("start", "child-id"), ("close", "child-id"), ("start", "main-id"), ("close", "main-id")],
            events,
        )

        result, events = collect_with([StoreAccessDenied("HTTP 403"), "A1B2C3D4"])
        self.assertEqual([StoreCode(store.name, "A1B2C3D4")], result)
        self.assertEqual([("start", "child-id"), ("close", "child-id"), ("start", "main-id"), ("close", "main-id")], events)

        for error in ("net::ERR_PROXY_CONNECTION_FAILED", "net::ERR_TUNNEL_CONNECTION_FAILED",
                      "Open flow check failed (backend store/launch data): 网络异常，请稍后重试"):
            result, events = collect_with([CollectionError(error), "A1B2C3D4"])
            self.assertEqual([StoreCode(store.name, "A1B2C3D4")], result)
            self.assertEqual([("start", "child-id"), ("close", "child-id"),
                              ("start", "main-id"), ("close", "main-id")], events)
            with patch("shop_auth_codes.collector.time.sleep") as sleep:
                result, events = collect_with([CollectionError(error), CollectionError(error), "A1B2C3D4"])
            self.assertEqual([StoreCode(store.name, "A1B2C3D4")], result)
            sleep.assert_called_once_with(5)

        result, events = collect_with([CollectionError("page structure changed")])
        self.assertIsInstance(result, CollectionError)
        self.assertEqual([("start", "child-id"), ("close", "child-id")], events)

if __name__ == "__main__":
    unittest.main()
