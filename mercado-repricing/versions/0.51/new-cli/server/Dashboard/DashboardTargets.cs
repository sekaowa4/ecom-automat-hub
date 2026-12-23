using System.Text.Json;
namespace Repricing.Dashboard;

// Actual monthly goals are private package data, separate from the public source snapshot.
public record MonthlyGoal(string Shop,DateOnly Month,decimal Gmv,decimal Daily,int Orders,decimal MarginPercent);
public sealed class DashboardTargets(string appDirectory,string? dataDirectory=null)
{
    static readonly object Sync=new();
    string Local=>Path.Combine(dataDirectory??appDirectory,"dashboard-targets.local.json");
    public DashboardShop Save(DashboardShop shop,MonthlyGoal input)
    {
        if(input.Month.Day!=1||input.Month.Year is <2000 or >2100||input.Gmv is <=0 or >999999999999||input.Daily is <=0 or >999999999999||
           input.Orders<=0||input.MarginPercent is <=0 or >100||decimal.Round(input.Gmv,2)!=input.Gmv||
           decimal.Round(input.Daily,2)!=input.Daily||decimal.Round(input.MarginPercent,2)!=input.MarginPercent)
            throw new AppException("请检查月份、金额、订单量和利润率。",400);
        lock(Sync)
        {
            var key=input.Month.ToString("yyyy-MM");
            var root=File.Exists(Local)?System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Local))!.AsObject():new System.Text.Json.Nodes.JsonObject();
            root[key]??=new System.Text.Json.Nodes.JsonObject();
            root[key]![shop.Id]=new System.Text.Json.Nodes.JsonObject{
                ["gmv_brl"]=input.Gmv,["daily_brl"]=input.Daily,["orders"]=input.Orders,["margin"]=input.MarginPercent/100m};
            Directory.CreateDirectory(Path.GetDirectoryName(Local)!);
            var temp=Local+".tmp";
            File.WriteAllText(temp,root.ToJsonString());
            File.Move(temp,Local,true);
            return Apply(shop,input.Month);
        }
    }
    public DashboardShop Apply(DashboardShop shop,DateOnly reportDate)
    {
        lock(Sync)return Read(Local,shop,reportDate)??Read(Path.Combine(appDirectory,"dashboard-targets.json"),shop,reportDate)??shop;
    }
    static DashboardShop? Read(string path,DashboardShop shop,DateOnly reportDate)
    {
        if(!File.Exists(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllText(path));
        if(!doc.RootElement.TryGetProperty(reportDate.ToString("yyyy-MM"),out var month)||!month.TryGetProperty(shop.Id,out var target))return null;
        var inBrl=target.TryGetProperty("gmv_brl",out var brl);var gmv=inBrl?brl.GetDecimal():target.GetProperty("gmv_cny").GetDecimal();var orders=target.GetProperty("orders").GetInt32();decimal? margin=target.TryGetProperty("margin",out var marginValue)&&marginValue.ValueKind!=JsonValueKind.Null?marginValue.GetDecimal():null;
        if(gmv<=0||orders<=0||margin is <=0 or >1)throw new AppException("内置月目标数据无效，请检查目标配置。",409);
        return shop with{TargetCny=inBrl?0:gmv,TargetBrl=inBrl?gmv:null,DailyTargetBrl=target.TryGetProperty("daily_brl",out var daily)?daily.GetDecimal():null,TargetOrders=orders,TargetMargin=margin};
    }
}