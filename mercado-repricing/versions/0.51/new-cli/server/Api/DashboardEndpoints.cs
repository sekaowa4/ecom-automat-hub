using Repricing.Dashboard;
namespace Repricing.Api;
public static class DashboardEndpoints
{
    public record CookieUpdate(string? Cookie);
    public static void MapDashboard(this WebApplication app)
    {
        app.MapGet("/api/dashboard/exchange-rate",async(ExchangeRates rates,HttpContext context,CancellationToken ct)=>{context.Response.Headers.CacheControl="no-store";return await rates.ReadAsync(ct);});
        app.MapGet("/api/dashboard/batches",(DashboardBatches batches)=>batches.Read());
        app.MapGet("/api/dashboard/source",(UpSellerDashboard dashboard)=>new{directory=dashboard.DirectoryPath});
        app.MapPost("/api/dashboard/source",(UpSellerDashboard.SourceSettings source,UpSellerDashboard dashboard)=>{dashboard.SetDirectory(source.Directory);return Results.Ok(new{saved=true});});
        app.MapPost("/api/dashboard/cookie",async(CookieUpdate request,UpSellerDashboard dashboard,CancellationToken ct)=>
        {
            await dashboard.UpdateCookieAsync(request.Cookie,ct);
            return Results.NoContent();
        });
        app.MapGet("/api/dashboard/stock/status",async(UpSellerDashboard dashboard,CancellationToken ct)=>new{updatedAt=await dashboard.ReadStockUpdatedAtAsync(ct)});
        app.MapPost("/api/dashboard/stock/update",async(UpSellerDashboard dashboard,CancellationToken ct)=>new{updatedAt=await dashboard.UpdateStockAsync(ct)});
        app.MapPost("/api/dashboard/targets",(MonthlyGoal input,UpSellerDashboard dashboard)=>dashboard.SaveTarget(input));
        app.MapGet("/api/dashboard/stores",(UpSellerDashboard dashboard,DateOnly? reportDate)=>dashboard.Shops(reportDate));
        app.MapGet("/api/dashboard/data",async(string shop,bool? refresh,DateOnly? reportDate,UpSellerDashboard dashboard,CancellationToken ct)=>await dashboard.ReadAsync(shop,refresh??false,reportDate,ct));
        app.MapGet("/api/dashboard/sku-changes",async(string shop,DateOnly reportDate,int days,bool? summary,UpSellerDashboard dashboard,CancellationToken ct)=>await dashboard.ReadSkuChangesAsync(shop,reportDate,days,ct,summary??false));
    }
}
