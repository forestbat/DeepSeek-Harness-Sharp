using System.Globalization;
using System.Text;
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

/** Reflection-free YAML (YamlStream) and JSON (JsonDocument/Utf8JsonWriter) parser and serializer. */
public static class SoftwareCatalogParser
{
    private static readonly Regex IntPattern = new("^[-+]?[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex FloatPattern = new(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$", RegexOptions.Compiled);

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

        var trimmed = text.TrimStart();
        return trimmed.StartsWith('{') ? ParseJson(text, sourceName) : ParseYaml(text, sourceName);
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

    public static string SerializeJson(CatalogMapValue map)
    {
        using MemoryStream ms = new();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            WriteJsonValue(writer, map);
        return Encoding.UTF8.GetString(ms.ToArray()) + Environment.NewLine;
    }

    public static string FormatJsonScalar(CatalogValue value)
    {
        using MemoryStream ms = new();
        using (var writer = new Utf8JsonWriter(ms))
            WriteJsonValue(writer, value);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string SerializeYaml(CatalogMapValue map)
    {
        if (map.Entries.Count == 0)
            return "{}" + Environment.NewLine;
        StringBuilder sb = new();
        WriteYamlMapping(sb, map, indent: 0);
        return sb.ToString();
    }

    public static (string NewContent, bool Changed, CatalogValue? PriorValue, bool KeyExisted) SetStructuredDottedKey(
        string? existingContent, string format, string dottedKey, CatalogValue value)
    {
        var parts = SplitDottedKey(dottedKey);
        var text = existingContent ?? "";
        var parsed = string.IsNullOrWhiteSpace(text)
            ? CatalogMapValue.Empty
            : ParseStructured(text, format, $"{format}-set");
        var keyExisted = TryGetByPath(parsed, parts, out var prior);
        if (keyExisted && ValuesEqual(prior, value))
            return (text, false, prior, true);

        var updatedMap = SetInMap(parsed, parts, 0, value);
        var rendered = SerializeStructured(updatedMap, format);
        return (rendered, true, prior, keyExisted);
    }

    public static (string NewContent, bool Changed) RestoreStructuredDottedKey(
        string? existingContent, string format, string dottedKey, bool keyExisted, CatalogValue? priorValue)
    {
        var parts = SplitDottedKey(dottedKey);
        var text = existingContent ?? "";
        var parsed = string.IsNullOrWhiteSpace(text)
            ? CatalogMapValue.Empty
            : ParseStructured(text, format, $"{format}-restore");
        var currentlyExists = TryGetByPath(parsed, parts, out var current);

        if (keyExisted && priorValue is not null)
        {
            if (currentlyExists && ValuesEqual(current, priorValue))
                return (text, false);
            var restoredMap = SetInMap(parsed, parts, 0, priorValue);
            return (SerializeStructured(restoredMap, format), true);
        }

        if (!currentlyExists)
            return (text, false);
        var prunedMap = RemoveInMap(parsed, parts, 0);
        return (SerializeStructured(prunedMap, format), true);
    }

    public static string[] SplitDottedKey(string dottedKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dottedKey);
        var parts = dottedKey.Split('.');
        if (parts.Length == 0 || parts.Any(string.IsNullOrWhiteSpace))
            throw new FormatException($"Invalid dotted key '{dottedKey}'.");
        return parts;
    }

    public static bool TryGetByPath(CatalogMapValue map, IReadOnlyList<string> path, out CatalogValue? value)
    {
        CatalogValue current = map;
        foreach (var part in path)
        {
            if (current is not CatalogMapValue sub || !sub.Entries.TryGetValue(part, out var next))
            {
                value = null;
                return false;
            }
            current = next;
        }
        value = current;
        return true;
    }

