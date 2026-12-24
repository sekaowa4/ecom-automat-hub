using Repricing.Video;
namespace Repricing.Api;
public static class VideoEndpoints
{
    public static void MapVideos(this WebApplication app)
    {
        app.MapGet("/api/video-wecom/robots",(VideoRobotPool pool)=>pool.Status());
        app.MapGet("/api/video-wecom/current",(VideoRobotPool pool)=>pool.Current());
        app.MapPost("/api/video-wecom/robots",(VideoRobotRequest request,VideoRobotPool pool)=>new{id=pool.Add(request.Name??"")});
        app.MapPost("/api/video-wecom/robots/{id:guid}/authorize",(Guid id,VideoRobotPool pool)=>{pool.Authorize(id);return Results.Ok();});
        app.MapPost("/api/video-wecom/robots/{id:guid}/select",(Guid id,VideoRobotPool pool)=>{pool.Select(id);return Results.Ok();});
        app.MapPost("/api/video-wecom/robots/{id:guid}/remove",async (Guid id,VideoRobotPool pool,CancellationToken ct)=>{await pool.RemoveAsync(id,ct);return Results.Ok();});
        app.MapGet("/api/video-wecom/robots/{id:guid}/qr",(Guid id,VideoRobotPool pool,HttpContext context)=>
        {
            context.Response.Headers.CacheControl="no-store";
            return Results.Bytes(pool.ReadQr(id),"image/png");
        });
        app.MapGet("/api/videos",(VideoQueue queue,VideoRobotPool pool)=>new{folder=VideoSource.Folder,maxParallelStores=VideoQueue.MaxParallelStores,batches=queue.History(),robot=pool.Current()});
        app.MapPost("/api/videos",async(StartVideoRequest request,VideoQueue queue,CancellationToken ct)=>await queue.StartAsync(request,ct));
        app.MapPost("/api/videos/start-many",async(StartVideoRequest[] requests,VideoQueue queue,CancellationToken ct)=>await queue.StartManyAsync(requests,ct));
        app.MapPost("/api/videos/{id:guid}/pause",(Guid id,VideoQueue queue)=>{queue.Pause(id);return Results.Ok();});
        app.MapPost("/api/videos/{id:guid}/resume",(Guid id,VideoQueue queue,bool? retryEmpty,string? retrySku)=>queue.Resume(id,retryEmpty==true,retrySku));
    }
    sealed record VideoRobotRequest(string? Name);
}
