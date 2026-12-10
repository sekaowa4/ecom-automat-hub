# 新版紫鸟 CLI 点击修复（实验源码备份）

此目录备份开发分支 `mercado-repricing/ziniao-webdriver`（基于本地提交 `7a0031e`）的点击适配修复，不替换主线工作台或发布包。合入时将两个文件应用到该开发分支对应路径。

财务工作台使用 `page exec` 调用元素 `.click()`。此修复对新版 Bridge 单击使用同一路径，保留店铺/标签绑定，拒绝禁用或 inert 元素；不自动重试保存，继续由既有业务流程回读。

验证：本地浏览器测试先复现单击未触发，修复后覆盖单击、禁用、aria-disabled、双击；57 项原价与 CDP 相关测试通过。尚未验收真实店铺保存，未修改真实价格。原版 0.6.47 保留。

浏览器测试：在此目录设置 `PLAYWRIGHT_MODULE` 为本机 Playwright 模块绝对路径后，运行 `node tests/browser/bridge-click-fixture.cjs`（需要 Windows Chrome）。
