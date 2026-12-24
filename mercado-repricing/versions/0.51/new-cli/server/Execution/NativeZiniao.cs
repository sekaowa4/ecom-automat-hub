using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Repricing.Execution;

public class NativeZiniao(IConfiguration config,Repricing.Move.UpSellerMove? upSeller=null):IZiniaoPriceCutClient,IAsyncDisposable
{
    public async Task<ExecutionResult?> VerifyRejoinPriceAsync(PriceCutPlan plan,CancellationToken ct)
    {
        if(upSeller==null)return null;
        using var timing=Track("UpSeller重报价格回读");
        ExecutionResult Review(string message)=>new(RowStatus.NeedsReview,"退出后重报提价",message,"upseller-rejoin-review");
        try
        {
            var (current,basePrice)=await upSeller.ConfirmSyncedPrice(plan.Store.Name,plan.Input,plan.Product.ItemId,plan.Input.TargetPrice,plan.BasePrice,ct);
            if(current!=plan.Input.TargetPrice||basePrice!=plan.BasePrice)
                return await StoreReview.ReadAsync(this,Review($"重报已提交，UpSeller 多次同步后售价 {current:0.00} BRL 或原价 {basePrice:0.00} BRL 与预期不符，保留提交记录。"),plan,ct);
            var observed=new PriceObservation(plan.Store.Id,plan.Product.ItemId,plan.Product.Title,plan.Product.BasePriceText,current,0,[],DateTimeOffset.UtcNow)
                {ReadbackNote="UpSeller 同步核对商品售价和原价。"};
            return new(RowStatus.Succeeded,"退出后重报提价",$"UpSeller 已同步确认生效售价 {current:0.00} BRL、原价 {basePrice:0.00} BRL。","upseller-rejoin-verified",observed);
        }
        catch(VerificationRequiredException){throw;}
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(Exception e) when(e is AppException or HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or IOException)
        {
            var review=Review("重报已提交，UpSeller 同步价格暂未确认，保留提交记录。"+(e is AppException {Status:422 or 502 or 503 or 504}?e.Message:$"（{e.GetType().Name}）")) with {RetryReason=Repricing.Move.UpSellerMove.PriceRetryReason(e)};
            return e is AppException {Status:422} && e.Message.Contains("商品未唯一匹配")
                ? await StoreReview.ReadAsync(this,review,plan,ct) : review;
        }
    }
    public async Task<ExecutionResult?> ExecuteStockoutBaseAsync(ZiniaoStore store,PriceInput input,Action<PriceCutPlan> checkpoint,CancellationToken ct)
    {
        if(upSeller==null)return null;
        return await upSeller.ExecuteBasePrice(store,input,checkpoint,null,ct,executionReporter,confirmedStockout:true);
    }
    public async Task<ExecutionResult?> ExecuteUpSellerBaseAsync(ZiniaoStore store,PriceInput input,Action<PriceCutPlan> checkpoint,PriceCutPlan? previous,CancellationToken ct){
        using var timing=Track("UpSeller原价完整流程");
        if(upSeller==null)return null;
        var saved=previous;
        var result=await upSeller.ExecuteBasePrice(store,input,plan=>{checkpoint(plan);saved=plan;},previous,ct,executionReporter);
        if(result.Status!=RowStatus.NeedsReview || result.RetryReason!=null || input.ItemId==null)return result;
        if(saved==null && !result.Message.Contains("未唯一匹配"))return result;
        var binding=saved??new PriceCutPlan(store,input,new(input.ItemId,input.Sku,"","",[]),"",0,0,ChangeBase:true);
        var detail=await StoreReview.ReadAsync(this,result,binding,ct);
        return saved==null ? detail with {Retryable=false,RetryReason=null} : detail;
    }
    Action<VerificationUpdate>? verificationReporter;
    Action<ExecutionMetric>? executionReporter;
    public void SetExecutionReporter(Action<ExecutionMetric>? report)=>executionReporter=report;
    public void SetVerificationReporter(Action<VerificationUpdate>? report){verificationReporter=report;if(session!=null)session.VerificationReporter=report;}
    ReadOnlyCdp.Session? session;string? sessionStore;
    (string Store,string Sku,string Item,long At)? verifiedPlanningRead;
    static string ItemId(string value)=>value.Replace("MLB","",StringComparison.OrdinalIgnoreCase).TrimStart('#','-');
    OperationTimer Track(string stage)=>new(this,stage);
    sealed class OperationTimer(NativeZiniao owner,string stage):IDisposable
    {
        readonly Stopwatch timer=Stopwatch.StartNew();
        readonly ReadOnlyCdp.Session? original=owner.session;
        readonly int commands=owner.session?.CommandCount??0,navigations=owner.session?.NavigationCount??0;
        public void Dispose()
        {
            var current=original??owner.session;
            try{owner.executionReporter?.Invoke(new(stage,timer.ElapsedMilliseconds,Math.Max(0,(current?.CommandCount??0)-commands),Math.Max(0,(current?.NavigationCount??0)-navigations)));}catch{/* Timing diagnostics must never affect a price submission. */}
        }
    }
    ZiniaoBridge Bridge=>new ZiniaoBridge(config);
    public string? Executable
    {
        get
        {
            var configured=config["Ziniao:Executable"];
            if(!string.IsNullOrWhiteSpace(configured))return Path.IsPathFullyQualified(configured)&&File.Exists(configured)?configured:null;
            var native=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"ziniaobrowser","cli","ziniao.exe");
            return File.Exists(native)?native:null;
        }
    }
    public async Task<ZiniaoStore[]> StoresAsync(CancellationToken ct)
    {
        using var timing=Track("店铺配置读取");
        if(Bridge is {} bridge)return await bridge.StoresAsync(ct);
        var executable=Executable??throw new AppException("未找到紫鸟客户端自带命令，请安装并登录紫鸟。",409);
        using var doc=await Cli(executable,["browser","list","--all","--json"],ct);
        return doc.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(s=>new ZiniaoStore(s.GetProperty("storeId").GetString()!,s.GetProperty("storeName").GetString()!,s.GetProperty("platformName").GetString()??"")).ToArray();
    }
    public bool ConfirmedEmptySearch=>session?.ConfirmedEmptySearch==true;
    public async Task<ZiniaoProduct[]> ReadAsync(ZiniaoStore store,PriceInput input,CancellationToken ct)
    {
        verifiedPlanningRead=null;
        using var timing=Track("促销读取");
        await EnsureSessionAsync(store,ct);
        try
        {
            try{return await session!.ReadAsync(input,ct,expandMorePromotions:true);}
            catch(AppException e) when(!ct.IsCancellationRequested&&Bridge is {} bridge&&ZiniaoBridge.IsReadConnectionFailure(e))
            {
                await CloseAsync();
                await bridge.CloseStoreAsync(store,ct);
                await EnsureSessionAsync(store,ct);
                return await session!.ReadAsync(input,ct,expandMorePromotions:true);
            }
        }
        catch(VerificationRequiredException){throw;}catch{await CloseAsync();throw;}
    }
    public async Task<ZiniaoProduct[]> ReadForPlanningAsync(ZiniaoStore store,PriceInput input,CancellationToken ct)
    {
        var previous=verifiedPlanningRead;verifiedPlanningRead=null;
        var reuse=previous is {} p&&p.Store==store.Id&&p.Sku==input.Sku&&input.ItemId is {} item&&p.Item==ItemId(item)&&Environment.TickCount64-p.At is >=0 and <=15000&&sessionStore==store.Id&&session?.RequiresReconnect==false;
        if(!reuse)return await ReadAsync(store,input,ct);
        using var timing=Track("同商品计划读取");await EnsureSessionAsync(store,ct);
        // Only planning can reuse a just-verified document. Session still checks URL, loader and editor state.
        try{return await session!.ReadAsync(input,ct,expandMorePromotions:true,reuseDocument:true);}catch(VerificationRequiredException){throw;}catch{await CloseAsync();throw;}
    }
    public async Task<(ZiniaoProduct[] Products,bool HasNext,int UnresolvedGroups)> ReadSubsidyPageAsync(ZiniaoStore store,int page,CancellationToken ct)
    {
        if(page<1)throw new ArgumentOutOfRangeException(nameof(page));
        verifiedPlanningRead=null;
        var input=new PriceInput(store.Id,"MLB","BRL","",null,null,null,0,null,false,false,null);
        for(var attempt=1;;attempt++)
        {
            try
            {
                await EnsureSessionAsync(store,ct);
                var products=await session!.ReadAsync(input,ct,resolveIdentity:false,expandMorePromotions:true,subsidyPage:page);
                return (products,await session.HasNextSubsidyPageAsync(ct),session.UnresolvedSubsidyGroups);
            }
            catch(VerificationRequiredException){throw;}
            catch(Exception e) when(!ct.IsCancellationRequested &&
                (e is IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException ||
                 e is AppException app && TransientRetry.FromException(app)!=null))
            {
                try{await CloseAsync();}catch(IOException){}catch(System.Net.WebSockets.WebSocketException){}
                if(attempt>=6)throw new AppException($"补贴筛查第 {page} 页连接失败，已重连6次；本轮尚未进入报名。原因：{e.Message}",409);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(attempt,3)),ct);
            }
        }
    }

    public async Task<ZiniaoProduct[]> ReadSubsidyCandidatePageAsync(ZiniaoStore store,PriceInput input,int page,bool refresh,CancellationToken ct)
    {
        try
        {
            await EnsureSessionAsync(store,ct);
            return await session!.ReadAsync(input,ct,resolveIdentity:false,expandMorePromotions:true,reuseDocument:!refresh,subsidyPage:page);
        }
        catch(Exception e) when(!ct.IsCancellationRequested&&TransientRetry.FromException(e)!=null)
        {
            await CloseAsync();
            return [];
        }
    }

    public async Task<ZiniaoProduct[]> ReadWeekendAsync(ZiniaoStore store,PriceInput input,CancellationToken ct)
    {
        verifiedPlanningRead=null;
        using var timing=Track("周末活动读取");
        await EnsureSessionAsync(store,ct);
        try{return await session!.ReadWeekendAsync(input,ct);}catch(VerificationRequiredException){throw;}catch{await CloseAsync();throw;}
    }
    public async Task<ZiniaoProduct[]> ReadManagerAsync(ZiniaoStore store,PriceInput input,CancellationToken ct,bool reuseDocument=false)
    {
        verifiedPlanningRead=null;
        using var timing=Track("商品管理读取");
        await EnsureSessionAsync(store,ct);
        try{
            var rows=await session!.ReadManagerAsync(input,ct,reuseDocument);
            if(input.ItemId!=null&&!rows.Any(p=>p.ItemId==ItemId(input.ItemId)&&p.Sku==input.Sku))
                return (await session.ReadAsync(input,ct,resolveIdentity:false,expandMorePromotions:true)).Where(p=>p.ItemId==ItemId(input.ItemId)&&p.Sku==input.Sku).Select(p=>p with{PriceReadbackNote="商品管理未返回独立子商品；已在新页面按精确 SKU 和商品 ID 回读。"}).ToArray();
            return rows;
        }catch(VerificationRequiredException){throw;}catch{await CloseAsync();throw;}
    }
    public async Task<ReadOnlyCdp.Session> VideoSessionAsync(ZiniaoStore store,CancellationToken ct){await EnsureSessionAsync(store,ct,useBridge:true);return session!;}
    async Task EnsureSessionAsync(ZiniaoStore store,CancellationToken ct,bool useBridge=true)
    {
        if(!Regex.IsMatch(store.Id,@"^\d{1,30}$"))throw new AppException("紫鸟返回的店铺 ID 格式无法识别。");
        if(sessionStore!=store.Id||session?.RequiresReconnect==true)await CloseAsync();
        if(session!=null)return;
        if(useBridge&&Bridge is {} bridge)
        {
            session=await bridge.OpenAsync(store,ct);
            session.VerificationReporter=verificationReporter;sessionStore=store.Id;
            return;
        }
        var executable=Executable??throw new AppException("紫鸟命令不可用。",409);
        // Agent startup is delegated to the client; no profile reset or authentication material is read.
        using var started=await Cli(executable,["browser","start","--id",store.Id,"--mode","agent","--json"],ct);
        var ports=await Ports(store.Id,ct);
        if(ports.Length!=1)throw new AppException("未能唯一确定该店铺的页面控制通道，请在紫鸟中检查店铺 Agent 状态后重试。",409);
        session=await ReadOnlyCdp.OpenAsync(ports[0],ct,videoFallback:!useBridge);session.VerificationReporter=verificationReporter;sessionStore=store.Id;
    }
    ReadOnlyCdp.Session For(PriceCutPlan plan)=>session!=null&&sessionStore==plan.Store.Id?session:throw new AppException("店铺工作标签已变化，禁止提交。",409);
    public async Task<decimal?> PreviewNetAsync(PriceCutPlan plan,CancellationToken ct){verifiedPlanningRead=null;using var timing=Track("主列净收试算");return await For(plan).PreviewNetAsync(plan,ct);}
    async Task Timed(string stage,Func<Task> action){verifiedPlanningRead=null;using var timing=Track(stage);await action();}
    public Task PrepareExitAsync(PriceCutPlan plan,CancellationToken ct)
    {


        return Timed("退出活动准备",()=>For(plan).PrepareExitAsync(plan,ct));
    }
    public Task ConfirmExitAsync(PriceCutPlan plan,CancellationToken ct)=>Timed("退出活动确认",()=>For(plan).ConfirmExitAsync(plan,ct));
    public Task PrepareAsync(PriceCutPlan plan,CancellationToken ct)=>Timed("价格编辑准备",()=>For(plan).PrepareAsync(plan,ct));
    public Task SubmitAsync(PriceCutPlan plan,CancellationToken ct)=>Timed("价格保存",()=>For(plan).SubmitAsync(plan,ct));
    public Task PrepareBaseAsync(PriceCutPlan plan,CancellationToken ct)=>Timed("原价编辑准备",()=>For(plan).PrepareBaseAsync(plan,ct));
    public Task SubmitBaseAsync(PriceCutPlan plan,CancellationToken ct)=>Timed("原价保存",()=>For(plan).SubmitBaseAsync(plan,ct));
    public Task SubmitBaseAsync(PriceCutPlan plan,CancellationToken ct,Action<string,string> accepted)=>Timed("原价保存",()=>For(plan).SubmitBaseAsync(plan,ct,accepted));
    public async Task WaitBaseSaveAsync(PriceCutPlan plan,CancellationToken ct){await EnsureSessionAsync(plan.Store,ct);await For(plan).WaitBaseSaveAsync(plan,ct);}
    public async Task<ZiniaoProduct> VerifyAsync(PriceCutPlan plan,CancellationToken ct)
    {
        verifiedPlanningRead=null;
        using var timing=Track("最终价格核验");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(360));ct=timeout.Token;
        var confirmation=new PriceReadbackConfirmation();
        if(plan.DirectBaseOnly&&For(plan).UsesBridge)
        {
            for(int i=0;i<ExecutionTiming.VerifyReads;i++)
            {
                var products=(await ReadAsync(plan.Store,plan.Input with{ItemId=plan.Product.ItemId},ct)).Where(p=>p.ItemId==plan.Product.ItemId&&p.Sku==plan.Input.Sku).ToArray();
                if(products.Length!=1)throw new AppException("回读时商品未唯一匹配，保存结果未知。",409);
                var observed=products[0];if(ZiniaoReadOnlyExecutor.UnderReview(observed))return observed;if(observed.Promotions.Any(p=>p.Active))throw new AppException("回读发现生效活动，保留现有活动并停止；不重复保存。",422);
                var price=await For(plan).ReadBaseReadbackAsync(plan,ct);
                var row=observed with{BasePriceText=price.GetProperty("priceText").GetString()!,ManagedPriceText=null,PriceReadbackNote="平台保存批次完成后，从两次新建的编辑会话独立回读原价；未使用旧批次快照。"};
                if(confirmation.Observe(row,price.GetProperty("reached").GetBoolean(),true))return row;
                if(!price.GetProperty("reached").GetBoolean())await Task.Delay(1000,ct);
            }
            throw new AppException("两次独立新会话未确认目标原价，不重复保存。",409);
        }
        ZiniaoProduct? firstFreshSnapshot=null;
        for(int i=0;i<ExecutionTiming.VerifyReads;i++)
        {
            var confirmRefresh=confirmation.NeedsRefresh;
            await Task.Delay(confirmRefresh?250:ExecutionTiming.VerifyDelay(i),ct);
            var refresh=confirmRefresh||ExecutionTiming.RefreshVerification(i);
            var rows=(await (plan.DirectBaseOnly?ReadManagerAsync(plan.Store,plan.Input,ct,reuseDocument:!refresh):ReadBoundVerification(plan,ct,reuseDocument:!refresh))).Where(p=>p.ItemId==plan.Product.ItemId&&(p.Sku==plan.Input.Sku||!plan.ChangeBase&&p.Sku=="")).ToArray();
            if(rows.Length!=1)throw new AppException("回读时商品未唯一匹配，保存结果未知。",409);
            var row=rows[0];if(ZiniaoReadOnlyExecutor.UnderReview(row))return row;var active=row.Promotions.Where(p=>p.Id==(plan.RejoinPromotionId??plan.PromotionId)&&p.Active).ToArray();
            var failure=PriceReadback.Failure(plan,row,plan.BasePrice,plan.RejoinPromotionId??plan.PromotionId,allowManaged:!plan.Rejoin);
            if(!plan.ChangeBase)
            {
                if(failure==null){if(confirmation.Observe(row,true,refresh))return Verified(plan,row);continue;}
                confirmation.Observe(row,false,refresh);
            }
            if(refresh&&!plan.ChangeBase&&plan.DiscountBase==null&&failure!=null)
            {
                if(firstFreshSnapshot is {} first&&PriceReadback.SameSnapshot(first,row))return row;
                firstFreshSnapshot=row;
            }
            if(i%4==3&&!plan.ChangeBase&&active.Length==1&&row.Promotions.Count(p=>p.Active)==1&&active[0].Id.StartsWith("C-",StringComparison.Ordinal)&&ZiniaoReadOnlyExecutor.Money(active[0].PriceText)!=plan.Input.TargetPrice)
            {
                var managed=await ReadManagerAsync(plan.Store,plan.Input with{ItemId=plan.Product.ItemId},ct);
                if(managed.Length==1&&PriceReadback.ReconcileManager(plan,row,managed[0]) is {} reconciled)
                {
                    var second=await ReadManagerAsync(plan.Store,plan.Input with{ItemId=plan.Product.ItemId},ct);
                    if(second.Length==1&&PriceReadback.ReconcileManager(plan,row,second[0]) is {} fresh&&PriceReadback.SameSnapshot(reconciled,fresh))return fresh;
                }
            }
            if(plan.DiscountBase is decimal adjusted)
            {
                var actualBase=ZiniaoReadOnlyExecutor.Money(row.BasePriceText);
                if(actualBase==adjusted&&plan.Stage=="discount-join"&&row.Promotions.Where(p=>p.Active).ToArray() is [var joined]&&joined.Id==plan.DiscountPromotionId&&ZiniaoReadOnlyExecutor.Money(joined.PriceText)==plan.Input.TargetPrice)
                {if(confirmation.Observe(row,true,refresh))return row;continue;}
                if(actualBase==adjusted&&plan.Stage=="discount-base"&&!row.Promotions.Any(p=>p.Active)&&await For(plan).VerifyBaseAsync(plan,ct))
                {if(confirmation.Observe(row,true,refresh))return row;continue;}
                if(actualBase!=plan.BasePrice&&actualBase!=adjusted)return row;
                confirmation.Observe(row,false,refresh);
                continue;
            }
            if(plan.ChangeBase)
            {
                if(ZiniaoReadOnlyExecutor.Money(row.BasePriceText)==plan.Input.TargetPrice&&!row.Promotions.Any(p=>p.Active)&&await For(plan).VerifyBaseAsync(plan,ct))
                {if(confirmation.Observe(row,true,refresh))return row;continue;}
                if(ZiniaoReadOnlyExecutor.Money(row.BasePriceText)!=plan.BasePrice&&ZiniaoReadOnlyExecutor.Money(row.BasePriceText)!=plan.Input.TargetPrice)return row;
                confirmation.Observe(row,false,refresh);continue;
            }
            if(ZiniaoReadOnlyExecutor.Money(row.BasePriceText)!=plan.BasePrice)return row;
        }
        throw new AppException("等待平台刷新后仍未读到目标价；不自动重复保存。",409);
    }
    ZiniaoProduct Verified(PriceCutPlan plan,ZiniaoProduct row)
    {
        if(!plan.ChangeBase&&plan.DiscountBase==null&&row.Sku==plan.Input.Sku&&Regex.IsMatch(ItemId(row.ItemId),@"^\d{1,30}$"))verifiedPlanningRead=(plan.Store.Id,plan.Input.Sku,ItemId(row.ItemId),Environment.TickCount64);
        return row;
    }
    async Task<ZiniaoProduct[]> ReadBoundVerification(PriceCutPlan plan,CancellationToken ct,bool reuseDocument)
    {
        var item=ItemId(plan.Product.ItemId);
        var bound=(!plan.ChangeBase||plan.BaseReadbackOnly)&&plan.DiscountBase==null&&plan.Product.Sku==plan.Input.Sku&&Regex.IsMatch(item,@"^\d{1,30}$")&&(plan.Input.ItemId==null||ItemId(plan.Input.ItemId)==item);
        if(!bound)return reuseDocument?await ReadVerificationDocument(plan,ct):await ReadAsync(plan.Store,plan.Input with{ItemId=null},ct);
        using var timing=Track(reuseDocument?"同文档核验轮询":"绑定商品核验");await EnsureSessionAsync(plan.Store,ct);
        ZiniaoProduct[] rows;
        try{rows=await session!.ReadAsync(plan.Input with{ItemId=item},ct,resolveIdentity:false,expandMorePromotions:true,reuseDocument:reuseDocument);}catch(VerificationRequiredException){throw;}catch{await CloseAsync();throw;}
        // The durable plan already binds the item. Never infer an unproven SKU or cache a price as a readback.
        if(rows.Count(p=>PriceReadback.SameIdentity(plan,p))==1)return rows;
        return await ReadAsync(plan.Store,plan.Input with{ItemId=null},ct);
    }
    async Task<ZiniaoProduct[]> ReadVerificationDocument(PriceCutPlan plan,CancellationToken ct)
    {
        using var timing=Track("同文档核验轮询");
        await EnsureSessionAsync(plan.Store,ct);
        try{return await session!.ReadAsync(plan.Input with{ItemId=null},ct,reuseDocument:true);}catch(VerificationRequiredException){throw;}catch{await CloseAsync();throw;}
    }
    public async Task CloseEditorAsync()
    {
        var candidate=verifiedPlanningRead;verifiedPlanningRead=null;
        if(session==null)return;
        if(candidate is {} p&&Environment.TickCount64-p.At is >=0 and <=15000)
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try{if(await session.IsCleanDocumentAsync(timeout.Token)){verifiedPlanningRead=candidate;return;}}
            catch(VerificationRequiredException){throw;}catch{/* Fall back to normal cleanup without document reuse. */}
        }
        await session.CancelAsync();
    }
    public async Task CloseAsync(){verifiedPlanningRead=null;var previous=session;session=null;sessionStore=null;if(previous!=null)await previous.DisposeAsync();}
    public async ValueTask DisposeAsync()=>await CloseAsync();
    static async Task<JsonDocument> Cli(string executable,string[] args,CancellationToken ct)
    {
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        foreach(var arg in args)start.ArgumentList.Add(arg);
        var output=await Run(start,TimeSpan.FromSeconds(100),ct);
        foreach(var line in output.Split('\n').Reverse())
        {
            if(!line.TrimStart().StartsWith('{'))continue;
            JsonDocument doc;try{doc=JsonDocument.Parse(line);}catch(JsonException){continue;}
            if(!doc.RootElement.TryGetProperty("ok",out var ok)){doc.Dispose();continue;}
            if(ok.ValueKind==JsonValueKind.True)return doc;
            doc.Dispose();throw new AppException("紫鸟未完成命令，请检查客户端登录、店铺权限或 Agent 启动状态；未提交业务变更。",409);
        }
        throw new AppException("紫鸟命令未返回可识别的结果，请检查客户端版本。",409);
    }
    static async Task<int[]> Ports(string storeId,CancellationToken ct)
    {
        const string script="""
        $ErrorActionPreference='Stop'
        $taskId=$env:REPRICING_STORE_ID
        $taskProcesses=@(Get-CimInstance Win32_Process -Filter "Name='ziniaobrowser.exe'" | Where-Object { $_.CommandLine -notmatch '--type=' -and $_.CommandLine -match ('(?<!\d)'+[regex]::Escape($taskId)+'(?!\d)') })
        $taskPids=@($taskProcesses.ProcessId)
        # netstat avoids the slow system-wide NetTCPConnection CIM provider.
        $taskTable=(& "$env:WINDIR\System32\netstat.exe" -ano -p TCP) -join "`n"
        if($LASTEXITCODE -ne 0){throw 'Local TCP listener discovery failed'}
        @{processIds=$taskPids;table=$taskTable} | ConvertTo-Json -Compress
        """;
        var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","WindowsPowerShell","v1.0","powershell.exe")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8};
        foreach(var arg in new[]{"-NoProfile","-NonInteractive","-EncodedCommand",Convert.ToBase64String(Encoding.Unicode.GetBytes(script))})start.ArgumentList.Add(arg);
        start.Environment["REPRICING_STORE_ID"]=storeId;
        var text=await Run(start,TimeSpan.FromSeconds(20),ct);
        using var snapshot=JsonDocument.Parse(text);
        var candidates=ZiniaoPortDiscovery.Parse(snapshot.RootElement.GetProperty("table").GetString()??"",snapshot.RootElement.GetProperty("processIds").EnumerateArray().Select(p=>p.GetInt32()));var result=new List<int>();
        using var http=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(2)};
        foreach(var port in candidates.Where(p=>p is >0 and <=65535))
        {
            try{using var doc=JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/version",ct));if(doc.RootElement.TryGetProperty("webSocketDebuggerUrl",out _))result.Add(port);}
            catch(Exception e)when(e is HttpRequestException or JsonException or OperationCanceledException){if(ct.IsCancellationRequested)throw;}
        }
        return result.ToArray();
    }
    internal static async Task<string> Run(ProcessStartInfo start,TimeSpan limit,CancellationToken ct,string? input=null,bool allowNonZero=false,bool allowTextSuccess=false)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(limit);
        using var process=new Process{StartInfo=start};var running=false;
        try
        {
            process.Start();running=true;var stdout=process.StandardOutput.ReadToEndAsync(timeout.Token);var stderr=process.StandardError.ReadToEndAsync(timeout.Token);
            if(input!=null){await process.StandardInput.WriteAsync(input.AsMemory(),timeout.Token);process.StandardInput.Close();}
            await process.WaitForExitAsync(timeout.Token);await Task.WhenAll(stdout,stderr);
            if(process.ExitCode!=0&&!allowNonZero)throw new AppException("紫鸟本地命令执行失败，请检查客户端和系统权限。",409);
            if(stdout.Result.Length>2_000_000)throw new AppException("紫鸟返回数据超出读取上限。");
            if(allowTextSuccess&&process.ExitCode!=0&&string.IsNullOrWhiteSpace(stdout.Result))throw new AppException("紫鸟关闭店铺失败。",409);
            if(allowNonZero&&!(allowTextSuccess&&process.ExitCode==0)&&string.IsNullOrWhiteSpace(stdout.Result)&&!string.IsNullOrWhiteSpace(stderr.Result))throw new AppException("新版紫鸟命令退出码 "+process.ExitCode+"："+stderr.Result[..Math.Min(240,stderr.Result.Length)],409);
            return stdout.Result;
        }
        catch(System.ComponentModel.Win32Exception){throw new AppException("无法运行紫鸟命令，请检查安装位置与权限。",409);}
        finally{if(running&&!process.HasExited)process.Kill(entireProcessTree:true);}
    }
}
