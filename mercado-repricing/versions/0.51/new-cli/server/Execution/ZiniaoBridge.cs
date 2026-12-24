using System.Diagnostics;
using System.Text;
using System.Text.Json;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Repricing.Tests")]
namespace Repricing.Execution;

// The new CLI owns the browser connection; page commands are pinned to the returned store and tab.
internal sealed class ZiniaoBridge(IConfiguration configuration)
{
    Task<JsonElement> Call(CancellationToken ct,params string[] args)=>CallInput(null,ct,args);
    async Task<JsonElement> CallInput(string? input,CancellationToken ct,string[] args,bool allowTextSuccess=false)
    {
        var executable=configuration["Ziniao:BridgeExecutable"];
        if(string.IsNullOrEmpty(executable)||!Path.IsPathFullyQualified(executable)||!File.Exists(executable))
            throw new AppException("未找到配置的新版紫鸟 CLI。",409);
        var start=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8};
        if(configuration["Ziniao:BridgeConfigDirectory"] is {Length:>0} directory)start.Environment["ZINIAO_CLI_CONFIG_DIR"]=directory;
        start.RedirectStandardInput=input!=null;
        if(input!=null)start.StandardInputEncoding=new UTF8Encoding(false);
        foreach(var arg in args)start.ArgumentList.Add(arg);
        var output=await NativeZiniao.Run(start,TimeSpan.FromSeconds(75),ct,input,true,allowTextSuccess);
        var offset=output.IndexOf('{');
        if(offset<0&&allowTextSuccess)return JsonSerializer.SerializeToElement(new{});
        if(offset<0)throw new AppException("新版紫鸟未返回结构化结果。",409);
        using var doc=JsonDocument.Parse(output[offset..]);
        var result=doc.RootElement;
        if(result.TryGetProperty("error",out var failure)&&failure.ValueKind==JsonValueKind.Object&&
            failure.TryGetProperty("message",out var detail)&&detail.ToString().Contains("[TARGET_NOT_FOUND]",StringComparison.OrdinalIgnoreCase))
            throw new AppException("紫鸟未找到指定标签 [TARGET_NOT_FOUND]",409);
        if(!result.TryGetProperty("ok",out var ok)||ok.ValueKind!=JsonValueKind.True)
            throw new AppException("新版紫鸟页面命令未完成（"+(result.TryGetProperty("error",out var error)&&error.TryGetProperty("type",out var kind)?kind.GetString():"unknown")+"）；先回读，不重复提交。",409);
        return result.GetProperty("data").Clone();
    }

    public async Task<ZiniaoStore[]> StoresAsync(CancellationToken ct)
    {
        var data=await Call(ct,"store","list","--all");
        return data.GetProperty("items").EnumerateArray().Select(row=>new ZiniaoStore(
            row.GetProperty("storeId").GetString()!,row.GetProperty("storeName").GetString()!,
            row.GetProperty("platformName").GetString()??"")).ToArray();
    }

    internal static bool IsReadConnectionFailure(AppException e)=>e.Message.Contains("Browser operation timed out",StringComparison.OrdinalIgnoreCase)||
        e.Message.Contains("等待紫鸟浏览器 Bridge 返回超时",StringComparison.Ordinal)||
        e.Message.Contains("BRIDGE_REQUEST_TIMEOUT",StringComparison.Ordinal)||
        e.Message.StartsWith("紫鸟页面连接中断，尚未确认出现验证页",StringComparison.Ordinal);
    internal Task<JsonElement> CloseStoreAsync(ZiniaoStore store,CancellationToken ct)=>
        CallInput(null,ct,["store","close","--id",store.Id],allowTextSuccess:true);

    static readonly SemaphoreSlim bindingGate=new(1,1);
    public async Task<ReadOnlyCdp.Session> OpenAsync(ZiniaoStore store,CancellationToken ct)
    {
        await bindingGate.WaitAsync(ct);
        try{return await BindAsync(store,ct);}
        finally{bindingGate.Release();}
    }
    async Task<ReadOnlyCdp.Session> BindAsync(ZiniaoStore store,CancellationToken ct)
    {
        JsonElement binding,opened;
        try
        {
            opened=await Call(ct,"store","open","--id",store.Id);
            binding=await Evaluate(store.Id,null,"location.href",ct);
        }
        catch(AppException e) when(!ct.IsCancellationRequested&&(e.Message.Contains("[CDP_ERROR]",StringComparison.OrdinalIgnoreCase)||e.Message.Contains("Browser operation timed out",StringComparison.OrdinalIgnoreCase)||e.Message.Contains("等待紫鸟浏览器 Bridge 返回超时",StringComparison.Ordinal)||e.Message.Contains("BRIDGE_REQUEST_TIMEOUT",StringComparison.Ordinal)))
        {
            // The initial read has not submitted anything. Rebuild a stale browser binding once.
            await CallInput(null,ct,["store","close","--id",store.Id],allowTextSuccess:true);
            opened=await Call(ct,"store","open","--id",store.Id);
            binding=await Evaluate(store.Id,null,"location.href",ct);
        }
        var target=binding.GetProperty("targetId").GetString();
        if(string.IsNullOrWhiteSpace(target))throw new AppException("未能绑定新版紫鸟店铺标签。",409);
        var folder=DownloadFolder(opened);
        return ReadOnlyCdp.OpenBridge(target,(method,args,token)=>Send(store.Id,target,method,JsonSerializer.SerializeToElement(args),token,folder),RemoveStagedVideos);
    }

    async Task<JsonElement> Evaluate(string store,string? target,string expression,CancellationToken ct)
    {
        var args=new List<string>{"page","exec","--store-id",store,"--stdin","--timeout","15000"};
        if(target!=null)args.AddRange(["--target-id",target]);
        var result=await CallInput(expression,ct,args.ToArray());
        if(result.GetProperty("storeId").GetString()!=store||!result.GetProperty("ok").GetBoolean())throw new AppException("新版紫鸟未确认店铺绑定。",409);
        var page=result.GetProperty("data");
        if(target!=null&&page.GetProperty("targetId").GetString()!=target)throw new AppException("新版紫鸟页面已变化，未继续提交。",409);
        if(page.TryGetProperty("exceptionDetails",out var error)&&error.ValueKind!=JsonValueKind.Null)
            throw new AppException("新版紫鸟页面操作未确认，保存结果须回读。",409);
        return page;
    }

    internal static bool SameDestination(string expected,string? actual)
    {
        if(expected==actual)return true;
        if(!Uri.TryCreate(expected,UriKind.Absolute,out var a)||!Uri.TryCreate(actual,UriKind.Absolute,out var b)
            ||!a.IsDefaultPort||!b.IsDefaultPort||b.UserInfo.Length!=0)return false;
        var left=Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(a.Query);
        var right=Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(b.Query);
        var id=left.GetValueOrDefault("item_id").ToString();
        return System.Text.RegularExpressions.Regex.IsMatch(id,@"^MLB[0-9]+$")
            &&Repricing.Video.VideoPlan.ValidUrl(expected,id)&&Repricing.Video.VideoPlan.ValidUrl(actual!,id)
            &&left.GetValueOrDefault("user_product_id").ToString()==right.GetValueOrDefault("user_product_id").ToString();
    }
    internal static object VideoSelection(string url,string itemId,string file)
    {
        if(!Repricing.Video.VideoPlan.ValidUrl(url,itemId)||!Path.IsPathFullyQualified(file)||!File.Exists(file)||new FileInfo(file).Length==0)
            throw new AppException("视频上传前商品地址或本地文件无效。",409);
        return new{url,file};
    }

    internal static string[] VideoArguments(string store,string tab,string file)=>
        ["page","upload","--store-id",store,"--target-id",tab,"--selector",".upload-creator-view input[type=file]","--purpose","file","--file",file,"--timeout","45000"];

    readonly List<string> stagedVideos=[];
    void RemoveStagedVideos()
    {
        foreach(var path in stagedVideos)
            try{File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}
        stagedVideos.Clear();
    }

    internal static string? DownloadFolder(JsonElement response)
    {
        if(response.ValueKind!=JsonValueKind.Object)return null;
        if(response.TryGetProperty("downloadFolderPath",out var folder)&&folder.ValueKind==JsonValueKind.String)return folder.GetString();
        return response.TryGetProperty("data",out var nested)?DownloadFolder(nested):null;
    }

    internal static void RequireAttachment(JsonElement response)
    {
        while(response.ValueKind==JsonValueKind.Object)
        {
            if(response.TryGetProperty("confirmationRequired",out var confirm)&&confirm.ValueKind==JsonValueKind.True)
                throw new AppException("紫鸟要求确认外部文件路径，未选中文件。",409);
            if(response.TryGetProperty("attached",out var attached)&&attached.ValueKind==JsonValueKind.True&&
                response.TryGetProperty("stage",out var stage)&&stage.GetString() is "input_attached" or "input_consumed")return;
            if(!response.TryGetProperty("data",out var nested))break;
            response=nested;
        }
        throw new AppException("紫鸟未确认文件交付，保留记录仅回查。",409);
    }

    async Task<JsonElement> Send(string store,string tab,string method,JsonElement args,CancellationToken ct,string? folder)
    {
        async Task<JsonElement> Frame()
        {
            var page=await Evaluate(store,tab,"({url:location.href,loaderId:String(performance.timeOrigin)})",ct);
            return page.GetProperty("result");
        }
        switch(method)
        {
            case "Video.selectFile":
            {
                var expected=args.GetProperty("url").GetString()!;
                var check=await Evaluate(store,tab,"({url:location.href,ready:document.querySelectorAll('.upload-creator-view input[type=file]').length===1 && document.querySelector('#CHECKBOX_SHOW_VIDEO_IN_ALL_VARIANTS')?.checked===true})",ct);
                var state=check.GetProperty("result");
                if(!SameDestination(expected,state.GetProperty("url").GetString())||!state.GetProperty("ready").GetBoolean())
                    throw new AppException("视频商品或变种范围已变化，未选择文件。",409);
                if(string.IsNullOrWhiteSpace(folder)||!Path.IsPathFullyQualified(folder)||!Directory.Exists(folder)||folder.StartsWith(@"\"))
                    throw new AppException("未获取当前紫鸟店铺的本地下载目录，未选文件。",409);
                var file=args.GetProperty("file").GetString()!;
                var staged=Path.Combine(folder,"meli-"+Guid.NewGuid().ToString("N")+Path.GetExtension(file));
                File.Copy(file,staged,false);
                stagedVideos.Add(staged);
                var delivery=await CallInput(null,ct,VideoArguments(store,tab,staged));
                RequireAttachment(delivery);
                return delivery;
            }
            case "Page.getFrameTree":
                return JsonSerializer.SerializeToElement(new{frameTree=new{frame=await Frame()}});
            case "Runtime.evaluate":
                var expression=args.GetProperty("expression").GetString()!;
                var result=await Evaluate(store,tab,"(async()=>{const value=await ("+expression+");return {value,frame:{url:location.href,loaderId:String(performance.timeOrigin)}}})()",ct);
                var bundle=result.GetProperty("result");
                return JsonSerializer.SerializeToElement(new{result=new{value=bundle.TryGetProperty("value",out var value)?value:default(JsonElement?)},workbenchFrame=bundle.GetProperty("frame")});
            case "Page.reload":
            case "Page.navigate":
                var url=method=="Page.reload"?(await Frame()).GetProperty("url").GetString()!:args.GetProperty("url").GetString()!;
                if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme!="https"||
                    uri.Host is not ("vendedores.mercadolivre.com.br" or "www.mercadolivre.com.br"))
                    throw new AppException("新版紫鸟仅允许导航至已确认的美客多站点。",422);
                // Some CLI versions acknowledge a visit on stderr only. Verify the bound tab itself.
                try
                {
                    await CallInput(null,ct,["page","visit","--store-id",store,"--target-id",tab,
                        "--url",url,"--wait-until","domcontentloaded","--timeout","20000"],allowTextSuccess:true);
                }
                catch(AppException)when(!ct.IsCancellationRequested)
                {
                    if(uri.AbsolutePath!="/video/creator/upload"){
                        var recovered=await Frame();
                        if(!SameDestination(url,recovered.GetProperty("url").GetString()))throw;
                        return JsonSerializer.SerializeToElement(new{loaderId=recovered.GetProperty("loaderId").GetString()});
                    }
                }
                var video=uri.AbsolutePath=="/video/creator/upload";
                var until=DateTimeOffset.UtcNow.AddSeconds(video?20:0);
                var frame=await Frame();
                if(!SameDestination(url,frame.GetProperty("url").GetString()))
                {
                    do
                    {
                        await Task.Delay(700,ct);
                        frame=await Frame();
                        if(SameDestination(url,frame.GetProperty("url").GetString()))break;
                    }while(DateTimeOffset.UtcNow<until);
                    if(!SameDestination(url,frame.GetProperty("url").GetString()))
                        throw new AppException(video?"视频页跳转超时或商品 ID 不一致，未继续操作。":"紫鸟页面导航失败，当前标签未到达请求地址。",409);
                }
                return JsonSerializer.SerializeToElement(new{loaderId=frame.GetProperty("loaderId").GetString()});
            case "Input.dispatchMouseEvent":
                if(args.GetProperty("type").GetString()!="mouseReleased")return JsonSerializer.SerializeToElement(new{});
                var x=args.GetProperty("x").GetRawText();
                var y=args.GetProperty("y").GetRawText();
                var count=args.GetProperty("clickCount").GetInt32();
                var click=await Evaluate(store,tab,$$"""
                    (()=>{const e=document.elementFromPoint({{x}},{{y}});if(!(e instanceof HTMLElement)||e.closest(':disabled,[aria-disabled="true"],[inert]'))return false;
                    if({{count}}===2)e.dispatchEvent(new MouseEvent('dblclick',{bubbles:true,clientX:{{x}},clientY:{{y}},detail:2}));
                    else if({{count}}===1)e.click();else return false;return true;})()
                    """,ct);
                if(click.GetProperty("result").ValueKind!=JsonValueKind.True)throw new AppException("批量编辑控件不可见。",422);
                return JsonSerializer.SerializeToElement(new{});
            case "Input.insertText":
                var input=await Evaluate(store,tab,$$"""
                    (()=>{const e=document.activeElement;
                    if(!(e instanceof HTMLInputElement)||e.disabled||e.readOnly||!e.closest('.sc-bulk-cell__number-unit'))return false;
                    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set.call(e,{{args.GetProperty("text").GetRawText()}});
                    e.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertText'}));return true;})()
                    """,ct);
                if(input.GetProperty("result").ValueKind!=JsonValueKind.True)throw new AppException("批量原价输入框失去焦点。",422);
                return JsonSerializer.SerializeToElement(new{});
            case "Input.dispatchKeyEvent":
                if(args.GetProperty("type").GetString()=="rawKeyDown")
                    await Evaluate(store,tab,"(() => {const e=document.activeElement;if(e instanceof HTMLInputElement&&e.closest('.sc-bulk-cell__number-unit')){e.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));e.dispatchEvent(new KeyboardEvent('keyup',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));}return true})()",ct);
                return JsonSerializer.SerializeToElement(new{});
            case "Page.bringToFront":
                return JsonSerializer.SerializeToElement(new{});
            default:
                throw new AppException("新版紫鸟当前无法安全执行此页面控件操作；未继续提交。",422);
        }
    }
}
