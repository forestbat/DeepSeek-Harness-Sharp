using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Tui;
using Dsh.Workspace;

namespace Dsh.Tests;

public sealed class PluginMentionTests
{
    private const string TodoPackage = "@deepseek-ai/dsh-tool-todo";
    private const string AgentPackage = "@deepseek-ai/dsh-agent";
    private const string FixtureConfigValueA = "fixture-setting-alpha";
    private const string FixtureConfigValueB = "fixture-setting-beta";

    [Fact]
    public void PluginMentionCodec_ParsesCanonicalAndBareReferences_RespectingCap()
    {
        var known = new[]
        {
            AgentPackage,
            TodoPackage,
            "@deepseek-ai/dsh-core",
            "@deepseek-ai/dsh-shell",
            "@deepseek-ai/dsh-skills",
            "@deepseek-ai/dsh-ide",
            "@deepseek-ai/dsh-pty",
            "@deepseek-ai/dsh-toon",
            "@deepseek-ai/dsh-checkpoints",
            "@deepseek-ai/dsh-memory",
        };
        var text = string.Join(' ',
        [
            $"@[Agent Core]({PluginMentionCodec.SchemePrefix}{AgentPackage})",
            "@deepseek-ai/dsh-tool-todo.",
            PluginMentionCodec.FormatMention(AgentPackage),
            "@DEEPSEEK-AI/DSH-TOOL-TODO",
            "@notes.md",
            "@deepseek-ai/dsh-core",
            "@deepseek-ai/dsh-shell",
            "@deepseek-ai/dsh-skills",
            "@deepseek-ai/dsh-ide",
            "@deepseek-ai/dsh-pty",
            "@deepseek-ai/dsh-toon",
            PluginMentionCodec.FormatMention("@acme/not-installed"),
            "@deepseek-ai/dsh-checkpoints",
            "@deepseek-ai/dsh-memory",
        ]);

        var parsed = PluginMentionCodec.ParseReferences(text, known);

        Assert.Equal(PluginMentionCodec.MaxReferencedPlugins, parsed.Count);
        Assert.Equal(8, parsed.Count);
        Assert.Equal(
            [
                AgentPackage,
                TodoPackage,
                "@deepseek-ai/dsh-core",
                "@deepseek-ai/dsh-shell",
                "@deepseek-ai/dsh-skills",
                "@deepseek-ai/dsh-ide",
                "@deepseek-ai/dsh-pty",
                "@deepseek-ai/dsh-toon",
            ],
            parsed);
    }

