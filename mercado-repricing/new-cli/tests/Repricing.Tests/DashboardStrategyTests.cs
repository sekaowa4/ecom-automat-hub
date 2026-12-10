using Repricing.Dashboard;
namespace Repricing.Tests;
public class DashboardStrategyTests
{
    [Fact]
    public void ReadsTrackingSheetColumnsAndRejectsConflictingLabels()
    {
        var mapping=WeComClassification.ParseStrategies("备注,,\n销售性质,产品,SKU\n强制起量,产品甲, sku-a \n清仓,产品乙,SKU-B\n,产品丙,SKU-C");
        Assert.Equal("强制起量",OrderComparisonMetrics.Strategy("SKU-A",mapping));
        Assert.Equal("清仓",OrderComparisonMetrics.Strategy("SKU-B",mapping));
        Assert.Equal("其他",OrderComparisonMetrics.Strategy("SKU-C",mapping));
        Assert.Throws<InvalidDataException>(()=>WeComClassification.ParseStrategies("销售性质,产品,SKU\n强制起量,产品甲,sku-a\n清仓,产品甲,SKU-A"));
    }
}
