# 美客多工作台-新版 0.01

以原版 0.6.47 源码为基线，沿用其界面、调价业务规则、SKU/商品身份核验、同店互斥、提交检查点及保存后回读。浏览器连接改为新版紫鸟 CLI：store open、page visit、page exec；批量编辑使用 DOM click/dblclick 与输入事件。

独立端口 5189，程序标识 MercadoRepricingNew；本机启动入口为「启动美客多工作台-新版.cmd」，发布目录为 dist/MercadoRepricing-0.01。数据保存在发布目录 data，原版程序和历史记录不变。新旧程序禁止同时操作同一店铺。

本机包包含原版看板配置、Cookie、工作簿和标签组件；公开源码快照不包含这些私有运行文件。紫鸟 CLI 授权沿用本机已有授权目录，不复制或公开密钥。

当前真实验证：通过新版工作台完成一条原价修改，第一轮执行即成功，保留单次保存及独立双回读。总耗时约 392 秒，保存约 24 秒；多次页面跳转与最终核验仍是主要耗时。仅代表单SKU流程验收，不代表跨店批量稳定性；经营数据和实测明细仅保存在本机 artifacts。

构建：npm --prefix web ci；npm --prefix web run build -- --configLoader runner；dotnet test tests/Repricing.Tests/Repricing.Tests.csproj；dotnet publish server/Repricing.Api.csproj -c Release -r win-x64 --self-contained true。