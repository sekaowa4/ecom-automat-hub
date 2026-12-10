using System.Text.Json;
using Repricing.Execution;
using Repricing.Jobs;

namespace Repricing.Api;

public static class SubsidyEndpoints
{
    public record RunRequest(string StoreId,bool Resume=false,string? BatchId=null);
    public record Detail(SubsidyCandidate Candidate,string Result);

    public static void MapSubsidies(this WebApplication app)
    {
        string? activeBatch=null;
        ActiveCandidate? activeCandidate=null;
        var journalLock=new object();
        app.MapGet("/api/subsidies/history",(IConfiguration config)=>
        {
            var directory=DataDirectory(config);
            BatchEvent[] events;
            JournalEntry[] entries;
            lock(journalLock)
            {
                events=Read<BatchEvent>(Path.Combine(directory,"subsidy-batches.jsonl"));
                entries=Read<JournalEntry>(Path.Combine(directory,"subsidy-enrollment.jsonl"));
            }
            var current=Volatile.Read(ref activeBatch);
            var working=Volatile.Read(ref activeCandidate);
            var byBatch=entries.ToLookup(e=>e.BatchId);
            var batches=events.GroupBy(e=>e.Id).Select(group=>
            {
                var start=group.First();
                var last=group.Last();
                var rows=byBatch[group.Key].GroupBy(e=>(e.ItemId,e.PromotionId)).Select(g=>g.Last()).ToArray();
                var status=last.State=="Completed"?"已结束":current==start.Id&&last.State!="Interrupted"?"执行中":"中断待核对";
                var recordedKeys=rows.Select(e=>(e.ItemId,e.PromotionId)).ToHashSet();
                var waiting=last.State!="Completed"
                    ?ReadCandidates(Path.Combine(directory,"subsidy-batch-"+start.Id+".json"))
                        .Where(c=>!recordedKeys.Contains((c.ItemId,c.PromotionId))).Select(c=>new HistoryDetail(c,"待执行",null))
                    :[];
                return new BatchHistory(start.Id,start.StoreId,group.LastOrDefault(e=>e.StoreName!=null)?.StoreName??start.StoreId,
                    start.At,status,rows.Count(e=>e.State!=Checkpoint&&!e.State.StartsWith(RetryPending,StringComparison.Ordinal)),last.Total,rows.Select(ToDetail).Concat(waiting).ToArray(),last.Error,working?.BatchId==start.Id?working.Candidate:null);
            });
            var legacy=byBatch[null].GroupBy(e=>e.StoreId).Select(group=>
            {
                var rows=group.ToArray();
                var completed=rows.Where(e=>e.State!=Checkpoint).Select(e=>(e.ItemId,e.PromotionId)).ToHashSet();
                var details=rows.Where(e=>e.State!=Checkpoint||!completed.Contains((e.ItemId,e.PromotionId)))
                    .Select(ToDetail).ToArray();
                var name=events.LastOrDefault(e=>e.StoreId==group.Key&&e.StoreName!=null)?.StoreName??group.Key;
                return new BatchHistory("legacy-"+group.Key,group.Key,name,rows[0].At,"旧版记录",null,null,details,null);
            });
            return batches.Concat(legacy).OrderByDescending(b=>b.CreatedAt).ToArray();
        });
        app.MapGet("/api/subsidies/stores",async(NativeZiniao client,CancellationToken ct)=>await client.StoresAsync(ct));
        app.MapPost("/api/subsidies/probe",async(RunRequest request,NativeZiniao client,JobRunner runner,CancellationToken ct)=>
        {
            if(!runner.TryBeginSubsidies())throw new AppException("已有任务运行。",409);
            try
            {
                var store=(await client.StoresAsync(ct)).Single(s=>s.Id==request.StoreId);
                var result=await client.ReadSubsidyPageAsync(store,1,ct);
                return new{products=result.Products.Length,result.HasNext};
            }
            finally{try{await client.CloseAsync();}finally{runner.EndSubsidies();}}
        });
        app.MapPost("/api/subsidies/run",async(RunRequest request,NativeZiniao client,JobRunner runner,IConfiguration config,HttpResponse response,IHostApplicationLifetime lifetime,CancellationToken requestAborted)=>
        {
            if(!runner.TryBeginSubsidies())throw new AppException("已有调价或补贴任务在执行，请等当前任务结束。",409);
            var ct=lifetime.ApplicationStopping;
            async Task Emit(object value)
            {
                if(requestAborted.IsCancellationRequested)return;
                try
                {
                    await response.WriteAsync(JsonSerializer.Serialize(value,Json)+"\n",requestAborted);
                    await response.Body.FlushAsync(requestAborted);
                }
                catch(OperationCanceledException) when(requestAborted.IsCancellationRequested){}
                catch(IOException) {}
            }
            response.ContentType="application/x-ndjson";
            var directory=DataDirectory(config);
            var journal=Path.Combine(directory,"subsidy-enrollment.jsonl");
            var batchPath=Path.Combine(directory,"subsidy-batches.jsonl");
            var batchId=request.BatchId??Guid.NewGuid().ToString("N");
            int? total=null;
            string? storeName=null;
            bool recorded=false;
            void RecordBatch(string state,string? error=null)
            {
                lock(journalLock) Append(batchPath,new BatchEvent(batchId,request.StoreId,storeName,DateTimeOffset.UtcNow,state,total,error));
            }
            try
            {
                Directory.CreateDirectory(directory);
                var previous=request.BatchId==null?null:Read<BatchEvent>(batchPath).LastOrDefault(e=>e.Id==batchId);
                if(request.BatchId!=null&&(!Guid.TryParseExact(batchId,"N",out _)||previous==null||
                    previous.State=="Completed"||previous.StoreId!=request.StoreId||previous.Total==null))
                    throw new AppException("该批次没有可继续的报名候选。",409);
                total=previous?.Total;
                storeName=previous?.StoreName;
                Volatile.Write(ref activeBatch,batchId);
                RecordBatch("Running");
                recorded=true;
                await Emit(new{batchId,phase=previous==null?"开始扫描":"正在恢复报名"});
                var store=(await client.StoresAsync(ct)).SingleOrDefault(s=>s.Id==request.StoreId&&s.Platform.Contains("巴西",StringComparison.Ordinal))
                    ??throw new AppException("未找到指定的巴西店铺。",400);
                storeName=store.Name;
                if(previous==null)RecordBatch("Scanning");
                var snapshot=Path.Combine(directory,"subsidy-candidates-"+store.Id+".json");
                var scanWarnings=new List<string>();
                var candidates=new Dictionary<string,SubsidyCandidate>(StringComparer.Ordinal);
                var batchSnapshot=Path.Combine(directory,"subsidy-batch-"+batchId+".json");
                if(previous!=null&&!File.Exists(batchSnapshot))
                {
                    var legacyOwner=Read<BatchEvent>(batchPath).LastOrDefault(e=>e.StoreId==store.Id&&e.State=="Enrolling");
                    if(legacyOwner?.Id!=batchId||!File.Exists(snapshot)||
                        File.GetLastWriteTimeUtc(snapshot)>legacyOwner.At.UtcDateTime)
                        throw new AppException("原批次候选清单已不可用。",409);
                    File.Copy(snapshot,batchSnapshot);
                }
                if(previous!=null||request.Resume)
                {
                    var saved=previous==null?snapshot:batchSnapshot;
                    if(!File.Exists(saved))throw new AppException("没有已保存的补贴候选。",409);
                    foreach(var candidate in ReadCandidates(saved))
                        candidates[candidate.ItemId]=candidate;
                }
                else
                {
                    for(var page=1;;page++)
                    {
                        await Emit(new{phase=$"正在扫描第 {page} 页"});
                        var (products,hasNext,unresolved)=await client.ReadSubsidyPageAsync(store,page,ct);
                        if(unresolved>0)scanWarnings.Add($"第 {page} 页有 {unresolved} 个商品分组未完整展开，已跳过。");
                        foreach(var product in products)
                        foreach(var offer in SubsidyEligibility.Find(product))
                            if(!candidates.TryGetValue(offer.ItemId,out var current)||offer.SubsidyNet>current.SubsidyNet||
                                offer.SubsidyNet==current.SubsidyNet&&offer.SubsidyPrice<current.SubsidyPrice)
                                candidates[offer.ItemId]=offer with{ScanPage=page};
                        SaveCandidates(batchSnapshot,candidates.Values);
                        File.WriteAllText(snapshot,JsonSerializer.Serialize(candidates.Values));
                        if(!hasNext)break;
                    }
                }
                if(previous!=null&&previous.Total!=candidates.Count)
                    throw new AppException("原批次候选数量不一致。",409);
                if(!File.Exists(batchSnapshot))SaveCandidates(batchSnapshot,candidates.Values);
                total=candidates.Count;
                RecordBatch("Enrolling");
                var executor=new SubsidyEnrollmentExecutor(client);
                var entries=Read<JournalEntry>(journal).Where(e=>e.StoreId==store.Id).ToArray();
                var attempted=entries.Where(e=>e.State==Checkpoint).ToLookup(e=>(e.ItemId,e.PromotionId));
                var succeeded=entries.Where(e=>e.BatchId==batchId&&e.State=="报名已核验")
                    .Select(e=>(e.ItemId,e.PromotionId)).ToHashSet();
                var previousRetries=entries.Where(e=>e.BatchId==batchId&&e.State.StartsWith(RetryPending,StringComparison.Ordinal))
                    .GroupBy(e=>(e.ItemId,e.PromotionId)).ToDictionary(g=>g.Key,g=>g.Last());
                var queue=new PriorityQueue<(SubsidyCandidate Offer,int Attempt),DateTimeOffset>();
                foreach(var offer in candidates.Values.OrderBy(c=>c.ScanPage))
                {
                    var key=(offer.ItemId,offer.PromotionId);
                    if(succeeded.Contains(key))continue;
                    if(previousRetries.TryGetValue(key,out var retry)&&retry.Attempt is >=1 and <6)
                        queue.Enqueue((offer,retry.Attempt+1),retry.At+TransientRetry.Delay(retry.Attempt));
                    else queue.Enqueue((offer,1),DateTimeOffset.UtcNow);
                }
                var verifyOnly=attempted.ToDictionary(g=>g.Key,g=>g.Last().Candidate);
                while(queue.TryDequeue(out var next,out var due))
                {
                    var wait=due-DateTimeOffset.UtcNow;
                    if(wait>TimeSpan.Zero)await Task.Delay(wait,ct);
                    var candidate=next.Offer;
                    var key=(candidate.ItemId,candidate.PromotionId);
                    ct.ThrowIfCancellationRequested();
                    Volatile.Write(ref activeCandidate,new ActiveCandidate(batchId,candidate));
                    void Record(string state)
                    {
                        lock(journalLock) Append(journal,new JournalEntry(store.Id,candidate.ItemId,candidate.PromotionId,
                            state,candidate,DateTimeOffset.UtcNow,batchId,next.Attempt));
                    }
                    var input=new PriceInput(store.Id,"MLB","BRL",candidate.Sku,candidate.ItemId,null,candidate.PromotionId,candidate.SubsidyPrice,null,false,false,null);
                    string result;
                    try
                    {
                        if(verifyOnly.TryGetValue(key,out var prior))
                        {
                            var rows=await client.ReadAsync(store,input,ct);
                            candidate=prior;
                            result=rows.Count(p=>SubsidyEnrollmentExecutor.AlreadyEnrolled(p,candidate))==1
                                ?"报名已核验":"待核对：已有提交记录，回读尚未证实报名成功。";
                        }
                        else
                            result=await executor.EnrollAsync(store,input,candidate,_=>{
                                Record(Checkpoint);
                                verifyOnly[key]=candidate;
                            },ct,
                                offer=>candidate=offer,(page,refresh,token)=>client.ReadSubsidyCandidatePageAsync(store,input,page,refresh,token))?"报名已核验":"待核对：未确认活动价格";
                    }
                    catch(Exception e) when(e is AppException or IOException or System.Net.WebSockets.WebSocketException or System.Net.Http.HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        var transient=verifyOnly.ContainsKey(key)&&e.Message.Contains("保存结果未知",StringComparison.Ordinal)
                            ?"提交结果待确认":TransientRetry.FromException(e);
                        var reason=e is AppException?e.Message:transient??"连接或记录失败";
                        result=transient!=null&&next.Attempt<6
                            ?$"{RetryPending}{reason}（第 {next.Attempt} / 6 次尝试）"
                            :$"待核对：{reason}"+(transient!=null?"（已达 6 次尝试）":"");
                        await client.CloseAsync();
                    }
                    if(result=="待核对：未确认活动价格"&&next.Attempt<6)
                        result=RetryPending+"提交结果待确认，将回读平台状态。";
                    if(result.StartsWith(RetryPending,StringComparison.Ordinal))
                        queue.Enqueue((candidate,next.Attempt+1),DateTimeOffset.UtcNow+TransientRetry.Delay(next.Attempt));
                    Record(result);
                    Volatile.Write(ref activeCandidate,null);
                    await Emit(new{detail=new Detail(candidate,result)});
                }
                Volatile.Write(ref activeCandidate,null);
                RecordBatch("Completed",scanWarnings.Count==0?null:string.Join(" ",scanWarnings));
                recorded=false;
                await Emit(new{done=true});
            }
            catch(Exception e) when(!ct.IsCancellationRequested)
            {
                var error=e is AppException?e.Message:"补贴任务异常，已显示的逐条结果保留，请检查日志。";
                if(recorded)RecordBatch("Interrupted",error);
                await Emit(new{error});
            }
            finally
            {
                Volatile.Write(ref activeCandidate,null);
                Volatile.Write(ref activeBatch,null);
                try{await client.CloseAsync();}finally{runner.EndSubsidies();}
            }
        });
    }

