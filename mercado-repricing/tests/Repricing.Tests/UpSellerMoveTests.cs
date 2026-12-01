using Repricing;
using Repricing.Move;
using System.Text.Json.Nodes;
namespace Repricing.Tests;
public class UpSellerMoveTests
{
 [Fact] public void AiKeywordsComeFromSourceTitle(){var words=UpSellerMove.TitleKeywords("20 Case Pokemon Magnético + 3 Suportes Reguláveis Para Tcg NW261009SA");Assert.NotEmpty(words);Assert.Contains("Case",words);Assert.DoesNotContain("Para",words);Assert.DoesNotContain("NW261009SA",words);Assert.True(words.Length<=5);}

 [Fact] public void WelcomeReplacementPreservesProductBody(){var body="Produto\nCaracterísticas\nObrigado por escolher este produto.";var original="Bem-vindo à Sany Internacional!\n\nTexto da loja. Agradecemos a sua confiança e apoio!\n\n"+body;Assert.Equal(Welcomes.Get("7")+"\n\n"+body,UpSellerMove.ReplaceWelcome(original,Welcomes.Get("7")));}
 [Fact] public void UnknownBoundaryIsNotGuessed()=>Assert.Throws<AppException>(()=>UpSellerMove.ReplaceWelcome("Descrição sem cabeçalho","Bem-vindo à loja!"));
 [Fact] public void ReplacingTargetWelcomeIsIdempotent(){var value=Welcomes.Get("7")+"\n\nProduto";Assert.Equal(value,UpSellerMove.ReplaceWelcome(value,Welcomes.Get("7")));}
 [Fact] public void RandomBarcodeHasValidChecksum(){for(int n=0;n<50;n++){var value=UpSellerMove.Barcode();Assert.Equal(13,value.Length);Assert.Equal(0,value.Select((c,i)=>(c-'0')*(i%2==0?1:3)).Sum()%10);}}
 [Fact] public void EightStoresHaveSeparateWelcomes(){Assert.Equal(8,Enumerable.Range(1,8).Select(n=>Welcomes.Get(n.ToString())).Distinct().Count());Assert.DoesNotContain("Meli店铺",Welcomes.Get("8"));Assert.Throws<AppException>(()=>Welcomes.Get("9"));}
 [Fact] public void ReadbackRejectsPriceDrift(){var before=JsonNode.Parse("""{"shopId":7,"state":"draft","familyName":"old","userProductList":[{"itemSku":"SKU","quantity":3,"name":"old","mainImage":"old|tail","upc":"1","itemList":[{"price":699,"description":"old","listingTypeId":"gold_special"}]}]}""")!;var expected=before.DeepClone();expected["familyName"]="AI";var u=expected["userProductList"]![0]!;u["mainImage"]="new|tail";u["itemList"]![0]!["description"]="new";u["itemList"]![0]!["listingTypeId"]="gold_pro";UpSellerMove.Verify(before,expected,expected);var bad=expected.DeepClone();bad["userProductList"]![0]!["itemList"]![0]!["price"]=1;Assert.Throws<AppException>(()=>UpSellerMove.Verify(before,bad,expected));}
}
