using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Dsh.Software.Serialization;

public abstract record CatalogValue
{
    public string? AsString() => this is CatalogStringValue s ? s.Value : null;
    public bool? AsBool() => this is CatalogBoolValue b ? b.Value : null;
    public long? AsInt() => this is CatalogIntValue i ? i.Value : null;
    public double? AsDouble() => this is CatalogDoubleValue d ? d.Value : this is CatalogIntValue i ? i.Value : null;
    public IReadOnlyList<CatalogValue>? AsArray() => this is CatalogArrayValue a ? a.Items : null;
    public CatalogMapValue? AsMap() => this as CatalogMapValue;

    public string AsScalarString() => this switch
    {
        CatalogStringValue s => s.Value,
        CatalogBoolValue b => b.Value ? "true" : "false",
        CatalogIntValue i => i.Value.ToString(CultureInfo.InvariantCulture),
        CatalogDoubleValue d => d.Value.ToString(CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException($"Expected scalar catalog value, found {GetType().Name}."),
    };
}

public sealed record CatalogStringValue(string Value) : CatalogValue;
public sealed record CatalogBoolValue(bool Value) : CatalogValue;
public sealed record CatalogIntValue(long Value) : CatalogValue;
public sealed record CatalogDoubleValue(double Value) : CatalogValue;
public sealed record CatalogArrayValue(IReadOnlyList<CatalogValue> Items) : CatalogValue;
public sealed record CatalogMapValue(IReadOnlyDictionary<string, CatalogValue> Entries) : CatalogValue
{
    public static CatalogMapValue Empty { get; } = new(new Dictionary<string, CatalogValue>(StringComparer.Ordinal));
}

/** Reflection-free YAML (YamlStream) and JSON (JsonDocument) parser for catalog layers. */
public static partial class SoftwareCatalogParser
{
    [GeneratedRegex("^[-+]?[0-9]+$")]
    private static partial Regex IntPattern();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex FloatPattern();

    public static CatalogMapValue Parse(string text, string sourceName = "<yaml>")
    {
        ArgumentNullException.ThrowIfNull(text);
        if (sourceName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return ParseJson(text, sourceName);
        if (sourceName.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
            sourceName.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
        {
            return ParseYaml(text, sourceName);
        }

        return text.AsSpan().TrimStart().StartsWith('{')
            ? ParseJson(text, sourceName)
            : ParseYaml(text, sourceName);
    }

    public static CatalogMapValue ParseYaml(string text, string sourceName = "<yaml>")
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text))
            return CatalogMapValue.Empty;

        var stream = new YamlStream();
        try
        {
            using var reader = new StringReader(text);
            stream.Load(reader);
        }
        catch (YamlException error)
        {
            throw new FormatException($"Invalid YAML in {sourceName}: {error.Message}", error);
        }

        if (stream.Documents.Count == 0)
            return CatalogMapValue.Empty;
        if (stream.Documents.Count > 1)
            throw new FormatException($"Expected a single YAML document in {sourceName}.");

        var root = stream.Documents[0].RootNode;
        if (root is YamlScalarNode scalar && IsPlainNull(scalar))
            return CatalogMapValue.Empty;
        if (root is not YamlMappingNode mapping)
            throw new FormatException($"Root YAML value must be a mapping in {sourceName}.");

        HashSet<YamlNode> visiting = new(ReferenceEqualityComparer.Instance);
        return ConvertYamlMapping(mapping, sourceName, visiting);
    }

