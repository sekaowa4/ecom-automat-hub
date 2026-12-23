using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Repricing.Video;

public record VideoAsset(string Id,string Name,string Path,long Size);
internal sealed class VideoExpiredException():AppException("企微机器人授权已过期（850003），请在连接设置重新授权。",409);
internal sealed class VideoDownloadQuotaException():AppException("下载额度已用完",429);
public interface IVideoSource
{
    bool HasRobotPool=>false;
    long RobotRevision=>0;
    Task<VideoAsset> FindAsync(string sku,CancellationToken ct,int? shopNumber=null);
    Task<string> DownloadAsync(VideoAsset asset,CancellationToken ct);
}
public sealed class VideoSource(VideoRobotPool? robots=null):IVideoSource
{
    public bool HasRobotPool=>robots?.HasAuthorization==true;
    public long RobotRevision=>robots?.Revision??0;
    public const string Folder="A06 店铺刊登/产品视频/视频 已完成/Meli1-4(十三批之后）";
    public static string[] ParseSkus(string text)
    {
        if(string.IsNullOrWhiteSpace(text)||text.Length>40000)throw new AppException("请粘贴 SKU，每行一个，最多 500 个。");
        var skus=Regex.Split(text.Trim(),@"[\s,，;；]+").Where(s=>s.Length>0).Distinct(StringComparer.Ordinal).ToArray();
        if(skus.Length is 0 or >500||skus.Any(s=>!Regex.IsMatch(s,@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,119}$")))throw new AppException("SKU 只能包含字母、数字、点、横线和下划线，最多 500 个。");
        var joined=skus.FirstOrDefault(s=>Regex.IsMatch(s,@"^NW[0-9]{6}.+NW[0-9]{6}",RegexOptions.IgnoreCase));
        if(joined!=null)throw new AppException($"疑似多个 SKU 粘在一起：{joined}，请每行粘贴一个 SKU。");
        return skus;
    }
    internal static int? ShopNumber(string name)
    {
        var match=Regex.Match(name,@"店铺\s*([0-9]+)(?![0-9])");
        return match.Success&&int.TryParse(match.Groups[1].Value,out var number)?number:null;
    }
    internal static bool InFolder(VideoAsset asset,int? shopNumber)
    {
        var path="/"+asset.Path.Replace('\\','/').TrimStart('/');
        if(shopNumber==null)
            return path.Replace('（','(').Replace('）',')').Contains("/"+Folder.Replace('）',')')+"/",StringComparison.OrdinalIgnoreCase);
        var completed=Folder[..Folder.LastIndexOf('/')];
        return Regex.IsMatch(path,Regex.Escape("/"+completed+"/")+@"(?:Meli|Meil)\s*店铺\s*"+shopNumber+"/",RegexOptions.IgnoreCase);
    }
    public static VideoAsset Match(string sku,IEnumerable<VideoAsset> files,int? shopNumber=null)
    {
        var fileSku=@"(?<![A-Za-z0-9_.-])"+Regex.Escape(sku)+@"(?:-店[0-9]+)?(?![A-Za-z0-9_.-])";
        var matches=files.Where(f=>InFolder(f,shopNumber)
            &&Regex.IsMatch(Path.GetFileNameWithoutExtension(f.Name),fileSku,RegexOptions.CultureInvariant)
            &&new[]{".mp4",".mpeg",".avi",".mov"}.Contains(Path.GetExtension(f.Name).ToLowerInvariant())).DistinctBy(f=>f.Id).ToArray();
        if(matches.Length==0)throw new AppException(MissingMaterial,409);
        if(matches.Length!=1)throw new AppException("指定目录存在多个同名 SKU 视频，请核对素材。",409);
        if(matches[0].Size is <=0 or >500*1024*1024)throw new AppException("视频为空或超过本模块 500 MB 上限。",409);
        return matches[0];
    }
    internal const string MissingMaterial="指定微盘目录中未找到同名 SKU 视频。";
    public async Task<VideoAsset> FindAsync(string sku,CancellationToken ct,int? shopNumber=null)
    {
        var matches=new List<VideoAsset>();string? cursor=null;
        for(var page=0;page<20;page++)
        {
            var result=await Request(["disk","files","search","--json",JsonSerializer.Serialize(new{keywords=new[]{sku},limit=100,cursor})],false,ct);
            var next=ReadPage(result,matches);
            if(next==null)return Match(sku,matches,shopNumber);
            if(string.IsNullOrEmpty(next)||next==cursor)break;
            cursor=next;
        }
        throw new AppException("微盘搜索结果未完整返回，无法确认视频唯一性。",409);
    }
    public static string? ReadPage(JsonElement result,List<VideoAsset> matches)
    {
        static AppException Invalid()=>new("微盘搜索返回字段不完整，无法确认视频唯一性。",409);
        static string Required(JsonElement obj,string key)=>
            obj.ValueKind==JsonValueKind.Object&&obj.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String&&
            !string.IsNullOrWhiteSpace(v.GetString())?v.GetString()!:throw Invalid();
        if(result.ValueKind!=JsonValueKind.Object||result.TryGetProperty("error",out _))throw Invalid();
        var more=result.TryGetProperty("has_more",out var flag)?flag.ValueKind:JsonValueKind.False;
        if(more is not (JsonValueKind.True or JsonValueKind.False))throw Invalid();
        if(!result.TryGetProperty("files",out var files)||files.ValueKind==JsonValueKind.Null)
        {
            // WeCom may omit files on the last zero-count page.
            if(more==JsonValueKind.False&&result.TryGetProperty("files_count",out var count)&&
                count.ValueKind==JsonValueKind.Number&&count.TryGetInt32(out var n)&&n==0)return null;
            throw Invalid();
        }
        if(files.ValueKind!=JsonValueKind.Array)throw Invalid();
        foreach(var f in files.EnumerateArray())
            if(Required(f,"type")=="file")matches.Add(new(Required(f,"id"),Required(f,"file_name"),Required(f,"path"),
                f.TryGetProperty("file_size",out var size)&&size.ValueKind==JsonValueKind.Number&&size.TryGetInt64(out var bytes)?bytes:0));
        return more==JsonValueKind.True?Required(result,"next_cursor"):null;
    }
    public async Task<string> DownloadAsync(VideoAsset asset,CancellationToken ct)
    {
        var result=await Request(["disk","files","download","--json",JsonSerializer.Serialize(new{file_id=asset.Id})],true,ct);
        var path=result.GetProperty("file_path").GetString();
        if(string.IsNullOrEmpty(path)||!Path.IsPathFullyQualified(path)||!File.Exists(path))throw new AppException("微盘未返回可用的本地视频。",409);
        var file=new FileInfo(path);
        if(file.Length!=asset.Size)throw new AppException("下载视频大小与微盘记录不一致，未上传。",409);
        return path;
    }
    Task<JsonElement> Request(string[] args,bool download,CancellationToken ct)=>robots==null?Call(args,ct):robots.RequestAsync(args,download,ct);
    internal static async Task<JsonElement> Call(string[] args,CancellationToken ct,Action<ProcessStartInfo>? configure=null)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var start=Command(args);
        configure?.Invoke(start);
        using var process=new Process{StartInfo=start};
        try
        {
            process.Start();var output=process.StandardOutput.ReadToEndAsync(timeout.Token);var error=process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);await error;
            var text=await output;
            if(text.Length>8_000_000)throw new AppException("微盘返回结果过大，未继续操作。",409);
            JsonElement result;
            try{using var doc=JsonDocument.Parse(text);result=doc.RootElement.Clone();}catch(JsonException){throw new AppException("微盘命令未返回有效结果，请检查 wecom-cli 安装与授权。",409);}
            if(result.ValueKind==JsonValueKind.Object&&
                (result.TryGetProperty("errcode",out var ec)&&ec.ToString()=="850003"||
                result.TryGetProperty("error",out var err)&&err.ValueKind==JsonValueKind.Object&&err.TryGetProperty("code",out var nested)&&nested.ToString()=="850003"))
                throw new VideoExpiredException();
            if(args is ["disk","files","download",..]&&
                (result.TryGetProperty("error",out var downloadError)&&downloadError.ValueKind==JsonValueKind.Object&&downloadError.TryGetProperty("code",out var downloadCode)&&downloadCode.ToString()=="640459"||
                 result.TryGetProperty("errcode",out var legacyCode)&&legacyCode.ToString()=="640459"))
                throw new VideoDownloadQuotaException();
            if(process.ExitCode!=0||result.TryGetProperty("error",out _)||result.TryGetProperty("errcode",out var code)&&code.GetInt32()!=0)throw new AppException("微盘读取失败，请检查网络和企业微信授权后重试；未提交视频。",409);
            return result;
        }
        catch(System.ComponentModel.Win32Exception){throw new AppException("无法启动企业微信命令，请安装并授权 wecom-cli。",409);}
        finally{try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}}
    }
    public static ProcessStartInfo Command(string[] args,string? searchPath=null,string? appData=null)
    {
        var directories=(searchPath??Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator,StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(appData??Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"npm"));
        var relative=new[]{"wecom-cli.exe",Path.Combine("node_modules","@wecom","cli-win32-x64","bin","wecom-cli.exe"),Path.Combine("node_modules","@wecom","cli","node_modules","@wecom","cli-win32-x64","bin","wecom-cli.exe")};
        var executable=directories.Select(d=>d.Trim().Trim('"')).Where(Path.IsPathFullyQualified).SelectMany(d=>relative.Select(r=>Path.Combine(d,r))).FirstOrDefault(File.Exists)
            ??throw new AppException("未找到 wecom-cli 原生程序，请安装企业微信 CLI 后重启工作台。",409);
        // Invoke the official binary directly: PowerShell policies and native JSON quoting do not apply.
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        foreach(var arg in args)start.ArgumentList.Add(arg);
        return start;
    }
}
