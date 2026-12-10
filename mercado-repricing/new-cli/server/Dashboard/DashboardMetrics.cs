namespace Repricing.Dashboard;

public record DashboardShop(string Id,string Name,decimal TargetCny,int? TargetOrders=null,decimal? TargetMargin=null);
public record MonthlyGoals(int? OrdersTarget,decimal? OrdersCompletion,int? OrdersGap,decimal? OrdersRequiredDaily,decimal? MarginTarget,decimal? ProfitTarget,decimal? Profit,decimal? Margin,decimal? ProfitCompletion);
public record DailySales(string Date,decimal Sales,int Orders,decimal? ProfitBrl=null,decimal? Margin=null,string[]? ProfitIssues=null);
public record SkuSale(string Sku,string Name,decimal Sales,int Orders,int Units,decimal AveragePrice);
public record RankedSku(string Sku,string Name,decimal Sales,int Orders,int Units,decimal? Margin,string Category);
public record CategorySales(string Name,decimal Sales,decimal? Share);
public record DashboardData(string Store,string Currency,DateTimeOffset RetrievedAt,string ReportDate,string MonthThrough,
    decimal Rate,decimal TargetCny,decimal? TargetBrl,decimal YesterdaySales,int YesterdayOrders,int YesterdayUnits,
    decimal? Growth,decimal MonthSales,int MonthOrders,decimal? Completion,decimal? GapBrl,int RemainingDays,decimal? RequiredDaily,
    DailySales[] History,CategorySales[] Categories,decimal CategoryTotal,RankedSku[] Ranking,decimal? ProfitBrl,decimal? Margin,string[] ProfitIssues,
    decimal FullSales,int FullOrders,int FullSkuCount,RankedSku[] FullRanking,MonthlyGoals? Goals=null,
    OrderComparison? Comparison=null,string? ComparisonError=null,IReadOnlyDictionary<string,string>? Strategies=null,string? StrategyError=null);

public static class DashboardMetrics
{
    static decimal? RankedMargin(IEnumerable<SkuSale> rows,IReadOnlyDictionary<string,decimal?> margins)
    {
        decimal sales=0,profit=0;foreach(var row in rows){if(row.Units<=0)return null;var margin=LocalWorkbook.MarginAt(margins,row.Sku,row.Sales/row.Units);if(margin==null)return null;sales+=row.Sales;profit+=row.Sales*margin.Value;}return sales>0?profit/sales:null;
    }
    public static DailySales WithProfit(DailySales day,SkuSale[] rows,IReadOnlyDictionary<string,decimal?> margins)
    {
        var issues=new List<string>();decimal profit=0;
        foreach(var row in rows.Where(r=>r.Units!=0))
        {
            var margin=LocalWorkbook.MarginAt(margins,row.Sku,row.Units>0?row.Sales/row.Units:0);
            if(row.Units<0||margin==null){issues.Add(row.Sku+"：利润数据缺失、重复冲突或销量/均价异常");continue;}
            profit+=row.Sales*margin.Value;
        }
        if(day.Sales>0&&!rows.Any(r=>r.Units>0))issues.Add("有销售额但无有效产品销量");
        decimal? validProfit=issues.Count==0&&rows.Any(r=>r.Units>0)?profit:null;
        var revenue=rows.Sum(r=>r.Sales);
        return day with{ProfitBrl=validProfit,Margin=revenue>0?validProfit/revenue:null,ProfitIssues=issues.Distinct().ToArray()};
    }
    public static DashboardData Build(DashboardShop shop,decimal rate,DateOnly today,DailySales[] days,decimal monthSales,int monthOrders,
        SkuSale[] yesterday,SkuSale[] month,IReadOnlyDictionary<string,string> categories,IReadOnlyDictionary<string,decimal?> margins,
        FullOrderSummary? full=null,DateOnly? selectedDate=null,DailySales? orderMonthProfit=null)
    {
        var period=DashboardPeriod.For(today,selectedDate);var last=days[^1];var previous=days[^2];var remaining=period.RemainingDays;
        decimal? target=shop.TargetCny>0&&rate>0?shop.TargetCny/rate:null,gap=target is decimal t?Math.Max(t-monthSales,0):null;
        var ranking=yesterday.GroupBy(r=>r.Sku).Select(g=>new RankedSku(g.Key,g.First().Name,g.Sum(r=>r.Sales),g.Sum(r=>r.Orders),g.Sum(r=>r.Units),RankedMargin(g,margins),categories.GetValueOrDefault(g.Key,"未分类"))).OrderByDescending(r=>r.Sales).ThenBy(r=>r.Sku).ToArray();
        var categoryTotal=month.Sum(r=>r.Sales);
        var buckets=month.GroupBy(r=>categories.GetValueOrDefault(r.Sku,"未分类")).Select(g=>new CategorySales(g.Key,g.Sum(r=>r.Sales),categoryTotal>0?g.Sum(r=>r.Sales)/categoryTotal:null)).OrderByDescending(r=>r.Sales).ToArray();
        var dailyProfit=orderMonthProfit==null?WithProfit(last,yesterday,margins):last;
        var monthlyProfit=orderMonthProfit??WithProfit(new(last.Date,monthSales,monthOrders),month,margins);
        var issues=dailyProfit.ProfitIssues??[];
        if(orderMonthProfit!=null||shop.TargetMargin!=null)issues=issues.Concat((monthlyProfit.ProfitIssues??[]).Select(issue=>"本月 "+issue)).ToArray();
        var estimatedMonthProfit=monthlyProfit.ProfitBrl;
        decimal? targetProfit=shop.TargetMargin is >0?target*shop.TargetMargin:null;
        int? ordersGap=shop.TargetOrders is >0?Math.Max(shop.TargetOrders.Value-monthOrders,0):null;
        var goals=new MonthlyGoals(shop.TargetOrders,shop.TargetOrders is >0?(decimal)monthOrders/shop.TargetOrders:null,ordersGap,remaining>0?(decimal?)ordersGap/remaining:null,shop.TargetMargin,targetProfit,estimatedMonthProfit,monthlyProfit.Margin,targetProfit>0?estimatedMonthProfit/targetProfit:null);
        return new(shop.Name,"BRL",DateTimeOffset.UtcNow,last.Date,last.Date,rate,shop.TargetCny,target,last.Sales,last.Orders,yesterday.Sum(r=>r.Units),previous.Sales!=0?last.Sales/previous.Sales-1:null,monthSales,monthOrders,target>0?monthSales/target:null,gap,remaining,remaining>0?gap/remaining:null,days,buckets,categoryTotal,ranking,dailyProfit.ProfitBrl,dailyProfit.Margin,issues.Distinct().ToArray(),full?.Sales??0,full?.Orders??0,full?.SkuCount??0,full?.Ranking??[],goals);
    }
}
