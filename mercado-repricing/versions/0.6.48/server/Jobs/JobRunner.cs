using Repricing.Execution;
using Repricing.Storage;
namespace Repricing.Jobs;
public class JobRunner(JobStore store,IPriceExecutor executor,ZiniaoReadOnlyExecutor reader,ZiniaoPriceCutExecutor cutter,IZiniaoReader ziniao,ILogger<JobRunner> logger,IConfiguration? configuration=null) : BackgroundService
{
    readonly object executionGate=new();
    readonly HashSet<Guid> stopping=[];
    bool subsidyRunning;
    bool videoRunning;
    public bool VideoRunning {get{lock(executionGate)return videoRunning;}}
    public bool TryBeginVideo(){lock(executionGate){if(videoRunning||moveRunning>0||subsidyRunning||!idleCleanup.IsCompleted||stopping.Count>0||store.ActiveId()!=null||inFlight.Count>0||sessions.Count>0)return false;videoRunning=true;return true;}}
    public void EndVideo(){lock(executionGate)videoRunning=false;}
    Task idleCleanup=Task.CompletedTask;
    public bool SubsidyRunning { get { lock(executionGate)return subsidyRunning; } }
    int moveRunning;
    public bool MoveRunning {get{lock(executionGate)return moveRunning>0;}}
    public bool TryBeginMove(){lock(executionGate){if(videoRunning||moveRunning>0)return false;moveRunning++;return true;}}
    public void EndMove(){lock(executionGate)moveRunning=0;}
    public bool TryBeginSubsidies(){lock(executionGate){if(videoRunning||subsidyRunning||!idleCleanup.IsCompleted||stopping.Count>0||store.ActiveId()!=null||inFlight.Count>0||sessions.Count>0)return false;subsidyRunning=true;return true;}}
    public void EndSubsidies(){lock(executionGate)subsidyRunning=false;}
    sealed record Work(CancellationTokenSource Cancellation,TaskCompletionSource Finished);
    readonly Dictionary<Guid,Work> inFlight=[];
    readonly Dictionary<Guid,NativeZiniao> sessions=[];
    public async Task<bool> ForceStopAsync(Guid id)
    {
        Task finished;
        lock(executionGate)
        {
            var status=store.Get(id).Summary.Status;
            if(status is not JobStatus.Running and not JobStatus.Pausing and not JobStatus.Paused and not JobStatus.AwaitingVerification and not JobStatus.Verifying||!stopping.Add(id))return false;
            store.RequestPause(id);
            finished=inFlight.TryGetValue(id,out var work)?work.Finished.Task:Task.CompletedTask;
            work?.Cancellation.Cancel();
        }
        try{await finished;store.ForceStop(id);return true;}
        finally{lock(executionGate)stopping.Remove(id);}
    }
    public Task<bool> StartAsync(Guid id,CancellationToken ct){lock(executionGate)return Task.FromResult(!videoRunning&&!subsidyRunning&&stopping.Count==0&&idleCleanup.IsCompleted&&inFlight.Keys.All(store.ActiveIds().Contains)&&store.TryStart(id));}
    public void StartStoreBatches(JobDetail[] jobs)
    {
        lock(executionGate)
        {
            if(videoRunning||subsidyRunning||stopping.Count!=0||!idleCleanup.IsCompleted||inFlight.Count!=0||store.ActiveId()!=null)
                throw new AppException("请先等待当前批次完成或暂停，再启动双店并行。",409);
            if(jobs.Any(job=>store.Get(job.Summary.Id).Summary.Status!=JobStatus.Ready))
                throw new AppException("该检查结果已创建任务，请到任务记录查看。",409);
            if(jobs.Length!=2||!store.TryStartStoreBatches(jobs[0].Summary.Id,jobs[1].Summary.Id))throw new AppException("未能启动双店批次，请查看任务记录。",409);
        }
    }
    public bool RetryReviews(Guid id){lock(executionGate)return !videoRunning&&!subsidyRunning&&inFlight.Count==0&&idleCleanup.IsCompleted&&(store.RetryWeekendReviews(id)||store.RetryPriceCutReviews(id));}
    public bool ContinueVerification(Guid id,Guid requestId){lock(executionGate)return !videoRunning&&!subsidyRunning&&store.ContinueAfterVerification(id,requestId);}
    public bool Pause(Guid id)=>store.RequestPause(id);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        store.RecoverInterrupted();
        try
        {
            while(!stoppingToken.IsCancellationRequested)
            {
                try
                {
                lock(executionGate)
                {
                    var active=store.ActiveIds();
                    foreach(var id in sessions.Keys.Where(id=>!active.Contains(id)&&!inFlight.ContainsKey(id)).ToArray())
                    {
                        var session=sessions[id];
                        sessions.Remove(id);
                        idleCleanup=Task.WhenAll(idleCleanup,session.CloseAsync());
                    }
                    foreach(var id in active)
                    {
                        if(stopping.Contains(id)||inFlight.ContainsKey(id)||!idleCleanup.IsCompleted)continue;
                        var row=store.ClaimNext(id);
                        if(row==null)continue;
                        var work=new Work(CancellationTokenSource.CreateLinkedTokenSource(stoppingToken),new(TaskCreationOptions.RunContinuationsAsynchronously));
                        inFlight.Add(id,work);
                        IZiniaoReader client=ziniao;
                        var rowCutter=cutter;
                        if(configuration!=null&&ziniao is NativeZiniao&&store.Get(id).Summary.Mode==ExecutionMode.PriceCut)
                        {
                            if(!sessions.TryGetValue(id,out var native))sessions.Add(id,native=new NativeZiniao(configuration));
                            client=native;
                            rowCutter=new ZiniaoPriceCutExecutor(native);
                        }
                        _=Task.Run(()=>ExecuteRowAsync(id,row,work,client,rowCutter,stoppingToken));
                    }
                    if(active.Length==0&&inFlight.Count==0&&!subsidyRunning&&idleCleanup.IsCompleted)
                        idleCleanup=ziniao.CloseAsync();
                }
                }
                catch(Exception error){logger.LogError(error,"任务服务异常");}
                await Task.Delay(150,stoppingToken);
            }
        }
        catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){}
        finally
        {
            Task[] pending;
            lock(executionGate)pending=inFlight.Values.Select(work=>work.Finished.Task).Append(idleCleanup).ToArray();
            await Task.WhenAll(pending);
            foreach(var session in sessions.Values)await session.CloseAsync();
            await ziniao.CloseAsync();
        }
    }

    async Task ExecuteRowAsync(Guid id,JobRow row,Work work,IZiniaoReader client,ZiniaoPriceCutExecutor cutter,CancellationToken stoppingToken)
    {
                    try{client.SetExecutionReporter(metric=>store.AddEvent(id,$"{row.Source.Input?.Sku} · 耗时 · {metric.Stage} · {metric.ElapsedMs}ms · CDP {metric.Commands}次 · 整页跳转 {metric.Navigations}次"));client.SetVerificationReporter(update=>store.RecordVerification(id,row.Id,update));var job=store.Get(id);var summary=job.Summary;var mode=summary.Mode;var result=mode==ExecutionMode.WeekendEnrollment?await new WeekendEnrollmentExecutor((IZiniaoPriceCutClient)client).ExecuteAsync(row.Source.Input!,summary.Weekend??throw new AppException("周末任务缺少已冻结日期。",409),plan=>store.SavePriceCutPlan(id,row.Id,plan),work.Cancellation.Token,row.PriceCut,job.Rows.Where(r=>r.Source.Input!=null).Select(r=>r.Source.Input!).ToArray()):mode==ExecutionMode.PriceCut?await cutter.ExecuteAsync(summary.SubsidyExits?row.Source.Input! with{AllowExit=true}:row.Source.Input!,plan=>store.SavePriceCutPlan(id,row.Id,plan),work.Cancellation.Token,row.PriceCut,summary.MixedPrices,summary.BasePrices,job.Rows.Where(r=>r.Source.Input!=null).Select(r=>r.Source.Input!).ToArray(),incomePriority:summary.IncomePriority):await (mode==ExecutionMode.Simulation?executor:(IPriceExecutor)reader).ExecuteAsync(row.Source.Input!,work.Cancellation.Token);if(result.SplitInputs is {} inputs)store.SplitPriceCutRow(id,row.Id,inputs);else store.UpdateRow(id,row.Id,result);}
                    catch(OperationCanceledException)when(work.Cancellation.IsCancellationRequested&&!stoppingToken.IsCancellationRequested){}
                    catch(VerificationRequiredException e){store.WaitForVerification(id,row.Id,e.Message);}
                    catch(AppException e){logger.LogWarning(e,"任务校验未通过，SKU {Sku}",row.Source.Input?.Sku);store.UpdateRow(id,row.Id,new(RowStatus.NeedsReview,"执行校验",e.Message,"guard-review",RetryReason:TransientRetry.FromException(e)));}
                    catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){}
                    catch(Exception e){logger.LogError(e,"执行失败");var cut=store.Get(id).Summary.Mode is ExecutionMode.PriceCut or ExecutionMode.WeekendEnrollment;store.UpdateRow(id,row.Id,new(RowStatus.Failed,"执行失败","执行器异常，请查看程序日志。","failed",PauseBatch:!cut,Retryable:cut,RetryReason:TransientRetry.FromException(e)));}
        finally
        {
            client.SetExecutionReporter(null);
            client.SetVerificationReporter(null);
            try{if(work.Cancellation.IsCancellationRequested)await client.CloseAsync();}
            finally{lock(executionGate){inFlight.Remove(id);work.Cancellation.Dispose();work.Finished.TrySetResult();}}
        }
    }
}
