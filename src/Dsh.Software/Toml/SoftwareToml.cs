using System.Globalization;
using System.Text;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Dsh.Software.Toml;

public abstract record TomlValue
{
    public string? AsString() => this is TomlStringValue s ? s.Value : null;
    public bool? AsBool() => this is TomlBoolValue b ? b.Value : null;
    public long? AsInt() => this is TomlIntValue i ? i.Value : null;
    public double? AsDouble() => this is TomlDoubleValue d ? d.Value : this is TomlIntValue i ? i.Value : null;
    public IReadOnlyList<TomlValue>? AsArray() => this is TomlArrayValue a ? a.Items : null;
    public TomlTableValue? AsTable() => this as TomlTableValue;

    public string AsScalarString() => this switch
    {
        TomlStringValue s => s.Value,
        TomlBoolValue b => b.Value ? "true" : "false",
        TomlIntValue i => i.Value.ToString(CultureInfo.InvariantCulture),
        TomlDoubleValue d => d.Value.ToString(CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException($"Expected scalar TOML value, found {GetType().Name}."),
    };
}

public sealed record TomlStringValue(string Value) : TomlValue;
public sealed record TomlBoolValue(bool Value) : TomlValue;
public sealed record TomlIntValue(long Value) : TomlValue;
public sealed record TomlDoubleValue(double Value) : TomlValue;
public sealed record TomlArrayValue(IReadOnlyList<TomlValue> Items) : TomlValue;
public sealed record TomlTableValue(IReadOnlyDictionary<string, TomlValue> Entries) : TomlValue;

/** Reflection-free TOML parser, serializer, and format-preserving key editor backed by Tomlyn's syntax tree. */
public static class SoftwareToml
{
    public static TomlTableValue Parse(string text, string sourceName = "<toml>")
    {
        ArgumentNullException.ThrowIfNull(text);
        DocumentSyntax doc;
        try
        {
            doc = SyntaxParser.ParseStrict(text, sourceName);
        }
        catch (Tomlyn.TomlException error)
        {
            throw new FormatException($"Invalid TOML in {sourceName}: {error.Message}", error);
        }
        if (doc.HasErrors)
        {
            var errors = string.Join("; ", doc.Diagnostics.Select(d => d.ToString()));
            throw new FormatException($"Invalid TOML in {sourceName}: {errors}");
        }

        Dictionary<string, object> root = new(StringComparer.Ordinal);
        foreach (var kv in doc.KeyValues)
            InsertKeyValue(root, kv, sourceName);

        foreach (var table in doc.Tables)
        {
            var path = ReadKeyParts(table.Name);
            if (table is TableArraySyntax)
            {
                var list = EnsureTableArray(root, path, sourceName);
                Dictionary<string, object> item = new(StringComparer.Ordinal);
                foreach (var kv in table.Items)
                    InsertKeyValue(item, kv, sourceName);
                list.Add(item);
            }
            else
            {
                var target = EnsureTable(root, path, sourceName);
                foreach (var kv in table.Items)
                    InsertKeyValue(target, kv, sourceName);
            }
        }

        return FreezeTable(root);
    }

    public static TomlTableValue MergeTables(TomlTableValue baseTable, TomlTableValue overlay)
    {
        Dictionary<string, TomlValue> merged = new(baseTable.Entries, StringComparer.Ordinal);
        foreach (var (key, value) in overlay.Entries)
        {
            if (value is TomlTableValue overlayTable &&
                merged.TryGetValue(key, out var existing) &&
                existing is TomlTableValue baseSubTable)
            {
                merged[key] = MergeTables(baseSubTable, overlayTable);
            }
            else
            {
                merged[key] = value;
            }
        }
        return new TomlTableValue(merged);
    }

    public static string Serialize(TomlTableValue table)
    {
        StringBuilder sb = new();
        SerializeTable(sb, [], table);
        return sb.ToString();
    }

