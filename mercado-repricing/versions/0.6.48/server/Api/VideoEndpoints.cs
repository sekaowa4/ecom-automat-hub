using Repricing.Video;
namespace Repricing.Api;
public static class VideoEndpoints
{
    public static void MapVideos(this WebApplication app)
    {
        app.MapGet("/api/videos",(VideoQueue queue)=>new{folder=VideoSource.Folder,batches=queue.History()});
        app.MapPost("/api/videos",async(StartVideoRequest request,VideoQueue queue,CancellationToken ct)=>await queue.StartAsync(request,ct));
        app.MapPost("/api/videos/{id:guid}/pause",(Guid id,VideoQueue queue)=>{queue.Pause(id);return Results.Ok();});
        app.MapPost("/api/videos/{id:guid}/resume",(Guid id,VideoQueue queue)=>queue.Resume(id));
    }
}
