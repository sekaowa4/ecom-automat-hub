using Repricing.Import;
using Repricing.Jobs;
using Repricing.Storage;
namespace Repricing.Api;
public static class JobEndpoints
{
    public static void MapJobs(this WebApplication app)
    {
        app.MapGet("/api/jobs/active",(JobStore store)=>store.ListActive());
        app.MapGet("/api/jobs",(JobStore store)=>store.List());
        app.MapPost("/api/jobs/{id:guid}/retry-reviews",(Guid id,JobRunner runner)=>{if(!runner.RetryReviews(id))throw new AppException("当前批次没有可安全恢复的待核对行，或另一批任务正在执行。",409);return Results.Ok();});
        app.MapGet("/api/verification",(JobStore store)=>Results.Json(store.CurrentVerification()));
        app.MapPost("/api/jobs/{id:guid}/verification/continue",(Guid id,ContinueVerificationRequest request,JobRunner runner)=>{if(!runner.ContinueVerification(id,request.RequestId))throw new AppException("验证请求已变化或其他任务正在运行，请刷新后再继续。",409);return Results.Ok();});
        app.MapGet("/api/jobs/{id:guid}",(Guid id,JobStore store)=>store.Get(id));
        app.MapPost("/api/jobs",(CreateJobRequest request,ImportSessionStore sessions,JobStore store)=>{if(request.Mode is not ExecutionMode.Simulation and not ExecutionMode.ReadOnly and not ExecutionMode.PriceCut and not ExecutionMode.WeekendEnrollment)throw new AppException("仅支持模拟、只读核对和实际调价。",409);if(request.Mode is ExecutionMode.PriceCut or ExecutionMode.WeekendEnrollment&&!request.ConfirmPriceCuts)throw new AppException("请先确认本批店铺范围、各紫鸟配置登录的卖家与真实调价操作。",409);if(request.Mode==ExecutionMode.WeekendEnrollment&&request.ExpectedWeekendStart is {} expected&&expected!=Repricing.Execution.WeekendActivity.Current(DateTimeOffset.UtcNow).Start)throw new AppException("本周末日期已变化，请刷新并重新确认报名日期。",409);return store.Create(sessions.GetValidation(request.ValidationId),request.Mode,request.ConfirmMixedPrices,request.ConfirmBasePrices,request.ConfirmSubsidyExits,incomePriority:request.Mode==ExecutionMode.PriceCut,batchId:request.BatchId);});
        app.MapPost("/api/jobs/parallel-stores",async (CreateJobRequest request,ImportSessionStore sessions,JobStore store,JobRunner runner,Repricing.Execution.IZiniaoReader ziniao,CancellationToken ct)=>{
            if(request.Mode!=ExecutionMode.PriceCut||!request.ConfirmPriceCuts)throw new AppException("请先确认本批真实调价范围。",409);
            var snapshot=sessions.GetValidation(request.ValidationId);
            if(store.ActiveId()!=null)throw new AppException("请先等待当前调价任务结束或暂停。",409);
            var stores=await ziniao.StoresAsync(ct);
            var resolved=snapshot.Rows.Select(row=>{
                if(row.Input is not {} input)return row;
                var matches=stores.Where(store=>store.Id==input.Store||store.Name==input.Store).ToArray();
                if(matches.Length!=1||input.Site!="MLB"||!matches[0].Platform.Contains("MercadoLibre",StringComparison.OrdinalIgnoreCase))
                    throw new AppException("无法唯一确认表内紫鸟店铺，请检查店铺名称与站点。",409);
                return row with{Input=input with{Store=matches[0].Id,StoreName=matches[0].Name}};
            }).ToArray();
            var jobs=store.CreatePriceCutStoreBatches(snapshot with{Rows=resolved},request.ConfirmMixedPrices,request.ConfirmBasePrices,request.ConfirmSubsidyExits);
            runner.StartStoreBatches(jobs);
            return jobs.Select(job=>store.Get(job.Summary.Id)).ToArray();
        });
        app.MapPost("/api/jobs/{id:guid}/start",async (Guid id,JobRunner runner,CancellationToken ct)=>{if(!await runner.StartAsync(id,ct))throw new AppException("任务状态不允许启动，或另一批次正在运行。",409);return Results.Ok();});
        app.MapPost("/api/jobs/{id:guid}/pause",(Guid id,JobRunner runner)=>{if(!runner.Pause(id))throw new AppException("当前任务不在运行中。",409);return Results.Ok();});
        app.MapPost("/api/jobs/{id:guid}/stop",async(Guid id,JobRunner runner)=>{if(!await runner.ForceStopAsync(id))throw new AppException("任务已结束或正在停止，请刷新。",409);return Results.Ok();});
        app.MapGet("/api/jobs/{id:guid}/events",(Guid id,long? after,JobStore store)=>store.Events(id,after??0));
        app.MapGet("/api/jobs/{id:guid}/source",(Guid id,JobStore store)=>Results.File(store.SourceFile(id),"application/octet-stream",store.Get(id).Summary.FileName));
        app.MapGet("/api/jobs/{id:guid}/log",(Guid id,JobStore store)=>Results.File(store.ExportLog(id),"text/plain; charset=utf-8",$"完整执行日志-{id.ToString()[..8]}.txt"));
        app.MapGet("/api/jobs/{id:guid}/export",(Guid id,JobStore store)=>Results.File(CsvExport.Export(store.Get(id)),"text/csv; charset=utf-8",$"价格核对结果-{id.ToString()[..8]}.csv"));
        app.MapPost("/api/jobs/{id:guid}/rows/{rowId:guid}/rejoin-readback",async(Guid id,Guid rowId,JobStore store,JobRunner runner,Repricing.Execution.NativeZiniao client,CancellationToken ct)=>{
            if(!runner.TryBeginSubsidies())throw new AppException("请先暂停正在运行的任务。",409);
            try
            {
                var job=store.Get(id);
                var row=job.Rows.SingleOrDefault(r=>r.Id==rowId);
                if(job.Summary.Mode!=ExecutionMode.PriceCut||job.Summary.Status is not (JobStatus.Paused or JobStatus.Completed)||
                    row?.PriceCut is not {Rejoin:true,Stage:"join" or "campaign-join"} plan||row.Status is not (RowStatus.NeedsReview or RowStatus.RetryPending))
                    throw new AppException("该行没有可只读核对的重报提交记录。",409);
                var result=await client.VerifyRejoinPriceAsync(plan,ct)??throw new AppException("UpSeller 回读服务不可用。",409);
                store.UpdateRow(id,rowId,result);
                return result;
            }
            finally{runner.EndSubsidies();}
        });
        app.MapPost("/api/shutdown",(JobStore store,JobRunner runner,IHostApplicationLifetime lifetime)=>{if(runner.SubsidyRunning||runner.MoveRunning||store.ActiveId()!=null)throw new AppException("仍有任务执行中，请先暂停任务再退出。",409);_=Task.Run(async()=>{await Task.Delay(350);lifetime.StopApplication();});return Results.Ok();});
    }
}
