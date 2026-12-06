using System.Text.Json.Serialization;

namespace Dsh.Software;

public enum SoftwareLabel
{
    Installed,
    Outdated,
    Applied,
    Missing,
    New,
    Available,
    Failed,
    Drifted,
    NotApplicable,
}

public enum SoftwareOwnership
{
    Managed,
    Adoptable,
    External,
}

public enum SoftwareItemKind
{
    Tool,
    Config,
}

public enum SoftwarePlanAction
{
    Install,
    Update,
    Apply,
    Revert,
}

public enum NativeStepKind
{
    None,
    FetchRelease,
    FsWrite,
    FsBlock,
    FsBlockRemove,
    FsJsonSet,
    FsYamlSet,
    FsIniSet,
    FsLine,
    FsLink,
    FsKeep,
    FsRestore,
    AptRefresh,
}

public sealed record NativeStepSpec(
    NativeStepKind Kind,
    IReadOnlyDictionary<string, string> Params,
    IReadOnlyList<string>? Bins = null,
    bool Portable = false);

public sealed record SoftwareRoute(
    int Entry,
    string Via,
    string Scope,
    string Key);

public sealed record SoftwareItemStatus(
    string Id,
    string Kind,
    string Category,
    string Label,
    bool Present,
    string? Version = null,
    [property: JsonPropertyName("method_version")] string? MethodVersion = null,
    string? Ownership = null,
    string? Path = null,
    bool Desired = false,
    bool Seen = false,
    string? Via = null,
    string? Scope = null,
    SoftwareRoute? Route = null,
    string? Latest = null,
    [property: JsonPropertyName("latest_error")] string? LatestError = null,
    string? Reason = null,
    [property: JsonPropertyName("last_error")] string? LastError = null);

public sealed record SoftwarePlanStep(
    string Label,
    string? Cmd = null,
    string? CheckCmd = null,
    string? OnlyIfCmd = null,
    string? StepKey = null,
    bool AsRoot = false,
    NativeStepSpec? NativeCheck = null,
    NativeStepSpec? NativeApply = null,
    NativeStepSpec? NativeRevert = null);

public sealed record SoftwarePlanUnit(
    string Id,
    string Kind,
    string Action,
    string Via,
    string Scope,
    IReadOnlyList<SoftwarePlanStep> Steps,
    IReadOnlyList<string> Deps,
    string Reason,
    IReadOnlyList<string>? Lanes = null,
    string? RouteId = null,
    string? EntryKey = null,
    string? ExpectedVersion = null);

public sealed record SoftwareSkippedItem(
    string Id,
    string Reason);

public sealed record SoftwareLowSpace(
    string Dir,
    [property: JsonPropertyName("free_bytes")] ulong FreeBytes);

public sealed record SoftwarePlan(
    IReadOnlyList<SoftwarePlanUnit> Units,
    IReadOnlyList<SoftwareSkippedItem> Skipped,
    [property: JsonPropertyName("needs_sudo")] bool NeedsSudo,
    [property: JsonPropertyName("low_space")] IReadOnlyList<SoftwareLowSpace>? LowSpace = null);

public sealed record SoftwareFactsSnapshot(
    string Os,
    [property: JsonPropertyName("distro_id")] string DistroId,
    [property: JsonPropertyName("distro_name")] string DistroName,
    string Arch,
    bool Wsl,
    [property: JsonPropertyName("user_mode")] bool UserMode);

public sealed record SoftwarePathDir(
    string Dir,
    bool Exists);

public sealed record SoftwareDoctor(
    string EngineVersion,
    SoftwareFactsSnapshot Facts,
    IReadOnlyList<SoftwarePathDir> Path,
    IReadOnlyList<string> Warnings,
    string StateDir,
    string ConfigDir);

public sealed record SoftwareCatalogItem(
    string? Desc = null,
    string? Category = null);

public sealed record SoftwareCatalogBundle(
    string? Name = null,
    string? Desc = null,
    IReadOnlyList<string>? Items = null,
    IReadOnlyList<string>? Bundles = null);

public sealed record SoftwareCatalogSummary(
    IReadOnlyDictionary<string, SoftwareCatalogItem>? Tools = null,
    IReadOnlyDictionary<string, SoftwareCatalogItem>? Configs = null,
    IReadOnlyDictionary<string, SoftwareCatalogBundle>? Bundles = null);

public sealed record SoftwareProbeOut(
    string Cmd,
    int Exit,
    string Output);

public sealed record SoftwareExplain(
    SoftwareItemStatus Item,
    string? Desc = null,
    SoftwareProbeOut? Detect = null,
    SoftwarePlan? Plan = null);

public sealed record SoftwareRunEvent(
    string Event,
    int? Index = null,
    string? Id = null,
    string? Action = null,
    string? Via = null,
    string? Scope = null,
    string? Line = null,
    string? Outcome = null,
    string? Version = null,
    string? Error = null,
    string? Needs = null,
    double? Seconds = null,
    string? Message = null,
    string? Code = null,
    int? Ok = null,
    int? Total = null,
    IReadOnlyList<SoftwarePlanUnit>? Units = null,
    IReadOnlyList<SoftwareSkippedItem>? Skipped = null,
    [property: JsonPropertyName("needs_sudo")] bool? NeedsSudo = null);

public sealed record SoftwareRunSummary(
    string RunId,
    bool Succeeded,
    bool Cancelled,
    int Ok,
    int Total,
    int Failed,
    IReadOnlyList<SoftwareRunEvent> Events);

public sealed record SoftwareSnapshotItem(
    SoftwareItemStatus Status,
    string? Description,
    IReadOnlyList<string> Bundles,
    bool IsRecommended);

public sealed record SoftwareSnapshot(
    bool Available,
    bool PlatformSupported,
    string EngineVersion,
    IReadOnlyList<SoftwareSnapshotItem> Items);

public sealed class SoftwareCommandException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
