namespace Repricing.Execution;

public sealed class OrdinaryCampaignReporter(IZiniaoPriceCutClient client)
{
    public async Task<ExecutionResult> ExecuteAsync(PriceCutPlan plan,Action<PriceCutPlan> checkpoint,CancellationToken ct,bool resuming)
    {
        var current=plan.Product;
        ExecutionResult Review(string message,bool retry=false)=>new(RowStatus.NeedsReview,"普通活动独立报名",message,"ordinary-report-review",PriceReadback.Observe(plan,current),Retryable:retry);
        async Task<ZiniaoProduct> Fresh(){var rows=(await client.ReadAsync(plan.Store,plan.Input,ct)).Where(p=>PriceReadback.SameIdentity(plan,p)).ToArray();if(rows.Length!=1)throw new AppException("普通活动报名回读商品未唯一绑定。",409);return rows[0];}
        try
        {
            if(plan.Stage!="ordinary-report"||!plan.Join||plan.Rejoin||plan.ChangeBase||plan.Input.ItemId!=plan.Product.ItemId||plan.Input.PromotionId!=plan.PromotionId||!plan.PromotionId.StartsWith("C-",StringComparison.Ordinal)||plan.Product.Sku!=plan.Input.Sku||plan.Product.SharedSkus is {Length:>1}||plan.Input.TargetPrice<plan.BasePrice*.2m||plan.Input.TargetPrice>plan.BasePrice*.95m)return Review("普通活动报名绑定或目标范围不符，未提交。");
            if(!resuming){await client.PrepareAsync(plan,ct);checkpoint(plan);await client.SubmitAsync(plan,ct);}
            current=await Fresh();var second=await Fresh();
            if(!BoundCampaignReadback.Reached(plan,current)||!BoundCampaignReadback.Reached(plan,second)||!PriceReadback.SameSnapshot(current,second))return Review("普通活动已记录提交，独立双回读尚未一致到目标；先核对，不重复报名。",true);
            current=second;return new(RowStatus.Succeeded,"普通活动独立报名",$"商品 {current.ItemId} · 活动 {plan.PromotionId} 已按 {plan.Input.TargetPrice:0.00} 报名，双刷新核验为{(current.Promotions.Single(p=>p.Id==plan.PromotionId).Active?"激活":"已预约")}；未主动退出补贴。","ordinary-report-verified",PriceReadback.Observe(plan,current));
        }
        catch(VerificationRequiredException){throw;}catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(Exception e)when(e is AppException or IOException or OperationCanceledException or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException){return Review(e is AppException?e.Message:"普通活动连接中断；先回读原报名结果。",e is not AppException{Status:422}) with{RetryReason=TransientRetry.FromException(e)};}
    }
}
