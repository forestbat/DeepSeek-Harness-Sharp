using Dsh.Boot;
using Dsh.Runtime;

namespace Dsh.Federation.Core;

/** Resolves the active HarnessHome from explicit override, context props, DshPaths, or environment defaults. */
public static class FederationHome
{
    public static HarnessHome Resolve(Context? ctx = null, HarnessHome? explicitHome = null)
    {
        if (explicitHome is not null)
            return explicitHome;
        if (ctx?.GetProp("harnessOptions") is HarnessOptions options)
            return options.Home;
        if (ctx is not null && DshPaths.FromContext(ctx) is { } paths)
            return new HarnessHome(paths.Root);
        return HarnessHome.Resolve();
    }
}
