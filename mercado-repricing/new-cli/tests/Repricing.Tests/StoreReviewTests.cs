using Repricing.Execution;

namespace Repricing.Tests;

public class StoreReviewTests
{
    static readonly PriceInput Input=new("1","MLB","BRL","SKU","123",null,"C-1",80,null,false,false,null);
    static readonly ZiniaoProduct Original=new("123","SKU","test","R$ 100,00",
        [new("C-1","Promo","Active","R$ 75,00",true)]);
    static readonly PriceCutPlan Plan=new(new("1","shop","MLB"),Input,Original,"C-1",75,100);
    static readonly ExecutionResult Review=new(RowStatus.NeedsReview,"回读","UpSeller 未匹配","upseller-price-review");

    [Fact]
    public void OnlyExactActiveTargetCanConfirmEffectivePrice()
    {
        var current=Original with {Promotions=[Original.Promotions[0] with {PriceText="R$ 80,00"}]};
        Assert.Equal(RowStatus.Succeeded,StoreReview.Compare(Review,Plan,[current]).Status);
        Assert.Equal(RowStatus.NeedsReview,StoreReview.Compare(Review,Plan,[current,current]).Status);
        Assert.Equal(RowStatus.NeedsReview,StoreReview.Compare(Review,Plan,[current with {Sku="other"}]).Status);
        Assert.Equal(RowStatus.NeedsReview,StoreReview.Compare(Review,Plan,[Original]).Status);
        Assert.Equal(RowStatus.NeedsReview,StoreReview.Compare(Review,Plan,[current with {BasePriceText="R$ 120,00"}]).Status);
    }

    [Fact]
    public void MatchingCurrentSubsidyPriceStillRequiresNetComparison()
    {
        var scheduled=Plan with {Stage="scheduled-edit"};
        Assert.True(StoreReview.RequiresCampaignCheck(scheduled,72m,72m));
        var current=Original with {Promotions=[new("C-1","Promo","已预约","R$ 80,00",false,NetAmountText:"R$ 60,00"),
            new("P-2","Other","Active","R$ 72,00",true,NetAmountText:"R$ 62,00")]};
        var result=StoreReview.Compare(Review,scheduled,[current]);
        Assert.Equal("subsidy-income-kept",result.Checkpoint);
        Assert.Equal(RowStatus.Skipped,result.Status);
        Assert.Contains("2.00",result.Message);
    }

    [Fact]
    public void ScheduledOfferDoesNotConfirmEffectivePrice()
    {
        var current=Original with {Promotions=[new("C-1","Promo","已预约","R$ 80,00",false),
            new("P-2","Other","Active","R$ 72,00",true)]};
        var result=StoreReview.Compare(Review,Plan,[current]);
        Assert.Equal(RowStatus.NeedsReview,result.Status);
        Assert.Contains("已预约",result.Message);
        Assert.Contains("P-2",result.Message);
        Assert.Equal(72m,result.Observation!.CurrentPrice);
    }
}
