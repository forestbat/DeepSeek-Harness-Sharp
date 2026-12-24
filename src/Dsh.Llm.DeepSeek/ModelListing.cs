using System.Collections.Concurrent;
using System.Text.Json;

namespace Dsh.Llm.DeepSeek;

public sealed record DeepSeekListedModel(
    string Id,
    string? Name = null,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    IReadOnlyList<string>? InputModalities = null,
    IReadOnlyList<string>? Efforts = null,
    string? DefaultEffort = null,
    string? SystemPromptUpdate = null,
    string? ToolUpdate = null);

/**
 * Queries GET /models for the active credential and decodes endpoint-declared model capabilities.
 */
public sealed class DeepSeekModelListing
{
    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(10);

    private readonly Func<CancellationToken, Task<LlmCredential>> _resolveCredential;
    private readonly string _listingUrl;
    private readonly HttpClient _http;
    private readonly string _userAgent;
    private readonly BackgroundRefreshGate _gate = new(RefreshCooldown);
    private readonly ConcurrentDictionary<string, DeepSeekListedModel> _byId = new(StringComparer.Ordinal);
    private volatile IReadOnlyList<DeepSeekListedModel> _entries = [];

    public DeepSeekModelListing(
        string baseUrl,
        Func<CancellationToken, Task<LlmCredential>> resolveCredential,
        HttpClient http,
        string? userAgent = null)
    {
        _listingUrl = MessagesApi.ListingUrl(baseUrl);
        _resolveCredential = resolveCredential;
        _http = http;
        _userAgent = userAgent ?? AppIdentity.Default.UserAgent;
    }

    /** Preset listing for deterministic unit tests and fixed configurations without network discovery. */
    public DeepSeekModelListing(IReadOnlyList<DeepSeekListedModel> entries)
    {
        _listingUrl = "";
        _resolveCredential = _ => throw new InvalidOperationException("a preset model listing has no endpoint to query");
        _http = new HttpClient();
        _userAgent = AppIdentity.Default.UserAgent;
        foreach (var entry in entries)
            _byId[entry.Id] = entry;
        _entries = entries;
    }

    public IReadOnlyList<DeepSeekListedModel> Entries => _entries;

    public DeepSeekListedModel? Find(string model)
        => _byId.TryGetValue(model, out var listed) ? listed : null;

    public void RequestRefresh()
    {
        if (_entries.Count > 0 || !_gate.TryBegin())
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            finally
            {
                _gate.End();
            }
        });
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(100));
        var token = timeout.Token;
        var credential = await _resolveCredential(token).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, _listingUrl);
        credential.Apply(request);
        request.Headers.TryAddWithoutValidation("user-agent", _userAgent);
        using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        var entries = Parse(json);
        foreach (var entry in entries)
            _byId[entry.Id] = entry;
        if (entries.Count > 0)
            _entries = entries;
    }

    public static IReadOnlyList<DeepSeekListedModel> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var entries = new List<DeepSeekListedModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in data.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || String(entry, "id") is not { Length: > 0 } id || !seen.Add(id))
                continue;

            var effort = entry.TryGetProperty("effort", out var effortElement) && effortElement.ValueKind == JsonValueKind.Object
                ? effortElement
                : default;
            var messagesCap = entry.TryGetProperty("api_capabilities", out var caps)
                && caps.ValueKind == JsonValueKind.Object
                && caps.TryGetProperty("anthropic_messages", out var messages)
                && messages.ValueKind == JsonValueKind.Object
                    ? messages
                    : default;

            entries.Add(new DeepSeekListedModel(
                id,
                String(entry, "name"),
                Int(entry, "context_window"),
                Int(entry, "max_output_tokens"),
                Strings(entry, "input_modalities"),
                effort.ValueKind == JsonValueKind.Object ? Strings(effort, "supported_levels") : null,
                effort.ValueKind == JsonValueKind.Object ? String(effort, "default_level") : null,
                messagesCap.ValueKind == JsonValueKind.Object ? String(messagesCap, "system_prompt_update") : null,
                messagesCap.ValueKind == JsonValueKind.Object ? String(messagesCap, "tool_update") : null));
        }
        return entries;
    }

    private static string? String(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? Int(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0
            ? number
            : null;

    private static IReadOnlyList<string>? Strings(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return null;
        var items = value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .Where(item => item.Length > 0)
            .ToList();
        return items.Count == 0 ? null : items;
    }
}
