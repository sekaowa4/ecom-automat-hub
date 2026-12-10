using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Repricing.Move;

public record MoveDiscountSettings(bool Preferential=false,string Mode="None",decimal Value=0,bool DirectPrice=false);
public record MoveDiscountResult(string Status,string Message,decimal? SourcePrice=null,decimal? DealPrice=null,string StartDate="",string EndDate="",string Mode="Promotion");
public static class MoveDiscountPolicy {
 public static void Validate(MoveDiscountSettings settings){if(!settings.Preferential)return;if(settings.Mode=="Subtract"&&settings.Value>0)return;if(settings.Mode=="Percent"&&settings.Value>0&&settings.Value<=100)return;throw new AppException("请输入有效优惠：减固定金额须大于0，乘百分比须大于0且不超过100。",400);}
 public static decimal Calculate(decimal sourcePrice,decimal listPrice,MoveDiscountSettings settings){Validate(settings);if(sourcePrice<=0||listPrice<=0)throw new AppException("来源折扣价或目标标价无效。",409);var price=!settings.Preferential?sourcePrice:settings.Mode=="Subtract"?sourcePrice-settings.Value:sourcePrice*settings.Value/100m;price=decimal.Round(price,2,MidpointRounding.AwayFromZero);if(price<=0||price>=listPrice)throw new AppException("优惠结果须大于0且低于目标标价。",409);var discount=(1-price/listPrice)*100;if(discount<5||discount>=80)throw new AppException("计算后的折扣不符合 UpSeller 的5%至不足80%范围，未自动修改价格。",409);return price;}
 public static decimal CalculateDirect(decimal sourcePrice,MoveDiscountSettings settings){Validate(settings);if(sourcePrice<=0)throw new AppException("来源折扣价无效，未修改原价。",409);var price=!settings.Preferential?sourcePrice:settings.Mode=="Subtract"?sourcePrice-settings.Value:sourcePrice*settings.Value/100m;price=decimal.Round(price,2,MidpointRounding.AwayFromZero);if(price<=0)throw new AppException("新店铺原价须大于0。",409);return price;}
 public static (DateOnly Start,DateOnly End) Window(DateTimeOffset now){var start=DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(now,"Asia/Shanghai").DateTime);return(start,start.AddDays(13));}
}
public sealed partial class UpSellerMove {
 sealed class DiscountJournal {
  public string Sku{get;set;}="";public string Target{get;set;}="";public string TargetId{get;set;}="";public string ItemId{get;set;}="";public string SourceId{get;set;}="";public string SourceShop{get;set;}="";
  public decimal SourcePrice{get;set;}public decimal DealPrice{get;set;}public decimal ListPrice{get;set;}public string StartDate{get;set;}="";public string EndDate{get;set;}="";
  public MoveDiscountSettings Settings{get;set;}=new();public bool Attempted{get;set;}public string Status{get;set;}="Planned";public string Error{get;set;}="";
 }
 static decimal Amount(JsonNode node,string key)=>decimal.TryParse(Text(node,key),NumberStyles.Number,CultureInfo.InvariantCulture,out var value)?value:0;
 static string Day(JsonNode node,string key){var value=Text(node,key);return value.Length>=10?value[..10]:value;}
 static bool SameDiscount(JsonNode row,DiscountJournal plan)=>(Amount(row,"originalPrice")>0?Amount(row,"originalPrice"):Amount(row,"price"))==plan.ListPrice&&Amount(row,"discountPrice")==plan.DealPrice&&Day(row,"promotionStartDate")==plan.StartDate&&Day(row,"promotionFinishDate")==plan.EndDate;
 async Task<JsonNode> ExactOffer(string sku,string shop,string offerId,string? itemId,CancellationToken ct){var rows=await Find(sku,shop,"online",ct);var matches=rows.Where(r=>Text(r,"idStr")==offerId&&Text(r,"shopId")==shop&&(itemId==null||Text(r,"itemId")==itemId)).ToArray();if(matches.Length!=1)throw new AppException("折扣商品身份未唯一匹配，请核对店铺、SKU及商品号。",409);return matches[0]!;}
 public async Task<MoveDiscountResult> ApplyDiscount(MoveQueueTask task,MoveDiscountSettings settings,Action<MoveUpdate> progress,CancellationToken ct){
  if(settings.DirectPrice)return await SetDirectPrice(task,settings,progress,ct);
  MoveDiscountPolicy.Validate(settings);if(task.Status!="Published"||task.ItemId==""||task.Source==null)throw new AppException("仅可为已核验发布成功的商品添加折扣。",409);
  await gate.WaitAsync(ct);try{
   var directory=Path.Combine(Root,"discounts");Directory.CreateDirectory(directory);var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Target+"|"+task.Sku+"|"+task.ItemId)));var file=Path.Combine(directory,key+".json");
   var plan=File.Exists(file)?JsonSerializer.Deserialize<DiscountJournal>(File.ReadAllText(file))!:null;
   void Save(){File.WriteAllText(file+".tmp",JsonSerializer.Serialize(plan));File.Move(file+".tmp",file,true);}
   if(plan!=null&&(plan.Settings!=settings||plan.Sku!=task.Sku||plan.Target!=task.Target||plan.ItemId!=task.ItemId||plan.SourceShop!=task.Source.ShopId))throw new AppException("已有不同折扣计划，未覆盖原折扣，请先核对。",409);
   // Locate the exact published offer by platform item ID; never use the first Family child.
   var state=ReadState(task.JournalSku??task.Sku,task.Target);var expected=state["expected"]??throw new AppException("缺少原草稿身份记录。",409);
   var offerIds=expected["userProductList"]!.AsArray().Where(c=>Text(c,"itemSku")==task.Sku).SelectMany(c=>c!["itemList"]!.AsArray()).Select(i=>Text(i,"idStr")).ToArray();
   var targetRows=await Find(task.Sku,task.Target,"online",ct);var targetMatches=targetRows.Where(r=>Text(r,"itemId")==task.ItemId&&offerIds.Contains(Text(r,"idStr"))).ToArray();if(targetMatches.Length!=1)throw new AppException("折扣目标与已发布销售方案不一致。",409);var target=targetMatches[0]!;
   if(Text(target,"currencyId")!="BRL"||Text(target,"productStatus")!="active")throw new AppException("目标非 BRL 在售商品，未添加折扣。",409);
   if(plan==null){
    progress(new("正在读取来源店铺折扣价"));var source=await ExactOffer(task.Sku,task.Source.ShopId,task.Source.Id,null,ct);if(Text(source,"currencyId")!="BRL")throw new AppException("来源币种不匹配，未添加折扣。",409);
    var sourcePrice=Amount(source,"discountPrice");if(sourcePrice<=0)return new("Skipped","来源没有折扣价，已跳过，未使用标价代替。",null,null);
    var sourceEnd=Day(source,"promotionFinishDate");var window=MoveDiscountPolicy.Window(DateTimeOffset.UtcNow);if(sourceEnd!=""&&DateOnly.TryParse(sourceEnd,CultureInfo.InvariantCulture,DateTimeStyles.None,out var end)&&end<window.Start)return new("Skipped","来源折扣已到期，未复制过期价格。",sourcePrice);
    var listPrice=Amount(target,"originalPrice");if(listPrice<=0)listPrice=Amount(target,"price");var price=MoveDiscountPolicy.Calculate(sourcePrice,listPrice,settings);
    plan=new(){Sku=task.Sku,Target=task.Target,TargetId=Text(target,"idStr"),ItemId=task.ItemId,SourceId=task.Source.Id,SourceShop=task.Source.ShopId,SourcePrice=sourcePrice,DealPrice=price,ListPrice=listPrice,Settings=settings,StartDate=window.Start.ToString("yyyy-MM-dd"),EndDate=window.End.ToString("yyyy-MM-dd")};Save();
   }
   MoveDiscountResult Result(string status,string message)=>new(status,message,plan.SourcePrice,plan.DealPrice,plan.StartDate,plan.EndDate);
   if(SameDiscount(target,plan)){plan.Status="Applied";plan.Error="";Save();return Result("Applied","折扣价及未来14天有效期已核验。");}
   if(plan.Attempted){progress(new("上次折扣已提交，本次仅回查"));for(int n=0;n<3;n++){target=await ExactOffer(task.Sku,task.Target,plan.TargetId,task.ItemId,ct);if(SameDiscount(target,plan)){plan.Status="Applied";plan.Error="";Save();return Result("Applied","已回查确认折扣，无重复提交。");}if(n<2)await Task.Delay(1000,ct);}return Result("NeedsReview","上次折扣结果未确认，本次未重复提交；请核对 UpSeller 折扣记录。");}
   if(Amount(target,"discountPrice")>0)throw new AppException("目标已有不同折扣，未自动覆盖现有促销。",409);
   if(DateOnly.ParseExact(plan.EndDate,"yyyy-MM-dd",CultureInfo.InvariantCulture)<MoveDiscountPolicy.Window(DateTimeOffset.UtcNow).Start)throw new AppException("原折扣计划已过期，未自动延长。",409);
   if(task.ShouldPause)throw new MovePauseRequested();
   plan.Attempted=true;plan.Status="Submitting";Save();progress(new($"发布已核验，设置折扣 R$ {plan.DealPrice:0.00} · {plan.StartDate} 至 {plan.EndDate}"));
   try{await Call("/api/mercado/product/create-promotion",new Dictionary<string,string>{{"id",plan.TargetId},{"dealPrice",plan.DealPrice.ToString("0.00",CultureInfo.InvariantCulture)},{"promotionStartDate",plan.StartDate},{"promotionFinishDate",plan.EndDate}},true,ct);}catch(Exception e)when(e is not OperationCanceledException){plan.Error=e is AppException?e.Message:"折扣响应中断";Save();progress(new("折扣提交返回异常，正在回查实际结果"));}
   for(int n=0;n<6;n++){target=await ExactOffer(task.Sku,task.Target,plan.TargetId,task.ItemId,ct);if(SameDiscount(target,plan)){plan.Status="Applied";plan.Error="";Save();return Result("Applied","折扣价及未来14天有效期已核验。");}if(n<5)await Task.Delay(1000,ct);}
   plan.Status="NeedsReview";Save();return Result("NeedsReview","折扣提交结果未确认，保留计划供回查，不重复发布商品。"+(plan.Error!=""?" "+plan.Error:""));
  }finally{gate.Release();}
 }
}
