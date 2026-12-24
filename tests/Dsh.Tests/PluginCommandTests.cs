using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class PluginCommandTests
{
    [Theory]
    [InlineData("/plugins reload sample path with spaces.dll")]
    [InlineData("/plugins\treload sample path with spaces.dll")]
    [InlineData("/plugins:reload sample path with spaces.dll")]
    public void MutationParser_UsesTheCommandGrammarAndKeepsTheArtifactPath(string input)
    {
        var mutation = PluginCommand.ParseMutationCommand(input);
        Assert.Equal(new PluginCommand.Mutation("reload", "sample", "path with spaces.dll"), mutation);
    }

    [Theory]
    [InlineData("/plugins remove --force")]
    [InlineData("/plugins-other remove sample")]
    [InlineData("Show me how to reload a plugin")]
    public void MutationParser_RejectsInputThatWillNotChangePlugins(string input)
        => Assert.Null(PluginCommand.ParseMutationCommand(input));

    [Theory]
    [InlineData("/plugins ban_read sample", "ban_read", "sample")]
    [InlineData("/plugins enable_read sample", "enable_read", "sample")]
    [InlineData("/plugins ban_write sample", "ban_write", "sample")]
    [InlineData("/plugins enable_write sample", "enable_write", "sample")]
    [InlineData("/plugins ban_network sample", "ban_network", "sample")]
    [InlineData("/plugins enable_network sample", "enable_network", "sample")]
    public void MutationParser_RecognizesPermissionSubcommands(string input, string subcommand, string target)
        => Assert.Equal(new PluginCommand.Mutation(subcommand, target), PluginCommand.ParseMutationCommand(input));

    [Fact]
    public async Task PluginsList_ShowsLoadFailureGroup_AndDoctorExplainsIt()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-plugins-cmd-{Guid.NewGuid():N}");
        var plugins = Path.Combine(root, "plugins");
        Directory.CreateDirectory(Path.Combine(plugins, "bogus"));
        await File.WriteAllTextAsync(Path.Combine(plugins, "bogus", "bogus.dll"), "not a plugin",
            TestContext.Current.CancellationToken);
        try
        {
            using var app = await HarnessComposer.Compose(new HarnessOptions(
                new HarnessHome(Path.Combine(root, "home")), root, PluginsDirectory: plugins), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;
            var agent = new FakeAgent(app.Ctx);

            var list = await commands.Execute(agent, "/plugins list", TestContext.Current.CancellationToken);
            var listText = Assert.IsType<CommandResult.Success>(list!.Result).Text ?? "";
            Assert.Contains("加载失败", listText);
            Assert.Contains("bogus.dll", listText);

            var doctor = await commands.Execute(agent, "/plugins doctor", TestContext.Current.CancellationToken);
            var doctorText = Assert.IsType<CommandResult.Success>(doctor!.Result).Text ?? "";
            Assert.Contains("bogus.dll", doctorText);
            Assert.Contains("排查顺序", doctorText);
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /** 只有 `--force` 没有包名时给出用法, 而不是让取首个包名的查询抛异常。 */
    [Fact]
    public async Task PluginsRemove_WithOnlyForceFlag_ReturnsUsage()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-plugins-cmd-{Guid.NewGuid():N}");
        try
        {
            using var app = await HarnessComposer.Compose(new HarnessOptions(
                new HarnessHome(Path.Combine(root, "home")), root, PluginsDirectory: Path.Combine(root, "plugins")), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;

            var removed = await commands.Execute(new FakeAgent(app.Ctx), "/plugins remove --force", TestContext.Current.CancellationToken);

            Assert.Contains("usage:", Assert.IsType<CommandResult.Error>(removed!.Result).Text);
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task PluginsReload_ValidatesArguments_AndReloadsActivePackage()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-plugins-cmd-{Guid.NewGuid():N}");
        try
        {
            using var app = await HarnessComposer.Compose(new HarnessOptions(
                new HarnessHome(Path.Combine(root, "home")), root, PluginsDirectory: Path.Combine(root, "plugins")), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var commands = app.Ctx.Get<CommandsService>(CommandsService.ServiceName)!;
            var agent = new FakeAgent(app.Ctx);

            var missingArgs = await commands.Execute(agent, "/plugins reload", TestContext.Current.CancellationToken);
            Assert.Contains("usage:", Assert.IsType<CommandResult.Error>(missingArgs!.Result).Text);

            var reloaded = await commands.Execute(agent, "/plugins reload @deepseek-ai/dsh-tool-todo", TestContext.Current.CancellationToken);
            var text = Assert.IsType<CommandResult.Success>(reloaded!.Result).Text ?? "";
            Assert.Contains("reloaded", text, StringComparison.Ordinal);
            Assert.Equal(ActivationState.Active, app.Composition!.Find("@deepseek-ai/dsh-tool-todo")?.State);
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FakeAgent : IAgent
    {
        public FakeAgent(Context ctx)
        {
            Ctx = ctx;
            var id = SessionId.Create($"session-{Guid.NewGuid():N}");
            Session = Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = id,
                CreatedAt = 0,
                Cwd = Path.GetTempPath(),
                IsSeeded = false,
            });
        }

        public SessionId Id => Session.Id;
        public AgentId AgentId => Session.Header.AgentId ?? AgentId.FromSession(Id);
        public Session Session { get; }
        public ScopeKey ScopeKey { get; } = new();
        public Context Ctx { get; }
        public AgentStatus Status => AgentStatus.Idle;
        public AgentOptions Options { get; } = new();

        public void Cancel(AgentCancelCause cause, bool keepInbox = false)
        {
        }

        public Task WhenIdle() => Task.CompletedTask;

        public void Send(UserMessage message, string target, bool wakeup)
        {
        }

        public void Followup(UserMessage message)
        {
        }

        public void Steer(UserMessage message)
        {
        }

        public void Inject(UserMessage message)
        {
        }
    }
}
