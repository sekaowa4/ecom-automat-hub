namespace Repricing.Execution;

public static class BoundCampaignReadback
{
    static string Name(string value)=>System.Text.RegularExpressions.Regex.Replace(value,@"\s+","").ToUpperInvariant();
    public static bool Reached(PriceCutPlan plan,ZiniaoProduct current)
    {
        if(!PriceReadback.SameIdentity(plan,current)||ZiniaoReadOnlyExecutor.UnderReview(current)||ZiniaoReadOnlyExecutor.Money(current.BasePriceText)!=plan.BasePrice)return false;
        var selected=current.Promotions.Where(p=>p.Id==plan.PromotionId&&p.Id.StartsWith("C-",StringComparison.Ordinal)&&EnrolledCampaignExecutor.Enrolled(p)).ToArray();
        var original=plan.Product.Promotions.SingleOrDefault(p=>p.Id==plan.PromotionId);
        if(selected.Length!=1||original==null||Name(original.Name)!=Name(selected[0].Name)||ZiniaoReadOnlyExecutor.Money(selected[0].PriceText)!=plan.Input.TargetPrice)return false;
        var expected=plan.Product.Promotions.Where(p=>p.Id!=plan.PromotionId&&p.Id.StartsWith("C-",StringComparison.Ordinal)&&EnrolledCampaignExecutor.Enrolled(p)).ToArray();
        var actual=current.Promotions.Where(p=>p.Id!=plan.PromotionId&&p.Id.StartsWith("C-",StringComparison.Ordinal)&&EnrolledCampaignExecutor.Enrolled(p)).ToArray();
        if(expected.Length!=actual.Length||expected.Any(p=>actual.Count(x=>x.Id==p.Id&&Name(x.Name)==Name(p.Name)&&ZiniaoReadOnlyExecutor.Money(x.PriceText)==ZiniaoReadOnlyExecutor.Money(p.PriceText))!=1))return false;
        if(selected[0].Active)return current.Promotions.Where(p=>p.Active).ToArray() is [var active]&&active.Id==selected[0].Id;
        var oldActive=plan.Product.Promotions.Where(p=>p.Active).Select(p=>(p.Id,ZiniaoReadOnlyExecutor.Money(p.PriceText))).OrderBy(p=>p.Id).ToArray();
        var newActive=current.Promotions.Where(p=>p.Active).Select(p=>(p.Id,ZiniaoReadOnlyExecutor.Money(p.PriceText))).OrderBy(p=>p.Id).ToArray();
        return oldActive.SequenceEqual(newActive);
    }
}
