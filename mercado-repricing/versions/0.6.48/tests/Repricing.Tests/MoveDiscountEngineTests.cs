using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Repricing.Dashboard;
using Repricing.Move;
namespace Repricing.Tests;
public sealed class MoveDiscountEngineTests {
 sealed class Platform:HttpMessageHandler {
  public JsonObject Target=new(){["idStr"]="offer",["itemId"]="MLB_TEST",["itemSku"]="SKU",["shopId"]="8",["state"]="online",["productStatus"]="active",["currencyId"]="BRL",["price"]=129,["originalPrice"]=129};
  public decimal SourcePrice=39.9m;public int Writes,PriceWrites;public bool LoseResponse,Reject,HideReadback;public Dictionary<string,string> Submitted=[];
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct){JsonNode data;
   if(request.RequestUri!.AbsolutePath=="/api/mercado/user-product/index"){
    var fields=Parse(await request.Content!.ReadAsStringAsync(ct));JsonNode row=fields["shopIds"]=="1"?new JsonObject{{"idStr","source"},{"itemId","MLB_SOURCE"},{"itemSku","SKU"},{"shopId","1"},{"currencyId","BRL"},{"discountPrice",SourcePrice}}:Target.DeepClone();
    if(HideReadback&&fields["shopIds"]=="8"){row["discountPrice"]=null;row["promotionStartDate"]=null;row["promotionFinishDate"]=null;}
    data=new JsonObject{{"total",1},{"list",new JsonArray(row)}};
   }else if(request.RequestUri.AbsolutePath=="/api/mercado/product/edit-online-price"){
    PriceWrites++;var body=JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;Assert.Equal("offer",body["idList"]![0]!.ToString());Assert.Equal(0,body["type"]!.GetValue<int>());Assert.Null(body["mshopValue"]);Assert.Null(body["quantity"]);if(Reject)return Response(new JsonObject{{"code",-1},{"msg","fixture rejected"}});Target["price"]=body["value"]!.DeepClone();if(LoseResponse){LoseResponse=false;throw new HttpRequestException("synthetic lost price response");}data=new JsonObject();
   }else if(request.RequestUri.AbsolutePath=="/api/mercado/product/create-promotion"){
    Writes++;Submitted=Parse(await request.Content!.ReadAsStringAsync(ct));Assert.Equal("offer",Submitted["id"]);Assert.False(Submitted.ContainsKey("topDealPrice"));
    if(Reject)return Response(new JsonObject{{"code",-1},{"msg","fixture rejected"}});
    Target["discountPrice"]=decimal.Parse(Submitted["dealPrice"],System.Globalization.CultureInfo.InvariantCulture);Target["promotionStartDate"]=Submitted["promotionStartDate"];Target["promotionFinishDate"]=Submitted["promotionFinishDate"];
    if(LoseResponse){LoseResponse=false;throw new HttpRequestException("synthetic lost response");}data=new JsonObject();
   }else throw new Exception("Unexpected mutation or read: "+request.RequestUri.AbsolutePath);
   return Response(new JsonObject{{"code",0},{"data",data}});
  }
  static Dictionary<string,string> Parse(string form)=>form.Split('&').Select(p=>p.Split('=',2)).ToDictionary(p=>Uri.UnescapeDataString(p[0]),p=>Uri.UnescapeDataString(p[1].Replace('+',' ')));
  static HttpResponseMessage Response(JsonNode n)=>new(HttpStatusCode.OK){Content=new StringContent(n.ToJsonString())};
 }
 sealed class Fixture:IDisposable {
  public string Root=Path.Combine(Path.GetTempPath(),"move-discount-"+Guid.NewGuid().ToString("N"));public Platform Platform=new();public UpSellerMove Engine;readonly UpSellerDashboard dashboard;
  public MoveQueueTask Task=new(){Sku="SKU",Target="8",Status="Published",DraftId="offer",ItemId="MLB_TEST",Source=new("source","1","来源店",["SKU"])};
  public Fixture(){Directory.CreateDirectory(Path.Combine(Root,"move"));File.WriteAllText(Path.Combine(Root,".upseller_cookie.txt"),"synthetic-test-only");var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"DataDirectory",Root},{"Dashboard:DailyDirectory",Root}}).Build();dashboard=new(config);Engine=new(dashboard,config,new HttpClient(Platform));var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("8|SKU")));File.WriteAllText(Path.Combine(Root,"move",key+".json"),"""{"expected":{"userProductList":[{"itemSku":"SKU","itemList":[{"idStr":"offer"}]}]}}""");}
  public Task<MoveDiscountResult> Apply(MoveDiscountSettings? settings=null)=>Engine.ApplyDiscount(Task,settings??new(),_=>{},CancellationToken.None);
  public void Dispose(){Engine.Dispose();dashboard.Dispose();Directory.Delete(Root,true);}
 }
 [Theory] [InlineData(false,"None",0,39.9)] [InlineData(true,"Subtract",5,34.9)] [InlineData(true,"Percent",90,35.91)] public async Task SetsExactSourceBasedPriceWith14DayWindow(bool preferential,string mode,decimal value,decimal expected){using var f=new Fixture();var settings=new MoveDiscountSettings(preferential,mode,value);var r=await f.Apply(settings);Assert.Equal("Applied",r.Status);Assert.Equal(expected,r.DealPrice);Assert.Equal(13,DateOnly.Parse(r.EndDate).DayNumber-DateOnly.Parse(r.StartDate).DayNumber);Assert.Equal(129, f.Platform.Target["price"]!.GetValue<int>());Assert.Equal("Applied",(await f.Apply(settings)).Status);Assert.Equal(1,f.Platform.Writes);}
 [Theory] [InlineData(false,"None",0,39.9)] [InlineData(true,"Subtract",1,38.9)] [InlineData(true,"Percent",90,35.91)] public async Task NewStoreChangesOnlyListingPrice(bool preferential,string mode,decimal value,decimal expected){using var f=new Fixture();var settings=new MoveDiscountSettings(preferential,mode,value,true);var result=await f.Apply(settings);Assert.Equal("Applied",result.Status);Assert.Equal("DirectPrice",result.Mode);Assert.Equal(expected,result.DealPrice);Assert.Equal("",result.StartDate);Assert.Equal("",result.EndDate);Assert.Equal(expected,f.Platform.Target["price"]!.GetValue<decimal>());Assert.Null(f.Platform.Target["discountPrice"]);Assert.Equal(0,f.Platform.Writes);Assert.Equal(1,f.Platform.PriceWrites);Assert.Equal("Applied",(await f.Apply(settings)).Status);Assert.Equal(1,f.Platform.PriceWrites);}
 [Fact] public async Task DirectPriceLostResponseDoesNotDuplicateWrites(){using var f=new Fixture();f.Platform.LoseResponse=true;var settings=new MoveDiscountSettings(true,"Subtract",1,true);Assert.Equal("Applied",(await f.Apply(settings)).Status);Assert.Equal("Applied",(await f.Apply(settings)).Status);Assert.Equal(1,f.Platform.PriceWrites);Assert.Equal(0,f.Platform.Writes);}
 [Fact] public async Task DirectPriceDoesNotOverwriteExistingPromotion(){using var f=new Fixture();f.Platform.Target["discountPrice"]=29m;await Assert.ThrowsAsync<Repricing.AppException>(()=>f.Apply(new(true,"Subtract",1,true)));Assert.Equal(0,f.Platform.PriceWrites);}
 [Fact] public async Task NewStoreCanUsePriceBeyondPromotionDiscountLimits(){using var f=new Fixture();f.Platform.SourcePrice=20;var result=await f.Apply(new(true,"Subtract",1,true));Assert.Equal(19,result.DealPrice);Assert.Equal("Applied",result.Status);}
 [Fact] public async Task MissingSourceDiscountIsSkippedWithoutWrites(){using var f=new Fixture();f.Platform.SourcePrice=0;Assert.Equal("Skipped",(await f.Apply()).Status);Assert.Equal(0,f.Platform.Writes);}
 [Fact] public async Task LostResponseIsVerifiedWithoutDuplicateSubmission(){using var f=new Fixture();f.Platform.LoseResponse=true;Assert.Equal("Applied",(await f.Apply()).Status);Assert.Equal("Applied",(await f.Apply()).Status);Assert.Equal(1,f.Platform.Writes);}
 [Fact] public async Task UnconfirmedReadbackIsNotReportedAsSuccess(){using var f=new Fixture();f.Platform.HideReadback=true;Assert.Equal("NeedsReview",(await f.Apply()).Status);Assert.Equal("NeedsReview",(await f.Apply()).Status);Assert.Equal(1,f.Platform.Writes);}
 [Fact] public async Task ExistingOtherDiscountIsNotOverwritten(){using var f=new Fixture();f.Platform.Target["discountPrice"]=29.9m;await Assert.ThrowsAsync<Repricing.AppException>(()=>f.Apply());Assert.Equal(0,f.Platform.Writes);}
 [Fact] public async Task RejectDoesNotTurnIntoBlindResubmission(){using var f=new Fixture();f.Platform.Reject=true;Assert.Equal("NeedsReview",(await f.Apply()).Status);Assert.Equal("NeedsReview",(await f.Apply()).Status);Assert.Equal(1,f.Platform.Writes);Assert.Equal("Published",f.Task.Status);}
 [Fact] public async Task IdentityMismatchStopsBeforeWrite(){using var f=new Fixture();f.Platform.Target["itemId"]="MLB_OTHER";await Assert.ThrowsAsync<Repricing.AppException>(()=>f.Apply());Assert.Equal(0,f.Platform.Writes);}
 [Fact] public async Task DifferentRetryPolicyCannotReplaceFrozenPlan(){using var f=new Fixture();await f.Apply();await Assert.ThrowsAsync<Repricing.AppException>(()=>f.Apply(new(true,"Subtract",5)));Assert.Equal(1,f.Platform.Writes);}
}
