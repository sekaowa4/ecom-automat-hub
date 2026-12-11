using Repricing.Dashboard;
namespace Repricing.Tests;
public class DashboardRepricingTests
{
    [Fact] public void ActualSellingPriceReplacesTheOldNegativeMargin()
    {
        var margins=new LocalWorkbook.ProfitMargins();margins["SKU"]=-.778914117m;
        margins.Models["SKU"]=new(14.74024976m,.29m,.034m);
        margins.Shipping.Add((79m,[(.3m,12.95m)]));
        var rate=LocalWorkbook.MarginAt(margins,"SKU",79m);
        Assert.Equal((79m*.71m-14.74024976m-12.95m)/79m,rate);
        Assert.InRange(rate!.Value,.35m,.37m);
        var day=DashboardMetrics.WithProfit(new("2026-11-09",237m,1),[new("SKU","test",237m,1,3,79m)],margins);
        Assert.Equal(rate,day.Margin);Assert.Equal(rate*237m,day.ProfitBrl);
        Assert.Null(LocalWorkbook.MarginAt(margins,"MISSING",79m));
    }
}
