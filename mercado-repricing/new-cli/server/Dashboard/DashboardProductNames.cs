using System.Text.Json;
namespace Repricing.Dashboard;

public static class DashboardProductNames
{
    public static RankedSku[] Apply(RankedSku[] rows,IReadOnlyDictionary<string,string> names)=>rows.Select(row=>
        names.TryGetValue(row.Sku.Trim().ToUpperInvariant(),out var name)&&!string.IsNullOrWhiteSpace(name)?row with{Name=name}:row).ToArray();

    public static IReadOnlyDictionary<string,string> Load(string appDirectory)
    {
        var file=Path.Combine(appDirectory,"dashboard-product-names.json");
        return File.Exists(file)?JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(file))??[]:new Dictionary<string,string>();
    }
    public static DashboardData Apply(DashboardData data,string appDirectory)
    {
        var names=Load(appDirectory);
        return data with{Ranking=Apply(data.Ranking,names),FullRanking=Apply(data.FullRanking,names)};
    }
}
