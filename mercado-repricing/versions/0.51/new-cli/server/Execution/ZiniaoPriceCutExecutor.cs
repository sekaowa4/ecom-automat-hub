namespace Repricing.Execution;

public record PriceCutPlan(ZiniaoStore Store,PriceInput Input,ZiniaoProduct Product,string PromotionId,decimal Before,decimal BasePrice,string IdentityMethod="精确 SKU 或已确认商品 ID",bool Join=false,bool Rejoin=false,string Stage="price",decimal? OfferPrice=null,bool ChangeBase=false,decimal? DiscountBase=null,string? DiscountPromotionId=null,string? RejoinPromotionId=null,PriceCutPlan? PreviousExit=null,string? IncomeSubsidyId=null,string? IncomeOrdinaryId=null,decimal? IncomeOrdinaryPrice=null,decimal? IncomeSubsidyNet=null,decimal? IncomeOrdinaryNet=null,bool DirectBaseOnly=false,bool ExitRevalidated=false,bool SubsidyBaseFallback=false,bool BaseReadbackOnly=false,string? BaseSaveBatchId=null,string? BaseSaveEditorUrl=null,string? UpSellerShopId=null,string? UpSellerOfferId=null,string? UpSellerPriceRules=null,bool ResumeWithoutExit=false,bool ConfirmedStockout=false);
public interface IZiniaoPriceCutClient:IZiniaoReader
{
    Task<ExecutionResult?> ExecuteStockoutBaseAsync(ZiniaoStore store,PriceInput input,Action<PriceCutPlan> checkpoint,CancellationToken ct)=>Task.FromResult<ExecutionResult?>(null);
    Task<ExecutionResult?> ExecuteUpSellerBaseAsync(ZiniaoStore store,PriceInput input,Action<PriceCutPlan> checkpoint,PriceCutPlan? previous,CancellationToken ct)=>Task.FromResult<ExecutionResult?>(null);
    Task<ZiniaoProduct[]> ReadForPlanningAsync(ZiniaoStore store,PriceInput input,CancellationToken ct)=>ReadAsync(store,input,ct);
    Task<ZiniaoProduct[]> ReadWeekendAsync(ZiniaoStore store,PriceInput input,CancellationToken ct)=>ReadAsync(store,input,ct);
    Task<decimal?> PreviewNetAsync(PriceCutPlan plan,CancellationToken ct)=>Task.FromResult<decimal?>(null);
    Task PrepareExitAsync(PriceCutPlan plan,CancellationToken ct)=>throw new AppException("此执行器不支持退出活动。",409);
    Task ConfirmExitAsync(PriceCutPlan plan,CancellationToken ct)=>throw new AppException("此执行器不支持退出活动。",409);
    Task PrepareBaseAsync(PriceCutPlan plan,CancellationToken ct)=>throw new AppException("此执行器不支持改原价。",409);
    Task SubmitBaseAsync(PriceCutPlan plan,CancellationToken ct)=>throw new AppException("此执行器不支持改原价。",409);
    Task SubmitBaseAsync(PriceCutPlan plan,CancellationToken ct,Action<string,string> accepted)=>SubmitBaseAsync(plan,ct);
    Task WaitBaseSaveAsync(PriceCutPlan plan,CancellationToken ct)=>throw new AppException("保存批次仍需回查，禁止重发。",422);
    Task PrepareAsync(PriceCutPlan plan,CancellationToken ct);
    Task SubmitAsync(PriceCutPlan plan,CancellationToken ct);
    Task<ExecutionResult?> VerifyRejoinPriceAsync(PriceCutPlan plan,CancellationToken ct)=>Task.FromResult<ExecutionResult?>(null);
    Task<ZiniaoProduct> VerifyAsync(PriceCutPlan plan,CancellationToken ct);
    Task CloseEditorAsync()=>Task.CompletedTask;
}
public class ZiniaoPriceCutExecutor(IZiniaoPriceCutClient client)
{
    static decimal? LegacyStock(string? text)
    {
        if(string.IsNullOrWhiteSpace(text))return null;
        if(System.Text.RegularExpressions.Regex.IsMatch(text,"已售罄|无库存|没有库存|无货|sold\\s*out|out\\s*of\\s*stock|sem\\s*estoque|esgotad[oa]|agotad[oa]|sin\\s*stock|sin\\s*existencias",System.Text.RegularExpressions.RegexOptions.IgnoreCase))return 0;
        var number=System.Text.RegularExpressions.Regex.Match(text,@"\d[\d.,]*");if(!number.Success)return null;
        var digits=System.Text.RegularExpressions.Regex.Replace(number.Value,@"\D","");
        return decimal.TryParse(digits,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var stock)?stock:null;
    }
    static bool UserConfirmedSharedBaseOnly(ZiniaoProduct product,string[] siblings,string sku,string? note)
    {
        if(product.Sku!=sku||!siblings.Contains(sku,StringComparer.Ordinal))return false;
        if(note?.Trim()=="仅改原价（用户确认整链接统一调价）")return true;
        var variants=product.SharedVariants;if(variants==null)return true;
        var target=variants.Where(x=>x.Sku==sku).ToArray();if(target.Length==1&&LegacyStock(target[0].StockText)==0)return false;
        return !variants.Any(x=>x.Sku!=sku&&LegacyStock(x.StockText) is >0);
    }
    static bool ExplicitBaseOnly(PriceInput input)=>input.Note?.Trim().StartsWith("仅改原价",StringComparison.Ordinal)==true;
    public async Task<ExecutionResult> ExecuteAsync(PriceInput input,Action<PriceCutPlan> checkpoint,CancellationToken ct,PriceCutPlan? previous=null,bool allowIncrease=false,bool allowBaseChange=false,IReadOnlyList<PriceInput>? batchInputs=null,bool incomePriority=false)
    {
        PriceCutPlan? plan=null;bool submitted=false;
        ExecutionResult Review(string message,bool retry=false,PriceObservation? observed=null)
        {
            var observation=observed??(plan==null?null:Observe(plan,plan.Product));
            if(submitted&&observed==null&&observation!=null)observation=observation with{CurrentPrice=null,Difference=null};
            return new(RowStatus.NeedsReview,plan?.Stage=="scheduled-edit"?"预约普通活动改价":allowIncrease?"自动调价":"活动内降价",message,"cut-review",observation,Retryable:retry);
        }
        bool SameActivePromotions(PriceCutPlan scheduled,ZiniaoProduct current)
        {
            static string[] Active(ZiniaoProduct p)=>p.Promotions.Where(x=>x.Active).Select(x=>$"{x.Id}\u001f{ZiniaoReadOnlyExecutor.Money(x.PriceText)?.ToString(System.Globalization.CultureInfo.InvariantCulture)??"?"}").Order(StringComparer.Ordinal).ToArray();
            return Active(scheduled.Product).SequenceEqual(Active(current),StringComparer.Ordinal);
        }
        ExecutionResult ScheduledSuccess(PriceCutPlan scheduled,ZiniaoProduct current,string prefix)=>new(RowStatus.Succeeded,"预约普通活动改价",$"{prefix}已核验预约活动 {scheduled.PromotionId}：BRL {scheduled.Before:0.00} → {scheduled.Input.TargetPrice:0.00}；{(current.Promotions.Any(p=>p.Id==scheduled.PromotionId&&p.Active)?"该活动已由预约转为激活，当前生效状态已重新核验。":"当前生效活动保持不变。")}","cut-scheduled-verified",Observe(scheduled,current));
        async Task<ExecutionResult> EditScheduled(PriceCutPlan scheduled,ZiniaoProduct current,bool resuming)
        {
            plan=scheduled;
            bool SameIdentity(ZiniaoProduct p)=>Id(p.ItemId)==Id(scheduled.Product.ItemId)&&p.Sku==scheduled.Input.Sku&&ZiniaoReadOnlyExecutor.Money(p.BasePriceText)==scheduled.BasePrice&&!ZiniaoReadOnlyExecutor.UnderReview(p);
            PromotionObservation[] Selected(ZiniaoProduct p)=>p.Promotions.Where(x=>x.Id==scheduled.PromotionId&&x.Id.StartsWith("C-",StringComparison.Ordinal)&&!x.Active&&ZiniaoReadOnlyExecutor.Scheduled(x)).ToArray();
            bool TargetReached(ZiniaoProduct p)=>SameIdentity(p)&&BoundCampaignReadback.Reached(scheduled,p);
            bool OriginalStillPresent(ZiniaoProduct p)=>SameIdentity(p)&&SameActivePromotions(scheduled,p)&&Selected(p) is [var offer]&&offer.Editable&&ZiniaoReadOnlyExecutor.Money(offer.PriceText)==scheduled.Before&&offer.Name==scheduled.Product.Promotions.Single(x=>x.Id==scheduled.PromotionId).Name;
            ExecutionResult ProductReview(ZiniaoProduct p,string message,bool retry=false)=>Review(message,retry,Observe(scheduled,p));
            async Task<ExecutionResult> ConfirmExistingTarget(ZiniaoProduct observed)
            {
                var fresh=(await client.ReadAsync(scheduled.Store,scheduled.Input with{ItemId=null},ct)).Where(x=>Id(x.ItemId)==Id(scheduled.Product.ItemId)&&x.Sku==scheduled.Input.Sku).ToArray();
                if(fresh.Length!=1)return ProductReview(observed,"重试发现预约活动已到目标价，但独立刷新未唯一返回该商品；保留待核对，未再次提交。",true);
                if(TargetReached(fresh[0])&&PriceReadback.SameSnapshot(observed,fresh[0]))return ScheduledSuccess(scheduled,fresh[0],"重试双回读一致");
                return ProductReview(fresh[0],"重试发现预约活动曾到目标价，但独立刷新结果不一致；保留待核对，未再次提交。");
            }
            if(scheduled.Stage!="scheduled-edit"||!scheduled.PromotionId.StartsWith("C-",StringComparison.Ordinal)||scheduled.Input.PromotionId!=scheduled.PromotionId||scheduled.Input.TargetPrice<scheduled.BasePrice*.2m||scheduled.Input.TargetPrice>scheduled.BasePrice*.95m||scheduled.Product.Sku!=scheduled.Input.Sku||!SameIdentity(current)||current.Promotions.Count(x=>x.Active)>1||current.Promotions.Any(x=>x.Active&&!x.Id.StartsWith("C-",StringComparison.Ordinal)&&!x.Id.StartsWith("P-",StringComparison.Ordinal)))return ProductReview(current,"预约活动绑定、原价或目标范围不一致，未修改。");
            if(resuming)
            {
                if(TargetReached(current))return await ConfirmExistingTarget(current);
                if(!OriginalStillPresent(current))return ProductReview(current,"预约活动保存状态、原报价或生效活动发生变化；未重复提交。");
                var fresh=(await client.ReadAsync(scheduled.Store,scheduled.Input with{ItemId=null},ct)).Where(x=>Id(x.ItemId)==Id(scheduled.Product.ItemId)&&x.Sku==scheduled.Input.Sku).ToArray();
                if(fresh.Length!=1)return ProductReview(current,"预约活动回读暂未唯一返回该商品；未重复提交。",true);
                current=fresh[0];
                if(TargetReached(current))return await ConfirmExistingTarget(current);
                if(!OriginalStillPresent(current))return ProductReview(current,"预约活动二次回读不一致；未重复提交。");
            }
            else
            {
                var selected=Selected(current);
                if(selected.Length!=1)return ProductReview(current,"未找到唯一可修改的已预约普通活动，未提交。");
                var price=ZiniaoReadOnlyExecutor.Money(selected[0].PriceText);
                if(price==null)return ProductReview(current,"预约活动报价不是明确金额，未提交。");
                if(price==scheduled.Input.TargetPrice)return new(RowStatus.Skipped,"预约活动价已达标",$"已预约活动 {selected[0].Name.Split('\n')[0]} 已是目标价，未重复提交。","cut-scheduled-unchanged",Observe(scheduled,current));
                if(!selected[0].Editable)return ProductReview(current,"该预约活动当前不可修改，未提交。");
            }
            try{await client.PrepareAsync(scheduled,ct);}
            catch(AppException e)when(e.Status==422&&allowIncrease&&scheduled.Input.TargetPrice>scheduled.Before&&e.Message.Contains("上限",StringComparison.Ordinal))
            {
                await client.CloseEditorAsync();
                return await new OrdinaryCampaignIncreaseExecutor(client).ExecuteAsync(scheduled with{Rejoin=true,Stage="campaign-exit"},current,checkpoint,ct,false);
            }
            checkpoint(scheduled);submitted=true;await client.SubmitAsync(scheduled,ct);
            current=await client.VerifyAsync(scheduled,ct);
            if(PriceReadback.Failure(scheduled,current,scheduled.BasePrice,scheduled.PromotionId) is {} failure)return ProductReview(current,"预约活动保存后核验："+failure+"；已记录提交，下轮先回读。",true);
            return ScheduledSuccess(scheduled,current,"提交并回读确认");
        }
        if(previous!=null)
        {
            if(previous.Input.Sku!=input.Sku||previous.Input.TargetPrice!=input.TargetPrice)return Review("重试目标与原提交记录不一致，需人工核对。");
            input=input with{ItemId=previous.Product.ItemId,PromotionId=previous.IncomeSubsidyId!=null?input.PromotionId:previous.PromotionId};
        }
        if(allowIncrease?input.Action is not null and not "" and not "提价" and not "降价":input.Action!="降价")return Review(allowIncrease?"仅支持自动、提价或降价；第三种改原价暂不执行。":"当前实操仅支持降价；提价与改原价需人工核对。");
        if(input.Site!="MLB"||input.Currency!="BRL"||input.VariationId!=null||input.AllowBaseChange||input.BasePrice!=null&&!(allowIncrease&&allowBaseChange&&ExplicitBaseOnly(input)&&input.ItemId!=null))return Review("仅支持巴西站活动调价，不修改原价或推断变体。");
        if(input.TargetPrice<=0||decimal.Round(input.TargetPrice,2)!=input.TargetPrice)return Review("目标价必须大于零且最多两位小数。");
        try
        {
            // Submitted UpSeller checkpoints already bind the store and item. Recovery is read-only.
            if(allowIncrease && previous!=null && previous.Input.Store==input.Store && client is NativeZiniao)
            {
                if(previous is {Rejoin:true,Stage:"join" or "campaign-join"})
                    return await client.VerifyRejoinPriceAsync(previous,ct) ?? Review("UpSeller 回读不可用，保留重报记录。");
                if(allowBaseChange && previous is {UpSellerOfferId:not null,Stage:"base-save"})
                    return await client.ExecuteUpSellerBaseAsync(previous.Store,previous.Input,checkpoint,previous,ct)
                        ?? Review("UpSeller 回读不可用，保留原价记录。");
            }
            var stores=await ZiniaoReadOnlyExecutor.FindStoresAsync(client,input.Store,ct);
            if(stores.Length!=1)return Review("紫鸟店铺列表暂未返回唯一配置，下一轮重新读取，不更换店铺。",true);
            if(!stores[0].Platform.Contains("MercadoLibre",StringComparison.OrdinalIgnoreCase)||!stores[0].Platform.Contains("巴西"))return Review("紫鸟配置平台与巴西站不一致，不执行调价。");
            if(previous!=null&&stores[0].Id!=previous.Store.Id)return Review("重试店铺与原提交记录不同，需人工核对。");
            if(allowIncrease&&allowBaseChange&&previous?.UpSellerOfferId!=null&&await client.ExecuteUpSellerBaseAsync(stores[0],previous.Input,checkpoint,previous,ct) is {} upsellerResult)return upsellerResult;
            if(previous is {BaseReadbackOnly:true,ChangeBase:true,Stage:"base-save"}&&allowBaseChange&&allowIncrease)
                return await new ZiniaoBasePriceExecutor(client).ExecuteAsync(previous,previous.Product,checkpoint,ct,true);
            if(allowIncrease&&previous is {Rejoin:true,Stage:"join" or "campaign-join"}&&await client.VerifyRejoinPriceAsync(previous,ct) is {} confirmedPrice)return confirmedPrice;
            var readInput=previous==null&&ExplicitBaseOnly(input)&&input.BasePrice!=null?input with{ItemId=null}:previous!=null?input with{ItemId=ExplicitBaseOnly(input)?previous.Product.ItemId:null}:input;
            ZiniaoProduct[] products;
            try
            {
                products=allowBaseChange&&ExplicitBaseOnly(input)&&input.BasePrice==null?await client.ReadManagerAsync(stores[0],readInput,ct):previous==null?await client.ReadForPlanningAsync(stores[0],readInput,ct):await client.ReadAsync(stores[0],readInput,ct);
            }
            catch(AppException e)when(previous==null&&allowBaseChange&&!ExplicitBaseOnly(input)&&readInput.ItemId!=null&&
                (e.Message.StartsWith("商品分组展开未响应",StringComparison.Ordinal)||e.Message.StartsWith("分组展开按钮尚未加载完成",StringComparison.Ordinal)))
            {
                // Search by SKU when the item search only opens its group. Matching below still requires the original item ID.
                products=await client.ReadForPlanningAsync(stores[0],readInput with{ItemId=null},ct);
            }
            if(previous==null && products.Any(ZiniaoReadOnlyExecutor.Paused))
            {
                var requested=products.Where(p=>p.Sku==input.Sku && (input.ItemId==null||Id(p.ItemId)==Id(input.ItemId))).ToArray();
                if(requested.Length>0&&allowIncrease&&allowBaseChange)
                {
                    var managed=await client.ReadManagerAsync(stores[0],input,ct);
                    products=products.Select(p=>ZiniaoReadOnlyExecutor.Paused(p)&&managed.Any(m=>m.Sku==p.Sku&&Id(m.ItemId)==Id(p.ItemId)&&ZiniaoReadOnlyExecutor.OutOfStock(m)&&!ZiniaoReadOnlyExecutor.UnderReview(m))
                        ?p with{ListingStatus="无库存"}:p).ToArray();
                }
                if(requested.Length>0&&products.Where(p=>requested.Any(r=>Id(r.ItemId)==Id(p.ItemId))).All(ZiniaoReadOnlyExecutor.Paused))
                    return new(RowStatus.Skipped,"暂停销售","该商品已暂停销售，已排除。","listing-paused");
                products=products.Where(p=>!ZiniaoReadOnlyExecutor.Paused(p)).ToArray();
            }
            if(previous==null&&input.ItemId==null&&products.Any(p=>p.Sku==input.Sku&&p.SharedSkus is {Length:>1}))
            {
                var managed=await client.ReadManagerAsync(stores[0],input,ct);
                var independent=managed.Where(p=>!ZiniaoReadOnlyExecutor.Paused(p)&&p.Sku==input.Sku&&p.SharedSkus is not {Length:>1}&&System.Text.RegularExpressions.Regex.IsMatch(p.ItemId,@"^\d{1,30}$")&&!products.Any(old=>Id(old.ItemId)==Id(p.ItemId)&&old.Sku==input.Sku&&old.SharedSkus is not {Length:>1})).ToArray();
                if(independent.Length>0)
                {
                    var resolved=new List<ZiniaoProduct>();
                    foreach(var child in independent)
                    {
                        var fresh=await client.ReadAsync(stores[0],input with{ItemId=child.ItemId},ct);
                        var confirmed=fresh.Where(p=>p.ItemId==child.ItemId&&p.Sku==input.Sku&&p.SharedSkus is not {Length:>1}).ToArray();
                        if(confirmed.Length==0)return Review("商品管理已发现独立子商品，但对应活动页尚未完成身份核验，未按旧父链接改价。",true);
                        resolved.AddRange(confirmed);
                    }
                    if(resolved.Count==0)return Review("商品管理已发现独立子商品，但对应活动页尚未完成身份核验，未按旧父链接改价。",true);
                    var resolvedIds=resolved.Select(p=>Id(p.ItemId)).ToHashSet(StringComparer.Ordinal);
                    products=products.Where(p=>!resolvedIds.Contains(Id(p.ItemId))).Concat(resolved).ToArray();
                }
            }
            if(products.Length==0&&previous==null&&!ExplicitBaseOnly(input)&&client is NativeZiniao {ConfirmedEmptySearch:true})
                return new(RowStatus.Skipped,"自动调价","促销页已加载并确认搜索结果为 0，跳过此 SKU。","cut-sku-missing");
            if(products.Length==0)return previous==null?Review("促销页没有返回可定位的商品，未提交价格；下轮重新读取确认。",true):Review("原提交商品暂未读取到，保存结果仍未知，下轮继续核对。",true);
            ZiniaoProduct[] Matches(ZiniaoProduct[] list)=>list.Where(p=>(p.Sku==input.Sku||input.ItemId!=null&&string.IsNullOrEmpty(p.Sku))&&(input.ItemId==null||Id(p.ItemId)==Id(input.ItemId))).ToArray();
            var matches=Matches(products);
            if(matches.Length>1&&matches.Skip(1).All(p=>SameProduct(matches[0],p)))matches=[matches[0]];
            if(previous==null&&input.ItemId==null&&matches.Length>1&&matches.Length<=50&&matches.All(p=>p.Sku==input.Sku&&System.Text.RegularExpressions.Regex.IsMatch(Id(p.ItemId),@"^\d{1,30}$"))&&matches.Select(p=>Id(p.ItemId)).Distinct().Count()==matches.Length)return new(RowStatus.Skipped,"按商品拆分","同一精确 SKU 的不同商品分别执行并核验。","cut-split-products",SplitInputs:matches.Select(p=>input with{ItemId=p.ItemId}).ToArray());
            if(matches.Length!=1)
            {
                var ids=string.Join("、",products.Select(p=>Id(p.ItemId)).Where(id=>!string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                if(!allowIncrease&&previous==null&&products.All(p=>{var a=p.Promotions.Where(x=>x.Active).ToArray();return a.Length==0&&!p.Promotions.Any(x=>x.Joinable)||a.Length==1&&ZiniaoReadOnlyExecutor.Money(a[0].PriceText) is decimal price&&price<=input.TargetPrice;}))return new(RowStatus.Skipped,"未提交价格",$"搜索结果没有需要降价的候选：活动价已不高于目标价，或没有可修改及可报名的普通活动。商品身份未确认，未修改；候选 ID：{ids}。","cut-no-eligible-candidate");
                return Review($"未唯一确认 SKU 与商品；候选商品 ID：{(ids.Length==0?"未返回":ids)}。重复链接或无 SKU 标签时请先确认商品 ID。");
            }
            var product=matches[0];
            if(previous==null&&allowIncrease&&allowBaseChange&&input.AllowExit&&input.PromotionId==null&&product.Sku==input.Sku&&product.SharedSkus is not {Length:>1}&&
                !ZiniaoReadOnlyExecutor.UnderReview(product)&&ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal multiBase&&input.TargetPrice>multiBase*.95m&&
                product.Promotions.Where(EnrolledCampaignExecutor.Enrolled).ToArray() is {Length:>0} baseExits&&
                baseExits.All(p=>p.Id.StartsWith("C-",StringComparison.Ordinal)||p.Id.StartsWith("P-",StringComparison.Ordinal)))
                return await new ZiniaoBasePriceExecutor(client).ExecuteAsync(new(stores[0],input with{ItemId=product.ItemId},product,"",multiBase,multiBase,Stage:"base-exit",ChangeBase:true),product,checkpoint,ct,false);

            if(ZiniaoReadOnlyExecutor.UnderReview(product))
            {
                var current=ZiniaoReadOnlyExecutor.Money(product.ManagedPriceText??product.Promotions.FirstOrDefault(p=>p.Active)?.PriceText??product.BasePriceText);
                var blockedObservation=new PriceObservation(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,current,current.HasValue?input.TargetPrice-current:null,product.Promotions,DateTimeOffset.UtcNow);
                var originalBase=ZiniaoReadOnlyExecutor.Money(product.BasePriceText);
                var hint=allowBaseChange&&originalBase>0&&input.TargetPrice<originalBase*.2m?$" 折扣超80%时计划新原价 {input.TargetPrice*4:0.00}、活动价 {input.TargetPrice:0.00}；审核通过且有普通活动入口后才能执行。":"";
                return Review("商品需审核未激活，保留待核对："+product.ListingStatus+"；本次未继续修改价格或活动。"+hint,observed:blockedObservation);
            }
            if(previous?.Stage is "campaign-exit" or "campaign-join")return allowIncrease?await new OrdinaryCampaignIncreaseExecutor(client).ExecuteAsync(previous,product,checkpoint,ct,true):Review("原任务未授权提价，未继续提交。");
            if(previous?.Stage=="ordinary-report")return await new OrdinaryCampaignReporter(client).ExecuteAsync(previous,checkpoint,ct,true);
            if(previous?.Stage=="scheduled-edit")return await EditScheduled(previous,product,true);
            if(previous?.Stage=="enrolled-edit")return await new EnrolledCampaignExecutor(client).ExecuteAsync(previous,product,checkpoint,ct,true);
            if(incomePriority && previous==null && product.Sku==input.Sku && product.SharedSkus is not {Length:>1} &&
                product.Promotions.Where(p=>p.Active).ToArray() is [var subsidy] && subsidy.Id.StartsWith("P-",StringComparison.Ordinal))
            {
                var candidates=product.Promotions.Where(p=>p.Id.StartsWith("C-",StringComparison.Ordinal) &&
                    (input.PromotionId==null || input.PromotionId==subsidy.Id || input.PromotionId==p.Id)).ToArray();
                var scheduled=candidates.Where(ZiniaoReadOnlyExecutor.Scheduled).ToArray();
                var options=scheduled.Length>0?scheduled:candidates.Where(p=>p.Joinable).ToArray();
                var independentEvent=OrdinaryCampaignIncreaseExecutor.Event(subsidy);
                if(input.PromotionId==null && options.Length>0 && (independentEvent || options.Length>1))
                {
                    var campaigns=options.Prepend(subsidy).ToArray();
                    if(campaigns.Select(x=>x.Id).Distinct().Count()!=campaigns.Length)return Review("活动编号重复，未操作。");
                    return new(RowStatus.Skipped,"按活动拆分","按活动编号分别核对。","cut-split-campaigns",
                        SplitInputs:campaigns.Select(p=>input with{ItemId=product.ItemId,PromotionId=p.Id}).ToArray());
                }
                if(!independentEvent && options.Length>1 && (input.PromotionId!=subsidy.Id || subsidy.Editable))return Review("普通活动不唯一，未退出补贴或修改报价。");
                if(!independentEvent && options is [var normal])
                {
                    if(input.Note?.Contains("保留补贴",StringComparison.Ordinal)==true)
                        return new(RowStatus.Skipped,"按指示保留补贴","已保留补贴。","subsidy-income-kept");
                    var ordinaryPrice=ZiniaoReadOnlyExecutor.Money(normal.PriceText);
                    var atTarget=scheduled.Length==1 && ordinaryPrice==input.TargetPrice;
                    decimal? preview=null;
                    if(!atTarget)
                    {
                        if(input.PromotionId==subsidy.Id && !subsidy.Editable)
                            return new(RowStatus.Skipped,"补贴无改价入口","补贴只支持停止参与，保留补贴。","subsidy-no-price-entry",
                                new(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,PriceReadback.EffectivePrice(product),null,product.Promotions,DateTimeOffset.UtcNow));
                        if(ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is not decimal original ||
                            input.TargetPrice<original*.2m || input.TargetPrice>original*.95m || (!normal.Joinable && !normal.Editable))
                            return Review("目标价无法安全试算，保留补贴。");
                        var probe=new PriceCutPlan(stores[0],input with {ItemId=product.ItemId,PromotionId=normal.Id},
                            product,normal.Id,normal.Joinable?original:ordinaryPrice??0,original,Join:normal.Joinable,Stage:"income-join",
                            IncomeSubsidyId:subsidy.Id,IncomeOrdinaryId:normal.Id);
                        preview=await client.PreviewNetAsync(probe,ct);
                        if(preview==null)return Review("目标价净收试算未确认，保留补贴。");
                    }
                    if(ZiniaoIncomeExecutor.CompareScheduled(stores[0],input,product,subsidy,normal,preview) is {} compared)
                        return compared;
                    if(input.PromotionId==subsidy.Id)return Review("普通活动试算收益较高，未变更指定补贴。");
                    if(input.PromotionId==null)
                        return new(RowStatus.Skipped,"按活动拆分","普通活动试算净收较高，绑定活动后重新核验。","cut-split-campaigns",
                            SplitInputs:new[]{subsidy,normal}.Select(p=>input with{ItemId=product.ItemId,PromotionId=p.Id}).ToArray());
                }
            }
            if(incomePriority&&(previous?.IncomeSubsidyId!=null||previous==null&&(input.PromotionId==null||input.PromotionId.StartsWith("C-",StringComparison.Ordinal))&&product.Promotions.Any(p=>p.Active&&p.Id.StartsWith("P-",StringComparison.Ordinal))&&product.Promotions.Any(p=>p.Active&&p.Id.StartsWith("C-",StringComparison.Ordinal))))
                return await new ZiniaoIncomeExecutor(client).ExecuteAsync(stores[0],input,product,checkpoint,ct,previous);
            if(incomePriority&&previous==null&&input.PromotionId is {} ordinaryId&&ordinaryId.StartsWith("C-",StringComparison.Ordinal)&&product.Promotions.Count(p=>p.Id==ordinaryId&&p.Joinable&&!EnrolledCampaignExecutor.Enrolled(p))==1&&ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal reportBase)
                return await new OrdinaryCampaignReporter(client).ExecuteAsync(new(stores[0],input,product,ordinaryId,reportBase,reportBase,Join:true,Stage:"ordinary-report"),checkpoint,ct,false);
            if(previous==null&&input.PromotionId is {} displacedId&&displacedId.StartsWith("P-",StringComparison.Ordinal)&&!product.Promotions.Any(p=>p.Id==displacedId&&EnrolledCampaignExecutor.Enrolled(p))&&product.Promotions.Where(p=>p.Active).ToArray() is [var effectiveOrdinary]&&effectiveOrdinary.Id.StartsWith("C-",StringComparison.Ordinal)&&ZiniaoReadOnlyExecutor.Money(effectiveOrdinary.PriceText)==input.TargetPrice)
                return new(RowStatus.Skipped,"补贴已被普通活动替代","原补贴当前已不再参加；普通活动已按目标价生效，不重新报名旧补贴。","subsidy-displaced",new(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,input.TargetPrice,0,product.Promotions,DateTimeOffset.UtcNow));
            if(previous==null&&allowIncrease&&input.AllowExit&&input.ItemId==product.ItemId&&input.Note=="父促销退出后报名普通活动"&&
                product.SharedSkus is not {Length:>1}&&product.Sku==input.Sku&&
                product.Promotions.Where(EnrolledCampaignExecutor.Enrolled).ToArray() is [var parentCampaign]&&parentCampaign.Active&&
                System.Text.RegularExpressions.Regex.IsMatch(parentCampaign.Id,@"^G-[0-9]+$")&&
                product.Promotions.Where(p=>p.Joinable&&!p.Active&&p.Id.StartsWith("C-",StringComparison.Ordinal)).ToArray() is [var ordinaryOffer]&&
                ZiniaoReadOnlyExecutor.Money(ordinaryOffer.PriceText) is decimal quote&&input.TargetPrice<=quote&&
                ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal parentBase)
                return await new ZiniaoIncreaseExecutor(client).ExecuteAsync(new(stores[0],input,product,parentCampaign.Id,parentBase,parentBase,Rejoin:true,Stage:"exit",RejoinPromotionId:ordinaryOffer.Id),product,checkpoint,ct,false);
            if(previous==null&&input.Note=="父促销退出后报名普通活动")return Review("父促销或普通活动报名入口未唯一确认，未退出。");
            if(previous==null&&allowIncrease&&allowBaseChange&&product.SharedSkus is not {Length:>1}&&product.Sku==input.Sku&&
                product.Promotions.Where(p=>p.Active).ToArray() is [var soleSubsidy]&&soleSubsidy.Id.StartsWith("P-",StringComparison.Ordinal)&&
                (input.PromotionId==null||input.PromotionId==soleSubsidy.Id)&&
                !product.Promotions.Any(p=>p.Id.StartsWith("C-",StringComparison.Ordinal)&&(EnrolledCampaignExecutor.Enrolled(p)||p.Joinable&&!ExplicitBaseOnly(input)))&&
                ZiniaoReadOnlyExecutor.Money(soleSubsidy.PriceText) is decimal subsidyBefore&&input.TargetPrice>subsidyBefore&&
                ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal subsidyBase&&subsidyBase>0)
            {
                var fallback=new PriceCutPlan(stores[0],input,product,soleSubsidy.Id,subsidyBefore,subsidyBase,Stage:"base-exit",ChangeBase:true,SubsidyBaseFallback:true);
                if(soleSubsidy.Editable&&input.TargetPrice>=subsidyBase*.2m&&input.TargetPrice<=subsidyBase*.95m)
                {
                    var edit=fallback with{Input=input with{ItemId=product.ItemId,PromotionId=soleSubsidy.Id},Stage="enrolled-edit",ChangeBase=false,SubsidyBaseFallback=false};
                    return await new EnrolledCampaignExecutor(client).ExecuteAsync(edit,product,checkpoint,ct,false,fallback);
                }
                return await new ZiniaoBasePriceExecutor(client).ExecuteAsync(fallback,product,checkpoint,ct,false);
            }
            if(incomePriority&&previous==null&&input.PromotionId is {} readOnlyId&&readOnlyId.StartsWith("P-",StringComparison.Ordinal)&&product.Promotions.Any(p=>p.Id==readOnlyId&&p.Active&&!p.Editable))
                return new(RowStatus.Skipped,"补贴无改价入口","该补贴活动仅提供停止参与，没有目标价修改入口；本项跳过，其他普通活动继续独立处理。","subsidy-no-price-entry",new PriceObservation(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,PriceReadback.EffectivePrice(product),null,product.Promotions,DateTimeOffset.UtcNow));
            if(previous==null&&input.PromotionId is {} platformId&&platformId.StartsWith("P-",StringComparison.Ordinal)&&product.Promotions.Where(x=>x.Id==platformId&&EnrolledCampaignExecutor.Enrolled(x)&&x.Editable).ToArray() is [var platform]&&ZiniaoReadOnlyExecutor.Money(platform.PriceText) is decimal platformPrice&&ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal platformBase)
            {
                if(platformPrice==input.TargetPrice)return new(RowStatus.Skipped,"活动价已达标",$"商品 {product.ItemId} · 活动 {platformId} 已是目标价，未重复提交。","enrolled-unchanged",new(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,PriceReadback.EffectivePrice(product),PriceReadback.EffectivePrice(product) is decimal effective?input.TargetPrice-effective:null,product.Promotions,DateTimeOffset.UtcNow));
                if(!allowIncrease&&input.TargetPrice>platformPrice)return Review("该活动需要提价，原任务未授权。");
                var enrolledPlan=new PriceCutPlan(stores[0],input with{ItemId=product.ItemId},product,platformId,platformPrice,platformBase,Stage:"enrolled-edit");
                return await new EnrolledCampaignExecutor(client).ExecuteAsync(enrolledPlan,product,checkpoint,ct,false,considerOtherActivities:incomePriority);
            }
            // Bind the explicit table campaign before inferring an active-campaign increase.
            // A scheduled campaign can have a higher current target than its own scheduled price;
            // that must edit that exact scheduled row, never exit/rejoin the active campaign.
            if(input.PromotionId is {Length:>0} requestedPromotion)
            {
                var scheduled=product.Promotions.Where(p=>p.Id==requestedPromotion&&p.Id.StartsWith("C-",StringComparison.Ordinal)&&!p.Active&&ZiniaoReadOnlyExecutor.Scheduled(p)).ToArray();
                if(scheduled.Length>0)
                {
                    var scheduledBasePrice=ZiniaoReadOnlyExecutor.Money(product.BasePriceText);var scheduledBefore=scheduled.Length==1?ZiniaoReadOnlyExecutor.Money(scheduled[0].PriceText):null;
                    var scheduledActive=product.Promotions.Where(p=>p.Active).ToArray();
                    if(scheduled.Length!=1||scheduledBasePrice is not decimal scheduledBase||scheduledBefore is not decimal scheduledOld||product.Sku!=input.Sku||product.SharedSkus is {Length:>1}||scheduledActive.Length>1||scheduledActive.Any(p=>!p.Id.StartsWith("C-",StringComparison.Ordinal)&&!p.Id.StartsWith("P-",StringComparison.Ordinal)))return Review("预约普通活动或其他生效活动不唯一，未提交。");
                    var planBase=new PriceCutPlan(stores[0],input,product,requestedPromotion,scheduledOld,scheduledBase,Stage:"scheduled-edit");
                    if(scheduledOld==input.TargetPrice)return new(RowStatus.Skipped,"预约活动价已达标",$"预约活动 {scheduled[0].Name.Split('\n')[0]} 已是目标价，未重复提交。","cut-scheduled-unchanged",Observe(planBase,product));
                    if(input.TargetPrice<scheduledBase*.2m||input.TargetPrice>scheduledBase*.95m)return Review("预约活动目标超出原价允许的5%–80%折扣范围，未修改原价或活动。",observed:Observe(planBase,product));
                    return await EditScheduled(planBase,product,false);
                }
            }
            if(previous==null&&allowIncrease&&input.PromotionId is {} boundId&&boundId.StartsWith("C-",StringComparison.Ordinal)&&product.Promotions.Where(p=>p.Id==boundId&&p.Active&&OrdinaryCampaignIncreaseExecutor.Enrolled(p)).ToArray() is [var bound]&&ZiniaoReadOnlyExecutor.Money(bound.PriceText) is decimal boundBefore&&input.TargetPrice>boundBefore&&ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal boundBase)
                return await new OrdinaryCampaignIncreaseExecutor(client).ExecuteAsync(new(stores[0],input,product,boundId,boundBefore,boundBase,Rejoin:true,Stage:"campaign-exit"),product,checkpoint,ct,false);
            if(previous==null&&allowIncrease&&allowBaseChange&&input.PromotionId==null&&product.Sku==input.Sku&&
                ZiniaoReadOnlyExecutor.OutOfStock(product)&&product.SharedSkus is not {Length:>1}&&
                !product.Promotions.Any(p=>EnrolledCampaignExecutor.Enrolled(p)||p.Joinable)&&
                ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal stockBase&&stockBase>0&&
                (product.ManagedPriceText==null||ExplicitBaseOnly(input)&&ZiniaoReadOnlyExecutor.Money(product.ManagedPriceText)==stockBase))
            {
                if(stockBase==input.TargetPrice)
                    return new(RowStatus.Skipped,"缺货商品价格已达标","当前原价已是目标价。","cut-stock-unchanged");
                return await client.ExecuteStockoutBaseAsync(stores[0],input with{ItemId=product.ItemId},checkpoint,ct)
                    ?? Review("缺货商品未能通过 UpSeller 确认原价修改入口，未提交。");
            }
            if(product.ManagedPriceText!=null&&!ExplicitBaseOnly(input))
            {
                var current=ZiniaoReadOnlyExecutor.Money(product.ManagedPriceText);
                var managedObservation=new PriceObservation(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,current,current.HasValue?input.TargetPrice-current.Value:null,[],DateTimeOffset.UtcNow);
                if(previous?.DiscountBase==null&&product.Sku==input.Sku&&current==input.TargetPrice&&(previous==null||ZiniaoReadOnlyExecutor.Money(product.BasePriceText)==previous.BasePrice))
                    return new(previous==null?RowStatus.Skipped:RowStatus.Succeeded,"商品管理回读核验",$"商品管理已确认目标价 BRL {current:0.00}；商品状态：{product.ListingStatus}。未重复提交，未修改平台审核状态。","cut-manager-reconciled",managedObservation);
                var baseAmount=ZiniaoReadOnlyExecutor.Money(product.BasePriceText);
                var discountNote=allowBaseChange&&baseAmount>0&&input.TargetPrice<baseAmount*.2m?$" 目标价低于原价20%，需先将原价降至 {input.TargetPrice*4:0.00} 再以75%折扣设置活动价；但当前商品审核或活动入口未通过，未修改原价或报名。":"";
                return Review($"促销中心未返回该子商品，商品管理状态：{product.ListingStatus}；实际价格或原价未通过核验，未继续提交。"+discountNote,observed:managedObservation);
            }
            if(previous==null&&input.PromotionId==null&&product.Sku==input.Sku&&product.SharedSkus is not {Length:>1}&&product.Promotions.Any(p=>OrdinaryCampaignIncreaseExecutor.Event(p)&&p.Editable&&EnrolledCampaignExecutor.Enrolled(p))&&product.Promotions.Any(p=>p.Id.StartsWith("C-",StringComparison.Ordinal)&&EnrolledCampaignExecutor.Enrolled(p)))
            {
                var enrolled=product.Promotions.Where(p=>(p.Id.StartsWith("C-",StringComparison.Ordinal)||p.Id.StartsWith("P-",StringComparison.Ordinal))&&p.Editable&&EnrolledCampaignExecutor.Enrolled(p)).OrderBy(p=>p.Active?0:1).ThenBy(p=>p.Id).ToArray();
                if(enrolled.Length>1&&enrolled.Select(p=>p.Id).Distinct(StringComparer.Ordinal).Count()==enrolled.Length&&enrolled.All(p=>ZiniaoReadOnlyExecutor.Money(p.PriceText)!=null))return new(RowStatus.Skipped,"按活动拆分","按商品和已参加活动逐项执行；包含平台活动及预约活动，不参与新提案。","cut-split-campaigns",SplitInputs:enrolled.Select(p=>input with{ItemId=product.ItemId,PromotionId=p.Id}).ToArray());
            }
            if(product.SharedSkus is {Length:>0} siblings)
            {
                if(!siblings.Contains(input.Sku,StringComparer.Ordinal))return Review("旧式商品详情的 SKU 身份与本行不一致，未操作。");
                var scope=batchInputs??[input];
                var conflicting=siblings.Where(s=>scope.Any(i=>(i.Store==stores[0].Id||i.Store==stores[0].Name)&&i.Sku==s&&(i.ItemId==null||Id(i.ItemId)==Id(product.ItemId))&&i.TargetPrice!=input.TargetPrice)).ToArray();
                if(conflicting.Length>0)return Review($"旧式商品 {product.ItemId} 共用一个价格；关联 SKU {string.Join("、",conflicting)} 在本批指定了不同目标价，无法同时满足，未修改。");
                var stockOverride=allowBaseChange&&ExplicitBaseOnly(input)&&UserConfirmedSharedBaseOnly(product,siblings,input.Sku,input.Note);
                if(allowBaseChange&&ExplicitBaseOnly(input)&&!stockOverride)return Review("商品管理已读到目标SKU无库存或其他规格仍有库存；与“其他规格售罄”的确认冲突，未修改共享链接价格。");
                var live=product.Promotions.Where(p=>p.Active).ToArray();
                if(live.Length!=1||ZiniaoReadOnlyExecutor.Money(live[0].PriceText)!=input.TargetPrice||allowBaseChange&&ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal sharedBase&&(input.TargetPrice<sharedBase*.2m||input.TargetPrice>sharedBase*.95m))
                {
                    // The batch confirmation authorizes this SKU's legacy shared link; other table targets are still a hard conflict.
                }
            }
            if(previous==null&&input.PromotionId==null&&product.Sku==input.Sku&&
                ZiniaoReadOnlyExecutor.Money(product.BasePriceText) is decimal campaignBase&&campaignBase>0&&input.TargetPrice>=campaignBase*.2m&&input.TargetPrice<=campaignBase*.95m)
            {
                var campaigns=product.Promotions;
                var liveCampaigns=campaigns.Where(p=>p.Active).ToArray();
                var scheduledCampaigns=campaigns.Where(p=>!p.Active&&ZiniaoReadOnlyExecutor.Scheduled(p)&&p.Id.StartsWith("C-",StringComparison.Ordinal)).ToArray();
                var scopedCampaigns=liveCampaigns.Concat(scheduledCampaigns).ToArray();
                var uniqueIds=scopedCampaigns.Select(p=>p.Id).Distinct(StringComparer.Ordinal).Count()==scopedCampaigns.Length&&scopedCampaigns.All(p=>System.Text.RegularExpressions.Regex.IsMatch(p.Id,@"^C-[A-Za-z0-9-]{1,80}$"));
                if(liveCampaigns.Length==1&&liveCampaigns[0].Id.StartsWith("C-",StringComparison.Ordinal)&&scheduledCampaigns.Length>0)
                {
                    if(!uniqueIds)return Review("生效与预约普通活动编号不唯一，未只修改其中一个活动。");
                    if(scheduledCampaigns.Any(p=>!p.Editable))return Review("至少一个预约普通活动当前不可修改；为避免只更新生效活动，本批未提交。");
                    var campaignPrices=scopedCampaigns.Select(p=>ZiniaoReadOnlyExecutor.Money(p.PriceText)).ToArray();
                    if(campaignPrices.Any(p=>p==null))return Review("生效或预约活动当前价格不明确，未修改任何活动。");
                    if(!allowIncrease&&campaignPrices.Any(p=>p!.Value<input.TargetPrice))return Review("目标价高于其中一个活动当前价；原任务未授权提价，未提交。");
                    var inputs=scopedCampaigns.OrderBy(p=>p.Active?0:1).ThenBy(p=>p.Id,StringComparer.Ordinal)
                        .Select(p=>input with{ItemId=product.ItemId,PromotionId=p.Id}).ToArray();
                    return new(RowStatus.Skipped,"按活动拆分",$"同一商品已绑定 {liveCampaigns.Length} 个生效及 {scheduledCampaigns.Length} 个已预约普通活动；按活动编号分别执行与核验，不修改提案或其他活动。","cut-split-campaigns",SplitInputs:inputs);
                }
                if(liveCampaigns.Length==0&&input.PromotionId==null)
                {
                    var joinable=campaigns.Where(p=>p.Joinable&&!p.Active&&p.Id.StartsWith("C-",StringComparison.Ordinal)).ToArray();
                    if(joinable.Length>1)
                    {
                        var unique=joinable.Select(p=>p.Id).Distinct(StringComparer.Ordinal).Count()==joinable.Length&&joinable.All(p=>System.Text.RegularExpressions.Regex.IsMatch(p.Id,@"^C-[A-Za-z0-9-]{1,80}$"));
                        if(!unique)return Review("多个可报名普通活动的编号不唯一，未报名任何活动。");
                        var offers=joinable.Select(p=>ZiniaoReadOnlyExecutor.Money(p.PriceText)).ToArray();
                        if(offers.Any(p=>p==null))return Review("多个可报名普通活动的报价不明确，未报名任何活动。");
                        if(!allowIncrease&&offers.Any(p=>p!.Value<input.TargetPrice))return Review("目标价高于其中一个普通活动报价；原任务未授权提价，未提交。");
                        var inputs=joinable.OrderBy(p=>p.Id,StringComparer.Ordinal).Select(p=>input with{ItemId=product.ItemId,PromotionId=p.Id}).ToArray();
                        return new(RowStatus.Skipped,"按活动拆分",$"同一商品有 {joinable.Length} 个可报名普通活动；按活动编号分别执行与核验，不参与提案或其他活动。","cut-split-campaigns",SplitInputs:inputs);
                    }
                }
            }
            var originalPrice=ZiniaoReadOnlyExecutor.Money(product.BasePriceText);
            var directBaseOnly=allowBaseChange&&ExplicitBaseOnly(input)&&(product.SharedSkus is {Length:>1} stockVariants?UserConfirmedSharedBaseOnly(product,stockVariants,input.Sku,input.Note):product.Sku==input.Sku);
            if(allowBaseChange&&product.SharedSkus is {Length:>1} variants&&originalPrice is decimal legacyBase&&(directBaseOnly||input.TargetPrice<legacyBase*.2m||input.TargetPrice>legacyBase*.95m))
            {
                var scope=batchInputs??[input];
                var conflicting=variants.Where(s=>scope.Any(i=>(i.Store==stores[0].Id||i.Store==stores[0].Name)&&i.Sku==s&&(i.ItemId==null||Id(i.ItemId)==Id(product.ItemId))&&i.TargetPrice!=input.TargetPrice)).ToArray();
                if(conflicting.Length>0)return Review($"旧式商品 {product.ItemId} 共用一个价格；本批关联 SKU {string.Join("、",conflicting)} 指定了不同目标价，无法同时满足，未修改。");
                var wholeLinkConfirmed=allowBaseChange&&product.Sku==input.Sku&&variants.Contains(input.Sku,StringComparer.Ordinal);
                if(!directBaseOnly&&!wholeLinkConfirmed&&variants.Any(s=>!scope.Any(i=>(i.Store==stores[0].Id||i.Store==stores[0].Name)&&i.Sku==s&&(i.ItemId==null||Id(i.ItemId)==Id(product.ItemId))&&i.TargetPrice==input.TargetPrice)))
                    return Review($"已确认旧式商品 {product.ItemId} 的规格 {product.VariantLabel??input.Sku}；单一变体不能通过父链接统一改原价，否则会影响同链接 {variants.Length} 个SKU。未修改父链接价格。");
            }
            if(previous==null&&input.PromotionId==null&&(!input.AllowExit||!product.Promotions.Any(p=>p.Active&&p.Id.StartsWith("P-",StringComparison.Ordinal)))&&product.Promotions.Any(p=>p.Id.StartsWith("C-",StringComparison.Ordinal)&&!p.Active&&p.Editable&&System.Text.RegularExpressions.Regex.IsMatch(p.Status,"已预约|Agendada|Agendado|Scheduled",System.Text.RegularExpressions.RegexOptions.IgnoreCase)&&ZiniaoReadOnlyExecutor.Money(p.PriceText)==input.TargetPrice))
            {
                var live=product.Promotions.Where(p=>p.Active).ToArray();var effective=live.Length==1?ZiniaoReadOnlyExecutor.Money(live[0].PriceText):live.Length==0?originalPrice:null;
                return Review("普通活动已按表格目标价预约，尚未激活；当前生效价格仍由其他活动决定，保留待核对，未重复报名。",observed:new PriceObservation(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,effective,effective.HasValue?input.TargetPrice-effective:null,product.Promotions,DateTimeOffset.UtcNow));
            }
            if(previous?.ChangeBase==true)
            {
                if(!allowIncrease||!allowBaseChange)return Review("原任务未确认改原价，禁止退出活动或保存原价。");
                return previous.DiscountBase!=null?await new ZiniaoDiscountBaseExecutor(client).ExecuteAsync(previous,product,checkpoint,ct,true):await new ZiniaoBasePriceExecutor(client).ExecuteAsync(previous,product,checkpoint,ct,true);
            }
            if(previous?.Rejoin==true){if(!allowIncrease)return Review("旧任务未授权混合调价，禁止退出或重报。");return await new ZiniaoIncreaseExecutor(client).ExecuteAsync(previous,product,checkpoint,ct,true);}
            // Count every active campaign before considering editability: proposals never replace an ambiguous active price.
            var active=product.Promotions.Where(p=>p.Active).ToArray();
            if(active is [var unidentified]&&string.IsNullOrWhiteSpace(unidentified.Id))return Review("平台未返回生效活动编号，无法绑定退出或修改；本轮不提交，下一轮重新加载核对。",true,new PriceObservation(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,ZiniaoReadOnlyExecutor.Money(unidentified.PriceText),null,product.Promotions,DateTimeOffset.UtcNow));
            if(active.Length>0&&input.PromotionId!=null&&active.All(p=>p.Id!=input.PromotionId))return Review("指定活动与实际生效活动不符，未提交。");
            if(previous==null&&allowIncrease&&active.Length==1&&originalPrice is decimal unchangedBase&&input.TargetPrice>=unchangedBase*.2m&&input.TargetPrice<=unchangedBase*.95m&&ZiniaoReadOnlyExecutor.Money(active[0].PriceText)==input.TargetPrice)
            {
                var unchanged=new PriceCutPlan(stores[0],input,product,active[0].Id,input.TargetPrice,unchangedBase);
                return new(RowStatus.Skipped,"价格已达标","当前活动价已是目标价，未退出活动或修改原价。","cut-unchanged",Observe(unchanged,product));
            }
            if(previous==null&&allowIncrease&&originalPrice is decimal b&&b>0&&(directBaseOnly||input.TargetPrice<b*.2m||input.TargetPrice>b*.95m))
            {
                if(!allowBaseChange)return new(RowStatus.Skipped,"需改原价","目标价超出活动5%–80%折扣范围；原任务未确认第三种流程，未改原价。","third-case-skipped");
                var enrolled=product.Promotions.Where(EnrolledCampaignExecutor.Enrolled).ToArray();
                if(enrolled.Length>1||product.Sku!=input.Sku)return Review("第三种流程需精确SKU与唯一生效活动，未操作。");
                var beforeBaseRoute=enrolled.Length==1?ZiniaoReadOnlyExecutor.Money(enrolled[0].PriceText):b;
                if(beforeBaseRoute==null&&input.AllowExit&&!directBaseOnly&&input.TargetPrice>b*.95m&&enrolled is [var parent]&&parent.Id.StartsWith("G-",StringComparison.Ordinal)&&!string.IsNullOrWhiteSpace(parent.PriceText))
                    beforeBaseRoute=b; // The parent exit checks the full displayed price range, not a child price.
                if(beforeBaseRoute==null)return Review("第三种流程的活动价不明确，未操作。",observed:
                    new PriceObservation(stores[0].Id,product.ItemId,product.Title,product.BasePriceText,null,null,product.Promotions,DateTimeOffset.UtcNow));
                var excessive=input.TargetPrice<b*.2m;
                if(excessive&&!directBaseOnly&&enrolled.Any(p=>!p.Active))return Review("深折扣原价流程存在预约活动，未提交。");
                plan=new(stores[0],input,product,enrolled.FirstOrDefault()?.Id??"",beforeBaseRoute.Value,b,Stage:excessive&&!directBaseOnly?(enrolled.Length==1?"discount-exit":"discount-base"):(enrolled.Length==1?"base-exit":"base-save"),ChangeBase:true,DiscountBase:excessive&&!directBaseOnly?input.TargetPrice*4:null,DirectBaseOnly:directBaseOnly);
                if(enrolled.Length==0&&product.SharedSkus is not {Length:>1}&&input.PromotionId==null&&(directBaseOnly||!excessive)&&
                    await client.ExecuteUpSellerBaseAsync(stores[0],input with{ItemId=product.ItemId},checkpoint,null,ct) is {} baseResult)
                    return baseResult;
                return excessive&&!directBaseOnly?await new ZiniaoDiscountBaseExecutor(client).ExecuteAsync(plan,product,checkpoint,ct,false):await new ZiniaoBasePriceExecutor(client).ExecuteAsync(plan,product,checkpoint,ct,false);
            }
            var preserveSubsidy=allowIncrease&&previous==null&&active.Length==1&&active[0].Id.StartsWith("P-",StringComparison.Ordinal)&&!active[0].Editable&&!input.AllowExit;
            var joining=active.Length==0||preserveSubsidy;
            if(joining&&previous!=null&&!previous.Join)return Review("原提交的活动已不再生效，禁止改为重新报名，需核对原提交结果。",true);
            var eligible=joining?product.Promotions.Where(p=>p.Joinable&&!p.Active&&(input.PromotionId==null||p.Id==input.PromotionId)).ToArray():active;
            if(eligible.Length==0&&previous==null)return new(RowStatus.Skipped,"未提交价格",$"商品 {product.ItemId} 没有可修改的生效活动或可报名普通活动，仅有新提案；已跳过（未调价）。","cut-no-active-promotion");
            if(eligible.Length!=1||!joining&&!eligible[0].Editable&&!(input.AllowExit&&eligible[0].Id.StartsWith("P-",StringComparison.Ordinal)))return Review("未找到唯一可修改活动或普通活动报名入口；不参与新提案或停止现有活动。");
            var promotion=eligible[0];var basePrice=ZiniaoReadOnlyExecutor.Money(product.BasePriceText);var before=joining?basePrice:ZiniaoReadOnlyExecutor.Money(promotion.PriceText);
            if(before==null||basePrice==null)return Review("活动价或原价为区间、缺失或格式异常，请核对具体子商品。");
            if(ZiniaoReadOnlyExecutor.Money(promotion.PriceText)==null)return Review("活动报价不是明确金额，未提交。");
            plan=new(stores[0],input,product,promotion.Id,before.Value,basePrice.Value,"精确 SKU 或已确认商品 ID",joining);
            if(previous!=null&&basePrice!=previous.BasePrice)return Review("重试发现原价与原提交记录不同，不再提交，需人工核对。");
            if(input.TargetPrice==before)return previous==null?new(RowStatus.Skipped,"活动内降价","当前价格已是目标价，未提交。","cut-unchanged",Observe(plan,product)):new(RowStatus.Succeeded,"降价回读核验","重试回读确认已到目标价，未重复提交。","cut-reconciled",Observe(plan,product));
            if(allowIncrease&&previous==null&&(input.TargetPrice<basePrice*.2m||input.TargetPrice>basePrice*.95m))return new(RowStatus.Skipped,"需改原价","目标价超出原价允许的5%–80%折扣范围，属于第三种情况，已跳过；未改原价。","third-case-skipped",Observe(plan,product));
            if(allowIncrease&&!joining&&input.TargetPrice>before&&previous==null){
                var replacement=(promotion.Id.StartsWith("P-",StringComparison.Ordinal)||promotion.Id=="D-PRICE-DISCOUNT")?product.Promotions.Where(p=>ZiniaoReadOnlyExecutor.OrdinaryReplacement(p,input.TargetPrice,input.AllowExit&&promotion.Id.StartsWith("P-",StringComparison.Ordinal))).ToArray():[];
                if((promotion.Id.StartsWith("P-",StringComparison.Ordinal)||promotion.Id=="D-PRICE-DISCOUNT")&&replacement.Length!=1)return Review("平台补贴活动或限时抢购提价未找到唯一普通活动报名入口，未退出。",observed:Observe(plan,product));
                return await new ZiniaoIncreaseExecutor(client).ExecuteAsync(plan with{Rejoin=true,Stage="exit",RejoinPromotionId=replacement.FirstOrDefault()?.Id},product,checkpoint,ct,false);
            }
            if(input.TargetPrice>before)return previous==null?new(RowStatus.Skipped,"活动内降价","目标价高于当前活动价，属于尚未开放的提价流程，已跳过。","cut-increase-skipped",Observe(plan,product)):Review("重试时目标价已高于当前活动价，不再提交，需人工核对。");
            if(input.TargetPrice>=basePrice)return Review("目标价不低于原价，不属于活动内降价。");
            if(previous?.Join==true&&!joining)return Review("报名重试发现活动已生效但不是目标价，不再提交，需核对。");
            if(previous!=null&&joining)
            {
                var fresh=(await client.ReadAsync(stores[0],input with{ItemId=null},ct)).Where(p=>Id(p.ItemId)==Id(product.ItemId)&&(p.Sku==input.Sku||p.Sku=="")).ToArray();
                if(fresh.Length==1&&ZiniaoReadOnlyExecutor.UnderReview(fresh[0]))return Review("商品需审核未激活，保留待核对："+fresh[0].ListingStatus,observed:Observe(plan,fresh[0]));
                if(fresh.Length!=1||ZiniaoReadOnlyExecutor.Money(fresh[0].BasePriceText)!=previous.BasePrice)return Review("报名重试商品或原价读数不一致，未提交。");
                var live=fresh[0].Promotions.Where(p=>p.Active&&p.Id==previous.PromotionId).ToArray();
                if(live.Length==1&&ZiniaoReadOnlyExecutor.Money(live[0].PriceText)==input.TargetPrice)return new(RowStatus.Succeeded,"普通活动报名核验","报名已生效且到目标价，未重复提交。","cut-reconciled",Observe(plan,fresh[0]));
                var offers=fresh[0].Promotions.Where(p=>p.Id==previous.PromotionId&&p.Joinable&&!p.Active).ToArray();
                if(fresh[0].Promotions.Any(p=>p.Active)||offers.Length!=1||offers[0].PriceText!=previous.Product.Promotions.Single(p=>p.Id==previous.PromotionId).PriceText)return Review("报名状态或报价变化，未重复提交。");
            }
            if(previous!=null&&!joining)
            {
                if(before!=previous.Before)return Review("重试价格已变动且不是目标价，不再提交，需人工核对。");
                var fresh=(await client.ReadAsync(stores[0],input with{ItemId=null},ct)).Where(p=>Id(p.ItemId)==Id(product.ItemId)&&(p.Sku==input.Sku||p.Sku=="")).ToArray();
                if(fresh.Length==1&&ZiniaoReadOnlyExecutor.UnderReview(fresh[0]))return Review("商品需审核未激活，保留待核对："+fresh[0].ListingStatus,observed:Observe(plan,fresh[0]));
                var promo=fresh.Length==1?fresh[0].Promotions.Where(p=>p.Active&&p.Id==previous.PromotionId).ToArray():[];
                if(fresh.Length!=1||promo.Length!=1||ZiniaoReadOnlyExecutor.Money(fresh[0].BasePriceText)!=previous.BasePrice)return Review("再次回读的商品、活动或原价不一致，不再提交，需核对。");
                var freshPrice=ZiniaoReadOnlyExecutor.Money(promo[0].PriceText);
                if(freshPrice==input.TargetPrice)return new(RowStatus.Succeeded,"降价回读核验","再次回读确认已到目标价，未重复提交。","cut-reconciled",Observe(plan,fresh[0]));
                if(freshPrice!=previous.Before)return Review("两次回读价格不稳定，本轮不提交。",true,Observe(plan,fresh[0]));
            }
            await client.PrepareAsync(plan,ct);
            checkpoint(plan); // Must be durable before the only save attempt.
            submitted=true;await client.SubmitAsync(plan,ct);
            var after=await client.VerifyAsync(plan,ct);
            var observation=Observe(plan,after);
            if(ZiniaoReadOnlyExecutor.UnderReview(after))return Review("商品需审核未激活，保留待核对："+after.ListingStatus,observed:observation);
            if(ZiniaoReadOnlyExecutor.Money(after.BasePriceText)!=basePrice||Id(after.ItemId)!=Id(product.ItemId)||!string.IsNullOrEmpty(after.Sku)&&after.Sku!=input.Sku)return Review("保存后商品或原价发生变化，不再提交，需人工核对。",observed:observation);
            if(PriceReadback.Failure(plan,after,basePrice.Value,plan.PromotionId,allowManaged:true) is {} reason)return Review("保存后核验："+reason+"；已记录提交，下轮先回读。",true,observation);
            if(after.ManagedPriceText!=null)return new(RowStatus.Succeeded,"商品管理回读核验",$"商品管理独立核验已到目标价 BRL {input.TargetPrice:0.00}；平台状态：{after.ListingStatus}，不修改审核状态。","cut-manager-reconciled",observation);
            return new(RowStatus.Succeeded,preserveSubsidy?"保留补贴活动并报名普通活动":joining?"普通活动报名":"活动内降价",$"{(joining?"普通活动已生效，":"")}已核验 {before:0.00} → {input.TargetPrice:0.00} BRL，商品、活动与原价一致。{(preserveSubsidy?" 原有补贴活动保留，实际成交价仍可能由其他生效活动决定。":"")}","cut-verified",observation);
        }
        catch(VerificationRequiredException){throw;}
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(Exception e)when(e is AppException or IOException or OperationCanceledException or System.Net.Http.HttpRequestException or System.Net.WebSockets.WebSocketException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return Review(submitted?"已尝试保存但结果未知，下轮先回读实际价格。":e is AppException?e.Message:"连接、页面或记录写入失败，未提交价格。",submitted||e is not AppException{Status:422}) with{RetryReason=TransientRetry.FromException(e)};
        }
        finally{await client.CloseEditorAsync();}
    }
    static string Id(string value)=>value.Replace("MLB","",StringComparison.OrdinalIgnoreCase).TrimStart('#','-');
    static bool SameProduct(ZiniaoProduct a,ZiniaoProduct b)=>Id(a.ItemId)==Id(b.ItemId)&&a.Sku==b.Sku&&a.Title==b.Title&&a.BasePriceText==b.BasePriceText&&a.Promotions.OrderBy(p=>p.Id,StringComparer.Ordinal).SequenceEqual(b.Promotions.OrderBy(p=>p.Id,StringComparer.Ordinal));
    static PriceObservation Observe(PriceCutPlan plan,ZiniaoProduct p)=>PriceReadback.Observe(plan,p);
}
