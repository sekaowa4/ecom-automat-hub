using Repricing.Execution;

namespace Repricing.Tests;

public class IdentityReadinessTests
{
    [Fact]
    public async Task IdentityThatNeverBecomesReadyStopsAsNeedsReviewNotNetworkRetry()
    {
        var error=await Assert.ThrowsAsync<AppException>(()=>IdentityReadiness.WaitAsync(
            _=>Task.FromResult(false),
            ready=>ready,
            "商品身份未能独立核验；未提交价格。",
            CancellationToken.None,
            timeout:TimeSpan.FromMilliseconds(25),
            pollInterval:TimeSpan.FromMilliseconds(1)));

        Assert.Contains("身份",error.Message,StringComparison.Ordinal);
        Assert.Null(TransientRetry.FromException(error));
    }

    [Fact]
    public async Task IdentityWaitReturnsAsSoonAsPageIsReady()
    {
        var reads=0;
        var result=await IdentityReadiness.WaitAsync(
            _=>Task.FromResult(++reads>=3),
            ready=>ready,
            "商品身份未能独立核验；未提交价格。",
            CancellationToken.None,
            timeout:TimeSpan.FromSeconds(1),
            pollInterval:TimeSpan.FromMilliseconds(1));

        Assert.True(result);
        Assert.Equal(3,reads);
    }
}
