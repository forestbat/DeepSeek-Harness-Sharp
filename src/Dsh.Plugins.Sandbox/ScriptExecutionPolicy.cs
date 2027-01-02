using Dsh.Boot;
using Dsh.Core;
using Dsh.Runtime;
using Dsh.Sandbox;
using Dsh.Subprocess;

namespace Dsh.Plugins.Sandbox;

/// <summary>Applies the unified sandbox policy to every model process launch routed through the script/confined launchers.</summary>
public sealed class ScriptExecutionPolicy(PluginExecutionEnvironment environment)
{
    public Task<SubprocessHandle> SpawnAsync(SubprocessService subprocess, SubprocessSpawnSpec spec)
        => environment.ReadSettings().SandboxEnabled ? subprocess.SpawnAsync(spec, StartAsync) : Task.FromResult(subprocess.Spawn(spec));

    private Task<OwnedProcess> StartAsync(SubprocessSpawnSpec spec, string executable, string temporaryDirectory)
    {
        var active = environment.ReadSettings();
        if (!active.SandboxEnabled)
            throw new InvalidOperationException("Script confinement requires sandbox.enabled to be ON.");
        var permissions = active.ScriptPermissions;
        var options = SubprocessSandboxOptions.Create(spec, executable, temporaryDirectory,
            permissions.Read, permissions.Write, permissions.Network) with { PersistentSandboxIdentity = true };
        return SandboxedProcess.StartAsync(options, spec.Signal);
    }
}
