namespace Dsh.Org.Mesh;

public sealed record BidEvaluation(
    RfpBid Bid,
    double Score,
    double CapabilityMatchRatio,
    double ReputationScore,
    double LocalityBonus);

public sealed record RfpAwardResult(
    bool Awarded,
    GrantLease? Grant = null,
    IReadOnlyList<BidEvaluation>? RankedBids = null,
    string? RejectionReason = null);

/** Contract-Net RFP bidding and award coordinator using timed ClaimLeaseStore locks, multi-factor affinity matching (capabilities + verified receipts + Fabric locality), bounded DelegationDepth, and automatic parent quota reclamation. */
public sealed class ContractNetService(
    ClaimLeaseStore leases,
    VerificationMeshService verificationMesh,
    OrgOptions options,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TaskRfp> _rfps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RfpBid>> _bids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GrantLease> _grants = new(StringComparer.Ordinal);
    private readonly HashSet<string> _awardedRfps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OrgBudgetPolicy> _orgQuotaBalances = new(StringComparer.Ordinal);

    public void InitializeOrgQuota(string orgSlug, OrgBudgetPolicy quota)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orgSlug);
        ArgumentNullException.ThrowIfNull(quota);
        lock (_gate)
            _orgQuotaBalances[orgSlug] = quota;
    }

    public OrgBudgetPolicy? GetOrgQuota(string orgSlug)
    {
        lock (_gate)
            return _orgQuotaBalances.GetValueOrDefault(orgSlug);
    }

    public TaskRfp PublishRfp(
        string issuerOrgSlug,
        string taskTitle,
        IReadOnlyList<string> requiredCapabilities,
        OrgBudgetPolicy budget,
        int delegationDepth = 0,
        int? maxDelegationDepth = null,
        TimeSpan? ttl = null,
        string? preferredFabricSpaceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuerOrgSlug);
        ArgumentException.ThrowIfNullOrWhiteSpace(taskTitle);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentOutOfRangeException.ThrowIfNegative(delegationDepth);

        var maxDepth = maxDelegationDepth ?? options.MaxDelegationDepth;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxDepth, 0);
        if (delegationDepth >= maxDepth)
            throw new InvalidOperationException($"DelegationDepth {delegationDepth} reached limit {maxDepth}.");

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var expiresAt = now + (long)(ttl ?? TimeSpan.FromMinutes(10)).TotalMilliseconds;
        var rfp = new TaskRfp(
            $"rfp-{Guid.NewGuid():N}",
            issuerOrgSlug,
            taskTitle,
            requiredCapabilities,
            budget,
            delegationDepth,
            maxDepth,
            expiresAt,
            preferredFabricSpaceId);

        lock (_gate)
        {
            _rfps[rfp.RfpId] = rfp;
            _bids[rfp.RfpId] = [];
        }
        return rfp;
    }

    public RfpBid SubmitBid(
        string rfpId,
        string bidderOrgSlug,
        string bidderPubKey,
        IReadOnlyList<string> offeredCapabilities,
        double estimatedCostUsd,
        string? fabricEndpointId = null,
        string? fabricSpaceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rfpId);
        ArgumentException.ThrowIfNullOrWhiteSpace(bidderOrgSlug);
        if (estimatedCostUsd < 0 || double.IsNaN(estimatedCostUsd) || double.IsInfinity(estimatedCostUsd))
            throw new ArgumentOutOfRangeException(nameof(estimatedCostUsd), "Estimated cost must be finite and non-negative.");

        var bid = new RfpBid(
            $"bid-{Guid.NewGuid():N}",
            rfpId,
            bidderOrgSlug,
            bidderPubKey,
            offeredCapabilities,
            estimatedCostUsd,
            fabricEndpointId,
            fabricSpaceId);

        lock (_gate)
        {
            if (!_rfps.ContainsKey(rfpId))
                throw new KeyNotFoundException($"RFP '{rfpId}' was not found.");
            _bids[rfpId].Add(bid);
        }
        return bid;
    }

    public RfpAwardResult AwardBestBid(string rfpId, TimeSpan? leaseTtl = null)
    {
        TaskRfp rfp;
        List<RfpBid> bidsSnapshot;
        lock (_gate)
        {
            if (!_rfps.TryGetValue(rfpId, out rfp!))
                return new(false, RejectionReason: $"RFP '{rfpId}' was not found.");
            if (_awardedRfps.Contains(rfpId))
                return new(false, RejectionReason: $"RFP '{rfpId}' has already been awarded.");
            if (rfp.DelegationDepth >= rfp.MaxDelegationDepth)
                return new(false, RejectionReason: $"DelegationDepth {rfp.DelegationDepth} exceeded MaxDelegationDepth {rfp.MaxDelegationDepth}.");
            if (_clock.GetUtcNow().ToUnixTimeMilliseconds() > rfp.ExpiresAt)
                return new(false, RejectionReason: $"RFP '{rfpId}' has expired.");
            bidsSnapshot = [.. _bids.GetValueOrDefault(rfpId) ?? []];
        }

        if (bidsSnapshot.Count == 0)
            return new(false, RejectionReason: "No bids were submitted.");

        var ranked = bidsSnapshot
            .Select(bid => ScoreBid(rfp, bid))
            .OrderByDescending(eval => eval.Score)
            .ThenBy(eval => eval.Bid.EstimatedCostUsd)
            .ToList();

        var ttl = leaseTtl ?? TimeSpan.FromSeconds(Math.Max(10, options.DefaultLeaseTtlSeconds));
        lock (_gate)
        {
            if (_awardedRfps.Contains(rfpId))
                return new(false, RankedBids: ranked, RejectionReason: $"RFP '{rfpId}' has already been awarded.");

            foreach (var candidate in ranked)
            {
                if (candidate.CapabilityMatchRatio <= 0 && rfp.RequiredCapabilities.Count > 0)
                    continue;
                if (rfp.Budget.MaxCostUsd > 0 && candidate.Bid.EstimatedCostUsd > rfp.Budget.MaxCostUsd)
                    continue;

                if (_orgQuotaBalances.TryGetValue(rfp.IssuerOrgSlug, out var parentQuota)
                    && (parentQuota.MaxTokens < rfp.Budget.MaxTokens || parentQuota.MaxCostUsd < rfp.Budget.MaxCostUsd))
                {
                    return new(false, RankedBids: ranked, RejectionReason: "Parent organization lacks sufficient remaining quota.");
                }

                var leaseResult = leases.TryAcquire($"rfp:{rfp.RfpId}", candidate.Bid.BidderOrgSlug, ttl);
                if (!leaseResult.Acquired || leaseResult.Lease is null)
                    continue;

                if (_orgQuotaBalances.TryGetValue(rfp.IssuerOrgSlug, out parentQuota))
                {
                    _orgQuotaBalances[rfp.IssuerOrgSlug] = parentQuota with
                    {
                        MaxTokens = parentQuota.MaxTokens - rfp.Budget.MaxTokens,
                        MaxCostUsd = parentQuota.MaxCostUsd - rfp.Budget.MaxCostUsd,
                    };
                }

                var grant = new GrantLease(
                    $"grant-{Guid.NewGuid():N}",
                    rfp.RfpId,
                    rfp.IssuerOrgSlug,
                    candidate.Bid.BidderOrgSlug,
                    rfp.Budget,
                    new OrgBudgetPolicy(0, 0, 0),
                    leaseResult.Lease,
                    rfp.DelegationDepth + 1);
                _awardedRfps.Add(rfpId);
                _grants[grant.GrantId] = grant;
                return new(true, grant, ranked);
            }
        }

        return new(false, RankedBids: ranked, RejectionReason: "No eligible bidder could acquire the RFP lease.");
    }

    public GrantLease CompleteGrant(string grantId, long tokensConsumed, double costUsdConsumed)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokensConsumed);
        if (costUsdConsumed < 0 || double.IsNaN(costUsdConsumed) || double.IsInfinity(costUsdConsumed))
            throw new ArgumentOutOfRangeException(nameof(costUsdConsumed), "Consumed cost must be finite and non-negative.");

        lock (_gate)
        {
            if (!_grants.TryGetValue(grantId, out var grant))
                throw new KeyNotFoundException($"Grant '{grantId}' was not found.");
            if (grant.Reclaimed)
                return grant;
            var updated = grant with
            {
                ConsumedBudget = new OrgBudgetPolicy(
                    Math.Min(grant.AllocatedBudget.MaxTokens, tokensConsumed),
                    Math.Min(grant.AllocatedBudget.MaxCostUsd, costUsdConsumed),
                    grant.ConsumedBudget.MaxDurationMs),
            };
            _grants[grantId] = updated;
            return ReclaimGrantLocked(updated);
        }
    }

    public int ReclaimExpiredGrants()
    {
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var reclaimedCount = 0;
        lock (_gate)
        {
            foreach (var grant in _grants.Values.Where(g => !g.Reclaimed && g.Lease.ExpiresAt <= now).ToList())
            {
                ReclaimGrantLocked(grant);
                reclaimedCount++;
            }
        }
        return reclaimedCount;
    }

    private GrantLease ReclaimGrantLocked(GrantLease grant)
    {
        if (grant.Reclaimed)
            return grant;

        leases.Release(grant.Lease.ResourceKey, grant.Lease.HolderId, grant.Lease.LeaseToken);
        var unspentTokens = Math.Max(0, grant.AllocatedBudget.MaxTokens - grant.ConsumedBudget.MaxTokens);
        var unspentCost = Math.Max(0, grant.AllocatedBudget.MaxCostUsd - grant.ConsumedBudget.MaxCostUsd);
        if (_orgQuotaBalances.TryGetValue(grant.ParentOrgSlug, out var parentQuota))
        {
            _orgQuotaBalances[grant.ParentOrgSlug] = parentQuota with
            {
                MaxTokens = parentQuota.MaxTokens + unspentTokens,
                MaxCostUsd = parentQuota.MaxCostUsd + unspentCost,
            };
        }

        var reclaimed = grant with { Reclaimed = true };
        _grants[grant.GrantId] = reclaimed;
        return reclaimed;
    }

    private BidEvaluation ScoreBid(TaskRfp rfp, RfpBid bid)
    {
        var required = rfp.RequiredCapabilities;
        var matched = required.Count == 0
            ? 1.0
            : (double)required.Count(req => bid.OfferedCapabilities.Any(cap => string.Equals(cap, req, StringComparison.OrdinalIgnoreCase))) / required.Count;

        var rep = verificationMesh.GetOrgReputation(bid.BidderOrgSlug);
        var reputationScore = rep.PassRate * Math.Min(1.0, 0.5 + rep.TotalReceipts * 0.1);

        var localityBonus = 0.0;
        if (!string.IsNullOrWhiteSpace(rfp.PreferredFabricSpaceId)
            && string.Equals(rfp.PreferredFabricSpaceId, bid.FabricSpaceId, StringComparison.Ordinal))
        {
            localityBonus = 0.25;
        }
        else if (!string.IsNullOrWhiteSpace(bid.FabricEndpointId))
        {
            localityBonus = 0.10;
        }

        var costFactor = rfp.Budget.MaxCostUsd > 0
            ? Math.Max(0, 1.0 - (bid.EstimatedCostUsd / rfp.Budget.MaxCostUsd)) * 0.15
            : 0.0;

        var total = (matched * 0.50) + (reputationScore * 0.25) + localityBonus + costFactor;
        return new BidEvaluation(bid, total, matched, reputationScore, localityBonus);
    }
}
