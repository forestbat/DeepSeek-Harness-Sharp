using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Ma2a.Tools;
using Dsh.Runtime;

namespace Dsh.Ma2a.ToolTests;

public sealed class Ma2aToolSafetyTests : IDisposable
{
    private readonly Context _context = new();
    private readonly ToolRuntime _runtime;
    private readonly Ma2aTools _tools = new();
    private readonly SafetySettings _policy = new() { AutoApprove = true };
    private readonly string _directory = Path.Combine(Environment.CurrentDirectory, "plans", $"ma2a-tool-{Guid.NewGuid():N}");

    public Ma2aToolSafetyTests()
    {
        _ = new SystemPrompt(_context, new SystemPromptConfig());
        _runtime = new ToolRuntime(_context);
        _ = new LlmRuntime(_context);
        _ = new SafetyPolicySource(_context, () => new HarnessSettings { Safety = _policy });
        _tools.Register(_context);
    }

    [Fact]
    public async Task LocalCommandDescriptionPreservesReplayPolicyAndTypedFields()
    {
        var result = await ExecuteAsync("ma2a_describe", new JsonObject { ["operation"] = "space_grant" });

        var success = Assert.IsType<ToolExecutionResult.Success>(result);
        Assert.Equal("space_grant", success.Value.GetProperty("operation").GetString());
        var fields = success.Value.GetProperty("command").GetProperty("fields");
        Assert.True(fields.TryGetProperty("request_id", out _));
        Assert.True(fields.TryGetProperty("files_read", out _));
        Assert.Equal("conflict", success.Value.GetProperty("request_id_policy").GetProperty("different_payload").GetString());
    }

    [Fact]
    public void DisposingToolsUnregistersItsPublicSurface()
    {
        var ma2aTools = _runtime.All()
            .Where(tool => tool.Name.StartsWith("ma2a_", StringComparison.Ordinal))
            .Select(tool => tool.Name)
            .Order()
            .ToArray();
        Assert.Equal(["ma2a_command", "ma2a_describe"], ma2aTools);
        Assert.Equal("Inspect and call native MA2A Runtime local control commands.", _runtime.Get("ma2a_describe")?.Disclosure?.Summary);
        Assert.Equal("Inspect and call native MA2A Runtime local control commands.", _runtime.Get("ma2a_command")?.Disclosure?.Summary);
        foreach (var removed in new[] { "ma2a_service_prepare", "ma2a_stream_open", "ma2a_stream_read", "ma2a_stream_write", "ma2a_stream_close", "ma2a_transfer" })
            Assert.Null(_runtime.Get(removed));
        _tools.Dispose();
        Assert.Null(_runtime.Get("ma2a_describe"));
        Assert.Null(_runtime.Get("ma2a_command"));
        Assert.DoesNotContain(_runtime.All(), tool => tool.Name.StartsWith("ma2a_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SpaceInvitationHonorsItsActualOutputPathPolicyBeforeCallingRuntime()
    {
        var invitation = Path.Combine(_directory, "invitation");
        _policy.Blacklist["blocked-invitation-output"] = new PermissionMatcher { Path = invitation, Intent = "write" };
        var result = await ExecuteAsync("ma2a_command", new JsonObject
        {
            ["state_directory"] = Path.Combine(_directory, "absent-runtime"),
            ["command"] = new JsonObject
            {
                ["operation"] = "space_invite", ["request_id"] = new string('2', 32),
                ["space_id"] = new string('1', 64), ["ttl_ms"] = 300_000, ["output_path"] = invitation,
            },
        });
        Assert.True(result.IsError);
        Assert.Contains("blocked-invitation-output", Text(result));
        Assert.False(Directory.Exists(_directory));
    }

    [Theory]
    [InlineData("stream_open")]
    [InlineData("service_expose")]
    [InlineData("agent_define")]
    [InlineData("")]
    public async Task CommandRejectsRemovedOrMissingOperationsBeforeConnecting(string operation)
    {
        var command = string.IsNullOrEmpty(operation)
            ? new JsonObject()
            : new JsonObject { ["operation"] = operation };
        var result = await ExecuteAsync("ma2a_command", new JsonObject
        {
            ["state_directory"] = Path.Combine(_directory, "absent-runtime"),
            ["command"] = command,
        });

        Assert.True(result.IsError);
        var message = Text(result);
        Assert.Contains("ma2a_describe", message);
        Assert.Contains("machine_*", message);
        Assert.False(Directory.Exists(_directory));
    }

    private Task<ToolExecutionResult> ExecuteAsync(string name, JsonObject arguments)
        => _runtime.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"ma2a-{Guid.NewGuid():N}"), Name = name,
            Arguments = JsonSerializer.SerializeToElement(arguments), Signal = TestContext.Current.CancellationToken,
        });

    private static string Text(ToolExecutionResult result) => string.Join("\n", result.Content.OfType<TextBlock>().Select(block => block.Text));
    public void Dispose() => _tools.Dispose();
}
