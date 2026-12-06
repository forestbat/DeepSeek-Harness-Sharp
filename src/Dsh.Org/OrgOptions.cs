using Dsh.Plugins;

namespace Dsh.Org;

[DshPluginSettings]
public sealed record OrgOptions
{
    /// <summary>Default maximum token budget allocated per workflow run.</summary>
    public long DefaultTokenBudget { get; init; } = 200000;

    /// <summary>Default maximum cost budget in USD allocated per workflow run.</summary>
    public double DefaultCostBudgetUsd { get; init; } = 5.0;

    /// <summary>Default maximum wall-clock duration in seconds per workflow run.</summary>
    public int DefaultDurationBudgetSeconds { get; init; } = 1800;

    /// <summary>Maximum allowed recursive delegation depth across organizations.</summary>
    public int MaxDelegationDepth { get; init; } = 4;

    /// <summary>Default TTL in seconds for atomic task claim leases.</summary>
    public int DefaultLeaseTtlSeconds { get; init; } = 300;

    /// <summary>Relative directory under HarnessHome used to store Org packs and lease state.</summary>
    public string OrgsDirectory { get; init; } = "orgs";
}
