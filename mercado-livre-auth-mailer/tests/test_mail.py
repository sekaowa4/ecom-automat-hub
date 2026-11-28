import unittest
from unittest.mock import patch

from shop_auth_codes.core import StoreCode
from shop_auth_codes.mail import MailClient, MailSettings, compose_message


class MailTests(unittest.TestCase):
    def test_composes_plain_text_message_with_expected_headers(self):
        settings = MailSettings(
            sender="sender@example.com",
            recipients=["receiver@example.com"],
            subject="Authorization codes",
            template="template.txt",
            imap_host="imap.example.com",
            smtp_host="smtp.example.com",
        )
        message = compose_message(
            settings,
            "2026/9/14",
            [StoreCode("ECO AVENTURA LTDA", "A1B2C3D4")],
            "{{date}}\n{{store_lines}}\n",
            "<stable-message@example.com>",
        )

        self.assertEqual(message["From"], "sender@example.com")
        self.assertEqual(message["To"], "receiver@example.com")
        self.assertEqual(message["Subject"], "Authorization codes")
        self.assertEqual(message["Message-ID"], "<stable-message@example.com>")
        self.assertEqual(
            message.get_content(),
            "2026/9/14\nECO AVENTURA LTDA: A1B2C3D4\n",
        )

    def test_retries_connection_timeout_before_submitting_message(self):
        from unittest.mock import MagicMock
        settings = MailSettings("sender@example.com", ["receiver@example.com"],
                                "Codes", "template.txt", "imap.example.com", "smtp.example.com")
        smtp = MagicMock()
        client = MailClient(settings, "secret")
        with patch("shop_auth_codes.mail.smtplib.SMTP_SSL",
                   side_effect=[TimeoutError("connection timeout"), smtp]) as connect, \
             patch("shop_auth_codes.mail.time.sleep") as sleep, \
             patch.object(client, "_is_in_sent", return_value=True):
            result = client.send_and_verify(None, "<test@example.com>")
        self.assertEqual(connect.call_count, 2)
        sleep.assert_called_once_with(5)
        smtp.send_message.assert_called_once_with(None)
        self.assertEqual(result.status, "sent_verified")

    def test_retries_submission_disconnect_with_same_message(self):
        from unittest.mock import MagicMock
        settings = MailSettings("s@example.com", ["r@example.com"], "Codes",
                                "template.txt", "imap.example.com", "smtp.example.com")
        first, second = MagicMock(), MagicMock()
        import smtplib
        first.send_message.side_effect = smtplib.SMTPServerDisconnected("closed")
        client = MailClient(settings, "secret")
        with patch("shop_auth_codes.mail.smtplib.SMTP_SSL", side_effect=[first, second]), \
             patch("shop_auth_codes.mail.time.sleep"), \
             patch.object(client, "_is_in_sent", side_effect=[False, True]):
            result = client.send_and_verify(None, "<same@example.com>")
        first.send_message.assert_called_once_with(None)
        second.send_message.assert_called_once_with(None)
        self.assertEqual(result.status, "sent_verified")

    def test_reports_smtp_acceptance_when_imap_verification_is_unavailable(self):
        settings = MailSettings(
            sender="sender@example.com",
            recipients=["receiver@example.com"],
            subject="Authorization codes",
            template="template.txt",
            imap_host="imap.example.com",
            smtp_host="smtp.example.com",
        )
        message = compose_message(
            settings,
            "2026/9/14",
            [StoreCode("ECO AVENTURA LTDA", "A1B2C3D4")],
            "{{date}}\n{{store_lines}}\n",
            "<stable-message@example.com>",
        )

        class FakeSMTP:
            def __init__(self, *args, **kwargs):
                pass

            def login(self, *args):
                pass

            def send_message(self, message):
                return {}

            def close(self):
                pass

        class FakeIMAP:
            def __init__(self, *args, **kwargs):
                pass

            def login(self, *args):
                pass

            def select(self, *args, **kwargs):
                return "NO", []

            def logout(self):
                pass

        with patch("shop_auth_codes.mail.smtplib.SMTP_SSL", FakeSMTP), patch(
            "shop_auth_codes.mail.imaplib.IMAP4_SSL", FakeIMAP
        ):
            result = MailClient(settings, "secret").send_and_verify(
                message,
                "<stable-message@example.com>",
            )

        self.assertEqual(result.status, "sent_accepted_unverified")


if __name__ == "__main__":
    unittest.main()