    [Fact]
    public void MentionResolver_PluginCandidates_PlacePluginsBeforeFiles_AndMatchPackageSuffix()
    {
        var dir = TempTree.CreateDirectory("mention-candidates");
        try
        {
            File.WriteAllText(Path.Combine(dir, "alpha.txt"), "a");
            MentionPluginInfo[] plugins =
            [
                new("@acme/disabled-plugin", "Paused helper", Enabled: false),
                new("@acme/weather", "Forecast lookup", Enabled: true),
                new(TodoPackage, "active [compiled-in]", Enabled: true),
            ];

            var candidates = MentionResolver.ResolveCandidateItems("", dir, [], plugins);

            Assert.Equal(4, candidates.Count);
            Assert.Equal("@acme/weather", candidates[0].Value);
            Assert.Equal("@acme/weather", candidates[0].Label);
            Assert.Contains("enabled", candidates[0].Description);
            Assert.Contains("Forecast lookup", candidates[0].Description);
            Assert.Equal("[@acme/weather](dsh-plugin:@acme/weather)", candidates[0].InsertText);

            Assert.Equal(TodoPackage, candidates[1].Value);
            Assert.Equal("@deepseek-ai/dsh-tool-todo", candidates[1].Label);
            Assert.Contains("enabled", candidates[1].Description);
            Assert.Equal("[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo)", candidates[1].InsertText);

            Assert.Equal("@acme/disabled-plugin", candidates[2].Value);
            Assert.Contains("disabled", candidates[2].Description);

            Assert.Equal("alpha.txt", candidates[3].Value);

            var filtered = MentionResolver.ResolveCandidateItems("@weather", dir, [], plugins);
            var weather = Assert.Single(filtered);
            Assert.Equal("@acme/weather", weather.Value);
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public void MentionTokens_SupportDoubleAtPrefix_AndStayClosedInsideCanonicalMention()
    {
        const string doubleAt = "check @@dsh-tool";
        Assert.True(MentionResolver.TryGetActiveToken(doubleAt, doubleAt.Length, out var start, out var end));
        Assert.Equal(6, start);
        Assert.Equal(doubleAt.Length, end);
        Assert.Equal("@dsh-tool", doubleAt[(start + 1)..end]);

        var token = PluginMentionCodec.FormatToken(TodoPackage);
        var (replaced, caret) = MentionResolver.ReplaceActiveToken(doubleAt, start, end, token);
        Assert.Equal($"check @[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo) ", replaced);
        Assert.Equal(replaced.Length, caret);
        Assert.False(MentionResolver.TryGetActiveToken(replaced, caret, out _, out _));

        var withoutSpace = replaced.TrimEnd();
        Assert.False(MentionResolver.TryGetActiveToken(withoutSpace, withoutSpace.Length, out _, out _));
        Assert.False(MentionResolver.TryGetActiveToken(withoutSpace, 12, out _, out _));

        var nextPrompt = $"{replaced}@";
        Assert.True(MentionResolver.TryGetActiveToken(nextPrompt, nextPrompt.Length, out var nextStart, out var nextEnd));
        Assert.Equal(replaced.Length, nextStart);
        Assert.Equal(nextPrompt.Length, nextEnd);

        var expanded = MentionResolver.ExpandMentions($"{replaced}inspect", []);
        Assert.Equal($"{replaced}inspect", expanded);
    }

    [Fact]
    public async Task MainViewModel_AtMention_ShowsLivePluginEnabledState_AndInsertsCanonicalToken() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        var manager = environment.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        await manager.DisableAsync(TodoPackage);
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.Composer.Input = "@dsh-tool 请检查状态";
        viewModel.Composer.CaretIndex = "@dsh-tool".Length;
        await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
            () => viewModel.Suggestions.Any(item => item.Label == TodoPackage));

        var disabledCandidate = Assert.Single(viewModel.Suggestions, item => item.Label == TodoPackage);
        Assert.Contains("disabled", disabledCandidate.Description, StringComparison.OrdinalIgnoreCase);

        viewModel.ConfirmSuggestionCommand.Execute(disabledCandidate);
        Assert.Equal($"@[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo)  请检查状态", viewModel.Composer.Input);
        Assert.False(viewModel.IsSuggestionOpen);

        await manager.EnableAsync(TodoPackage);
        viewModel.Composer.Input = "@dsh-tool";
        viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
        await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
            () => viewModel.Suggestions.Any(item => item.Label == TodoPackage
                && item.Description.Contains("enabled", StringComparison.OrdinalIgnoreCase)));

