using System.Diagnostics;
using System.Text.Json;
namespace Repricing.Video;

public sealed class VideoRobotPool(IConfiguration configuration,ILogger<VideoRobotPool> logger)
{
    sealed record Robot(Guid Id,string Name,DateTimeOffset? QuotaUntil=null);
    public record RobotStatus(Guid Id,string Name,string Status,bool QrReady,DateTimeOffset? QuotaUntil,string? AuthError);
    readonly string root=Path.Combine(configuration["DataDirectory"]??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricingNew"),"video-wecom");
    readonly object gate=new();
    readonly SemaphoreSlim requests=new(1,1);
    readonly HashSet<Guid> expired=[];
    readonly HashSet<Guid> authorizing=[];
    string? currentRequestRobot;
    string? currentRequestAction;
    readonly Dictionary<Guid,string> failed=[];
    long revision;
    public long Revision=>Interlocked.Read(ref revision);
    List<Robot>? robots;

    List<Robot> Load()
    {
        if(robots!=null)return robots;
        var file=Path.Combine(root,"robots.json");
        return robots=File.Exists(file)?JsonSerializer.Deserialize<List<Robot>>(File.ReadAllText(file))??[]:[];
    }

    void Save()
    {
        Directory.CreateDirectory(root);
        var file=Path.Combine(root,"robots.json");
        File.WriteAllText(file+".saving",JsonSerializer.Serialize(Load()));
        File.Move(file+".saving",file,true);
    }

    string Profile(Guid id)=>Path.Combine(root,"profiles",id.ToString("N"));
    string Qr(Guid id)=>Path.Combine(root,"qr",id.ToString("N")+".png");
    bool IsAuthorized(Guid id)=>File.Exists(Path.Combine(Profile(id),"credentials.enc"))&&File.Exists(Path.Combine(Profile(id),".encryption_key"));
    public bool HasAuthorization {get{lock(gate)return Load().Any(robot=>IsAuthorized(robot.Id));}}
    public object Current()
    {
        lock(gate)
        {
            var configured=Load().Any(robot=>IsAuthorized(robot.Id));
            var next=Load().FirstOrDefault(robot=>IsAuthorized(robot.Id)&&!expired.Contains(robot.Id)&&!authorizing.Contains(robot.Id)&&
                (robot.QuotaUntil==null||robot.QuotaUntil<=DateTimeOffset.UtcNow));
            return new{active=currentRequestRobot,action=currentRequestAction,next=configured?next?.Name:"本机默认企微 CLI"};
        }
    }

    async Task<JsonElement> RunRequest(string name,string[] args,bool download,CancellationToken ct,Action<ProcessStartInfo>? configure=null)
    {
        lock(gate){currentRequestRobot=name;currentRequestAction=download?"下载":"搜索";}
        try{return await VideoSource.Call(args,ct,configure);}
        finally{lock(gate){currentRequestRobot=null;currentRequestAction=null;}}
    }

    public RobotStatus[] Status()
    {
        lock(gate)return Load().Select(robot=>new RobotStatus(robot.Id,robot.Name,
            authorizing.Contains(robot.Id)?"Authorizing":failed.ContainsKey(robot.Id)?"Failed":!IsAuthorized(robot.Id)?"Unauthorized":
            robot.QuotaUntil>DateTimeOffset.UtcNow?"Quota":"Ready",
            authorizing.Contains(robot.Id)&&File.Exists(Qr(robot.Id)),robot.QuotaUntil,failed.GetValueOrDefault(robot.Id))).ToArray();
    }

    public Guid Add(string name)
    {
        name=name.Trim();
        if(name.Length is <1 or >40)throw new AppException("请输入 1 至 40 字的机器人名称。");
        lock(gate)
        {
            if(Load().Any(robot=>robot.Name.Equals(name,StringComparison.OrdinalIgnoreCase)))throw new AppException("机器人名称已存在。",409);
            var robot=new Robot(Guid.NewGuid(),name);
            Load().Add(robot);Save();
            return robot.Id;
        }
    }

    public void Select(Guid id)
    {
        lock(gate)
        {
            var index=Load().FindIndex(robot=>robot.Id==id);
            if(index<0)throw new AppException("找不到企微机器人。",404);
            var robot=Load()[index];
            if(!IsAuthorized(id)||expired.Contains(id)||authorizing.Contains(id)||robot.QuotaUntil>DateTimeOffset.UtcNow)
                throw new AppException("该机器人当前不可用。",409);
            Load().RemoveAt(index);
            Load().Insert(0,robot);
            Save();
            Interlocked.Increment(ref revision);
        }
    }

    public async Task RemoveAsync(Guid id,CancellationToken ct)
    {
        await requests.WaitAsync(ct);
        try
        {
            lock(gate)
            {
                if(authorizing.Contains(id))throw new AppException("请等待扫码授权结束后再移除。",409);
                var index=Load().FindIndex(robot=>robot.Id==id);
                if(index<0)throw new AppException("找不到企微机器人。",404);
                Load().RemoveAt(index);
                Save();
                expired.Remove(id);
                failed.Remove(id);
                Interlocked.Increment(ref revision);
            }
        }
        finally{requests.Release();}
    }

    public void Authorize(Guid id)
    {
        lock(gate)
        {
            if(!Load().Any(robot=>robot.Id==id))throw new AppException("找不到企微机器人。",404);
            if(!authorizing.Add(id))return;
            failed.Remove(id);
        }
        _=AuthorizeAsync(id);
    }

    public byte[] ReadQr(Guid id)
    {
        lock(gate)
        {
            if(!authorizing.Contains(id)||!File.Exists(Qr(id)))throw new AppException("二维码尚未生成或已经失效。",404);
            return File.ReadAllBytes(Qr(id));
        }
    }

    async Task AuthorizeAsync(Guid id)
    {
        var qr=Qr(id);
        var authorized=false;
        var failure="授权未完成，请重新生成二维码。";
        try
        {
            Directory.CreateDirectory(Profile(id));
            Directory.CreateDirectory(Path.GetDirectoryName(qr)!);
            File.Delete(qr);
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var command=VideoSource.Command(["auth","init","--noninteractive","--no-browser","--output-qrcode",qr]);
            command.WorkingDirectory=root;
            Configure(command,id);
            var result=await RunAuthAsync(command,timeout.Token);
            if(result.ExitCode!=0)failure=AuthorizationError(result.Output,result.Error);
            if(result.ExitCode==0)
            {
                var check=VideoSource.Command(["auth","show","--status"]);
                check.WorkingDirectory=root;
                Configure(check,id);
                var status=await RunAuthAsync(check,timeout.Token);
                authorized=status.ExitCode==0&&status.Output.Trim()=="authorized"&&IsAuthorized(id);
            }
        }
        catch(Exception e){logger.LogWarning("企微视频机器人授权未完成：{Type}",e.GetType().Name);}
        finally
        {
            lock(gate)
            {
                authorizing.Remove(id);
                if(authorized){expired.Remove(id);Interlocked.Increment(ref revision);}
                else failed[id]=failure;
                try{File.Delete(qr);}catch(IOException){}
            }
        }
    }

    static string AuthorizationError(params string[] outputs)
    {
        foreach(var output in outputs)
        {
            try
            {
                using var doc=JsonDocument.Parse(output);
                if(doc.RootElement.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.Object&&
                    error.TryGetProperty("code",out var value)&&int.TryParse(value.ToString(),out var code))
                    return code==893006?"企微 CLI 拒绝了二维码输出路径（893006）。":$"企微 CLI 授权失败（{code}），请重新扫码。";
            }
            catch(JsonException){}
        }
        return "企微 CLI 未完成授权，请重新扫码。";
    }

    static async Task<(int ExitCode,string Output,string Error)> RunAuthAsync(ProcessStartInfo start,CancellationToken ct)
    {
        using var process=Process.Start(start)??throw new InvalidOperationException();
        try
        {
            var output=process.StandardOutput.ReadToEndAsync(ct);
            var error=process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode,await output,await error);
        }
        finally{if(!process.HasExited)process.Kill(entireProcessTree:true);}
    }

