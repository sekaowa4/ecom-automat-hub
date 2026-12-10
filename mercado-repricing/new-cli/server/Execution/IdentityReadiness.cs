namespace Repricing.Execution;

public static class IdentityReadiness
{
    public static readonly TimeSpan Timeout=TimeSpan.FromSeconds(100);
    public static readonly TimeSpan PollInterval=TimeSpan.FromMilliseconds(500);

    public static async Task<T> WaitAsync<T>(
        Func<CancellationToken,Task<T>> read,
        Func<T,bool> isReady,
        string timeoutMessage,
        CancellationToken cancellationToken,
        TimeSpan? timeout=null,
        TimeSpan? pollInterval=null)
    {
        using var bounded=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(timeout??Timeout);
        try
        {
            while(true)
            {
                var value=await read(bounded.Token);
                if(isReady(value))return value;
                await Task.Delay(pollInterval??PollInterval,bounded.Token);
            }
        }
        catch(OperationCanceledException) when(!cancellationToken.IsCancellationRequested&&bounded.IsCancellationRequested)
        {
            throw new AppException(timeoutMessage,409);
        }
    }
}
