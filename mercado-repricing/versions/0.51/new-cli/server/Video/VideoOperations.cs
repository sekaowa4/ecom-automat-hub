using System.Text.Json;
using Repricing.Execution;
namespace Repricing.Video;
public record VideoClip(string Id,string State)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasDecision=>State?.Trim().ToUpperInvariant() is "EM REVISÃO" or "EM REVISAO" or "PUBLICADO" or "RECUSADO" or "待审核" or "审核中" or "已发布" or "已拒绝" or "被拒绝";
}
public record VideoPlan(string ItemId,string Url,string[] BeforeIds,string? GroupId=null,bool AllVariants=false,string[]? FamilySkus=null,VideoClip[]? ExistingSharedClips=null,string? StoreGroup=null,string[]? FamilyItems=null,string[]? ShopeeSkus=null,VideoClip[]? ExistingClips=null,bool SoldOut=false)
{
    public string GroupKey=>GroupId??ItemId;
    public bool NeedsVariantLookup=>FamilySkus is not {Length:>1}&&GroupId?.StartsWith("family:",StringComparison.Ordinal)!=true&&StoreGroup?.StartsWith("family:",StringComparison.Ordinal)!=true;
    public bool MatchesGroup(VideoPlan other)=>ItemId==other.ItemId||GroupKey==other.GroupKey
        ||StoreGroup!=null && (StoreGroup==other.GroupKey||StoreGroup==other.StoreGroup)
        ||other.StoreGroup!=null && other.StoreGroup==GroupKey
        ||FamilyItems?.Contains(other.ItemId,StringComparer.Ordinal)==true
        ||other.FamilyItems?.Contains(ItemId,StringComparer.Ordinal)==true;
    public static bool ValidUrl(string url,string itemId)=>Uri.TryCreate(url,UriKind.Absolute,out var uri)&&uri.Scheme=="https"&&uri.Host is "www.mercadolivre.com.br" or "vendedores.mercadolivre.com.br"&&uri.AbsolutePath=="/video/creator/upload"&&Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("item_id",out var id)&&id==itemId;
}
internal sealed class MultipleVideoLinks(string[] ids):Exception
{
    public string[] Ids {get;}=ids;
}
public interface IVideoOperations:IAsyncDisposable
{
    Task<string[]> FindShopeeSkusAsync(string sku,CancellationToken ct)=>Task.FromResult(Array.Empty<string>());
    Task<VideoPlan> PrepareLinkAsync(ZiniaoStore store,string sku,string link,CancellationToken ct)=>throw new NotSupportedException();
    Task<VideoPlan> PrepareAsync(ZiniaoStore store,string sku,CancellationToken ct);
    Task<VideoClip[]> UploadAsync(VideoPlan plan,string file,Func<Task> checkpoint,CancellationToken ct);
    Task<VideoClip[]> CheckAsync(ZiniaoStore store,VideoPlan plan,CancellationToken ct);
}
public sealed class VideoOperations(IConfiguration configuration,Repricing.Move.UpSellerMove upSeller):IVideoOperations
{
    readonly NativeZiniao native=new(configuration);
    ReadOnlyCdp.Session? session;
    public Task<string[]> FindShopeeSkusAsync(string sku,CancellationToken ct)=>upSeller.FindShopeeVideoSkus(sku,ct);
    internal static async Task<T> WithFreshTarget<T>(Func<Task<T>> read,Func<Task> release,CancellationToken ct)
    {
        for(int attempt=0;;attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try{return await read();}
            catch(AppException e) when(!ct.IsCancellationRequested&&e.Message.Contains("[TARGET_NOT_FOUND]",StringComparison.OrdinalIgnoreCase))
            {
                await release();
                if(attempt>=2)throw new AppException("紫鸟店铺标签已失效，两次重新绑定仍未成功 [TARGET_NOT_FOUND]。",409);
                await Task.Delay(500*(attempt+1),ct);
            }
        }
    }
    async Task ReleaseTarget(){session=null;await native.CloseAsync();}
    public Task<VideoPlan> PrepareAsync(ZiniaoStore store,string sku,CancellationToken ct)=>
        WithFreshTarget(()=>ReadPlan(store,sku,ct),ReleaseTarget,ct);
    public Task<VideoPlan> PrepareLinkAsync(ZiniaoStore store,string sku,string link,CancellationToken ct)=>
        WithFreshTarget(()=>ReadPlan(store,sku,ct,link),ReleaseTarget,ct);
    async Task<VideoPlan> ReadPlan(ZiniaoStore store,string sku,CancellationToken ct,string? link=null)
    {
        VideoPlan plan;
        var stage="绑定店铺标签";
        try
        {
            session=await native.VideoSessionAsync(store,ct);
            stage="读取商品和视频入口";
            plan=await session.PrepareVideoAsync(store,sku,ct,link);
        }
        catch(AppException e) when(!ct.IsCancellationRequested&&e.Message.Contains("[CDP_ERROR]",StringComparison.OrdinalIgnoreCase))
        {
            await native.CloseAsync();
            session=null;
            var request=System.Text.RegularExpressions.Regex.Match(e.Message,@"zclaw-[a-fA-F0-9]{8,40}").Value;
            throw new AppException($"紫鸟{stage}失败 [CDP_ERROR] {request}，已解除旧标签绑定，未选文件。",503);
        }
        if(plan.BeforeIds.Length>0||!plan.NeedsVariantLookup)return plan;
        using var lookup=CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var matches=(await upSeller.FindVideoFamilies(sku,lookup.Token))
                .Where(f=>f.Members.Any(m=>m.Item==plan.ItemId&&m.Sku.Equals(sku,StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(f=>(f.Shop,f.Id)).ToArray();
            if(matches.Length==1)
            {
                var family=matches[0];
                return plan with{GroupId=$"upseller:{family.Shop}:{family.Id}",
                    FamilySkus=family.Members.Select(m=>m.Sku).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    FamilyItems=family.Members.Select(m=>m.Item).Distinct().ToArray()};
            }
        }
        catch(Exception e) when(!ct.IsCancellationRequested && e is AppException or HttpRequestException or OperationCanceledException or JsonException){}
        if(plan.StoreGroup==null)throw new AppException("无法确认该 SKU 所属的多变种商品分组，未上传。",409);
        return plan;
    }
    public Task<VideoClip[]> UploadAsync(VideoPlan plan,string file,Func<Task> checkpoint,CancellationToken ct)=>(session??throw new InvalidOperationException()).UploadVideoAsync(plan,file,checkpoint,ct);
    public Task<VideoClip[]> CheckAsync(ZiniaoStore store,VideoPlan plan,CancellationToken ct)=>
        WithFreshTarget(async ()=>{session=await native.VideoSessionAsync(store,ct);return await session.CheckVideoAsync(plan,ct);},ReleaseTarget,ct);
    public async ValueTask DisposeAsync()=>await native.DisposeAsync();
}
