using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json;
namespace Repricing.Dashboard;

public sealed class UpSellerDashboard(IConfiguration config,HttpClient? client=null,Func<CancellationToken,Task<LocalWorkbook.ProfitMargins>>? profitReader=null,IDataProtectionProvider? protection=null):IDisposable
{
    readonly HttpClient http=client??new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromSeconds(50)};
    readonly SemaphoreSlim gate=new(1,1);
    readonly SemaphoreSlim skuGate=new(1,1);
    readonly SemaphoreSlim stockGate=new(1,1);
    readonly Dictionary<string,DashboardData> cache=[];
    sealed record OnlineSkuPrice(decimal Price,bool Discounted,string Id);
    sealed record StockSnapshot(string ProfitCsv,WeComClassification.Snapshot Classification,DateTimeOffset UpdatedAt);
    StockSnapshot? stockSnapshot;
    string StockFile=>Path.Combine(Path.GetDirectoryName(SettingsFile)!,"dashboard-stock-snapshot-meli-strategies.json");

    async Task<StockSnapshot> LoadStockAsync(bool update,CancellationToken ct)
    {
        await stockGate.WaitAsync(ct);
        try{return await LoadStockCoreAsync(update,ct);}
        finally{stockGate.Release();}
    }

    async Task<StockSnapshot> LoadStockCoreAsync(bool update,CancellationToken ct)
    {
        if(!update)
        {
            if(stockSnapshot!=null)return stockSnapshot;
            if(File.Exists(StockFile))
                return stockSnapshot=JsonSerializer.Deserialize<StockSnapshot>(await File.ReadAllTextAsync(StockFile,ct))
                    ??throw new InvalidDataException("企微快照无法读取。");
        }

        var relayFile=Path.Combine(AppDirectory,"dashboard-wecom-relay.json");
        StockSnapshot snapshot;
        if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WECOM_CLI_CONFIG_DIR"))&&File.Exists(relayFile))
            snapshot=await ReadStockRelayAsync(relayFile,ct);
        else
        {
            var csv=await OnlineProfit.ReadCsvAsync(ct);
            var classification=await WeComClassification.ReadAsync("e3_AXUArwajAJUCNOZGwaTxURo6ry0CO","BB08J2",ct);
            snapshot=new StockSnapshot(csv,classification,DateTimeOffset.Now);
        }
        _=OnlineProfit.Parse(snapshot.ProfitCsv);
        Directory.CreateDirectory(Path.GetDirectoryName(StockFile)!);
        var temp=StockFile+".tmp";
        try
        {
            await File.WriteAllTextAsync(temp,JsonSerializer.Serialize(snapshot),ct);
            File.Move(temp,StockFile,true);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
        return stockSnapshot=snapshot;
    }

    sealed record StockRelay(Uri Url,string Token,string CertificateSha256);

    async Task<StockSnapshot> ReadStockRelayAsync(string file,CancellationToken ct)
    {
        var relay=JsonSerializer.Deserialize<StockRelay>(await File.ReadAllTextAsync(file,ct))
            ??throw new InvalidDataException("企微共享设置无法读取。");
        if(relay.Url.Scheme!="https")throw new InvalidDataException("企微共享地址必须使用 HTTPS。");
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false,
            ServerCertificateCustomValidationCallback=(_,certificate,_,_)=>certificate!=null&&
                Convert.ToHexString(SHA256.HashData(certificate.RawData)).Equals(relay.CertificateSha256,StringComparison.OrdinalIgnoreCase)};
        using var client=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(90),MaxResponseContentBufferSize=16*1024*1024};
        using var request=new HttpRequestMessage(HttpMethod.Post,relay.Url);
        request.Headers.Authorization=new("Bearer",relay.Token);
        try
        {
            using var response=await client.SendAsync(request,ct);
            response.EnsureSuccessStatusCode();
            var snapshot=JsonSerializer.Deserialize<StockSnapshot>(await response.Content.ReadAsStringAsync(ct));
            if(snapshot is null||snapshot.UpdatedAt==default||snapshot.Classification?.Categories is null||snapshot.Classification.Strategies is null)
                throw new InvalidDataException("企微共享快照内容不完整。");
            return snapshot;
        }
        catch(Exception e) when(e is HttpRequestException||e is OperationCanceledException&&!ct.IsCancellationRequested)
        {throw new AppException("无法通过办公室内网更新企微数据，仍可使用已有快照。",502);}
    }

    static bool IsStockError(Exception e)=>e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or System.ComponentModel.Win32Exception or Microsoft.VisualBasic.FileIO.MalformedLineException;

    public async Task<DateTimeOffset?> ReadStockUpdatedAtAsync(CancellationToken ct)
    {
        if(!File.Exists(StockFile))return null;
        try
        {
            await using var file=new FileStream(StockFile,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            using var snapshot=await JsonDocument.ParseAsync(file,cancellationToken:ct);
            return snapshot.RootElement.TryGetProperty("UpdatedAt",out var time)&&time.TryGetDateTimeOffset(out var updatedAt)?updatedAt:null;
        }
        catch(Exception e) when(IsStockError(e)){return null;}
    }

    public async Task<DateTimeOffset> UpdateStockAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try{var snapshot=await LoadStockAsync(true,ct);cache.Clear();return snapshot.UpdatedAt;}
        catch(Exception e) when(IsStockError(e)){throw new AppException("企微在线表更新失败，原有快照仍可使用（如已保存）。请检查企微授权和表格权限。",502);}
        finally{gate.Release();}
    }
    string SettingsFile=>Path.Combine(config["DataDirectory"]??Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"MercadoRepricingNew"),"dashboard-source.json");
    string AppDirectory=>config["Dashboard:AppDirectory"]??AppContext.BaseDirectory;
    public string DirectoryPath
    {
        get
        {
            if(File.Exists(SettingsFile))
            {
                try{var saved=JsonSerializer.Deserialize<SourceSettings>(File.ReadAllText(SettingsFile))?.Directory;if(!string.IsNullOrWhiteSpace(saved)&&File.Exists(Path.Combine(saved,"config.json")))return saved;}
                catch(Exception e)when(e is JsonException or IOException or UnauthorizedAccessException){/* An obsolete or damaged local setting must not hide a usable colleague bundle. */}
            }
            if(!string.IsNullOrWhiteSpace(config["Dashboard:DailyDirectory"]))return config["Dashboard:DailyDirectory"]!;
            var bundled=Path.Combine(AppDirectory,"每日消息推送");
            return File.Exists(Path.Combine(bundled,"config.json"))?bundled:Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"每日消息推送");
        }
    }
    public record SourceSettings(string Directory);
    public void SetDirectory(string path)
    {
        if(!Path.IsPathFullyQualified(path)||path.StartsWith(@"\\"))throw new AppException("请选择本机每日推送配置文件夹。",400);
        if(!File.Exists(Path.Combine(path,"config.json")))throw new AppException("该文件夹未找到每日推送 config.json。",400);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);File.WriteAllText(SettingsFile,JsonSerializer.Serialize(new SourceSettings(Path.GetFullPath(path))));
        // Cache keys include the source directory; changing sources cannot reuse another source's data.
    }
    JsonDocument LocalConfig(string? directory=null)=>File.Exists(Path.Combine(directory??DirectoryPath,"config.json"))?JsonDocument.Parse(File.ReadAllText(Path.Combine(directory??DirectoryPath,"config.json")).TrimStart('\uFEFF')):throw new AppException("尚未连接 UpSeller 数据源，请在连接设置中指定每日推送配置文件夹。",409);
    static string Text(JsonElement e,params string[] names){foreach(var name in names)if(e.TryGetProperty(name,out var v)&&v.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined&&v.ToString()!="")return v.ToString();return "";}
    static string SafeApiMessage(JsonElement response,string credential)
    {
        var message=Text(response,"msg","message","errorMsg");
        if(credential!="")message=message.Replace("us_u="+credential,"[登录凭据已隐藏]",StringComparison.OrdinalIgnoreCase).Replace(credential,"[登录凭据已隐藏]",StringComparison.Ordinal);
        message=string.Concat(message.Where(c=>!char.IsControl(c)).ToArray()).Trim();return message.Length>180?message[..180]+"…":message;
    }
    static decimal Number(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&decimal.TryParse(v.ToString(),NumberStyles.Float,CultureInfo.InvariantCulture,out var n)?n:throw new AppException("UpSeller 统计字段不完整："+name,409);
    DashboardTargets Targets=>new(AppDirectory,Path.GetDirectoryName(SettingsFile));
    public DashboardShop SaveTarget(MonthlyGoal input)
    {
        var shop=Shops(DirectoryPath).SingleOrDefault(s=>s.Id==input.Shop)??throw new AppException("店铺不存在，请重新选择。",400);
        return Targets.Save(shop,input);
    }
    public DashboardShop[] Shops(DateOnly? reportDate=null)=>Shops(DirectoryPath).Select(s=>Targets.Apply(s,reportDate??Today().AddDays(-1))).ToArray();
    DashboardShop[] Shops(string directory)
    {
        using var local=LocalConfig(directory);return ParseShops(local.RootElement);
    }
    static DashboardShop[] ParseShops(JsonElement settings)=>settings.GetProperty("shops").EnumerateObject().Where(p=>p.Name.StartsWith("Meli",StringComparison.OrdinalIgnoreCase)).Select(p=>new DashboardShop(p.Name,Text(p.Value,"upseller_name"),Number(p.Value,"target_cny"))).Where(s=>s.Name!="").ToArray();
    static string Key(string s)=>string.Concat(s.Where(c=>!char.IsWhiteSpace(c))).ToUpperInvariant();
    static DateOnly Today()=>DateOnly.FromDateTime(DateTime.UtcNow.AddHours(8)); // Match the existing daily-push reporting calendar (Asia/Shanghai).
    public async Task<object> ReadSkuChangesAsync(string id,DateOnly reportDate,int days,CancellationToken ct,bool summary=false)
    {
        if(days is <1 or >31)throw new AppException("对比周期须为 1–31 天。",400);
        await skuGate.WaitAsync(ct);
        try
        {
            var directory=DirectoryPath;
            using var local=LocalConfig(directory);
            var shop=ParseShops(local.RootElement).SingleOrDefault(s=>s.Id==id)??throw new AppException("所选店铺未配置 UpSeller 统计映射。",400);
            var end=DashboardPeriod.For(Today(),reportDate).ReportDate;
            var start=end.AddDays(1-days);
            var previousEnd=start.AddDays(-1);
            var previousStart=start.AddDays(-days);
            var credential=await ReadCredential(directory,ct);
            var shopId=Text(await Aggregate(end,end,shop,null,credential,ct),"shopId");
            if(!long.TryParse(shopId,out _))throw new AppException("未能确认 UpSeller 店铺 ID。",409);
            var current=await Variants(start,end,shop,shopId,credential,ct);
            var previousItems=new Dictionary<string,string>();
            var previous=await Variants(previousStart,previousEnd,shop,shopId,credential,ct,previousItems);
            var nowUnits=current.GroupBy(r=>r.Sku).ToDictionary(g=>g.Key,g=>g.Sum(r=>r.Units));
            var oldUnits=previous.GroupBy(r=>r.Sku).ToDictionary(g=>g.Key,g=>g.Sum(r=>r.Units));
            var missing=nowUnits.Where(p=>p.Value>0&&oldUnits.GetValueOrDefault(p.Key)==0).Select(p=>p.Key).ToHashSet();
            var historicalPrices=new Dictionary<string,(DateOnly Date,decimal Price)>();
            var onlinePrices=new Dictionary<string,decimal?>();
            var warnings=new List<string>();
            var zeroSales=oldUnits.Where(p=>p.Value>0&&nowUnits.GetValueOrDefault(p.Key)==0).Select(p=>p.Key).ToArray();
            if(!summary&&zeroSales.Length>0)
            {
                try
                {
                    var requested=zeroSales.ToHashSet();
                    var userProducts=await ReadOnlineSkuPrices(shopId,credential,ct);
                    await SyncPricesAsync(userProducts,requested,false);
                    requested.ExceptWith(userProducts.Keys);
                    if(requested.Count>0)
                        {
                        var catalogOffers=await ReadOnlineSkuPrices(shopId,credential,ct,catalog:true);
                        await SyncPricesAsync(catalogOffers,requested,true);
                        // Catalog may omit itemSku for a variation. Require a unique sales listing
                        // and the same active offer on both sides of a confirmed sync.
                        foreach(var sku in requested.Where(k=>!catalogOffers.ContainsKey(k)))
                        {
                            if(!previousItems.TryGetValue(sku,out var item)||!item.StartsWith("MLB",StringComparison.Ordinal)||item.Length<=3||!item[3..].All(char.IsAsciiDigit))continue;
                            using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
                            limit.CancelAfter(TimeSpan.FromSeconds(120));
                            try
                            {
                                async Task<OnlineSkuPrice?> Lookup()=> (await ReadOnlineSkuPrices(shopId,credential,limit.Token,sku,true,item)).GetValueOrDefault(sku);
                                if(await Lookup() is not {Id.Length:>0} before)continue;
                                var done=await SyncOnlineOffersAsync(new(){before.Id},true,credential,limit.Token);
                                if(done.Contains(before.Id)&&await Lookup() is {} after&&after.Id==before.Id)
                                    onlinePrices[sku]=after.Price;
                            }
                            catch(Exception e) when(!ct.IsCancellationRequested&&e is (AppException or HttpRequestException or OperationCanceledException or JsonException or InvalidDataException))
                            {warnings.Add("部分 Catalog 变体未能完成同步核对。");}
                        }
                    }

                    async Task SyncPricesAsync(Dictionary<string,OnlineSkuPrice?> offers,HashSet<string> skus,bool catalog)
                    {
                        var selected=offers.Where(entry=>skus.Contains(entry.Key)&&entry.Value?.Id is {Length:>0}).ToArray();
                        var confirmed=new HashSet<string>();
                        foreach(var batch in selected.Chunk(20))
                        {
                            using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
                            limit.CancelAfter(TimeSpan.FromSeconds(100));
                            try
                            {
                                var ids=batch.Select(entry=>entry.Value!.Id).ToHashSet();
                                confirmed.UnionWith(await SyncOnlineOffersAsync(ids,catalog,credential,limit.Token));
                            }
                            catch(Exception e) when(!ct.IsCancellationRequested&&(e is AppException or HttpRequestException or OperationCanceledException or JsonException or InvalidDataException))
                            {
                                warnings.Add(e is OperationCanceledException?"UpSeller 同步等待超时。":e is AppException ex?ex.Message:"UpSeller 同步响应异常。");
                            }
                        }
                        if(confirmed.Count==0)return;
                        // Re-read the shop once, outside the individual sync deadlines.
                        var refreshed=await ReadOnlineSkuPrices(shopId,credential,ct,catalog:catalog);
                        foreach(var entry in selected.Where(x=>confirmed.Contains(x.Value!.Id)))
                        {
                            if(refreshed.GetValueOrDefault(entry.Key) is {} offer&&offer.Id==entry.Value!.Id)
                                onlinePrices[entry.Key]=offer.Price;
                        }
                    }
                }
                catch(Exception) when(!ct.IsCancellationRequested){warnings.Add("UpSeller 在线售价暂不可用。");}
            }
            var missingOnline=summary?0:zeroSales.Count(sku=>!onlinePrices.ContainsKey(sku));
            if(missingOnline>0)warnings.Add($"有 {missingOnline} 个归零 SKU 未确认在线价，请重新同步或核对在售链接。");
            const int lookback=30;
            try
            {
                const int historyBatchSize=3;
                for(var offset=1;!summary&&offset<=lookback&&missing.Count>0;offset+=historyBatchSize)
                {
                    var dates=Enumerable.Range(offset,Math.Min(historyBatchSize,lookback-offset+1))
                        .Select(day=>previousStart.AddDays(-day)).ToArray();
                    var history=await Task.WhenAll(dates.Select(async date=>
                    {
                        try{return (Date:date,Rows:await Variants(date,date,shop,shopId,credential,ct));}
                        catch(Exception) when(!ct.IsCancellationRequested){return (Date:date,Rows:(SkuSale[]?)null);}
                    }));
                    foreach(var (date,rows) in history)
                    {
                        if(missing.Count==0)break;
                        if(rows==null)throw new InvalidDataException("历史成交报表读取失败。");
                        foreach(var sales in rows.Where(r=>missing.Contains(r.Sku)).GroupBy(r=>r.Sku))
                        {
                            var units=sales.Sum(r=>r.Units);var revenue=sales.Sum(r=>r.Sales);
                            if(units<=0||revenue<=0)continue;
                            historicalPrices.Add(sales.Key,(date,revenue/units));missing.Remove(sales.Key);
                        }
                    }
                }
            }
            catch(Exception) when(!ct.IsCancellationRequested){warnings.Add("历史成交均价未能完整读取。");}
            if(!summary&&missing.Count>0&&warnings.Count==0)warnings.Add($"部分 SKU 在此前 {lookback} 天未查到有效成交价。");
            LocalWorkbook.ProfitMargins? margins=null;
            try
            {
                if(!summary){var csv=(await LoadStockAsync(false,ct)).ProfitCsv;
                margins=OnlineProfit.Parse(csv);}
            }
            catch(Exception) when(!ct.IsCancellationRequested){warnings.Add("部分利润表毛利率暂不可用。");}
            static decimal? Average(SkuSale[] rows)=>rows.Sum(r=>r.Units) is var units&&units>0?rows.Sum(r=>r.Sales)/units:null;
            var currentBySku=current.ToLookup(r=>r.Sku);
            var previousBySku=previous.ToLookup(r=>r.Sku);
            decimal? Margin(string sku,decimal? price)=>margins!=null&&price is >0?LocalWorkbook.MarginAt(margins,sku,price.Value):null;
            var marginChanges=nowUnits.Keys.Union(oldUnits.Keys).ToDictionary(sku=>sku,sku=>new{
                previous=Margin(sku,Average(previousBySku[sku].ToArray())??(historicalPrices.TryGetValue(sku,out var history)?history.Price:null)),
                current=Margin(sku,Average(currentBySku[sku].ToArray())??onlinePrices.GetValueOrDefault(sku))
            });
            var names=DashboardProductNames.Load(AppDirectory);
            SkuSale[] Translate(SkuSale[] rows)=>rows.Select(r=>r with{Name=names.TryGetValue(r.Sku,out var name)&&!string.IsNullOrWhiteSpace(name)?name:"未匹配中文名"}).ToArray();
            return new{start,end,previousStart,previousEnd,current=Translate(current),previous=Translate(previous),historicalPrices=historicalPrices.ToDictionary(p=>p.Key,p=>new{date=p.Value.Date,price=p.Value.Price}),onlinePrices,missingOnline,marginChanges,warnings=warnings.Distinct().ToArray()};
        }
        finally{skuGate.Release();}
    }

    async Task<HashSet<string>> SyncOnlineOffersAsync(HashSet<string> ids,bool catalog,string credential,CancellationToken ct)
    {
        var token=await PostForm("/api/mercado/product/sync",new()
        {
            ["ids"]=string.Join(",",ids),["syncCatalogItem"]=catalog?"true":"false"
        },credential,ct,retry:false);
        if(token.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(token.GetString()))
            throw new AppException("UpSeller 未返回商品同步任务。",422);
        while(true)
        {
            var result=await Get("/api/check-process",new(){["uuid"]=token.GetString()!},credential,ct);
            var process=result.GetProperty("processMsg");
            var status=Text(process,"code");
            if(status is "-1" or "2")throw new AppException("UpSeller 商品同步失败。",422);
            if(status=="1")
                return process.GetProperty("data").GetProperty("successList").EnumerateArray()
                    .Where(row=>Text(row,"code")=="0"&&ids.Contains(Text(row,"id")))
                    .Select(row=>Text(row,"id")).ToHashSet();
            await Task.Delay(TimeSpan.FromSeconds(2),ct);
        }
    }

    async Task<Dictionary<string,OnlineSkuPrice?>> ReadOnlineSkuPrices(string shopId,string credential,CancellationToken ct,string? exactSku=null,bool catalog=false,string? expectedItem=null)
    {
        const int pageSize=300;
        var prices=new Dictionary<string,OnlineSkuPrice?>();
        int received=0;
        decimal? expected=null;
        for(int page=1;page<=100;page++)
        {
            var fields=new Dictionary<string,string>
            {
                ["searchType"]="5",["searchValue"]=exactSku??"",["vagueSearchType"]="0",["shopIds"]=shopId,["state"]="online",
                ["pageNum"]=page.ToString(CultureInfo.InvariantCulture),["pageSize"]=pageSize.ToString(CultureInfo.InvariantCulture)
            };
            if(catalog)
            {
                fields["hasCatalogProduct"]="2";
                fields["searchAllItemType"]="true";
            }
            var result=await PostForm(catalog?"/api/mercado/product/index":"/api/mercado/user-product/index",fields,credential,ct);
            var total=Number(result,"total");
            if(expected.HasValue&&expected!=total)throw new InvalidDataException("UpSeller 在线商品分页发生变化。");
            expected=total;
            var rows=result.GetProperty("list");
            received+=rows.GetArrayLength();
            foreach(var row in rows.EnumerateArray())
            {
                // UpSeller can return deleted links even with state=online.
                if(Text(row,"productStatus")!="active")continue;
                var sku=Text(row,"itemSku").Trim().ToUpperInvariant();
                if(expectedItem!=null)
                {
                    if(!catalog||exactSku==null||Text(row,"itemId")!=expectedItem)continue;
                    if(sku.Length==0)sku=exactSku;
                }
                if(sku.Length==0||(exactSku!=null&&sku!=exactSku)||Text(row,"shopId")!=shopId||Text(row,"currencyId")!="BRL")continue;
                decimal Price(string name)=>decimal.TryParse(Text(row,name),NumberStyles.Float,CultureInfo.InvariantCulture,out var value)?value:0;
                var discount=Price("discountPrice");
                var original=Price("originalPrice");
                var price=discount>0?discount:original>0?original:Price("price");
                if(price<=0){prices[sku]=null;continue;}
                var offer=new OnlineSkuPrice(price,discount>0,Text(row,"idStr"));
                prices[sku]=prices.TryGetValue(sku,out var previous)&&previous!=offer?null:offer;
            }
            if(received==total)
            {
                return prices;
            }
            if(received>total||rows.GetArrayLength()==0)break;
        }
        throw new InvalidDataException("UpSeller 在线商品分页不完整。");
    }

    string CookieFile=>Path.Combine(Path.GetDirectoryName(SettingsFile)!,"dashboard-cookie.protected");
    IDataProtector CookieProtector()=>protection?.CreateProtector("UpSeller.Cookie.v1")
        ??throw new AppException("本机凭据加密服务不可用。",503);

    public async Task UpdateCookieAsync(string? cookie,CancellationToken ct)
    {
        var value=cookie?.Trim()??"";
        if(value.StartsWith("us_u=",StringComparison.Ordinal))value=value[5..];
        if(value.Length is 0 or >8192||value.Any(c=>c<'!'||c>'~'||c is ';' or ',' or '"' or '\\'))
            throw new AppException("请输入有效的 UpSeller us_u Cookie 值。",400);
        var encrypted=CookieProtector().Protect(value);
        await gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CookieFile)!);
            var temporary=CookieFile+".tmp";
            try
            {
                await File.WriteAllTextAsync(temporary,encrypted,ct);
                File.Move(temporary,CookieFile,true);
            }
            finally{if(File.Exists(temporary))File.Delete(temporary);}
            cache.Clear();
        }
        finally{gate.Release();}
    }

    public string ReadCookie()=>ReadCredential(DirectoryPath,CancellationToken.None).GetAwaiter().GetResult();

    async Task<string> ReadCredential(string directory,CancellationToken ct)
    {
        if(File.Exists(CookieFile))
        {
            try{return CookieProtector().Unprotect(await File.ReadAllTextAsync(CookieFile,ct));}
            catch(CryptographicException){throw new AppException("本机 Cookie 无法解密，请在连接设置中重新填写。",409);}
        }
        var path=new[]{".upseller_cookie",".upseller_cookie.txt"}.Select(n=>Path.Combine(directory,n)).FirstOrDefault(File.Exists)??throw new AppException("本机每日推送缺少 UpSeller 登录凭据，请先更新该工具的登录状态。",409);
        var credential=(await File.ReadAllTextAsync(path,ct)).Trim().TrimStart('\uFEFF');
        if(credential.Length==0||credential.Contains('\r')||credential.Contains('\n'))throw new AppException("本机 UpSeller 登录凭据无效，请重新登录。",409);
        return credential;
    }

    public Task<DashboardData> ReadAsync(string id,bool refresh,CancellationToken ct)=>ReadAsync(id,refresh,null,ct);
    public async Task<DashboardData> ReadAsync(string id,bool refresh,DateOnly? selectedDate,CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var sourceDirectory=DirectoryPath;
            using var local=LocalConfig(sourceDirectory);var settings=local.RootElement;
            var today=Today();var period=DashboardPeriod.For(today,selectedDate);var reportDate=period.ReportDate;
            var shop=Targets.Apply(ParseShops(settings).SingleOrDefault(s=>s.Id==id)??throw new AppException("所选店铺未配置 UpSeller 统计映射。",400),reportDate);
            var configurationHash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(settings.GetRawText()+JsonSerializer.Serialize(shop))));
            var cacheKey=sourceDirectory+"|"+id+"|"+configurationHash+"|"+reportDate.ToString("yyyy-MM-dd");
            var profitPath=Text(settings,"profit_workbook_file");if(!Path.IsPathFullyQualified(profitPath))profitPath=Path.Combine(sourceDirectory,profitPath);
            cacheKey+="|"+File.GetLastWriteTimeUtc(profitPath).Ticks;
            if(!refresh&&cache.TryGetValue(cacheKey,out var saved))return saved;
            var credential=await ReadCredential(sourceDirectory,ct);
            var monthStart=period.MonthStart;
            var monthly=await Aggregate(monthStart,reportDate,shop,null,credential,ct);var shopId=Text(monthly,"shopId");
            if(!long.TryParse(shopId,out _))throw new AppException("未能确认 UpSeller 店铺 ID。",409);
            var days=new List<DailySales>();
            for(int i=6;i>=0;i--){var day=reportDate.AddDays(-i);var row=await Aggregate(day,day,shop,shopId,credential,ct);days.Add(new(day.ToString("yyyy-MM-dd"),Number(row,"validSales"),checked((int)Number(row,"validOrders"))));}
            var dailyRows=await Variants(reportDate,reportDate,shop,shopId,credential,ct);
            var monthRows=await Variants(monthStart,reportDate,shop,shopId,credential,ct);
            Dictionary<string,string> categories=[];Dictionary<string,decimal?> margins=[];var warnings=new List<string>();
            string LocalFile(string field){var p=Text(settings,field);if(p=="")throw new FileNotFoundException();return Path.IsPathFullyQualified(p)?p:Path.Combine(sourceDirectory,p);}
            try{categories=LocalWorkbook.Categories(LocalFile("sku_classification_file"));}catch(Exception e)when(e is IOException or UnauthorizedAccessException or InvalidDataException or System.Xml.XmlException or InvalidOperationException){warnings.Add("分类表不可用，相关 SKU 显示未分类。");}
            StockSnapshot? stock=null;
            try
            {
                if(profitReader!=null)margins=await profitReader(ct);
                else
                {
                    stock=await LoadStockAsync(false,ct);
                    margins=OnlineProfit.Parse(stock.ProfitCsv);
                }
            }
            catch(Exception e) when(IsStockError(e))
            {warnings.Add("企微快照不可用，请在连接设置点击更新利润/产品定义/销售性质。");}
            Dictionary<string,string> strategies=[];string? strategyError=null;
            if(stock==null)strategyError="Meli 销售性质暂不可用，请在连接设置更新企微快照。";
            OrderComparison? comparison=null;string? comparisonError=null;
            if(stock!=null){categories=stock.Classification.Categories;strategies=stock.Classification.Strategies;strategyError=null;}
            var full=await FullOrders(shopId,reportDate,credential,categories,margins,ct);
            var monthProfit=new DailySales(days[^1].Date,Number(monthly,"validSales"),checked((int)Number(monthly,"validOrders")));
            var trendStart=reportDate.AddDays(-6);
            try
            {
                var orders=await ReadValidOrders(shopId,trendStart<monthStart?trendStart:monthStart,reportDate,credential,ct);
                var byDate=orders.ToLookup(o=>Text(o,"orderCreateTime")[..10]);
                var selected=byDate[days[^1].Date];
                for(int i=0;i<days.Count;i++)
                    days[i]=ApplyOrderProfit(days[i],byDate[days[i].Date],margins);
                var monthKey=monthStart.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
                monthProfit=ApplyOrderProfit(monthProfit,byDate.Where(g=>string.CompareOrdinal(g.Key,monthKey)>=0).SelectMany(g=>g),margins);
                comparison=OrderComparisonMetrics.Build(selected,margins,strategies);
            }
            catch(AppException e){comparisonError=e.Message;}
            catch(HttpRequestException){comparisonError="订单明细接口连接失败，请主动刷新重试。";}
            catch(TaskCanceledException)when(!ct.IsCancellationRequested){comparisonError="订单明细读取超时，请主动刷新重试。";}
            catch(JsonException){comparisonError="订单明细接口返回格式无法识别。";}
            if(comparisonError!=null)
            {
                warnings.Add("区间订单读取失败："+comparisonError);
                try
                {
                    var trendOrders=new List<JsonElement>();
                    for(var begin=trendStart;begin<=reportDate;begin=begin.AddDays(2))
                    {
                        var finish=begin.AddDays(1);
                        if(finish>reportDate)finish=reportDate;
                        var batch=await ReadValidOrders(shopId,begin,finish,credential,ct);
                        trendOrders.AddRange(batch);
                        var byDate=batch.ToLookup(o=>Text(o,"orderCreateTime")[..10]);
                        for(int i=0;i<days.Count;i++)
                        {
                            var date=DateOnly.ParseExact(days[i].Date,"yyyy-MM-dd",CultureInfo.InvariantCulture);
                            if(date>=begin&&date<=finish)days[i]=ApplyOrderProfit(days[i],byDate[days[i].Date],margins);
                        }
                    }
                    var selected=trendOrders.Where(o=>Text(o,"orderCreateTime")[..10]==days[^1].Date);
                    comparison=OrderComparisonMetrics.Build(selected,margins,strategies);
                    comparisonError=null;
                }
                catch(AppException e){comparisonError=e.Message;}
                catch(HttpRequestException){comparisonError="所选日订单连接失败，请刷新重试。";}
                catch(TaskCanceledException)when(!ct.IsCancellationRequested){comparisonError="所选日订单读取超时，请刷新重试。";}
                catch(JsonException){comparisonError="所选日订单返回格式无法识别。";}
            }
            var result=DashboardMetrics.Build(shop,Number(settings,"brl_to_cny"),today,days.ToArray(),Number(monthly,"validSales"),checked((int)Number(monthly,"validOrders")),dailyRows,monthRows,categories,margins,full,reportDate,monthProfit);
            result=result with{ProfitIssues=result.ProfitIssues.Concat(warnings).ToArray(),Comparison=comparison,ComparisonError=comparisonError,Strategies=strategies,StrategyError=strategyError};result=DashboardProductNames.Apply(result,AppDirectory);if(cache.Count>=32)cache.Clear();cache[cacheKey]=result;return result;
        }
        catch(HttpRequestException){throw new AppException("UpSeller 连接失败，请检查网络后刷新。",502);}
        catch(TaskCanceledException)when(!ct.IsCancellationRequested){throw new AppException("UpSeller 读取超时，请稍后刷新。",504);}
        catch(JsonException){throw new AppException("UpSeller 返回的数据格式无法识别，请检查登录状态。",502);}
        finally{gate.Release();}
    }
    async Task<HttpResponseMessage> SendReadAsync(Func<HttpRequestMessage> createRequest,string credential,CancellationToken ct,bool retry=true)
    {
        for(var attempt=1;;attempt++)
        {
            using var request=createRequest();
            request.Headers.Add("Cookie","us_u="+credential);
            request.Headers.Add("Accept","application/json");
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(retry?12:40));
            try{return await http.SendAsync(request,deadline.Token);}
            catch(Exception error) when(!ct.IsCancellationRequested&&
                (error is HttpRequestException {StatusCode:null} or OperationCanceledException))
            {
                if(!retry||attempt>=3)throw new AppException($"UpSeller {request.RequestUri?.AbsolutePath} 连接失败，已重试；请稍后刷新。",503);
                await Task.Delay(TimeSpan.FromMilliseconds(350*attempt),ct);
            }
        }
    }

    async Task<JsonElement> Get(string path,Dictionary<string,string> query,string credential,CancellationToken ct)
    {
        using var response=await SendReadAsync(()=>new HttpRequestMessage(HttpMethod.Get,"https://app.upseller.com"+path+"?"+string.Join('&',query.Select(p=>Uri.EscapeDataString(p.Key)+"="+Uri.EscapeDataString(p.Value)))),credential,ct);
        if(response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden||(int)response.StatusCode is >=300 and <400)throw new AppException("UpSeller 登录已过期，请更新每日推送的登录凭据。",409);
        response.EnsureSuccessStatusCode();using var data=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if(!data.RootElement.TryGetProperty("code",out var code)||code.ToString()!="0")
        {
            var message=SafeApiMessage(data.RootElement,credential);var codeValue=data.RootElement.TryGetProperty("code",out code)?code.ToString():"缺失";
            throw new AppException($"UpSeller 销售统计接口返回失败（code={codeValue}）{(message==""?"，请检查登录状态后重试。":"："+message)}",409);
        }
        return data.RootElement.GetProperty("data").Clone();
    }
    async Task<JsonElement> PostForm(string path,Dictionary<string,string> fields,string credential,CancellationToken ct,bool retry=true)
    {
        using var response=await SendReadAsync(()=>new HttpRequestMessage(HttpMethod.Post,"https://app.upseller.com"+path){Content=new FormUrlEncodedContent(fields)},credential,ct,retry);
        if(response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden||(int)response.StatusCode is >=300 and <400)throw new AppException("UpSeller 登录已过期，请更新每日推送的登录凭据。",409);
        response.EnsureSuccessStatusCode();using var data=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if(!data.RootElement.TryGetProperty("code",out var code)||code.ToString()!="0")
        {
            var codeValue=data.RootElement.TryGetProperty("code",out code)?code.ToString():"缺失";var message=SafeApiMessage(data.RootElement,credential);
            var scope=path switch{"/api/order/index"=>"订单对比","/api/mercado/user-product/index"=>"在线商品",_=>"Full 订单"};
            throw new AppException($"UpSeller {scope}接口返回失败（code={codeValue}）{(message==""?"。":"："+message)}",409);
        }
        return data.RootElement.GetProperty("data").Clone();
    }
    async Task<FullOrderSummary> FullOrders(string shopId,DateOnly day,string credential,IReadOnlyDictionary<string,string> categories,IReadOnlyDictionary<string,decimal?> margins,CancellationToken ct)
    {
        var orders=new List<JsonElement>();var identities=new HashSet<string>(StringComparer.Ordinal);int received=0;decimal? expected=null;
        for(int page=1;page<=100;page++)
        {
            var fields=new Dictionary<string,string>
            {
                ["platform"]="mercado",["shopIdList"]=shopId,["timeType"]="0",
                ["startTime"]=day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+" 00:00:00",
                ["endTime"]=day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+" 23:59:59",
                ["searchType"]="0",["searchValue"]="",["sortName"]="0",["sortValue"]="0",
                ["pageNum"]=page.ToString(CultureInfo.InvariantCulture),["pageSize"]="100"
            };
            var data=await PostForm("/api/fulfillment-order/index",fields,credential,ct);var total=Number(data,"total");
            if(total<0||Number(data,"pageNum")!=page||(expected!=null&&total!=expected))throw new AppException("UpSeller Full 订单分页发生变化，请刷新重新读取。",409);expected=total;
            if(!data.TryGetProperty("list",out var rows)||rows.ValueKind!=JsonValueKind.Array)throw new AppException("UpSeller Full 订单列表格式无法识别。",502);
            var pageRows=rows.EnumerateArray().ToArray();
            foreach(var order in pageRows)
            {
                var rowShopId=Text(order,"shopId");if(rowShopId!=""&&rowShopId!=shopId)throw new AppException("Full 订单店铺 ID 与所选店铺不一致。",409);
                var identity=Text(order,"orderId","platformOrderId","orderNo","orderNumber","id");
                if(identity==""||!identities.Add(identity))throw new AppException("UpSeller Full 订单分页缺少唯一身份或重复返回，未使用不完整数据。",409);
                orders.Add(order.Clone());
            }
            received+=pageRows.Length;if(received>total)throw new AppException("UpSeller Full 订单返回条数超过报表总数，请重新读取。",409);
            if(received==total)return FullOrderMetrics.Build(orders,categories,margins);
            if(pageRows.Length==0)throw new AppException("UpSeller Full 订单分页提前结束。",409);
        }
        throw new AppException("Full 订单分页超出读取上限。",409);
    }
    static Dictionary<string,string> Query(DateOnly start,DateOnly end,int size)=>new(){["beginDate"]=start.ToString("yyyy-MM-dd"),["endDate"]=end.ToString("yyyy-MM-dd"),["pageSize"]=size.ToString(),["pageNum"]="1",["sortName"]="0",["sortValue"]="0"};
    static DailySales ApplyOrderProfit(DailySales day,IEnumerable<JsonElement> orders,IReadOnlyDictionary<string,decimal?> margins)
    {
        try
        {
            var result=OrderComparisonMetrics.Build(orders,margins,new Dictionary<string,string>());
            var revenue=result.Groups.Sum(group=>group.Sales);
            if(result.Issues.Length>0)return day with{ProfitIssues=result.Issues};
            if(revenue<=0)return day with{ProfitIssues=day.Orders>0?["有有效订单但无商品销售额。"]:[]};
            var profit=result.Groups.Sum(group=>group.Profit);
            return day with{ProfitBrl=profit,Margin=profit/revenue,ProfitIssues=[]};
        }
        catch(AppException e){return day with{ProfitIssues=[e.Message]};}
    }

    static string ProfitOrderId(JsonElement order)=>Text(order,"idStr","id","orderId","platformOrderId");

    async Task<JsonElement[]> ReadValidOrders(string shopId,DateOnly start,DateOnly end,string credential,CancellationToken ct)
    {
        var orders=await ReadOrders(shopId,start,end,credential,ct);
        var cancelled=await ReadOrders(shopId,start,end,credential,ct,cancelledOnly:true);
        var orderIds=orders.Select(ProfitOrderId).ToHashSet(StringComparer.Ordinal);
        var cancelledIds=cancelled.Select(ProfitOrderId).ToHashSet(StringComparer.Ordinal);
        if(!cancelledIds.IsSubsetOf(orderIds))throw new AppException("取消订单与订单明细无法对齐，请刷新重试。",409);
        return orders.Where(o=>!cancelledIds.Contains(ProfitOrderId(o))).ToArray();
    }

    async Task<JsonElement[]> ReadOrders(string shopId,DateOnly start,DateOnly end,string credential,CancellationToken ct,bool cancelledOnly=false)
    {
        var orders=new List<JsonElement>();var ids=new HashSet<string>();decimal? expected=null;
        for(int page=1;page<=100;page++)
        {
            var fields=new Dictionary<string,string>{["platform"]="mercado",["shopIdList"]=shopId,["timeType"]="0",["startTime"]=start.ToString("yyyy-MM-dd")+" 00:00:00",["endTime"]=end.ToString("yyyy-MM-dd")+" 23:59:59",["searchType"]="0",["searchValue"]="",["sortName"]="0",["sortValue"]="0",["pageNum"]=page.ToString(CultureInfo.InvariantCulture),["pageSize"]="100"};
            if(cancelledOnly)fields["cancelStateList"]="2";
            var data=await PostForm("/api/order/index",fields,credential,ct);
            var total=Number(data,"total");
            if(!data.TryGetProperty("list",out var list)||list.ValueKind!=JsonValueKind.Array)throw new AppException("订单对比列表无法识别。",409);
            if(page==1&&total==0&&list.GetArrayLength()==0)return [];
            if(total<0||total!=decimal.Truncate(total)||Number(data,"pageNum")!=page||(expected!=null&&total!=expected))
                throw new AppException("订单对比分页发生变化，请刷新重新读取。",409);
            expected=total;
            var rows=list.EnumerateArray().ToArray();foreach(var row in rows)
            {
                if(Text(row,"shopId")!=shopId||Text(row,"orderCreateTime") is not {Length: >= 19} created || !DateOnly.TryParseExact(created[..10],"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)||date<start||date>end)throw new AppException("订单对比返回的店铺或日期与所选范围不一致。",409);
                var id=ProfitOrderId(row);if(id==""||!ids.Add(id))throw new AppException("订单对比分页缺少唯一身份或重复。",409);orders.Add(row.Clone());
            }
            if(orders.Count>total)throw new AppException("订单对比条数超过接口总数。",409);
            if(orders.Count==total)return orders.ToArray();
            if(rows.Length==0)throw new AppException("订单对比分页提前结束。",409);
        }
        throw new AppException("订单对比分页超出读取上限。",409);
    }
    async Task<JsonElement> Aggregate(DateOnly start,DateOnly end,DashboardShop shop,string? id,string credential,CancellationToken ct)
    {
        var query=Query(start,end,50);query["searchValue"]=shop.Name;query["sortName"]="2";if(id!=null)query["shopId"]=id;
        var data=await Get("/api/statistics/sale-data/list-shop",query,credential,ct);
        var rows=data.GetProperty("list").EnumerateArray().Where(r=>Key(Text(r,"shopName"))==Key(shop.Name)&&(id==null||Text(r,"shopId")==id)).ToArray();
        if(rows.Length!=1)throw new AppException("UpSeller 未唯一返回所选店铺的统计，未使用其他店铺数据。",409);
        if(Text(rows[0],"currency") is not "" and not "BRL")throw new AppException("所选店铺统计币种不是 BRL。",409);
        return rows[0].Clone();
    }
    async Task<SkuSale[]> Variants(DateOnly start,DateOnly end,DashboardShop shop,string id,string credential,CancellationToken ct,Dictionary<string,string>? items=null)
    {
        var result=new List<SkuSale>();var seen=new HashSet<string>();var allIdentities=new HashSet<string>();int received=0;decimal? expected=null;
        for(int page=1;page<=100;page++)
        {
            var query=Query(start,end,10000);query["pageNum"]=page.ToString();query["shopId"]=id;query["searchType"]="";query["searchValue"]="";
            var data=await Get("/api/statistics/variation-sale-all-list",query,credential,ct);var total=Number(data,"total");
            if(total<0||Number(data,"pageNum")!=page||(expected!=null&&total!=expected))throw new AppException("UpSeller 分页数据发生变化，请刷新重新读取。",409);expected=total;
            var rows=data.GetProperty("list").EnumerateArray().ToArray();
            foreach(var raw in rows)
            {
                var identity=Text(raw,"idStr");if(identity=="")identity=Text(raw,"id");
                if(identity==""||!allIdentities.Add(identity))throw new AppException("UpSeller SKU 分页缺少唯一身份或重复返回，未使用不完整数据。",409);
            }
            received+=rows.Length;if(received>total)throw new AppException("UpSeller SKU 返回条数超过报表总数，请重新读取。",409);
            foreach(var r in rows.Where(r=>Key(Text(r,"shopName"))==Key(shop.Name)))
            {
                if(Text(r,"date") is var rowDate&&rowDate!=""&&(!DateOnly.TryParse(rowDate,out var parsedDate)||parsedDate<start||parsedDate>end))throw new AppException("SKU 统计日期超出所选范围，未展示错期数据。",409);
                if(Text(r,"shopId") is var rowId&&rowId!=""&&rowId!=id)throw new AppException("SKU 店铺 ID 与所选店铺不一致。",409);
                var identity=Text(r,"idStr");if(identity=="")identity=Text(r,"id");
                if(identity==""||!seen.Add(identity)||Text(r,"currency")!="BRL")throw new AppException("SKU 统计身份、分页或币种异常。",409);
                var sku=Text(r,"variationSku");if(sku=="")sku=Text(r,"productSku");sku=sku.Trim().ToUpperInvariant();
                var sales=Number(r,"sales");var orders=Number(r,"validOrders");var units=Number(r,"productSales");
                if(sales==0&&orders==0&&units==0)continue;
                if(sku==""||orders!=decimal.Truncate(orders)||units!=decimal.Truncate(units))throw new AppException("SKU 或销量字段不完整。",409);
                var name=new[]{"productName","title","productTitle","name","variationName"}.Select(k=>Text(r,k)).FirstOrDefault(s=>s!="")??sku;
                if(items!=null&&units>0)
                {
                    var item=Text(r,"productId").Trim().ToUpperInvariant();
                    items[sku]=items.TryGetValue(sku,out var prior)&&prior!=item?"":item;
                }
                result.Add(new(sku,name,sales,checked((int)orders),checked((int)units),Number(r,"averagePrice")));
            }
            if(received==total)return result.ToArray();
            if(rows.Length==0)throw new AppException("UpSeller SKU 分页提前结束。",409);
        }
        throw new AppException("SKU 分页超出读取上限。",409);
    }
    public void Dispose(){http.Dispose();gate.Dispose();skuGate.Dispose();stockGate.Dispose();}
}

