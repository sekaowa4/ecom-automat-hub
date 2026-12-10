using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Repricing.Move;
public sealed partial class UpSellerMove {
 sealed class DirectPriceJournal {
  public string Sku{get;set;}="";public string Target{get;set;}="";public string TargetId{get;set;}="";public string ItemId{get;set;}="";public string SourceId{get;set;}="";public string SourceShop{get;set;}="";
  public decimal SourcePrice{get;set;}public decimal Price{get;set;}public decimal BeforePrice{get;set;}public string MshopPrice{get;set;}="";public MoveDiscountSettings Settings{get;set;}=new();public bool Attempted{get;set;}public string Status{get;set;}="Planned";public string Error{get;set;}="";
 }
 async Task<MoveDiscountResult> SetDirectPrice(MoveQueueTask task,MoveDiscountSettings settings,Action<MoveUpdate> progress,CancellationToken ct){
  MoveDiscountPolicy.Validate(settings);if(task.Status!="Published"||task.ItemId==""||task.Source==null)throw new AppException("仅可为已核验发布的商品设置原价。",409);
  await gate.WaitAsync(ct);try{
   var directory=Path.Combine(Root,"direct-prices");Directory.CreateDirectory(directory);var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Target+"|"+task.Sku+"|"+task.ItemId)));var file=Path.Combine(directory,key+".json");var plan=File.Exists(file)?JsonSerializer.Deserialize<DirectPriceJournal>(File.ReadAllText(file))!:null;
   void Save(){File.WriteAllText(file+".tmp",JsonSerializer.Serialize(plan));File.Move(file+".tmp",file,true);}
   var rows=await Find(task.Sku,task.Target,"online",ct);var matches=rows.Where(r=>Text(r,"itemId")==task.ItemId).ToArray();if(matches.Length!=1)throw new AppException("新店铺原价目标未唯一匹配，请核对商品号。",409);var target=matches[0]!;
   if(Text(target,"currencyId")!="BRL"||Text(target,"productStatus")!="active")throw new AppException("目标非 BRL 在售商品，未修改原价。",409);
   if(Amount(target,"discountPrice")>0)throw new AppException("目标已存在活动折扣，未自动修改原价。",409);
   if(Text(target,"autoPriceAdjustmentStatus") is not "" and not "0")throw new AppException("目标启用了自动定价，未覆盖其价格规则。",409);
   if(plan==null){
    var source=await ExactOffer(task.Sku,task.Source.ShopId,task.Source.Id,null,ct);if(Text(source,"currencyId")!="BRL")throw new AppException("来源币种不匹配，未修改原价。",409);var sourcePrice=Amount(source,"discountPrice");if(sourcePrice<=0)return new("Skipped","来源没有折扣价，原价保持不变。",Mode:"DirectPrice");
    var sourceEnd=Day(source,"promotionFinishDate");if(sourceEnd!=""&&DateOnly.TryParse(sourceEnd,CultureInfo.InvariantCulture,DateTimeStyles.None,out var end)&&end<MoveDiscountPolicy.Window(DateTimeOffset.UtcNow).Start)return new("Skipped","来源折扣已到期，原价保持不变。",sourcePrice,Mode:"DirectPrice");
    plan=new(){Sku=task.Sku,Target=task.Target,TargetId=Text(target,"idStr"),ItemId=task.ItemId,SourceId=task.Source.Id,SourceShop=task.Source.ShopId,SourcePrice=sourcePrice,Price=MoveDiscountPolicy.CalculateDirect(sourcePrice,settings),BeforePrice=Amount(target,"price"),MshopPrice=Text(target,"mshopPrice"),Settings=settings};Save();
   }
   if(plan.Sku!=task.Sku||plan.Target!=task.Target||plan.ItemId!=task.ItemId||plan.SourceId!=task.Source.Id||plan.SourceShop!=task.Source.ShopId||plan.Settings!=settings||Text(target,"idStr")!=plan.TargetId)throw new AppException("已有原价计划身份或参数不同，未覆盖原计划。",409);
   MoveDiscountResult Result(string status,string message)=>new(status,message,plan.SourcePrice,plan.Price,Mode:"DirectPrice");
   bool Matches(JsonNode row)=>Amount(row,"price")==plan.Price&&Amount(row,"discountPrice")==0&&Text(row,"mshopPrice")==plan.MshopPrice;
   if(Matches(target)){plan.Status="Applied";plan.Error="";Save();return Result("Applied","新店铺原价已核验，不创建折扣活动，也无活动有效期。");}
   if(plan.Attempted){progress(new("原价上次已提交，本次仅回查"));for(int n=0;n<3;n++){target=await ExactOffer(task.Sku,task.Target,plan.TargetId,task.ItemId,ct);if(Matches(target)){plan.Status="Applied";plan.Error="";Save();return Result("Applied","新店铺原价回查成功，无重复提交。");}if(n<2)await Task.Delay(1000,ct);}return Result("NeedsReview","原价提交结果尚未确认，未重复提交，请核对当前商品价格。");}
   if(Amount(target,"price")!=plan.BeforePrice||Text(target,"mshopPrice")!=plan.MshopPrice)throw new AppException("目标价格已变化，停止自动设置原价，请先核对。",409);
   if(task.ShouldPause)throw new MovePauseRequested();plan.Attempted=true;plan.Status="Submitting";Save();progress(new($"新店铺直接设置原价：来源 R${plan.SourcePrice:0.00} → R${plan.Price:0.00}"));
   try{await Call("/api/mercado/product/edit-online-price",new{type=0,idList=new[]{plan.TargetId},value=plan.Price},ct:ct);}catch(Exception e)when(e is not OperationCanceledException){plan.Error=e is AppException?e.Message:"原价提交响应中断";Save();progress(new("原价提交返回异常，先回查实际价格"));}
   for(int n=0;n<6;n++){target=await ExactOffer(task.Sku,task.Target,plan.TargetId,task.ItemId,ct);if(Matches(target)){plan.Status="Applied";plan.Error="";Save();return Result("Applied","新店铺原价已核验，不创建折扣活动，也无活动有效期。");}if(n<5)await Task.Delay(1000,ct);}
   plan.Status="NeedsReview";Save();return Result("NeedsReview","原价提交结果未确认，未重复发布商品。"+(plan.Error!=""?" "+plan.Error:""));
  }finally{gate.Release();}
 }
}
