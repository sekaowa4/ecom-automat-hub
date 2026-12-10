using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
namespace Repricing.Dashboard;

// Read saved formula values only; never recalculate or modify operational workbooks.
public static class LocalWorkbook
{
    static readonly XNamespace Ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    public static Dictionary<string,string>[] Rows(string path,string? sheetName=null)
    {
        using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);using var zip=new ZipArchive(file,ZipArchiveMode.Read);
        XDocument Read(string name){using var stream=(zip.GetEntry(name)??throw new InvalidDataException("工作簿结构不完整。")).Open();return XDocument.Load(stream);}
        var strings=zip.GetEntry("xl/sharedStrings.xml")!=null?Read("xl/sharedStrings.xml").Descendants(Ns+"si").Select(s=>string.Concat(s.Descendants(Ns+"t").Select(t=>t.Value))).ToArray():[];
        var sheets=Read("xl/workbook.xml").Descendants(Ns+"sheet");var sheet=sheetName==null?sheets.First():sheets.SingleOrDefault(s=>(string?)s.Attribute("name")==sheetName)??throw new InvalidDataException("利润表缺少 Meli 工作表。");
        var id=(string?)sheet.Attribute(XName.Get("id","http://schemas.openxmlformats.org/officeDocument/2006/relationships"));
        var target=(string?)Read("xl/_rels/workbook.xml.rels").Root!.Elements().Single(r=>(string?)r.Attribute("Id")==id).Attribute("Target")??throw new InvalidDataException();
        var name=target.StartsWith('/')?target.TrimStart('/') : "xl/"+target;
        return Read(name).Descendants(Ns+"row").Select(r=>r.Elements(Ns+"c").ToDictionary(c=>new string(((string?)c.Attribute("r")??"").TakeWhile(char.IsLetter).ToArray()),c=>{
            var value=c.Element(Ns+"v")?.Value??"";var type=(string?)c.Attribute("t");
            if(type=="s"&&value!="")return int.TryParse(value,NumberStyles.Integer,CultureInfo.InvariantCulture,out var index)&&index>=0&&index<strings.Length?strings[index].Trim():throw new InvalidDataException("工作簿字符串索引损坏。");
            return (type=="inlineStr"?string.Concat(c.Descendants(Ns+"t").Select(t=>t.Value)):value).Trim();
        })).ToArray();
    }
    public static Dictionary<string,string> Categories(string path)
    {
        var rows=Rows(path);var header=Array.FindIndex(rows,r=>r.ContainsValue("SKU")&&r.ContainsValue("产品定义"));
        if(header<0)throw new InvalidDataException("分类表缺少 SKU、产品定义列。");
        var sku=rows[header].First(v=>v.Value=="SKU").Key;var category=rows[header].First(v=>v.Value=="产品定义").Key;
        return rows.Skip(header+1).Where(r=>r.GetValueOrDefault(sku,"")!="").GroupBy(r=>r[sku].ToUpperInvariant()).ToDictionary(g=>g.Key,g=>{
            var values=g.Select(r=>r.GetValueOrDefault(category,"").ToUpperInvariant()).Where(v=>v!="").Distinct().ToArray();return values.Length==1&&values[0] is "A" or "B" or "KA" or "P"?values[0]:"未分类";
        });
    }
    public sealed record ProfitModel(decimal FixedCost,decimal Fees,decimal Weight);
    public sealed class ProfitMargins:Dictionary<string,decimal?>
    {
        public Dictionary<string,ProfitModel?> Models {get;}=[];
        public List<(decimal Minimum,(decimal Weight,decimal Cost)[] Bands)> Shipping {get;}=[];
    }
    public static decimal? MarginAt(IReadOnlyDictionary<string,decimal?> margins,string sku,decimal price)
    {
        if(margins is not ProfitMargins source)return margins.GetValueOrDefault(sku);
        if(price<=0||!source.Models.TryGetValue(sku,out var model)||model==null)return null;
        var band=source.Shipping.LastOrDefault(b=>price>=b.Minimum);
        decimal shipping=0;
        if(band.Bands!=null){var match=band.Bands.FirstOrDefault(b=>model.Weight<=b.Weight);if(match==default)return null;shipping=match.Cost;}
        return (price*(1-model.Fees)-model.FixedCost-shipping)/price;
    }
    public static Dictionary<string,decimal?> Margins(string path)=>Rows(path,"利润表-Meli").Where(r=>r.GetValueOrDefault("C","") is not "" and not "SKU").GroupBy(r=>r["C"].ToUpperInvariant()).ToDictionary(g=>g.Key,g=>{var values=g.Select(r=>decimal.TryParse(r.GetValueOrDefault("AB"),NumberStyles.Float,CultureInfo.InvariantCulture,out var n)?(decimal?)n:null).Distinct().ToArray();return values.Length==1?values[0]:null;});
    public static Dictionary<string,decimal?> PricingMargins(string path)
    {
        var rows=Rows(path,"利润表-Meli");var header=rows.FirstOrDefault(r=>r.ContainsValue("SKU")&&r.Values.Any(v=>v.Contains("Meli毛利率")))??throw new InvalidDataException("利润表缺少 Meli 字段。");
        string Column(string label)=>header.Single(p=>p.Value.Replace("\n","").Replace(" ","").Contains(label)).Key;
        var skuCol=Column("SKU");var priceCol=Column("Meli平台售价");var marginCol=Column("Meli毛利率");
        // This model is validated against the workbook's fixed-cost plus proportional-fee layout.
        if(header.GetValueOrDefault("V")?.Replace(" ","")!="总产品成本BL")throw new InvalidDataException("利润表成本结构已变化，需核对公式后再估算。");
        var result=new ProfitMargins();
        using(var zip=ZipFile.OpenRead(path))
        {
            var formulas=zip.Entries.Where(e=>e.FullName.StartsWith("xl/worksheets/")&&e.FullName.EndsWith(".xml")).SelectMany(e=>{using var s=e.Open();return XDocument.Load(s).Descendants(Ns+"f").Select(f=>f.Value).ToArray();});
            var shipping=formulas.FirstOrDefault(f=>f.Contains("Y2>=19")&&f.Contains("K2<=0.3"))??throw new InvalidDataException("利润表缺少可核验运费公式。");
            foreach(System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(shipping,@"Y2>=(\d+).*?_xlfn\.IFS\(([^)]*)\)"))
            {
                var bands=System.Text.RegularExpressions.Regex.Matches(match.Groups[2].Value,@"K2(<=|>)([\d.]+),([\d.]+)").Select(m=>(m.Groups[1].Value==">"?decimal.MaxValue:decimal.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture),decimal.Parse(m.Groups[3].Value,CultureInfo.InvariantCulture))).ToArray();
                result.Shipping.Add((decimal.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture),bands));
            }
            if(result.Shipping.Count!=7)throw new InvalidDataException("利润表运费区间不完整。");
        }
        decimal? Number(Dictionary<string,string> row,string col)=>decimal.TryParse(row.GetValueOrDefault(col),NumberStyles.Float,CultureInfo.InvariantCulture,out var n)?n:null;
        foreach(var group in rows.Where(r=>r.GetValueOrDefault(skuCol,"") is not "" and not "SKU").GroupBy(r=>r[skuCol].Trim().ToUpperInvariant()))
        {
            var models=group.Select(r=>{var price=Number(r,priceCol);var fixedCost=Number(r,"V");var weight=Number(r,"K");var fees=new[]{"S","T","X"}.Select(col=>Number(r,col)).ToArray();return price>0&&fixedCost>=0&&weight>=0&&fees.All(v=>v!=null)?new ProfitModel(fixedCost.Value,fees.Sum(v=>v!.Value)/price.Value,weight.Value):null;}).Distinct().ToArray();
            result.Models[group.Key]=models.Length==1?models[0]:null;
            var values=group.Select(r=>Number(r,marginCol)).Distinct().ToArray();result[group.Key]=values.Length==1?values[0]:null;
        }
        return result;
    }
}