    void Configure(ProcessStartInfo start,Guid id)
    {
        start.Environment["WECOM_CLI_CONFIG_DIR"]=Profile(id);
        start.Environment.Remove("WECOM_CLI_ACCESS_TOKEN");
    }

    internal async Task<JsonElement> RequestAsync(string[] args,bool download,CancellationToken ct)
    {
        await requests.WaitAsync(ct);
        try
        {
            Robot[] candidates;bool configured;
            lock(gate)
            {
                configured=Load().Any(robot=>IsAuthorized(robot.Id));
                candidates=Load().Where(r=>!authorizing.Contains(r.Id)&&!expired.Contains(r.Id)&&IsAuthorized(r.Id))
                    .OrderBy(r=>r.QuotaUntil>DateTimeOffset.UtcNow).ToArray();
            }
            if(!configured)return await RunRequest("本机默认企微 CLI",args,download,ct);
            if(candidates.Length==0)throw new AppException("请在连接设置扫码授权至少一个企微机器人。",409);
            AppException? lastFailure=null;
            foreach(var robot in candidates)
            {
                if(download&&robot.QuotaUntil>DateTimeOffset.UtcNow)continue;
                try{return await RunRequest(robot.Name,args,download,ct,start=>Configure(start,robot.Id));}
                catch(VideoExpiredException e)
                {
                    lock(gate){expired.Add(robot.Id);failed[robot.Id]=e.Message;}
                    lastFailure=e;
                    logger.LogWarning("视频机器人 {Name} 授权过期，切换下一位。",robot.Name);
                }
                catch(AppException e) when(!download&&!ct.IsCancellationRequested&&e.Message.StartsWith("微盘读取失败"))
                {
                    lastFailure=e;
                }
                catch(VideoDownloadQuotaException) when(download)
                {
                    lock(gate)
                    {
                        var index=Load().FindIndex(r=>r.Id==robot.Id);
                        var china=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8));
                        Load()[index]=robot with{QuotaUntil=new DateTimeOffset(china.Date.AddDays(1),china.Offset)};
                        Save();
                        logger.LogInformation("企微视频机器人 {Name} 的下载额度已用完，继续检查备用机器人。",robot.Name);
                    }
                }
            }
            if(lastFailure!=null)throw lastFailure;
            throw new VideoDownloadQuotaException();
        }
        finally{requests.Release();}
    }
}
