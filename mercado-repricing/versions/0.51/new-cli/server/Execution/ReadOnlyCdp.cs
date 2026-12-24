using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
namespace Repricing.Execution;

// Owns only the dedicated target it creates; user tabs are never enumerated for reuse or closed.
public sealed partial class ReadOnlyCdp: IAsyncDisposable
{
    readonly ClientWebSocket socket=new();int sequence;
    readonly Func<string,object,CancellationToken,Task<JsonElement>>? bridge;
    public ReadOnlyCdp(){}
    ReadOnlyCdp(Func<string,object,CancellationToken,Task<JsonElement>> bridge)=>this.bridge=bridge;
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    static AppException TransportError(string stage,Exception error,ClientWebSocket socket)
    {
        var detail=error switch{
            WebSocketException ws=>ws.WebSocketErrorCode.ToString(),
            OperationCanceledException=>"超时",
            HttpRequestException http=>http.HttpRequestError.ToString(),
            _=>error.GetType().Name};
        if(socket.HttpStatusCode is {} status&&(int)status>0)detail+=" HTTP "+(int)status;
        if(error.GetBaseException() is System.Net.Sockets.SocketException cause)detail+=" "+cause.SocketErrorCode;
        return new AppException($"紫鸟本机 {stage} 连接失败（{detail}）",503);
    }
    async Task Connect(Uri uri,CancellationToken ct)
    {
        if(uri.Scheme!="ws"||uri.Host!="127.0.0.1")throw new AppException("拒绝连接非本机紫鸟端口。");
        socket.Options.Proxy=null;
        socket.Options.CollectHttpResponseDetails=true;
        await socket.ConnectAsync(uri,ct);
    }
    async Task<JsonElement> Send(string method,object parameters,CancellationToken ct)
    {
        var id=++sequence;if(bridge!=null)return await bridge(method,parameters,ct);var bytes=JsonSerializer.SerializeToUtf8Bytes(new{id,method,@params=parameters});
        await socket.SendAsync(bytes,WebSocketMessageType.Text,true,ct);
        var buffer=new byte[16384];
        while(true)
        {
            using var message=new MemoryStream();WebSocketReceiveResult part;
            do{part=await socket.ReceiveAsync(new ArraySegment<byte>(buffer),ct);if(part.MessageType==WebSocketMessageType.Close)throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);message.Write(buffer,0,part.Count);if(message.Length>4_000_000)throw new AppException("页面读取结果超出上限。");}while(!part.EndOfMessage);
            using var doc=JsonDocument.Parse(message.ToArray());var root=doc.RootElement;
            if(!root.TryGetProperty("id",out var response)||response.GetInt32()!=id)continue;
            if(root.TryGetProperty("error",out var error))
            {
                if(method=="DOM.setFileInputFiles"&&error.TryGetProperty("message",out var detail)
                    &&detail.GetString() is "Could not find node with given id" or "No node with given id found" or "Node is not a file input element" or "Could not find object with given id")
                    throw new AppException(Video.VideoQueue.FileSelectionRejected,422);
                throw new AppException("紫鸟页面控制命令未完成，请检查客户端。",409);
            }
            return root.GetProperty("result").Clone();
        }
    }
    public sealed partial class Session: IAsyncDisposable
    {
        public bool ConfirmedEmptySearch {get;private set;}
        public bool UsesBridge=>page.bridge!=null;
        public Action<VerificationUpdate>? VerificationReporter {get;set;}
        bool manualVerificationRequired,connectionInterrupted;
        public bool RequiresReconnect=>manualVerificationRequired||connectionInterrupted||(!UsesBridge&&page.socket.State!=WebSocketState.Open);
        public int CommandCount=>page.sequence;
        public int NavigationCount {get;private set;}
        public void ResetVerificationWait()=>manualVerificationRequired=false;
        string operation="读取页面";
        void Report(string phase,string message)=>VerificationReporter?.Invoke(new(phase,operation,message));
        async Task<JsonElement> PageCommand(string method,object args,CancellationToken ct)
        {
            if(method is "Page.navigate" or "Page.reload")NavigationCount++;
            JsonElement result;
            try{result=await page.Send(method,args,ct);}
            catch(Exception e)when(e is WebSocketException or IOException or OperationCanceledException)
            {
                connectionInterrupted=true;
                Report("connection-failed",$"页面命令 {method} 的控制通道已中断；释放旧通道后先重新读取，不重放提交。");
                if(e is OperationCanceledException)throw;
                throw TransportError("页面命令 "+method,e,page.socket);
            }
            catch(AppException)
            {
                Report("checking",$"页面命令 {method} 失败，检查验证状态；不重放该命令。");
                if(await WaitAutomaticVerificationAsync(ct))throw new AppException($"页面命令 {method} 被验证跳转打断；验证已通过，先回读原操作结果，禁止重放保存。",409);
                Report("checked","当前未发现验证页；保留原错误，保存结果先回读。");
                throw;
            }
            if(method=="Page.navigate"&&result.TryGetProperty("errorText",out var error)&&error.ValueKind==JsonValueKind.String&&!string.IsNullOrEmpty(error.GetString()))
            {
                var code=System.Text.RegularExpressions.Regex.Match(error.GetString()!,@"^(?:net::)?(ERR_[A-Z0-9_]{1,60})$").Groups[1].Value;
                var cause=code switch
                {
                    "ERR_PROXY_CONNECTION_FAILED" or "ERR_TUNNEL_CONNECTION_FAILED" or "ERR_SOCKS_CONNECTION_FAILED" or "ERR_PROXY_AUTH_UNSUPPORTED"=>"紫鸟店铺代理连接失败",
                    "ERR_TIMED_OUT" or "ERR_CONNECTION_TIMED_OUT"=>"店铺网络请求超时",
                    "ERR_NAME_NOT_RESOLVED"=>"店铺网络域名解析失败",
                    _=>"平台页面导航失败"
                };
                var message=$"{cause}{(code.Length>0?$"（{code}）":"")}；本机页面控制通道已连接。请在紫鸟检查该店铺代理与网页访问；未重复提交价格，恢复后先回读原操作结果。";
                Report("navigation-failed",message);throw new AppException(message,409);
            }
            return result;
        }
        readonly ReadOnlyCdp browser,page;readonly string target;string? currentUrl;string? loader;string? baseEditorEntry;string? lastBaseReadbackPath;bool baseAlreadyTarget;(string Store,string Sku,string Item)? baseEditorIdentity;string lastBaseStep="";readonly Dictionary<string,(string EditorUrl,LegacyVariant[] Variants)> legacyVariantIdentityCache=new(StringComparer.Ordinal);
        internal Session(ReadOnlyCdp browser,ReadOnlyCdp page,string target){this.browser=browser;this.page=page;this.target=target;}
        public Task<ZiniaoProduct[]> ReadWeekendAsync(PriceInput input,CancellationToken ct)=>ReadAsync(input,ct,expandMorePromotions:true);
        public async Task<bool> HasNextSubsidyPageAsync(CancellationToken ct)=>
            (await Evaluate("!!document.querySelector('.andes-pagination__button--next:not(.andes-pagination__button--disabled) a')",ct)).GetBoolean();

        public int UnresolvedSubsidyGroups {get;private set;}
        public async Task<ZiniaoProduct[]> ReadAsync(PriceInput input,CancellationToken ct,bool resolveIdentity=true,bool expandMorePromotions=false,bool reuseDocument=false,int? subsidyPage=null,string? parentLookup=null)
        {
            var fullSubsidyScan=subsidyPage!=null&&input.ItemId==null;
            if(fullSubsidyScan)UnresolvedSubsidyGroups=0;
            operation="读取促销活动";var caller=ct;var stage="加载搜索结果";
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.PageRead);ct=timeout.Token;
            try
            {
            var initial=await PageCommand("Page.getFrameTree",new{},ct);
            if(await WaitAutomaticVerificationAsync(ct,initial))initial=await PageCommand("Page.getFrameTree",new{},ct);
            var initialFrame=initial.GetProperty("frameTree").GetProperty("frame");
            string? previousLoader=initialFrame.GetProperty("loaderId").GetString();
            var query=parentLookup??(this.page.bridge!=null?input.Sku:input.ItemId??input.Sku);
            var requestedUrl=subsidyPage is int page
                ?$"https://vendedores.mercadolivre.com.br/anuncios/lista/promos?filters=ml|benefit_active&page={page}"
                :"https://vendedores.mercadolivre.com.br/anuncios/lista/promos?page=1&search="+Uri.EscapeDataString(query);
            var reuse=reuseDocument&&currentUrl==requestedUrl&&loader!=null&&initialFrame.GetProperty("url").GetString()==requestedUrl&&previousLoader==loader;
            var navigationPending=!reuse;
            currentUrl=requestedUrl;
            if(!reuse)
            {
                var navigation=await PageCommand("Page.navigate",new{url=currentUrl},ct);
                loader=navigation.TryGetProperty("loaderId",out var l)?l.GetString():null;
                if(loader==null||loader==previousLoader)await PageCommand("Page.reload",new{ignoreCache=true},ct);
            }
            bool expanded=false,morePromotionsExpanded=false;int groupCount=0,errorReloads=0,poll=0;long lastExpand=0,lastExpandRetry=0,groupHandlerWaitStarted=0,bridgeStarted=Environment.TickCount64;
            Task Poll()=>Task.Delay(ExecutionTiming.ReadPollDelay(poll++),ct);
            while(true)
            {
                JsonElement value,frame;
                if(this.page.bridge!=null)
                {
                    value=await EvaluateAfterVerification(SnapshotScript,ct);
                    frame=value;
                    var document=value.GetProperty("loaderId").GetString();
                    var url=value.GetProperty("url").GetString();
                    if(navigationPending&&(document==previousLoader||url!=currentUrl)){await Poll();continue;}
                    navigationPending=false;
                    if(document!=loader){loader=document;expanded=false;morePromotionsExpanded=false;groupCount=0;}
                    if(!value.GetProperty("ready").GetBoolean()&&Environment.TickCount64-bridgeStarted>=45000)
                        throw new AppException("促销页面45秒未返回可读结果；未提交价格。",409);
                }
                else
                {
                // Loader guards stop the previous SKU's document being mistaken for a freshly read result.
                var tree=await PageCommand("Page.getFrameTree",new{},ct);
                if(await WaitAutomaticVerificationAsync(ct,tree)){tree=await PageCommand("Page.getFrameTree",new{},ct);loader=tree.GetProperty("frameTree").GetProperty("frame").GetProperty("loaderId").GetString();}
                frame=tree.GetProperty("frameTree").GetProperty("frame");
                // A same-URL navigation can still expose the previous document until commit.
                if(navigationPending&&(frame.GetProperty("loaderId").GetString()==previousLoader||frame.GetProperty("url").GetString()!=currentUrl)){await Poll();continue;}
                navigationPending=false;
                if(loader!=null&&frame.GetProperty("loaderId").GetString()!=loader)
                {
                    // A same-search reload has a new loader; waiting for the discarded loader never completes.
                    if(frame.GetProperty("url").GetString()!=currentUrl){await Task.Delay(300,ct);continue;}
                    loader=frame.GetProperty("loaderId").GetString();expanded=false;morePromotionsExpanded=false;groupCount=0;
                }
                // This frame was just checked above; retain the post-evaluation verification guard.
                value=await EvaluateAfterVerification(SnapshotScript,ct);
                }
                if(reuse&&value.TryGetProperty("editorOpen",out var editing)&&editing.GetBoolean())throw new AppException("核验页面仍有编辑框，结果未知；未重放提交。",409);
                var href=value.GetProperty("url").GetString()??"";
                if(href!="about:blank"&&!href.StartsWith("https://vendedores.mercadolivre.com.br/anuncios/lista/promos",StringComparison.Ordinal))throw new AppException("店铺页面跳转至登录或其他页面，请在紫鸟确认登录后继续。",409);
                if(href==currentUrl&&value.GetProperty("pageError").GetBoolean())
                {
                    if(errorReloads++>=2)throw new AppException("平台返回访问错误页，刷新两次仍未恢复；未提交价格，下轮重试。",409);
                    await Task.Delay(3000,ct);
                    previousLoader=frame.GetProperty("loaderId").GetString();navigationPending=true;
                    var retryNavigation=await PageCommand("Page.navigate",new{url=currentUrl},ct);
                    loader=retryNavigation.TryGetProperty("loaderId",out var retryLoader)?retryLoader.GetString():null;
                    if(loader==null||loader==previousLoader)await PageCommand("Page.reload",new{ignoreCache=true},ct);
                    expanded=false;morePromotionsExpanded=false;groupCount=0;continue;
                }
                if(href==currentUrl&&value.GetProperty("ready").GetBoolean())
                {
                    if(subsidyPage==null&&value.GetProperty("incomplete").GetBoolean())throw new AppException("搜索结果超过一页，不能确认 SKU 唯一性；请补充商品 ID。",409);
                    if(!expanded)
                    {
                        if(!fullSubsidyScan&&value.TryGetProperty("groupHandlersPending",out var pendingHandlers)&&pendingHandlers.GetInt32()>0)
                        {
                            if(groupHandlerWaitStarted==0)groupHandlerWaitStarted=Environment.TickCount64;
                            if(Environment.TickCount64-groupHandlerWaitStarted>=30000)throw new AppException("分组展开按钮尚未加载完成；未提交价格。",409);
                            stage="等待分组展开按钮就绪";await Poll();continue;
                        }
                        groupHandlerWaitStarted=0;
                        groupCount=value.TryGetProperty("expandableGroups",out var groups)&&groups.GetInt32()==0?0:(await Evaluate(ExpandScript,ct)).GetInt32();expanded=true;lastExpand=Environment.TickCount64;
                        if(groupCount>0){stage="等待分组子商品展开";await Poll();continue;}
                    }
                    if(groupCount>0&&value.GetProperty("expandedGroups").GetInt32()<groupCount)
                    {
                        if(this.page.bridge!=null&&subsidyPage==null&&parentLookup==null&&Environment.TickCount64-lastExpand>=10000&&
                            value.TryGetProperty("singleGroupId",out var groupId)&&groupId.GetString() is {Length:>0} parentId)
                        {
                            var siblings=await ReadAsync(input,caller,resolveIdentity:false,expandMorePromotions:expandMorePromotions,parentLookup:parentId);
                            var exact=siblings.Where(p=>p.Sku==input.Sku&&(input.ItemId==null||p.ItemId==input.ItemId.TrimStart('#').Replace("MLB","",StringComparison.OrdinalIgnoreCase))).ToArray();
                            if(exact.Length>0)return exact;
                            throw new AppException("父分组已打开，但未找到精确匹配的子商品。",409);
                        }
                        if(Environment.TickCount64-lastExpand<(this.page.bridge!=null?45000:ExecutionTiming.GroupExpansionWait.TotalMilliseconds))
                        {
                            if(fullSubsidyScan||this.page.bridge!=null&&Environment.TickCount64-lastExpandRetry>=5000){lastExpandRetry=Environment.TickCount64;await Evaluate(ExpandScript,ct);}
                            await Poll();continue;
                        }
                        if(!fullSubsidyScan)throw new AppException("商品分组展开未响应：无法读取对应 SKU 的子商品；未提交价格。",409);
                    }
                    if(expandMorePromotions&&!morePromotionsExpanded)
                    {
                        var script="("+WeekendPromotionExpandScript+")("+JsonSerializer.Serialize(new{sku=input.Sku,itemId=input.ItemId,allRows=fullSubsidyScan},Json)+")";
                        var count=(await Evaluate(script,ct)).GetInt32();morePromotionsExpanded=true;
                        if(count>0){stage="等待目标商品更多促销展开";continue;}
                    }
                    ConfirmedEmptySearch=value.GetProperty("zeroResults").GetBoolean();
                    var products=JsonSerializer.Deserialize<ZiniaoProduct[]>(value.GetProperty("products"),Json)??[];
                    if(fullSubsidyScan)
                    {
                        UnresolvedSubsidyGroups=value.GetProperty("expandableGroups").GetInt32()-value.GetProperty("expandedGroups").GetInt32();
                        var incomplete=value.GetProperty("products").EnumerateArray()
                            .Where(row=>row.TryGetProperty("incompleteGroup",out var pending)&&pending.GetBoolean())
                            .Select(row=>row.GetProperty("itemId").GetString()).ToHashSet();
                        return products.Where(p=>!incomplete.Contains(p.ItemId)).ToArray();
                    }
                    if(subsidyPage==null&&parentLookup==null&&products is [var child]&&child.Sku==input.Sku&&
                        child.Promotions.Where(p=>p.Active).ToArray() is [var inherited]&&
                        System.Text.RegularExpressions.Regex.IsMatch(inherited.Id,@"^G-[0-9]+$"))
                    {
                        var siblings=await ReadAsync(input,ct,resolveIdentity:false,expandMorePromotions:expandMorePromotions,
                            parentLookup:inherited.Id[2..]);
                        var exact=siblings.Where(p=>p.ItemId==child.ItemId&&p.Sku==child.Sku).ToArray();
                        if(exact is [var matched]&&matched.BasePriceText==child.BasePriceText)return exact;
                        throw new AppException("按父分组重新读取时未唯一确认子商品和原价，未提交。",422);
                    }
                    if(resolveIdentity&&products.Any(p=>p.Sku==""))
                    {
                        stage="独立核验商品身份";
                        return await ResolveIdentityAsync(input,products,ct,expandMorePromotions);
                    }
                    if(input.ItemId!=null&&input.PromotionId?.StartsWith("C-",StringComparison.Ordinal)==true)
                        return products.Select(p=>p with{Promotions=p.Promotions.Where(x=>!x.ParentSummary||x.Id.Length>0).ToArray()}).ToArray();
                    return products;
                }
                await Poll();
            }
            }
            catch(OperationCanceledException)when(!caller.IsCancellationRequested){throw new AppException($"读取 {input.Sku} 超时：{stage}；未提交价格。",409);}
        }
        public async Task<ZiniaoProduct[]> ReadManagerAsync(PriceInput input,CancellationToken ct,bool reuseDocument=false,TimeSpan? pageBudget=null,bool videoSearch=false)
        {
            operation="读取商品管理";var caller=ct;var stage="加载商品管理搜索结果";
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(pageBudget??ExecutionTiming.PageRead);ct=timeout.Token;
            try
            {
                var initial=await PageCommand("Page.getFrameTree",new{},ct);
                if(await WaitAutomaticVerificationAsync(ct,initial))initial=await PageCommand("Page.getFrameTree",new{},ct);
                var initialFrame=initial.GetProperty("frameTree").GetProperty("frame");
                var previousLoader=initialFrame.GetProperty("loaderId").GetString();
                var requestedUrl="https://vendedores.mercadolivre.com.br/anuncios?page=1&sort=DEFAULT&search="+Uri.EscapeDataString(input.ItemId??input.Sku);
                var reuse=reuseDocument&&currentUrl==requestedUrl&&loader!=null&&initialFrame.GetProperty("url").GetString()==requestedUrl&&previousLoader==loader;
                var navigationPending=!reuse;
                currentUrl=requestedUrl;
                if(!reuse)
                {
                    var navigation=await PageCommand("Page.navigate",new{url=currentUrl},ct);
                    loader=navigation.TryGetProperty("loaderId",out var nextLoader)?nextLoader.GetString():null;
                    if(loader==null||loader==previousLoader)await PageCommand("Page.reload",new{ignoreCache=true},ct);
                }
                stage="独立核验商品身份";
                var emptySeen=false;
                var managed=await IdentityReadiness.WaitAsync(async identityCt=>
                {
                    await WaitAutomaticVerificationAsync(identityCt);
                    if(navigationPending)
                    {
                        var tree=await PageCommand("Page.getFrameTree",new{},identityCt);
                        if(await WaitAutomaticVerificationAsync(identityCt,tree))tree=await PageCommand("Page.getFrameTree",new{},identityCt);
                        var frame=tree.GetProperty("frameTree").GetProperty("frame");
                        var frameLoader=frame.GetProperty("loaderId").GetString();
                        if(frameLoader==previousLoader||frame.GetProperty("url").GetString()!=currentUrl)return (false,default(JsonElement));
                        loader=frameLoader;
                        navigationPending=false;
                    }
                    if(reuse&&(await EvaluateAfterVerification(SnapshotScript,identityCt)).GetProperty("editorOpen").GetBoolean())throw new AppException("核验页面仍有编辑框，结果未知；未重放提交。",409);
                    var identity=await Identity("manager",input,null,identityCt);
                    if(videoSearch&&!identity.GetProperty("ready").GetBoolean())
                    {
                        var check=await Evaluate("""
                            (()=>document.readyState==='complete'&&location.href===EXPECTED&&
                            !document.querySelector('.sll-list-grid-row--item,[aria-busy="true"]')&&
                            /(?:^|\n)\s*0\s*(?:条商品信息|anúncios?|resultados?)\s*(?:\n|$)/i.test(document.body.innerText)&&
                            /探索新结果|尝试按品牌|explore novos resultados|tente buscar/i.test(document.body.innerText))()
                            """.Replace("EXPECTED",JsonSerializer.Serialize(currentUrl)),identityCt);
                        if(check.GetBoolean()&&emptySeen)throw new Repricing.Video.VideoEmptyException(input.Sku);
                        emptySeen=check.GetBoolean();
                    }
                    return (identity.GetProperty("ready").GetBoolean(),identity);
                },state=>state.Item1,$"SKU {input.Sku} 的商品管理页身份信息未能独立核验；未提交价格，请核对所选紫鸟配置与商品身份。",ct,pageBudget);
                var managedValue=managed.Item2;
                var rows=managedValue.GetProperty("products").EnumerateArray().ToArray();
                string? Text(JsonElement row,string name)=>row.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
                string NormalizeId(string? value)=>(value??"").Replace("MLB","",StringComparison.OrdinalIgnoreCase).TrimStart('#','-');
                bool ItemMatches(JsonElement row)=>input.ItemId==null||NormalizeId(Text(row,"itemId"))==NormalizeId(input.ItemId);
                var exact=rows.Where(row=>Text(row,"sku")==input.Sku&&ItemMatches(row)).ToArray();
                if(exact.Length>0)return exact.Select(row=>JsonSerializer.Deserialize<ZiniaoProduct>(row,Json)!).ToArray();
                var legacy=rows.Where(row=>Text(row,"sku")==""&&ItemMatches(row)&&!string.IsNullOrWhiteSpace(Text(row,"editorLink"))).ToArray();
                if(legacy.Length!=1)return [];
                var itemId=Text(legacy[0],"itemId")!;
                var editorUrl=Text(legacy[0],"editorLink")!;
                if(reuseDocument&&legacyVariantIdentityCache.TryGetValue(itemId,out var cachedIdentity)&&cachedIdentity.EditorUrl==editorUrl)
                {
                    var cachedMatch=cachedIdentity.Variants.Where(v=>v.Sku==input.Sku).ToArray();
                    if(cachedMatch.Length==1)return [new ZiniaoProduct(itemId,input.Sku,Text(legacy[0],"title")??"",Text(legacy[0],"basePriceText")??"",[],cachedIdentity.Variants.Select(v=>v.Sku).Where(s=>s.Length>0).Distinct(StringComparer.Ordinal).ToArray(),Text(legacy[0],"managedPriceText"),Text(legacy[0],"listingStatus"),cachedMatch[0].Label,cachedIdentity.Variants)];
                }
                stage="核验旧式商品身份与规格";
                currentUrl=editorUrl;
                await PageCommand("Page.navigate",new{url=currentUrl},ct);
                var detail=await IdentityReadiness.WaitAsync(async identityCt=>
                {
                    await WaitAutomaticVerificationAsync(identityCt);
                    return await Identity("legacy",input,itemId,identityCt);
                },value=>value.GetProperty("ready").GetBoolean(),$"SKU {input.Sku} 在旧式商品详情中的身份信息未能独立核验；未提交价格，请核对紫鸟配置与商品规格。",ct);
                var variants=detail.GetProperty("variants").EnumerateArray().Select(v=>new LegacyVariant(v.GetProperty("sku").GetString()??"",v.GetProperty("label").GetString(),v.GetProperty("stock").GetString())).ToArray();
                var matched=variants.Where(v=>v.Sku==input.Sku).ToArray();
                if(matched.Length!=1)return [];
                legacyVariantIdentityCache[itemId]=(editorUrl,variants);
                return [new ZiniaoProduct(itemId,input.Sku,Text(legacy[0],"title")??"",Text(legacy[0],"basePriceText")??"",[],variants.Select(v=>v.Sku).Where(s=>s.Length>0).Distinct(StringComparer.Ordinal).ToArray(),Text(legacy[0],"managedPriceText"),Text(legacy[0],"listingStatus"),matched[0].Label,variants)];
            }
            catch(OperationCanceledException)when(!caller.IsCancellationRequested){throw new AppException($"商品管理读取 {input.Sku} 超时：{stage}；未提交价格。",409);}
        }
        async Task<JsonElement> Identity(string action,PriceInput input,string? id,CancellationToken ct)
        {
            var args=JsonSerializer.Serialize(new{action,timing=ExecutionTiming.Browser,url=currentUrl,itemId=id,sku=input.Sku},Json);
            return await Evaluate("("+ProductIdentityScript+")("+args+")",ct);
        }
        async Task<ZiniaoProduct[]> ResolveIdentityAsync(PriceInput input,ZiniaoProduct[] candidates,CancellationToken ct,bool expandMorePromotions)
        {
            currentUrl="https://vendedores.mercadolivre.com.br/anuncios?page=1&sort=DEFAULT&search="+Uri.EscapeDataString(input.Sku);
            await PageCommand("Page.navigate",new{url=currentUrl},ct);
            var managed=await IdentityReadiness.WaitAsync(async identityCt=>
            {
                await WaitAutomaticVerificationAsync(identityCt);
                return await Identity("manager",input,null,identityCt);
            },value=>value.GetProperty("ready").GetBoolean(),$"SKU {input.Sku} 的商品管理页身份信息未能独立核验；未提交价格，请核对所选紫鸟配置与商品身份。",ct);
            var rows=managed.GetProperty("products").EnumerateArray().ToArray();
            var exact=rows.Where(p=>p.GetProperty("sku").GetString()==input.Sku&&(input.ItemId==null||p.GetProperty("itemId").GetString()==input.ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase).TrimStart('#','-'))).ToArray();
            var independent=new List<ZiniaoProduct>();
            if(exact.Length>0)
            {
                foreach(var row in exact)
                {
                    var id=row.GetProperty("itemId").GetString()!;
                    var childRead=await ReadAsync(input with{ItemId=id},ct,false,expandMorePromotions);
                    var matched=childRead.Where(p=>p.ItemId==id&&p.Sku==input.Sku).ToArray();
                    if(matched.Length==0)throw new AppException($"商品管理已找到 SKU {input.Sku} 的链接 {id}，但促销页未唯一返回该链接；未提交价格。",409);
                    independent.AddRange(matched);
                }
            }
            var aliases=new Dictionary<string,string[]>();
            var variantLabels=new Dictionary<string,string>();
            var sharedVariants=new Dictionary<string,LegacyVariant[]>();
            foreach(var row in rows.Where(p=>p.GetProperty("sku").GetString()==""&&p.GetProperty("editorLink").ValueKind==JsonValueKind.String))
            {
                var id=row.GetProperty("itemId").GetString()!;
                if(!candidates.Any(p=>p.ItemId==id&&p.Sku==""))continue;
                await PageCommand("Page.navigate",new{url=row.GetProperty("editorLink").GetString()},ct);
                var detail=await IdentityReadiness.WaitAsync(async identityCt=>
                {
                    await WaitAutomaticVerificationAsync(identityCt);
                    return await Identity("legacy",input,id,identityCt);
                },value=>value.GetProperty("ready").GetBoolean(),$"SKU {input.Sku} 在旧式商品详情中的身份信息未能独立核验；未提交价格，请核对紫鸟配置与商品规格。",ct);
                var skus=detail.GetProperty("skus").EnumerateArray().Select(s=>s.GetString()!).ToArray();
                if(skus.Contains(input.Sku,StringComparer.Ordinal))
                {
                    aliases.Add(id,skus);
                    if(detail.TryGetProperty("variants",out var variants))
                    {
                        sharedVariants[id]=variants.EnumerateArray().Select(v=>new LegacyVariant(v.GetProperty("sku").GetString()??"",v.GetProperty("label").GetString(),v.GetProperty("stock").GetString())).ToArray();
                        var matched=variants.EnumerateArray().Where(v=>v.GetProperty("sku").GetString()==input.Sku).ToArray();
                        if(matched.Length==1&&matched[0].GetProperty("label").GetString() is {Length:>0} label)variantLabels[id]=label;
                    }
                }
            }
            // Return to a fresh promotion document before any editor can be opened.
            var fresh=await ReadAsync(input,ct,false,expandMorePromotions);
            var resolved=fresh.Select(p=>p.Sku==""&&aliases.TryGetValue(p.ItemId,out var skus)?p with{Sku=input.Sku,SharedSkus=skus,VariantLabel=variantLabels.GetValueOrDefault(p.ItemId),SharedVariants=sharedVariants.GetValueOrDefault(p.ItemId)}:p)
                .Where(p=>p.Sku==input.Sku&&(input.ItemId==null||p.ItemId==input.ItemId.Replace("MLB","",StringComparison.OrdinalIgnoreCase).TrimStart('#','-'))).ToList();
            foreach(var product in independent)if(!resolved.Any(p=>p.ItemId==product.ItemId))resolved.Add(product);
            foreach(var (id,skus) in aliases)if(!resolved.Any(p=>p.ItemId==id))
            {
                var childRead=await ReadAsync(input with{ItemId=id},ct,false,expandMorePromotions);
                var matched=childRead.Where(p=>p.ItemId==id&&(p.Sku==input.Sku||p.Sku=="")).ToArray();
                if(matched.Length!=1)throw new AppException($"商品管理已确认旧链接 {id} 含 SKU {input.Sku}，但促销页未唯一返回该链接；未提交价格。",409);
                resolved.Add(matched[0] with{Sku=input.Sku,SharedSkus=skus,VariantLabel=variantLabels.GetValueOrDefault(id),SharedVariants=sharedVariants.GetValueOrDefault(id)});
            }
            return resolved.ToArray();
        }
        public async Task<JsonElement> Evaluate(string expression,CancellationToken ct)
        {
            if(await WaitAutomaticVerificationAsync(ct))throw new AppException("验证已通过，原页面上下文已失效；先重新读取，不继续原提交。",409);
            return await EvaluateAfterVerification(expression,ct);
        }
        async Task<JsonElement> EvaluateAfterVerification(string expression,CancellationToken ct)
        {
            JsonElement result;
            try{result=await PageCommand("Runtime.evaluate",new{expression,returnByValue=true,awaitPromise=true},ct);}
            catch(AppException)when(!connectionInterrupted){await WaitAutomaticVerificationAsync(ct);throw;}
            JsonElement? checkedFrame=result.TryGetProperty("workbenchFrame",out var frame)?JsonSerializer.SerializeToElement(new{frameTree=new{frame}}):null;
            if(await WaitAutomaticVerificationAsync(ct,checkedFrame))throw new AppException("页面操作期间发生验证跳转；验证已通过，保存结果须回读。",409);
            if(result.TryGetProperty("exceptionDetails",out _)||!result.GetProperty("result").TryGetProperty("value",out var value))throw new AppException("页面结构或表单状态无法确认；未继续提交。",409);
            return value.Clone();
        }
        public static bool IsVerificationUrl(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var u)&&u.Scheme=="https"&&(u.Host=="vendedores.mercadolivre.com.br"||u.Host=="www.mercadolivre.com.br"||u.Host=="www.mercadolivre.com"||u.Host=="accounts.mercadolivre.com.br")&&(u.AbsolutePath.StartsWith("/totp/",StringComparison.Ordinal)||u.AbsolutePath.StartsWith("/jms/",StringComparison.Ordinal)||u.AbsolutePath.StartsWith("/login",StringComparison.Ordinal)||u.AbsolutePath.StartsWith("/authentication",StringComparison.Ordinal)||u.AbsolutePath.StartsWith("/verification",StringComparison.Ordinal)||u.AbsolutePath.StartsWith("/liveness/",StringComparison.Ordinal));
        async Task<bool> WaitAutomaticVerificationAsync(CancellationToken ct,JsonElement? checkedTree=null)
        {
            if(manualVerificationRequired)throw new VerificationRequiredException();
            bool entered=false;
            try{
            var tree=checkedTree??await page.Send("Page.getFrameTree",new{},ct);
            var frame=tree.GetProperty("frameTree").GetProperty("frame");
            if(frame.TryGetProperty("url",out var u)&&IsVerificationUrl(u.GetString()??""))
            {
                entered=true;Report("entered",$"发现验证页面 {new Uri(u.GetString()!).AbsolutePath}；整批停止改价，等待紫鸟自动填充，最长75秒。");
                var started=DateTimeOffset.UtcNow;bool clicked=false;
                while(DateTimeOffset.UtcNow-started<TimeSpan.FromSeconds(75))
                {
                    var latest=await page.Send("Page.getFrameTree",new{},ct);
                    var url=latest.GetProperty("frameTree").GetProperty("frame").GetProperty("url").GetString()??"";
                    if(!IsVerificationUrl(url)){Report("passed","已离开验证页；恢复前重新读取页面与原提交结果。");return true;}
                    if(!clicked&&page.bridge==null&&new Uri(url).AbsolutePath.StartsWith("/totp/",StringComparison.Ordinal))
                    {
                        var response=await page.Send("Runtime.evaluate",new{expression="""
                        (()=>{
                          const visible=e=>!!(e.getClientRects().length)&&!e.disabled;
                          const inputs=[...document.querySelectorAll('input:not([type=hidden])')].filter(visible);
                          const filled=inputs.some(e=>/^\d{6}$/.test(e.value)&&(/one-time-code/.test(e.autocomplete)||/numeric/.test(e.inputMode)))||inputs.filter(e=>/^\d$/.test(e.value)).length===6;
                          const buttons=[...document.querySelectorAll('button[type=submit],input[type=submit]')].filter(visible);
                          if(!filled||buttons.length!==1)return false;
                          buttons[0].click();return true;
                        })()
                        """,returnByValue=true},ct);
                        clicked=response.GetProperty("result").TryGetProperty("value",out var value)&&value.ValueKind==JsonValueKind.True;
                        if(clicked)Report("confirmed","已检测自动填充完成并单次点击确认；未记录验证码。");
                    }
                    await Task.Delay(1000,ct);
                }
                manualVerificationRequired=true;Report("failed","自动验证75秒内未完成，转人工暂停整批。" );throw new VerificationRequiredException();
            }
            return false;
            }catch(VerificationRequiredException){throw;}
            catch(OperationCanceledException)when(entered){manualVerificationRequired=true;Report("failed","验证等待被当前操作超时中断，转人工暂停整批，不继续改价。");throw new VerificationRequiredException("验证尚未确认完成，操作等待已超时；已暂停整批，请验证后继续并回读原提交结果。");}
            catch(Exception e)when(e is AppException or System.Net.WebSockets.WebSocketException or System.Text.Json.JsonException or InvalidOperationException)
            {
                if(!entered)
                {
                    connectionInterrupted=true;
                    Report("connection-failed","页面控制连接中断，尚未确认出现验证页；本项中断，重连后先回读原提交结果。");
                    throw new AppException("紫鸟页面连接中断，尚未确认出现验证页；本项停止，重新连接后先回读，不重复提交。",409);
                }
                manualVerificationRequired=true;Report("failed","验证期间页面控制中断，暂停整批等待核验。");
                throw new VerificationRequiredException("验证期间页面连接中断；已暂停整批，请完成验证后继续并回读原提交结果。");
            }
        }
        async Task ExitAction(string action,PriceCutPlan plan,CancellationToken ct,bool recoverVerification=true)
        {
            operation="退出活动 "+action;
            var args=JsonSerializer.Serialize(new{action,timing=ExecutionTiming.Browser,url=currentUrl,itemId=plan.Product.ItemId,sku=plan.Input.Sku,sharedSkus=plan.Product.SharedSkus,promotionId=plan.PromotionId,promotionPeriod=string.Join("\n",plan.Product.Promotions.Single(p=>p.Id==plan.PromotionId).Name.Split('\n').Skip(1)).Trim(),promotionName=plan.Product.Promotions.Single(p=>p.Id==plan.PromotionId).Name.Split('\n')[0].Trim(),before=plan.Before,basePrice=plan.BasePrice,target=plan.Input.TargetPrice,changeBase=plan.ChangeBase,multiExit=ZiniaoBasePriceExecutor.MultiExit(plan),subsidyBaseFallback=ZiniaoBasePriceExecutor.ValidSubsidyFallback(plan),replacementPromotionId=plan.RejoinPromotionId,groupPriceText=plan.Input.AllowExit&&plan.PromotionId.StartsWith("G-",StringComparison.Ordinal)?plan.Product.Promotions.Single(p=>p.Id==plan.PromotionId).PriceText:null,groupExitApproved=plan.PromotionId.StartsWith("G-",StringComparison.Ordinal)&&currentUrl?.EndsWith("&search="+plan.PromotionId[2..],StringComparison.Ordinal)==true,allowDirectStop=plan.Input.AllowExit||plan.ChangeBase&&!plan.DirectBaseOnly&&plan.Stage=="base-exit"||ZiniaoBasePriceExecutor.ValidSubsidyFallback(plan),stage=plan.Stage,preservedCampaigns=plan.Product.Promotions.Where(p=>p.Id!=plan.PromotionId&&OrdinaryCampaignIncreaseExecutor.Enrolled(p)).Select(p=>new{id=p.Id,price=ZiniaoReadOnlyExecutor.Money(p.PriceText)}).ToArray(),incomeSubsidyId=plan.IncomeSubsidyId,incomeOrdinaryId=plan.IncomeOrdinaryId,incomeOrdinaryPrice=plan.IncomeOrdinaryPrice,incomeSubsidyNet=plan.IncomeSubsidyNet,incomeOrdinaryNet=plan.IncomeOrdinaryNet},Json);
            JsonElement result;
            try{result=await Evaluate("(async()=>{try{await ("+StopParticipationScript+")("+args+");return {ok:true};}catch(e){const m=String(e?.message||'');return {ok:false,error:m.startsWith('REPRICING_GUARD:')?m.slice(16,196):'页面脚本执行失败'};}})()",ct);}
            catch(AppException e)when(action=="open"&&recoverVerification&&e.Message.StartsWith("页面命令 Runtime.evaluate 被验证跳转打断；验证已通过",StringComparison.Ordinal))
            {
                var rows=await ReadAsync(plan.Input with{ItemId=null},ct);
                var fresh=rows.Where(p=>p.ItemId==plan.Product.ItemId&&p.Sku==plan.Input.Sku).ToArray();
                if(fresh.Length!=1||!OrdinaryCampaignIncreaseExecutor.Stable(plan,fresh[0])||fresh[0].Promotions.Count(p=>p.Id==plan.PromotionId&&OrdinaryCampaignIncreaseExecutor.Enrolled(p)&&p.Editable&&ZiniaoReadOnlyExecutor.Money(p.PriceText)==plan.Before)!=1)
                    throw new AppException("验证后商品或目标活动已变化；未继续退出或保存。",409);
                await ExitAction("open",plan with{Product=fresh[0]},ct,false);return;
            }
            catch(AppException)when(action=="open"&&recoverVerification)
            {
                if(!await WaitAutomaticVerificationAsync(ct))throw;
                await ReadAsync(plan.Input with{ItemId=null},ct);await ExitAction("open",plan,ct,false);return;
            }
            if(!result.GetProperty("ok").GetBoolean())
            {
                if(action=="open"&&recoverVerification&&await WaitAutomaticVerificationAsync(ct)){await ReadAsync(plan.Input with{ItemId=null},ct);await ExitAction("open",plan,ct,false);return;}
                var stage=action switch{"open"=>"打开活动编辑框","check"=>"校验退出前状态","stop"=>"打开退出确认框",_=>"确认退出活动"};
                throw new AppException($"{stage}：{result.GetProperty("error").GetString()}；未继续提交。",409);
            }
        }
        public async Task PrepareExitAsync(PriceCutPlan plan,CancellationToken ct)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.PrepareExit);ct=timeout.Token;
            await ExitAction("open",plan,ct);await ExitAction("check",plan,ct);
        }
        public async Task ConfirmExitAsync(PriceCutPlan plan,CancellationToken ct)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.ConfirmExit);
            try{await ExitAction("stop",plan,timeout.Token);}
            catch(AppException e)when(e.Message.Contains("直接退出结果待核对",StringComparison.Ordinal))
            {
                await ExitAction("resume-confirm",plan,timeout.Token);return;
            }
            await ExitAction("confirm",plan,timeout.Token);
        }
        public async Task PrepareAsync(PriceCutPlan plan,CancellationToken ct)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.PreparePrice);ct=timeout.Token;
            await Action("open",plan,ct);await Action("draft",plan,ct);
        }
        public async Task<decimal?> PreviewNetAsync(PriceCutPlan plan,CancellationToken ct)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.PreparePrice);ct=timeout.Token;
            try{
                await Action("open",plan,ct,true);await Action("draft",plan,ct,true);
                decimal? previous=null;var stable=0;
                for(var i=0;i<20;i++){
                    var r=await Action("net",plan,ct,true);var net=r.GetProperty("net");decimal? current=net.ValueKind==JsonValueKind.Number?net.GetDecimal():null;
                    stable=current!=null&&current==previous?stable+1:0;previous=current;if(stable>=2)return current;
                    await Task.Delay(500,ct);
                }
                return null;
            }finally{await CancelAsync();}
        }
        public async Task SubmitAsync(PriceCutPlan plan,CancellationToken ct)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.ConfirmExit);
            await Action("submit",plan,timeout.Token);
        }
        async Task<JsonElement> WaitBulkBase(string action,PriceCutPlan plan,CancellationToken ct,Action<string,string>? accepted=null)
        {
            string? reportedBatch=null;
            var args=JsonSerializer.Serialize(new{action,batchId=plan.BaseSaveBatchId,domClick=page.bridge!=null,itemId=plan.Product.ItemId,sku=plan.Input.Sku,basePrice=plan.BasePrice,target=plan.DiscountBase??plan.Input.TargetPrice},Json);
            while(true)
            {
                operation=lastBaseStep="批量编辑 "+action;
                var result=await Evaluate("(async()=>{try{return {ok:true,value:await ("+BulkBasePriceScript+")("+args+")};}catch(e){const m=String(e?.message||'');return {ok:false,error:m.startsWith('REPRICING_GUARD:')?m.slice(16,196):'批量编辑页面执行失败'};}})()",ct);
                if(!result.GetProperty("ok").GetBoolean())throw new AppException(result.GetProperty("error").GetString()??"批量编辑受阻",422);
                var value=result.GetProperty("value");
                if(value.TryGetProperty("click",out var click))
                {
                    var x=click.GetProperty("x").GetDouble();var y=click.GetProperty("y").GetDouble();
                    for(int count=1;count<=click.GetProperty("count").GetInt32();count++)
                    {
                        await PageCommand("Input.dispatchMouseEvent",new{type="mousePressed",x,y,button="left",buttons=1,clickCount=count},ct);
                        await PageCommand("Input.dispatchMouseEvent",new{type="mouseReleased",x,y,button="left",buttons=0,clickCount=count},ct);
                    }
                }
                if(value.TryGetProperty("insert",out var insert))
                {
                    await PageCommand("Input.insertText",new{text=insert.GetString()},ct);
                    await PageCommand("Input.dispatchKeyEvent",new{type="rawKeyDown",key="Tab",code="Tab",windowsVirtualKeyCode=9},ct);
                    await PageCommand("Input.dispatchKeyEvent",new{type="keyUp",key="Tab",code="Tab",windowsVirtualKeyCode=9},ct);
                }
                if(value.TryGetProperty("batchId",out var batch)&&batch.ValueKind==JsonValueKind.String&&batch.GetString() is {Length:>0} id&&reportedBatch!=id){accepted?.Invoke(id,value.GetProperty("url").GetString()!);reportedBatch=id;Report("save-accepted","已记录本次保存批次，等待平台完成；未知结果不重发。");}
                if(value.TryGetProperty("failed",out var failed)&&failed.ValueKind==JsonValueKind.True)throw new AppException(value.GetProperty("reason").GetString()??"平台保存失败。",422);
                if(value.GetProperty("ready").GetBoolean())return value;
                if(value.TryGetProperty("reason",out var reason))lastBaseStep=action+" / "+reason.GetString();
                if(action=="enter")
                {
                    var targets=await browser.Send("Target.getTargets",new{},ct);
                    var editors=targets.GetProperty("targetInfos").EnumerateArray().Where(t=>
                        t.TryGetProperty("openerId",out var opener)&&opener.GetString()==target&&
                        Uri.TryCreate(t.GetProperty("url").GetString(),UriKind.Absolute,out var url)&&
                        url.Scheme=="https"&&url.Host=="vendedores.mercadolivre.com.br"&&
                        System.Text.RegularExpressions.Regex.IsMatch(url.AbsolutePath,@"^/anuncios/editor-massivo/[\w-]+$")).ToArray();
                    if(editors.Length>1)throw new AppException("批量编辑器产生多个窗口，未提交原价。",422);
                    if(editors.Length==1)
                    {
                        await PageCommand("Page.navigate",new{url=editors[0].GetProperty("url").GetString()},ct);
                        await browser.Send("Target.closeTarget",new{targetId=editors[0].GetProperty("targetId").GetString()},ct);
                    }
                }
                await Task.Delay(ExecutionTiming.PollMs,ct);
            }
        }

        async Task EnterBulkBase(PriceCutPlan plan,CancellationToken ct)
        {
            lastBaseStep="商品管理搜索";
            await PageCommand("Page.bringToFront",new{},ct);
            var manager="https://vendedores.mercadolivre.com.br/anuncios?page=1&sort=DEFAULT&search="+Uri.EscapeDataString(plan.Input.Sku);
            await PageCommand("Page.navigate",new{url=manager},ct);
            await WaitBulkBase("enter",plan,ct);
        }

        public async Task PrepareBaseAsync(PriceCutPlan plan,CancellationToken ct)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.PrepareBase);
            try{
                await EnterBulkBase(plan,timeout.Token);
                var editor=await WaitBulkBase("inspect",plan,timeout.Token);
                baseEditorEntry=editor.GetProperty("url").GetString();
                baseAlreadyTarget=editor.TryGetProperty("alreadyTarget",out var atTarget)&&atTarget.GetBoolean();
                baseEditorIdentity=(plan.Store.Id,plan.Input.Sku,plan.Product.ItemId);
            }catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new AppException("原价准备等待超时，阶段："+lastBaseStep+"；未继续保存，下一轮先回读。",409);}
        }
        public async Task<bool> VerifyBaseAsync(PriceCutPlan plan,CancellationToken ct)
            =>(await ReadBaseReadbackAsync(plan,ct)).GetProperty("reached").GetBoolean();
        public async Task<JsonElement> ReadBaseReadbackAsync(PriceCutPlan plan,CancellationToken ct)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.PrepareBase);
            var before=await PageCommand("Page.getFrameTree",new{},timeout.Token);
            var previousDocument=before.GetProperty("frameTree").GetProperty("frame").GetProperty("loaderId").GetString();
            await EnterBulkBase(plan,timeout.Token);
            while(true)
            {
                var result=await WaitBulkBase("verify",plan,timeout.Token);
                if(page.bridge==null)return result;
                if(result.GetProperty("documentId").GetString()!=previousDocument)
                {
                    var path=new Uri(result.GetProperty("url").GetString()!).AbsolutePath;
                    if(path==lastBaseReadbackPath||baseEditorEntry!=null&&path==new Uri(baseEditorEntry).AbsolutePath)throw new AppException("平台仍返回旧编辑会话快照，未确认线上价格。",422);
                    lastBaseReadbackPath=path;
                    return result;
                }
                await Task.Delay(ExecutionTiming.PollMs,timeout.Token);
            }
        }
        public async Task WaitBaseSaveAsync(PriceCutPlan plan,CancellationToken ct)
        {
            if(plan.BaseSaveBatchId==null||plan.BaseSaveEditorUrl==null)throw new AppException("缺少已确认保存批次，禁止重发。",422);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.BaseEdit);
            await PageCommand("Page.navigate",new{url=plan.BaseSaveEditorUrl},timeout.Token);
            await WaitBulkBase("settle",plan,timeout.Token);
        }
        public async Task SubmitBaseAsync(PriceCutPlan plan,CancellationToken ct,Action<string,string>? accepted=null)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(ExecutionTiming.BaseEdit);
            try{
                var location=await Evaluate("location.href",timeout.Token);
                if(baseEditorEntry==null||location.GetString()!=baseEditorEntry)throw new AppException("批量编辑页已变化，未提交原价。",422);
                if(baseAlreadyTarget){if(!(await WaitBulkBase("verify",plan,timeout.Token)).GetProperty("reached").GetBoolean())throw new AppException("准备后原价发生变化，未提交。",422);Report("base-unchanged","新页面已是目标价，未重复保存。");return;}
                foreach(var action in new[]{"edit","draft","check","save","settle"})await WaitBulkBase(action,plan,timeout.Token,accepted);
            }catch(OperationCanceledException)when(!ct.IsCancellationRequested){throw new AppException("原价保存等待超时，阶段："+lastBaseStep+"；保存结果需回读，禁止盲目重复提交。",409);}
        }
        async Task<JsonElement> Action(string action,PriceCutPlan plan,CancellationToken ct,bool preview=false)
        {
            operation="活动 "+action;
            var args=JsonSerializer.Serialize(new{action,preview,stage=plan.Stage,currentNet=plan.Stage=="subsidy-enroll"?ZiniaoReadOnlyExecutor.Money(plan.Product.Promotions.Single(p=>p.Active).NetAmountText??""):null,subsidyNet=plan.Stage=="subsidy-enroll"?ZiniaoReadOnlyExecutor.Money(plan.Product.Promotions.Single(p=>p.Id==plan.PromotionId).NetAmountText??""):null,preservedCampaigns=plan.Product.Promotions.Where(p=>p.Id!=plan.PromotionId&&OrdinaryCampaignIncreaseExecutor.Enrolled(p)).Select(p=>new{id=p.Id,price=ZiniaoReadOnlyExecutor.Money(p.PriceText)}).ToArray(),incomeSubsidyId=plan.IncomeSubsidyId,incomeOrdinaryId=plan.IncomeOrdinaryId,incomeOrdinaryPrice=plan.IncomeOrdinaryPrice,incomeSubsidyNet=plan.IncomeSubsidyNet,incomeOrdinaryNet=plan.IncomeOrdinaryNet,timing=ExecutionTiming.Browser,url=currentUrl,itemId=plan.Product.ItemId,sku=plan.Input.Sku,promotionId=plan.PromotionId,promotionPeriod=string.Join("\n",plan.Product.Promotions.Single(p=>p.Id==plan.PromotionId).Name.Split('\n').Skip(1)).Trim(),promotionName=plan.Product.Promotions.Single(p=>p.Id==plan.PromotionId).Name,before=plan.Before,basePrice=plan.BasePrice,target=plan.Input.TargetPrice,join=plan.Join,preservedActive=plan.Join||preview||plan.Stage is "income-join" or "scheduled-edit"?plan.Product.Promotions.Where(p=>p.Active).Select(p=>new{id=p.Id,price=ZiniaoReadOnlyExecutor.Money(p.PriceText)}).ToArray():[],offerPrice=ZiniaoReadOnlyExecutor.Money(plan.Product.Promotions.Single(p=>p.Id==plan.PromotionId).PriceText)},Json);
            var wrapped=await Evaluate("(async()=>{try{return {ok:true,value:await ("+PriceCutScript+")("+args+")};}catch(e){const m=String(e?.message||'');return {ok:false,error:m.startsWith('REPRICING_GUARD:')?m.slice(16,196):'页面脚本执行失败'};}})()",ct);
            if(!wrapped.GetProperty("ok").GetBoolean()){var activityError=wrapped.GetProperty("error").GetString()??"";throw new AppException($"活动{action}：{activityError}；未继续提交。",(activityError.Contains("平台补贴仅提供百分比折扣",StringComparison.Ordinal)||activityError.Contains("平台补贴仅允许增加折扣",StringComparison.Ordinal)||activityError.Contains("平台补贴为只读促销详情",StringComparison.Ordinal))?422:409);}
            var result=wrapped.GetProperty("value");
            if(result.ValueKind==JsonValueKind.Object&&result.TryGetProperty("priceValidationError",out var error)&&!preview)throw new AppException(error.GetString()!,422);
            return result;
        }
        public async Task<bool> IsCleanDocumentAsync(CancellationToken ct)
        {
            if(RequiresReconnect||currentUrl==null||loader==null)return false;
            var tree=await PageCommand("Page.getFrameTree",new{},ct);
            if(await WaitAutomaticVerificationAsync(ct,tree))return false;
            var frame=tree.GetProperty("frameTree").GetProperty("frame");
            if(frame.GetProperty("url").GetString()!=currentUrl||frame.GetProperty("loaderId").GetString()!=loader)return false;
            var value=await EvaluateAfterVerification(SnapshotScript,ct);
            return value.GetProperty("url").GetString()==currentUrl&&value.GetProperty("ready").GetBoolean()&&!value.GetProperty("pageError").GetBoolean()&&!value.GetProperty("incomplete").GetBoolean()&&value.TryGetProperty("editorOpen",out var editing)&&!editing.GetBoolean();
        }
        public async Task CancelAsync()
        {
            if(manualVerificationRequired||connectionInterrupted)return;
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try{await Evaluate("(async () => { const prompt=document.querySelector('.sc-list-prompt-modal [data-testid=\"cdp--simple-modal--cancel\"]'); if(prompt)prompt.click(); const d=document.querySelector('.promotion-modal-cdp2026'); const b=d?.querySelector('[data-testid=\"cdp--promotion-modal--cancel\"]'); if(b)b.click(); const until=performance.now()+2500; while(document.querySelector('.promotion-modal-cdp2026,.sc-list-prompt-modal [data-testid=\"cdp--simple-modal--cancel\"]')){if(performance.now()>=until)return false;await new Promise(resolve=>setTimeout(resolve,100));} return true; })()",cleanup.Token);}catch(VerificationRequiredException){throw;}catch{}
        }
        public async ValueTask DisposeAsync()
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try{await browser.Send("Target.closeTarget",new{targetId=target},cleanup.Token);}catch{}
            await page.DisposeAsync();await browser.DisposeAsync();
        }
    }
    public static Session OpenBridge(string target,Func<string,object,CancellationToken,Task<JsonElement>> page,Action? cleanup=null)
        =>new(new ReadOnlyCdp((method,_,_)=>Task.FromResult(JsonSerializer.SerializeToElement(new{targetInfos=Array.Empty<object>()}))),new ReadOnlyCdp(page){onDispose=cleanup},target);
    public static async Task<Session> OpenAsync(int port,CancellationToken ct,bool videoFallback=false)
    {
        using var http=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(5)};
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var token=limit.Token;
        var browser=new ReadOnlyCdp();
        var page=new ReadOnlyCdp();
        string? target=null;
        string stage="读取浏览器地址";
        try
        {
            if(!videoFallback)
            {
                using var version=JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/version",token));
                stage="浏览器 WebSocket 握手";
                await browser.Connect(new(version.RootElement.GetProperty("webSocketDebuggerUrl").GetString()!),token);
            }
            else
            {
                // Video needs only its own page socket, never the browser socket.
                await browser.DisposeAsync();
                browser=new ReadOnlyCdp(async (method,args,cancel)=>{
                    using var local=new HttpClient(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false})
                        {BaseAddress=new Uri($"http://127.0.0.1:{port}/json/")};
                    if(method=="Target.createTarget"){
                        stage="FIX3 创建视频标签";
                        using var response=await local.PutAsync("new?about:blank",null,cancel);
                        if(response.StatusCode!=System.Net.HttpStatusCode.OK)
                            throw new AppException($"{stage}失败 HTTP {(int)response.StatusCode}",503);
                        using var data=JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
                        if(!data.RootElement.TryGetProperty("id",out var id)||string.IsNullOrWhiteSpace(id.GetString()))
                            throw new AppException("FIX3 紫鸟未返回视频标签 ID",503);
                        return JsonSerializer.SerializeToElement(new{targetId=id.GetString()});
                    }
                    if(method=="Target.closeTarget" && target!=null && JsonSerializer.SerializeToElement(args).GetProperty("targetId").GetString()==target){
                        await local.GetStringAsync("close/"+Uri.EscapeDataString(target),cancel);
                        return JsonSerializer.SerializeToElement(new{success=true});
                    }
                    throw new AppException("视频标签不支持此浏览器命令",409);
                });
            }
            stage="创建工作标签";
            var created=await browser.Send("Target.createTarget",new{url="about:blank"},token);
            target=created.GetProperty("targetId").GetString()!;
            // Only attach to the newly created target. Never replay a page operation.
            for(int attempt=0;attempt<3;attempt++)
            {
                if(attempt>0)await Task.Delay(350*attempt,token);
                stage="获取工作标签地址";
                using var targets=JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list",token));
                var info=targets.RootElement.EnumerateArray().SingleOrDefault(t=>t.GetProperty("id").GetString()==target);
                if(info.ValueKind!=JsonValueKind.Object||!info.TryGetProperty("webSocketDebuggerUrl",out var address)||string.IsNullOrWhiteSpace(address.GetString()))continue;
                stage=videoFallback?"工作标签 WebSocket 握手 FIX3":"工作标签 WebSocket 握手";
                try{await page.Connect(new(address.GetString()!),token);}
                catch(WebSocketException) when(attempt<2&&!token.IsCancellationRequested&&page.socket.HttpStatusCode is not (System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized))
                {
                    await page.DisposeAsync();
                    page=new ReadOnlyCdp();
                    continue;
                }
                return new Session(browser,page,target);
            }
            throw new AppException("紫鸟工作标签尚未就绪，未找到对应的页面控制地址。",503);
        }
        catch(Exception e)
        {
            var failure=!ct.IsCancellationRequested&&e is (WebSocketException or HttpRequestException or IOException or OperationCanceledException)
                ?TransportError(stage,e,stage.StartsWith("工作标签")?page.socket:browser.socket):null;
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if(target!=null)try{await browser.Send("Target.closeTarget",new{targetId=target},cleanup.Token);}catch{}
            await page.DisposeAsync();await browser.DisposeAsync();
            if(failure!=null)throw failure;
            throw;
        }
    }
    public const string ExpandScript="""
    (() => { const groups=[...document.querySelectorAll('.sc-list-row-group')].filter(g=>g.querySelector('.sc-list-row-group__aside:not(.sc-list-row-group__aside--no-chevron)'));
      for(const g of groups) {
        if(g.querySelector('.sc-list-row-group__aside .sc-ui-chevron--down')) {
          const button=g.querySelector('.sc-list-row-group__aside [role="button"]');
          if(!button)throw Error('未找到商品分组展开按钮');
          if(performance.now()-Number(button.dataset.repricingExpandedAt||-2000)<1500)continue;
          button.dataset.repricingExpandedAt=String(performance.now());
          button.click();
        }
      }
      return groups.length;
    })()
    """;
    static string Resource(string name){using var reader=new StreamReader(typeof(ReadOnlyCdp).Assembly.GetManifestResourceStream(name)??throw new InvalidOperationException("缺少页面脚本资源："+name));return reader.ReadToEnd();}
    static string PageScript(string name)=>"async a => ("+Resource(name)+")(a,("+Resource("PromotionName.js")+")())";
    public static string StopParticipationScript{get;}=PageScript("StopParticipationPage.js");
    static string BulkBasePriceScript{get;}=new StreamReader(typeof(ReadOnlyCdp).Assembly.GetManifestResourceStream("BulkBasePricePage.js")!).ReadToEnd();
    public static string BasePriceScript{get;}=new StreamReader(typeof(ReadOnlyCdp).Assembly.GetManifestResourceStream("BasePricePage.js")!).ReadToEnd();
    public static string ProductIdentityScript{get;}=new StreamReader(typeof(ReadOnlyCdp).Assembly.GetManifestResourceStream("ProductIdentityPage.js")!).ReadToEnd();
    public static string WeekendPromotionExpandScript{get;}=new StreamReader(typeof(ReadOnlyCdp).Assembly.GetManifestResourceStream("WeekendPromotionExpandPage.js")!).ReadToEnd();
    public static string PriceCutScript{get;}=PageScript("PriceCutPage.js");
    public const string SnapshotScript="""
    (() => {
      const text=e=>(e?.innerText||'').trim();
      const rows=[...document.querySelectorAll('.sc-list-row')];
      const quantity=text(document.querySelector('.sc-list-navbar-right__results-quantity'));
      const match=quantity.match(/\d[\d.,]*/);const total=match?Number(match[0].replace(/[.,]/g,'')):null;
      const groups=[...document.querySelectorAll('.sc-list-row-group')].filter(g=>g.querySelector('.sc-list-row-group__aside:not(.sc-list-row-group__aside--no-chevron)'));
      const completeGroup=g=>{const children=[...g.querySelectorAll('.sc-list-family-row .sc-list-row')];return children.length>0&&children.every(r=>text(r.querySelector('.sc-list-description__id'))&&text(r.querySelector('.sc-list-description__price-text'))&&r.querySelector('button[data-testid^="cdp--promotion-box-button--"]'));};
      return {url:location.href,loaderId:String(performance.timeOrigin),zeroResults:total===0&&rows.length===0,pageError:rows.length===0&&/Hubo un error accediendo a esta p[aá]gina|Erro ao acessar esta p[aá]gina|访问此页面时出错/i.test(text(document.body)),ready:document.readyState!=='loading'&&total!==null&&(rows.length>0||total===0),incomplete:total!==null&&total>rows.length,expandedGroups:groups.filter(completeGroup).length,
        singleGroupId:groups.length===1?(/^#?(\d+)$/.exec(text(groups[0].querySelector(".sc-list-description__id")))?.[1]||null):null,expandableGroups:groups.length,groupHandlersPending:groups.filter(g=>{if(!g.querySelector('.sc-list-row-group__aside .sc-ui-chevron--down'))return false;const button=g.querySelector('.sc-list-row-group__aside [role="button"]');return !button||!Object.keys(button).some(key=>key.startsWith('__reactProps$')&&typeof button[key]?.onClick==='function');}).length,editorOpen:!!document.querySelector('.promotion-modal-cdp2026,.sc-list-prompt-modal'),
        products:rows.filter(row=>!groups.some(g=>g.contains(row)&&!row.closest('.sc-list-family-row'))).map(row=>({
          incompleteGroup:groups.some(g=>g.contains(row)&&!completeGroup(g)),
          itemId:text(row.querySelector('.sc-list-description__id')).replace(/^#/,''),
          sku:text(row.querySelector('.sc-list-description__sku')).replace(/^SKU\s+/,''),
          title:text(row.querySelector('.sc-list-description__title')),
          listingStatus:/(售罄|已卖完|库存耗尽|缺货|无库存|没有库存|sem estoque|estoque esgotado|esgotad[oa]|acabou o estoque|out of stock|sin stock)/i.exec(text(row))?.[0]||/(已暂停的商品信息|已暂停销售|anúncio pausado|anúncio em pausa|publicación pausada|paused listing)/i.exec(text(row))?.[0]||null,
          basePriceText:text(row.querySelector('.sc-list-description__price-text')),
          promotions:[...row.querySelectorAll('.sc-list-collapsible-row__promotion-box'),...(()=>{
            // Parent summaries describe other variants too; only child-bound campaigns authorize changes.
            return [];
          })()].map(box=>{
            const action=box.querySelector('button[data-testid^="cdp--promotion-box-button--"]');
            const item=text(row.querySelector('.sc-list-description__id')).replace(/^#/,'');
            const key=action?.getAttribute('data-testid')||'';
            const rawName=text(box.querySelector('.sc-list-collapsible-row__promotion-box__column__1 .sc-list-collapsible-row__promotion-box__column__line__promo-title'))||text(box.querySelector('.sc-list-collapsible-row__promotion-box__column__1 .sc-list-collapsible-row__promotion-box__column__line__text-tail > span'));
            const name=rawName.replace(/^(百分比折扣|Desconto percentual|Desconto por porcentagem|Percentage discount)(?=\d)/i,'$1\n');
            const status=[...box.querySelectorAll('.andes-badge--green')].map(text).find(s=>/^(激活|Ativa|Ativo|Active)$/i.test(s))||[...box.querySelectorAll('.andes-badge__content')].map(text).find(s=>/^(已预约|Agendada|Agendado|Scheduled)$/i.test(s))||text(box.querySelector('.andes-badge__content'));
            if(!row.contains(box)){
              const group=groups.find(g=>g.contains(row)),parent=box.closest('.sc-list-row');
              const childRows=group.querySelectorAll('.sc-list-family-row .sc-list-row');
              const parentId=text(parent.querySelector('.sc-list-description__id')).replace(/^#/,'');
              const sku=text(row.querySelector('.sc-list-description__sku'));
              const unique=!!sku&&[...childRows].filter(child=>text(child.querySelector('.sc-list-description__sku'))===sku).length===1;
              return {id:unique&&/^\d+$/.test(parentId)&&key==='cdp--promotion-box-button---'+parentId?'G-'+parentId:'',name,status,active:true,parentSummary:true,priceText:text(box.querySelector('.sc-list-collapsible-row__promotion-box__column__3 > div > div > span'))};
            }
            const sellerDiscount=key===`cdp--promotion-box-button---${item}`&&/^(百分比折扣|Desconto percentual|Desconto por porcentagem|Percentage discount)\n\S+/i.test(name)&&/^(激活|Ativa|Ativo|Active|已预约|Agendada|Agendado|Scheduled)$/i.test(status);
            return {id:sellerDiscount?'D-PRICE-DISCOUNT':key.startsWith('cdp--promotion-box-button--')?key.slice('cdp--promotion-box-button--'.length).replace(new RegExp('-'+item+'$'),''):'',name,status,
              netAmountText:(()=>{const cell=box.querySelector('.sc-list-collapsible-row__promotion-box__column__4'),main=cell?.querySelectorAll('.ps-total-charges-with-tooltip__value-container > span')||[];if(main.length)return main.length===1&&/^R\$\s*(\d{1,3}(?:\.\d{3})+|\d+)(?:,\d{2})?$/.test(text(main[0]))?text(main[0]):null;const t=text(cell);const m=t.match(/^R\$\s*[\d.,]+/);return m&&!/^\s*(至|a\s+R\$|até|–|—)/i.test(t.slice(m[0].length))?m[0]:null;})(),
              priceText:text(box.querySelector('.sc-list-collapsible-row__promotion-box__column__3 > div > div > span')),
              active:!!box.querySelector('.andes-badge--green')&&/^(激活|Ativa|Ativo|Active)$/i.test(status),
              editable:!!action&&!action.disabled&&/^(修改|Modificar|Alterar)$/i.test(text(action)),
              attractive:/诱人(价格|折扣)|preço atrativo|preço atraente|desconto atrativo/i.test(text(box)),
              subsidyJoinable:key.startsWith('cdp--promotion-box-button--P-')&&!!action&&!action.disabled&&/^(立即参与|Participar|Participar agora)$/i.test(text(action)),
              joinable:key.startsWith('cdp--promotion-box-button--C-')&&!!action&&!action.disabled&&/^(立即参与|Participar|Participar agora)$/i.test(text(action))&&!/新提案|Nova proposta|New proposal|Nova oferta/i.test(text(box))&&!box.querySelector('.andes-badge--green')};
          })
        })).filter((p,i,all)=>all.findIndex(x=>JSON.stringify(x)===JSON.stringify(p))===i)};
    })()
    """;
    Action? onDispose;
    public ValueTask DisposeAsync(){socket.Dispose();Interlocked.Exchange(ref onDispose,null)?.Invoke();return ValueTask.CompletedTask;}
}
