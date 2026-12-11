using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
namespace Repricing.Move;
public record MoveImageResult(string Status,string Message,string AssetHash="",string PictureId="");
public sealed partial class UpSellerMove {
 sealed class ImageRepairJournal {
  public string Sku{get;set;}="";public string Target{get;set;}="";public string TargetId{get;set;}="";public string ItemId{get;set;}="";public string AssetHash{get;set;}="";public string UploadUrl{get;set;}="";public bool Attempted{get;set;}public string Status{get;set;}="Planned";public string AfterPictureId{get;set;}="";public JsonNode Before{get;set;}=null!;
 }
 static JsonArray Pictures(JsonNode child){var value=child["pictures"];if(value is JsonArray a)return a;return JsonNode.Parse(value?.ToString()??"[]") as JsonArray??throw new AppException("线上图片列表结构不明确，停止替换。",409);}
 static string PictureIdentity(JsonNode? image)=>Text(image,"id")!=""?Text(image,"id"):Text(image,"url").Replace("http://","https://");
 static JsonNode ImageChild(JsonNode product,string sku){var matches=product["userProductList"]!.AsArray().Where(c=>Text(c,"itemSku")==sku).ToArray();if(matches.Length!=1)throw new AppException("主图目标 SKU 未唯一匹配。",409);return matches[0]!;}
 public static JsonNode BuildOnlineImageUpdate(JsonNode before,string sku,string uploadUrl){
  if(Text(before,"state")!="online")throw new AppException("仅可替换已上线商品主图。",409);var expected=before.DeepClone();var child=ImageChild(expected,sku);var pictures=Pictures(child).DeepClone().AsArray();if(pictures.Count==0)throw new AppException("目标没有原图片列表，请人工核对。",409);pictures[0]=new JsonObject{{"url",uploadUrl}};
  child["pictures"]=pictures.ToJsonString();child["mainImage"]=string.Join('|',pictures.Select(p=>Text(p,"url")!=""?Text(p,"url"):Text(p,"secure_url")));child["id"]=Text(child,"idStr");foreach(var offer in child["itemList"]!.AsArray()){offer!["id"]=Text(offer,"idStr");offer["mainImage"]=Text(child,"mainImage");}
  expected["userProductList"]=new JsonArray(child.DeepClone());expected["fmId"]=Text(before,"fmIdStr");expected["op"]=1;expected["state"]="online";return expected;
 }
 static bool SameImageSalesField(string key,string before,string after){if(before==after)return true;if(key is "shipping" or "attributes" or "saleTerms" or "channels"){try{var a=JsonNode.Parse(before);var b=JsonNode.Parse(after);if(a==null||b==null)return false;if(key=="shipping"){a.AsObject().Remove("tags");b.AsObject().Remove("tags");}return JsonNode.DeepEquals(a,b);}catch(JsonException){return false;}}return false;}

