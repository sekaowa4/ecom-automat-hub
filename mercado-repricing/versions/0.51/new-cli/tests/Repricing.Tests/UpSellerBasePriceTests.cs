using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Repricing.Dashboard;
using Repricing.Execution;
using Repricing.Move;
namespace Repricing.Tests;
public sealed class UpSellerBasePriceTests {
 sealed class Platform:HttpMessageHandler {
  public bool Catalog,OfflineCatalog; public bool Disconnect; public decimal Price=79;public int Writes,Syncs;public bool Lost,Reject,SyncFailed,Stale;public string Item="MLB456";public decimal Discount;public bool Shared,WithTiers,ChangeTierRule,BadTierAmount;
  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct){
   JsonNode data;switch(r.RequestUri!.AbsolutePath){
    case "/api/shop/platform-list":data=JsonNode.Parse("""{"mercado":[{"id":8,"name":"Meli 店铺9"}]}""")!;break;
    case "/api/mercado/user-product/index" when Catalog:
     data=JsonNode.Parse("""{"total":0,"list":[]}""")!;break;
    case "/api/mercado/product/index":
     if(!Catalog){data=JsonNode.Parse("""{"total":0,"list":[]}""")!;break;}
     Assert.Contains("searchAllItemType=true",await r.Content!.ReadAsStringAsync(ct));
     if(OfflineCatalog && !(await r.Content!.ReadAsStringAsync(ct)).Contains("state=offline")){data=new JsonObject{{"total",0},{"list",new JsonArray()}};break;}
     goto case "/api/mercado/user-product/index";
    case "/api/mercado/user-product/index":data=new JsonObject{{"total",1},{"list",new JsonArray(new JsonObject{{"catalogListing",Catalog},{"idStr","offer"},{"shopId",8},{"itemId",Item},{"itemSku","SKU"},{"currencyId","BRL"},{"siteId","BR"},{"productStatus",OfflineCatalog?"paused":"active"},{"userProductId","UP1"},{"hasVariation",Shared?1:0},{"price",Stale?79:Price},{"basePrice",Stale?79:Price},{"discountPrice",Discount},{"wholesalePriceInfoList",WithTiers?new JsonArray(new JsonObject{{"id","tier"},{"minPurchaseUnit",10},{"currencyId","BRL"},{"percentage",ChangeTierRule&&Writes>0?2:1},{"amount",BadTierAmount&&Writes>0?1:decimal.Round(Price*.99m,2,MidpointRounding.AwayFromZero)}}):null}})}};break;
    case "/api/mercado/product/sync":
     if(Disconnect && Writes>0)throw new HttpRequestException("lost");
     Syncs++;data=JsonValue.Create("sync")!;break;
    case "/api/check-process":data=JsonNode.Parse(SyncFailed?"""{"processMsg":{"code":1,"data":{"successList":[],"failList":[{"id":"offer"}]}}}""":"""{"processMsg":{"code":1,"data":{"successList":[{"id":"offer","code":0}],"failList":[]}}}""")!;break;
    case "/api/mercado/product/edit-online-price":Writes++;var body=JsonNode.Parse(await r.Content!.ReadAsStringAsync(ct))!;Assert.Equal("offer",body["idList"]![0]!.ToString());Assert.Equal(3,body.AsObject().Count);if(!Reject)Price=body["value"]!.GetValue<decimal>();if(Lost)throw new HttpRequestException("lost");data=new JsonObject();break;
    default:throw new Exception(r.RequestUri.AbsolutePath);
   }return new(HttpStatusCode.OK){Content=new StringContent(new JsonObject{{"code",0},{"data",data}}.ToJsonString())};
  }
 }
 [Theory]
 [InlineData(false)]
 [InlineData(true)]
 public async Task CatalogFallbackSyncsExactListingWithoutEditing(bool offline){
  using var f=new Fixture();
  f.P.Catalog=true;
  f.P.OfflineCatalog=offline;
  f.P.Discount=65;
  var price=await f.Move.ReadSyncedPrice("店铺9",new("store","MLB","BRL","SKU","456",null,null,65,null,false,false,null),"456",default);
  Assert.Equal(65m,price.Current);
  Assert.Equal(1,f.P.Syncs);
  Assert.Equal(0,f.P.Writes);
 }
 [Fact] public async Task ConnectionLostAfterSaveQueuesReadOnlyRecovery(){
  using var fixture=new Fixture();
  fixture.P.Disconnect=true;
  var failed=await fixture.Run();
  Assert.Equal("连接失败",failed.RetryReason);
  fixture.P.Disconnect=false;
  Assert.Equal(RowStatus.Succeeded,(await fixture.Run()).Status);
  Assert.Equal(1,fixture.P.Writes);
 }
 sealed class Fixture:IDisposable {
  readonly string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString());readonly UpSellerDashboard dashboard;public Platform P=new();public UpSellerMove Move;public PriceCutPlan? Plan;
  public Fixture(){Directory.CreateDirectory(root);File.WriteAllText(Path.Combine(root,".upseller_cookie.txt"),"synthetic-only");var c=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"DataDirectory",root},{"Dashboard:DailyDirectory",root}}).Build();dashboard=new(c);Move=new(dashboard,c,new HttpClient(P));}
  public Task<ExecutionResult> Run()=>Move.ExecuteBasePrice(new("store","Spartantech 店铺9-子账号","MercadoLibre-巴西"),new("store","MLB","BRL","SKU","456",null,null,78.98m,null,false,false,"仅改原价"),p=>{Assert.Equal(p.BasePrice,ZiniaoReadOnlyExecutor.Money(p.Product.BasePriceText));Plan=p;},Plan,CancellationToken.None);
  public void Dispose(){Move.Dispose();dashboard.Dispose();Directory.Delete(root,true);}
 }
 [Fact] public async Task SavesOnceAndRequiresTwoCompletedFreshSyncs(){using var f=new Fixture();var r=await f.Run();Assert.Equal(RowStatus.Succeeded,r.Status);Assert.Equal(1,f.P.Writes);Assert.Equal(3,f.P.Syncs);Assert.Equal(78.98m,r.Observation!.CurrentPrice);Assert.Equal(RowStatus.Succeeded,(await f.Run()).Status);Assert.Equal(1,f.P.Writes);}
 [Fact] public async Task LostResponseIsReadBackWithoutResubmission(){using var f=new Fixture();f.P.Lost=true;Assert.Equal(RowStatus.Succeeded,(await f.Run()).Status);Assert.Equal(1,f.P.Writes);}
 [Fact] public async Task StalePriceCannotSucceedOrResubmit(){using var f=new Fixture();f.P.Stale=true;Assert.Equal(RowStatus.NeedsReview,(await f.Run()).Status);await f.Run();Assert.Equal(1,f.P.Writes);}
 [Fact] public async Task PlatformRecomputesTierAmountsWithoutChangingDiscountRules(){using var f=new Fixture();f.P.WithTiers=true;Assert.Equal(RowStatus.Succeeded,(await f.Run()).Status);Assert.Equal(1,f.P.Writes);}
 [Theory][InlineData(true,false)][InlineData(false,true)]public async Task ChangedTierRulesOrIncorrectDerivedAmountsCannotSucceed(bool rule,bool amount){using var f=new Fixture();f.P.WithTiers=true;f.P.ChangeTierRule=rule;f.P.BadTierAmount=amount;Assert.Equal(RowStatus.NeedsReview,(await f.Run()).Status);Assert.Equal(1,f.P.Writes);}
 [Fact] public async Task FailedSyncCannotWrite(){using var f=new Fixture();f.P.SyncFailed=true;Assert.Equal(RowStatus.NeedsReview,(await f.Run()).Status);Assert.Equal(0,f.P.Writes);}
 [Fact] public async Task RejectedOrUnappliedWriteCannotSucceedOrReplay(){using var f=new Fixture();f.P.Reject=true;Assert.Equal(RowStatus.NeedsReview,(await f.Run()).Status);Assert.Equal(RowStatus.NeedsReview,(await f.Run()).Status);Assert.Equal(1,f.P.Writes);}
 [Fact] public async Task CheckpointFailurePreventsTheWrite(){using var f=new Fixture();await Assert.ThrowsAsync<IOException>(()=>f.Move.ExecuteBasePrice(new("store","店铺9","MercadoLibre-巴西"),new("store","MLB","BRL","SKU","456",null,null,78.98m,null,false,false,"仅改原价"),_=>throw new IOException("disk unavailable"),null,default));Assert.Equal(0,f.P.Writes);}
 [Theory][InlineData("MLB999",0,false)][InlineData("MLB456",2,false)][InlineData("MLB456",0,true)]public async Task UnsafeIdentityPromotionOrSharedVariantCannotWrite(string item,decimal discount,bool shared){using var f=new Fixture();f.P.Item=item;f.P.Discount=discount;f.P.Shared=shared;Assert.Equal(RowStatus.NeedsReview,(await f.Run()).Status);Assert.Equal(0,f.P.Writes);}
 [Fact] public async Task AlreadyTargetStillSyncsTwiceWithoutWriting(){using var f=new Fixture();f.P.Price=78.98m;Assert.Equal(RowStatus.Skipped,(await f.Run()).Status);Assert.Equal(0,f.P.Writes);Assert.Equal(2,f.P.Syncs);}
}
