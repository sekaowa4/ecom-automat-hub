using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Repricing.Execution;
namespace Repricing.Move;
public sealed partial class UpSellerMove {
 static string BasePriceRules(JsonNode row){
  var tiers=row["wholesalePriceInfoList"] as JsonArray??new JsonArray();
  return Text(row,"mshopPrice")+"|"+string.Join(";",tiers.OrderBy(t=>Text(t,"id"),StringComparer.Ordinal).Select(t=>{
   if(t==null||Text(t,"id")==""||Amount(t,"minPurchaseUnit")<=1||Amount(t,"percentage")<=0||Amount(t,"percentage")>=100||Text(t,"currencyId")!="BRL")throw new AppException("批发价规则不完整，未继续修改。",422);
   return string.Join(":",Text(t,"id"),Amount(t,"minPurchaseUnit").ToString(CultureInfo.InvariantCulture),Amount(t,"percentage").ToString(CultureInfo.InvariantCulture),Text(t,"currencyId"));
  }));
 }
 static bool BaseTierAmountsMatch(JsonNode row)=>(row["wholesalePriceInfoList"] as JsonArray??new JsonArray()).All(t=>t!=null&&Amount(t,"amount")==decimal.Round(Amount(row,"price")*(1-Amount(t,"percentage")/100),2,MidpointRounding.AwayFromZero));
 public async Task<ExecutionResult> ExecuteBasePrice(ZiniaoStore store,PriceInput input,Action<PriceCutPlan> checkpoint,PriceCutPlan? previous,CancellationToken ct,Action<ExecutionMetric>? report=null,bool confirmedStockout=false){
  confirmedStockout|=previous?.ConfirmedStockout==true;
  bool StockoutPause(JsonNode row)=>confirmedStockout&&Text(row,"productStatus")=="paused";
  PriceCutPlan? plan=previous;JsonNode? current=null;bool attempted=previous?.Stage is "upseller-base-save" or "base-save";
  ExecutionResult Review(string message)=>new(RowStatus.NeedsReview,"UpSeller修改原价",message,"upseller-base-review");
  async Task<T> Timed<T>(string stage,Func<Task<T>> action){var timer=Stopwatch.StartNew();try{return await action();}finally{report?.Invoke(new(stage,timer.ElapsedMilliseconds,0,0));}}
  try{
   if(input.Site!="MLB"||input.Currency!="BRL"||input.ItemId==null||input.VariationId!=null||input.PromotionId is {Length:>0}||input.TargetPrice<=0||decimal.Round(input.TargetPrice,2)!=input.TargetPrice)return Review("原价任务须绑定巴西站、精确商品ID及有效目标价，未提交。");
   if(previous!=null&&(previous.Store.Id!=store.Id||previous.Input.Sku!=input.Sku||previous.Input.TargetPrice!=input.TargetPrice||previous.Product.ItemId!=input.ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase)))return Review("提交检查点与当前任务不一致，未提交。");
   var shop=await ResolvePriceShop(store.Name,ct);
   var rows=await Find(input.Sku,shop,"online",ct);var matched=rows.Where(r=>Text(r,"itemId")=="MLB"+input.ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase)).ToArray();
   if(matched.Length==1 && Text(matched[0],"productStatus")=="paused" && !StockoutPause(matched[0]!) && !attempted)
    return new(RowStatus.Skipped,"暂停销售","UpSeller 确认该商品已暂停销售，未提交。","listing-paused");
   if(matched.Length!=1){
    var platformId="MLB"+input.ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase);
    var catalog=(await Find(input.Sku,shop,"online",ct,true)).Where(r=>Text(r,"itemId")==platformId && Text(r,"catalogListing")=="true").ToArray();
    if(catalog.Length!=1 || attempted)return Review("UpSeller店铺、SKU、商品ID未唯一匹配，保留原记录。");
    if(Text(catalog[0],"productStatus")=="paused")return new(RowStatus.Skipped,"暂停销售","Catalog 已暂停销售，未提交。","listing-paused");
    var price=await ReadSyncedPrice(store.Name,input,input.ItemId,ct);
    var seen=new PriceObservation(store.Id,platformId[3..],Text(catalog[0],"title"),"R$ "+price.Base?.ToString("0.00",CultureInfo.GetCultureInfo("pt-BR")),price.Current,input.TargetPrice-price.Current,[],DateTimeOffset.UtcNow);
    if(price.Current==input.TargetPrice && price.Base==input.TargetPrice){
     var confirmed=await ReadSyncedPrice(store.Name,input,input.ItemId,ct);
     if(confirmed==price)return new(RowStatus.Skipped,"Catalog 双同步核对","Catalog 售价和原价两次同步均为目标价，未提交。","upseller-base-verified",seen);
    }
    return new(RowStatus.NeedsReview,"Catalog 只读核对",$"Catalog 售价 {price.Current:0.00}，原价 {price.Base:0.00}，目标 {input.TargetPrice:0.00}，未通过独立商品原价校验。","upseller-base-review",seen);
   }
   var id=Text(matched[0],"idStr");if(id=="")return Review("商品内部ID缺失，未提交。");
   if(previous?.UpSellerOfferId!=null&&(previous.UpSellerOfferId!=id||previous.UpSellerShopId!=shop))return Review("UpSeller商品绑定与提交检查点不同，未提交。");
   async Task<JsonNode> SyncRead()=>await Timed("UpSeller同步回读",async()=>{
    var token=await Call("/api/mercado/product/sync",new Dictionary<string,string>{{"ids",id},{"syncCatalogItem","false"}},true,ct);
    if(token is not JsonValue||token.ToString()=="")throw new AppException("同步未返回可确认的任务，未使用缓存价格。",422);
    var done=await Poll(token.ToString(),ct);var success=done["successList"] as JsonArray;var failures=done["failList"] as JsonArray;
    if(failures==null||failures.Count!=0||success==null||success.Count!=1||Text(success[0],"id")!=id||Text(success[0],"code")!="0")throw new AppException("本商品同步未确认成功，未使用缓存价格。",422);
    var row=await ExactOffer(input.Sku,shop,id,Text(matched[0],"itemId"),ct);
    if(Text(row,"currencyId")!="BRL"||Text(row,"siteId")!="BR"||(Text(row,"productStatus")!="active"&&!StockoutPause(row))||Text(row,"userProductId")==""||Text(row,"hasVariation")!="0"||Text(row,"isKitRelation")=="true")throw new AppException("仅改原价当前支持精确的在售独立UP商品；共享变体、组合或审核状态保持待核对。",422);
    if(Amount(row,"discountPrice")!=0||Text(row,"autoPriceAdjustmentStatus") is not "" and not "0")throw new AppException("发现折扣或自动定价，保留原有规则，未继续修改。",422);
    if(Amount(row,"price")<=0||Amount(row,"basePrice")!=Amount(row,"price"))throw new AppException("原价字段不一致，未继续修改。",422);
    return row;
   });
   current=await SyncRead();var before=Amount(current,"price");var unchanged=before==input.TargetPrice;
   if(!attempted&&!unchanged&&input.BasePrice is decimal expected&&input.Note?.Trim()=="仅改原价"&&before!=expected)
    return Review($"当前原价 {before:0.00} 与回退前预期 {expected:0.00} 不符，未提交。");
   var rules=previous?.UpSellerPriceRules??BasePriceRules(current);
   if(BasePriceRules(current)!=rules||!BaseTierAmountsMatch(current))return Review("同步后其他价格规则或批发价计算不符，未继续提交。");
   if(!unchanged&&!attempted){
    var product=new ZiniaoProduct(input.ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase),input.Sku,Text(current,"title"),"R$ "+before.ToString("0.00",CultureInfo.GetCultureInfo("pt-BR")),[],ListingStatus:confirmedStockout?"无库存":null);
    plan=new(store,input,product,"",before,before,ChangeBase:true,Stage:"base-save",DirectBaseOnly:input.Note?.Trim().StartsWith("仅改原价",StringComparison.Ordinal)==true,UpSellerShopId:shop,UpSellerOfferId:id,UpSellerPriceRules:rules,ConfirmedStockout:confirmedStockout);
    checkpoint(plan);attempted=true;
    try{await Timed("UpSeller原价保存",async()=>{await Call("/api/mercado/product/edit-online-price",new{type=0,idList=new[]{id},value=input.TargetPrice},ct:ct);return true;});}
    catch(Exception e)when(e is AppException or HttpRequestException or TaskCanceledException){if(ct.IsCancellationRequested)throw;/* The checkpoint prevents replay; sync establishes the outcome. */}
   }
   // A fresh preflight sync at the target already supplies the first confirmation.
   for(var n=unchanged?1:0;n<2;n++){
    current=await SyncRead();if(Amount(current,"price")!=input.TargetPrice||BasePriceRules(current)!=rules||!BaseTierAmountsMatch(current))return Review("同步后目标原价、其他价格规则或批发价计算未确认，保留检查点，不重复保存。");
   }
   var observation=new PriceObservation(store.Id,input.ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase),Text(current,"title"),"R$ "+input.TargetPrice.ToString("0.00",CultureInfo.GetCultureInfo("pt-BR")),input.TargetPrice,0,[],DateTimeOffset.UtcNow){ReadbackNote="UpSeller两次独立同步任务均成功后，精确核验店铺、SKU、商品ID、原价、无折扣及其他价格字段。"};
   return new(attempted?RowStatus.Succeeded:RowStatus.Skipped,"UpSeller修改原价",attempted?"原价已通过两次同步回读确认为目标价；未重复提交。":"原价已是目标价，两次同步回读确认，无需重复保存。","upseller-base-verified",observation);
  }catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
  catch(Exception e)when(e is AppException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException){return Review((attempted?"已记录提交，先同步回读，禁止重复保存。 ":"未提交价格。 ")+(e is AppException?e.Message:"UpSeller连接或响应未确认。")) with {RetryReason=PriceRetryReason(e)};}
 }
}
