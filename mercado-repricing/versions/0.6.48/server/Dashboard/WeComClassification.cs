using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

namespace Repricing.Dashboard;

public static class WeComClassification
{
    public sealed record Snapshot(Dictionary<string,string> Categories, Dictionary<string,string> Strategies);

    public static async Task<Snapshot> ReadAsync(string document, string sheet, CancellationToken ct)
    {
        try{return await ReadOnceAsync(document,sheet,ct);}
        catch(IOException e) when(e is not FileNotFoundException && !ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1),ct);
            return await ReadOnceAsync(document,sheet,ct);
        }
    }

    static async Task<Snapshot> ReadOnceAsync(string document, string sheet, CancellationToken ct) => new(ParseCategories(await ReadCsvAsync(document,sheet,ct)),
            ParseStrategies(await ReadCsvAsync(document,"x3nhyf",ct)));

    internal static async Task<string> ReadCsvAsync(string document,string sheet,CancellationToken ct)
    {
        var root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"npm","node_modules","@wecom","cli","node_modules","@wecom","cli-win32-x64","bin");
        var executable=Path.Combine(root,"wecom-cli.exe");
        if(!File.Exists(executable))throw new FileNotFoundException("本机未安装企微 CLI。");
        var start=new ProcessStartInfo(executable){WorkingDirectory=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8};
        var configDirectory=Environment.GetEnvironmentVariable("WECOM_CLI_CONFIG_DIR");
        if(string.IsNullOrWhiteSpace(configDirectory))
        {
            configDirectory=Path.Combine(start.WorkingDirectory,".config","wecom");
            for(var parent=new DirectoryInfo(AppContext.BaseDirectory);parent!=null;parent=parent.Parent)
            {
                var candidate=Path.Combine(parent.FullName,".config","wecom",".config","wecom");
                if(!File.Exists(Path.Combine(candidate,"credentials.enc")))continue;
                configDirectory=candidate;
                start.WorkingDirectory=parent.FullName;
                break;
            }
        }
        start.Environment["WECOM_CLI_CONFIG_DIR"]=Path.GetFullPath(configDirectory,start.WorkingDirectory);
        foreach(var arg in new[]{"sheet","ranges","get","--json",JsonSerializer.Serialize(new{docid=document,sheet_id=sheet,mode="csv"})})start.ArgumentList.Add(arg);
        using var process=Process.Start(start)??throw new IOException("无法启动企微 CLI。");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var output=process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors=process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            var payload=await output;
            if(string.IsNullOrWhiteSpace(payload))throw new IOException("企微 CLI 未返回读取结果。");
            using var response=JsonDocument.Parse(payload);
            var data=response.RootElement;
            if(data.TryGetProperty("error",out var failure)&&failure.ValueKind==JsonValueKind.Object&&failure.TryGetProperty("code",out var failureCode))
                throw new IOException($"企微 CLI 返回错误 {failureCode}。");
            if(data.TryGetProperty("errcode",out var code)&&code.ToString()!="0")
            {
                if(code.ToString()=="853004")throw new InvalidDataException("企微令牌已过期，请重新授权本机 CLI。");
                if(code.TryGetInt32(out var errorCode))throw new IOException($"企微接口返回错误 {errorCode}，请检查表格访问权限。");
                throw new InvalidDataException("企微返回的错误状态无法识别。");
            }
            if(process.ExitCode!=0)throw new IOException("企微 CLI 执行失败。");
            if(data.TryGetProperty("truncated_tip",out var tip)&&tip.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(tip.GetString()))throw new InvalidDataException("企微返回的表格不完整。");
            if(data.TryGetProperty("content",out var content)&&content.ValueKind==JsonValueKind.String)return content.GetString()!;
            if(data.TryGetProperty("file_path",out var path)&&path.GetString() is { } csv&&Path.IsPathFullyQualified(csv)&&Path.GetExtension(csv).Equals(".csv",StringComparison.OrdinalIgnoreCase))return await File.ReadAllTextAsync(csv,timeout.Token);
            throw new InvalidDataException("企微返回的表格数据无法识别。");
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){throw new IOException("读取企微表格超时。");}
        finally{if(!process.HasExited)process.Kill(entireProcessTree:true);}
    }

    static Dictionary<string,string> ParseCategories(string csv) =>
        ReadColumn(csv,1,6,"产品定义",["A","KA","B","P"]);

    public static Dictionary<string,string> ParseStrategies(string csv) =>
        ReadColumn(csv,2,0,"销售性质",["强制起量","清仓"]);

    static Dictionary<string,string> ReadColumn(string csv,int skuIndex,int valueIndex,string heading,string[] labels)
    {
        using var reader=new TextFieldParser(new StringReader(csv.TrimStart('\uFEFF'))){HasFieldsEnclosedInQuotes=true};
        reader.SetDelimiters(",");
        var values=new Dictionary<string,string>();
        var foundHeader=false;
        while(!reader.EndOfData)
        {
            var row=reader.ReadFields()??[];
            var sku=row.ElementAtOrDefault(skuIndex)?.Trim().ToUpperInvariant();
            var value=row.ElementAtOrDefault(valueIndex)?.Trim().ToUpperInvariant();
            if(!foundHeader)
            {
                foundHeader=sku=="SKU"&&value==heading;
                continue;
            }
            if(string.IsNullOrEmpty(sku)||value==null||!labels.Contains(value))continue;
            if(values.TryGetValue(sku,out var previous)&&previous!=value)
                throw new InvalidDataException($"企微表中 SKU {sku} 的{heading}有冲突。");
            values[sku]=value;
        }
        if(!foundHeader)throw new InvalidDataException($"企微表缺少 SKU 或{heading}列。");
        return values;
    }
}
