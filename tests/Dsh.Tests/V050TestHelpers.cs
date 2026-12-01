namespace Dsh.Tests;

internal static class V050TestHelpers
{
    public static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(10, cancellationToken);
    }
}
