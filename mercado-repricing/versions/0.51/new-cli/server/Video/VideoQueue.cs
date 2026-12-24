using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Repricing.Execution;
using Repricing.Jobs;
namespace Repricing.Video;

internal sealed class VideoPausedException(string sku):AppException($"商品管理确认 {sku} 已暂停，跳过上传。",409);
internal sealed class VideoEmptyException(string sku):AppException($"商品管理两次确认 {sku} 为零结果，已跳过。",409);
public record VideoRow(string Sku,string Status="Pending",string Message="等待处理",VideoAsset? Asset=null,VideoPlan? Plan=null,bool Submitted=false,string? Sha256=null,VideoClip[]? Clips=null,Guid? SharedBatchId=null,string? SharedSku=null,DateTimeOffset? DownloadAfter=null,DateTimeOffset? EmptySince=null,bool UploadError=false,int NetworkRetries=0,string? LinkId=null,string? OwnerItemId=null)
{
    public bool CanRetryEmpty(DateTimeOffset now)=>Submitted&&Plan is {AllVariants:true,BeforeIds.Length:0}&&Asset!=null&&Sha256!=null&&
        (UploadError||EmptySince is {} first&&now-first>=TimeSpan.FromSeconds(45));
    public bool CanResume=>Status is "Pending" or "WaitingRetry" or "NeedsReview" or "DownloadDeferred"||
        Status=="Failed"&&(Submitted||Message!=VideoSource.MissingMaterial);
}
public record VideoBatch(Guid Id,ZiniaoStore Store,DateTimeOffset CreatedAt,string Status,VideoRow[] Rows);
public record StartVideoRequest(string StoreId,string Skus);
public sealed class VideoQueue(IVideoSource source,Func<IVideoOperations> createOperations,IZiniaoReader stores,JobRunner runner,IConfiguration config,ILogger<VideoQueue> logger):BackgroundService
{
    readonly object gate=new();
    readonly SemaphoreSlim downloadGate=new(1,1);
    DateTimeOffset? quotaUntil;
    long seenRobotRevision;
    sealed class DownloadDeferredException(DateTimeOffset until):AppException("下载额度已用完",429)
    {
        public DateTimeOffset Until {get;}=until;
    }
    readonly string path=Path.Combine(config["DataDirectory"]??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricingNew"),"video-batches.json");
    readonly List<VideoBatch> batches=[];
    readonly int retrySeconds=config.GetValue("Video:RetrySeconds",45);
    sealed record ConfirmedVideo(string StoreId,string SourceProduct,string OwnerSku,string[] Skus,VideoClip Clip);
    ConfirmedVideo? ConfirmedGroup(string storeId,string sku)
    {
        var file=Path.Combine(Path.GetDirectoryName(path)!,"confirmed-video-groups.json");
        if(!File.Exists(file))return null;
        var groups=JsonSerializer.Deserialize<ConfirmedVideo[]>(File.ReadAllText(file),Json)??[];
        var matches=groups.Where(group=>group.StoreId==storeId&&group.Skus.Contains(sku,StringComparer.OrdinalIgnoreCase)).ToArray();
        if(matches.Length>1)throw new AppException("SKU 对应多条已确认的视频分组，请核对本机记录。",409);
        return matches.SingleOrDefault();
    }
    internal const string UploadFailed="平台明确提示上传失败，回查无视频后自动重传。";
    internal const string FileSelectionRejected="浏览器确认未选中文件。";
    const int MaxNetworkRetries=7;
    static bool NetworkError(Exception e)=>e is IOException or HttpRequestException or OperationCanceledException or TimeoutException or System.Net.WebSockets.WebSocketException||
        e is AppException app&&app.Message!=UploadFailed&&(app.Status is 408 or 502 or 503 or 504||
        new[]{"ERR_CONNECTION_","ERR_NETWORK_","ERR_TIMED_OUT","ERR_PROXY_","ERR_TUNNEL_","ERR_NAME_NOT_RESOLVED","ERR_INTERNET_DISCONNECTED","超时","连接中断","连接失败","连接已断开","微盘读取失败","页面未就绪","UpSeller 请求失败"}.Any(key=>app.Message.Contains(key,StringComparison.OrdinalIgnoreCase)));
    static bool CanRetry(Exception error,VideoRow row)=>row.Submitted?row.Plan!=null:
        row.SharedBatchId!=null||error is IOException or HttpRequestException or OperationCanceledException||
        error is AppException app&&(app.Message==FileSelectionRejected||app.Status>=500||app.Message.Contains("超时")||app.Message.Contains("连接中断")||
            app.Message.StartsWith("UpSeller 请求失败")||app.Message.Contains("页面未就绪")||app.Message.Contains("微盘读取失败")||app.Message.Contains("控件已变化"));

    public const int MaxParallelStores=3;
    sealed class ActiveBatch(string storeId,string? retrySku)
    {
        public string StoreId {get;}=storeId;
        public string? RetrySku {get;set;}=retrySku;
        public bool Started {get;set;}
        public bool Pause {get;set;}
        public CancellationTokenSource? RowCancellation {get;set;}
        public bool SubmissionInProgress {get;set;}
    }
    readonly Dictionary<Guid,ActiveBatch> active=[];
    bool loaded;
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    void Load()
    {
        if(loaded)return;
        if(File.Exists(path))batches.AddRange(JsonSerializer.Deserialize<VideoBatch[]>(File.ReadAllText(path),Json)??throw new AppException("视频任务记录损坏，请保留原文件并检查。",409));
        for(var i=0;i<batches.Count;i++)
        {
            var batch=batches[i];
            if(batch.Rows.Any(r=>IsMissingVideo(r)))
                batches[i]=batch with{Rows=batch.Rows.Select(r=>IsMissingVideo(r)?r with{Status="Skipped",Message=VideoSource.MissingMaterial,Asset=null,Sha256=null}:r).ToArray()};
        }
        for(var i=0;i<batches.Count;i++)if(batches[i].Status is "Running" or "Pausing")batches[i]=batches[i] with{Status="Paused",Rows=batches[i].Rows.Select(r=>r.Status=="Running"?r with{Status=r.Submitted?"NeedsReview":"Pending",Message=r.Submitted?"程序中断，上传结果未知；请回查。":"程序中断，可继续。"}:r).ToArray()};
        loaded=true;
    }
    void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary=path+".saving";
        File.WriteAllText(temporary,JsonSerializer.Serialize(batches,Json));File.Move(temporary,path,true);
    }
    public VideoBatch[] History(){lock(gate){Load();return batches.AsEnumerable().Reverse().ToArray();}}
    public async Task<VideoBatch> StartAsync(StartVideoRequest request,CancellationToken ct)=>
        (await StartManyAsync([request],ct))[0];
    public async Task<VideoBatch[]> StartManyAsync(StartVideoRequest[] requests,CancellationToken ct)
    {
        if(requests.Length is <1 or >MaxParallelStores||requests.Select(r=>r.StoreId).Distinct(StringComparer.Ordinal).Count()!=requests.Length)
            throw new AppException("请选择 1 至 3 家不同的美客多巴西店铺。",409);
        var available=await stores.StoresAsync(ct);
        var pending=requests.Select(request=>
        {
            var skus=VideoSource.ParseSkus(request.Skus);
            var candidates=available.Where(s=>s.Id==request.StoreId&&s.Platform.Contains("MercadoLibre",StringComparison.OrdinalIgnoreCase)&&s.Platform.Contains("巴西",StringComparison.Ordinal)).ToArray();
            if(candidates.Length!=1)throw new AppException("请选择有效的美客多巴西店铺。",409);
            return new VideoBatch(Guid.NewGuid(),candidates[0],DateTimeOffset.UtcNow,"Running",skus.Select(sku=>new VideoRow(sku)).ToArray());
        }).ToArray();
        lock(gate)
        {
            Load();
            foreach(var batch in pending)
                if(batches.Any(b=>b.Store.Id==batch.Store.Id&&b.Rows.Any(r=>r.Submitted&&batch.Rows.Any(row=>row.Sku==r.Sku))))
                    throw new AppException($"{batch.Store.Name} 有 SKU 已提交，请在历史任务回查。",409);
            var started=new List<VideoBatch>();
            try
            {
                foreach(var batch in pending){Begin(batch);batches.Add(batch);started.Add(batch);}
                Save();
            }
            catch
            {
                foreach(var batch in started){batches.Remove(batch);End(batch.Id);}
                throw;
            }
            return pending;
        }
    }
    void Begin(VideoBatch batch,string? retrySku=null)
    {
        if(active.Values.Any(work=>work.StoreId==batch.Store.Id))throw new AppException("该店铺已有视频任务，完成或暂停后可继续。",409);
        if(active.Count>=MaxParallelStores)throw new AppException("已有 3 家店铺上传视频，请等待空闲名额。",409);
        if(!runner.TryBeginVideo())throw new AppException("已有其他工作台任务执行中，请等待完成或暂停后再上传。",409);
        active.Add(batch.Id,new(batch.Store.Id,retrySku));
    }
    void End(Guid id){if(active.Remove(id))runner.EndVideo();}
    public VideoBatch Resume(Guid id,bool retryEmpty=false,string? retrySku=null)
    {
        lock(gate)
        {
            Load();var index=batches.FindIndex(b=>b.Id==id);if(index<0)throw new AppException("视频任务不存在。",404);
            var batch=batches[index];
            if(retryEmpty&&retrySku==null)
                retrySku=batch.Rows.Length==1?batch.Rows[0].Sku:throw new AppException("请选择需要重传的原提交 SKU。",409);
            if(retrySku!=null&&batch.Rows.Count(r=>r.Sku==retrySku)>1)throw new AppException("多链接请使用继续回查，不能按 SKU 强制重传。",409);
            if(retrySku!=null&&batch.Rows.SingleOrDefault(r=>r.Sku==retrySku) is not {Status:"NeedsReview",Submitted:true,Plan:{AllVariants:true,BeforeIds.Length:0},Asset:not null,Sha256:not null})
                throw new AppException("只能重传待核对、提交前无视频且有原素材的 SKU。",409);
            if(!batch.Rows.Any(r=>r.CanResume))throw new AppException("没有需要继续或回查的项目。",409);
            if(batches.Any(b=>b.Id!=id&&b.Store.Id==batch.Store.Id&&b.Rows.Any(r=>r.Submitted&&batch.Rows.Any(current=>current.Sku==r.Sku&&!current.Submitted&&current.Status is "Pending" or "WaitingRetry" or "Failed" or "NeedsReview"))))throw new AppException("另一批次已有该 SKU 的提交记录，请回查对应批次。",409);
            Begin(batch,retrySku);var updated=batch with{Status="Running",Rows=batch.Rows.Select(r=>r.CanResume?r with{Status="Pending",NetworkRetries=r.Status=="Failed"?0:r.NetworkRetries}:r).ToArray()};batches[index]=updated;
            try{Save();}catch{batches[index]=batch;End(id);throw;}
            return updated;
        }
    }
    static bool IsMissingVideo(VideoRow row)=>!row.Submitted&&
        (row.Status=="NoMaterial"||row.Status=="Failed"&&row.Message==VideoSource.MissingMaterial);