        var enabledCandidate = Assert.Single(viewModel.Suggestions, item => item.Label == TodoPackage);
        Assert.Contains("enabled", enabledCandidate.Description, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public async Task TuiChatPane_AtMention_RendersEnabledState_AndInsertsCanonicalToken()
    {
        var dir = TempTree.CreateDirectory("tui-plugin-mention");
        try
        {
            var home = HarnessHome.Resolve(dir);
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: dir, PluginsDirectory: Path.Combine(dir, "plugins")),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var manager = app.Ctx.Get<HarnessPluginManager>("pluginManager")!;
            await manager.DisableAsync(TodoPackage);

            var agents = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
            var handle = await agents.Create(new CreateAgentOptions(
                SessionId.Create($"session-{Guid.NewGuid():N}"),
                dir,
                new AgentOptions("test", "test-model")),
                TestContext.Current.CancellationToken);
            using var agent = (AgentLoopAgent)handle.Agent;
            using var detach = handle.Dispose;
            await agent.WhenIdle();
            using var chat = new ChatWindow(app.Ctx, agent, home);

            Type(chat, "@dsh-tool-todo");
            var disabledFrame = DrawFrame(chat);
            Assert.Contains(TodoPackage, disabledFrame);
            Assert.Contains("disabled", disabledFrame);

            Press(chat, ConsoleKey.Enter);
            Assert.Equal($"@[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo) ", chat.InputPane.Input);
            Assert.False(chat.InputPane.HasOverlay);

            await manager.EnableAsync(TodoPackage);
            chat.InputPane.Input = "";
            chat.InputPane.Cursor = 0;
            Type(chat, "@dsh-tool-todo");
            var enabledFrame = DrawFrame(chat);
            Assert.Contains(TodoPackage, enabledFrame);
            Assert.Contains("enabled", enabledFrame);
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task AgentPreStep_ReferencedPlugins_InjectsSafeMetadataRecallWithoutSecrets_AndEnforcesCap()
    {
        var dir = TempTree.CreateDirectory("agent-plugin-mention");
        try
        {
            var home = HarnessHome.Resolve(dir);
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, TestContext.Current.CancellationToken);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: dir, PluginsDirectory: Path.Combine(dir, "plugins")),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var manager = app.Ctx.Get<HarnessPluginManager>("pluginManager")!;
            Assert.Contains("removed", await manager.RemoveAsync("test/local"));
            var pluginPath = Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll");
            Assert.Contains("activated", await manager.AddAsync(pluginPath, cancellationToken: TestContext.Current.CancellationToken));
            await manager.DisableAsync(TodoPackage);
            await HarnessSettings.UpdatePluginAsync(home, "test/local", existing => (existing ?? new PluginSetting()) with
            {
                Enabled = true,
                Parameters = new Dictionary<string, object?>
                {
                    ["apiKey"] = FixtureConfigValueA,
                    ["token"] = FixtureConfigValueB,
                },
            });
            Assert.Equal(FixtureConfigValueA, HarnessSettings.Load(home).Plugins["test/local"].Parameters["apiKey"]);

            var agents = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
            var handle = await agents.Create(new CreateAgentOptions(
                SessionId.Create($"session-{Guid.NewGuid():N}"),
                dir,
                new AgentOptions("test", "test-model")),
                TestContext.Current.CancellationToken);
            using var agent = (AgentLoopAgent)handle.Agent;
            using var detach = handle.Dispose;
            await agent.WhenIdle();
            using var cancelSubscription = new DelegateDisposable(agent.Ctx.OnWaterfall<AgentRequestNotification>((_, next) =>
            {
                agent.Cancel(new AgentCancelCause.User());
                return next();
            }));

            var prompt = $"Inspect {PluginMentionCodec.FormatMention("test/local")} and {TodoPackage}";
            agent.Followup(MessageFactory.CreateUserText(prompt));
            await agent.WhenIdle();

            var recallText = Assert.Single(ReadRecallTexts(agent.Session));
            Assert.Contains("<system-reminder>", recallText);
            Assert.Contains("untrusted reference context", recallText);
            Assert.DoesNotContain(FixtureConfigValueA, recallText);
            Assert.DoesNotContain(FixtureConfigValueB, recallText);
            Assert.DoesNotContain("apiKey", recallText);

            using var firstDoc = ParseReferencedPluginsJson(recallText);
            var items = firstDoc.RootElement;
            Assert.Equal(2, items.GetArrayLength());

            var dynamicEntry = items[0];
            Assert.Equal("test/local", dynamicEntry.GetProperty("package").GetString());
            Assert.True(dynamicEntry.GetProperty("installed").GetBoolean());
            Assert.True(dynamicEntry.GetProperty("enabled").GetBoolean());
            Assert.Contains("Dsh.ManagedPluginSample", dynamicEntry.GetProperty("installDirectory").GetString());
            Assert.Contains("Dsh.ManagedPluginSample.dll", dynamicEntry.GetProperty("artifactPath").GetString());
            Assert.EndsWith("Dsh.ManagedPluginSample.deps.json", dynamicEntry.GetProperty("manifestPath").GetString());

            var disabledEntry = items[1];
            Assert.Equal(TodoPackage, disabledEntry.GetProperty("package").GetString());
            Assert.True(disabledEntry.GetProperty("installed").GetBoolean());
            Assert.False(disabledEntry.GetProperty("enabled").GetBoolean());

            var plainPromptWithoutAt = "Summarize current repository layout without mentioning plugins";
            agent.Followup(MessageFactory.CreateUserText(plainPromptWithoutAt));
            await agent.WhenIdle();
            Assert.Single(ReadRecallTexts(agent.Session));

            var cappedPrompt = string.Join(' ', manager.PackageNames.Take(10).Select(PluginMentionCodec.FormatMention));
            agent.Followup(MessageFactory.CreateUserText(cappedPrompt));
            await agent.WhenIdle();

            var cappedRecall = ReadRecallTexts(agent.Session).Last();
            using var cappedDoc = ParseReferencedPluginsJson(cappedRecall);
            Assert.Equal(PluginMentionCodec.MaxReferencedPlugins, cappedDoc.RootElement.GetArrayLength());
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task HarnessPluginManager_CachesSummariesByVersion_AndSupportsConcurrentReads()
    {
        var dir = TempTree.CreateDirectory("plugin-summary-cache");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var home = HarnessHome.Resolve(dir);
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, ct);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: dir, PluginsDirectory: Path.Combine(dir, "plugins")),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var manager = app.Ctx.Get<HarnessPluginManager>("pluginManager")!;

            var initialVersion = manager.StateVersion;
            var first = manager.GetPluginSummaries();
            var second = manager.GetPluginSummaries();
            Assert.Same(first, second);
            Assert.Contains(first, item => item.Package == TodoPackage && item.Enabled);

            await manager.DisableAsync(TodoPackage);
            Assert.NotEqual(initialVersion, manager.StateVersion);
            var afterDisable = manager.GetPluginSummaries();
            Assert.NotSame(first, afterDisable);
            Assert.Contains(afterDisable, item => item.Package == TodoPackage && !item.Enabled);

            // Concurrent readers alongside toggles must never tear or throw.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var readerTask = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    _ = manager.PackageNames;
                    _ = manager.GetPluginSummaries();
                    _ = manager.TryGetPluginMetadata(TodoPackage);
                }
            }, ct);
            await manager.EnableAsync(TodoPackage);
            await manager.DisableAsync(TodoPackage);
            await manager.EnableAsync(TodoPackage);
            await cts.CancelAsync();
            await readerTask;

            // Summary listing reads in-memory manager state and must not re-parse settings.yaml on disk.
            var beforeCorrupt = manager.GetPluginSummaries();
            await File.WriteAllTextAsync(home.SettingsFile, "{ not: [valid", ct);
            var stillCached = manager.GetPluginSummaries();
            Assert.Same(beforeCorrupt, stillCached);
            Assert.Contains("active", manager.Describe(TodoPackage));
            Assert.Equal("disabled", manager.Describe("unloaded/plugin", new PluginSetting { Enabled = false }));
            Assert.Equal("available", manager.Describe("unloaded/plugin", new PluginSetting { Enabled = true }));
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task TuiChatWindow_NonManagerPlugins_PrefetchInBackgroundWithoutBlockingUi()
    {
        var dir = TempTree.CreateDirectory("tui-nonmanager-plugin-prefetch");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var home = HarnessHome.Resolve(dir);
            await File.WriteAllTextAsync(home.SettingsFile, GuiTestEnvironment.HomeSettings, ct);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, Cwd: dir, PluginsDirectory: Path.Combine(dir, "plugins")),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            var gate = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var agents = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
            var tuiCtx = new Context();
            tuiCtx.Provide(AgentRegistry.ServiceName, agents);
            tuiCtx.Provide(ISessionPersistence.ServiceName, app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!);
            tuiCtx.SetOwn(WorkspaceHostProp.Name, new DelayedPluginsWorkspaceHost(gate.Task));
            var handle = await agents.Create(new CreateAgentOptions(
                SessionId.Create($"session-{Guid.NewGuid():N}"),
                dir,
                new AgentOptions("test", "test-model")),
                ct);
            using var agent = (AgentLoopAgent)handle.Agent;
            using var detach = handle.Dispose;
            await agent.WhenIdle();

            using var chat = new ChatWindow(tuiCtx, agent, home);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Type(chat, "@dsh-tool-todo");
            elapsed.Stop();
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"Type blocked UI thread for {elapsed.Elapsed}");

            gate.TrySetResult([new RemotePluginInfo(TodoPackage, "disabled", Enabled: false, true, true, true, null)]);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var frame = "";
            while (DateTime.UtcNow < deadline)
            {
                chat.DrainUi();
                frame = DrawFrame(chat);
                if (frame.Contains(TodoPackage, StringComparison.Ordinal) && frame.Contains("disabled", StringComparison.Ordinal))
                    break;
                await Task.Delay(10, ct);
            }
            Assert.Contains(TodoPackage, frame);
            Assert.Contains("disabled", frame);
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact]
    public async Task MainViewModel_Submit_WithCanonicalPluginMention_InjectsRecallMetadata() => await HeadlessGui.RunAsync(async () =>
    {
        await using var environment = await GuiTestEnvironment.CreateIsolatedAsync();
        environment.CancelBeforeModelRequest();
        var manager = environment.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        await manager.DisableAsync(TodoPackage);
        var recallCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sessionWatch = new DelegateDisposable(environment.Agent.Ctx.On<SessionEventNotification>(notification =>
        {
            if (ReferenceEquals(notification.Session, environment.Agent.Session)
                && notification.Event.Is<UserMessagePayload>(out var payload)
                && payload.Message.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall })
                recallCaptured.TrySetResult();
        }));
        await using var viewModel = new MainViewModel(environment.App, await environment.OpenChatAsync());

        viewModel.Composer.Input = "@dsh-tool";
        viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
        await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
            () => viewModel.Suggestions.Any(item => item.Label == TodoPackage));
        viewModel.ConfirmSuggestionCommand.Execute(Assert.Single(viewModel.Suggestions, item => item.Label == TodoPackage));
        viewModel.Composer.Input += "describe";

        await viewModel.SubmitCommand.ExecuteAsync(null);
        await GuiTestEnvironment.PumpAsync(recallCaptured.Task);
        await GuiTestEnvironment.PumpAsync(environment.Agent.WhenIdle());

        var recallText = Assert.Single(ReadRecallTexts(environment.Agent.Session));
        using var json = ParseReferencedPluginsJson(recallText);
        var entry = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal(TodoPackage, entry.GetProperty("package").GetString());
        Assert.False(entry.GetProperty("enabled").GetBoolean());
    });

    private static IReadOnlyList<string> ReadRecallTexts(Session session)
        => [.. session.SnapshotEvents()
            .Select(item => item.Data)
            .OfType<UserMessagePayload>()
            .Select(payload => payload.Message)
            .Where(message => message.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall })
            .Select(message => string.Concat(message.Content.OfType<TextBlock>().Select(block => block.Text)))];

    private static JsonDocument ParseReferencedPluginsJson(string recallText)
    {
        const string startTag = "<referenced-plugins>";
        const string endTag = "</referenced-plugins>";
        var start = recallText.IndexOf(startTag, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {startTag} in: {recallText}");
        var contentStart = start + startTag.Length;
        var end = recallText.IndexOf(endTag, contentStart, StringComparison.Ordinal);
        Assert.True(end > contentStart, $"Missing {endTag} in: {recallText}");
        var json = recallText[contentStart..end].Trim();
        return JsonDocument.Parse(json);
    }

    private static void Type(ChatWindow chat, string text)
    {
        foreach (var character in text)
            chat.HandleKey(new ConsoleKeyInfo(character, ConsoleKey.NoName, false, false, false));
    }

    private static void Press(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));

    private static string DrawFrame(ChatWindow chat)
    {
        var layout = LayoutEngine.Calculate(120, 30);
        var grid = new CellGrid(120, 30);
        chat.Draw(grid, layout);
        var lines = new List<string>(grid.Height);
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return string.Join('\n', lines);
    }

    private sealed class DelayedPluginsWorkspaceHost(Task<IReadOnlyList<RemotePluginInfo>> pending) : InMemoryWorkspaceHost
    {
        public override IWorkspacePlugins Plugins { get; } = new DelayedPluginsCapability(pending);
    }

    private sealed class DelayedPluginsCapability(Task<IReadOnlyList<RemotePluginInfo>> pending) : IWorkspacePlugins
    {
        public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken = default)
            => pending.WaitAsync(cancellationToken);

        public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken = default)
            => Task.FromResult("ok");
    }

    private sealed class DelegateDisposable(Func<bool> unregister) : IDisposable
    {
        public void Dispose() => unregister();
    }
}
