namespace Repricing.Execution;

public sealed class SubsidyEnrollmentExecutor(IZiniaoPriceCutClient client)
{
    public static bool AlreadyEnrolled(ZiniaoProduct product,SubsidyCandidate offer)=>
        product.ItemId==offer.ItemId&&product.Sku==offer.Sku&&
        product.Promotions.Count(p=>p.Id==offer.PromotionId&&EnrolledCampaignExecutor.Enrolled(p)&&
            ZiniaoReadOnlyExecutor.Money(p.PriceText)==offer.SubsidyPrice)==1;

    public async Task<bool> EnrollAsync(ZiniaoStore store,PriceInput input,SubsidyCandidate expected,
        Action<PriceCutPlan> recordBeforeSubmit,CancellationToken ct,Action<SubsidyCandidate> useOffer,
        Func<int,bool,CancellationToken,Task<ZiniaoProduct[]>>? readPage=null)
    {
        if(input.Sku!=expected.Sku||input.ItemId!=expected.ItemId||input.Site!="MLB"||input.Currency!="BRL")
            throw new AppException("补贴报名商品绑定不符。",409);

        var product=await ReadPage(false)??await ReadExact();
        if(AlreadyEnrolled(product,expected))return true;
        var freshOffer=SubsidyEligibility.Find(product).SingleOrDefault(c=>c.PromotionId==expected.PromotionId);
        if(freshOffer==null&&expected.ScanPage!=null)
        {
            product=await ReadExact();
            if(AlreadyEnrolled(product,expected))return true;
            freshOffer=SubsidyEligibility.Find(product).SingleOrDefault(c=>c.PromotionId==expected.PromotionId);
        }
        if(freshOffer==null||ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is not decimal basePrice)
            throw new AppException("原活动已不可报名或最新售价、净收不符合规则。",409);
        freshOffer=freshOffer with{ScanPage=expected.ScanPage};
        useOffer(freshOffer);
        var plan=new PriceCutPlan(store,input with{TargetPrice=freshOffer.SubsidyPrice},product,
            freshOffer.PromotionId,freshOffer.CurrentPrice,basePrice,Join:true,Stage:"subsidy-enroll");
        await client.PrepareAsync(plan,ct);
        recordBeforeSubmit(plan);
        await client.SubmitAsync(plan,ct);
        var fresh=await ReadPage(true);
        if(fresh==null||!AlreadyEnrolled(fresh,freshOffer))fresh=await ReadExact();
        return ZiniaoReadOnlyExecutor.Money(fresh.BasePriceText)==basePrice&&AlreadyEnrolled(fresh,freshOffer);

        async Task<ZiniaoProduct?> ReadPage(bool refresh)
        {
            if(expected.ScanPage is not int page||readPage==null)return null;
            var matches=(await readPage(page,refresh,ct)).Where(p=>p.ItemId==input.ItemId&&p.Sku==input.Sku).ToArray();
            return matches is [var row]&&row.SharedSkus is not {Length:>1}&&!ZiniaoReadOnlyExecutor.UnderReview(row)?row:null;
        }

        async Task<ZiniaoProduct> ReadExact()
        {
            var rows=(await client.ReadAsync(store,input,ct))
                .Where(p=>p.ItemId==expected.ItemId&&p.Sku==expected.Sku).ToArray();
            if(rows.Length!=1||rows[0].SharedSkus is {Length:>1}||ZiniaoReadOnlyExecutor.UnderReview(rows[0]))
                throw new AppException("补贴报名回读商品未唯一匹配。",409);
            return rows[0];
        }
    }
}
