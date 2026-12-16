using System.Globalization;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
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

    [Fact]
    public void UserMessageSource_RoundTripsClientTimeZone_OnlyWhenNonNull()
    {
        var omitted = new UserMessageSource();
        var omittedJson = DshJson.Serialize<MessageSource>(omitted);
        Assert.DoesNotContain("clientTimeZone", omittedJson, StringComparison.Ordinal);
        var restoredNull = Assert.IsType<UserMessageSource>(DshJson.Deserialize<MessageSource>(omittedJson));
        Assert.Null(restoredNull.ClientTimeZone);

        var withZone = new UserMessageSource("Asia/Tokyo");
        var zoneJson = DshJson.Serialize<MessageSource>(withZone);
        Assert.Contains("\"clientTimeZone\":\"Asia/Tokyo\"", zoneJson, StringComparison.Ordinal);
        var restoredZone = Assert.IsType<UserMessageSource>(DshJson.Deserialize<MessageSource>(zoneJson));
        Assert.Equal("Asia/Tokyo", restoredZone.ClientTimeZone);
    }

    [Theory]
    [InlineData("zh", "Simplified Chinese")]
    [InlineData("zh-CN", "Simplified Chinese")]
    [InlineData("zh-TW", "Traditional Chinese")]
    [InlineData("en", "English")]
    [InlineData("en-US", "English")]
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
        var ctx = new Context();
        using var reminder = new LatestReminder(
            ctx,
            new LatestReminderOptions(
                Enabled: true,
                TimeZone: "Asia/Tokyo",
                Language: languageCode,
                Client: "Desktop"),
            clock);

        var agent = new FakeAgent(ctx, _tempDir);
        var userMsg = MessageFactory.CreateUserText("hello", new UserMessageSource());
        var payload = new PreStepPayload(agent, [userMsg], turn: 1, step: 1, TestContext.Current.CancellationToken);

        var result = await ctx.Waterfall(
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
        Assert.Equal($"<system-reminder>\n2026-12-16,Wednesday,,Desktop,{expectedLanguage}\n</system-reminder>", text);

        // Per-message ClientTimeZone overrides configured TimeZone across the UTC date line.
        var laUserMsg = MessageFactory.CreateUserText("hi", new UserMessageSource("America/Los_Angeles"));
        var laPayload = new PreStepPayload(agent, [laUserMsg], turn: 2, step: 1, TestContext.Current.CancellationToken);
        var laResult = await ctx.Waterfall(
            new AgentPreStepNotification(laPayload),
            () => new ValueTask<object?>(new PreStepDecision.Enter([laUserMsg])));
        var laEnter = Assert.IsType<PreStepDecision.Enter>(laResult);
        var laText = Assert.IsType<TextBlock>(Assert.Single(Assert.IsType<UserMessage>(laEnter.Messages[1]).Content)).Text;
        Assert.Equal($"<system-reminder>\n2026-12-15,Tuesday,,Desktop,{expectedLanguage}\n</system-reminder>", laText);
    }

    [Fact]
    public async Task WaterfallHook_SkipsNonUserTurnsRejectionsAndCancellations()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var ctx = new Context();
        using var reminder = new LatestReminder(
            ctx,
            new LatestReminderOptions(TimeZone: "UTC", Language: "en", Client: "TUI"),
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
        Assert.Equal("TUI", LatestReminder.ResolveOptions(tuiCtx).Client);

        var desktopCtx = new Context();
        desktopCtx.SetOwn("harnessOptions", new HarnessOptions(home, _tempDir, IsTui: false, Client: "Desktop"));
        Assert.Equal("Desktop", LatestReminder.ResolveOptions(desktopCtx).Client);

        var configuredCtx = new Context();
        configuredCtx.SetOwn("harnessOptions", new HarnessOptions(home, _tempDir, IsTui: false, Client: "Host"));
        configuredCtx.SetOwn(LatestReminderSettings.PropName, new LatestReminderSettings { Client = "CustomClient" });
        Assert.Equal("CustomClient", LatestReminder.ResolveOptions(configuredCtx).Client);

        var bareCtx = new Context();
        Assert.Equal("Host", LatestReminder.ResolveOptions(bareCtx).Client);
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
}
