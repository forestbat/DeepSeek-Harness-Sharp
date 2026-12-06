using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime;

namespace Dsh.Fabric.Integration;

internal sealed class NativeRuntimePair : IAsyncDisposable
{
    private const int RunIdLength = 8;
    private const int MaximumUnixSocketPathBytes = 104;
    private readonly string _targetState;
    private readonly string _callerState;
    private FabricRuntimeHost? _targetHost;
    private FabricRuntimeHost? _callerHost;

    private NativeRuntimePair(string root)
    {
        Root = root;
        _targetState = Path.Combine(root, "a");
        _callerState = Path.Combine(root, "b");
        Target = new FabricClient(_targetState);
        Caller = new FabricClient(_callerState);
    }

    public string Root { get; }
    public string TargetStateDirectory => _targetState;
    public string CallerStateDirectory => _callerState;
    public FabricClient Target { get; }
    public FabricClient Caller { get; }
    public string TargetId { get; private set; } = string.Empty;
    public string CallerId { get; private set; } = string.Empty;
    public string SpaceId { get; set; } = string.Empty;

    public static async Task<NativeRuntimePair> StartAsync(string stateRoot, CancellationToken cancellationToken)
    {
        ValidatePaths(stateRoot);
        var pair = new NativeRuntimePair(Path.Combine(stateRoot, Guid.NewGuid().ToString("N")[..RunIdLength]));
        Check(!Directory.Exists(pair.Root), "The randomly selected acceptance directory already exists; nothing was started.");
        Directory.CreateDirectory(pair.Root);
        await File.WriteAllTextAsync(Path.Combine(pair.Root, ".gitignore"), "*\n", cancellationToken);
        try { await pair.StartRuntimesAsync(cancellationToken); return pair; }
        catch { await pair.DisposeAsync(); throw; }
    }

    private static void ValidatePaths(string stateRoot)
    {
        Check(Path.IsPathFullyQualified(stateRoot), "An absolute repository-local state root is required.");
        var directory = new DirectoryInfo(Path.GetFullPath(stateRoot));
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, ".git")) && !Directory.Exists(Path.Combine(directory.FullName, ".git")))
            directory = directory.Parent;
        Check(directory is not null, "Acceptance state must stay inside a Git repository.");
        if (!OperatingSystem.IsWindows())
            Check(Encoding.UTF8.GetByteCount(Path.Combine(stateRoot, new string('a', RunIdLength), "a", "run-v1", "control.sock")) < MaximumUnixSocketPathBytes, "Use a shorter repository-local state root for Unix sockets.");
    }

    internal static string FindDefaultStateRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, ".git")) && !Directory.Exists(Path.Combine(directory.FullName, ".git")))
            directory = directory.Parent;
        if (directory is null)
            throw new InvalidOperationException("Unable to locate repository root for acceptance state.");
        return Path.Combine(directory.FullName, "m");
    }

    private async Task StartRuntimesAsync(CancellationToken cancellationToken)
    {
        _targetHost = await FabricRuntimeHost.StartAsync(_targetState, cancellationToken);
        _callerHost = await FabricRuntimeHost.StartAsync(_callerState, cancellationToken);
        TargetId = Payload(await Target.CallAsync(Command("endpoint_info"), cancellationToken)).GetProperty("endpoint_id").GetString()!;
        CallerId = Payload(await Caller.CallAsync(Command("endpoint_info"), cancellationToken)).GetProperty("endpoint_id").GetString()!;
        Check(TargetId != CallerId, "Independent Host-embedded Fabric identities must differ.");
        await PassedAsync("Two Host-embedded Fabric identities started.");
    }

    public async Task StopCallerAsync()
    {
        if (_callerHost is null) return;
        var host = _callerHost;
        _callerHost = null;
        await host.DisposeAsync();
    }

    public async Task StartCallerAsync(CancellationToken cancellationToken)
    {
        if (_callerHost is not null) return;
        _callerHost = await FabricRuntimeHost.StartAsync(_callerState, cancellationToken);
    }

    public async Task RestartCallerAsync(CancellationToken cancellationToken)
    {
        await StopCallerAsync();
        await StartCallerAsync(cancellationToken);
    }

    public async Task GrantAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var grant = Mutation("space_grant");
        grant["space_id"] = SpaceId;
        grant["peer_endpoint_id"] = CallerId;
        foreach (var capability in new[] { "files_read", "files_write", "exec", "shell", "proxy", "process", "agent", "service" }) grant[capability] = enabled;
        var response = Payload(await Target.CallAsync(grant, cancellationToken));
        Check(response.GetProperty("files_read").GetBoolean() == enabled, "Grant response must report the signed capability change.");
    }

    public async Task<JsonElement> ExposeAsync(string kind, JsonObject? selector = null, CancellationToken cancellationToken = default)
    {
        var command = Mutation("service_expose");
        command["space_id"] = SpaceId;
        command["kind"] = kind;
        foreach (var name in new[] { "root", "path", "access", "host", "port_start", "port_end", "agent", "service" }) command[name] = null;
        if (selector is not null)
            foreach (var property in selector) command[property.Key] = property.Value?.DeepClone();
        return await Target.CallAsync(command, cancellationToken);
    }

    public async Task SyncAsync(CancellationToken cancellationToken = default)
    {
        var command = Mutation("control_sync_trigger");
        command["peer_endpoint_id"] = TargetId;
        await Caller.CallAsync(command, cancellationToken);
    }

    public static JsonObject Command(string operation) => new() { ["operation"] = operation };
    public static JsonObject Mutation(string operation)
        => new() { ["operation"] = operation, ["request_id"] = Guid.NewGuid().ToString("N") };
    public static JsonElement Payload(JsonElement response) => response.GetProperty("result").GetProperty("payload");
    public static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    public static Task PassedAsync(string scenario) => Console.Out.WriteLineAsync($"PASS {scenario}");

    public async ValueTask DisposeAsync()
    {
        var errors = new List<Exception>();
        if (_callerHost is not null)
        {
            try { await _callerHost.DisposeAsync(); }
            catch (Exception error) { errors.Add(error); }
            _callerHost = null;
        }
        if (_targetHost is not null)
        {
            try { await _targetHost.DisposeAsync(); }
            catch (Exception error) { errors.Add(error); }
            _targetHost = null;
        }
        if (errors.Count != 0) throw new AggregateException("Host-embedded Fabric shutdown failed.", errors);
    }
}
