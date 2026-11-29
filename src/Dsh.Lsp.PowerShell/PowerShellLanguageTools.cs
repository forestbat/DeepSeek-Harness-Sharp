using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.PowerShell;

/**
 * PowerShell 的 B 档工具族: 作用域、命令与参数、类定义。
 *
 * 这三样是 PowerShell 解析器真正给出的东西; 类型系统层面它没有可报的内容, 所以不编一个。
 */
public sealed class PowerShellLanguageTools(PowerShellAnalyzer analyzer) : ILanguageToolProvider
{
    private const string LanguageId = "powershell";

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Gradual,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.FullResolution,
        LanguageConversions.Coercion,
        LanguageMemberKinds.Property | LanguageMemberKinds.Method,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        Tool("scope",
            "List the PowerShell variables grouped by the function they belong to, with every assignment and every read.",
            ScopeAsync),
        Tool("commands",
            "List the commands invoked in a PowerShell file with their parameters, in source order.",
            CommandsAsync),
        Tool("classes",
            "List the PowerShell classes and enums in a file with each member's declared type constraint.",
            ClassesAsync),
    ];

    private static ToolDefinition Tool(
        string name,
        string description,
        Func<JsonElement, ToolRunContext, Task<object?>> execute)
        => new()
        {
            Name = $"{LanguageId}_{name}",
            Description = description,
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = execute,
            IsConcurrencySafe = _ => true,
            TimeoutMs = (int)PowerShellOptions.DefaultTimeout.TotalMilliseconds,
            Disclosure = new ToolDisclosure($"lsp:{LanguageId}", $"PowerShell {name}."),
        };

    private async Task<object?> ScopeAsync(JsonElement args, ToolRunContext exec)
    {
        var result = await InvokeAsync(args, exec, "scope").ConfigureAwait(false);
        if (result is null)
            return Unavailable();
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(result.Value),
            ["functions"] = Nodes(result.Value, "functions", item => new JsonObject
            {
                ["name"] = LspJson.String(item, "name"),
                ["range"] = LspJson.Range(LspJson.Property(item, "range")) is { } range ? LspToolSupport.Range(range) : null,
            }),
            ["variables"] = Nodes(result.Value, "variables", item => new JsonObject
            {
                ["name"] = LspJson.String(item, "name"),
                ["scope"] = LspJson.String(item, "scope"),
                ["definitions"] = Ranges(LspJson.Property(item, "definitions")),
                ["uses"] = Ranges(LspJson.Property(item, "uses")),
            }),
            ["parseErrors"] = Nodes(result.Value, "errors", item => new JsonObject
            {
                ["message"] = LspJson.String(item, "message"),
                ["range"] = LspJson.Range(LspJson.Property(item, "range")) is { } range ? LspToolSupport.Range(range) : null,
            }),
        };
    }

    private async Task<object?> CommandsAsync(JsonElement args, ToolRunContext exec)
    {
        var result = await InvokeAsync(args, exec, "commands").ConfigureAwait(false);
        if (result is null)
            return Unavailable();
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(result.Value),
            ["commands"] = Nodes(result.Value, "commands", item => new JsonObject
            {
                ["name"] = LspJson.String(item, "name"),
                ["parameters"] = new JsonArray(LspJson.Items(LspJson.Property(item, "parameters"))
                    .Where(parameter => parameter.ValueKind == JsonValueKind.String)
                    .Select(parameter => (JsonNode?)parameter.GetString())
                    .ToArray()),
                ["range"] = LspJson.Range(LspJson.Property(item, "range")) is { } range ? LspToolSupport.Range(range) : null,
            }),
        };
    }

    private async Task<object?> ClassesAsync(JsonElement args, ToolRunContext exec)
    {
        var result = await InvokeAsync(args, exec, "classes").ConfigureAwait(false);
        if (result is null)
            return Unavailable();
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = Metadata(result.Value),
            ["types"] = Nodes(result.Value, "types", item => new JsonObject
            {
                ["name"] = LspJson.String(item, "name"),
                ["kind"] = LspJson.String(item, "kind"),
                ["range"] = LspJson.Range(LspJson.Property(item, "range")) is { } range ? LspToolSupport.Range(range) : null,
                ["members"] = Nodes(item, "members", member => new JsonObject
                {
                    ["name"] = LspJson.String(member, "name"),
                    ["kind"] = LspJson.String(member, "kind"),
                    ["type"] = LspJson.String(member, "type"),
                }),
            }),
        };
    }

    private async Task<JsonElement?> InvokeAsync(JsonElement args, ToolRunContext exec, string kind)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var path = PathOf(document);
        return path is null ? null : await analyzer.InvokeAsync(kind, path, exec.Signal).ConfigureAwait(false);
    }

    private static string? PathOf(LspDocument document)
        => LspDocumentUri.TryGetPath(document.Uri, out var path) && File.Exists(path) ? Path.GetFullPath(path) : null;

    private JsonObject Metadata(JsonElement result)
    {
        var errors = LspJson.Items(LspJson.Property(result, "errors")).Count;
        return LspToolSupport.Metadata(
            analyzer.Name,
            errors > 0,
            errors > 0 ? $"{errors} parse error(s) in this file" : null);
    }

    private JsonObject Unavailable()
        => new()
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(analyzer.Name, true, analyzer.LastError ?? analyzer.Unavailable()),
        };

    private static JsonArray Nodes(JsonElement element, string property, Func<JsonElement, JsonObject> map)
        => new(LspJson.Items(LspJson.Property(element, property)).Select(item => (JsonNode?)map(item)).ToArray());

    private static JsonArray Ranges(JsonElement? element)
        => new(LspJson.Items(element)
            .Select(item => (JsonNode?)(LspJson.Range(item) is { } range ? LspToolSupport.Range(range) : null))
            .ToArray());
}