    public static string FormatValue(TomlValue value) => value switch
    {
        TomlStringValue s => QuoteString(s.Value),
        TomlBoolValue b => b.Value ? "true" : "false",
        TomlIntValue i => i.Value.ToString(CultureInfo.InvariantCulture),
        TomlDoubleValue d => d.Value.ToString("R", CultureInfo.InvariantCulture),
        TomlArrayValue a => $"[{string.Join(", ", a.Items.Select(FormatValue))}]",
        TomlTableValue t => $"{{ {string.Join(", ", t.Entries.Select(pair => $"{FormatKeySegment(pair.Key)} = {FormatValue(pair.Value)}"))} }}",
        _ => throw new NotSupportedException($"Unsupported TOML value {value.GetType().Name}."),
    };

    public static (string NewContent, bool Changed, TomlValue? PriorValue, bool KeyExisted) SetDottedKey(
        string? existingContent, string dottedKey, TomlValue value)
    {
        var parts = SplitDottedKey(dottedKey);
        var text = existingContent ?? "";
        var parsed = text.Length == 0 ? new TomlTableValue(new Dictionary<string, TomlValue>(StringComparer.Ordinal)) : Parse(text, "toml-set");
        var keyExisted = TryGetByPath(parsed, parts, out var prior);
        if (keyExisted && ValuesEqual(prior, value))
            return (text, false, prior, true);

        var updated = EditDocumentSetKey(text, parts, value);
        return (updated, true, prior, keyExisted);
    }

    public static (string NewContent, bool Changed) RestoreDottedKey(
        string? existingContent, string dottedKey, bool keyExisted, TomlValue? priorValue)
    {
        var parts = SplitDottedKey(dottedKey);
        var text = existingContent ?? "";
        var parsed = text.Length == 0 ? new TomlTableValue(new Dictionary<string, TomlValue>(StringComparer.Ordinal)) : Parse(text, "toml-restore");
        var currentlyExists = TryGetByPath(parsed, parts, out var current);

        if (keyExisted && priorValue is not null)
        {
            if (currentlyExists && ValuesEqual(current, priorValue))
                return (text, false);
            return (EditDocumentSetKey(text, parts, priorValue), true);
        }

        if (!currentlyExists)
            return (text, false);
        return (EditDocumentRemoveKey(text, parts), true);
    }

    public static string[] SplitDottedKey(string dottedKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dottedKey);
        DocumentSyntax parsed;
        try
        {
            parsed = SyntaxParser.ParseStrict($"{dottedKey} = true", "key");
        }
        catch (Tomlyn.TomlException error)
        {
            throw new FormatException($"Invalid TOML key '{dottedKey}': {error.Message}", error);
        }
        var keySyntax = parsed.KeyValues.FirstOrDefault()?.Key
            ?? throw new FormatException($"Invalid TOML key '{dottedKey}'.");
        var parts = ReadKeyParts(keySyntax);
        return parts.Length > 0 ? parts : throw new FormatException($"Invalid TOML key '{dottedKey}'.");
    }

    public static bool TryGetByPath(TomlTableValue table, IReadOnlyList<string> path, out TomlValue? value)
    {
        TomlValue current = table;
        foreach (var part in path)
        {
            if (current is not TomlTableValue sub || !sub.Entries.TryGetValue(part, out var next))
            {
                value = null;
                return false;
            }
            current = next;
        }
        value = current;
        return true;
    }

