using System.Globalization;
using Microsoft.VisualBasic.FileIO;

namespace Repricing.Dashboard;

internal static class OnlineProfit
{
    internal static Task<string> ReadCsvAsync(CancellationToken ct)=>
        WeComClassification.ReadCsvAsync("e3_AXUArwajAJUCNOZGwaTxURo6ry0CO","z21t2w",ct);

    internal static Dictionary<string,decimal?> ReadPrices(string csv)
    {
        using var parser=new TextFieldParser(new StringReader(csv.TrimStart('\uFEFF')));
        parser.SetDelimiters(",");
        var header=parser.ReadFields()??[];
        if(header.Length<=24||header[2].Trim()!="SKU"||!string.Concat(header[24].Where(c=>!char.IsWhiteSpace(c))).StartsWith("Meli平台售价",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("企微利润表售价列未匹配。");
        var prices=new Dictionary<string,decimal?>();
        while(!parser.EndOfData)
        {
            var row=parser.ReadFields()??[];
            if(row.Length<=24||string.IsNullOrWhiteSpace(row[2])||!decimal.TryParse(row[24],NumberStyles.Float,CultureInfo.InvariantCulture,out var price)||price<=0)continue;
            var sku=row[2].Trim().ToUpperInvariant();
            prices[sku]=prices.TryGetValue(sku,out var previous)&&previous!=price?null:price;
        }
        return prices;
    }

    internal static LocalWorkbook.ProfitMargins Parse(string csv)
    {
        using var parser=new TextFieldParser(new StringReader(csv.TrimStart('\uFEFF')));
        parser.SetDelimiters(",");
        var header=parser.ReadFields()??[];
        string Column(int index)=>index<header.Length?string.Concat(header[index].Where(c=>!char.IsWhiteSpace(c))):"";
        if(Column(2)!="SKU"||Column(21)!="总产品成本BL"||!Column(24).StartsWith("Meli平台售价",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("企微利润表列结构已变更。");

        var result=new LocalWorkbook.ProfitMargins();
        while(!parser.EndOfData)
        {
            var row=parser.ReadFields()??[];
            if(row.Length<=21||string.IsNullOrWhiteSpace(row[2]))continue;
            var sku=row[2].Trim().ToUpperInvariant();
            var model=decimal.TryParse(row[10],NumberStyles.Float,CultureInfo.InvariantCulture,out var weight)&&weight>=0
                &&decimal.TryParse(row[21],NumberStyles.Float,CultureInfo.InvariantCulture,out var cost)&&cost>=0
                ?new LocalWorkbook.ProfitModel(cost,.29m,weight):null;
            result.Models[sku]=result.Models.TryGetValue(sku,out var previous)&&previous!=model?null:model;
        }
        if(!result.Models.Values.Any(model=>model!=null))throw new InvalidDataException("企微利润表没有有效成本记录。");

        decimal[] weights=[.3m,.5m,1,1.5m,2,3,4,5,6,7,8,9,10,11,13,15,17,20,25,30,40,50,60,70,80,90,100,125,150,decimal.MaxValue];
        // Freight tiers supplied for the online worksheet's U formula, stored in centavos.
        int[][] cents=[
          [685,695,715,735,745,865,875,885,895,905,925,935,945,965,1005,1025,1045,1065,1105,1125,1145,1185,1205,1225,1245,1265,1285,1285,1285,1285],
          [815,825,845,865,875,915,975,1025,1035,1045,1055,1065,1085,1105,1145,1165,1185,1205,1225,1245,1265,1285,1305,1325,1345,1365,1385,1405,1425,1425],
          [1295,1385,1445,1475,1505,1645,1785,1975,2595,2755,2945,3025,3825,4165,4255,4555,4895,5515,6455,6645,6835,7095,7555,8095,8465,9405,10745,12015,12745,16705],
          [1495,1615,1685,1715,1765,1915,2075,2285,2915,3165,3435,3525,4505,4855,4975,5295,5655,6435,7575,7605,7965,8465,9285,9905,9795,10835,12485,13895,14705,19335],
          [1695,1815,1905,1945,1985,2165,2335,2605,3335,3675,3925,4035,5195,5545,5685,6055,6405,7355,8545,8625,8975,11075,11075,11075,11075,12295,14045,15695,16655,21845],
          [1905,2045,2135,2175,2225,2435,2635,2925,3645,4085,4415,4535,5875,6235,6385,6815,7135,8275,9625,9715,10005,12335,12335,12335,12335,13695,15645,17485,18555,24345],
          [2165,2325,2445,2545,2555,2705,2925,3245,4085,4525,4935,5075,6585,6935,7095,7565,7935,9195,10685,10785,10795,13315,13315,13315,13315,14785,16885,18885,20035,26285]
        ];
        decimal[] minimums=[19,49,79,100,120,150,200];
        for(var i=0;i<minimums.Length;i++)
            result.Shipping.Add((minimums[i],weights.Zip(cents[i],(w,c)=>(w,c/100m)).ToArray()));
        return result;
    }
}
