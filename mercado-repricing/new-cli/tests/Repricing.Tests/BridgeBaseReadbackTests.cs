using System.Text.Json;
using Repricing.Execution;
namespace Repricing.Tests;

public class BridgeBaseReadbackTests
{
 const string Editor="https://vendedores.mercadolivre.com.br/anuncios/editor-massivo/test-editor?viewId=listings";
 static PriceCutPlan Plan(string sku="SKU-A",string item="456")=>new(new("123","Test","MercadoLibre-巴西"),new("123","MLB","BRL",sku,item,null,null,99,null,false,false,null),new(item,sku,"Test","R$ 100,00",[]),"",100,100,ChangeBase:true,DirectBaseOnly:true);
 sealed class Page
 {
  public string Url="about:blank";public List<string> Navigations=[],ReadEditors=[];public bool Reached=true,KeepDocument,ReportVerification;int generation;
  public Task<JsonElement> Send(string method,object args,CancellationToken ct)
  {
   var a=JsonSerializer.SerializeToElement(args);object result=new{};
   if(method=="Page.navigate"){Url=a.GetProperty("url").GetString()!;Navigations.Add(Url);if(!KeepDocument)generation++;}
   if(method=="Page.getFrameTree")result=new{frameTree=new{frame=new{url=Url,loaderId=generation.ToString()}}};
   if(method=="Runtime.evaluate"){
    var script=a.GetProperty("expression").GetString()!;object value=true;
    if(script.Contains("\"action\":\"enter\"")){Url=Editor.Replace("test-editor","test-editor-"+generation);value=new{ok=true,value=new{ready=true}};}
    else if(script.Contains("\"action\":\"inspect\""))value=new{ok=true,value=new{ready=true,url=Url}};
    else if(script.Contains("\"action\":\"verify\"")){ReadEditors.Add(Url);value=new{ok=true,value=new{ready=true,reached=Reached,priceText="R$ 99,00",url=Url,documentId=generation.ToString()}};}
    result=ReportVerification?new{result=new{value},workbenchFrame=new{url="https://vendedores.mercadolivre.com.br/totp/validation",loaderId="verification"}}:(object)new{result=new{value}};
   }
   return Task.FromResult(JsonSerializer.SerializeToElement(result));
  }
 }
 [Fact] public async Task TwoReadbacksUseNewEditorSessionsRatherThanStaleSavedBatch()
 {
  var page=new Page();await using var session=ReadOnlyCdp.OpenBridge("owned",page.Send);var plan=Plan();
  await session.PrepareBaseAsync(plan,default);page.Navigations.Clear();
  Assert.True(await session.VerifyBaseAsync(plan,default));Assert.True(await session.VerifyBaseAsync(plan,default));
  Assert.Equal(2,page.Navigations.Count);Assert.All(page.Navigations,u=>Assert.Contains("/anuncios?page=1",u));
  Assert.Equal(2,page.ReadEditors.Distinct().Count());
 }
 [Theory]
 [InlineData("SKU-B","456","123")]
 [InlineData("SKU-A","789","123")]
 [InlineData("SKU-A","456","999")]
 public async Task AnotherSkuItemOrStoreDoesNotReusePreviousEditor(string sku,string item,string store)
 {
  var page=new Page();await using var session=ReadOnlyCdp.OpenBridge("owned",page.Send);
  await session.PrepareBaseAsync(Plan(),default);page.Navigations.Clear();
  var plan=Plan(sku,item);plan=plan with{Store=plan.Store with{Id=store}};
  await session.VerifyBaseAsync(plan,default);
  Assert.Contains(page.Navigations,u=>u.Contains("/anuncios?page=1")&&u.EndsWith("search="+sku));
 }
 [Fact] public async Task CachedAddressDoesNotTurnWrongPriceIntoSuccess()
 {
  var page=new Page();await using var session=ReadOnlyCdp.OpenBridge("owned",page.Send);var plan=Plan();
  await session.PrepareBaseAsync(plan,default);page.Reached=false;
  Assert.False(await session.VerifyBaseAsync(plan,default));
 }
 [Fact] public async Task NavigationWithoutNewDocumentCannotCountAsIndependentReadback()
 {
  var page=new Page();await using var session=ReadOnlyCdp.OpenBridge("owned",page.Send);var plan=Plan();
  await session.PrepareBaseAsync(plan,default);page.KeepDocument=true;
  using var timeout=new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>session.VerifyBaseAsync(plan,timeout.Token));
 }
 [Fact] public async Task AtomicFrameMetadataStillStopsWhenEvaluationEntersVerification()
 {
  var page=new Page{ReportVerification=true};await using var session=ReadOnlyCdp.OpenBridge("owned",page.Send);
  await Assert.ThrowsAsync<AppException>(()=>session.Evaluate("true",default));
 }
}
