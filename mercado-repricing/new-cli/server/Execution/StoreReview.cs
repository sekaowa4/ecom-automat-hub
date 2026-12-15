namespace Repricing.Execution;

public static class StoreReview
{
    public static bool RequiresCampaignCheck(PriceCutPlan? plan,decimal actual,decimal expected)=>
        actual!=expected || plan is {Stage:"scheduled-edit" or "ordinary-report"} && actual!=plan.Input.TargetPrice;

    public static async Task<ExecutionResult> ReadAsync(IZiniaoReader reader,ExecutionResult review,
        PriceCutPlan plan,CancellationToken ct)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(75));
        try
        {
            if(plan.Input.Store!=plan.Store.Id && plan.Input.Store!=plan.Store.Name)
                return review with {Message=review.Message+" 店铺与原记录不一致。"};
            var input=plan.Input with {ItemId=plan.Product.ItemId};
            var rows=await reader.ReadAsync(plan.Store,input,limit.Token);
            return Compare(review,plan,rows);
        }
        catch(VerificationRequiredException){throw;}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception e) when(e is AppException or OperationCanceledException or HttpRequestException
            or IOException or InvalidOperationException or System.Text.Json.JsonException or System.Net.WebSockets.WebSocketException)
        {
            var reason=TransientRetry.FromException(e);
            var detail=e is AppException ? e.Message : reason??e.GetType().Name;
            return review with {Message=review.Message+" 店铺只读复核失败："+detail,
                RetryReason=reason,Retryable=reason!=null};
        }
    }

    public static ExecutionResult Compare(ExecutionResult review,PriceCutPlan plan,ZiniaoProduct[] rows)
    {
        var matches=rows.Where(p=>p.Sku==plan.Input.Sku && PriceReadback.SameIdentity(plan,p)).ToArray();
        if(matches.Length!=1)
            return review with {Message=review.Message+" 店铺复核未唯一匹配原商品和 SKU。"};
        var product=matches[0];
        if(ZiniaoReadOnlyExecutor.Paused(product))return review with {Message=review.Message+" 原商品已暂停销售，停止操作。"};
        var observed=PriceReadback.Observe(plan,product);
        var active=product.Promotions.Where(p=>p.Active).ToArray();
        var live=active.Length==0?"无生效活动":string.Join("、",active.Select(p=>$"{p.Id} {p.PriceText}"));
        var message=review.Message+$" 店铺复核原价 {product.BasePriceText}，生效活动 {live}。";
        if(plan.ChangeBase)
            return review with {Observation=observed,Message=message+" 原价及其他价格规则仍须 UpSeller 确认。"};

        var id=plan.RejoinPromotionId??plan.PromotionId;
        var selected=product.Promotions.Where(p=>p.Id==id).ToArray();
        if(string.IsNullOrWhiteSpace(id)||selected.Length!=1)
            return review with {Observation=observed,Message=message+$" 目标活动 {id} 匹配 {selected.Length} 条。"};
        var offer=selected[0];
        var state=offer.Active?"已生效":ZiniaoReadOnlyExecutor.Scheduled(offer)?"已预约":offer.Status;
        message+=$" 目标活动 {id} {state}，报价 {offer.PriceText}。";
        if(active is [var subsidy] && !OrdinaryCampaignIncreaseExecutor.Event(subsidy) && subsidy.Id.StartsWith("P-",StringComparison.Ordinal) &&
            id.StartsWith("C-",StringComparison.Ordinal) && ZiniaoReadOnlyExecutor.Scheduled(offer) &&
            ZiniaoReadOnlyExecutor.Money(offer.PriceText)==plan.Input.TargetPrice &&
            ZiniaoReadOnlyExecutor.Money(product.BasePriceText)==plan.BasePrice &&
            !ZiniaoReadOnlyExecutor.UnderReview(product) && product.SharedSkus is not {Length:>1})
        {
            var comparison=ZiniaoIncomeExecutor.CompareScheduled(plan.Store,plan.Input,product,subsidy,offer)!;
            return comparison with {Checkpoint=comparison.Status==RowStatus.Skipped?comparison.Checkpoint:review.Checkpoint};
        }
        var failure=PriceReadback.Failure(plan,product,plan.BasePrice,id);
        if(failure!=null || !offer.Active || active.Length!=1 || observed.CurrentPrice!=plan.Input.TargetPrice ||
            ZiniaoReadOnlyExecutor.Money(offer.PriceText)!=plan.Input.TargetPrice)
            return review with {Observation=observed,Message=message+(failure??"尚未确认目标价唯一生效。")};
        return review with {Status=RowStatus.Succeeded,Checkpoint="store-price-verified",Observation=observed,
            Message=message+" 店铺已确认目标售价，未重复提交。",Retryable=false,RetryReason=null};
    }
}
