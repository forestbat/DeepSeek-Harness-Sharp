namespace Dsh.Plugins.TypeScript.Contracts;

/** Host-side routing surface bound to the owner thread of one TypeScript plugin runtime. */
public interface ITypeScriptPluginSession
{
    void AttachDispatch(Func<string, string> dispatch);
    void Send(string messageJson);
    string Call(string operation, string payloadJson);
    void Log(int level, string message);
}

/** Static bridge imported by compiled TypeScript plugins through `dotnet:Dsh.Plugins.TypeScript.Contracts.HostBridge`. */
public static class HostBridge
{
    [ThreadStatic]
    private static ITypeScriptPluginSession? _session;

    public static void Bind(ITypeScriptPluginSession session) => _session = session;

    public static void Unbind() => _session = null;

    public static void Initialize(Func<string, string> dispatch) => RequireSession().AttachDispatch(dispatch);

    public static void Send(string messageJson) => RequireSession().Send(messageJson);

    public static string RegisterTool(string definitionJson)
        => RequireSession().Call("tools.register", definitionJson);

    public static string UnregisterTool(int handle)
        => RequireSession().Call("tools.unregister", handle.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static string Call(string operation, string payloadJson)
        => RequireSession().Call(operation, payloadJson);

    public static void Log(int level, string message)
        => RequireSession().Log(level, message);

    private static ITypeScriptPluginSession RequireSession()
        => _session ?? throw new InvalidOperationException("No TypeScript plugin session is bound to this thread.");
}
