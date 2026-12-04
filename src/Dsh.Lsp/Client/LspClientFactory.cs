using Dsh.Lsp.Catalog;

namespace Dsh.Lsp.Client;

public static class LspClientFactory
{
    public static async Task<LspClientSession> StartAsync(
        LanguageServerProfile profile,
        LspClientOptions options,
        CancellationToken cancellationToken = default)
    {
        var failures = new List<string>();
        foreach (var launch in profile.Servers)
        {
            if (!launch.IsAvailable())
            {
                failures.Add($"{launch.Executable}: not found. {launch.InstallHint}");
                continue;
            }

            LspStartedServer? started = null;
            try
            {
                started = LspServerProcess.Start(launch, options.RootPath, options.RequestTimeout);
                var session = new LspClientSession(started.Connection, options, started.StandardError);
                await session.InitializeAsync(cancellationToken).ConfigureAwait(false);
                return session;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                var reason = error.Message;
                if (started is not null)
                {
                    await started.Connection.DisposeAsync().ConfigureAwait(false);
                    reason = Reason(reason, await ServerErrorAsync(started.StandardError).ConfigureAwait(false));
                }
                failures.Add($"{launch.Executable}: {reason}");
            }
        }

        throw new LspServerLaunchException(
            $"no usable language server for {profile.DisplayName}. {string.Join(" | ", failures)}");
    }

    /** 服务器自己说的话最有用: 通常只有它知道为什么起不来。 */
    private static string Reason(string reason, string serverError)
        => string.IsNullOrWhiteSpace(serverError) ? reason : $"{reason}: {serverError}";

    private static async Task<string> ServerErrorAsync(Task<string> standardError)
    {
        try
        {
            var text = await standardError.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var tail = text.Trim();
            return tail.Length > 500 ? tail[^500..] : tail;
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException)
        {
            return string.Empty;
        }
    }
}
