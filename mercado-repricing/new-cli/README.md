# 美客多工作台-新版 0.05

以原版 0.6.47 源码为基线，沿用其界面、调价业务规则、SKU/商品身份核验、同店互斥、提交检查点及保存后回读。浏览器连接改为新版紫鸟 CLI：store open、page visit、page exec；批量编辑使用 DOM click/dblclick 与输入事件。

独立端口 5189，程序标识 MercadoRepricingNew；本机启动入口为「启动美客多工作台-新版.cmd」，发布目录为 dist/MercadoRepricing-0.05。数据保存在发布目录 data，原版程序和历史记录不变。新旧程序禁止同时操作同一店铺。

本机包包含原版看板配置、Cookie、工作簿和标签组件；公开源码快照不包含这些私有运行文件。紫鸟 CLI 授权沿用本机已有授权目录，不复制或公开密钥。

0.03 修复：保存按钮禁用不再作为完成依据。捕获本次保存批次编号，等待同一批次 DONE 且仅一个商品成功；提交检查点保留批次，恢复时先等待，禁止重复提交。保存后从商品管理新建两次编辑会话回读，拒绝复用旧批次快照。页面执行同时返回页面身份，减少重复读取。

构建：npm --prefix web ci；npm --prefix web run build -- --configLoader runner；dotnet test tests/Repricing.Tests/Repricing.Tests.csproj；dotnet publish server/Repricing.Api.csproj -c Release -r win-x64 --self-contained true。

历史：0.02 复用旧编辑会话的核验方式可能读到快照，已由0.03替换。真实操作记录和耗时保存在本机 artifacts，不包含在公开源码中。

0.05：明确标注“仅改原价”且有精确商品ID的任务，使用 UpSeller 完成原价修改。先同步核对店铺、SKU、商品ID、币种和状态，再持久记录提交检查点，只提交一次；保存后须完成两次独立同步并回读目标原价。同步失败或返回旧价格不算成功，恢复时只回读，不重复提交。已有折扣、自动定价、共享变体、组合及审核商品保留待核对；其余活动流程沿用原规则。按店铺编号唯一映射 UpSeller，再以精确商品ID和SKU确认。

批发价按平台现有折扣规则随原价自动计算：回读保留档位、数量门槛、折扣百分比和币种，并核对计算后的金额；请求不包含批发价或其他促销修改。

0.05 恢复旧版分流：按店铺和 SKU 定位并确定商品 ID 后，符合单独改原价条件的商品走 UpSeller 保存与两次同步回读。