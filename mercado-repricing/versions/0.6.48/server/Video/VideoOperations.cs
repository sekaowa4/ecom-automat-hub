using System.Text.Json;
using Repricing.Execution;
namespace Repricing.Video;
public record VideoClip(string Id,string State);
public record VideoPlan(string ItemId,string Url,string[] BeforeIds)
{
    public static bool ValidUrl(string url,string itemId)=>Uri.TryCreate(url,UriKind.Absolute,out var uri)&&uri.Scheme=="https"&&uri.Host is "www.mercadolivre.com.br" or "vendedores.mercadolivre.com.br"&&uri.AbsolutePath=="/video/creator/upload"&&Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("item_id",out var id)&&id==itemId;
}
public interface IVideoOperations:IAsyncDisposable
{
    Task<VideoPlan> PrepareAsync(ZiniaoStore store,string sku,CancellationToken ct);
    Task<VideoClip[]> UploadAsync(VideoPlan plan,string file,Func<Task> checkpoint,CancellationToken ct);
    Task<VideoClip[]> CheckAsync(ZiniaoStore store,VideoPlan plan,CancellationToken ct);
}
public sealed class VideoOperations(IConfiguration configuration):IVideoOperations
{
    readonly NativeZiniao native=new(configuration);
    ReadOnlyCdp.Session? session;
    public async Task<VideoPlan> PrepareAsync(ZiniaoStore store,string sku,CancellationToken ct){session=await native.VideoSessionAsync(store,ct);return await session.PrepareVideoAsync(store,sku,ct);}
    public Task<VideoClip[]> UploadAsync(VideoPlan plan,string file,Func<Task> checkpoint,CancellationToken ct)=>(session??throw new InvalidOperationException()).UploadVideoAsync(plan,file,checkpoint,ct);
    public async Task<VideoClip[]> CheckAsync(ZiniaoStore store,VideoPlan plan,CancellationToken ct){session=await native.VideoSessionAsync(store,ct);return await session.CheckVideoAsync(plan,ct);}
    public async ValueTask DisposeAsync()=>await native.DisposeAsync();
}