    public static bool ValuesEqual(TomlValue? left, TomlValue? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null || left.GetType() != right.GetType())
            return false;
        return (left, right) switch
        {
            (TomlStringValue a, TomlStringValue b) => string.Equals(a.Value, b.Value, StringComparison.Ordinal),
            (TomlBoolValue a, TomlBoolValue b) => a.Value == b.Value,
            (TomlIntValue a, TomlIntValue b) => a.Value == b.Value,
            (TomlDoubleValue a, TomlDoubleValue b) => BitConverter.DoubleToInt64Bits(a.Value) == BitConverter.DoubleToInt64Bits(b.Value),
            (TomlArrayValue a, TomlArrayValue b) => a.Items.Count == b.Items.Count && a.Items.Zip(b.Items).All(pair => ValuesEqual(pair.First, pair.Second)),
            (TomlTableValue a, TomlTableValue b) => a.Entries.Count == b.Entries.Count && a.Entries.All(pair => b.Entries.TryGetValue(pair.Key, out var bv) && ValuesEqual(pair.Value, bv)),
            _ => false,
        };
    }

    private static string EditDocumentSetKey(string text, string[] parts, TomlValue value)
    {
        var doc = SyntaxParser.Parse(text, "edit");
        var leafKey = parts[^1];
        var tableParts = parts[..^1];
        var formatted = FormatValue(value);

        // First look for an exact dotted or section key match to update in place while keeping comments.
        var match = FindMatchingKeyValue(doc, parts);
        if (match is not null)
        {
            var span = match.Value!.Span;
            if (span.Offset >= 0 && span.Offset + span.Length <= text.Length)
                return string.Concat(text.AsSpan(0, span.Offset), formatted, text.AsSpan(span.Offset + span.Length));
        }

        // Next look for an exact [table] header where we can insert at the end of its items.
        if (tableParts.Length > 0)
        {
            var matchingTable = doc.Tables.OfType<TableSyntax>()
                .FirstOrDefault(table => ReadKeyParts(table.Name).SequenceEqual(tableParts, StringComparer.Ordinal));
            if (matchingTable is not null)
            {
                var insertAt = FindTableInsertOffset(text, matchingTable);
                var newline = DetectNewline(text);
                var lineText = $"{FormatKeySegment(leafKey)} = {formatted}{newline}";
                var prefixNeedsNewline = insertAt > 0 && text[insertAt - 1] != '\n';
                return string.Concat(
                    text.AsSpan(0, insertAt),
                    prefixNeedsNewline ? newline : "",
                    lineText,
                    text.AsSpan(insertAt));
            }
        }

        // Otherwise append to root or create the [table] section.
        var nl = DetectNewline(text);
        if (tableParts.Length == 0)
        {
            var firstTableOffset = doc.Tables.ChildrenCount > 0 ? doc.Tables.GetChild(0)!.Span.Offset : text.Length;
            var lineText = $"{FormatKeySegment(leafKey)} = {formatted}{nl}";
            var needLeadingNl = firstTableOffset > 0 && text[firstTableOffset - 1] != '\n';
            return string.Concat(
                text.AsSpan(0, firstTableOffset),
                needLeadingNl ? nl : "",
                lineText,
                text.AsSpan(firstTableOffset));
        }

        StringBuilder result = new(text);
        if (result.Length > 0 && result[^1] != '\n')
            result.Append(nl);
        if (result.Length > 0)
            result.Append(nl);
        result.Append('[').Append(string.Join(".", tableParts.Select(FormatKeySegment))).Append(']').Append(nl);
        result.Append(FormatKeySegment(leafKey)).Append(" = ").Append(formatted).Append(nl);
        return result.ToString();
    }

    private static string EditDocumentRemoveKey(string text, string[] parts)
    {
        var doc = SyntaxParser.Parse(text, "edit");
        var match = FindMatchingKeyValue(doc, parts);
        if (match is null)
            return text;

        var start = match.Span.Offset;
        while (start > 0 && text[start - 1] != '\n')
            start--;
        var end = match.Span.Offset + match.Span.Length;
        while (end < text.Length && text[end] != '\n')
            end++;
        if (end < text.Length && text[end] == '\n')
            end++;
        return string.Concat(text.AsSpan(0, start), text.AsSpan(end));
    }

    private static KeyValueSyntax? FindMatchingKeyValue(DocumentSyntax doc, string[] parts)
    {
        foreach (var kv in doc.KeyValues)
        {
            if (ReadKeyParts(kv.Key).SequenceEqual(parts, StringComparer.Ordinal))
                return kv;
        }
        foreach (var table in doc.Tables.OfType<TableSyntax>())
        {
            var prefix = ReadKeyParts(table.Name);
            if (parts.Length <= prefix.Length || !prefix.SequenceEqual(parts[..prefix.Length], StringComparer.Ordinal))
                continue;
            var remainder = parts[prefix.Length..];
            foreach (var kv in table.Items)
            {
                if (ReadKeyParts(kv.Key).SequenceEqual(remainder, StringComparer.Ordinal))
                    return kv;
            }
        }
        return null;
    }

    private static int FindTableInsertOffset(string text, TableSyntax table)
    {
        if (table.Items.ChildrenCount > 0)
        {
            var last = table.Items.GetChild(table.Items.ChildrenCount - 1)!;
            var pos = last.Span.Offset + last.Span.Length;
            while (pos < text.Length && text[pos] != '\n')
                pos++;
            if (pos < text.Length && text[pos] == '\n')
                pos++;
            return pos;
        }

        var headerEnd = table.Span.Offset + table.Span.Length;
        while (headerEnd < text.Length && text[headerEnd] != '\n')
            headerEnd++;
        if (headerEnd < text.Length && text[headerEnd] == '\n')
            headerEnd++;
        return headerEnd;
    }

    private static string DetectNewline(string text)
        => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static void InsertKeyValue(Dictionary<string, object> target, KeyValueSyntax kv, string sourceName)
    {
        var parts = ReadKeyParts(kv.Key);
        if (parts.Length == 0 || kv.Value is null)
            return;

        var current = target;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var key = parts[i];
            if (!current.TryGetValue(key, out var existing))
            {
                var next = new Dictionary<string, object>(StringComparer.Ordinal);
                current[key] = next;
                current = next;
            }
            else if (existing is Dictionary<string, object> sub)
            {
                current = sub;
            }
            else
            {
                throw new FormatException($"TOML key '{string.Join(".", parts[..(i + 1)])}' conflicts with a non-table value in {sourceName}.");
            }
        }

        var leaf = parts[^1];
        var val = ConvertSyntaxValue(kv.Value, sourceName);
        if (current.ContainsKey(leaf))
            throw new FormatException($"Duplicate TOML key '{string.Join(".", parts)}' in {sourceName}.");
        current[leaf] = val;
    }

    private static TomlValue ConvertSyntaxValue(ValueSyntax syntax, string sourceName) => syntax switch
    {
        StringValueSyntax s => new TomlStringValue(s.Value ?? ""),
        BooleanValueSyntax b => new TomlBoolValue(b.Value),
        IntegerValueSyntax i => new TomlIntValue(i.Value),
        FloatValueSyntax f => new TomlDoubleValue(f.Value),
        DateTimeValueSyntax d => new TomlStringValue(d.Token?.Text ?? d.Value.ToString()),
        ArraySyntax array => new TomlArrayValue([.. array.Items.Where(item => item.Value is not null).Select(item => ConvertSyntaxValue(item.Value!, sourceName))]),
        InlineTableSyntax inline => ConvertInlineTable(inline, sourceName),
        _ => throw new FormatException($"Unsupported TOML syntax node {syntax.GetType().Name} in {sourceName}."),
    };

    private static TomlTableValue ConvertInlineTable(InlineTableSyntax inline, string sourceName)
    {
        Dictionary<string, object> map = new(StringComparer.Ordinal);
        foreach (var item in inline.Items)
        {
            if (item.KeyValue is not null)
                InsertKeyValue(map, item.KeyValue, sourceName);
        }
        return FreezeTable(map);
    }

    private static Dictionary<string, object> EnsureTable(Dictionary<string, object> root, string[] path, string sourceName)
    {
        var current = root;
        for (var i = 0; i < path.Length; i++)
        {
            var key = path[i];
            if (!current.TryGetValue(key, out var existing))
            {
                Dictionary<string, object> created = new(StringComparer.Ordinal);
                current[key] = created;
                current = created;
            }
            else if (existing is Dictionary<string, object> sub)
            {
                current = sub;
            }
            else if (existing is List<Dictionary<string, object>> list && i < path.Length - 1)
            {
                current = list[^1];
            }
            else
            {
                throw new FormatException($"TOML table [{string.Join(".", path)}] conflicts with existing value at '{key}' in {sourceName}.");
            }
        }
        return current;
    }

    private static List<Dictionary<string, object>> EnsureTableArray(Dictionary<string, object> root, string[] path, string sourceName)
    {
        var parent = path.Length > 1 ? EnsureTable(root, path[..^1], sourceName) : root;
        var leaf = path[^1];
        if (!parent.TryGetValue(leaf, out var existing))
        {
            List<Dictionary<string, object>> created = [];
            parent[leaf] = created;
            return created;
        }
        if (existing is List<Dictionary<string, object>> list)
            return list;
        throw new FormatException($"TOML table array [[{string.Join(".", path)}]] conflicts with existing value in {sourceName}.");
    }

    private static string[] ReadKeyParts(KeySyntax? key)
    {
        if (key is null)
            return [];
        List<string> parts = [];
        if (key.Key is not null)
            parts.Add(ReadKeySegment(key.Key));
        foreach (var dot in key.DotKeys)
        {
            if (dot.Key is not null)
                parts.Add(ReadKeySegment(dot.Key));
        }
        return [.. parts];
    }

    private static string ReadKeySegment(BareKeyOrStringValueSyntax segment) => segment switch
    {
        BareKeySyntax bare => bare.Key?.Text ?? "",
        StringValueSyntax str => str.Value ?? "",
        _ => segment.ToString().Trim(),
    };

    private static TomlTableValue FreezeTable(Dictionary<string, object> raw)
    {
        Dictionary<string, TomlValue> frozen = new(raw.Count, StringComparer.Ordinal);
        foreach (var (key, value) in raw)
            frozen[key] = FreezeValue(value);
        return new TomlTableValue(frozen);
    }

    private static TomlValue FreezeValue(object raw) => raw switch
    {
        TomlValue v => v,
        Dictionary<string, object> dict => FreezeTable(dict),
        List<Dictionary<string, object>> list => new TomlArrayValue([.. list.Select(FreezeTable)]),
        _ => throw new InvalidOperationException($"Unexpected TOML intermediate value {raw.GetType().Name}."),
    };

    private static void SerializeTable(StringBuilder sb, List<string> prefix, TomlTableValue table)
    {
        List<KeyValuePair<string, TomlValue>> scalars = [];
        List<KeyValuePair<string, TomlTableValue>> subTables = [];
        List<KeyValuePair<string, TomlArrayValue>> tableArrays = [];

        foreach (var pair in table.Entries)
        {
            if (pair.Value is TomlTableValue sub)
                subTables.Add(new KeyValuePair<string, TomlTableValue>(pair.Key, sub));
            else if (pair.Value is TomlArrayValue arr && arr.Items.Count > 0 && arr.Items.All(item => item is TomlTableValue))
                tableArrays.Add(new KeyValuePair<string, TomlArrayValue>(pair.Key, arr));
            else
                scalars.Add(pair);
        }

        if (prefix.Count > 0 && (scalars.Count > 0 || (subTables.Count == 0 && tableArrays.Count == 0)))
        {
            if (sb.Length > 0)
                sb.AppendLine();
            sb.Append('[').Append(string.Join(".", prefix.Select(FormatKeySegment))).AppendLine("]");
        }

        foreach (var (key, value) in scalars)
            sb.Append(FormatKeySegment(key)).Append(" = ").AppendLine(FormatValue(value));

        foreach (var (key, array) in tableArrays)
        {
            prefix.Add(key);
            foreach (var item in array.Items.OfType<TomlTableValue>())
            {
                if (sb.Length > 0)
                    sb.AppendLine();
                sb.Append("[[").Append(string.Join(".", prefix.Select(FormatKeySegment))).AppendLine("]]");
                SerializeTableBody(sb, prefix, item);
            }
            prefix.RemoveAt(prefix.Count - 1);
        }

        foreach (var (key, sub) in subTables)
        {
            prefix.Add(key);
            SerializeTable(sb, prefix, sub);
            prefix.RemoveAt(prefix.Count - 1);
        }
    }

    private static void SerializeTableBody(StringBuilder sb, List<string> prefix, TomlTableValue table)
    {
        List<KeyValuePair<string, TomlTableValue>> subTables = [];
        foreach (var pair in table.Entries)
        {
            if (pair.Value is TomlTableValue sub)
                subTables.Add(new KeyValuePair<string, TomlTableValue>(pair.Key, sub));
            else
                sb.Append(FormatKeySegment(pair.Key)).Append(" = ").AppendLine(FormatValue(pair.Value));
        }

        foreach (var (key, sub) in subTables)
        {
            prefix.Add(key);
            SerializeTable(sb, prefix, sub);
            prefix.RemoveAt(prefix.Count - 1);
        }
    }

    private static string FormatKeySegment(string key)
        => key.Length > 0 && BareKeySyntax.IsBareKey(key) ? key : QuoteString(key);

    private static string QuoteString(string value)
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
                case '\f': sb.Append("\\f"); break;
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
