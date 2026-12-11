using Repricing.Dashboard;
namespace Repricing.Tests;
public class DashboardProductNamesTests
{
    [Fact] public void ExactSkuUsesChineseNameAndUnmatchedKeepsOriginalWithoutChangingMetrics()
    {
        var original=new RankedSku(" sku-a ","Portuguese",123,2,3,.15m,"P");
        var other=original with{Sku="SKU-AB"};
        var rows=DashboardProductNames.Apply([original,other],new Dictionary<string,string>{{"SKU-A","中文产品"}});
        Assert.Equal(original with{Name="中文产品"},rows[0]);Assert.Equal(other,rows[1]);
    }
}
