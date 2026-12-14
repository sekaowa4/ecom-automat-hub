using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Repricing.Move;

public sealed partial class UpSellerMove
{
    internal static bool IsPriceConnectionFailure(AppException e)=>e.Status is 503 or 504;
    public async Task<(decimal Current,decimal? Base)> ConfirmSyncedPrice(string storeName, PriceInput input, string itemId, decimal expected, decimal? expectedBase, CancellationToken ct)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        for(var attempt=1;;attempt++)
        {
            try
            {
                var price=await ReadSyncedPrice(storeName,input,itemId,limit.Token);
                if(attempt==3||price.Current==expected&&(expectedBase==null||price.Base==expectedBase))return price;
            }
            catch(AppException e) when(attempt<3&&IsPriceConnectionFailure(e)&&!limit.IsCancellationRequested){}
            await Task.Delay(TimeSpan.FromSeconds(4*attempt),limit.Token);
        }
    }

    async Task<string> ResolvePriceShop(string storeName, CancellationToken ct)
    {
        var number = Regex.Match(storeName, @"店铺\s*(\d+)(?:\s*[-－]\s*子账号)?\s*$").Groups[1].Value;
        JsonArray list;
        for(var attempt=1;;attempt++)
        {
            try{list=await Stores(ct);break;}
            catch(AppException e) when(attempt<3&&IsPriceConnectionFailure(e)&&!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt*2),ct);
            }
        }
        var shops = list.Where(s => number != "" &&
            Regex.Match(Text(s, "name"), @"店铺\s*(\d+)\s*$").Groups[1].Value == number).ToArray();
        if (shops.Length != 1) throw new AppException($"UpSeller 店铺匹配到 {shops.Length} 家，需唯一匹配。", 422);
        var shop = Text(shops[0], "idStr");
        if (shop == "") shop = Text(shops[0], "id");
        if (shop == "") throw new AppException("UpSeller 店铺编号缺失。", 422);
        return shop;
    }
    public async Task<(decimal Current,decimal? Base)> ReadSyncedPrice(string storeName, PriceInput input, string itemId, CancellationToken ct)
    {
        var shop = await ResolvePriceShop(storeName, ct);
        var platformId = "MLB" + itemId.Replace("MLB", "", StringComparison.OrdinalIgnoreCase).TrimStart('#', '-');
        var matches = (await Find(input.Sku, shop, "online", ct)).Where(r => Text(r, "itemId") == platformId).ToArray();
        if (matches.Length != 1 || Text(matches[0], "idStr") == "")
            throw new AppException("UpSeller 商品未唯一匹配。", 422);
        var offer = Text(matches[0], "idStr");
        var token = await Call("/api/mercado/product/sync", new Dictionary<string,string>
            { ["ids"] = offer, ["syncCatalogItem"] = "false" }, true, ct);
        if (token is not JsonValue || token.ToString() == "")
            throw new AppException("UpSeller 未返回同步任务。", 422);
        var done = await Poll(token.ToString(), ct);
        if (done["failList"] is not JsonArray { Count: 0 } ||
            done["successList"] is not JsonArray { Count: 1 } success ||
            Text(success[0], "id") != offer || Text(success[0], "code") != "0")
            throw new AppException("UpSeller 未确认商品同步成功。", 422);
        var row = await ExactOffer(input.Sku, shop, offer, platformId, ct);
        if (Text(row, "currencyId") != input.Currency ||
            !decimal.TryParse(Text(row, "discountPrice"), NumberStyles.Number, CultureInfo.InvariantCulture, out var discount) ||
            !decimal.TryParse(Text(row, "price"), NumberStyles.Number, CultureInfo.InvariantCulture, out var price) ||
            discount < 0 || price <= 0)
            throw new AppException("UpSeller 售价字段未确认。", 422);
        var originalPrice=Amount(row,"originalPrice");
        var listPrice=originalPrice>0?originalPrice:price;
        return (discount > 0 ? discount : price,listPrice);
    }
}
