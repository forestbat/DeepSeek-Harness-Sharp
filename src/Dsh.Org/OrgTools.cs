using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Llm;
using Dsh.Org.Mesh;
using Dsh.Runtime;
using static Dsh.Agent.ToolArgHelper;

namespace Dsh.Org;

public static class OrgTools
{
    public const string OrgPackLoadToolName = "org_pack_load";
    public const string SquadDispatchToolName = "squad_dispatch";
    public const string WorkflowAdvanceToolName = "workflow_advance";
    public const string ContractRfpToolName = "contract_rfp";
    public const string VerifyReceiptToolName = "verify_receipt";

    public static IDisposable Register(
        Context ctx,
        IDictionary<string, OrgPack> loadedOrgs,
        SquadRouter squadRouter,
        StageWorkflowEngine workflowEngine,
        ContractNetService contractNet,
        VerificationMeshService verificationMesh,
        HybridSigningKeyPair localSigningKey)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new CallbackDisposable();

        var registrations = new IDisposable[]
        {
            tools.Register(LoadOrgPackTool(loadedOrgs)),
            tools.Register(SquadDispatchTool(loadedOrgs, squadRouter)),
            tools.Register(WorkflowAdvanceTool(loadedOrgs, workflowEngine)),
            tools.Register(ContractRfpTool(contractNet)),
            tools.Register(VerifyReceiptTool(verificationMesh, localSigningKey)),
        };
        return new CallbackDisposable(() =>
        {
            foreach (var reg in registrations)
                reg.Dispose();
        });
    }

    private static ToolDefinition LoadOrgPackTool(IDictionary<string, OrgPack> loadedOrgs) => new()
    {
        Name = OrgPackLoadToolName,
        Description = "Load and validate a declarative OrgPack JSON definition into the runtime registry.",
        Parameters = ObjectSchema(
            ["org_json"],
            new JsonObject
            {
                ["org_json"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Loaded OrgPack {value.GetProperty("slug").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = (args, _) =>
        {
            DemandLocalTrust("load organization packs");
            var json = RequireString(args, "org_json");
            var pack = JsonSerializer.Deserialize(json, OrgJsonContext.Default.OrgPack)
                ?? throw new ArgumentException("Invalid OrgPack JSON.");
            ValidateOrgPack(pack);
            loadedOrgs[pack.Slug] = pack;
            return Task.FromResult<object?>(new JsonObject
            {
                ["orgId"] = pack.OrgId,
                ["slug"] = pack.Slug,
                ["roles"] = pack.Roles.Count,
                ["squads"] = pack.Squads.Count,
                ["workflows"] = pack.Workflows.Count,
            });
        },
    };

    private static ToolDefinition SquadDispatchTool(IDictionary<string, OrgPack> loadedOrgs, SquadRouter squadRouter) => new()
    {
        Name = SquadDispatchToolName,
        Description = "Dispatch a task brief to a squad's designated captain agent without waking idle members.",
        Parameters = ObjectSchema(
            ["org_slug", "squad_slug", "task_brief"],
            new JsonObject
            {
                ["org_slug"] = new JsonObject { ["type"] = "string" },
                ["squad_slug"] = new JsonObject { ["type"] = "string" },
                ["task_brief"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Dispatched squad {value.GetProperty("squadSlug").GetString()} to captain {value.GetProperty("captainRole").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = async (args, exec) =>
        {
            DemandLocalTrust("dispatch organization squads");
            var orgSlug = RequireString(args, "org_slug");
            var squadSlug = RequireString(args, "squad_slug");
            var brief = RequireString(args, "task_brief");
            if (!loadedOrgs.TryGetValue(orgSlug, out var org))
                throw new KeyNotFoundException($"OrgPack '{orgSlug}' is not loaded.");
            var result = await squadRouter.DispatchToCaptainAsync(org, squadSlug, brief, cancellationToken: exec.Signal).ConfigureAwait(false);
            return new JsonObject
            {
                ["squadSlug"] = result.Squad.Slug,
                ["captainRole"] = result.CaptainRole.Slug,
                ["wokenCount"] = result.WokenAgents.Count,
            };
        },
    };

    private static ToolDefinition WorkflowAdvanceTool(IDictionary<string, OrgPack> loadedOrgs, StageWorkflowEngine engine) => new()
    {
        Name = WorkflowAdvanceToolName,
        Description = "Start a workflow run or advance the current stage with outcome, digest, and budget accounting.",
        Parameters = ObjectSchema(
            ["action"],
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("start", "advance") },
                ["project_id"] = new JsonObject { ["type"] = "string" },
                ["org_slug"] = new JsonObject { ["type"] = "string" },
                ["template_id"] = new JsonObject { ["type"] = "string" },
                ["goal_title"] = new JsonObject { ["type"] = "string" },
                ["run_id"] = new JsonObject { ["type"] = "string" },
                ["outcome"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("Advance", "Rework", "Blocked", "Completed") },
                ["output"] = new JsonObject { ["type"] = "string" },
                ["blocked_reason"] = new JsonObject { ["type"] = "string" },
                ["tokens_delta"] = new JsonObject { ["type"] = "integer" },
            }),
        Output = ObjectOutput(value => $"Workflow run {value.GetProperty("runId").GetString()} status is {value.GetProperty("status").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = (args, _) =>
        {
            DemandLocalTrust("advance organization workflows");
            var action = RequireString(args, "action");
            if (string.Equals(action, "start", StringComparison.OrdinalIgnoreCase))
            {
                var orgSlug = RequireString(args, "org_slug");
                var templateId = RequireString(args, "template_id");
                var projectId = OptionalString(args, "project_id") ?? "default-project";
                var goalTitle = OptionalString(args, "goal_title") ?? templateId;
                if (!loadedOrgs.TryGetValue(orgSlug, out var org))
                    throw new KeyNotFoundException($"OrgPack '{orgSlug}' is not loaded.");
                var ancestry = new GoalAncestry([new GoalAncestryNode($"goal-{Guid.NewGuid():N}", goalTitle, null, orgSlug, 0)]);
                var run = engine.StartRun(projectId, org, templateId, ancestry);
                return Task.FromResult<object?>(new JsonObject
                {
                    ["runId"] = run.RunId,
                    ["stageId"] = run.CurrentStageId,
                    ["revision"] = run.Revision,
                    ["status"] = run.Status.ToString(),
                });
            }

            var runId = RequireString(args, "run_id");
            var outcome = Enum.Parse<StageOutcome>(OptionalString(args, "outcome") ?? "Advance", ignoreCase: true);
            var output = OptionalString(args, "output") ?? string.Empty;
            var blockedReason = OptionalString(args, "blocked_reason");
            var tokens = LongOr(args, "tokens_delta") ?? 0;
            var step = engine.AdvanceStage(runId, outcome, output, tokensDelta: tokens, blockedReason: blockedReason);
            return Task.FromResult<object?>(new JsonObject
            {
                ["runId"] = step.RunId,
                ["stageId"] = step.StageId,
                ["nextStageId"] = step.NextStageId,
                ["revision"] = step.Revision,
                ["status"] = step.Status.ToString(),
            });
        },
    };

    private static ToolDefinition ContractRfpTool(ContractNetService contractNet) => new()
    {
        Name = ContractRfpToolName,
        Description = "Publish a Contract-Net RFP or award the highest-affinity bid with timed lease.",
        Parameters = ObjectSchema(
            ["action"],
            new JsonObject
            {
                ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("publish", "award") },
                ["issuer_org_slug"] = new JsonObject { ["type"] = "string" },
                ["task_title"] = new JsonObject { ["type"] = "string" },
                ["rfp_id"] = new JsonObject { ["type"] = "string" },
                ["max_tokens"] = new JsonObject { ["type"] = "integer" },
            }),
        Output = ObjectOutput(_ => "ContractNet operation completed."),
        IsConcurrencySafe = _ => false,
        Execute = (args, _) =>
        {
            DemandLocalTrust("manage Contract-Net RFPs");
            var action = RequireString(args, "action");
            if (string.Equals(action, "publish", StringComparison.OrdinalIgnoreCase))
            {
                var issuer = RequireString(args, "issuer_org_slug");
                var title = RequireString(args, "task_title");
                var maxTokens = LongOr(args, "max_tokens") ?? 10_000;
                var rfp = contractNet.PublishRfp(issuer, title, [], new OrgBudgetPolicy(maxTokens, 1.0, 600_000));
                return Task.FromResult<object?>(new JsonObject
                {
                    ["rfpId"] = rfp.RfpId,
                    ["issuerOrgSlug"] = rfp.IssuerOrgSlug,
                });
            }

            var rfpId = RequireString(args, "rfp_id");
            var award = contractNet.AwardBestBid(rfpId);
            return Task.FromResult<object?>(new JsonObject
            {
                ["awarded"] = award.Awarded,
                ["grantId"] = award.Grant?.GrantId,
                ["granteeOrgSlug"] = award.Grant?.GranteeOrgSlug,
                ["rejectionReason"] = award.RejectionReason,
            });
        },
    };

    private static ToolDefinition VerifyReceiptTool(VerificationMeshService verificationMesh, HybridSigningKeyPair localSigningKey) => new()
    {
        Name = VerifyReceiptToolName,
        Description = "Issue a hybrid PQ signed verification receipt with strict worker/verifier separation.",
        Parameters = ObjectSchema(
            ["task_id", "deliverable", "worker_id", "verifier_id", "passed", "summary"],
            new JsonObject
            {
                ["task_id"] = new JsonObject { ["type"] = "string" },
                ["deliverable"] = new JsonObject { ["type"] = "string" },
                ["worker_id"] = new JsonObject { ["type"] = "string" },
                ["verifier_id"] = new JsonObject { ["type"] = "string" },
                ["passed"] = new JsonObject { ["type"] = "boolean" },
                ["summary"] = new JsonObject { ["type"] = "string" },
            }),
        Output = ObjectOutput(value => $"Issued receipt {value.GetProperty("receiptId").GetString()}."),
        IsConcurrencySafe = _ => false,
        Execute = (args, _) =>
        {
            DemandLocalTrust("issue signed verification receipts");
            var taskId = RequireString(args, "task_id");
            var deliverable = RequireString(args, "deliverable");
            var workerId = RequireString(args, "worker_id");
            var verifierId = RequireString(args, "verifier_id");
            var passed = BoolOr(args, "passed", true);
            var summary = RequireString(args, "summary");
            var receipt = verificationMesh.IssueReceipt(
                taskId,
                Encoding.UTF8.GetBytes(deliverable),
                workerId,
                verifierId,
                localSigningKey,
                passed,
                summary);
            return Task.FromResult<object?>(JsonSerializer.SerializeToElement(receipt, OrgJsonContext.Default.VerificationReceipt));
        },
    };

    private static void DemandLocalTrust(string action)
    {
        if (AgentTurnAttribution.Current?.TrustLevel == MessageTrustLevel.ExternalAgent)
            throw new UnauthorizedAccessException($"ExternalAgent turns cannot {action}.");
    }

    private static void ValidateOrgPack(OrgPack pack)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pack.OrgId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pack.Slug);
        ArgumentException.ThrowIfNullOrWhiteSpace(pack.Name);
        if (pack.Workflows is not null)
        {
            foreach (var workflow in pack.Workflows)
            {
                if (workflow.Stages.All(s => !string.Equals(s.StageId, workflow.EntryStageId, StringComparison.Ordinal)))
                    throw new ArgumentException($"Workflow '{workflow.TemplateId}' references missing entry stage '{workflow.EntryStageId}'.");
            }
        }
    }

    private sealed class CallbackDisposable(Action? dispose = null) : IDisposable
    {
        public void Dispose() => dispose?.Invoke();
    }
}
