using System.Collections.Frozen;
using System.Globalization;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Agent;

public sealed record LatestReminderOptions(
    bool Enabled = true,
    string? TimeZone = null,
    string? Language = null,
    string? Client = null,
    bool HasExplicitClient = false);

/** Appends a snapshot user-turn reminder with current local date, weekday, client label, and language before model requests. */
public sealed class LatestReminder : IDisposable
{
    public const string PluginName = "latest-reminder";
    public const string DefaultClient = HarnessClientKinds.Host;

    private static readonly FrozenDictionary<string, string> LanguageNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["zh"] = "Simplified Chinese",
        ["zh-cn"] = "Simplified Chinese",
        ["zh-sg"] = "Simplified Chinese",
        ["zh-hans"] = "Simplified Chinese",
        ["zh-tw"] = "Traditional Chinese",
        ["zh-hk"] = "Traditional Chinese",
        ["zh-mo"] = "Traditional Chinese",
        ["zh-hant"] = "Traditional Chinese",
        ["en"] = "English",
        ["ja"] = "Japanese",
        ["es"] = "Spanish",
        ["fr"] = "French",
        ["de"] = "German",
        ["ru"] = "Russian",
        ["pt"] = "Portuguese",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private readonly TimeZoneInfo? _configuredTimeZone;
    private readonly string _language;
    private readonly string _client;
    private readonly bool _hasExplicitClient;
    private readonly TimeProvider _timeProvider;
    private readonly Logger _logger;
    private readonly Func<bool>? _unsubscribe;

    public LatestReminder(Context ctx, LatestReminderOptions? options = null, TimeProvider? timeProvider = null)
    {
        var resolved = options ?? new LatestReminderOptions();
        _configuredTimeZone = ValidateTimeZone(resolved.TimeZone);
        _language = ResolveLanguageName(resolved.Language);
        _client = NormalizeToken(resolved.Client, DefaultClient);
        _hasExplicitClient = resolved.HasExplicitClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = ctx.LoggerFor(PluginName);
        if (resolved.Enabled)
            _unsubscribe = ctx.OnWaterfall<AgentPreStepNotification>(PreStep, new EventOptions { Global = true });
    }

    public static LatestReminder Create(Context ctx, object? config = null, TimeProvider? timeProvider = null)
        => new(ctx, ResolveOptions(ctx, config), timeProvider);

    public static LatestReminderOptions ResolveOptions(Context ctx, object? config = null)
    {
        var settings = ctx.GetProp(LatestReminderSettings.PropName) as LatestReminderSettings;
        var harnessOptions = ctx.GetProp("harnessOptions") as HarnessOptions;
        var map = config as IReadOnlyDictionary<string, object?>;

        var enabled = ReadBool(map, "enabled") ?? settings?.Enabled ?? true;
        var timeZone = ReadString(map, "time_zone", "timeZone") ?? settings?.TimeZone;
        var language = ReadString(map, "language") ?? settings?.Language;
        var configuredClient = ReadString(map, "client") ?? settings?.Client;
        var hasExplicitClient = !string.IsNullOrWhiteSpace(configuredClient);
        var client = configuredClient
            ?? harnessOptions?.Client
            ?? (harnessOptions?.IsTui == true ? HarnessClientKinds.Tui : DefaultClient);

        return new LatestReminderOptions(enabled, timeZone, language, client, hasExplicitClient);
    }

    public static string ResolveLanguageName(string? language)
    {
        var candidate = !string.IsNullOrWhiteSpace(language)
            ? language.Trim()
            : CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrWhiteSpace(candidate))
            return "English";
        var normalized = candidate.Replace('_', '-');
        for (var tag = normalized; tag.Length > 0;)
        {
            if (LanguageNames.TryGetValue(tag, out var matched))
                return matched;
            var dash = tag.LastIndexOf('-');
            if (dash <= 0)
                break;
            tag = tag[..dash];
        }
        return NormalizeToken(normalized, "English");
    }

    public string FormatReminder(string? sessionClient = null)
    {
        var zone = _configuredTimeZone ?? TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(_timeProvider.GetUtcNow(), zone);
        var date = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var weekday = localNow.ToString("dddd", CultureInfo.InvariantCulture);
        var effectiveClient = _hasExplicitClient ? _client : NormalizeToken(sessionClient, _client);
        return $"<system-reminder>\n{date},{weekday},{effectiveClient},{_language}\n</system-reminder>";
    }

    public void Dispose() => _unsubscribe?.Invoke();

    private ValueTask<object?> PreStep(AgentPreStepNotification notification, Func<ValueTask<object?>> next)
        => HandlePreStepAsync(notification, next);

    private async ValueTask<object?> HandlePreStepAsync(AgentPreStepNotification notification, Func<ValueTask<object?>> next)
    {
        var decision = await next().ConfigureAwait(false);
        if (decision is not PreStepDecision.Enter enter || notification.Payload.Signal.IsCancellationRequested)
            return decision;
        try
        {
            if (HasReminderMessage(enter.Messages) || !HasUserMessage(enter.Messages))
                return decision;
            var sessionClient = SessionClientContext.TryGetClient(notification.Payload.Agent.Session);
            var reminder = MessageFactory.CreateUserText(
                FormatReminder(sessionClient),
                new PluginMessageSource(PluginName, ContextForms.Snapshot));
            return enter with { Messages = [.. enter.Messages, reminder] };
        }
        catch (OperationCanceledException) when (notification.Payload.Signal.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            _logger.Warn($"latest-reminder skipped: {error.Message}");
            return decision;
        }
    }

    private static TimeZoneInfo? ValidateTimeZone(string? timeZone)
    {
        if (string.IsNullOrWhiteSpace(timeZone))
            return null;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(timeZone.Trim(), out var resolved))
            return resolved;
        throw new RuntimeException("INVALID_TIME_ZONE", $"latest_reminder.time_zone is not a valid timezone identifier: {timeZone}");
    }

    private static bool HasReminderMessage(IReadOnlyList<Dsh.Llm.Message> messages)
        => messages.Any(message => message is UserMessage { Source: PluginMessageSource { Plugin: PluginName } });

    private static bool HasUserMessage(IReadOnlyList<Dsh.Llm.Message> messages)
        => messages.Any(message => message is UserMessage { Source: UserMessageSource });

    private static string NormalizeToken(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var sanitized = value.Trim().Replace('\r', ' ').Replace('\n', ' ').Replace(',', ' ').Trim();
        return sanitized.Length > 0 ? sanitized : fallback;
    }

    private static bool? ReadBool(IReadOnlyDictionary<string, object?>? map, string key)
        => map is not null && map.TryGetValue(key, out var raw) && raw is bool flag ? flag : null;

    private static string? ReadString(IReadOnlyDictionary<string, object?>? map, params string[] keys)
    {
        if (map is null)
            return null;
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var raw) && raw is string text)
                return text;
        }
        return null;
    }
}
