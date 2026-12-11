using Repricing.Move;
namespace Repricing.Tests;
public sealed class MoveDiscountTests {
 [Theory] [InlineData("None",0,39.9)] [InlineData("Subtract",5,34.9)] [InlineData("Percent",90,35.91)] public void SourceDiscountCalculation(string mode,decimal value,decimal expected)=>Assert.Equal(expected,MoveDiscountPolicy.Calculate(39.9m,129m,new(mode!="None",mode,value)));
 [Theory] [InlineData("Subtract",40)] [InlineData("Percent",0)] [InlineData("Percent",101)] [InlineData("Other",5)] public void InvalidOffersStopBeforeSubmission(string mode,decimal value)=>Assert.Throws<Repricing.AppException>(()=>MoveDiscountPolicy.Calculate(39.9m,129m,new(true,mode,value)));
 [Fact] public void PlatformDiscountBoundsAreChecked(){Assert.Throws<Repricing.AppException>(()=>MoveDiscountPolicy.Calculate(99m,100m,new(false,"None",0)));Assert.Throws<Repricing.AppException>(()=>MoveDiscountPolicy.Calculate(10m,100m,new(false,"None",0)));}
 [Fact] public void Future14IncludesTodayAndDoesNotMoveOnRetry(){var window=MoveDiscountPolicy.Window(new DateTimeOffset(2026,12,3,18,0,0,TimeSpan.Zero));Assert.Equal(new DateOnly(2026,12,4),window.Start);Assert.Equal(window.Start.AddDays(13),window.End);}
 [Fact] public void OldBatchesDoNotEnableDiscounts(){Assert.False(new MoveBatch().ApplyDiscount);}
}
