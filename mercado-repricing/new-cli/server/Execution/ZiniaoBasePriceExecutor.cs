namespace Repricing.Execution;

// The table target is the final base price; this flow never joins a campaign.
public class ZiniaoBasePriceExecutor(IZiniaoPriceCutClient client)
{
 public static bool MultiExit(PriceCutPlan p)=>p.ChangeBase&&p.Input.AllowExit&&p.Input.ItemId==p.Product.ItemId&&p.Product.SharedSkus is not {Length:>1}&&p.Input.TargetPrice>p.BasePrice*.95m&&p.Input.PromotionId==null;
 public static bool RemainingMatch(PriceCutPlan previous,ZiniaoProduct current)=>previous.Product.Promotions.Where(p=>EnrolledCampaignExecutor.Enrolled(p)&&p.Id!=previous.PromotionId).OrderBy(p=>p.Id,StringComparer.Ordinal)
  .SequenceEqual(current.Promotions.Where(EnrolledCampaignExecutor.Enrolled).OrderBy(p=>p.Id,StringComparer.Ordinal));
 public static bool AdvanceExit(PriceCutPlan old,PriceCutPlan next)=>MultiExit(old)&&MultiExit(next)&&old.Stage=="base-exit"&&next.Stage=="base-exit"&&old.Input==next.Input&&old.Store.Id==next.Store.Id&&old.BasePrice==next.BasePrice&&RemainingMatch(old,next.Product)&&next.Product.Promotions.Count(p=>EnrolledCampaignExecutor.Enrolled(p)&&p.Id==next.PromotionId&&ZiniaoReadOnlyExecutor.Money(p.PriceText)==next.Before)==1;
 public static bool ValidSubsidyFallback(PriceCutPlan p)=>p.SubsidyBaseFallback&&!p.DirectBaseOnly&&p.DiscountBase==null&&p.Product.SharedSkus is not {Length:>1}&&p.Product.Sku==p.Input.Sku&&p.Input.TargetPrice>p.Before&&p.Product.Promotions.Where(x=>x.Active).ToArray() is [var subsidy]&&subsidy.Id==p.PromotionId&&subsidy.Id.StartsWith("P-",StringComparison.Ordinal)&&ZiniaoReadOnlyExecutor.Money(subsidy.PriceText)==p.Before&&!p.Product.Promotions.Any(x=>x.Id.StartsWith("C-",StringComparison.Ordinal)&&(EnrolledCampaignExecutor.Enrolled(x)||x.Joinable));
 public async Task<ExecutionResult> ExecuteAsync(PriceCutPlan original,ZiniaoProduct product,Action<PriceCutPlan> checkpoint,CancellationToken ct,bool resuming)
 {
  var plan=original;var changed=resuming;
  bool Identity(ZiniaoProduct p)=>p.ItemId==plan.Product.ItemId&&p.Sku==plan.Input.Sku;
  decimal? Base(ZiniaoProduct p)=>ZiniaoReadOnlyExecutor.Money(p.BasePriceText);
  bool Reached()=>plan.DirectBaseOnly?PriceReadback.SameIdentity(plan,product)&&Base(product)==plan.Input.TargetPrice&&!ZiniaoReadOnlyExecutor.UnderReview(product):PriceReadback.Failure(plan,product,plan.Input.TargetPrice,null)==null;
  PriceObservation Observe()=>PriceReadback.Observe(plan,product);
  ExecutionResult Review(string message,bool retry=false)=>new(RowStatus.NeedsReview,"修改商品原价",(ZiniaoReadOnlyExecutor.UnderReview(product)?"商品需审核未激活，保留待核对："+product.ListingStatus+"；":"")+message,"base-review",Observe(),Retryable:retry&&!ZiniaoReadOnlyExecutor.UnderReview(product));
  string SharedStockNote()=>plan.Product.SharedSkus is {Length:>1} siblings?plan.DirectBaseOnly&&plan.Input.Note?.Trim()=="仅改原价（用户确认整链接统一调价）"?$" 链接主价由 {siblings.Length} 个SKU共用；用户已确认整链接所有规格统一调价。":plan.DirectBaseOnly?$" 链接主价由 {siblings.Length} 个SKU共用；用户确认仅 {plan.Input.Sku} 有库存，其余 {siblings.Length-1} 个规格售罄。":$" 链接主价由 {siblings.Length} 个SKU共用；本次按确认的整链接规则统一修改，关联规格同步变价。":"";
  string CurrentPriceNote()=>plan.DirectBaseOnly&&ZiniaoReadOnlyExecutor.Money(product.ManagedPriceText??"") is decimal current&&current!=plan.Input.TargetPrice?$"当前售价仍为 R$ {current:0.00} BRL。":"";
  ExecutionResult Success()=>new(RowStatus.Succeeded,"修改商品原价",plan.DirectBaseOnly?$"已在两次独立新编辑会话核验原价为 {plan.Input.TargetPrice:0.00} BRL；按指示仅改原价，未退出或重新报名活动。{CurrentPriceNote()}{SharedStockNote()}":$"已核验原价与售价均为 {plan.Input.TargetPrice:0.00} BRL，且无生效促销活动；未重新报名。{SharedStockNote()}","base-verified",Observe());
  async Task<ExecutionResult> VerifyReached(){product=await client.VerifyAsync(plan,ct);return Reached()?Success():Review("独立回读未确认最终售价，下轮先核对。",true);}
  async Task Fresh(){var rows=(await (plan.DirectBaseOnly?client.ReadManagerAsync(plan.Store,plan.Input with{ItemId=plan.Product.ItemId},ct):client.ReadAsync(plan.Store,plan.Input with{ItemId=null},ct))).Where(p=>p.ItemId==plan.Product.ItemId&&p.Sku==plan.Input.Sku).ToArray();if(rows.Length!=1)throw new AppException("第三种回读商品未唯一匹配。",409);product=rows[0];if(ZiniaoReadOnlyExecutor.UnderReview(product))throw new AppException("商品需审核未激活，保留待核对："+product.ListingStatus,422);}
  try
  {
   if(ZiniaoReadOnlyExecutor.UnderReview(product))return Review("审核通过后才能继续，不自动修改审核状态。");
   if(!plan.ChangeBase||plan.Join||plan.Rejoin||plan.Stage is not "base-exit" and not "base-save"||!Identity(product)||!plan.DirectBaseOnly&&!ValidSubsidyFallback(plan)&&!(plan.Input.TargetPrice<plan.BasePrice*.2m||plan.Input.TargetPrice>plan.BasePrice*.95m))return Review("第三种绑定、SKU或目标范围不符，未提交。");
   if(resuming&&plan.BaseSaveBatchId!=null){await client.WaitBaseSaveAsync(plan,ct);return await VerifyReached();}
   if(plan.BaseReadbackOnly)return await VerifyReached();
   if(Reached()){if(plan.DirectBaseOnly){var verified=await VerifyReached();return verified.Status==RowStatus.Succeeded&&!resuming?verified with{Status=RowStatus.Skipped,Message="两次独立新会话已确认目标原价，无需重复保存。",Checkpoint="base-unchanged"}:verified;}return resuming?await VerifyReached():new(RowStatus.Skipped,"修改商品原价","原价及售价已是目标价，无需重复保存。","base-unchanged",Observe());}
   if(plan.SubsidyBaseFallback&&product.Promotions.Any(p=>p.Id.StartsWith("C-",StringComparison.Ordinal)&&(EnrolledCampaignExecutor.Enrolled(p)||p.Joinable)))return Review("出现普通活动，原补贴转原价方案已失效，未退出或修改。");
   if(Base(product)!=plan.BasePrice)return Review("商品原价已发生其他变化，未覆盖价格。");
   var active=product.Promotions.Where(EnrolledCampaignExecutor.Enrolled).ToArray();
   if(active.Length>0&&plan.DirectBaseOnly)return Review("仅改原价模式不退出活动，未提交。");
   if(MultiExit(plan)&&plan.Stage=="base-exit"&&(active.Length>1||resuming||plan.PromotionId.Length==0))
   {
    if(resuming){
     if(!RemainingMatch(plan,product))return Review("上次退出未确认或剩余活动已变化，保留检查点。",true);
    }
    while(active.Length>0){
     var next=active.OrderBy(p=>p.Active?1:0).ThenBy(p=>p.Id,StringComparer.Ordinal).First();
     if(active.Select(p=>p.Id).Distinct().Count()!=active.Length||active.Any(p=>!(p.Id.StartsWith("C-",StringComparison.Ordinal)||p.Id.StartsWith("P-",StringComparison.Ordinal))||ZiniaoReadOnlyExecutor.Money(p.PriceText)==null))return Review("待退出活动未唯一绑定，未继续修改。");
     plan=plan with{Product=product,PromotionId=next.Id,Before=ZiniaoReadOnlyExecutor.Money(next.PriceText)!.Value};
     await client.PrepareExitAsync(plan,ct);checkpoint(plan);changed=true;await client.ConfirmExitAsync(plan,ct);
     await Fresh();
     if(Base(product)!=plan.BasePrice||!RemainingMatch(plan,product))return Review("退出后剩余活动或原价未确认，保留检查点。",true);
     active=product.Promotions.Where(EnrolledCampaignExecutor.Enrolled).ToArray();
    }
   }
   else if(active.Length>0)
   {
    var same=active.Length==1&&active[0].Id==plan.PromotionId&&(ZiniaoReadOnlyExecutor.Money(active[0].PriceText)==plan.Before||
      plan.Input.AllowExit&&plan.PromotionId.StartsWith("G-",StringComparison.Ordinal)&&plan.Product.Promotions.Any(p=>p.Id==active[0].Id&&p.PriceText==active[0].PriceText));
    if(resuming)return Review(same&&plan.Stage=="base-exit"?"上次退出结果尚未确认，下轮只回读，不重复退出。":"发现新的活动或活动价，未继续改原价。",same&&plan.Stage=="base-exit");
    if(!same||!active[0].Editable&&!ValidSubsidyFallback(plan)&&!active[0].Id.StartsWith("C-",StringComparison.Ordinal)&&!active[0].Id.StartsWith("G-",StringComparison.Ordinal))return Review("退出前活动未唯一确认或不可修改，未操作。");
    await client.PrepareExitAsync(plan,ct);checkpoint(plan);changed=true;await client.ConfirmExitAsync(plan,ct);
    await Fresh();if(Reached())return await VerifyReached();
    if(product.Promotions.Any(EnrolledCampaignExecutor.Enrolled))return Review("退出后仍显示生效活动，下轮先回读。",true);
    if(Base(product)!=plan.BasePrice)return Review("退出后原价发生其他变化，未覆盖价格。");
   }
   if(resuming&&plan.Stage=="base-save")
   {
    await Fresh();if(Reached())return await VerifyReached();
    if(Base(product)!=plan.BasePrice||product.Promotions.Any(EnrolledCampaignExecutor.Enrolled))return Review("两次原价或活动读数不一致，未重复保存。",true);
   }
   if(plan.Stage=="base-exit"&&plan.PromotionId.Length==0)return Review("退出活动的绑定缺失，未改价。");
   if(plan.SubsidyBaseFallback&&product.Promotions.Any(p=>p.Id.StartsWith("C-",StringComparison.Ordinal)&&(EnrolledCampaignExecutor.Enrolled(p)||p.Joinable)))return Review("退出后出现普通活动，未继续修改原价。");
   await client.PrepareBaseAsync(plan,ct);plan=plan with{Stage="base-save"};checkpoint(plan);changed=true;await client.SubmitBaseAsync(plan,ct,(batch,url)=>{plan=plan with{BaseSaveBatchId=batch,BaseSaveEditorUrl=url};checkpoint(plan);});
   product=await client.VerifyAsync(plan,ct);
   return Reached()?Success():Review("保存后未确认原价及售价同时到达目标，下轮先回读。",true);
  }
  catch(VerificationRequiredException){throw;}
  catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
  catch(Exception e)when(e is AppException or IOException or OperationCanceledException or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException or System.Text.Json.JsonException or InvalidOperationException)
  {
   return Review((changed?"已记录第三种提交阶段，活动可能已退出；下轮先回读，禁止盲目重复提交。 ":"第三种准备或记录失败，未继续提交。 ")+(e is AppException?e.Message:"连接或记录失败。"),e is not AppException{Status:422}) with{RetryReason=TransientRetry.FromException(e)};
  }
 }
}
