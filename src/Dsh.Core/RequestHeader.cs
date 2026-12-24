using System.Text.Json;
using Dsh.Llm;

namespace Dsh.Core;

public static class RequestHeader
{
    public static EpochHeader Canonicalize(EpochHeader header)
    {
        var adapterDefaults = header.AdapterDefaults;
        return header with
        {
            AdapterDefaults = adapterDefaults is { ReasoningEffort: true } or { MaxTokens: true } ? adapterDefaults : null,
            Tools = header.Tools is { Count: > 0 } ? header.Tools : null,
        };
    }

    public static bool Equals(EpochHeader a, EpochHeader b)
    {
        if (!a.Config.Equals(b.Config)
            || (a.AdapterDefaults?.ReasoningEffort ?? false) != (b.AdapterDefaults?.ReasoningEffort ?? false)
            || (a.AdapterDefaults?.MaxTokens ?? false) != (b.AdapterDefaults?.MaxTokens ?? false))
            return false;
        var aTools = a.Tools ?? [];
        var bTools = b.Tools ?? [];
        if (aTools.Count != bTools.Count)
            return false;
        for (var i = 0; i < aTools.Count; i++)
        {
            if (!ToolSchema.StructurallyEquals(aTools[i], bTools[i]))
                return false;
        }
        return true;
    }

    public static EpochHeader? Fold(IEnumerable<SessionEvent> events, EpochHeader? from = null)
    {
        var state = from;
        foreach (var sessionEvent in events)
        {
            if (sessionEvent.Data is RequestHeaderPayload header)
                state = Canonicalize(header.Header);
        }
        return state;
    }
}
