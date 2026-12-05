using Dsh.Plugins;

namespace Dsh.Software;

/** Plugin configuration for the built-in native software manager (bound from plugins."@deepseek-ai/dsh-software"). */
[DshPluginSettings]
public sealed record SoftwareOptions
{
    public const int DefaultStepTimeoutSeconds = 1800;
    public const int DefaultRetries = 2;
    public const int DefaultJobs = 4;

    [DshPluginSettings(Name = "catalogOverlayPaths")]
    public List<string>? CatalogOverlayPaths { get; init; }

    [DshPluginSettings(Name = "stepTimeoutSeconds")]
    public int? StepTimeoutSeconds { get; init; }

    [DshPluginSettings(Name = "retries")]
    public int? Retries { get; init; }

    [DshPluginSettings(Name = "jobs")]
    public int? Jobs { get; init; }

    [DshPluginSettings(Name = "stateDirectory")]
    public string? StateDirectory { get; init; }

    [DshPluginSettings(Name = "userMode")]
    public bool UserMode { get; init; } = true;
}