    const string RetryPending="待重试：";
    const string Checkpoint="提交前已记录";
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    static string DataDirectory(IConfiguration config)=>config["DataDirectory"]??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricing");
    static void SaveCandidates(string path,IEnumerable<SubsidyCandidate> candidates)
    {
        var staging=path+".tmp";
        File.WriteAllText(staging,JsonSerializer.Serialize(candidates));
        File.Move(staging,path,overwrite:true);
    }
    static SubsidyCandidate[] ReadCandidates(string path)=>File.Exists(path)
        ?JsonSerializer.Deserialize<SubsidyCandidate[]>(File.ReadAllText(path),Json)??[]:[];
    static T[] Read<T>(string path)=>File.Exists(path)?File.ReadLines(path)
        .Where(line=>!string.IsNullOrWhiteSpace(line)).Select(line=>JsonSerializer.Deserialize<T>(line,Json)!).ToArray():[];
    static void Append<T>(string path,T value)=>File.AppendAllText(path,JsonSerializer.Serialize(value,Json)+Environment.NewLine);
    static HistoryDetail ToDetail(JournalEntry entry)=>new(entry.Candidate,entry.State==Checkpoint?
        "待核对：已记录提交步骤，尚无核验结果。":entry.State,entry.At);
    sealed record BatchEvent(string Id,string StoreId,string? StoreName,DateTimeOffset At,string State,int? Total,string? Error);
    sealed record JournalEntry(string StoreId,string ItemId,string PromotionId,string State,SubsidyCandidate Candidate,DateTimeOffset At,string? BatchId,int Attempt=0);
    sealed record HistoryDetail(SubsidyCandidate Candidate,string Result,DateTimeOffset? At);
    sealed record ActiveCandidate(string BatchId,SubsidyCandidate Candidate);
    sealed record BatchHistory(string Id,string StoreId,string StoreName,DateTimeOffset CreatedAt,string Status,int? Finished,int? Total,
        HistoryDetail[] Details,string? Error,SubsidyCandidate? Current=null);
}

