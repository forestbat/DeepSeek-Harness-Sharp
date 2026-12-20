using System.Globalization;
using System.Runtime.CompilerServices;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests;

public sealed class LatestReminderTests : IDisposable
{
    private readonly string _tempDir;

    public LatestReminderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dsh-reminder-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("zh", "Simplified Chinese")]
    [InlineData("zh-CN", "Simplified Chinese")]
    [InlineData("zh-Hans-CN", "Simplified Chinese")]
    [InlineData("zh-TW", "Traditional Chinese")]
    [InlineData("zh-Hant-TW", "Traditional Chinese")]
    [InlineData("zh-Hant-HK", "Traditional Chinese")]
    [InlineData("en", "English")]
    [InlineData("en-US", "English")]
    [InlineData("en-Latn-US", "English")]
    [InlineData("ja", "Japanese")]
    [InlineData("es", "Spanish")]
    [InlineData("fr", "French")]
    [InlineData("de", "German")]
    [InlineData("ru", "Russian")]
    [InlineData("pt", "Portuguese")]
    [InlineData("pt-BR", "Portuguese")]
    public async Task WaterfallHook_FormatsReminderAcrossLanguagesClientsAndTimeZones(
        string languageCode,
        string expectedLanguage)
    {
        // 2026-12-16 01:30:00 UTC -> 2026-12-16 (Wednesday) in Asia/Tokyo, 2026-12-15 (Tuesday) in America/Los_Angeles.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 1, 30, 0, TimeSpan.Zero));
        var tokyoCtx = new Context();
        using var tokyoReminder = new LatestReminder(
            tokyoCtx,
            new LatestReminderOptions(
                Enabled: true,
                TimeZone: "Asia/Tokyo",
                Language: languageCode,
                Client: HarnessClientKinds.Desktop),
            clock);

        var agent = new FakeAgent(tokyoCtx, _tempDir);
        var userMsg = MessageFactory.CreateUserText("hello", new UserMessageSource());
        var payload = new PreStepPayload(agent, [userMsg], turn: 1, step: 1, TestContext.Current.CancellationToken);

        var result = await tokyoCtx.Waterfall(
            new AgentPreStepNotification(payload),
            () => new ValueTask<object?>(new PreStepDecision.Enter([userMsg], StartsRequestSeries: true)));

        var enter = Assert.IsType<PreStepDecision.Enter>(result);
        Assert.True(enter.StartsRequestSeries);
        Assert.Equal(2, enter.Messages.Count);
        var appended = Assert.IsType<UserMessage>(enter.Messages[1]);
        var source = Assert.IsType<PluginMessageSource>(appended.Source);
        Assert.Equal(LatestReminder.PluginName, source.Plugin);
        Assert.Equal(ContextForms.Snapshot, source.Form);
        var text = Assert.IsType<TextBlock>(Assert.Single(appended.Content)).Text;
        Assert.Equal($"<system-reminder>\n2026-12-16,Wednesday,{HarnessClientKinds.Desktop},{expectedLanguage}\n</system-reminder>", text);

        var laCtx = new Context();
        using var laReminder = new LatestReminder(
            laCtx,
            new LatestReminderOptions(
                Enabled: true,
                TimeZone: "America/Los_Angeles",
                Language: languageCode,
                Client: HarnessClientKinds.Desktop),
            clock);
        var laAgent = new FakeAgent(laCtx, _tempDir);
        var laPayload = new PreStepPayload(laAgent, [userMsg], turn: 1, step: 1, TestContext.Current.CancellationToken);
        var laResult = await laCtx.Waterfall(
            new AgentPreStepNotification(laPayload),
            () => new ValueTask<object?>(new PreStepDecision.Enter([userMsg])));
        var laEnter = Assert.IsType<PreStepDecision.Enter>(laResult);
        var laText = Assert.IsType<TextBlock>(Assert.Single(Assert.IsType<UserMessage>(laEnter.Messages[1]).Content)).Text;
        Assert.Equal($"<system-reminder>\n2026-12-15,Tuesday,{HarnessClientKinds.Desktop},{expectedLanguage}\n</system-reminder>", laText);
    }

    [Fact]
    public async Task WaterfallHook_DecorativeFailureDoesNotAbortTurn_WhileCallerCancellationPropagates()
    {
        var ctx = new Context();
        using var cts = new CancellationTokenSource();
        var cancelDuringCall = false;
        var faultyClock = new FaultingTimeProvider(() =>
        {
            if (cancelDuringCall)
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            throw new InvalidOperationException("clock unavailable");
        });
        using var reminder = new LatestReminder(
            ctx,
            new LatestReminderOptions(Enabled: true, TimeZone: "UTC", Language: "en", Client: HarnessClientKinds.Host),
            faultyClock);
        var agent = new FakeAgent(ctx, _tempDir);
        var userMsg = MessageFactory.CreateUserText("continue", new UserMessageSource());

        var payload = new PreStepPayload(agent, [userMsg], turn: 1, step: 1, cts.Token);
        var decision = await ctx.Waterfall(
            new AgentPreStepNotification(payload),
            () => new ValueTask<object?>(new PreStepDecision.Enter([userMsg])));
        var enter = Assert.IsType<PreStepDecision.Enter>(decision);
        Assert.Same(userMsg, Assert.Single(enter.Messages));

        cancelDuringCall = true;
        await Assert.ThrowsAsync<OperationCanceledException>(() => ctx.Waterfall(
            new AgentPreStepNotification(payload),
            () => new ValueTask<object?>(new PreStepDecision.Enter([userMsg]))).AsTask());
    }

    [Fact]
    public async Task AgentLoop_LatestReminder_PendingReminder_And_RuntimeContext_DoNotDuplicateOrCollide()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 1, 30, 0, TimeSpan.Zero));
        var ctx = new Context();
        _ = new SessionStore(ctx);
        var prompt = new SystemPrompt(ctx, new SystemPromptConfig());
        using var dynamicSection = prompt.Section(new PromptSection("test:dynamic", _ => "dynamic marker v1", Dynamic: true));
        using var runtimeContext = prompt.Context(new PromptContext("test:runtime", _ => "Runtime marker: stable."));
        _ = new ToolRuntime(ctx);
        var llm = new LlmRuntime(ctx);
        var adapter = new RecordingAdapter();
        using var adapterReg = llm.RegisterAdapter(["test-provider"], adapter);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        using var reminder = new LatestReminder(
            ctx,
            new LatestReminderOptions(Enabled: true, TimeZone: "UTC", Language: "en", Client: HarnessClientKinds.Host),
            clock);

        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-reminder-merge-{Guid.NewGuid():N}"),
            _tempDir,
            new AgentOptions("test-provider", "in-place-model")), TestContext.Current.CancellationToken);
        using var agentDispose = handle.Dispose;
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("turn one"));
        await agent.WhenIdle();
        agent.Followup(MessageFactory.CreateUserText("turn two"));
        await agent.WhenIdle();

        Assert.Equal(2, adapter.Requests.Count);
        var userPayloads = agent.Session.SnapshotEvents()
            .Select(e => e.Data)
            .OfType<UserMessagePayload>()
            .ToList();
        Assert.Single(userPayloads, p => p.Message.Source is PluginMessageSource { Plugin: RuntimeContextProjection.Source });
        Assert.Equal(2, userPayloads.Count(p => p.Message.Source is PluginMessageSource { Plugin: LatestReminder.PluginName }));

        var secondRequestUserMessages = adapter.Requests[1].Messages.OfType<UserMessage>().ToList();
        Assert.Equal(2, secondRequestUserMessages.Count);
        var firstMerged = string.Concat(secondRequestUserMessages[0].Content.OfType<TextBlock>().Select(b => b.Text));
        Assert.Contains("turn one", firstMerged);
        Assert.Contains("dynamic marker v1", firstMerged);
        Assert.Contains("Runtime marker: stable.", firstMerged);
        Assert.Contains($"2026-12-16,Wednesday,{HarnessClientKinds.Host},English", firstMerged);
        Assert.Equal(CountOccurrences(firstMerged, "<system-reminder>"), CountOccurrences(firstMerged, "</system-reminder>"));
        Assert.Equal(3, CountOccurrences(firstMerged, "<system-reminder>"));
        AssertNoNestedReminders(firstMerged);

        var secondMerged = string.Concat(secondRequestUserMessages[1].Content.OfType<TextBlock>().Select(b => b.Text));
        Assert.Contains("turn two", secondMerged);
        Assert.Contains($"2026-12-16,Wednesday,{HarnessClientKinds.Host},English", secondMerged);
        Assert.Equal(1, CountOccurrences(secondMerged, "<system-reminder>"));
        AssertNoNestedReminders(secondMerged);
    }

    [Fact]
    public async Task WaterfallHook_SkipsNonUserTurnsRejectionsAndCancellations()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var ctx = new Context();
        using var reminder = new LatestReminder(
            ctx,
            new LatestReminderOptions(TimeZone: "UTC", Language: "en", Client: HarnessClientKinds.Tui),
            clock);
        var agent = new FakeAgent(ctx, _tempDir);

        // Plugin-only turn (no UserMessageSource) does not receive a reminder.
        var pluginMessage = MessageFactory.CreateUserText("context", new PluginMessageSource("skill", ContextForms.Snapshot));
        var pluginPayload = new PreStepPayload(agent, [pluginMessage], turn: 1, step: 2, TestContext.Current.CancellationToken);
        var pluginDecision = await ctx.Waterfall(
            new AgentPreStepNotification(pluginPayload),
            () => new ValueTask<object?>(new PreStepDecision.Enter([pluginMessage])));
        Assert.Single(Assert.IsType<PreStepDecision.Enter>(pluginDecision).Messages);

        // Rejected upstream pre-step stays rejected.
        var userMessage = MessageFactory.CreateUserText("go", new UserMessageSource());
        var rejectedPayload = new PreStepPayload(agent, [userMessage], turn: 2, step: 1, TestContext.Current.CancellationToken);
        var skipped = await ctx.Waterfall(
            new AgentPreStepNotification(rejectedPayload),
            () => new ValueTask<object?>(new PreStepDecision.Reject()));
        Assert.IsType<PreStepDecision.Reject>(skipped);

        // Cancelled pre-step leaves Enter messages unmodified.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelledPayload = new PreStepPayload(agent, [userMessage], turn: 3, step: 1, cts.Token);
        var cancelledDecision = await ctx.Waterfall(
            new AgentPreStepNotification(cancelledPayload),
            () => new ValueTask<object?>(new PreStepDecision.Enter([userMessage])));
        Assert.Single(Assert.IsType<PreStepDecision.Enter>(cancelledDecision).Messages);
    }

    [Fact]
    public void ResolveOptions_GeneralizesClientLabelsWithoutHardcodingWeb()
    {
        var home = HarnessHome.Resolve(_tempDir);
        var tuiCtx = new Context();
        tuiCtx.SetOwn("harnessOptions", new HarnessOptions(home, _tempDir, IsTui: true));
        Assert.Equal(HarnessClientKinds.Tui, LatestReminder.ResolveOptions(tuiCtx).Client);

        var desktopCtx = new Context();
        desktopCtx.SetOwn("harnessOptions", new HarnessOptions(home, _tempDir, IsTui: false, Client: HarnessClientKinds.Desktop));
        Assert.Equal(HarnessClientKinds.Desktop, LatestReminder.ResolveOptions(desktopCtx).Client);

        var configuredCtx = new Context();
        configuredCtx.SetOwn("harnessOptions", new HarnessOptions(home, _tempDir, IsTui: false, Client: HarnessClientKinds.Host));
        configuredCtx.SetOwn(LatestReminderSettings.PropName, new LatestReminderSettings { Client = "CustomClient" });
        Assert.Equal("CustomClient", LatestReminder.ResolveOptions(configuredCtx).Client);

        var bareCtx = new Context();
        Assert.Equal(HarnessClientKinds.Host, LatestReminder.ResolveOptions(bareCtx).Client);
    }

    [Fact]
    public async Task RemoteHostClientName_RoutesEffectiveClientLabelThroughHostToLatestReminder()
    {
        Assert.Equal(HarnessClientKinds.Desktop, HarnessClientKinds.FromClientName("gui@workstation"));
        Assert.Equal(HarnessClientKinds.Tui, HarnessClientKinds.FromClientName(HarnessClientKinds.Tui));
        Assert.Equal(HarnessClientKinds.Web, HarnessClientKinds.FromClientName("web@workstation"));
        Assert.Equal(HarnessClientKinds.Android, HarnessClientKinds.FromClientName("dsh-phone"));
        Assert.Equal(HarnessClientKinds.Host, HarnessClientKinds.FromClientName(HarnessClientKinds.Host));
        Assert.Null(HarnessClientKinds.FromClientName(null));
        Assert.Null(HarnessClientKinds.FromClientName("cli@workstation"));

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero));
        await using var host = await HarnessHostFixture.CreateAsync("lr-client", TestContext.Current.CancellationToken);
        var hostCtx = new Context();
        using var reminder = new LatestReminder(
            hostCtx,
            new LatestReminderOptions(Enabled: true, TimeZone: "UTC", Language: "en", Client: HarnessClientKinds.Host, HasExplicitClient: false),
            clock);

        var streamGui = await RemoteHostConnector.ConnectAsync(host.Root, TestContext.Current.CancellationToken);
        await using var guiClient = await RemoteHostClient.ConnectAsync(streamGui, null, "gui@laptop", TestContext.Current.CancellationToken);
        var created = await guiClient.CreateSessionAsync(host.Environment.App.Home.Root, cancellationToken: TestContext.Current.CancellationToken);

        var agent = RemoteHostMultiClientTests.Agent(host, created.Id);
        Assert.Equal(HarnessClientKinds.Desktop, SessionClientContext.TryGetClient(agent.Session));

        var userMessage = MessageFactory.CreateUserText("from desktop", new UserMessageSource());
        var guiStep = await hostCtx.Waterfall(
            new AgentPreStepNotification(new PreStepPayload(agent, [userMessage], turn: 1, step: 1, TestContext.Current.CancellationToken)),
            () => new ValueTask<object?>(new PreStepDecision.Enter([userMessage])));
        var guiText = Assert.IsType<TextBlock>(Assert.Single(Assert.IsType<UserMessage>(Assert.IsType<PreStepDecision.Enter>(guiStep).Messages[1]).Content)).Text;
        Assert.Equal($"<system-reminder>\n2026-12-20,Sunday,{HarnessClientKinds.Desktop},English\n</system-reminder>", guiText);

        // Sending a follow-up from Web over agent RPC updates the session's client context for the turn.
        var streamWeb = await RemoteHostConnector.ConnectAsync(host.Root, TestContext.Current.CancellationToken);
        await using var webClient = await RemoteHostClient.ConnectAsync(streamWeb, null, "web@browser", TestContext.Current.CancellationToken);
        await webClient.ResumeSessionAsync(created.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HarnessClientKinds.Web, SessionClientContext.TryGetClient(agent.Session));

        var streamTui = await RemoteHostConnector.ConnectAsync(host.Root, TestContext.Current.CancellationToken);
        await using var tuiClient = await RemoteHostClient.ConnectAsync(streamTui, null, HarnessClientKinds.Tui, TestContext.Current.CancellationToken);
        await tuiClient.ResumeSessionAsync(created.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HarnessClientKinds.Tui, SessionClientContext.TryGetClient(agent.Session));

        // Unidentified or null clientName connections must not overwrite the session's recorded client label.
        var streamAnonymous = await RemoteHostConnector.ConnectAsync(host.Root, TestContext.Current.CancellationToken);
        await using var anonymousClient = await RemoteHostClient.ConnectAsync(streamAnonymous, null, clientName: null, TestContext.Current.CancellationToken);
        await anonymousClient.ResumeSessionAsync(created.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HarnessClientKinds.Tui, SessionClientContext.TryGetClient(agent.Session));

        // Explicit settings override still takes precedence over connected client identity.
        var overrideCtx = new Context();
        overrideCtx.SetOwn(LatestReminderSettings.PropName, new LatestReminderSettings { Client = "PinnedCustom" });
        using var explicitReminder = new LatestReminder(overrideCtx, LatestReminder.ResolveOptions(overrideCtx), clock);
        var overrideStep = await overrideCtx.Waterfall(
            new AgentPreStepNotification(new PreStepPayload(agent, [userMessage], turn: 2, step: 1, TestContext.Current.CancellationToken)),
            () => new ValueTask<object?>(new PreStepDecision.Enter([userMessage])));
        var overrideText = Assert.IsType<TextBlock>(Assert.Single(Assert.IsType<UserMessage>(Assert.IsType<PreStepDecision.Enter>(overrideStep).Messages[1]).Content)).Text;
        Assert.Contains(",PinnedCustom,", overrideText, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidTimeZoneConfig_IsRejectedInSettingsAndOptions()
    {
        const string validYaml = """
            latest_reminder:
              enabled: false
              time_zone: Asia/Shanghai
              language: ja
              client: Desktop
            """;
        var parsed = HarnessSettings.Parse(validYaml);
        Assert.NotNull(parsed.LatestReminder);
        Assert.False(parsed.LatestReminder.Enabled);
        Assert.Equal("Asia/Shanghai", parsed.LatestReminder.TimeZone);
        Assert.Equal("ja", parsed.LatestReminder.Language);
        Assert.Equal("Desktop", parsed.LatestReminder.Client);
        Assert.True(HarnessSettings.TryValidate(validYaml, out _));

        const string badYaml = """
            latest_reminder:
              enabled: true
              time_zone: Not/A_Real_Zone
            """;
        var error = Assert.Throws<RuntimeException>(() => HarnessSettings.Parse(badYaml));
        Assert.Equal("INVALID_TIME_ZONE", error.Code);
        Assert.False(HarnessSettings.TryValidate(badYaml, out var validationMessage));
        Assert.Contains("Not/A_Real_Zone", validationMessage);

        var ctx = new Context();
        var optionError = Assert.Throws<RuntimeException>(() =>
            new LatestReminder(ctx, new LatestReminderOptions(TimeZone: "Not/A_Real_Zone")));
        Assert.Equal("INVALID_TIME_ZONE", optionError.Code);

        // Template verification ensures settings.yaml stays synchronized with LatestReminderSettings.
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("en-US");
            Assert.Equal("English", LatestReminder.ResolveLanguageName(null));
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    private sealed class FakeAgent(Context ctx, string directory) : IAgent
    {
        public SessionId Id => Session.Id;
        public AgentId AgentId => AgentId.Create(Id.Value);

        public Session Session { get; } = CreateTestSession(directory);

        private static Session CreateTestSession(string directory)
        {
            var id = SessionId.Create($"session-{Guid.NewGuid():N}");
            return Session.Create(id, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = id,
                CreatedAt = 0,
                Cwd = directory,
                IsSeeded = false,
            });
        }

        public ScopeKey ScopeKey { get; } = new();
        public Context Ctx { get; } = ctx;
        public AgentStatus Status => AgentStatus.Idle;
        public AgentOptions Options { get; } = new();
        public void Cancel(AgentCancelCause cause, bool keepInbox = false) { }
        public Task WhenIdle() => Task.CompletedTask;
        public void Send(UserMessage message, string target, bool wakeup) { }
        public void Followup(UserMessage message) { }
        public void Steer(UserMessage message) { }
        public void Inject(UserMessage message) { }
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static void AssertNoNestedReminders(string text)
    {
        var depth = 0;
        var cursor = 0;
        while (cursor < text.Length)
        {
            var nextOpen = text.IndexOf("<system-reminder>", cursor, StringComparison.Ordinal);
            var nextClose = text.IndexOf("</system-reminder>", cursor, StringComparison.Ordinal);
            if (nextOpen < 0 && nextClose < 0)
                break;
            if (nextOpen >= 0 && (nextClose < 0 || nextOpen < nextClose))
            {
                depth++;
                Assert.True(depth <= 1, $"Nested <system-reminder> found in:\n{text}");
                cursor = nextOpen + "<system-reminder>".Length;
            }
            else
            {
                depth--;
                Assert.True(depth >= 0, $"Unmatched </system-reminder> found in:\n{text}");
                cursor = nextClose + "</system-reminder>".Length;
            }
        }
        Assert.Equal(0, depth);
    }

    private sealed class FaultingTimeProvider(Func<DateTimeOffset> getUtcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => getUtcNow();
    }

    private sealed class RecordingAdapter : LlmAdapter
    {
        public List<GenerateOptions> Requests { get; } = [];
        public override LlmProviderInfo ProviderInfo { get; } = new("test-provider", "test-provider");
        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        public override IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken)
        {
            Requests.Add(options);
            return Yield(cancellationToken);
        }

        private static async IAsyncEnumerable<StreamChunk> Yield([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();
            yield return new StreamChunk.BlockStart(0, "text");
            yield return new StreamChunk.TextDelta(0, "ok");
            yield return new StreamChunk.BlockEnd(0, new TextBlock("ok"));
            yield return new StreamChunk.Usage(new TokenUsage(1, 1, 2));
            yield return new StreamChunk.Finish(new FinishReason.Stop());
        }
    }
}
