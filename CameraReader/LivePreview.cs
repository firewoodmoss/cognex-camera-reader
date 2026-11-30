namespace CameraReader;

internal static class LivePreview
{
    public static async Task RunAsync(Func<CancellationToken, Task<byte[]>> read,
        Action<byte[], bool> show, Action<Exception> reportError, bool retry, TimeSpan interval,
        TimeSpan retryInterval, CancellationToken token)
    {
        byte[]? previous = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                TimeSpan delay = interval;
                try
                {
                    byte[] frame = await read(token);
                    token.ThrowIfCancellationRequested();
                    bool changed = previous is null || !frame.AsSpan().SequenceEqual(previous);
                    show(frame, changed);
                    if (changed)
                        previous = frame;
                }
                catch (Exception error) when (error is IOException or InvalidDataException
                    or TimeoutException or ArgumentException or UnauthorizedAccessException)
                {
                    token.ThrowIfCancellationRequested();
                    reportError(error);
                    if (!retry || error is ArgumentException or UnauthorizedAccessException)
                        return;
                    delay = retryInterval;
                }
                await Task.Delay(delay, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}
