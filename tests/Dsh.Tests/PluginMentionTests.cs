using System.Runtime.CompilerServices;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Host;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Plugins.Sandbox;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Runtime.Composition;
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
        string[] known =
        [
            AgentPackage, TodoPackage, "@deepseek-ai/dsh-core", "@deepseek-ai/dsh-shell", "@deepseek-ai/dsh-skills",
            "@deepseek-ai/dsh-ide", "@deepseek-ai/dsh-pty", "@deepseek-ai/dsh-toon", "@deepseek-ai/dsh-checkpoints", "@deepseek-ai/dsh-memory",
        ];
        var text = string.Join(' ',
        [
            $"@[Agent Core]({PluginMentionCodec.SchemePrefix}{AgentPackage})", "@deepseek-ai/dsh-tool-todo.",
            Mention(AgentPackage), "@DEEPSEEK-AI/DSH-TOOL-TODO", "@notes.md",
            "@deepseek-ai/dsh-core", "@deepseek-ai/dsh-shell", "@deepseek-ai/dsh-skills", "@deepseek-ai/dsh-ide",
            "@deepseek-ai/dsh-pty", "@deepseek-ai/dsh-toon", Mention("@acme/not-installed"),
            "@deepseek-ai/dsh-checkpoints", "@deepseek-ai/dsh-memory",
        ]);
        var parsed = PluginMentionCodec.ParseReferences(text, PluginMentionCodec.CreateLookup(known));
        Assert.Equal(PluginMentionCodec.MaxReferencedPlugins, parsed.Count);
        Assert.Equal(known[..8], parsed);

        var colliding = PluginMentionCodec.CreateLookup(["@acme/Foo", "@acme/foo"]);
        Assert.Equal(["@acme/foo"], PluginMentionCodec.ParseReferences("check @acme/foo", colliding));
        Assert.Equal(["@acme/Foo", "@acme/foo"], PluginMentionCodec.ParseReferences("check @acme/Foo and @acme/foo", colliding));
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
                new("@acme/configured-missing", "not-installed", Enabled: true, Installed: false),
                new("@acme/disabled-plugin", "Paused helper", Enabled: false),
                new("@acme/weather", "Forecast lookup", Enabled: true),
                new(TodoPackage, "active [compiled-in]", Enabled: true),
            ];
            var candidates = MentionResolver.ResolveCandidateItems("", dir, [], plugins);
            Assert.Equal(
                ["@acme/weather", TodoPackage, "@acme/disabled-plugin", "@acme/configured-missing", "@alpha.txt"],
                [.. candidates.Select(c => c.Label)]);
            Assert.Equal(("@acme/weather", "[@acme/weather](dsh-plugin:@acme/weather)"), (candidates[0].Label, candidates[0].InsertText));
            Assert.Contains("enabled", candidates[0].Description);
            Assert.Contains("disabled", candidates[2].Description);
            Assert.Equal("not-installed", candidates[3].Description);
            Assert.Equal("[@acme/weather](dsh-plugin:@acme/weather)", Assert.Single(MentionResolver.ResolveCandidateItems("@weather", dir, [], plugins)).InsertText);
        }
        finally { TempTree.Delete(dir); }
    }

    [Fact]
    public void MentionPluginCache_IsolatesScopes_AndRetainsStaleFallbackAcrossMachineSwitches()
    {
        var cache = new MentionPluginCache();
        var (itemsA, itemsB) = (
            new MentionPluginInfo[] { new("@acme/alpha", "enabled", Enabled: true) },
            new MentionPluginInfo[] { new("@acme/beta", "enabled", Enabled: true) });

        cache.Store(itemsA, scope: "machine-a", version: -1);
        cache.Store(itemsB, scope: "machine-b", version: -1);

        Assert.Null(cache.Read(scope: null, version: -1, enforceTtl: false).Items);
        Assert.Equal("@acme/alpha", Assert.Single(cache.Read("machine-a", version: -1, enforceTtl: false).Items!).Package);
        Assert.Equal("@acme/beta", Assert.Single(cache.Read("machine-b", version: -1, enforceTtl: false).Items!).Package);

        cache.Invalidate();
        Assert.Null(cache.Read("machine-a", version: -1, enforceTtl: false).Items);
        Assert.Null(cache.Read("machine-b", version: -1, enforceTtl: false).Items);
    }

    [Fact]
    public void MentionTokens_SupportDoubleAtPrefix_AndStayClosedInsideCanonicalMention()
    {
        const string doubleAt = "check @@dsh-tool";
        Assert.True(MentionResolver.TryGetActiveToken(doubleAt, doubleAt.Length, out var start, out var end));
        Assert.Equal((6, doubleAt.Length, "@dsh-tool"), (start, end, doubleAt[(start + 1)..end]));

        var (replaced, caret) = MentionResolver.ReplaceActiveToken(doubleAt, start, end, PluginMentionCodec.FormatToken(TodoPackage));
        Assert.Equal($"check @[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo) ", replaced);
        Assert.Equal(replaced.Length, caret);
        Assert.False(MentionResolver.TryGetActiveToken(replaced, caret, out _, out _));
        Assert.False(MentionResolver.TryGetActiveToken(replaced.TrimEnd(), replaced.TrimEnd().Length, out _, out _));
        Assert.False(MentionResolver.TryGetActiveToken(replaced.TrimEnd(), 12, out _, out _));
        var withPunctuation = $"{replaced.TrimEnd()}，";
        Assert.False(MentionResolver.TryGetActiveToken(withPunctuation, withPunctuation.Length, out _, out _));
        var withSuffix = $"{replaced.TrimEnd()}foo";
        Assert.False(MentionResolver.TryGetActiveToken(withSuffix, withSuffix.Length, out _, out _));

        const string unscopedDoubleAt = "@@[x](dsh-plugin:test/local)";
        Assert.False(MentionResolver.TryGetActiveToken(unscopedDoubleAt, unscopedDoubleAt.Length, out _, out _));

        var adjacentBare = $"{replaced.TrimEnd()}@";
        Assert.True(MentionResolver.TryGetActiveToken(adjacentBare, adjacentBare.Length, out var adjStart, out var adjEnd));
        Assert.Equal((replaced.TrimEnd().Length, adjacentBare.Length), (adjStart, adjEnd));
        Assert.Equal(
            "@[alpha](dsh-plugin:@acme/alpha)alpha",
            MentionResolver.ExpandMentions("@[alpha](dsh-plugin:@acme/alpha)alpha", [new("acme/alpha)alpha", "acme/alpha)alpha", null)]));

        var nextPrompt = $"{replaced}@";
        Assert.True(MentionResolver.TryGetActiveToken(nextPrompt, nextPrompt.Length, out var nextStart, out var nextEnd));
        Assert.Equal((replaced.Length, nextPrompt.Length), (nextStart, nextEnd));
        Assert.Equal(
            $"{replaced}inspect",
            MentionResolver.ExpandMentions($"{replaced}inspect", [new("deepseek-ai/dsh-tool-todo)", "deepseek-ai/dsh-tool-todo)", null)]));
        var expandedTrailing = MentionResolver.ExpandMentions(
            $"{replaced}@inspect",
            [new("deepseek-ai/dsh-tool-todo)", "deepseek-ai/dsh-tool-todo)", null), new("inspect", "inspect", null)]);
        Assert.StartsWith(replaced, expandedTrailing, StringComparison.Ordinal);
        Assert.Contains("[session inspect]", expandedTrailing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MainViewModel_AtMention_ShowsLivePluginEnabledState_AndInsertsCanonicalToken() => await HeadlessGui.RunAsync(async () =>
    {
        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        var manager = env.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        await manager.DisableAsync(TodoPackage);
        await using var vm = new MainViewModel(env.App, await env.OpenChatAsync());

        var disabled = await WaitForTodoSuggestionAsync(vm, "@dsh-tool 请检查状态", "@dsh-tool".Length, "disabled");
        vm.ConfirmSuggestionCommand.Execute(disabled);
        Assert.Equal("@[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo)  请检查状态", vm.Composer.Input);
        Assert.False(vm.IsSuggestionOpen);

        await manager.EnableAsync(TodoPackage);
        var enabled = await WaitForTodoSuggestionAsync(vm, "@dsh-tool", "@dsh-tool".Length, "enabled");
        Assert.Contains("enabled", enabled.Description, StringComparison.OrdinalIgnoreCase);
    });

    [Fact]
    public async Task TuiChatPane_AtMention_RendersEnabledState_AndInsertsCanonicalToken()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("tui-plugin-mention", ct);
        await scope.Manager.DisableAsync(TodoPackage);
        using var chat = new ChatWindow(scope.App.Ctx, await scope.CreateAgentAsync(ct), scope.Home);

        Type(chat, "@dsh-tool-todo");
        var disabledFrame = DrawFrame(chat);
        Assert.Contains(TodoPackage, disabledFrame);
        Assert.Contains("disabled", disabledFrame);

        chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.Enter, false, false, false));
        Assert.Equal("@[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo) ", chat.InputPane.Input);
        Assert.False(chat.InputPane.HasOverlay);

        await scope.Manager.EnableAsync(TodoPackage);
        chat.InputPane.Input = "";
        chat.InputPane.Cursor = 0;
        Type(chat, "@dsh-tool-todo");
        var enabledFrame = DrawFrame(chat);
        Assert.Contains(TodoPackage, enabledFrame);
        Assert.Contains("enabled", enabledFrame);
    }

    [Fact]
    public async Task AgentPreStep_ReferencedPlugins_InjectsSafeMetadataRecallWithoutSecrets_AndEnforcesCap()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("agent-plugin-mention", ct);
        var pluginPath = Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll");
        Assert.Contains("removed", await scope.Manager.RemoveAsync("test/local"));
        Assert.Contains("activated", await scope.Manager.AddAsync(pluginPath, cancellationToken: ct));
        await scope.Manager.DisableAsync(TodoPackage);
        await HarnessSettings.UpdatePluginAsync(scope.Home, "test/local", existing => (existing ?? new PluginSetting()) with
        {
            Enabled = true,
            Parameters = new Dictionary<string, object?> { ["apiKey"] = FixtureConfigValueA, ["token"] = FixtureConfigValueB },
        });
        await scope.Manager.SynchronizeWithDiskAsync(ct, discoverArtifacts: false);

        var agent = await scope.CreateAgentAsync(ct);
        using var _ = new DelegateDisposable(agent.Ctx.OnWaterfall<AgentRequestNotification>((_, next) => { agent.Cancel(new AgentCancelCause.User()); return next(); }));

        agent.Followup(MessageFactory.CreateUserText($"Inspect {Mention("test/local")} and {TodoPackage}"));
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
        Assert.Equal(("test/local", true, true), (items[0].GetProperty("package").GetString(), items[0].GetProperty("installed").GetBoolean(), items[0].GetProperty("enabled").GetBoolean()));
        Assert.Contains("Dsh.ManagedPluginSample", items[0].GetProperty("installDirectory").GetString());
        Assert.Contains("Dsh.ManagedPluginSample.dll", items[0].GetProperty("artifactPath").GetString());
        Assert.EndsWith("Dsh.ManagedPluginSample.deps.json", items[0].GetProperty("manifestPath").GetString());
        Assert.Equal((TodoPackage, true, false), (items[1].GetProperty("package").GetString(), items[1].GetProperty("installed").GetBoolean(), items[1].GetProperty("enabled").GetBoolean()));

        agent.Followup(MessageFactory.CreateUserText("Summarize current repository layout without mentioning plugins"));
        await agent.WhenIdle();
        Assert.Single(ReadRecallTexts(agent.Session));

        agent.Followup(MessageFactory.CreateUserText(string.Join(' ', scope.Manager.PackageNames.Take(10).Select(Mention))));
        await agent.WhenIdle();
        using var cappedDoc = ParseReferencedPluginsJson(ReadRecallTexts(agent.Session).Last());
        Assert.Equal(PluginMentionCodec.MaxReferencedPlugins, cappedDoc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task AgentPreStep_ReferencedPlugins_HandlesCaseCollidingPackages_AndInvalidatesOnStateChange()
    {
        var ct = TestContext.Current.CancellationToken;
        const string yaml = "logging:\n  file: false\nplugins:\n  \"@acme/Foo\": true\n  \"@acme/foo\": false\n";
        await using var scope = await MentionTestScope.CreateAsync("agent-mention-collision", ct, yaml);
        var agent = await scope.CreateAgentAsync(ct);

        var emailMessage = MessageFactory.CreateUserText("contact admin@example.com for details");
        Assert.DoesNotContain((await RunPreStepAsync(agent, [emailMessage], ct)).Messages, m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall });

        var collidingPrompt = MessageFactory.CreateUserText("check @acme/foo");
        AssertSingleRecall(await RunPreStepAsync(agent, [emailMessage, collidingPrompt], ct), "@acme/foo", expectedInstalled: false, expectedEnabled: false);

        var updatedPrompt = collidingPrompt with { Content = [new TextBlock("check @acme/Foo")] };
        AssertSingleRecall(await RunPreStepAsync(agent, [updatedPrompt], ct), "@acme/Foo", expectedInstalled: false, expectedEnabled: true);

        var versionBefore = scope.Manager.StateVersion;
        await scope.Manager.EnableAsync("@acme/foo");
        Assert.NotEqual(versionBefore, scope.Manager.StateVersion);
        AssertSingleRecall(await RunPreStepAsync(agent, [collidingPrompt], ct), "@acme/foo", expectedInstalled: false, expectedEnabled: true);
    }

    [Fact]
    public async Task AgentPreStep_ReferencedPlugins_MarksUninstalledNotInstalled_AndRedactsActivationFailures()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("agent-mention-safety", ct);
        var pluginPath = Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll");
        Assert.Contains("removed", await scope.Manager.RemoveAsync("test/local"));
        Assert.Contains("activated", await scope.Manager.AddAsync(pluginPath, cancellationToken: ct));
        Assert.Contains("removed", await scope.Manager.RemoveAsync("test/local"));
        await scope.Manager.SynchronizeWithDiskAsync(ct, discoverArtifacts: false);

        var uninstalledMeta = scope.Manager.TryGetPluginMetadata("test/local");
        Assert.NotNull(uninstalledMeta);
        Assert.False(uninstalledMeta.Installed);
        Assert.Equal("not-installed", uninstalledMeta.Status);
        Assert.Null(uninstalledMeta.ArtifactPath);
        Assert.Equal("not-installed", scope.Manager.Describe("test/local"));
        var uninstalledSummary = Assert.Single(scope.Manager.GetPluginSummaries(), s => s.Package == "test/local");
        Assert.False(uninstalledSummary.Installed);
        Assert.Equal("not-installed", uninstalledSummary.Description);
        Assert.Equal("not-installed", Assert.Single(MentionResolver.ResolvePluginCandidates("test/local", MentionPluginInfo.FromManager(scope.Manager))).Description);

        var agent = await scope.CreateAgentAsync(ct);
        var enter = await RunPreStepAsync(agent, [MessageFactory.CreateUserText("inspect @test/local")], ct);
        var entry = AssertSingleRecall(enter, "test/local", expectedInstalled: false, expectedEnabled: false);
        Assert.Equal("not-installed", entry.GetProperty("status").GetString());

        const string secretError = "FixtureActivationSecret=sk-secret-activation-999";
        var failDir = TempTree.CreateDirectory("plugin-fail-recall");
        try
        {
            var failHome = HarnessHome.Resolve(failDir);
            await File.WriteAllTextAsync(failHome.SettingsFile, "logging:\n  file: false\n", ct);
            var failCtx = new Context();
            _ = new SessionStore(failCtx);
            var failAgents = new AgentRegistry(failCtx);
            _ = new AgentLoop(failCtx);
            var failHost = new PluginHost();
            const string failingPkg = "@acme/failing-plugin";
            failHost.Catalog.Register(PluginDescriptor.For(failingPkg, PluginForm.CompiledIn), () => new ThrowingActivationPlugin(secretError));
            var composition = await Composition.StartAsync(failCtx, []);
            using var failManager = new HarnessPluginManager(failHost, composition, failHome, new(), [], [], [], null, Path.Combine(failDir, "plugins"), null);
            failCtx.Provide("pluginManager", failManager);
            Assert.Contains("failed to activate", await failManager.EnableAsync(failingPkg));
            Assert.Contains(secretError, failManager.Describe(failingPkg), StringComparison.Ordinal);

            var redactedMeta = failManager.TryGetPluginMetadata(failingPkg);
            Assert.NotNull(redactedMeta);
            Assert.True(redactedMeta.Installed);
            Assert.Equal("failed [compiled-in]", redactedMeta.Status);

            var failHandle = await failAgents.Create(new CreateAgentOptions(SessionId.Create($"session-{Guid.NewGuid():N}"), failDir, new AgentOptions("test", "test-model")), ct);
            var failAgent = (AgentLoopAgent)failHandle.Agent;
            try
            {
                await failAgent.WhenIdle();
                var failEnter = await RunPreStepAsync(failAgent, [MessageFactory.CreateUserText($"inspect {failingPkg}")], ct);
                var failEntry = AssertSingleRecall(failEnter, failingPkg, expectedInstalled: true, expectedEnabled: true);
                Assert.Equal("failed [compiled-in]", failEntry.GetProperty("status").GetString());
                var failRecall = Assert.Single(failEnter.Messages, m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall });
                Assert.DoesNotContain(secretError, string.Concat(failRecall.Content.OfType<TextBlock>().Select(b => b.Text)), StringComparison.Ordinal);
            }
            finally
            {
                failHandle.Dispose.Dispose();
                failAgent.Dispose();
            }
        }
        finally { TempTree.Delete(failDir); }
    }

    [Fact]
    public async Task HarnessPluginManager_CachesSummariesByVersion_AndSupportsConcurrentReads()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("plugin-summary-cache", ct);
        var manager = scope.Manager;
        var backend = new HarnessRemotePluginsBackend(manager);

        var v0 = manager.StateVersion;
        var first = manager.GetPluginSummaries();
        Assert.Same(first, manager.GetPluginSummaries());
        Assert.Contains(first, item => item.Package == TodoPackage && item.Enabled);

        await manager.DisableAsync(TodoPackage);
        Assert.NotEqual(v0, manager.StateVersion);
        var afterDisable = manager.GetPluginSummaries();
        Assert.NotSame(first, afterDisable);
        Assert.Contains(afterDisable, item => item.Package == TodoPackage && !item.Enabled);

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

        // External edits on disk must not tear backend/summary state until SynchronizeWithDiskAsync reconciles them.
        var beforeExternal = manager.GetPluginSummaries();
        await HarnessSettings.UpdatePluginAsync(scope.Home, TodoPackage, existing => (existing ?? new PluginSetting()) with { Enabled = false });
        Assert.Same(beforeExternal, manager.GetPluginSummaries());
        var remoteBefore = Assert.Single(await backend.ListPluginsAsync(ct), item => item.Package == TodoPackage);
        Assert.True(remoteBefore.Enabled);
        Assert.Contains("active", remoteBefore.Description);

        await manager.SynchronizeWithDiskAsync(ct, discoverArtifacts: false);
        Assert.NotSame(beforeExternal, manager.GetPluginSummaries());
        var remoteAfter = Assert.Single(await backend.ListPluginsAsync(ct), item => item.Package == TodoPackage);
        Assert.False(remoteAfter.Enabled);
        Assert.Contains("disabled", remoteAfter.Description);
    }

    [Fact]
    public async Task HarnessPluginManager_GetPluginSummaries_InvalidatesOnSandboxAndNativeFaults()
    {
        var dir = TempTree.CreateDirectory("plugin-fault-cache");
        try
        {
            var (home, pluginsDir, settings) = (HarnessHome.Resolve(dir), Path.Combine(dir, "plugins"), new HarnessSettings());
            var ctx = new Context();
            using var caps = new PluginCapabilityFactory(ctx, new(home, settings, dir));
            using var sandbox = new PluginSandboxHost(ctx, new(home, settings, dir), pluginsDir, null, caps);
            const string sandboxPkg = "@acme/sandbox-fault";
            sandbox.RecordEntry(new(null, PluginDescriptor.For(sandboxPkg, PluginForm.CompiledIn), PluginExecution.Sandbox, null));
            sandbox.Catalog.Register(PluginDescriptor.For(sandboxPkg, PluginForm.CompiledIn), () => new NoopPlugin());
            var composition = await Composition.StartAsync(ctx, []);
            using var sandboxManager = new HarnessPluginManager(sandbox, composition, home, settings, [], [], [], null, pluginsDir, sandbox);

            var initial = sandboxManager.GetPluginSummaries();
            var v0 = sandboxManager.StateVersion;
            sandbox.SetFailure(sandboxPkg, "worker crashed");
            Assert.NotEqual(v0, sandboxManager.StateVersion);
            var faulted = sandboxManager.GetPluginSummaries();
            Assert.NotSame(initial, faulted);
            Assert.Contains(faulted, item => item.Package == sandboxPkg && item.Description!.Contains("faulted [sandbox]", StringComparison.Ordinal));

            sandbox.ClearFailures();
            Assert.DoesNotContain(sandboxManager.GetPluginSummaries(), item => item.Package == sandboxPkg && item.Description!.Contains("faulted [sandbox]", StringComparison.Ordinal));

            var nativeHost = new PluginHost();
            var native = new FaultingNativePlugin();
            nativeHost.Catalog.Register(PluginDescriptor.For(native.Package, PluginForm.NativeLibrary), () => new NoopPlugin());
            using var nativeManager = new HarnessPluginManager(nativeHost, composition, home, new(), [], [native], [], null, pluginsDir, null);
            var beforeNative = nativeManager.GetPluginSummaries();
            var vn0 = nativeManager.StateVersion;
            native.RecordFault("boom");
            Assert.NotEqual(vn0, nativeManager.StateVersion);
            var afterNative = nativeManager.GetPluginSummaries();
            Assert.NotSame(beforeNative, afterNative);
            Assert.Contains(afterNative, item => item.Package == native.Package && item.Description!.Contains("faulted [native-library]", StringComparison.Ordinal));
        }
        finally { TempTree.Delete(dir); }
    }

    private static Type? s_leakedPluginType;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(long VersionWithLeak, IReadOnlyList<InstalledPluginSummary> LeakedSummaries)> AddAndLeakSampleAsync(
        HarnessPluginManager manager,
        string pluginPath,
        CancellationToken ct)
    {
        _ = await manager.RemoveAsync("test/local");
        Assert.Contains("activated", await manager.AddAsync(pluginPath, cancellationToken: ct));
        s_leakedPluginType = AppDomain.CurrentDomain.GetAssemblies().Last(assembly => assembly.GetName().Name == "Dsh.ManagedPluginSample").GetTypes()[0];
        _ = await manager.RemoveAsync("test/local");
        return (manager.StateVersion, manager.GetPluginSummaries());
    }

    [Fact]
    public async Task HarnessPluginManager_GetPluginSummaries_InvalidatesOnLeakedContextLifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("plugin-leak-cache", ct);
        var pluginPath = Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll");
        try
        {
            var (leakedVersion, leakedSummaries) = await AddAndLeakSampleAsync(scope.Manager, pluginPath, ct);
            var leaked = Assert.Single(leakedSummaries, item => item.Package == "test/local");
            Assert.Contains("leaked", leaked.Description, StringComparison.Ordinal);

            s_leakedPluginType = null;
            var settled = false;
            for (var attempt = 0; attempt < 20 && !settled; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                settled = scope.Manager.StateVersion != leakedVersion;
                if (!settled)
                    await Task.Delay(25, ct);
            }
            Assert.True(settled, "Expected clearing the external reference to drop leak count and bump StateVersion.");
            var afterGc = Assert.Single(scope.Manager.GetPluginSummaries(), item => item.Package == "test/local");
            Assert.DoesNotContain("leaked", afterGc.Description ?? "", StringComparison.Ordinal);
        }
        finally { s_leakedPluginType = null; }
    }

    [Fact]
    public async Task TuiChatWindow_NonManagerPlugins_PrefetchInBackgroundWithoutBlockingUi()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("tui-nonmanager-plugin-prefetch", ct);
        var gate = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tuiCtx = new Context();
        tuiCtx.Provide(AgentRegistry.ServiceName, scope.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!);
        tuiCtx.Provide(ISessionPersistence.ServiceName, scope.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!);
        tuiCtx.SetOwn(WorkspaceHostProp.Name, new DelayedPluginsWorkspaceHost(gate.Task));

        using var chat = new ChatWindow(tuiCtx, await scope.CreateAgentAsync(ct), scope.Home);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Type(chat, "@dsh-tool-todo");
        elapsed.Stop();
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"Type blocked UI thread for {elapsed.Elapsed}");

        gate.TrySetResult([new RemotePluginInfo(TodoPackage, "disabled", Enabled: false, true, true, true, null)]);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var frame = "";
        while (DateTime.UtcNow < deadline && !(frame.Contains(TodoPackage, StringComparison.Ordinal) && frame.Contains("disabled", StringComparison.Ordinal)))
        {
            chat.DrainUi();
            frame = DrawFrame(chat);
            await Task.Delay(10, ct);
        }
        Assert.Contains(TodoPackage, frame);
        Assert.Contains("disabled", frame);

        // Disposing while an uncancellable prefetch hangs must finish within bounded timeout and still run pane cleanup.
        var stalled = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledCtx = new Context();
        stalledCtx.Provide(AgentRegistry.ServiceName, scope.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!);
        stalledCtx.Provide(ISessionPersistence.ServiceName, scope.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!);
        stalledCtx.SetOwn(WorkspaceHostProp.Name, new DelayedPluginsWorkspaceHost(stalled.Task, honorCancellation: false));
        var stalledAgent = await scope.CreateAgentAsync(ct);
        var stalledChat = new ChatWindow(stalledCtx, stalledAgent, scope.Home);
        var askTask = stalledCtx.Waterfall(
            new UserQuestionsRequestNotification(new AskUserQuestionRequest([new("confirm", "Proceed")], stalledAgent), ct),
            () => ValueTask.FromResult<object?>(null)).AsTask();
        stalledChat.DrainUi();
        Type(stalledChat, "@dsh");
        var disposeWatch = System.Diagnostics.Stopwatch.StartNew();
        stalledChat.Dispose();
        disposeWatch.Stop();
        Assert.True(disposeWatch.Elapsed < TimeSpan.FromSeconds(6), $"Dispose blocked too long: {disposeWatch.Elapsed}");
        var answer = Assert.IsType<AskUserQuestionAnswer>(await askTask.WaitAsync(TimeSpan.FromSeconds(2), ct));
        Assert.True(answer.IsDismissed);

        // Disposing when the prefetch RPC fails asynchronously must not throw out of Dispose or skip cleanup.
        var failingCtx = new Context();
        failingCtx.Provide(AgentRegistry.ServiceName, scope.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!);
        failingCtx.Provide(ISessionPersistence.ServiceName, scope.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!);
        failingCtx.SetOwn(WorkspaceHostProp.Name, new DelayedPluginsWorkspaceHost(
            Task.FromException<IReadOnlyList<RemotePluginInfo>>(new InvalidOperationException("remote down")),
            honorCancellation: false));
        var failingAgent = await scope.CreateAgentAsync(ct);
        var failingChat = new ChatWindow(failingCtx, failingAgent, scope.Home);
        Type(failingChat, "@dsh");
        failingChat.Dispose();
    }

    [Fact]
    public async Task MainViewModel_RemoteMention_DoesNotFallbackToLocalPluginsOnRpcFailure() => await HeadlessGui.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        await using var localHost = await HarnessHostFixture.CreateAsync("rpm-local", ct);
        await using var remoteHost = await HarnessHostFixture.CreateAsync("rpm-remote", ct, decorateBackend: inner => new FailingPluginsBackend(inner));
        var project = Path.Combine(remoteHost.Environment.App.Home.Root, "remote-mention-project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "remote-only.txt"), "remote");
        var registry = remoteHost.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var sessionId = SessionId.Create($"session-{Guid.NewGuid():N}");
        var handle = await registry.Create(new CreateAgentOptions(sessionId, project, new AgentOptions("test", "test-model")), ct);
        await handle.Agent.WhenIdle();
        await remoteHost.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(handle.Agent.Session);

        var options = FleetConnectionTests.TestOptions with { ClientName = "remote-plugin-mention-gui" };
        await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
            new MachineStore(localHost.Environment.App.Home), options,
            () => new FleetClient([MachineSpec.Local(localHost.Root), MachineSpec.Local(remoteHost.Root, "remote")], options)));
        var chat = await HostChatSession.OpenAsync(fleet, localHost.Environment.App.Home.Root, null, ct);
        try
        {
            await chat.SwitchToAsync("remote", sessionId.Value, HostSessionKinds.Harness, ct);
            await using var vm = new MainViewModel(localHost.Environment.App, chat);

            vm.Composer.Input = "@";
            vm.Composer.CaretIndex = vm.Composer.Input.Length;
            await GuiTestEnvironment.WaitForAsync(vm.Suggestions, () => vm.Suggestions.Any(item => item.Label == "@remote-only.txt"));
            Assert.DoesNotContain(vm.Suggestions, item => item.Label == TodoPackage || item.InsertText == PluginMentionCodec.FormatToken(TodoPackage));
        }
        finally
        {
            chat.Dispose();
        }
    });

    [Fact]
    public async Task MainViewModel_Submit_WithCanonicalPluginMention_InjectsRecallMetadata() => await HeadlessGui.RunAsync(async () =>
    {
        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        env.CancelBeforeModelRequest();
        await env.App.Ctx.Get<HarnessPluginManager>("pluginManager")!.DisableAsync(TodoPackage);
        var recallCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = new DelegateDisposable(env.Agent.Ctx.On<SessionEventNotification>(n =>
        {
            if (ReferenceEquals(n.Session, env.Agent.Session)
                && n.Event.Is<UserMessagePayload>(out var payload)
                && payload.Message.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall })
                recallCaptured.TrySetResult();
        }));
        await using var vm = new MainViewModel(env.App, await env.OpenChatAsync());

        vm.ConfirmSuggestionCommand.Execute(await WaitForTodoSuggestionAsync(vm, "@dsh-tool", "@dsh-tool".Length));
        vm.Composer.Input += "describe";
        await vm.SubmitCommand.ExecuteAsync(null);
        await GuiTestEnvironment.PumpAsync(recallCaptured.Task);
        await GuiTestEnvironment.PumpAsync(env.Agent.WhenIdle());

        using var json = ParseReferencedPluginsJson(Assert.Single(ReadRecallTexts(env.Agent.Session)));
        var entry = Assert.Single(json.RootElement.EnumerateArray());
        Assert.Equal((TodoPackage, false), (entry.GetProperty("package").GetString(), entry.GetProperty("enabled").GetBoolean()));
    });

    private static async Task<SuggestionViewModel> WaitForTodoSuggestionAsync(MainViewModel vm, string input, int caret, string? descriptionContains = null)
    {
        vm.Composer.Input = input;
        vm.Composer.CaretIndex = caret;
        await GuiTestEnvironment.WaitForAsync(vm.Suggestions, () => vm.Suggestions.Any(item =>
            item.Label == TodoPackage && (descriptionContains is null || item.Description.Contains(descriptionContains, StringComparison.OrdinalIgnoreCase))));
        return Assert.Single(vm.Suggestions, item => item.Label == TodoPackage);
    }

    private static async Task<PreStepDecision.Enter> RunPreStepAsync(AgentLoopAgent agent, List<UserMessage> messages, CancellationToken ct)
        => Assert.IsType<PreStepDecision.Enter>(await agent.Ctx.Waterfall(new AgentPreStepNotification(new PreStepPayload(agent, messages, 1, 1, ct)), () => ValueTask.FromResult<object?>(new PreStepDecision.Enter(messages))));

    private static string Mention(string package) => $"@{PluginMentionCodec.FormatToken(package)}";

    private static JsonElement AssertSingleRecall(PreStepDecision.Enter enter, string expectedPackage, bool expectedInstalled, bool expectedEnabled)
    {
        var recall = Assert.Single(enter.Messages, m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall });
        using var doc = ParseReferencedPluginsJson(string.Concat(recall.Content.OfType<TextBlock>().Select(b => b.Text)));
        var entry = Assert.Single(doc.RootElement.EnumerateArray()).Clone();
        Assert.Equal((expectedPackage, expectedInstalled, expectedEnabled),
            (entry.GetProperty("package").GetString(), entry.GetProperty("installed").GetBoolean(), entry.GetProperty("enabled").GetBoolean()));
        return entry;
    }

    private static IReadOnlyList<string> ReadRecallTexts(Session session)
        => [.. session.SnapshotEvents().Select(i => i.Data).OfType<UserMessagePayload>().Select(p => p.Message)
            .Where(m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall })
            .Select(m => string.Concat(m.Content.OfType<TextBlock>().Select(b => b.Text)))];

    private static JsonDocument ParseReferencedPluginsJson(string recallText)
    {
        const string startTag = "<referenced-plugins>", endTag = "</referenced-plugins>";
        var start = recallText.IndexOf(startTag, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {startTag} in: {recallText}");
        var contentStart = start + startTag.Length;
        var end = recallText.IndexOf(endTag, contentStart, StringComparison.Ordinal);
        Assert.True(end > contentStart, $"Missing {endTag} in: {recallText}");
        return JsonDocument.Parse(recallText[contentStart..end].Trim());
    }

    private static void Type(ChatWindow chat, string text)
    {
        foreach (var ch in text)
            chat.HandleKey(new ConsoleKeyInfo(ch, ConsoleKey.NoName, false, false, false));
    }

    private static string DrawFrame(ChatWindow chat)
    {
        var grid = new CellGrid(120, 30);
        chat.Draw(grid, LayoutEngine.Calculate(120, 30));
        return string.Join('\n', Enumerable.Range(0, grid.Height).Select(y =>
            new string([.. Enumerable.Range(0, grid.Width).Select(x => grid[x, y].Character)]).Replace("\0", "")));
    }

    private sealed class MentionTestScope(string dir, HarnessHome home, HarnessApp app) : IAsyncDisposable
    {
        private readonly List<IDisposable> _disposables = [];
        public HarnessHome Home { get; } = home;
        public HarnessApp App { get; } = app;
        public HarnessPluginManager Manager => App.Ctx.Get<HarnessPluginManager>("pluginManager")!;

        public static async Task<MentionTestScope> CreateAsync(string prefix, CancellationToken ct, string? settingsYaml = null)
        {
            var dir = TempTree.CreateDirectory(prefix);
            try
            {
                var home = HarnessHome.Resolve(dir);
                await File.WriteAllTextAsync(home.SettingsFile, settingsYaml ?? GuiTestEnvironment.HomeSettings, ct);
                return new(dir, home, await ConfigBoot.Compose(new HarnessOptions(home, Cwd: dir, PluginsDirectory: Path.Combine(dir, "plugins")), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime));
            }
            catch { TempTree.Delete(dir); throw; }
        }

        public async Task<AgentLoopAgent> CreateAgentAsync(CancellationToken ct)
        {
            var handle = await App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Create(new CreateAgentOptions(SessionId.Create($"session-{Guid.NewGuid():N}"), dir, new AgentOptions("test", "test-model")), ct);
            var agent = (AgentLoopAgent)handle.Agent;
            _disposables.Add(handle.Dispose);
            _disposables.Add(agent);
            await agent.WhenIdle();
            return agent;
        }

        public ValueTask DisposeAsync()
        {
            for (var i = _disposables.Count - 1; i >= 0; i--) _disposables[i].Dispose();
            App.Dispose();
            TempTree.Delete(dir);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelayedPluginsWorkspaceHost(
        Task<IReadOnlyList<RemotePluginInfo>> pending,
        bool honorCancellation = true) : InMemoryWorkspaceHost, IWorkspacePlugins
    {
        public override IWorkspacePlugins Plugins => this;
        public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken = default)
            => honorCancellation ? pending.WaitAsync(cancellationToken) : pending;
        public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken = default) => Task.FromResult("ok");
    }

    private sealed class NoopPlugin : IDshPlugin
    {
        public string[] Inject => [];
        public IDisposable Apply(Context ctx, object? config) => new DelegateDisposable(() => true);
    }

    private sealed class ThrowingActivationPlugin(string secretMessage) : IDshPlugin
    {
        public string[] Inject => [];
        public IDisposable Apply(Context ctx, object? config) => throw new InvalidOperationException(secretMessage);
    }

    private sealed class FaultingNativePlugin : INativePlugin
    {
        public string Package => "@acme/native-fault";
        public NativePluginState State { get; private set; } = NativePluginState.Active;
        public string ConfigJson => "";
        public void Configure(string configJson) { }
        public void Activate(INativePluginHost host) { }
        public void Deactivate() { }
        public void RecordFault(string reason) => State = NativePluginState.Faulted;
        public void Dispose() { }
    }

    private sealed class FailingPluginsBackend(IRemoteHostBackend inner) : IRemoteHostBackend, IRemotePluginsBackend
    {
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public IRemoteSessionBackend Session => inner.Session;
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => inner.InfoAsync(cancellationToken);
        public IRemoteAgentBackend? Agent => inner.Agent;
        public IRemotePtyBackend? Pty => inner.Pty;
        public HostFileSystem? Files => inner.Files;
        public HostGitService? Git => inner.Git;
        public HostNotificationCenter? Notifications => inner.Notifications;
        public IRemoteSessionEditingBackend? SessionEditing => inner.SessionEditing;
        public IRemotePluginsBackend? Plugins => this;
        public IRepairBackend? Repair => inner.Repair;
        public IRemoteNetworkBackend? Network => inner.Network;
        public IRemoteEditorBackend? Editor => inner.Editor;
        public IRemotePaneBackend? Panes => inner.Panes;
        public IRemoteShareBackend? Share => inner.Share;
        public IRemoteSoftwareBackend? Software => inner.Software;
        public IRemoteMeshBackend? Mesh => inner.Mesh;
        public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken)
            => throw new InvalidOperationException("plugins rpc offline");
        public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken)
            => throw new InvalidOperationException("plugins rpc offline");
    }

    private sealed class DelegateDisposable(Func<bool> unregister) : IDisposable { public void Dispose() => unregister(); }
}
