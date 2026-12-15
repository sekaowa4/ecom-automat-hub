using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using Repricing.Dashboard;
namespace Repricing.Move;

public sealed partial class UpSellerMove(UpSellerDashboard dashboard,IConfiguration config,HttpClient? client=null):IDisposable,IMoveOperations
{
 readonly HttpClient http=client??new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(60)};
 readonly SemaphoreSlim gate=new(1,1);
 string Root=>Path.Combine(config["DataDirectory"]??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricing"),"move");
 public static string Text(JsonNode? n,string key)=>n?[key]?.ToString()??"";

 async Task<JsonNode> Call(string path,object? body=null,bool form=false,CancellationToken ct=default){
  using var req=new HttpRequestMessage(body==null?HttpMethod.Get:HttpMethod.Post,"https://app.upseller.com"+path);
  req.Headers.Add("Cookie","us_u="+dashboard.ReadCookie());req.Headers.Referrer=new Uri("https://app.upseller.com/");
  if(body!=null)req.Content=form?new FormUrlEncodedContent((Dictionary<string,string>)body):JsonContent.Create(body);
  HttpResponseMessage response;
  try{response=await http.SendAsync(req,ct);}
  catch(HttpRequestException e){throw new AppException($"UpSeller {path.Split('?')[0]} 连接失败（{e.HttpRequestError}）。",503);}
  catch(OperationCanceledException) when(!ct.IsCancellationRequested){throw new AppException($"UpSeller {path.Split('?')[0]} 请求超时。",504);}
  using var res=response;
  if(!res.IsSuccessStatusCode){
   var status=(int)res.StatusCode;
   var failure=status switch {408 or 504=>504,429 or 500 or 502 or 503=>503,_=>502};
   throw new AppException($"UpSeller {path.Split('?')[0]} 返回 HTTP {status}。",failure);
  }
  JsonNode node;
  try{node=JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))??throw new AppException($"UpSeller {path.Split('?')[0]} 返回空响应。",502);}
  catch(System.Text.Json.JsonException){throw new AppException($"UpSeller {path.Split('?')[0]} 返回非 JSON 响应。",502);}
  if(Text(node,"code")!="0")throw new AppException(Text(node,"msg")=="Product.Not_Generate_Titles"?"UpSeller AI 未生成标题，请核对来源标题和关键词后重试，已有草稿会复用。":"UpSeller："+Text(node,"msg"),409);
  return node["data"]?.DeepClone()??JsonValue.Create("")!;
 }
 public async Task<JsonArray> Stores(CancellationToken ct){var d=await Call("/api/shop/platform-list",new Dictionary<string,string>(),true,ct);return d["mercado"]?.DeepClone() as JsonArray??throw new AppException("未读取到美客多店铺。",409);}
 async Task<JsonArray> Find(string sku,string shop,string state,CancellationToken ct,bool catalog=false){
  var rows=new JsonArray();int? total=null;
  for(int page=1;page<=100;page++){
   var fields=new Dictionary<string,string>{{"searchType","5"},{"searchValue",sku},{"vagueSearchType","0"},{"shopIds",shop},{"state",state},{"pageNum",page.ToString()},{"pageSize","100"}};
   if(catalog){
    fields["hasCatalogProduct"]="2";
    fields["searchAllItemType"]="true";
   }
   var d=await Call(catalog?"/api/mercado/product/index":"/api/mercado/user-product/index",fields,true,ct);
   var count=(int?)d["total"]??throw new AppException("商品分页缺少总数。",409);if(total!=null&&total!=count)throw new AppException("商品分页变化，请重新核对。",409);total=count;
   var list=d["list"] as JsonArray??throw new AppException("商品列表格式异常。",409);
   foreach(var r in list){if(Text(r,"itemSku").Trim().Equals(sku,StringComparison.OrdinalIgnoreCase)&&(shop==""||Text(r,"shopId")==shop))rows.Add(r!.DeepClone());}
   if(page*100>=total)return rows;if(list.Count==0)throw new AppException("商品分页提前结束。",409);
  }throw new AppException("商品分页超出限制。",409);
 }
 public static bool BlocksRemigration(JsonNode? row){var status=Text(row,"productStatus");if(status=="active")return true;if(status is "paused" or "under_review" or "inactive" or "closed")return false;throw new AppException("目标商品销售状态不明确，请核对后重试。",409);}
 async Task<bool> HasActive(string sku,string target,CancellationToken ct)=>(await Find(sku,target,"online",ct)).Any(BlocksRemigration);
 public static string ChildName(string original,string title){if(original.Length<=60)return original;var suffix=original.Split(' ',StringSplitOptions.RemoveEmptyEntries).Last();var result=title+" "+suffix;while(result.Length>60&&title.Contains(' ')){title=title[..title.LastIndexOf(' ')];result=title+" "+suffix;}if(result.Length>60)throw new AppException("子商品标题超过长度限制，请人工核对。",409);return result;}
 public static JsonNode ProjectPublished(JsonNode record,string target,JsonNode expected){
  if(Text(record,"shopId")!=target)throw new AppException("发布回查店铺身份不一致。",409);
  var projected=record.DeepClone();var children=new JsonArray();foreach(var want in expected["userProductList"]!.AsArray()){
   var matches=record["userProductList"]!.AsArray().Where(c=>Text(c,"itemSku").Equals(Text(want,"itemSku"),StringComparison.OrdinalIgnoreCase)).ToArray();if(matches.Length!=1)throw new AppException("发布回查缺少精确 SKU 或存在重复。",409);
   var child=matches[0]!.DeepClone();var offers=new JsonArray();foreach(var offer in want!["itemList"]!.AsArray()){var id=Text(offer,"idStr");var actual=child["itemList"]!.AsArray().Where(i=>Text(i,"idStr")==id).ToArray();if(actual.Length!=1)throw new AppException("发布回查销售方案身份不一致。",409);offers.Add(actual[0]!.DeepClone());}child["itemList"]=offers;children.Add(child);
  }projected["userProductList"]=children;return projected;
 }
 async Task<JsonNode> Poll(string token,CancellationToken ct){for(int n=0;n<90;n++){var d=await Call("/api/check-process?uuid="+Uri.EscapeDataString(token),ct:ct);var p=d["processMsg"];if(Text(p,"code")=="1")return p?["data"]?.DeepClone()??throw new AppException("处理结果缺失。",409);if(Text(p,"code") is "-1" or "2")throw new AppException("UpSeller 处理失败，请核对草稿。",409);await Task.Delay(2000,ct);}throw new AppException("处理尚未结束，请查看任务后重试。",409);}
 void Persist(string file,JsonObject state){Directory.CreateDirectory(Root);File.WriteAllText(file+".tmp",state.ToJsonString());File.Move(file+".tmp",file,true);}
 public static string ReplaceWelcome(string description,string welcome){
  if(string.IsNullOrWhiteSpace(welcome))throw new AppException("目标店铺欢迎语未配置。",409);
  if(description.StartsWith(welcome,StringComparison.Ordinal))return description;
  var paragraphs=Regex.Split(description.TrimStart(),@"\r?\n\s*\r?\n");if(!paragraphs[0].StartsWith("Bem-vindo",StringComparison.OrdinalIgnoreCase))throw new AppException("未识别来源欢迎语，请人工核对描述后再保存。",409);
  int last=-1;for(int i=0;i<Math.Min(6,paragraphs.Length);i++)if(Regex.IsMatch(paragraphs[i],"(?:Obrigado|Obrigada|Agradecemos)",RegexOptions.IgnoreCase)){last=i;break;}
  if(last<0||last>=paragraphs.Length-1)throw new AppException("无法确定欢迎语与商品正文边界，请人工核对。",409);
  return welcome.Trim()+"\n\n"+string.Join("\n\n",paragraphs.Skip(last+1));
 }
 public static string[] TitleKeywords(string title)=>Regex.Matches(title,@"[\p{L}\p{N}]+(?:[/-][\p{L}\p{N}]+)*").Select(m=>m.Value).Where(w=>w.Length>2&&!new[]{"para","com","por","dos","das","uma","the","and"}.Contains(w.ToLowerInvariant())&&!Regex.IsMatch(w,@"^NW\d",RegexOptions.IgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
 public static string Barcode(){var stem=string.Concat(Enumerable.Range(0,12).Select(_=>RandomNumberGenerator.GetInt32(10)));var sum=stem.Select((c,i)=>(c-'0')*(i%2==0?1:3)).Sum();return stem+((10-sum%10)%10);}
 public static void Verify(JsonNode before,JsonNode after,JsonNode expected){
  if(Text(after,"state")!="draft"||Text(before,"shopId")!=Text(after,"shopId")||Text(after,"familyName")!=Text(expected,"familyName"))throw new AppException("草稿身份或标题保存未核验，请勿重新认领。",409);
  var old=before["userProductList"]!.AsArray();var now=after["userProductList"]!.AsArray();var want=expected["userProductList"]!.AsArray();if(old.Count!=now.Count||now.Count!=want.Count)throw new AppException("草稿变体数量变化。",409);
  for(int n=0;n<now.Count;n++){
   foreach(var k in new[]{"itemSku","quantity","attributes","youtubeLink"})if(Text(old[n],k)!=Text(now[n],k))throw new AppException("草稿其他字段发生变化："+k,409);
   foreach(var k in new[]{"name","mainImage","upc"})if(Text(now[n],k)!=Text(want[n],k))throw new AppException("草稿修改未核验："+k,409);
   var a=old[n]!["itemList"]!.AsArray();var b=now[n]!["itemList"]!.AsArray();var e=want[n]!["itemList"]!.AsArray();if(a.Count!=b.Count)throw new AppException("销售方案数量变化。",409);
   for(int j=0;j<b.Count;j++){foreach(var k in new[]{"price","mshopPrice","shipping","saleTerms","conditionInfo","channels","preOrder"})if(Text(a[j],k)!=Text(b[j],k))throw new AppException("草稿其他方案字段变化："+k,409);foreach(var k in new[]{"description","listingTypeId"})if(Text(b[j],k)!=Text(e[j],k))throw new AppException("方案修改未核验："+k,409);}
  }
 }
 public object[] History(){Directory.CreateDirectory(Root);return Directory.GetFiles(Root,"*.json").Select(f=>JsonNode.Parse(File.ReadAllText(f))).Where(n=>n!=null).OrderByDescending(n=>Text(n,"updatedAt")).Select(n=>new{id=Text(n,"id"),sku=Text(n,"sku"),shopId=Text(n,"shopId"),draftId=Text(n,"draftId"),status=Text(n,"status"),error=Text(n,"error"),title=Text(n,"title"),updatedAt=Text(n,"updatedAt")}).Cast<object>().ToArray();}
 public async Task<object> SaveDraft(string sku,string target,string source,IFormFile image,CancellationToken ct,IReadOnlyDictionary<string,string>? groupImages=null,bool independent=false,MoveSource? resolved=null,Action<MoveUpdate>? progress=null,Func<bool>? shouldPause=null,string? materialFingerprint=null,bool changeImage=true){
  void Checkpoint(){if(shouldPause?.Invoke()==true)throw new MovePauseRequested();}
  sku=sku.Trim().ToUpperInvariant();if(!Regex.IsMatch(sku,@"^[A-Z0-9_]{1,80}$")||changeImage&&image.Length<=0||image.Length>2*1024*1024||image.ContentType is not "image/png" and not "image/jpeg")throw new AppException("请提供有效 SKU 和不超过 2 MB 的 JPG/PNG 主图。",400);
  await gate.WaitAsync(ct);JsonObject? state=null;string file="";
  try{
   Checkpoint();var shops=await Stores(ct);var destination=shops.SingleOrDefault(s=>Text(s,"idStr")==target||Text(s,"id")==target)??throw new AppException("目标店铺无效。",400);
   if(source!=""&&!shops.Any(s=>Text(s,"idStr")==source||Text(s,"id")==source))throw new AppException("来源店铺无效。",400);
   if(source==target)throw new AppException("来源和目标店铺不能相同。",400);
   var number=Regex.Match(Text(destination,"name"),@"店铺\s*(\d+)").Groups[1].Value;var welcome=Welcomes.Get(number);
   var key=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target+"|"+sku)));file=Path.Combine(Root,key+".json");
   state=File.Exists(file)?JsonNode.Parse(File.ReadAllText(file))!.AsObject():new JsonObject{{"id",key},{"sku",sku},{"shopId",target}};
   void Save(string status){if(status!="PublishFailed")state["error"]="";state["status"]=status;state["updatedAt"]=DateTimeOffset.Now.ToString("O");Persist(file,state);progress?.Invoke(Progress(state,status));}
   if(materialFingerprint!=null){if(Text(state,"materialFingerprint")!=""&&Text(state,"materialFingerprint")!=materialFingerprint)throw new AppException("此 SKU 已有不同素材的任务，请恢复原批次或先人工核对原商品，未覆盖原草稿。",409);state["materialFingerprint"]=materialFingerprint;}
   if(resolved!=null&&Text(state,"sourceId")!=""&&Text(state,"sourceId")!=resolved.Id&&(Text(state,"sourceFamilyId")==""||Text(state,"sourceFamilyId")!=resolved.FamilyId))throw new AppException("已保存任务的来源链接不同，请沿用原任务恢复。",409);
   if(state["independent"]!=null&&state["independent"]!.GetValue<bool>()!=independent)throw new AppException("已有任务的变体模式不同，请沿用原模式恢复，避免修改错误商品。",409);
   if(Text(state,"status") is "Published" or "Publishing" or "PublishFailed")return new{draftId=Text(state,"draftId"),title=Text(state,"title"),status=Text(state,"status")};
   if(Text(state,"status")=="Saved"){var existing=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(Text(state,"draftId")),ct:ct);Verify(state["before"]!,existing,state["expected"]!);return new{draftId=Text(state,"draftId"),title=Text(state,"title"),status="Saved"};}
   if(await HasActive(sku,target,ct))throw new AppException("目标店铺已有在售商品，未新建草稿。",409);
   if(Text(state,"draftId")==""){
    var drafts=await Find(sku,target,"draft",ct);
    if(drafts.Count>0){state["draftId"]=Text(drafts[RandomNumberGenerator.GetInt32(drafts.Count)],"idStr");if(drafts.Count>1)progress?.Invoke(new("随机选定同 SKU 草稿："+Text(state,"draftId")+"；重试沿用此草稿"));}
    else{
     if(Text(state,"copyToken")!="")await Poll(Text(state,"copyToken"),ct);
     else{
      if(state["copyAttempted"]?.GetValue<bool>()==true)throw new AppException("上次认领结果不明，未自动重复认领，请核对草稿。",409);
      resolved??=await Resolve(sku,source,target,ct);

      Checkpoint();state["sourceId"]=resolved.Id;state["sourceFamilyId"]=resolved.FamilyId;state["sourceName"]=resolved.Name;state["copyAttempted"]=true;Save("Claiming");
      var token=await Call("/api/mercado/user-product/copy",new{id=resolved.Id,shopCountVoList=new[]{new{count=1,shopId=target}}},ct:ct);state["copyToken"]=token.ToString();Save("Claiming");await Poll(token.ToString(),ct);
     }
     drafts=await Find(sku,target,"draft",ct);if(drafts.Count!=1)throw new AppException("未唯一核验认领结果，请勿重复认领。",409);state["draftId"]=Text(drafts[0],"idStr");
    }Save("DraftReady");
   }
   var id=Text(state,"draftId");var current=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(id),ct:ct);
   if(Text(current,"state")!="draft"||Text(current,"shopId")!=target)throw new AppException("目标已非草稿，停止编辑。",409);
   if(current["userProductList"]!.AsArray().Any(c=>c?["quantity"]==null)){
    var sourceId=Text(state,"sourceId");if(sourceId=="")sourceId=resolved?.Id??"";if(sourceId=="")throw new AppException("缺少来源商品身份，无法同步库存。",409);
    var refreshed=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(sourceId),ct:ct);
    if(Text(refreshed,"shopId")!=source)throw new AppException("同步来源店铺身份不一致。",409);
    if(state["saveAttempted"]?.GetValue<bool>()==true)Verify(state["before"]!,current,state["before"]!);
    var baseline=current.DeepClone();var repaired=state["saveAttempted"]?.GetValue<bool>()==true?state["expected"]!.DeepClone():null;
    foreach(var child in current["userProductList"]!.AsArray().Where(c=>c?["quantity"]==null)){
     var matches=refreshed["userProductList"]!.AsArray().Where(c=>Text(c,"itemSku")==Text(child,"itemSku")).ToArray();if(matches.Length!=1||!int.TryParse(Text(matches[0],"quantity"),out var quantity)||quantity<0||quantity>99999)throw new AppException("来源同步后仍缺少有效刊登库存。",409);
     child!["quantity"]=quantity;foreach(var row in repaired?["userProductList"]?.AsArray()??new JsonArray())if(Text(row,"itemSku")==Text(child,"itemSku")){row!["quantity"]=quantity;row["name"]=Text(child,"name");}
    }
    state["inventoryBeforeSync"]=baseline;progress?.Invoke(new("来源库存同步完成，已按精确 SKU 刷新草稿库存"));
    if(repaired!=null){state["before"]=current.DeepClone();state["expected"]=repaired;Save("Saving");await Call("/api/mercado/user-product/add",repaired,ct:ct);var saved=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(id),ct:ct);Verify(current,saved,repaired);Save("Saved");return new{draftId=id,title=Text(state,"title"),status="Saved"};}
   }
   if(state["saveAttempted"]?.GetValue<bool>()==true){
    try{Verify(state["before"]!,current,state["expected"]!);}catch(AppException)when(state["expected"]!["userProductList"]!.AsArray().Any(c=>Text(c,"name").Length>60)){
     Verify(state["before"]!,current,state["before"]!);var repaired=state["expected"]!.DeepClone();bool changed=false;foreach(var child in repaired["userProductList"]!.AsArray()){var name=Text(child,"name");var fixedName=ChildName(name,Text(state,"title"));changed|=name!=fixedName;child!["name"]=fixedName;}if(!changed)throw;state["expected"]=repaired;Save("Saving");await Call("/api/mercado/user-product/add",repaired,ct:ct);current=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(id),ct:ct);Verify(state["before"]!,current,repaired);
    }Save("Saved");return new{draftId=id,title=Text(state,"title"),status="Saved"};}
   var original=current.DeepClone();
   var scope=SelectScope(current,sku,independent);foreach(var member in scope)if(!member.Equals(sku,StringComparison.OrdinalIgnoreCase)&&await HasActive(member,target,ct))throw new AppException("实际复制范围包含已在售 SKU："+member+"；请选择独立 SKU 模式。",409);state["scopeSkus"]=new JsonArray(scope.Select(x=>JsonValue.Create(x)).ToArray());state["independent"]=independent;
   if(independent)current["userProductList"]=new JsonArray(current["userProductList"]!.AsArray().Where(c=>Text(c,"itemSku").Equals(sku,StringComparison.OrdinalIgnoreCase)).Select(c=>c!.DeepClone()).ToArray());
   state["sourceFamilyId"]??=resolved?.FamilyId??"";state["sourceName"]??=resolved?.Name??source;Save("DraftReady");
   if(Text(state,"aiToken")==""){Checkpoint();Save("GeneratingTitle");var token=await Call("/api/ai/title",new{site="Brazil",categoryId=Text(current,"categoryId"),categoryName=Text(current,"categoryPath"),charLength=0,charLengthMax=60,keyWord=TitleKeywords(Text(current,"familyName")),lang="Portuguese",platform="mercado",shopId=target,productId=id,sourceTitle=Text(current,"familyName")},ct:ct);state["aiToken"]=token.ToString();Save("GeneratingTitle");}
   if(Text(state,"title")==""){var ai=await Poll(Text(state,"aiToken"),ct);var title=JsonNode.Parse(ai["titleList"]![0]!.ToString());state["title"]=Text(title,"title_pt");if(Text(state,"title").Length is 0 or >60)throw new AppException("AI 标题长度异常。",409);Save("TitleReady");}
   Checkpoint();if(changeImage&&Text(state,"imageUrl")==""){
    var sign=await Call("/api/cos/getSign",new Dictionary<string,string>{{"fileName",key+(image.ContentType=="image/png"?".png":".jpg")}},true,ct);var signed=new Uri(Text(sign,"sign"));var url=new Uri(Text(sign,"url"));
    if(Text(sign,"code")!="0"||signed.Scheme!="https"||url.Scheme!="https"||!signed.Host.EndsWith(".myqcloud.com",StringComparison.OrdinalIgnoreCase))throw new AppException("素材上传地址无效。",409);
    using var put=new HttpRequestMessage(HttpMethod.Put,signed){Content=new StreamContent(image.OpenReadStream())};put.Content.Headers.ContentType=new MediaTypeHeaderValue(image.ContentType);using var uploaded=await http.SendAsync(put,ct);if(!uploaded.IsSuccessStatusCode)throw new AppException("主图上传失败。",502);state["imageUrl"]=url.ToString();Save("ImageReady");
   }
   if(changeImage){var hashes=new JsonObject();await using(var input=image.OpenReadStream())hashes[sku]=Convert.ToHexString(await SHA256.HashDataAsync(input,ct));foreach(var pair in groupImages??new Dictionary<string,string>())if(scope.Contains(pair.Key,StringComparer.OrdinalIgnoreCase))hashes[pair.Key]=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pair.Value)));state["imageAssetHashes"]=hashes;}
   if(groupImages?.Keys.Any(k=>!scope.Contains(k,StringComparer.OrdinalIgnoreCase))==true)progress?.Invoke(new("按实际复制范围绑定主图，其余 SKU 仍由各自待处理任务继续"));
   var urls=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);if(changeImage)urls[sku]=Text(state,"imageUrl");
   foreach(var pair in !changeImage?new Dictionary<string,string>():groupImages??new Dictionary<string,string>()){
    if(!scope.Contains(pair.Key,StringComparer.OrdinalIgnoreCase))continue;
    if(pair.Key.Equals(sku,StringComparison.OrdinalIgnoreCase))continue;
    var cached=state["groupImageUrls"] as JsonObject??new JsonObject();state["groupImageUrls"]=cached.DeepClone();cached=state["groupImageUrls"]!.AsObject();
    if(Text(cached,pair.Key)==""){Checkpoint();cached[pair.Key]=await UploadImage(pair.Value,key+"-"+pair.Key,ct);Save("ImageReady");}urls[pair.Key]=Text(cached,pair.Key);
   }
   var expected=current.DeepClone();expected["op"]=1;expected["fmId"]=Text(current,"fmIdStr");expected["familyName"]=Text(state,"title");
   foreach(var child in expected["userProductList"]!.AsArray()){
    child!["id"]=Text(child,"idStr");var images=Text(child,"mainImage").Split('|');var replaced=urls.TryGetValue(Text(child,"itemSku"),out var replacement)?new[]{replacement}.Concat(images.Skip(1)).ToArray():images;child["mainImage"]=string.Join('|',replaced);child["pictures"]=System.Text.Json.JsonSerializer.Serialize(replaced.Select(url=>new{url}));if(Text(child,"upc")==""){state["barcodes"]??=new JsonObject();var barcodes=state["barcodes"]!.AsObject();barcodes[Text(child,"itemSku")]??=Barcode();child["upc"]=Text(barcodes,Text(child,"itemSku"));child["upcNot"]=0;}
    foreach(var item in child["itemList"]!.AsArray()){item!["id"]=Text(item,"idStr");item["description"]=ReplaceWelcome(Text(item,"description"),welcome);item["listingTypeId"]="gold_pro";item["mainImage"]=Text(child,"mainImage");}
   }
   Checkpoint();state["original"]=original;state["before"]=current.DeepClone();state["expected"]=expected.DeepClone();state["saveAttempted"]=true;Save("Saving");await Call("/api/mercado/user-product/add",expected,ct:ct);
   var after=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(id),ct:ct);Verify(current,after,expected);Save("Saved");return new{draftId=id,title=Text(state,"title"),status="Saved"};
  }catch(MovePauseRequested){throw;}catch(Exception e){if(state!=null&&Text(state,"status") is not "Published" and not "Publishing" and not "PublishFailed"){state["status"]="NeedsReview";state["error"]=e is AppException?e.Message:"连接中断，请先核对草稿，未自动重复提交。";Persist(file,state);}throw new AppException(e is AppException?e.Message:"连接中断，请先核对草稿后重试。",409);}finally{gate.Release();}
 }
 public async Task<object> Publish(string sku,string target,CancellationToken ct,Action<MoveUpdate>? progress=null,Func<bool>? shouldPause=null){
  await gate.WaitAsync(ct);try{
   var key=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target+"|"+sku.Trim().ToUpperInvariant())));var file=Path.Combine(Root,key+".json");var state=JsonNode.Parse(File.ReadAllText(file))!.AsObject();var id=Text(state,"draftId");
   void Save(string status){if(status!="PublishFailed")state["error"]="";state["status"]=status;state["updatedAt"]=DateTimeOffset.Now.ToString("O");Persist(file,state);progress?.Invoke(Progress(state,status));}
   var publishExpected=state["expected"]!.DeepClone();foreach(var child in publishExpected["userProductList"]!.AsArray()){var offers=child!["itemList"]!.AsArray();if(offers.Count>1){var selected=offers.FirstOrDefault(i=>Text(i,"idStr")==id)??offers[0];child["itemList"]=new JsonArray(selected!.DeepClone());}}
   var ids=publishExpected["userProductList"]?.AsArray().SelectMany(c=>c!["itemList"]!.AsArray()).Select(i=>Text(i,"idStr")).Where(x=>x!="").Distinct().ToArray()??[id];
   async Task<JsonNode> ReadOffer(string offer){for(int attempt=0;;attempt++){try{return await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(offer),ct:ct);}catch(AppException e)when(state["publishAttempted"]?.GetValue<bool>()==true&&e.Message.Contains("Error.Error_failed_product_status")&&attempt<5){progress?.Invoke(new("平台商品状态切换中，等待后仅回查（"+(attempt+1)+"/5）"));await Task.Delay(2000,ct);}}}
   async Task<JsonNode> Read(){var records=new List<JsonNode>();foreach(var offer in ids){var record=await ReadOffer(offer);if(Text(record,"shopId")!=target)throw new AppException("发布回查店铺身份不一致。",409);records.Add(record);}var merged=records[0].DeepClone();merged["userProductList"]=new JsonArray(records.SelectMany(r=>r["userProductList"]!.AsArray()).GroupBy(c=>Text(c,"itemSku"),StringComparer.OrdinalIgnoreCase).Select(g=>g.First()!.DeepClone()).ToArray());merged["state"]=records.All(r=>Text(r,"state")=="online")?"online":records.Any(r=>Text(r,"state")=="fail")?"fail":"draft";return Text(merged,"state")=="online"?ProjectPublished(merged,target,publishExpected):merged; }
   var submitted=state["submittedPublishIds"]?.AsArray().Select(n=>n!.ToString()).ToArray()??(state["publishAttempted"]?.GetValue<bool>()==true?[id]:Array.Empty<string>());var pendingIds=ids.Except(submitted).ToArray();
   string? submissionError=null;
   var current=await Read();ValidatePublishIdentity(current,target,sku,state["scopeSkus"]?.AsArray().Select(n=>n!.ToString()).ToArray());
   if(Text(current,"state")=="draft"&&pendingIds.Length>0){
    Verify(state["before"]!,current,state["expected"]!);if(shouldPause?.Invoke()==true)throw new MovePauseRequested();state["submittedPublishIds"]=new JsonArray(submitted.Concat(pendingIds).Select(x=>JsonValue.Create(x)).ToArray());state["publishAttempted"]=true;Save("Publishing");
    try{var result=await Call("/api/mercado/product/batch-publish",new Dictionary<string,string>{{"ids",string.Join(",",pendingIds)},{"selectUpItemPublish","true"}},true,ct);
    if(result["failList"] is JsonArray failures&&failures.Count>0){state["error"]=Text(failures[0],"msg");Save("PublishFailed");throw new AppException("发布失败："+Text(state,"error"),409);}}catch(AppException e){submissionError=e.Message;state["submissionWarning"]=e.Message;Persist(file,state);progress?.Invoke(new("提交返回异常，正在回查实际发布结果"));}
   }
   for(int n=0;n<45;n++){
    current=await Read();ValidatePublishIdentity(current,target,sku,state["scopeSkus"]?.AsArray().Select(n=>n!.ToString()).ToArray());var items=current["userProductList"]!.AsArray().SelectMany(u=>u!["itemList"]!.AsArray()).ToArray();
    if(Text(current,"state")=="online"&&items.All(i=>Text(i,"itemId")!=""&&Text(i,"state")=="online")){var publishedItems=new JsonObject();foreach(var child in current["userProductList"]!.AsArray()){var matches=child!["itemList"]!.AsArray().Select(i=>Text(i,"itemId")).Where(x=>x!="").Distinct().ToArray();if(matches.Length!=1)throw new AppException("同一 SKU 存在多个已发布销售方案，请核对商品号。",409);publishedItems[Text(child,"itemSku")]=matches[0];}state["publishedItems"]=publishedItems;state["itemId"]=Text(publishedItems,sku);state["error"]="";Save("Published");return new{draftId=id,title=Text(state,"title"),status="Published",itemId=Text(state,"itemId")};}
    if(Text(current,"state")=="fail"){state["error"]=string.Join("；",items.Select(i=>Text(i,"errMsg")));Save("PublishFailed");throw new AppException("发布失败："+Text(state,"error"),409);}
    await Task.Delay(2000,ct);
   }
   if(submissionError!=null&&Text(current,"state")=="draft"){state["error"]=submissionError;Save("PublishFailed");throw new AppException(submissionError+"；回查仍为草稿，未重复提交。",409);}
   Save("Publishing");return new{draftId=id,title=Text(state,"title"),status="Publishing",itemId=""};
  }finally{gate.Release();}
 }
 public static void ValidatePublishIdentity(JsonNode current,string target,string sku,string[]? scope=null){
  var actual=current["userProductList"] as JsonArray;var expected=scope??new[]{sku};
  if(Text(current,"shopId")!=target||actual==null||!actual.Select(c=>Text(c,"itemSku")).Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(expected.Order(StringComparer.OrdinalIgnoreCase),StringComparer.OrdinalIgnoreCase)||!expected.Contains(sku,StringComparer.OrdinalIgnoreCase))throw new AppException("发布对象的店铺或SKU范围不匹配，已停止。",409);
 }
 public static string[] SelectScope(JsonNode current,string sku,bool independent){var children=current["userProductList"] as JsonArray??throw new AppException("UP 变体结构缺失。",409);var skus=children.Select(c=>Text(c,"itemSku")).ToArray();if(skus.Length==0||skus.Any(string.IsNullOrWhiteSpace)||skus.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=skus.Length||skus.Count(s=>s.Equals(sku,StringComparison.OrdinalIgnoreCase))!=1)throw new AppException("来源 SKU 范围不唯一，停止搬运。",409);return independent?[sku]:skus;}
 static readonly Dictionary<string,string> Steps=new(){{"Claiming","正在复制来源商品"},{"DraftReady","草稿已就绪"},{"GeneratingTitle","正在生成 AI 标题"},{"TitleReady","AI 标题已生成"},{"ImageReady","主图已上传"},{"Saving","正在保存并核验草稿"},{"Saved","草稿保存核验通过"},{"Publishing","正在发布并回查"},{"Published","发布成功"},{"PublishFailed","发布失败"}};
 static MoveUpdate Progress(JsonNode state,string status){var descriptions=new Dictionary<string,string>();foreach(var c in state["expected"]?["userProductList"]?.AsArray()??new JsonArray())foreach(var item in c?["itemList"]?.AsArray()??new JsonArray())descriptions[Text(c,"itemSku")+" / "+Text(item,"idStr")]=Text(item,"description");return new(Steps.GetValueOrDefault(status,status),Text(state,"title"),Text(state,"sourceName"),descriptions,Text(state,"draftId"),Text(state,"itemId"));}
 public async Task SyncBatch(string[] ids,CancellationToken ct){if(ids.Length==0)return;var result=await Call("/api/mercado/product/sync",new Dictionary<string,string>{{"ids",string.Join(",",ids.Distinct())},{"syncCatalogItem","false"}},true,ct);if(result is JsonValue&&result.ToString()!=""){var completed=await Poll(result.ToString(),ct);if(completed["failList"] is JsonArray failures&&failures.Count>0)throw new AppException("批量同步有 "+failures.Count+" 项失败："+Text(failures[0],"msg"),409);}}
 public async Task<MoveSource> Resolve(string sku,string source,string target,CancellationToken ct){
  var candidates=await Find(sku,source,"online",ct);var chosen=candidates.Where(r=>Text(r,"shopId")!=target).OrderBy(r=>Text(r,"shopId")).FirstOrDefault();
  if(chosen==null){candidates=await Find(sku,source,"draft",ct);chosen=candidates.Where(r=>Text(r,"shopId")!=target).OrderBy(r=>Text(r,"shopId")).FirstOrDefault();}
  if(chosen==null)throw new AppException("其他店铺未找到精确 SKU 的 UP 商品。",409);
  var id=Text(chosen,"idStr");var product=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(id),ct:ct);if(Text(product,"shopId")==target||source!=""&&Text(product,"shopId")!=source)throw new AppException("来源店铺身份不一致。",409);var shops=await Stores(ct);var shop=Text(product,"shopId");return new(id,shop,Text(shops.FirstOrDefault(s=>Text(s,"idStr")==shop||Text(s,"id")==shop),"name"),SelectScope(product,sku,false),Text(product,"fmIdStr"));
 }
 async Task<string> UploadImage(string path,string key,CancellationToken ct){var sign=await Call("/api/cos/getSign",new Dictionary<string,string>{{"fileName",key+".jpg"}},true,ct);var signed=new Uri(Text(sign,"sign"));var url=new Uri(Text(sign,"url"));if(Text(sign,"code")!="0"||signed.Scheme!="https"||url.Scheme!="https"||!signed.Host.EndsWith(".myqcloud.com",StringComparison.OrdinalIgnoreCase))throw new AppException("素材上传地址无效。",409);await using var input=File.OpenRead(path);using var put=new HttpRequestMessage(HttpMethod.Put,signed){Content=new StreamContent(input)};put.Content.Headers.ContentType=new MediaTypeHeaderValue("image/jpeg");using var res=await http.SendAsync(put,ct);if(!res.IsSuccessStatusCode)throw new AppException("主图上传失败。",502);return url.ToString();}
 public async Task Prepare(MoveQueueTask task,IReadOnlyDictionary<string,string> images,bool independent,Action<MoveUpdate> progress,CancellationToken ct){
 var recoverable=Directory.Exists(Root)?Directory.GetFiles(Root,"*.json").Select(f=>JsonNode.Parse(File.ReadAllText(f))!).Where(n=>Text(n,"shopId")==task.Target&&n["publishAttempted"]?.GetValue<bool>()==true&&Text(n,"sourceFamilyId")!=""&&Text(n,"sourceFamilyId")==task.Source?.FamilyId&&n["scopeSkus"] is JsonArray scope&&scope.Any(v=>v!.ToString().Equals(task.Sku,StringComparison.OrdinalIgnoreCase))).ToArray():[];
 if(recoverable.Length>1)throw new AppException("找到多个原发布任务，请人工核对，未重新认领。",409);
 if(recoverable.Length==1){task.JournalSku=Text(recoverable[0],"sku");progress(ProgressForTask(recoverable[0],Text(recoverable[0],"status"),task.Sku));return;}
 await using Stream stream=task.ChangeImage?File.OpenRead(task.Image):new MemoryStream();var image=new FormFile(stream,0,stream.Length,"image",task.ImageName){Headers=new HeaderDictionary(),ContentType="image/jpeg"};var material=string.Join("|",images.OrderBy(p=>p.Key,StringComparer.OrdinalIgnoreCase).Select(p=>p.Key.ToUpperInvariant()+":"+(task.ChangeImage?Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p.Value))):"original")))+"|"+independent;var fingerprint=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material)));await SaveDraft(task.Sku,task.Target,task.Source!.ShopId,image,ct,images,independent,task.Source,progress,()=>task.ShouldPause,fingerprint,task.ChangeImage);var state=ReadState(task.Sku,task.Target);progress(ProgressForTask(state,Text(state,"status"),task.Sku));}
 JsonNode ReadState(string sku,string target){var key=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target+"|"+sku.Trim().ToUpperInvariant())));return JsonNode.Parse(File.ReadAllText(Path.Combine(Root,key+".json")))!;}
 public async Task<string> Release(MoveQueueTask task,Action<MoveUpdate> progress,CancellationToken ct){await Publish(task.JournalSku??task.Sku,task.Target,ct,u=>progress(u with{ItemId=null}),()=>task.ShouldPause);var state=ReadState(task.JournalSku??task.Sku,task.Target);progress(ProgressForTask(state,Text(state,"status"),task.Sku));return Text(state,"status");}
 static MoveUpdate ProgressForTask(JsonNode state,string status,string sku)=>Progress(state,status) with{ItemId=Text(state["publishedItems"],sku)};
 public void Dispose(){http.Dispose();gate.Dispose();}
}

