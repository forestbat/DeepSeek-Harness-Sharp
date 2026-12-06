using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Board;
using Dsh.Collab;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Llm;
using Dsh.Org;
using Dsh.Org.Mesh;
using Dsh.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests.Federation;

public sealed class OrgWorkflowAndMeshTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("org-workflow-mesh");

    public void Dispose() => TempTree.Delete(_root);

    private static OrgPack CreateSampleOrg(AgentId captainAgent, AgentId workerAgent, AgentId directorAgent) => new(
        OrgId: "org-alpha",
        Slug: "alpha-eng",
        Name: "Alpha Engineering",
        Version: "1.0.0",
        Description: "Modular engineering organization",
        Roles:
        [
            new RoleContract("director", "Director", "Top-level escalation", ["governance"], ["org_pack_load"], new PermissionScope(), directorAgent),
            new RoleContract("squad-captain", "Squad Captain", "Triages and routes squad tasks", ["routing"], ["squad_dispatch"], new PermissionScope(), captainAgent),
            new RoleContract("coder", "Implementer", "Writes code", ["csharp"], ["edit"], new PermissionScope(AllowWrite: true), workerAgent),
        ],
        Squads:
        [
            new SquadCard("build-squad", "Build Squad", "squad-captain", "Implements and verifies patches", ["coder"]),
        ],
        Workflows:
        [
            new StageWorkflowTemplate(
                "feature-flow",
                "Feature Pipeline",
                "design",
                [
                    new StageDefinition("design", "squad-captain", "Produce design brief", NextStage: "implement", BlockedEscalationTarget: "director"),
                    new StageDefinition("implement", "coder", "Implement feature", NextStage: "review", ReworkStage: "design", BlockedEscalationTarget: "director", RequiresConfirmation: true),
                    new StageDefinition("review", "squad-captain", "Verify deliverable", NextStage: null, ReworkStage: "implement"),
                ]),
        ],
        ChainOfCommand: new ChainOfCommand(
            "director",
            new Dictionary<string, string>
            {
                ["coder"] = "squad-captain",
                ["squad-captain"] = "director",
            }),
        DefaultBudget: new OrgBudgetPolicy(10_000, 2.0, 600_000));

    [Fact]
    public async Task SquadRouter_WakesOnlyCaptainFirstAndRecordsStructuredEvaluation()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var bus = new AgentMessageBus(ctx);

        var captainId = AgentId.Create("agent-captain");
        var workerId = AgentId.Create("agent-worker");
        var directorId = AgentId.Create("agent-director");
        var org = CreateSampleOrg(captainId, workerId, directorId);

        // OrgPack survives source-generated JSON serialization cleanly.
        var packJson = JsonSerializer.Serialize(org, OrgJsonContext.Default.OrgPack);
        var roundTrippedOrg = JsonSerializer.Deserialize(packJson, OrgJsonContext.Default.OrgPack)!;

        var router = new SquadRouter(ctx);
        var dispatch = await router.DispatchToCaptainAsync(roundTrippedOrg, "build-squad", "Implement lease store", cancellationToken: ct);
        Assert.Equal([captainId], dispatch.WokenAgents);
        Assert.Empty(bus.PeekOffline(workerId));
        Assert.Single(bus.PeekOffline(captainId));

        var eval = new SquadEvaluation("eval-1", "build-squad", SquadDispatchDecision.Dispatch, "coder", "Ready for implementation");
        var memberDispatch = await router.ApplyEvaluationAsync(roundTrippedOrg, eval, "Implement lease store", ct);
        Assert.Equal([workerId], memberDispatch.WokenAgents);
        Assert.Single(bus.PeekOffline(workerId));
        Assert.Single(router.Evaluations);
    }

    [Fact]
    public void StageWorkflowEngine_SupportsOverridesAncestryBlockedChannelConfirmationAndBudgetBreakers()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var org = CreateSampleOrg(AgentId.Create("c"), AgentId.Create("w"), AgentId.Create("d"));
        var engine = new StageWorkflowEngine(new OrgOptions(), clock);

        var escalations = new List<BlockedEscalation>();
        engine.BlockedEscalated += e => escalations.Add(e);

        var rootAncestry = new GoalAncestry([new GoalAncestryNode("g-0", "Ship v0.5.0", null, "root-org", 0)]);
        var run = engine.StartRun("proj-1", org, "feature-flow", rootAncestry.Append("g-1", "Build Federation", org.Slug));

        // Copy-on-write per-project override leaves base template intact.
        engine.ApplyProjectOverride(run.RunId, new StageOverride("design", Instructions: "Custom project design brief"));
        Assert.Equal("Custom project design brief", engine.ResolveEffectiveStage(run.RunId, "design").Instructions);
        Assert.Equal("Produce design brief", org.FindWorkflow("feature-flow")!.Stages[0].Instructions);

        var brief = engine.BuildCurrentBrief(run.RunId);
        Assert.Contains("Ship v0.5.0 -> alpha-eng:Build Federation", brief, StringComparison.Ordinal);

        var step1 = engine.AdvanceStage(run.RunId, StageOutcome.Advance, "Design approved", tokensDelta: 1000, costUsdDelta: 0.2);
        Assert.Equal("implement", step1.NextStageId);
        Assert.Equal(WorkflowRunStatus.Running, step1.Status);

        // ConfirmationGate requires confirmation at exact revision and rejects stale revisions.
        var step2 = engine.AdvanceStage(run.RunId, StageOutcome.Advance, "Patch implemented", ["patch.diff"], tokensDelta: 2000, costUsdDelta: 0.3);
        Assert.Equal(WorkflowRunStatus.AwaitingConfirmation, step2.Status);
        var confirmReq = step2.ConfirmationRequest!;

        Assert.False(engine.ConfirmStage(run.RunId, confirmReq.ExpectedRevision - 1, "owner", "idem-1").Accepted);
        var confirmed = engine.ConfirmStage(run.RunId, confirmReq.ExpectedRevision, "owner", "idem-1");
        Assert.True(confirmed.Accepted);
        Assert.False(confirmed.IdempotentReplay);
        Assert.True(engine.ConfirmStage(run.RunId, confirmReq.ExpectedRevision, "owner", "idem-1").IdempotentReplay);

        var step3 = engine.AdvanceStage(run.RunId, StageOutcome.Advance, "Confirmed", tokensDelta: 500);
        Assert.Equal("review", step3.NextStageId);

        // Blocked outcome routes via explicit separate escalation channel.
        var blockedStep = engine.AdvanceStage(run.RunId, StageOutcome.Blocked, "Blocked on dependency", blockedReason: "Missing API key");
        Assert.Equal(WorkflowRunStatus.Blocked, blockedStep.Status);
        var esc = Assert.Single(escalations);
        Assert.Equal("director", esc.TargetRoleSlug);
        Assert.Equal("Missing API key", esc.Reason);

        // Budget circuit breaker trips on token overrun.
        var budgetRun = engine.StartRun("proj-2", org, "feature-flow", rootAncestry, new OrgBudgetPolicy(500, 1.0, 60_000));
        var tripped = engine.AdvanceStage(budgetRun.RunId, StageOutcome.Advance, "Too large", tokensDelta: 900);
        Assert.Equal(WorkflowRunStatus.BudgetExceeded, tripped.Status);
        Assert.True(engine.GetRun(budgetRun.RunId)!.CircuitBreakerTripped);
    }

    [Fact]
    public async Task ClaimLeaseStoreAndRoutineCoordinator_HandleConflictsTtlExpiryAndConcurrencyPolicies()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var leaseFile = Path.Combine(_root, "leases.json");
        var store = new ClaimLeaseStore(clock, leaseFile);

        var first = store.TryAcquire("task:1", "holder-a", TimeSpan.FromSeconds(30));
        Assert.True(first.Acquired);

        var conflict = store.TryAcquire("task:1", "holder-b", TimeSpan.FromSeconds(30));
        Assert.False(conflict.Acquired);
        Assert.Equal("holder-a", conflict.ExistingHolder?.HolderId);

        clock.Advance(TimeSpan.FromSeconds(31));
        var afterExpiry = store.TryAcquire("task:1", "holder-b", TimeSpan.FromSeconds(30));
        Assert.True(afterExpiry.Acquired);
        Assert.True(store.Release("task:1", "holder-b", afterExpiry.Lease!.LeaseToken));

        // RoutineCoordinator Skip / Coalesce / Queue + IdempotencyKey
        var coordinator = new RoutineCoordinator();
        var gate = new TaskCompletionSource();
        var executed = new List<string>();

        var firstRun = coordinator.TriggerAsync("sync", "payload-1", RoutineConcurrencyPolicy.Coalesce, async (p, _) =>
        {
            executed.Add(p);
            if (p == "payload-1")
                await gate.Task.ConfigureAwait(false);
        }, idempotencyKey: "k-1", cancellationToken: ct);

        var dedup = await coordinator.TriggerAsync("sync", "payload-1", RoutineConcurrencyPolicy.Coalesce, (_, _) => Task.CompletedTask, idempotencyKey: "k-1", cancellationToken: ct);
        Assert.Equal(RoutineTriggerStatus.Deduplicated, dedup.Status);

        var coalesced = await coordinator.TriggerAsync("sync", "payload-2", RoutineConcurrencyPolicy.Coalesce, (_, _) => Task.CompletedTask, cancellationToken: ct);
        Assert.Equal(RoutineTriggerStatus.Coalesced, coalesced.Status);

        var coalescedOverwrite = await coordinator.TriggerAsync("sync", "payload-3", RoutineConcurrencyPolicy.Coalesce, (_, _) => Task.CompletedTask, cancellationToken: ct);
        Assert.Equal(RoutineTriggerStatus.Coalesced, coalescedOverwrite.Status);

        var skipped = await coordinator.TriggerAsync("sync", "payload-skip", RoutineConcurrencyPolicy.Skip, (_, _) => Task.CompletedTask, cancellationToken: ct);
        Assert.Equal(RoutineTriggerStatus.Skipped, skipped.Status);

        gate.SetResult();
        await firstRun;
        Assert.Equal(["payload-1", "payload-3"], executed);
    }

    [Fact]
    public async Task MeshServices_EnforceSeparationOfDutiesContractNetAffinityQuotaReclaimAndCrossBoardBridge()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var options = new OrgOptions();
        var leases = new ClaimLeaseStore(clock);
        var verification = new VerificationMeshService(clock);
        var contractNet = new ContractNetService(leases, verification, options, clock);

        var workerSign = HybridPqCrypto.GenerateSigningKeyPair();
        var verifierSign = HybridPqCrypto.GenerateSigningKeyPair();

        // Worker cannot self-sign a verification receipt.
        Assert.Throws<InvalidOperationException>(() =>
            verification.IssueReceipt("t-1", "artifact"u8, "org-a", "org-a", workerSign, true, "self"));

        var receipt = verification.IssueReceipt(
            "t-1",
            "artifact"u8,
            "worker-1",
            "verifier-1",
            verifierSign,
            true,
            "Verified clean",
            workerOrgSlug: "org-local",
            verifierOrgSlug: "org-auditor");
        Assert.True(VerificationMeshService.VerifyReceipt(receipt, verifierSign.PublicKey, "artifact"u8));

        // ContractNet affinity selection + quota allocation and reclamation.
        contractNet.InitializeOrgQuota("org-parent", new OrgBudgetPolicy(10_000, 10.0, 600_000));
        var rfp = contractNet.PublishRfp(
            "org-parent",
            "Verify release",
            ["audit", "crypto"],
            new OrgBudgetPolicy(4_000, 4.0, 300_000),
            preferredFabricSpaceId: "space-fast");

        contractNet.SubmitBid(rfp.RfpId, "org-remote", "pk-remote", ["audit", "crypto"], 3.0);
        contractNet.SubmitBid(rfp.RfpId, "org-local", "pk-local", ["audit", "crypto"], 2.0, "ep-1", "space-fast");

        var award = contractNet.AwardBestBid(rfp.RfpId);
        Assert.True(award.Awarded);
        Assert.Equal("org-local", award.Grant!.GranteeOrgSlug);
        Assert.Equal(6_000, contractNet.GetOrgQuota("org-parent")!.MaxTokens);

        var reclaimed = contractNet.CompleteGrant(award.Grant.GrantId, tokensConsumed: 1_500, costUsdConsumed: 1.0);
        Assert.True(reclaimed.Reclaimed);
        Assert.Equal(8_500, contractNet.GetOrgQuota("org-parent")!.MaxTokens);

        // OrgCapabilityFacade enforces confirmation gates when unhandled and returns a verified receipt once confirmed.
        var org = CreateSampleOrg(AgentId.Create("c"), AgentId.Create("w"), AgentId.Create("d"));
        var orgEnc = HybridPqCrypto.GenerateEncryptionKeyPair();
        var engine = new StageWorkflowEngine(options, clock);
        var facade = new OrgCapabilityFacade(org, workerSign, orgEnc, engine, verification, "ep-alpha");
        var unconfirmedResult = await facade.ExecuteGoalAsync(
            "proj-facade-unconfirmed",
            "feature-flow",
            new GoalAncestry([]),
            "Pause at confirmation gate",
            (stage, _, _) => Task.FromResult((stage.NextStage is null ? StageOutcome.Completed : StageOutcome.Advance, $"done:{stage.StageId}", (string?)null)),
            "external-verifier",
            verifierSign,
            "org-auditor",
            ct);
        Assert.Null(unconfirmedResult.Receipt);
        Assert.Equal("implement", unconfirmedResult.PendingConfirmation?.StageId);

        var confirmedStages = new List<string>();
        var goalResult = await facade.ExecuteGoalAsync(
            "proj-facade",
            "feature-flow",
            new GoalAncestry([]),
            "Deliver facade module",
            (stage, _, _) => Task.FromResult((stage.NextStage is null ? StageOutcome.Completed : StageOutcome.Advance, $"done:{stage.StageId}", (string?)null)),
            "external-verifier",
            verifierSign,
            "org-auditor",
            ct,
            (req, _) =>
            {
                confirmedStages.Add(req.StageId);
                return Task.FromResult(true);
            });
        Assert.Equal(["implement"], confirmedStages);
        Assert.NotNull(goalResult.Receipt);
        Assert.True(VerificationMeshService.VerifyReceipt(goalResult.Receipt!, verifierSign.PublicKey, Encoding.UTF8.GetBytes(goalResult.OutputSummary)));

        // CrossBoardBridgeService encrypted M:N summary projection from SwarmBoard -> CollaborationRoom.
        var ctx = new Context();
        ctx.SetOwn("dshHomePath", _root);
        var sessions = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var board = SwarmBoard.Register(ctx, clock);
        var rooms = new CollaborationRoomService(ctx, clock, Path.Combine(_root, "collab"));

        var handle = await agents.Create(new CreateAgentOptions(SessionId.Create("board-main"), null, new AgentOptions("p", "m")), ct);
        var boardAgent = handle.Agent;
        board.Post(boardAgent, "ALL", BoardMessageKind.Info, "Stage 1 finished cleanly", null, "msg-1", "team-board");

        var owner = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var room = await rooms.CreateRoomAsync("Cross Room", owner, cancellationToken: ct);

        var remoteEnc = HybridPqCrypto.GenerateEncryptionKeyPair();
        var senderBridge = new CrossBoardBridgeService(ctx);
        var receiverBridge = new CrossBoardBridgeService(ctx, remoteEnc);
        var route = senderBridge.AddRoute(
            new BridgeEndpoint(BridgeEndpointKind.SwarmBoard, "team-board"),
            new BridgeEndpoint(BridgeEndpointKind.CollaborationRoom, room.Id.Value),
            remoteEnc.PublicKey);

        var projected = await senderBridge.SyncRouteAsync(route, boardAgent, owner, ct);
        var env = Assert.Single(projected);
        Assert.NotNull(env.EncryptedPayloadJson);

        var decryptedSummary = await receiverBridge.IngestEncryptedProjectionAsync(
            env,
            new BridgeEndpoint(BridgeEndpointKind.CollaborationRoom, room.Id.Value),
            roomPrincipal: owner,
            cancellationToken: ct);
        Assert.Contains("Stage 1 finished cleanly", decryptedSummary, StringComparison.Ordinal);
        Assert.Equal(2, rooms.ReadMessages(room.Id).Count);
    }

    [Fact]
    public async Task OrgGuards_PreventConcurrentDoubleAwardSameOrgVerificationNanCostAndExternalToolPrivilegeEscalation()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var options = new OrgOptions();

        // ClaimLeaseStore creates nested directory automatically on fresh home.
        var nestedLeasePath = Path.Combine(_root, "fresh-orgs", "leases.json");
        var leases = new ClaimLeaseStore(clock, nestedLeasePath);
        Assert.True(leases.TryAcquire("res-1", "holder-1", TimeSpan.FromMinutes(1)).Acquired);
        Assert.True(File.Exists(nestedLeasePath));

        // VerificationMeshService rejects same-org receipts even on VerifyReceipt and detects tampered summaries.
        var verification = new VerificationMeshService(clock);
        var verifierKey = HybridPqCrypto.GenerateSigningKeyPair();
        Assert.Throws<InvalidOperationException>(() =>
            verification.IssueReceipt("t-same-org", "data"u8, "worker-a", "verifier-b", verifierKey, true, "ok", "org-1", "org-1"));

        var validReceipt = verification.IssueReceipt("t-2", "data"u8, "worker-a", "verifier-b", verifierKey, true, "Clean", "org-1", "org-2");
        Assert.False(VerificationMeshService.VerifyReceipt(validReceipt with { VerifierOrgSlug = "org-1" }, verifierKey.PublicKey, "data"u8));
        Assert.False(VerificationMeshService.VerifyReceipt(validReceipt with { Summary = "Tampered" }, verifierKey.PublicKey, "data"u8));

        // ContractNetService disallows concurrent double-award and over-budget bids.
        var contractNet = new ContractNetService(leases, verification, options, clock);
        contractNet.InitializeOrgQuota("org-parent", new OrgBudgetPolicy(1_000, 10.0, 600_000));
        var rfp = contractNet.PublishRfp("org-parent", "Single Award Task", ["audit"], new OrgBudgetPolicy(600, 5.0, 300_000));
        contractNet.SubmitBid(rfp.RfpId, "org-overbudget", "pk-over", ["audit"], 50.0);
        contractNet.SubmitBid(rfp.RfpId, "org-fit", "pk-fit", ["audit"], 3.0);

        var results = await Task.WhenAll(
            Task.Run(() => contractNet.AwardBestBid(rfp.RfpId), ct),
            Task.Run(() => contractNet.AwardBestBid(rfp.RfpId), ct),
            Task.Run(() => contractNet.AwardBestBid(rfp.RfpId), ct));
        Assert.Equal(1, results.Count(r => r.Awarded));
        Assert.Equal("org-fit", results.Single(r => r.Awarded).Grant!.GranteeOrgSlug);
        Assert.Equal(400, contractNet.GetOrgQuota("org-parent")!.MaxTokens);

        // StageWorkflowEngine rejects NaN cost deltas and duplicate confirmation with different idempotency keys.
        var org = CreateSampleOrg(AgentId.Create("c"), AgentId.Create("w"), AgentId.Create("d"));
        var engine = new StageWorkflowEngine(options, clock);
        var run = engine.StartRun("proj-guard", org, "feature-flow", new GoalAncestry([]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            engine.AdvanceStage(run.RunId, StageOutcome.Advance, "bad", costUsdDelta: double.NaN));
        engine.AdvanceStage(run.RunId, StageOutcome.Advance, "design done");
        var awaiting = engine.AdvanceStage(run.RunId, StageOutcome.Advance, "impl done");
        Assert.True(engine.ConfirmStage(run.RunId, awaiting.Revision, "owner-1", "k-1").Accepted);
        Assert.False(engine.ConfirmStage(run.RunId, awaiting.Revision, "owner-2", "k-2").Accepted);

        // ExternalAgent turns cannot invoke Org mutation tools.
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        using var orgToolReg = OrgTools.Register(ctx, new Dictionary<string, OrgPack>(), new SquadRouter(ctx), engine, contractNet, verification, verifierKey);
        using (AgentTurnAttribution.Enter(new MessageAttribution(
            new MessagePrincipal(PrincipalKind.ExternalChannel, "ext-1", "External"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task)))
        {
            var blocked = await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create("call-org-ext"),
                Name = OrgTools.VerifyReceiptToolName,
                Arguments = JsonDocument.Parse("""{"task_id":"t","deliverable":"d","worker_id":"w","verifier_id":"v","passed":true,"summary":"s"}""").RootElement,
                Signal = ct,
            });
            Assert.True(blocked.IsError);
        }
    }
}