    public static bool ValuesEqual(CatalogValue? left, CatalogValue? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null || left.GetType() != right.GetType())
            return false;
        return (left, right) switch
        {
            (CatalogStringValue a, CatalogStringValue b) => string.Equals(a.Value, b.Value, StringComparison.Ordinal),
            (CatalogBoolValue a, CatalogBoolValue b) => a.Value == b.Value,
            (CatalogIntValue a, CatalogIntValue b) => a.Value == b.Value,
            (CatalogDoubleValue a, CatalogDoubleValue b) => BitConverter.DoubleToInt64Bits(a.Value) == BitConverter.DoubleToInt64Bits(b.Value),
            (CatalogArrayValue a, CatalogArrayValue b) => a.Items.Count == b.Items.Count && a.Items.Zip(b.Items).All(pair => ValuesEqual(pair.First, pair.Second)),
            (CatalogMapValue a, CatalogMapValue b) => a.Entries.Count == b.Entries.Count && a.Entries.All(pair => b.Entries.TryGetValue(pair.Key, out var bv) && ValuesEqual(pair.Value, bv)),
            _ => false,
        };
    }

    public static CatalogValue ParseScalarOrRaw(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length > 0 && trimmed[0] is '"' or '[' or '{')
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (ConvertJsonElement(doc.RootElement, "scalar") is { } jsonVal)
                    return jsonVal;
            }
            catch (JsonException)
            {
            }
        }
        if (string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase))
            return new CatalogBoolValue(true);
        if (string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
            return new CatalogBoolValue(false);
        if (IntPattern.IsMatch(trimmed) && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
            return new CatalogIntValue(i);
        if (FloatPattern.IsMatch(trimmed) && double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return new CatalogDoubleValue(d);
        return new CatalogStringValue(raw);
    }

    private static CatalogMapValue ParseStructured(string text, string format, string sourceName)
        => string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
            ? ParseJson(text, sourceName)
            : ParseYaml(text, sourceName);

    private static string SerializeStructured(CatalogMapValue map, string format)
        => string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
            ? SerializeJson(map)
            : SerializeYaml(map);

    private static CatalogMapValue SetInMap(CatalogMapValue map, string[] parts, int depth, CatalogValue value)
    {
        Dictionary<string, CatalogValue> copy = new(map.Entries, StringComparer.Ordinal);
        var key = parts[depth];
        if (depth == parts.Length - 1)
        {
            copy[key] = value;
            return new CatalogMapValue(copy);
        }

        var child = copy.TryGetValue(key, out var existing) && existing is CatalogMapValue sub
            ? sub
            : CatalogMapValue.Empty;
        copy[key] = SetInMap(child, parts, depth + 1, value);
        return new CatalogMapValue(copy);
    }

    private static CatalogMapValue RemoveInMap(CatalogMapValue map, string[] parts, int depth)
    {
        var key = parts[depth];
        if (!map.Entries.TryGetValue(key, out var existing))
            return map;
        Dictionary<string, CatalogValue> copy = new(map.Entries, StringComparer.Ordinal);
        if (depth == parts.Length - 1)
        {
            copy.Remove(key);
            return new CatalogMapValue(copy);
        }
        if (existing is not CatalogMapValue sub)
            return map;
        var updatedSub = RemoveInMap(sub, parts, depth + 1);
        if (updatedSub.Entries.Count == 0)
            copy.Remove(key);
        else
            copy[key] = updatedSub;
        return new CatalogMapValue(copy);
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
                var key = keyScalar.Value;
                var converted = ConvertYamlNode(valueNode, sourceName, visiting);
                if (converted is null)
                    continue;
                if (!entries.TryAdd(key, converted))
                    throw new FormatException($"Duplicate YAML key '{key}' in {sourceName}.");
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
        if (IntPattern.IsMatch(raw) && long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
            return new CatalogIntValue(i);
        if (FloatPattern.IsMatch(raw) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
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

    private static void WriteJsonValue(Utf8JsonWriter writer, CatalogValue value)
    {
        switch (value)
        {
            case CatalogStringValue s:
                writer.WriteStringValue(s.Value);
                break;
            case CatalogBoolValue b:
                writer.WriteBooleanValue(b.Value);
                break;
            case CatalogIntValue i:
                writer.WriteNumberValue(i.Value);
                break;
            case CatalogDoubleValue d:
                writer.WriteNumberValue(d.Value);
                break;
            case CatalogArrayValue a:
                writer.WriteStartArray();
                foreach (var item in a.Items)
                    WriteJsonValue(writer, item);
                writer.WriteEndArray();
                break;
            case CatalogMapValue m:
                writer.WriteStartObject();
                foreach (var (key, val) in m.Entries)
                {
                    writer.WritePropertyName(key);
                    WriteJsonValue(writer, val);
                }
                writer.WriteEndObject();
                break;
        }
    }

    private static void WriteYamlMapping(StringBuilder sb, CatalogMapValue map, int indent)
    {
        var pad = new string(' ', indent);
        foreach (var (key, val) in map.Entries)
        {
            var formattedKey = FormatYamlKey(key);
            switch (val)
            {
                case CatalogMapValue sub when sub.Entries.Count > 0:
                    sb.Append(pad).Append(formattedKey).AppendLine(":");
                    WriteYamlMapping(sb, sub, indent + 2);
                    break;
                case CatalogMapValue:
                    sb.Append(pad).Append(formattedKey).AppendLine(": {}");
                    break;
                case CatalogArrayValue arr when arr.Items.Count > 0:
                    sb.Append(pad).Append(formattedKey).AppendLine(":");
                    WriteYamlSequence(sb, arr, indent + 2);
                    break;
                case CatalogArrayValue:
                    sb.Append(pad).Append(formattedKey).AppendLine(": []");
                    break;
                default:
                    sb.Append(pad).Append(formattedKey).Append(": ").AppendLine(FormatYamlScalar(val));
                    break;
            }
        }
    }

    private static void WriteYamlSequence(StringBuilder sb, CatalogArrayValue array, int indent)
    {
        var pad = new string(' ', indent);
        foreach (var item in array.Items)
        {
            switch (item)
            {
                case CatalogMapValue sub when sub.Entries.Count > 0:
                    sb.Append(pad).AppendLine("-");
                    WriteYamlMapping(sb, sub, indent + 2);
                    break;
                case CatalogMapValue:
                    sb.Append(pad).AppendLine("- {}");
                    break;
                case CatalogArrayValue nested when nested.Items.Count > 0:
                    sb.Append(pad).AppendLine("-");
                    WriteYamlSequence(sb, nested, indent + 2);
                    break;
                case CatalogArrayValue:
                    sb.Append(pad).AppendLine("- []");
                    break;
                default:
                    sb.Append(pad).Append("- ").AppendLine(FormatYamlScalar(item));
                    break;
            }
        }
    }

    private static string FormatYamlKey(string key)
        => IsSafeYamlPlainKey(key) ? key : QuoteYamlDouble(key);

    private static string FormatYamlScalar(CatalogValue value) => value switch
    {
        CatalogStringValue s => QuoteYamlDouble(s.Value),
        CatalogBoolValue b => b.Value ? "true" : "false",
        CatalogIntValue i => i.Value.ToString(CultureInfo.InvariantCulture),
        CatalogDoubleValue d => d.Value.ToString("R", CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException($"Unsupported YAML scalar {value.GetType().Name}."),
    };

    private static bool IsSafeYamlPlainKey(string key)
    {
        if (key.Length == 0 || key is "null" or "Null" or "NULL" or "~" or "true" or "false" or "True" or "False")
            return false;
        foreach (var ch in key)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
                return false;
        }
        return true;
    }

    private static string QuoteYamlDouble(string value)
    {
        StringBuilder sb = new(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                default:
                    if (ch < ' ')
                        sb.Append($"\\u{(int)ch:X4}");
                    else
                        sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }
}