 public static void VerifyOnlineImageUpdate(JsonNode before,JsonNode after,string sku,bool includePeers=true){
  if(Text(after,"shopId")!=Text(before,"shopId")||Text(after,"state")!="online"||Text(after,"fmIdStr")!=Text(before,"fmIdStr"))throw new AppException("主图回查商品身份或状态变化。",409);
  foreach(var old in before["userProductList"]!.AsArray().Where(c=>includePeers||Text(c,"itemSku")==sku)){
   var now=ImageChild(after,Text(old,"itemSku"));foreach(var key in new[]{"idStr","itemSku","quantity","name","upc","attributes","youtubeLink"})if(!SameImageSalesField(key,Text(old,key),Text(now,key)))throw new AppException("主图处理后非图片字段变化："+key,409);
   var oldPictures=Pictures(old!);var newPictures=Pictures(now);if(oldPictures.Count!=newPictures.Count)throw new AppException("主图处理后图片数量变化。",409);
   var oldIds=oldPictures.Select(PictureIdentity).ToArray();var newIds=newPictures.Select(PictureIdentity).ToArray();if(!(Text(old,"itemSku")==sku?oldIds.Skip(1).SequenceEqual(newIds.Skip(1)):oldIds.SequenceEqual(newIds)))throw new AppException("其他图片或其他 SKU 的图片发生变化。",409);
   foreach(var item in old!["itemList"]!.AsArray()){var matches=now["itemList"]!.AsArray().Where(i=>Text(i,"idStr")==Text(item,"idStr")).ToArray();if(matches.Length!=1)throw new AppException("销售方案身份变化。",409);foreach(var key in new[]{"itemId","price","mshopPrice","shipping","saleTerms","description","listingTypeId","channels"})if(!SameImageSalesField(key,Text(item,key),Text(matches[0],key)))throw new AppException("主图处理后销售资料变化："+key,409);}
  }
 }
 public async Task<MoveImageResult> EnsureMainImage(MoveQueueTask task,Action<MoveUpdate> progress,CancellationToken ct){
  if(!task.ChangeImage)return new("Skipped","保留来源主图");if(task.Status!="Published"||task.ItemId==""||!File.Exists(task.Image))throw new AppException("缺少已发布商品身份或本批原图。",409);
  await gate.WaitAsync(ct);try{
   var hash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(task.Image)));var targetRows=await Find(task.Sku,task.Target,"online",ct);var targets=targetRows.Where(r=>Text(r,"itemId")==task.ItemId).ToArray();if(targets.Length!=1)throw new AppException("主图目标商品号未唯一匹配。",409);var targetId=Text(targets[0],"idStr");
   async Task<JsonNode> Read()=>await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(targetId),ct:ct);
   var current=await Read();if(Text(current,"shopId")!=task.Target||Text(current,"state")!="online")throw new AppException("主图目标店铺或状态不一致。",409);var child=ImageChild(current,task.Sku);var first=Pictures(child).FirstOrDefault();var firstId=PictureIdentity(first);
   var directory=Path.Combine(Root,"image-repairs");Directory.CreateDirectory(directory);var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Target+"|"+task.Sku+"|"+task.ItemId)));var file=Path.Combine(directory,key+".json");var plan=File.Exists(file)?JsonSerializer.Deserialize<ImageRepairJournal>(File.ReadAllText(file)):null;
   void Save(){File.WriteAllText(file+".tmp",JsonSerializer.Serialize(plan));File.Move(file+".tmp",file,true);}
   if(plan!=null&&(plan.AssetHash!=hash||plan.TargetId!=targetId||plan.ItemId!=task.ItemId))throw new AppException("已有不同主图计划，未覆盖原提交。",409);
   if(plan?.Status=="Verified"&&plan.AfterPictureId==firstId){return new("Verified","本批主图已回查核验，无重复提交。",hash,firstId);}
   if(plan==null){
    // Saved material proves the current image only while its upload URL still matches.
    var journalSku=task.JournalSku??task.Sku;var originalFile=Path.Combine(Root,Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Target+"|"+journalSku)))+".json");
    if(File.Exists(originalFile)){var original=JsonNode.Parse(File.ReadAllText(originalFile))!;var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(task.Sku+":"+hash+"|"+(original["independent"]?.GetValue<bool>()??false))));var expected=original["expected"]?["userProductList"]?.AsArray().SingleOrDefault(c=>Text(c,"itemSku")==task.Sku);var replacement=Text(original,"sku")==task.Sku?Text(original,"imageUrl"):Text(original["groupImageUrls"],task.Sku);var exactHash=Text(original["imageAssetHashes"],task.Sku)==hash||(Text(original,"sku")==task.Sku&&Text(original,"materialFingerprint")==fingerprint);if(exactHash&&replacement!=""&&Text(expected,"mainImage").Split('|')[0]==replacement&&Text(first,"url").Replace("http://","https://")==replacement.Replace("http://","https://"))return new("Verified","原保存记录已核验使用本批主图。",hash,firstId);}
    plan=new(){Sku=task.Sku,Target=task.Target,TargetId=targetId,ItemId=task.ItemId,AssetHash=hash,Before=current.DeepClone()};Save();
   }
   bool justSubmitted=false;
   async Task<bool> VerifyReadback(){current=await Read();VerifyOnlineImageUpdate(plan.Before,current,task.Sku,justSubmitted);var afterId=PictureIdentity(Pictures(ImageChild(current,task.Sku)).FirstOrDefault());if(afterId==PictureIdentity(Pictures(ImageChild(plan.Before,task.Sku)).FirstOrDefault()))return false;plan.AfterPictureId=afterId;plan.Status="Verified";Save();return true;}
   if(plan.Attempted){if(await VerifyReadback())return new("Verified","已回查确认首图变化，其他图片及售价库存保持不变。",hash,plan.AfterPictureId);throw new AppException("上次主图结果未确认，本次未重复提交，请先核对。",409);}
   VerifyOnlineImageUpdate(plan.Before,current,task.Sku,false);plan.Before=current.DeepClone();if(plan.UploadUrl==""){progress(new("正在上传本批精确 SKU 主图"));plan.UploadUrl=await UploadImage(task.Image,key,ct);Save();}
   if(task.ShouldPause)throw new MovePauseRequested();var body=BuildOnlineImageUpdate(current,task.Sku,plan.UploadUrl);justSubmitted=true;plan.Attempted=true;Save();progress(new("仅替换当前 SKU 首图，保留售价库存和其余图片"));
   try{await Call("/api/mercado/user-product/batch-update",body,ct:ct);}catch(Exception e)when(e is not OperationCanceledException){progress(new("主图提交返回异常，先回查："+(e is AppException?e.Message:"连接中断")));}
   for(int n=0;n<6;n++){if(await VerifyReadback())return new("Verified","首图替换已核验；价格、库存及其余图片保持不变。",hash,plan.AfterPictureId);if(n<5)await Task.Delay(2000,ct);}throw new AppException("主图提交结果尚未确认，未重复提交。",409);
  }finally{gate.Release();}
 }
}