    public void Pause(Guid id)
    {
        lock(gate)
        {
            var index=batches.FindIndex(b=>b.Id==id);
            if(index<0)throw new AppException("视频任务不存在。",404);
            if(!active.TryGetValue(id,out var work))
            {
                if(batches[index].Status!="WaitingQuota")throw new AppException("该任务未执行。",409);
                batches[index]=batches[index] with{Status="Paused"};Save();return;
            }
            work.Pause=true;
            batches[index]=batches[index] with{Status="Pausing"};Save();
            if(!work.SubmissionInProgress&&work.RowCancellation is {} cancellation)_=cancellation.CancelAsync();
        }
    }
    void Update(Guid id,int row,Func<VideoRow,VideoRow> change){lock(gate){var i=batches.FindIndex(b=>b.Id==id);var rows=batches[i].Rows.ToArray();rows[row]=change(rows[row]);batches[i]=batches[i] with{Rows=rows};Save();}}
    (Guid BatchId,int Index,VideoRow Row)? SharedOwner(string storeId,VideoPlan? plan,string[]? shopeeSkus=null)
    {
        lock(gate)
        {
            foreach(var batch in batches.Where(b=>b.Store.Id==storeId))
                for(var i=0;i<batch.Rows.Length;i++)
                    if(batch.Rows[i] is {Submitted:true,Plan:{AllVariants:true} ownerPlan} row&&(plan?.MatchesGroup(ownerPlan)==true||ownerPlan.NeedsVariantLookup&&shopeeSkus?.Contains(row.Sku,StringComparer.OrdinalIgnoreCase)==true))return (batch.Id,i,row);
            return null;
        }
    }
    void GuardOlderSubmissions(string storeId,VideoPlan plan)
    {
        lock(gate)
        {
            var older=batches.Where(b=>b.Store.Id==storeId).SelectMany(b=>b.Rows).Where(r=>r.Submitted&&r.Plan?.AllVariants!=true);
            if(older.Any(r=>r.Plan==null||plan.MatchesGroup(r.Plan)||r.Status is "NeedsReview" or "Running" or "WaitingRetry" or "Pending"))
                throw new AppException("旧版视频提交的结果或变种范围尚需核对，请先回查原任务；未重复上传。",409);
        }
    }
    async Task ShareAsync(IVideoOperations operations,Guid batchId,int index,ZiniaoStore store,(Guid BatchId,int Index,VideoRow Row) owner,CancellationToken ct)
    {
        Update(batchId,index,r=>r with{SharedBatchId=owner.BatchId,SharedSku=owner.Row.Sku,OwnerItemId=owner.Row.Plan?.ItemId,Asset=owner.Row.Asset,Sha256=owner.Row.Sha256,Message=$"回查与 {owner.Row.Sku} 共用的商品视频"});
        if(owner.Row.Status is not "Published" and not "Uploaded" and not "Rejected")
        {
            if(owner.BatchId==batchId)
            {
                Update(batchId,index,r=>r with{Status="NeedsReview",Message=$"与 {owner.Row.Sku} 共用同一次提交，等待原任务回查。"});
                return;
            }
            var clips=await operations.CheckAsync(store,owner.Row.Plan!,ct);
            Finish(owner.BatchId,owner.Index,owner.Row.Plan!,clips);
            lock(gate)owner=(owner.BatchId,owner.Index,batches.Single(b=>b.Id==owner.BatchId).Rows[owner.Index]);
        }
        Update(batchId,index,r=>r with{Status=owner.Row.Status=="Rejected"?"Rejected":"Shared",Message=$"与 {owner.Row.Sku} 共用同一商品的视频：{owner.Row.Message}",Clips=owner.Row.Clips});
    }
    async Task<VideoAsset> FindMaterialAsync(string sku,VideoPlan plan,ZiniaoStore store,CancellationToken ct)
    {
        var skus=new[]{sku}.Concat(plan.ShopeeSkus??plan.FamilySkus??[]).Distinct(StringComparer.OrdinalIgnoreCase);
        var shop=VideoSource.ShopNumber(store.Name);
        int?[] folders=shop==null?[null]:[null,shop];
        foreach(var folder in folders)
        {
            foreach(var candidate in skus)
            {
                try{return await source.FindAsync(candidate,ct,folder);}
                catch(AppException missing) when(missing.Status==409&&missing.Message==VideoSource.MissingMaterial){}
            }
        }
        throw new AppException(VideoSource.MissingMaterial,409);
    }
    async Task CopyCachedMaterialAsync(VideoAsset asset,string file,CancellationToken ct)
    {
        var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(asset.Id)));
        var directory=Path.Combine(Path.GetDirectoryName(path)!,"video-download-cache",key);
        var cached=Path.Combine(directory,asset.Size.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await downloadGate.WaitAsync(ct);
        try
        {
            if(!File.Exists(cached)||new FileInfo(cached).Length!=asset.Size)
            {
                var quotaPath=Path.Combine(Path.GetDirectoryName(path)!,"video-download-quota.json");
                if(quotaUntil==null&&File.Exists(quotaPath))
                    quotaUntil=JsonSerializer.Deserialize<DateTimeOffset>(File.ReadAllText(quotaPath),Json);
                if(!source.HasRobotPool&&quotaUntil is {} until&&DateTimeOffset.UtcNow<until)throw new DownloadDeferredException(until);
                string downloaded;
                try{downloaded=await source.DownloadAsync(asset,ct);}
                catch(VideoDownloadQuotaException)
                {
                    var china=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
                    var nextDay=new DateTimeOffset(china.Date.AddDays(1),china.Offset);
                    if(!source.HasRobotPool)
                    {
                        quotaUntil=nextDay;
                        File.WriteAllText(quotaPath+".saving",JsonSerializer.Serialize(nextDay,Json));
                        File.Move(quotaPath+".saving",quotaPath,true);
                    }
                    throw new DownloadDeferredException(nextDay);
                }
                Directory.CreateDirectory(directory);
                var temporary=cached+".download";
                try
                {
                    File.Copy(downloaded,temporary,true);
                    if(new FileInfo(temporary).Length!=asset.Size)
                        throw new AppException("本机视频大小已变化，未上传。",409);
                    File.Move(temporary,cached,true);
                }
                finally{File.Delete(temporary);}
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(cached,file,true);
        }
        finally{downloadGate.Release();}
    }
    protected override Task ExecuteAsync(CancellationToken stoppingToken)=>
        Task.WhenAll(Enumerable.Range(0,MaxParallelStores).Select(_=>RunWorkerAsync(stoppingToken)));
    async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            VideoBatch? batch=null; ActiveBatch? work=null;
            lock(gate)
            {
                Load();
                if(seenRobotRevision!=source.RobotRevision)
                {
                    seenRobotRevision=source.RobotRevision;
                    var changed=false;
                    for(var i=0;i<batches.Count;i++)
                    {
                        if(batches[i].Status is not ("Running" or "WaitingQuota")||!batches[i].Rows.Any(r=>r.Status=="DownloadDeferred"))continue;
                        batches[i]=batches[i] with{Rows=batches[i].Rows.Select(r=>r.Status=="DownloadDeferred"?r with{DownloadAfter=DateTimeOffset.UtcNow}:r).ToArray()};
                        changed=true;
                    }
                    if(changed)Save();
                }
                if(active.Count<MaxParallelStores)
                {
                    var now=DateTimeOffset.UtcNow;
                    var index=batches.FindIndex(b=>b.Status=="WaitingQuota"&&
                        !active.Values.Any(w=>w.StoreId==b.Store.Id)&&b.Rows.Any(r=>r.Status=="DownloadDeferred"&&r.DownloadAfter<=now));
                    if(index>=0&&runner.TryBeginVideo())
                    {
                        var parked=batches[index];
                        active.Add(parked.Id,new(parked.Store.Id,null));
                        batches[index]=parked with{Status="Running",Rows=parked.Rows.Select(r=>r.Status=="DownloadDeferred"&&r.DownloadAfter<=now?r with{Status="Pending",DownloadAfter=null}:r).ToArray()};
                        try{Save();}catch{batches[index]=parked;End(parked.Id);throw;}
                    }
                }
                foreach(var (id,candidate) in active)
                {
                    if(candidate.Started)continue;
                    candidate.Started=true;
                    work=candidate;
                    batch=batches.Single(b=>b.Id==id);
                    break;
                }
            }
            if(batch==null||work==null){try{await Task.Delay(250,stoppingToken);}catch(OperationCanceledException){break;}continue;}
            IVideoOperations? operations=null;
            try
            {
                operations=createOperations();
                var shopeeGroups=new Dictionary<string,string[]>(StringComparer.OrdinalIgnoreCase);
                while(true)
                {
                    var retryNeeded=false;
                    for(var row=0;row<batch.Rows.Length;row++)
                    {
                        lock(gate){if(work.Pause||stoppingToken.IsCancellationRequested)break;}
                        var item=batch.Rows[row];if(item.Status is not ("Pending" or "WaitingRetry"))continue;
                        Update(batch.Id,row,r=>r with{Status="Running",Message=r.Submitted?"回查上传结果":"核对商品链接和变种"});
                        using var limit=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        lock(gate){if(work.Pause)break;work.RowCancellation=limit;work.SubmissionInProgress=false;}
                        try
                        {
                            limit.CancelAfter(TimeSpan.FromMinutes(40));var ct=limit.Token;
                            if(item.Submitted)
                            {
                                if(item.Plan==null)throw new AppException("已提交记录缺少商品计划，请人工核对。",409);
                                var clips=await operations.CheckAsync(batch.Store,item.Plan,ct);
                                if(clips.Length>0)Update(batch.Id,row,r=>r with{EmptySince=null,UploadError=false});
                                if(clips.Length==0&&(work.RetrySku==item.Sku||item.CanRetryEmpty(DateTimeOffset.UtcNow)))
                                {
                                    if(work.RetrySku==item.Sku)work.RetrySku=null;
                                    var retryShop=VideoSource.ShopNumber(batch.Store.Name);
                                    if(!VideoSource.InFolder(item.Asset!,null)&&(retryShop==null||!VideoSource.InFolder(item.Asset!,retryShop)))
                                        throw new AppException("原素材不在公共目录或对应店铺目录，未重传。",409);
                                    var pathToAsset=Path.Combine(Path.GetDirectoryName(path)!,"video-materials",batch.Id.ToString(),row.ToString(),Path.GetFileName(item.Asset!.Name));
                                    if(!File.Exists(pathToAsset)||new FileInfo(pathToAsset).Length!=item.Asset.Size)
                                        throw new AppException("原视频缓存缺失或不完整。",409);
                                    await using(var stream=File.OpenRead(pathToAsset))
                                        if(Convert.ToHexString(await SHA256.HashDataAsync(stream,ct))!=item.Sha256)
                                            throw new AppException("原视频缓存校验失败。",409);
                                    var sent=await operations.UploadAsync(item.Plan,pathToAsset,()=>
                                    {
                                        lock(gate)
                                        {
                                            if(work.Pause||stoppingToken.IsCancellationRequested)throw new OperationCanceledException("上传已暂停。",stoppingToken);
                                            work.SubmissionInProgress=true;
                                            Update(batch.Id,row,r=>r with{EmptySince=null,UploadError=false,Message="已核实列表为空，正在核验原文件交付"});
                                        }
                                        return Task.CompletedTask;
                                    },ct);
                                    var readBack=await operations.CheckAsync(batch.Store,item.Plan,ct);
                                    Finish(batch.Id,row,item.Plan,readBack,sent);continue;
                                }
                                if(clips.Length==0)Update(batch.Id,row,r=>r with{EmptySince=r.EmptySince??DateTimeOffset.UtcNow});
                                Finish(batch.Id,row,item.Plan,clips);continue;
                            }
                            if(item.SharedBatchId is {} sharedBatch)
                            {
                                (Guid BatchId,int Index,VideoRow Row) owner;
                                lock(gate)
                                {
                                    var previous=batches.SingleOrDefault(b=>b.Id==sharedBatch&&b.Store.Id==batch.Store.Id)??throw new AppException("共用视频的原任务不存在，请人工核对。",409);
                                    var index=Array.FindIndex(previous.Rows,r=>r.Sku==item.SharedSku&&r.Submitted&&(item.OwnerItemId==null||r.Plan?.ItemId==item.OwnerItemId));
                                    if(index<0||previous.Rows[index] is not {Submitted:true,Plan:{AllVariants:true}})throw new AppException("共用视频的原提交范围不明，请人工核对。",409);
                                    owner=(sharedBatch,index,previous.Rows[index]);
                                }
                                await ShareAsync(operations,batch.Id,row,batch.Store,owner,ct);continue;
                            }
                            if(item.LinkId==null&&ConfirmedGroup(batch.Store.Id,item.Sku) is {} confirmed)
                            {
                                Update(batch.Id,row,r=>r with{Status="Shared",SharedSku=confirmed.OwnerSku,Clips=[confirmed.Clip],
                                    Message=$"UpSeller Shopee 父商品 {confirmed.SourceProduct} 与 {confirmed.OwnerSku} 共用已确认视频，跳过素材搜索和上传。"});
                                continue;
                            }
                            VideoSource.ParseSkus(item.Sku); // Validate legacy batches too.
                            VideoPlan plan;
                            try{plan=item.LinkId==null?await operations.PrepareAsync(batch.Store,item.Sku,ct):await operations.PrepareLinkAsync(batch.Store,item.Sku,item.LinkId,ct);}
                            catch(MultipleVideoLinks links) when(item.LinkId==null&&!item.Submitted)
                            {
                                lock(gate)
                                {
                                    var ix=batches.FindIndex(b=>b.Id==batch.Id);
                                    var rows=batches[ix].Rows.ToList();
                                    rows[row]=new VideoRow(item.Sku,LinkId:links.Ids[0]);
                                    foreach(var link in links.Ids.Skip(1))rows.Add(new VideoRow(item.Sku,LinkId:link));
                                    batch=batches[ix]=batches[ix] with{Rows=rows.ToArray()};
                                    Save();
                                }
                                row--;continue;
                            }
                            catch(AppException empty) when((empty is VideoEmptyException or VideoPausedException)&&!item.Submitted&&item.SharedBatchId==null)
                            {
                                Update(batch.Id,row,r=>r with{Status="Skipped",Message=empty.Message});
                                continue;
                            }
                            if(!plan.AllVariants)throw new AppException("尚未确认整个多变种商品的视频范围，未提交。",409);
                            Update(batch.Id,row,r=>r with{Plan=plan,Message="已确认同商品所有变种共用视频"});
                            GuardOlderSubmissions(batch.Store.Id,plan);
                            if(SharedOwner(batch.Store.Id,plan) is {} sharedOwner)
                            {
                                await ShareAsync(operations,batch.Id,row,batch.Store,sharedOwner,ct);continue;
                            }
                            if(plan.ExistingSharedClips is {Length:>0} existing)
                            {
                                Update(batch.Id,row,r=>r with{Status="Shared",Clips=existing,Message="已核验同一商品的变种共用店铺现有视频。"});
                                continue;
                            }
                            if(plan.BeforeIds.Length>0)
                            {
                                Update(batch.Id,row,r=>r with{Status="Skipped",Clips=plan.ExistingClips,Message="该商品已有视频，已跳过上传。"});
                                continue;
                            }
                            if(plan.NeedsVariantLookup)
                            {
                                if(!shopeeGroups.TryGetValue(item.Sku,out var siblings))
                                {
                                    using var lookup=CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    lookup.CancelAfter(TimeSpan.FromSeconds(15));
                                    try{siblings=await operations.FindShopeeSkusAsync(item.Sku,lookup.Token);}
                                    catch(Exception e) when(!ct.IsCancellationRequested&&e is AppException or HttpRequestException or OperationCanceledException or JsonException){siblings=[];}
                                    shopeeGroups[item.Sku]=siblings;
                                }
                                if(siblings.Length>1&&siblings.Contains(item.Sku,StringComparer.OrdinalIgnoreCase))
                                {
                                    plan=plan with{ShopeeSkus=siblings};
                                    Update(batch.Id,row,r=>r with{Plan=plan});
                                    if(item.LinkId==null&&SharedOwner(batch.Store.Id,plan,siblings) is {} siblingOwner)
                                    {
                                        await ShareAsync(operations,batch.Id,row,batch.Store,siblingOwner,ct);continue;
                                    }
                                }
                            }
                            var materialDirectory=Path.Combine(Path.GetDirectoryName(path)!,"video-materials",batch.Id.ToString(),row.ToString());
                            var cached=item.Asset!=null?Path.Combine(materialDirectory,Path.GetFileName(item.Asset.Name)):null;
                            var reuse=false;
                            var shop=VideoSource.ShopNumber(batch.Store.Name);
                            if(cached!=null&&item.Sha256!=null&&item.Asset is {} cachedAsset&&
                                (VideoSource.InFolder(cachedAsset,null)||shop!=null&&VideoSource.InFolder(cachedAsset,shop))&&
                                File.Exists(cached)&&new FileInfo(cached).Length==cachedAsset.Size)
                            {
                                await using var saved=File.OpenRead(cached);
                                reuse=Convert.ToHexString(await SHA256.HashDataAsync(saved,ct))==item.Sha256;
                            }
                            string file;
                            if(reuse){file=cached!;Update(batch.Id,row,r=>r with{Message="本地视频缓存SHA256已核验，准备上传"});}
                            else
                            {
                                var asset=await FindMaterialAsync(item.Sku,plan,batch.Store,ct);
                                Update(batch.Id,row,r=>r with{Asset=asset,Message="下载微盘视频"});
                                file=Path.Combine(materialDirectory,Path.GetFileName(asset.Name));
                                await CopyCachedMaterialAsync(asset,file,ct);
                                if(new FileInfo(file).Length!=asset.Size)throw new AppException("本机视频大小已变化，未上传。",409);
                                await using var stream=File.OpenRead(file);
                                item=item with{Sha256=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct))};
                            }
                            Update(batch.Id,row,r=>r with{Plan=plan,Sha256=item.Sha256,Message="素材与精确商品已核验"});
                            lock(gate){if(work.Pause)break;}
                            var uploaded=await operations.UploadAsync(plan,file,()=>
                            {
                                lock(gate){if(work.Pause||stoppingToken.IsCancellationRequested)throw new OperationCanceledException("上传已暂停。",stoppingToken);work.SubmissionInProgress=true;Update(batch.Id,row,r=>r with{Submitted=true,Message="已记录提交检查点，正在核验选文件及平台结果"});}
                                return Task.CompletedTask;
                            },ct);
                            // Only an independent page load can confirm the newly returned clip.
                            var verified=await operations.CheckAsync(batch.Store,plan,ct);
                            Finish(batch.Id,row,plan,verified,uploaded);
                        }
                        catch(DownloadDeferredException deferred)
                        {
                            Update(batch.Id,row,r=>r with{Status="DownloadDeferred",DownloadAfter=deferred.Until,Message="下载额度已用完，预计北京时间 "+deferred.Until.ToString("MM-dd HH:mm")+" 后自动继续。"});
                        }
                        catch(AppException missing) when(missing.Message==VideoSource.MissingMaterial)
                        {
                            Update(batch.Id,row,r=>r with{Status="Skipped",Message=missing.Message,Asset=null,Sha256=null});
                        }
                        catch(OperationCanceledException) when(work.Pause&&!work.SubmissionInProgress)
                        {
                            break;
                        }
                        catch(Exception e)
                        {
                            var failure=e switch{
                                AppException app=>app.Message,
                                System.Net.WebSockets.WebSocketException ws=>$"紫鸟 WebSocket 连接中断（{ws.WebSocketErrorCode}）",
                                _=>$"连接或读取异常（{e.GetType().Name}）"};
                            logger.LogWarning("视频任务 {Sku} 处理未完成：{Type}，{Reason}",item.Sku,e.GetType().Name,failure);
                            VideoRow current;
                            lock(gate)current=batches.Single(b=>b.Id==batch.Id).Rows[row];
                            if(!current.Submitted&&failure.StartsWith("紫鸟绑定店铺标签失败 [CDP_ERROR]",StringComparison.Ordinal))
                            {
                                lock(gate)work.Pause=true;
                                Update(batch.Id,row,r=>r with{Status="Pending",Message=failure+" 本店已暂停，请检查紫鸟后继续。"});
                                break;
                            }
                            if(e is AppException {Status:422,Message:FileSelectionRejected}&&current.Submitted&&!item.Submitted)
                            {
                                Update(batch.Id,row,r=>r with{Submitted=false});
                                current=current with{Submitted=false};
                            }
                            if(current.Submitted&&e is AppException {Message:UploadFailed})
                                Update(batch.Id,row,r=>r with{UploadError=true});
                            var network=NetworkError(e);
                            var retry=retrySeconds>0&&(network?current.NetworkRetries<MaxNetworkRetries:CanRetry(e,current));
                            if(retry)retryNeeded=true;
                            Update(batch.Id,row,r=>
                            {
                                var check=r.Submitted||r.SharedBatchId!=null;
                                var status=retry?"WaitingRetry":check&&(!network||r.NetworkRetries<MaxNetworkRetries)?"NeedsReview":"Failed";
                                var count=r.NetworkRetries+(network&&retry?1:0);
                                var reason=failure;
                                if(network)
                                {
                                    reason=reason.Split("；未重复提交价格")[0];
                                    if(retry)reason+=$" 等待重试（第 {count}/{MaxNetworkRetries} 次）。";
                                    else if(count>=MaxNetworkRetries)reason+=$" 已重试 {count} 次，停止自动重试。";
                                    if(check)reason+=" 恢复后先核对原提交。";
                                }
                                else if(check&&e.Message.StartsWith("紫鸟")&&(e.Message.Contains("文件")||e.Message.Contains("目录")))reason=e.Message;
                                else if(check&&e.Message!=UploadFailed)
                                    reason=e.Message=="商品视频列表未发现本次新增视频，继续回查。"?
                                        (r.EmptySince!=null&&r.Asset!=null&&r.Plan is {AllVariants:true,BeforeIds.Length:0}?"未发现新增视频，再次核实为空后自动重传。":e.Message):
                                        retry?"提交结果未知，等待自动回查。":"商品视频上传结果未知；同组仅回查，不重复提交。";
                                else if(retry&&e.Message!=UploadFailed)reason+=" 等待自动重试。";
                                return r with{Status=status,Message=reason,NetworkRetries=count};
                            });
                        }
                        finally{lock(gate){work.RowCancellation=null;work.SubmissionInProgress=false;}}
                    }
                    if(!retryNeeded)break;
                    for(var seconds=0;seconds<retrySeconds;seconds++)
                    {
                        lock(gate){if(work.Pause||stoppingToken.IsCancellationRequested)break;}
                        try{await Task.Delay(1000,stoppingToken);}catch(OperationCanceledException){break;}
                    }
                    lock(gate)
                    {
                        if(work.Pause||stoppingToken.IsCancellationRequested)break;
                        var index=batches.FindIndex(b=>b.Id==batch.Id);
                        var rows=batches[index].Rows.ToArray();
                        for(var row=0;row<rows.Length;row++)
                            if(rows[row].Status=="DownloadDeferred"&&rows[row].DownloadAfter<=DateTimeOffset.UtcNow)
                                rows[row]=rows[row] with{Status="Pending",DownloadAfter=null};
                        batch=batches[index]=batches[index] with{Rows=rows};
                        Save();
                    }
                }
            }
            finally
            {
                try{if(operations!=null)await operations.DisposeAsync();}
                finally{lock(gate){var index=batches.FindIndex(b=>b.Id==batch.Id);var current=batches[index];batches[index]=current with{Status=operations==null||work.Pause||stoppingToken.IsCancellationRequested?"Paused":current.Rows.Any(r=>r.Status=="DownloadDeferred")?"WaitingQuota":"Completed",Rows=current.Rows.Select(r=>r.Status=="Running"?r with{Status=r.Submitted||r.SharedBatchId!=null?"NeedsReview":"Pending",Message=r.Submitted||r.SharedBatchId!=null?"暂停，继续后先回查视频":"已暂停，可继续"}:r).ToArray()};try{Save();}finally{End(batch.Id);}}}
            }
        }
    }
    void Finish(Guid id,int row,VideoPlan plan,VideoClip[] clips,VideoClip[]? uploaded=null)
    {
        var added=clips.Where(c=>!plan.BeforeIds.Contains(c.Id,StringComparer.Ordinal)).ToArray();
        if(added.Length==0)throw new AppException("商品视频列表未发现本次新增视频，继续回查。",409);
        if(added.Length!=1||uploaded!=null&&!uploaded.Any(c=>c.Id==added[0].Id))throw new AppException("未独立确认唯一新增视频，请人工核对。",409);
        var state=added[0].State;
        if(!added[0].HasDecision&&(!plan.SoldOut||string.IsNullOrWhiteSpace(added[0].Id)||added[0].Id.StartsWith("optimistic-",StringComparison.OrdinalIgnoreCase)))throw new AppException("新增视频尚无审核或发布结果，继续回查。",409);
        state=state.Trim();
        var rejected=state.Equals("RECUSADO",StringComparison.OrdinalIgnoreCase)||state.Contains("拒绝",StringComparison.Ordinal);
        var published=state.Equals("PUBLICADO",StringComparison.OrdinalIgnoreCase)||state.Contains("已发布",StringComparison.Ordinal);
        Update(id,row,r=>r with{Status=rejected?"Rejected":published?"Published":"Uploaded",Message=rejected?"视频已上传，但被平台拒绝":published?"视频已发布并回读核验":!added[0].HasDecision?"视频已上传并回读，售罄商品重新激活后送审。":"视频已上传，平台状态："+state,Clips=added});
        if(!plan.AllVariants)return;
        lock(gate)
        {
            var ownerBatch=batches.Single(b=>b.Id==id);var owner=ownerBatch.Rows[row];var changed=false;
            for(var i=0;i<batches.Count;i++)
            {
                if(batches[i].Store.Id!=ownerBatch.Store.Id)continue;
                var rows=batches[i].Rows.Select(r=>
                {
                    var linked=r.SharedBatchId==id&&r.SharedSku==owner.Sku&&(r.OwnerItemId==null||r.OwnerItemId==plan.ItemId);
                    var sameGroup=r.Plan is {AllVariants:true} sibling&&(plan.MatchesGroup(sibling)||r.LinkId==null&&sibling.NeedsVariantLookup&&plan.ShopeeSkus?.Contains(r.Sku,StringComparer.OrdinalIgnoreCase)==true);
                    if(r.Submitted||!linked&&!sameGroup||r.Status is not ("Failed" or "NeedsReview" or "WaitingRetry" or "Pending"))return r;
                    changed=true;return r with{Status=rejected?"Rejected":"Shared",SharedBatchId=id,SharedSku=owner.Sku,Asset=owner.Asset,Sha256=owner.Sha256,Clips=added,Message=$"与 {owner.Sku} 共用同一商品的视频：{owner.Message}"};
                }).ToArray();
                batches[i]=batches[i] with{Rows=rows};
            }
            if(changed)Save();
        }
    }
}
