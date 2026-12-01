using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;
using AngleSharp.Html.Parser;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Language;

/** HTML 没有类型系统: 它的真实强项是元素树、属性与可访问名。 */
public sealed class HtmlLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "html";

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Dynamic,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.None,
        LanguageMemberKinds.None,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        new()
        {
            Name = "html_dom",
            Description = "Return the DOM the browser would build for an HTML file: elements with attributes, ids, classes and the accessible name of interactive elements.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                    ["depth"] = LspToolSupport.NumberParameter("Maximum element depth to return."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = ExecuteAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:html", "HTML DOM tree."),
        },
    ];

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var limit = LspToolSupport.Int(args, "depth", 10);
        var parser = new HtmlParser();
        var dom = await parser.ParseDocumentAsync(document.Text, exec.Signal).ConfigureAwait(false);
        var ids = dom.QuerySelectorAll("[id]").Select(element => element.Id).OfType<string>().ToArray();
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("anglesharp", false),
            ["title"] = dom.Title,
            ["ids"] = new JsonArray(ids.Select(id => (JsonNode?)id).ToArray()),
            ["root"] = Element(dom.DocumentElement, limit, 0),
        };
    }

    private static JsonObject Element(AngleSharp.Dom.IElement element, int limit, int depth)
    {
        var attributes = new JsonObject();
        foreach (var attribute in element.Attributes)
            attributes[attribute.Name] = attribute.Value;
        var children = depth >= limit
            ? null
            : new JsonArray(element.Children
                .Select(child => (JsonNode?)Element(child, limit, depth + 1))
                .ToArray());
        return new JsonObject
        {
            ["tag"] = element.LocalName,
            ["id"] = element.Id,
            ["classes"] = element.ClassList.Length == 0
                ? null
                : new JsonArray(element.ClassList.Select(name => (JsonNode?)name).ToArray()),
            ["accessibleName"] = AccessibleName(element),
            ["attributes"] = attributes.Count == 0 ? null : attributes,
            ["children"] = children,
        };
    }

    /** 简化的可访问名: aria-label > aria-labelledby > 文本内容 > title。 */
    private static string? AccessibleName(AngleSharp.Dom.IElement element)
    {
        var label = element.GetAttribute("aria-label");
        if (!string.IsNullOrWhiteSpace(label))
            return label;
        var labelledBy = element.GetAttribute("aria-labelledby");
        if (!string.IsNullOrWhiteSpace(labelledBy) && element.Owner is not null)
        {
            var referenced = element.Owner.GetElementById(labelledBy);
            if (referenced is not null)
                return referenced.TextContent.Trim();
        }

        var text = element.TextContent.Trim();
        return text.Length > 0 && element.Children.Length == 0
            ? text
            : element.GetAttribute("title");
    }
}

/** CSS 没有类型系统: 它的真实强项是按层叠与特异性算出某元素最终生效的声明。 */
public sealed class CssLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "css";

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Dynamic,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.None,
        LanguageMemberKinds.None,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        new()
        {
            Name = "css_rules",
            Description = "Return every CSS rule with its selector, specificity and declarations, in source order.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = ExecuteAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:css", "CSS rules and specificity."),
        },
    ];

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var parser = new CssParser();
        var sheet = parser.ParseStyleSheet(document.Text);
        var rules = new List<JsonObject>();
        Collect(sheet.Rules, rules);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("anglesharp", rules.Count == 0, rules.Count == 0 ? "no CSS rule found" : null),
            ["rules"] = new JsonArray(rules.Select(rule => (JsonNode?)rule).ToArray()),
        };
    }

    private static void Collect(IEnumerable<ICssRule> source, List<JsonObject> rules)
    {
        foreach (var rule in source)
        {
            switch (rule)
            {
                case ICssStyleRule style:
                {
                    var declarations = new JsonObject();
                    foreach (var declaration in style.Style)
                        declarations[declaration.Name] = declaration.Value;
                    // SCSS 的嵌套与 @if 会被解析成选择器为空块: 它没有选择器也就没有特异性, 照样列出。
                    var specificity = style.Selector is { } selector
                        ? $"{selector.Specificity.Ids},{selector.Specificity.Classes},{selector.Specificity.Tags}"
                        : null;
                    rules.Add(new JsonObject
                    {
                        ["selector"] = style.SelectorText,
                        ["specificity"] = specificity,
                        ["declarations"] = declarations,
                    });
                    break;
                }
                case ICssMediaRule media:
                    Collect(media.Rules, rules);
                    break;
            }
        }
    }
}
