using Dsh.Llm;

namespace Dsh.Account;

/** Browser opener wrapper sharing the global override hook with Dsh.Llm OAuth flows. */
public static class BrowserLauncher
{
    public static Func<string, bool>? Override
    {
        get => OAuthBrowserLauncher.Override;
        set => OAuthBrowserLauncher.Override = value;
    }

    public static bool Open(string url) => OAuthBrowserLauncher.Open(url);
}
