using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace Dsh.Boot;

/** settings.yaml 里的 requestBody: 任意 JSON 兼容对象(YAML mapping/sequence/scalar), 落盘与读回都不改变结构。 */
public sealed partial class ProviderRequestBodyYamlConverter : IYamlTypeConverter
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "null", "~", "true", "false", "yes", "no", "on", "off",
    };

    [GeneratedRegex(@"^[-+]?[0-9]+$")]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex NumberPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_./@:\-]+$")]
    private static partial Regex PlainPattern();

    public bool Accepts(Type type) => type == typeof(Dictionary<string, object?>);

    public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
    {
        var node = ReadNode(parser);
        return node is null or Dictionary<string, object?>
            ? node
            : throw new YamlException("requestBody must be a YAML mapping.");
    }

    public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
        => EmitNode(emitter, value);

    private static object? ReadNode(IParser parser)
    {
        if (parser.TryConsume<MappingStart>(out _))
        {
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = parser.Consume<Scalar>().Value;
                map[key] = ReadNode(parser);
            }
            return map;
        }
        if (parser.TryConsume<SequenceStart>(out _))
        {
            var items = new List<object?>();
            while (!parser.TryConsume<SequenceEnd>(out _))
                items.Add(ReadNode(parser));
            return items;
        }
        if (parser.TryConsume<Scalar>(out var scalar))
            return ParseScalar(scalar);
        throw new YamlException("requestBody must be a YAML mapping, sequence or scalar.");
    }

    private static object? ParseScalar(Scalar scalar)
    {
        var value = scalar.Value ?? "";
        if (scalar.Style != ScalarStyle.Plain)
            return value;
        if (value is "null" or "~" or "")
            return null;
        if (value == "true")
            return true;
        if (value == "false")
            return false;
        if (IntegerPattern().IsMatch(value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer))
        {
            return integer;
        }
        if (NumberPattern().IsMatch(value)
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var floating))
        {
            return floating;
        }
        return value;
    }

    private static void EmitNode(IEmitter emitter, object? value)
    {
        switch (value)
        {
            case null:
                emitter.Emit(new Scalar(AnchorName.Empty, TagName.Empty, "null", ScalarStyle.Plain, true, false));
                break;
            case IDictionary<string, object?> map:
                emitter.Emit(new MappingStart(AnchorName.Empty, TagName.Empty, true, MappingStyle.Block));
                foreach (var (key, item) in map)
                {
                    EmitString(emitter, key);
                    EmitNode(emitter, item);
                }
                emitter.Emit(new MappingEnd());
                break;
            case System.Collections.IEnumerable items when value is not string:
                emitter.Emit(new SequenceStart(AnchorName.Empty, TagName.Empty, true, SequenceStyle.Block));
                foreach (var item in items)
                    EmitNode(emitter, item);
                emitter.Emit(new SequenceEnd());
                break;
            case bool flag:
                EmitPlain(emitter, flag ? "true" : "false");
                break;
            case IFormattable number:
                EmitPlain(emitter, number.ToString(null, CultureInfo.InvariantCulture));
                break;
            default:
                EmitString(emitter, value.ToString() ?? "");
                break;
        }
    }

    private static void EmitString(IEmitter emitter, string text)
    {
        var plain = text.Length > 0
            && PlainPattern().IsMatch(text)
            && !Reserved.Contains(text)
            && !IntegerPattern().IsMatch(text)
            && !NumberPattern().IsMatch(text);
        EmitScalar(emitter, text, plain);
    }

    private static void EmitPlain(IEmitter emitter, string text) => EmitScalar(emitter, text, plain: true);

    private static void EmitScalar(IEmitter emitter, string text, bool plain)
    {
        emitter.Emit(new Scalar(
            AnchorName.Empty,
            TagName.Empty,
            text,
            plain ? ScalarStyle.Plain : ScalarStyle.DoubleQuoted,
            plain,
            !plain));
    }
}
