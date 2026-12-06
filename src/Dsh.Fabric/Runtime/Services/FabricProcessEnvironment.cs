using System.Collections;
using System.Text.RegularExpressions;

namespace Dsh.Fabric.Runtime.Services;

/** Strips sensitive credential variables, host `DSH_*` variables, and hosted MSBuild locator overrides from child processes. */
internal static partial class FabricProcessEnvironment
{
    private const string DshEnvPrefix = "DSH_";

    private static readonly HashSet<string> HostedMsBuildEnvNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MSBUILD_EXE_PATH",
        "MSBuildSDKsPath",
        "MSBUILD_SDK_RESOLVER_CLI_DIR",
        "MSBuildExtensionsPath",
    };

    [GeneratedRegex("KEY|PASSWORD|SECRET|TOKEN", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveEnvPattern();

    public static bool ShouldScrub(string name)
        => SensitiveEnvPattern().IsMatch(name)
           || HostedMsBuildEnvNames.Contains(name)
           || name.StartsWith(DshEnvPrefix, StringComparison.OrdinalIgnoreCase);

    public static void Scrub(IDictionary<string, string?> environment)
    {
        var toRemove = environment.Keys.Where(ShouldScrub).ToList();
        foreach (var key in toRemove)
            environment.Remove(key);
    }

    public static IReadOnlyDictionary<string, string?> BuildPtyRemovalOverrides()
    {
        var overrides = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && ShouldScrub(key))
                overrides[key] = null;
        }
        return overrides;
    }
}