    public static CatalogMapValue ParseJson(string text, string sourceName = "<json>")
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(text))
            return CatalogMapValue.Empty;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch (JsonException error)
        {
            throw new FormatException($"Invalid JSON in {sourceName}: {error.Message}", error);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException($"Root JSON value must be an object in {sourceName}.");
            return ConvertJsonObject(doc.RootElement, sourceName);
        }
    }

    public static CatalogMapValue MergeMaps(CatalogMapValue baseMap, CatalogMapValue overlay)
    {
        Dictionary<string, CatalogValue> merged = new(baseMap.Entries, StringComparer.Ordinal);
        foreach (var (key, value) in overlay.Entries)
        {
            if (value is CatalogMapValue overlayMap &&
                merged.TryGetValue(key, out var existing) &&
                existing is CatalogMapValue baseSubMap)
            {
                merged[key] = MergeMaps(baseSubMap, overlayMap);
            }
            else
            {
                merged[key] = value;
            }
        }
        return new CatalogMapValue(merged);
    }

    private static CatalogMapValue ConvertYamlMapping(YamlMappingNode mapping, string sourceName, HashSet<YamlNode> visiting)
    {
        if (!visiting.Add(mapping))
            throw new FormatException($"Cyclic YAML alias detected in {sourceName}.");
        try
        {
            Dictionary<string, CatalogValue> entries = new(mapping.Children.Count, StringComparer.Ordinal);
            foreach (var (keyNode, valueNode) in mapping.Children)
            {
                if (keyNode is not YamlScalarNode keyScalar || string.IsNullOrEmpty(keyScalar.Value))
                    throw new FormatException($"YAML mapping keys must be non-empty strings in {sourceName}.");
                var converted = ConvertYamlNode(valueNode, sourceName, visiting);
                if (converted is null)
                    continue;
                if (!entries.TryAdd(keyScalar.Value, converted))
                    throw new FormatException($"Duplicate YAML key '{keyScalar.Value}' in {sourceName}.");
            }
            return new CatalogMapValue(entries);
        }
        finally
        {
            visiting.Remove(mapping);
        }
    }

    private static CatalogValue? ConvertYamlNode(YamlNode node, string sourceName, HashSet<YamlNode> visiting) => node switch
    {
        YamlScalarNode scalar => ConvertYamlScalar(scalar),
        YamlSequenceNode seq => ConvertYamlSequence(seq, sourceName, visiting),
        YamlMappingNode map => ConvertYamlMapping(map, sourceName, visiting),
        _ => throw new FormatException($"Unsupported YAML node '{node.GetType().Name}' in {sourceName}."),
    };

    private static CatalogArrayValue ConvertYamlSequence(YamlSequenceNode seq, string sourceName, HashSet<YamlNode> visiting)
    {
        if (!visiting.Add(seq))
            throw new FormatException($"Cyclic YAML alias detected in {sourceName}.");
        try
        {
            List<CatalogValue> items = new(seq.Children.Count);
            foreach (var child in seq.Children)
            {
                var converted = ConvertYamlNode(child, sourceName, visiting)
                    ?? throw new FormatException($"YAML sequence entries cannot be null in {sourceName}.");
                items.Add(converted);
            }
            return new CatalogArrayValue(items);
        }
        finally
        {
            visiting.Remove(seq);
        }
    }

    private static CatalogValue? ConvertYamlScalar(YamlScalarNode scalar)
    {
        var raw = scalar.Value ?? "";
        if (scalar.Style != ScalarStyle.Plain)
            return new CatalogStringValue(raw);

        if (IsPlainNull(scalar))
            return null;
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
            return new CatalogBoolValue(true);
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
            return new CatalogBoolValue(false);
        if (IntPattern().IsMatch(raw) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
            return new CatalogIntValue(i);
        if (FloatPattern().IsMatch(raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return new CatalogDoubleValue(d);
        return new CatalogStringValue(raw);
    }

    private static bool IsPlainNull(YamlScalarNode scalar)
        => scalar.Style == ScalarStyle.Plain &&
           scalar.Value is null or "" or "null" or "Null" or "NULL" or "~";

    private static CatalogMapValue ConvertJsonObject(JsonElement element, string sourceName)
    {
        Dictionary<string, CatalogValue> entries = new(StringComparer.Ordinal);
        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Null)
                continue;
            var converted = ConvertJsonElement(prop.Value, sourceName);
            if (converted is null)
                continue;
            if (!entries.TryAdd(prop.Name, converted))
                throw new FormatException($"Duplicate JSON property '{prop.Name}' in {sourceName}.");
        }
        return new CatalogMapValue(entries);
    }

    private static CatalogValue? ConvertJsonElement(JsonElement element, string sourceName) => element.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => new CatalogStringValue(element.GetString() ?? ""),
        JsonValueKind.True => new CatalogBoolValue(true),
        JsonValueKind.False => new CatalogBoolValue(false),
        JsonValueKind.Number => element.TryGetInt64(out var i)
            ? new CatalogIntValue(i)
            : new CatalogDoubleValue(element.GetDouble()),
        JsonValueKind.Object => ConvertJsonObject(element, sourceName),
        JsonValueKind.Array => new CatalogArrayValue(ConvertJsonArray(element, sourceName)),
        _ => throw new FormatException($"Unsupported JSON token '{element.ValueKind}' in {sourceName}."),
    };

    private static List<CatalogValue> ConvertJsonArray(JsonElement element, string sourceName)
    {
        List<CatalogValue> items = [];
        foreach (var child in element.EnumerateArray())
        {
            var converted = ConvertJsonElement(child, sourceName)
                ?? throw new FormatException($"JSON array entries cannot be null in {sourceName}.");
            items.Add(converted);
        }
        return items;
    }
}
