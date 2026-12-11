using System.Security.Cryptography;
using System.Text.Json;
using Repricing.Execution;
using Repricing.Jobs;
namespace Repricing.Video;

public record VideoRow(string Sku,string Status="Pending",string Message="等待处理",VideoAsset? Asset=null,VideoPlan? Plan=null,bool Submitted=false,string? Sha256=null,VideoClip[]? Clips=null);
public record VideoBatch(Guid Id,ZiniaoStore Store,DateTimeOffset CreatedAt,string Status,VideoRow[] Rows);
public record StartVideoRequest(string StoreId,string Skus);
public sealed class VideoQueue(IVideoSource source,IVideoOperations operations,IZiniaoReader stores,JobRunner runner,IConfiguration config,ILogger<VideoQueue> logger):BackgroundService
{
    readonly object gate=new();
    readonly string path=Path.Combine(config["DataDirectory"]??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricing"),"video-batches.json");
    readonly List<VideoBatch> batches=[];
    bool loaded,pause;Guid? active;
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    void Load()
    {
        if(loaded)return;
        if(File.Exists(path))batches.AddRange(JsonSerializer.Deserialize<VideoBatch[]>(File.ReadAllText(path),Json)??throw new AppException("视频任务记录损坏，请保留原文件并检查。",409));
        for(var i=0;i<batches.Count;i++)if(batches[i].Status=="Running")batches[i]=batches[i] with{Status="Paused",Rows=batches[i].Rows.Select(r=>r.Status=="Running"?r with{Status=r.Submitted?"NeedsReview":"Pending",Message=r.Submitted?"程序中断，上传结果未知；请回查。":"程序中断，可继续。"}:r).ToArray()};
        loaded=true;
    }
    void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary=path+".saving";
        File.WriteAllText(temporary,JsonSerializer.Serialize(batches,Json));File.Move(temporary,path,true);
    }
    public VideoBatch[] History(){lock(gate){Load();return batches.AsEnumerable().Reverse().ToArray();}}
    public async Task<VideoBatch> StartAsync(StartVideoRequest request,CancellationToken ct)
    {
        var skus=VideoSource.ParseSkus(request.Skus);
        var candidates=(await stores.StoresAsync(ct)).Where(s=>s.Id==request.StoreId&&s.Platform.Contains("MercadoLibre",StringComparison.OrdinalIgnoreCase)&&s.Platform.Contains("巴西",StringComparison.Ordinal)).ToArray();
        if(candidates.Length!=1)throw new AppException("请选择唯一的美客多巴西店铺。",409);
        lock(gate)
        {
            Load();
            var batch=new VideoBatch(Guid.NewGuid(),candidates[0],DateTimeOffset.UtcNow,"Running",skus.Select(sku=>new VideoRow(sku)).ToArray());
            if(batches.Any(b=>b.Store.Id==request.StoreId&&b.Rows.Any(r=>skus.Contains(r.Sku,StringComparer.Ordinal)&&r.Submitted)))throw new AppException("所选 SKU 已有上传提交记录，请在历史任务回查，避免重复上传。",409);
            Begin(batch.Id);batches.Add(batch);
            try{Save();}catch{batches.Remove(batch);End();throw;}
            return batch;
        }
    }
    void Begin(Guid id)
    {
        if(active!=null||!runner.TryBeginVideo())throw new AppException("已有店铺任务执行中，请等待完成或暂停后再上传。",409);
        active=id;pause=false;
    }
    void End(){active=null;runner.EndVideo();}
    public VideoBatch Resume(Guid id)
    {
        lock(gate)
        {
            Load();var index=batches.FindIndex(b=>b.Id==id);if(index<0)throw new AppException("视频任务不存在。",404);
            var batch=batches[index];
            if(!batch.Rows.Any(r=>r.Status is "Pending" or "Failed" or "NeedsReview"))throw new AppException("没有需要继续或回查的项目。",409);
            if(batches.Any(b=>b.Id!=id&&b.Store.Id==batch.Store.Id&&b.Rows.Any(r=>r.Submitted&&batch.Rows.Any(current=>current.Sku==r.Sku&&!current.Submitted&&current.Status is "Pending" or "Failed" or "NeedsReview"))))throw new AppException("另一批次已有该 SKU 的提交记录，请回查对应批次。",409);
            Begin(id);var updated=batch with{Status="Running",Rows=batch.Rows.Select(r=>r.Status is "Failed" or "NeedsReview"?r with{Status="Pending"}:r).ToArray()};batches[index]=updated;
            try{Save();}catch{batches[index]=batch;End();throw;}
            return updated;
        }
    }
    public void Pause(Guid id){lock(gate){if(active!=id)throw new AppException("该任务未执行。",409);pause=true;}}
    void Update(Guid id,int row,Func<VideoRow,VideoRow> change){lock(gate){var i=batches.FindIndex(b=>b.Id==id);var rows=batches[i].Rows.ToArray();rows[row]=change(rows[row]);batches[i]=batches[i] with{Rows=rows};Save();}}
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            VideoBatch? batch;lock(gate){Load();batch=active is {} id?batches.Single(b=>b.Id==id):null;}
            if(batch==null){try{await Task.Delay(250,stoppingToken);}catch(OperationCanceledException){break;}continue;}
            try
            {
                for(var row=0;row<batch.Rows.Length;row++)
                {
                    lock(gate){if(pause||stoppingToken.IsCancellationRequested)break;}
                    var item=batch.Rows[row];if(item.Status!="Pending")continue;
                    Update(batch.Id,row,r=>r with{Status="Running",Message=r.Submitted?"回查上传结果":"查找微盘视频"});
                    try
                    {
                        using var limit=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);limit.CancelAfter(TimeSpan.FromMinutes(10));var ct=limit.Token;
                        if(item.Submitted)
                        {
                            if(item.Plan==null)throw new AppException("已提交记录缺少商品计划，请人工核对。",409);
                            var clips=await operations.CheckAsync(batch.Store,item.Plan,ct);
                            Finish(batch.Id,row,item.Plan,clips);continue;
                        }
                        var asset=await source.FindAsync(item.Sku,ct);
                        Update(batch.Id,row,r=>r with{Asset=asset,Message="下载微盘视频"});
                        var downloaded=await source.DownloadAsync(asset,ct);
                        var materialDirectory=Path.Combine(Path.GetDirectoryName(path)!,"video-materials",batch.Id.ToString(),row.ToString());
                        Directory.CreateDirectory(materialDirectory);
                        var file=Path.Combine(materialDirectory,Path.GetFileName(asset.Name));
                        File.Copy(downloaded,file,true);
                        if(new FileInfo(file).Length!=asset.Size)throw new AppException("本机视频大小已变化，未上传。",409);
                        await using(var stream=File.OpenRead(file))item=item with{Sha256=Convert.ToHexString(await SHA256.HashDataAsync(stream,ct))};
                        var plan=await operations.PrepareAsync(batch.Store,item.Sku,ct);
                        Update(batch.Id,row,r=>r with{Plan=plan,Sha256=item.Sha256,Message="素材与精确商品已核验"});
                        lock(gate){if(pause)break;}
                        var uploaded=await operations.UploadAsync(plan,file,()=>
                        {
                            lock(gate){if(pause||stoppingToken.IsCancellationRequested)throw new OperationCanceledException("上传已暂停。",stoppingToken);Update(batch.Id,row,r=>r with{Submitted=true,Message="提交前检查点已保存，正在上传"});}
                            return Task.CompletedTask;
                        },ct);
                        // Only an independent page load can confirm the newly returned clip.
                        var verified=await operations.CheckAsync(batch.Store,plan,ct);
                        Finish(batch.Id,row,plan,verified,uploaded);
                    }
                    catch(Exception e)
                    {
                        logger.LogWarning("视频任务处理未完成：{Type}",e.GetType().Name);
                        Update(batch.Id,row,r=>r with{Status=r.Submitted?"NeedsReview":"Failed",Message=r.Submitted?"上传结果未知；仅回查，不重复提交。":e is AppException?e.Message:e is OperationCanceledException?"处理已暂停或超时，可继续。":"处理失败，请检查本机连接后继续。"});
                    }
                }
            }
            finally
            {
                try{await operations.DisposeAsync();}
                finally{lock(gate){var index=batches.FindIndex(b=>b.Id==batch.Id);batches[index]=batches[index] with{Status=pause||stoppingToken.IsCancellationRequested?"Paused":"Completed",Rows=batches[index].Rows.Select(r=>r.Status=="Running"?r with{Status=r.Submitted?"NeedsReview":"Pending"}:r).ToArray()};try{Save();}finally{End();}}}
            }
        }
    }
    void Finish(Guid id,int row,VideoPlan plan,VideoClip[] clips,VideoClip[]? uploaded=null)
    {
        var added=clips.Where(c=>!plan.BeforeIds.Contains(c.Id,StringComparer.Ordinal)).ToArray();
        if(added.Length!=1||uploaded!=null&&!uploaded.Any(c=>c.Id==added[0].Id))throw new AppException("未独立确认唯一新增视频，请人工核对。",409);
        var state=added[0].State;
        if(string.IsNullOrWhiteSpace(state))throw new AppException("新增视频尚无平台状态，继续回查。",409);
        var rejected=state.Equals("RECUSADO",StringComparison.OrdinalIgnoreCase)||state.Contains("拒绝",StringComparison.Ordinal);
        var published=state.Equals("PUBLICADO",StringComparison.OrdinalIgnoreCase)||state.Contains("已发布",StringComparison.Ordinal);
        Update(id,row,r=>r with{Status=rejected?"Rejected":published?"Published":"Uploaded",Message=rejected?"视频已上传，但被平台拒绝":published?"视频已发布并回读核验":"视频已上传，平台状态："+state,Clips=added});
    }
}
