using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using Repricing.Dashboard;
namespace Repricing.Move;

public sealed class UpSellerMove(UpSellerDashboard dashboard,IConfiguration config):IDisposable
{
 readonly HttpClient http=new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(60)};
 readonly SemaphoreSlim gate=new(1,1);
 string Root=>Path.Combine(config["DataDirectory"]??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricing"),"move");
 public static string Text(JsonNode? n,string key)=>n?[key]?.ToString()??"";
 string Credential(){var p=new[]{".upseller_cookie.txt",".upseller_cookie"}.Select(n=>Path.Combine(dashboard.DirectoryPath,n)).FirstOrDefault(File.Exists)??throw new AppException("请先连接 UpSeller 数据源。",409);var v=File.ReadAllText(p).Trim();if(v.Length==0||v.Contains('\r')||v.Contains('\n'))throw new AppException("UpSeller 登录凭据无效。",409);return v;}
 async Task<JsonNode> Call(string path,object? body=null,bool form=false,CancellationToken ct=default){
  using var req=new HttpRequestMessage(body==null?HttpMethod.Get:HttpMethod.Post,"https://app.upseller.com"+path);
  req.Headers.Add("Cookie","us_u="+Credential());req.Headers.Referrer=new Uri("https://app.upseller.com/");
  if(body!=null)req.Content=form?new FormUrlEncodedContent((Dictionary<string,string>)body):JsonContent.Create(body);
  using var res=await http.SendAsync(req,ct);if(!res.IsSuccessStatusCode)throw new AppException("UpSeller 请求失败，请先核对任务记录。",502);
  var node=JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))??throw new AppException("UpSeller 返回空响应。",502);
  if(Text(node,"code")!="0")throw new AppException(Text(node,"msg")=="Product.Not_Generate_Titles"?"UpSeller AI 未生成标题，请核对来源标题和关键词后重试，已有草稿会复用。":"UpSeller："+Text(node,"msg"),409);
  return node["data"]?.DeepClone()??JsonValue.Create("")!;
 }
 public async Task<JsonArray> Stores(CancellationToken ct){var d=await Call("/api/shop/platform-list",new Dictionary<string,string>(),true,ct);return d["mercado"]?.DeepClone() as JsonArray??throw new AppException("未读取到美客多店铺。",409);}
 async Task<JsonArray> Find(string sku,string shop,string state,CancellationToken ct){
  var rows=new JsonArray();int? total=null;
  for(int page=1;page<=100;page++){
   var d=await Call("/api/mercado/user-product/index",new Dictionary<string,string>{{"searchType","5"},{"searchValue",sku},{"vagueSearchType","0"},{"shopIds",shop},{"state",state},{"pageNum",page.ToString()},{"pageSize","100"}},true,ct);
   var count=(int?)d["total"]??throw new AppException("商品分页缺少总数。",409);if(total!=null&&total!=count)throw new AppException("商品分页变化，请重新核对。",409);total=count;
   var list=d["list"] as JsonArray??throw new AppException("商品列表格式异常。",409);
   foreach(var r in list){if(Text(r,"itemSku").Trim().Equals(sku,StringComparison.OrdinalIgnoreCase)&&(shop==""||Text(r,"shopId")==shop))rows.Add(r!.DeepClone());}
   if(page*100>=total)return rows;if(list.Count==0)throw new AppException("商品分页提前结束。",409);
  }throw new AppException("商品分页超出限制。",409);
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
 public async Task<object> SaveDraft(string sku,string target,string source,IFormFile image,CancellationToken ct){
  sku=sku.Trim().ToUpperInvariant();if(!Regex.IsMatch(sku,@"^[A-Z0-9_]{1,80}$")||image.Length<=0||image.Length>2*1024*1024||image.ContentType is not "image/png" and not "image/jpeg")throw new AppException("请提供有效 SKU 和不超过 2 MB 的 JPG/PNG 主图。",400);
  await gate.WaitAsync(ct);JsonObject? state=null;string file="";
  try{
   var shops=await Stores(ct);var destination=shops.SingleOrDefault(s=>Text(s,"idStr")==target||Text(s,"id")==target)??throw new AppException("目标店铺无效。",400);
   if(source!=""&&!shops.Any(s=>Text(s,"idStr")==source||Text(s,"id")==source))throw new AppException("来源店铺无效。",400);
   if(source==target)throw new AppException("来源和目标店铺不能相同。",400);
   var number=Regex.Match(Text(destination,"name"),@"店铺\s*(\d+)").Groups[1].Value;var welcome=Welcomes.Get(number);
   var key=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target+"|"+sku)));file=Path.Combine(Root,key+".json");
   state=File.Exists(file)?JsonNode.Parse(File.ReadAllText(file))!.AsObject():new JsonObject{{"id",key},{"sku",sku},{"shopId",target}};
   void Save(string status){state["status"]=status;state["updatedAt"]=DateTimeOffset.Now.ToString("O");Persist(file,state);}
   if(Text(state,"status")=="Saved"){var existing=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(Text(state,"draftId")),ct:ct);Verify(state["before"]!,existing,state["expected"]!);return new{draftId=Text(state,"draftId"),title=Text(state,"title"),status="Saved"};}
   if((await Find(sku,target,"online",ct)).Count>0)throw new AppException("目标店铺已有在线商品，未新建草稿。",409);
   if(Text(state,"draftId")==""){
    var drafts=await Find(sku,target,"draft",ct);if(drafts.Count>1)throw new AppException("目标店铺存在多个同 SKU 草稿，请先核对。",409);
    if(drafts.Count==1)state["draftId"]=Text(drafts[0],"idStr");
    else{
     if(Text(state,"copyToken")!="")await Poll(Text(state,"copyToken"),ct);
     else{
      if(state["copyAttempted"]?.GetValue<bool>()==true)throw new AppException("上次认领结果不明，未自动重复认领，请核对草稿。",409);
      var candidates=await Find(sku,source,"online",ct);var chosen=candidates.Where(r=>Text(r,"shopId")!=target&&Text(r,"productStatus")=="active").OrderBy(r=>Text(r,"shopId")).FirstOrDefault()??throw new AppException("其他店铺未找到精确 SKU 的在售 UP 商品。",409);
      state["sourceId"]=Text(chosen,"idStr");state["copyAttempted"]=true;Save("Claiming");
      var token=await Call("/api/mercado/user-product/copy",new{id=Text(chosen,"idStr"),shopCountVoList=new[]{new{count=1,shopId=target}}},ct:ct);state["copyToken"]=token.ToString();Save("Claiming");await Poll(token.ToString(),ct);
     }
     drafts=await Find(sku,target,"draft",ct);if(drafts.Count!=1)throw new AppException("未唯一核验认领结果，请勿重复认领。",409);state["draftId"]=Text(drafts[0],"idStr");
    }Save("DraftReady");
   }
   var id=Text(state,"draftId");var current=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(id),ct:ct);
   if(Text(current,"state")!="draft"||Text(current,"shopId")!=target)throw new AppException("目标已非草稿，停止编辑。",409);
   if(state["saveAttempted"]?.GetValue<bool>()==true){Verify(state["before"]!,current,state["expected"]!);Save("Saved");return new{draftId=id,title=Text(state,"title"),status="Saved"};}
   var children=current["userProductList"]!.AsArray();if(children.Count!=1||Text(children[0],"itemSku")!=sku)throw new AppException("来源包含其他 SKU，需人工确认变体范围后再保存。",409);
   if(Text(state,"aiToken")==""){Save("GeneratingTitle");var token=await Call("/api/ai/title",new{site="Brazil",categoryId=Text(current,"categoryId"),categoryName=Text(current,"categoryPath"),charLength=0,charLengthMax=60,keyWord=TitleKeywords(Text(current,"familyName")),lang="Portuguese",platform="mercado",shopId=target,productId=id,sourceTitle=Text(current,"familyName")},ct:ct);state["aiToken"]=token.ToString();Save("GeneratingTitle");}
   if(Text(state,"title")==""){var ai=await Poll(Text(state,"aiToken"),ct);var title=JsonNode.Parse(ai["titleList"]![0]!.ToString());state["title"]=Text(title,"title_pt");if(Text(state,"title").Length is 0 or >60)throw new AppException("AI 标题长度异常。",409);Save("TitleReady");}
   if(Text(state,"imageUrl")==""){
    var sign=await Call("/api/cos/getSign",new Dictionary<string,string>{{"fileName",key+(image.ContentType=="image/png"?".png":".jpg")}},true,ct);var signed=new Uri(Text(sign,"sign"));var url=new Uri(Text(sign,"url"));
    if(Text(sign,"code")!="0"||signed.Scheme!="https"||url.Scheme!="https"||!signed.Host.EndsWith(".myqcloud.com",StringComparison.OrdinalIgnoreCase))throw new AppException("素材上传地址无效。",409);
    using var put=new HttpRequestMessage(HttpMethod.Put,signed){Content=new StreamContent(image.OpenReadStream())};put.Content.Headers.ContentType=new MediaTypeHeaderValue(image.ContentType);using var uploaded=await http.SendAsync(put,ct);if(!uploaded.IsSuccessStatusCode)throw new AppException("主图上传失败。",502);state["imageUrl"]=url.ToString();Save("ImageReady");
   }
   var expected=current.DeepClone();expected["op"]=1;expected["fmId"]=Text(current,"fmIdStr");expected["familyName"]=Text(state,"title");
   foreach(var child in expected["userProductList"]!.AsArray()){
    child!["id"]=Text(child,"idStr");var images=Text(child,"mainImage").Split('|');var replaced=new[]{Text(state,"imageUrl")}.Concat(images.Skip(1)).ToArray();child["mainImage"]=string.Join('|',replaced);child["pictures"]=System.Text.Json.JsonSerializer.Serialize(replaced.Select(url=>new{url}));if(Text(child,"upc")==""){state["barcode"]??=Barcode();child["upc"]=Text(state,"barcode");child["upcNot"]=0;}
    foreach(var item in child["itemList"]!.AsArray()){item!["id"]=Text(item,"idStr");item["description"]=ReplaceWelcome(Text(item,"description"),welcome);item["listingTypeId"]="gold_pro";item["mainImage"]=Text(child,"mainImage");}
   }
   state["before"]=current.DeepClone();state["expected"]=expected.DeepClone();state["saveAttempted"]=true;Save("Saving");await Call("/api/mercado/user-product/add",expected,ct:ct);
   var after=await Call("/api/mercado/user-product/edit?id="+Uri.EscapeDataString(id),ct:ct);Verify(current,after,expected);Save("Saved");return new{draftId=id,title=Text(state,"title"),status="Saved"};
  }catch(Exception e){if(state!=null){state["status"]="NeedsReview";state["error"]=e is AppException?e.Message:"连接中断，请先核对草稿，未自动重复提交。";Persist(file,state);}throw new AppException(e is AppException?e.Message:"连接中断，请先核对草稿后重试。",409);}finally{gate.Release();}
 }
 public void Dispose(){http.Dispose();gate.Dispose();}
}
