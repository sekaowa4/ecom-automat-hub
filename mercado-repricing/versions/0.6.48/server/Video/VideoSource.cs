using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Repricing.Video;

public record VideoAsset(string Id,string Name,string Path,long Size);
public interface IVideoSource
{
    Task<VideoAsset> FindAsync(string sku,CancellationToken ct);
    Task<string> DownloadAsync(VideoAsset asset,CancellationToken ct);
}
public sealed class VideoSource:IVideoSource
{
    public const string Folder="A06 店铺刊登/产品视频/视频 已完成/Meli1-4(十三批之后）";
    public static string[] ParseSkus(string text)
    {
        if(string.IsNullOrWhiteSpace(text)||text.Length>40000)throw new AppException("请粘贴 SKU，每行一个，最多 500 个。");
        var skus=Regex.Split(text.Trim(),@"[\s,，;；]+").Where(s=>s.Length>0).Distinct(StringComparer.Ordinal).ToArray();
        if(skus.Length is 0 or >500||skus.Any(s=>!Regex.IsMatch(s,@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,119}$")))throw new AppException("SKU 只能包含字母、数字、点、横线和下划线，最多 500 个。");
        return skus;
    }
    public static VideoAsset Match(string sku,IEnumerable<VideoAsset> files)
    {
        var matches=files.Where(f=>f.Path.Replace('\\','/').Contains("/"+Folder+"/",StringComparison.Ordinal)
            &&Path.GetFileNameWithoutExtension(f.Name)==sku&&new[]{".mp4",".mpeg",".avi",".mov"}.Contains(Path.GetExtension(f.Name).ToLowerInvariant())).DistinctBy(f=>f.Id).ToArray();
        if(matches.Length!=1)throw new AppException(matches.Length==0?"指定微盘目录中未找到同名 SKU 视频。":"指定目录存在多个同名 SKU 视频，请核对素材。",409);
        if(matches[0].Size is <=0 or >500*1024*1024)throw new AppException("视频为空或超过本模块 500 MB 上限。",409);
        return matches[0];
    }
    public async Task<VideoAsset> FindAsync(string sku,CancellationToken ct)
    {
        var matches=new List<VideoAsset>();string? cursor=null;
        for(var page=0;page<20;page++)
        {
            var result=await Call(["disk","files","search","--json",JsonSerializer.Serialize(new{keywords=new[]{sku},limit=100,cursor})],ct);
            foreach(var f in result.GetProperty("files").EnumerateArray())
                if(f.GetProperty("type").GetString()=="file")matches.Add(new(f.GetProperty("id").GetString()!,f.GetProperty("file_name").GetString()!,f.GetProperty("path").GetString()??"",f.TryGetProperty("file_size",out var size)?size.GetInt64():0));
            if(!result.TryGetProperty("has_more",out var more)||!more.GetBoolean())return Match(sku,matches);
            var next=result.GetProperty("next_cursor").GetString();
            if(string.IsNullOrEmpty(next)||next==cursor)break;
            cursor=next;
        }
        throw new AppException("微盘搜索结果未完整返回，无法确认视频唯一性。",409);
    }
    public async Task<string> DownloadAsync(VideoAsset asset,CancellationToken ct)
    {
        var result=await Call(["disk","files","download","--json",JsonSerializer.Serialize(new{file_id=asset.Id})],ct);
        var path=result.GetProperty("file_path").GetString();
        if(string.IsNullOrEmpty(path)||!Path.IsPathFullyQualified(path)||!File.Exists(path))throw new AppException("微盘未返回可用的本地视频。",409);
        var file=new FileInfo(path);
        if(file.Length!=asset.Size)throw new AppException("下载视频大小与微盘记录不一致，未上传。",409);
        return path;
    }
    static async Task<JsonElement> Call(string[] args,CancellationToken ct)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var start=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        foreach(var arg in new[]{"-NoProfile","-NonInteractive","-Command","[Console]::OutputEncoding=[System.Text.Encoding]::UTF8; $videoArgs=ConvertFrom-Json $env:REPRICING_VIDEO_ARGS; & wecom-cli @videoArgs"})start.ArgumentList.Add(arg);
        start.Environment["REPRICING_VIDEO_ARGS"]=JsonSerializer.Serialize(args);
        using var process=new Process{StartInfo=start};
        try
        {
            process.Start();var output=process.StandardOutput.ReadToEndAsync(timeout.Token);var error=process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);await error;
            var text=await output;
            if(text.Length>8_000_000)throw new AppException("微盘返回结果过大，未继续操作。",409);
            JsonElement result;
            try{using var doc=JsonDocument.Parse(text);result=doc.RootElement.Clone();}catch(JsonException){throw new AppException("微盘命令未返回有效结果，请检查 wecom-cli 安装与授权。",409);}
            if(process.ExitCode!=0||result.TryGetProperty("error",out _)||result.TryGetProperty("errcode",out var code)&&code.GetInt32()!=0)throw new AppException("微盘读取失败，请检查网络和企业微信授权后重试；未提交视频。",409);
            return result;
        }
        catch(System.ComponentModel.Win32Exception){throw new AppException("无法启动企业微信命令，请安装并授权 wecom-cli。",409);}
        finally{try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}}
    }
}
