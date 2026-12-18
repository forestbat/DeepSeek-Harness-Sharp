using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Host;

/** Registers unified cross-agent discovery, dispatch, messaging, read, wait, and cancel tools directly onto the native DSH ToolRuntime. */
internal static class HostMeshTools
{
    private static readonly ToolDisclosure MeshDisclosure = new(
        "agent_mesh",
        "All-in-One cross-agent discovery, heterogeneous CLI/ACP/harness dispatch, peer messaging, output reading, and shared coordination.",
        DefaultVisible: false);

    public static IDisposable Register(HarnessRemoteRuntime runtime, HostAgentDiscoveryService discovery)
    {
        var tools = runtime.App.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new DisposeBag();
        var surface = new HostInteropToolSurface(runtime.App.Ctx, discovery);
        var specs = surface.BuildTools().Where(spec => spec.Name.StartsWith("dsh_agent", StringComparison.Ordinal));
        var handles = specs.Select(spec => tools.Register(ToToolDefinition(spec))).ToArray();
        return new DisposeBag(handles);
    }

    private static ToolDefinition ToToolDefinition(HostInteropToolSpec spec) => new()
    {
        Name = spec.Name,
        Description = spec.Description,
        Disclosure = MeshDisclosure,
        Parameters = spec.Parameters,
        Output = AgentToolSchema.JsonOutput(new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }),
        IsConcurrencySafe = _ => spec.IsReadOnly,
        Execute = async (args, exec) =>
        {
            var caller = new InteropCaller(
                exec.Agent?.AgentId.Value ?? exec.Agent?.Id.Value ?? "dsharp",
                exec.Agent?.Session.Header.SubagentLabel ?? exec.Agent?.AgentId.Value ?? "dsharp",
                exec.Agent is not null ? PrincipalKind.Agent : PrincipalKind.Human,
                AgentEnvelopeFactory.ResolveAgentTrust(AgentTurnAttribution.Current),
                exec.Agent?.Id.Value);
            return await spec.Execute(args, caller, exec.Signal).ConfigureAwait(false);
        },
    };
}
