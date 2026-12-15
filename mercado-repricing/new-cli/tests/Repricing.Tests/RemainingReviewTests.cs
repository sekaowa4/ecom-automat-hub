using Repricing.Execution;
namespace Repricing.Tests;
public class RemainingReviewTests
{
    static PriceInput Input(string? promotion=null)=>new("1","MLB","BRL","SKU","123",null,promotion,80,null,true,false,null,"提价");
    sealed class Client:IZiniaoPriceCutClient
    {
        public ZiniaoProduct Product=new("123","SKU","商品","R$ 100",[new("P-1","补贴","激活","R$ 70",true,false,NetAmountText:"R$ 60"),new("C-1","普通一","","R$ 95",false,false,Joinable:true),new("C-2","普通二","","R$ 95",false,false,Joinable:true)]);
        public List<string> Calls=[];
        public Task<ZiniaoStore[]> StoresAsync(CancellationToken ct)=>Task.FromResult(new[]{new ZiniaoStore("1","店铺","MercadoLibre-巴西")});
        public Task<ZiniaoProduct[]> ReadAsync(ZiniaoStore s,PriceInput i,CancellationToken ct){Calls.Add("read");return Task.FromResult(new[]{Product});}
        public Task<decimal?> PreviewNetAsync(PriceCutPlan p,CancellationToken ct)=>Task.FromResult<decimal?>(65m);
        public Task PrepareAsync(PriceCutPlan p,CancellationToken ct){Calls.Add("prepare:"+p.PromotionId);return Task.CompletedTask;}
        public Task SubmitAsync(PriceCutPlan p,CancellationToken ct){Calls.Add("save:"+p.PromotionId);Product=Product with{Promotions=Product.Promotions.Select(x=>x.Id==p.PromotionId?x with{PriceText="R$ 80",Status="已预约",Editable=true,Joinable=false}:x).ToArray()};return Task.CompletedTask;}
        public Task<ZiniaoProduct> VerifyAsync(PriceCutPlan p,CancellationToken ct)=>Task.FromResult(Product);
    }
    static Task<ExecutionResult> Run(Client c,string? promotion=null,PriceCutPlan? previous=null,Action<PriceCutPlan>? save=null)=>new ZiniaoPriceCutExecutor(c).ExecuteAsync(Input(promotion),save??(_=>{}),default,previous,allowIncrease:true,allowBaseChange:true,incomePriority:true);
    [Fact] public async Task ReadOnlySubsidyDoesNotBlockTwoUnjoinedOrdinaryCampaigns()
    {
        var c=new Client();var split=await Run(c);Assert.Equal(new[]{"P-1","C-1","C-2"},split.SplitInputs!.Select(x=>x.PromotionId));
        Assert.Equal(RowStatus.Skipped,(await Run(c,"P-1")).Status);
        Assert.Equal(RowStatus.Succeeded,(await Run(c,"C-1")).Status);Assert.Equal(RowStatus.Succeeded,(await Run(c,"C-2")).Status);
        Assert.Equal(new[]{"save:C-1","save:C-2"},c.Calls.Where(x=>x.StartsWith("save:")));Assert.True(c.Product.Promotions.Single(x=>x.Id=="P-1").Active);
    }
    [Fact] public async Task ReadOnlySubsidyStillSplitsExistingReservationWithoutJoiningAnotherOffer()
    {
        var c=new Client();c.Product=c.Product with{Promotions=c.Product.Promotions.Select(x=>x.Id=="C-1"?x with{Status="已预约",Editable=true,Joinable=false}:x).ToArray()};
        Assert.Equal(new[]{"P-1","C-1"},(await Run(c)).SplitInputs!.Select(x=>x.PromotionId));
    }
    [Fact] public async Task ReportingResumeReadsTwiceAndNeverSubmitsAgain()
    {
        var c=new Client();PriceCutPlan? saved=null;Assert.Equal(RowStatus.Succeeded,(await Run(c,"C-1",save:p=>saved=p)).Status);c.Calls.Clear();
        Assert.Equal(RowStatus.Succeeded,(await Run(c,"C-1",saved)).Status);Assert.DoesNotContain(c.Calls,x=>x.StartsWith("save:"));Assert.True(c.Calls.Count(x=>x=="read")>=3);
    }
    [Fact] public async Task ScheduledSaveThatBecameActiveAtTargetIsReconciledWithoutAnotherSave()
    {
        var c=new Client();var original=c.Product with{Promotions=[c.Product.Promotions[0],new("C-1","普通一","已预约","R$ 75",false,true)]};
        var plan=new PriceCutPlan(new("1","店铺","MercadoLibre-巴西"),Input("C-1"),original,"C-1",75,100,Stage:"scheduled-edit");
        c.Product=original with{Promotions=[new("C-1","普通一","激活","R$ 80",true,true)]};
        Assert.Equal(RowStatus.Succeeded,(await Run(c,"C-1",plan)).Status);Assert.DoesNotContain(c.Calls,x=>x.StartsWith("save:"));
    }
    [Theory][InlineData(false)][InlineData(true)] public async Task FormerSubsidyIsNotRejoinedWhenOrdinaryTargetIsAlreadyActive(bool missing)
    {
        var c=new Client();c.Product=c.Product with{Promotions=missing?[new("C-1","普通一","激活","R$ 80",true,true)]:[new("P-1","补贴","","R$ 70",false,false),new("C-1","普通一","激活","R$ 80",true,true)]};
        var result=await Run(c,"P-1");Assert.Equal("subsidy-displaced",result.Checkpoint);Assert.Equal(RowStatus.Skipped,result.Status);Assert.DoesNotContain(c.Calls,x=>x.StartsWith("save:"));
    }

}
