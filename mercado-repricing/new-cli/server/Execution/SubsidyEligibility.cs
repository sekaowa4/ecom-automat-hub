namespace Repricing.Execution;

public sealed record SubsidyCandidate(string Sku,string ItemId,string PromotionId,string Activity,
    decimal CurrentPrice,decimal SubsidyPrice,decimal CurrentNet,decimal SubsidyNet,int? ScanPage=null)
{
    public decimal NetRateChangePoints => (SubsidyNet / SubsidyPrice - CurrentNet / CurrentPrice) * 100m;
}

public static class SubsidyEligibility
{
    public static SubsidyCandidate[] Find(ZiniaoProduct product)
    {
        if(string.IsNullOrWhiteSpace(product.Sku)||string.IsNullOrWhiteSpace(product.ItemId)||
            product.SharedSkus is { Length: > 1 }||ZiniaoReadOnlyExecutor.UnderReview(product))
            return [];

        if(product.Promotions.Where(p=>p.Active).ToArray() is not [var current]||
            ZiniaoReadOnlyExecutor.Money(current.PriceText) is not decimal currentPrice||currentPrice<=0||
            ZiniaoReadOnlyExecutor.Money(current.NetAmountText??"") is not decimal currentNet||currentNet<0)
            return [];

        var candidates=new List<SubsidyCandidate>();
        foreach(var offer in product.Promotions)
        {
            if(EnrolledCampaignExecutor.Enrolled(offer)||!offer.SubsidyJoinable||
                !offer.Id.StartsWith("P-",StringComparison.Ordinal)||
                !offer.Name.Split('\n').Any(line=>line.Trim() is "由Mercado Libre承担" or "由Mercado Livre承担" or "Con aporte de Mercado Libre" or "Com aporte do Mercado Livre")||
                product.Promotions.Count(p=>p.Id==offer.Id)!=1)
                continue;

            if(ZiniaoReadOnlyExecutor.Money(offer.PriceText) is decimal price&&price>0&&price<currentPrice&&
                ZiniaoReadOnlyExecutor.Money(offer.NetAmountText??"") is decimal net&&net>=0&&net>=currentNet*0.98m)
                candidates.Add(new(product.Sku,product.ItemId,offer.Id,offer.Name,currentPrice,price,currentNet,net));
        }
        return candidates.ToArray();
    }
}
