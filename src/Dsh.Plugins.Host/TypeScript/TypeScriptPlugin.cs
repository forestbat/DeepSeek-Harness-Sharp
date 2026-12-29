using System.Reflection;
using Dsh.Runtime;

namespace Dsh.Plugins;

/** Builds the IDshPlugin wrapper that starts one compiled TypeScript runtime per activation. */
internal static class TypeScriptPluginFactory
{
    public static IDshPlugin Create(string package, TypeScriptPluginManifest manifest, Assembly assembly)
        => new Plugin(package, manifest, assembly);

    private sealed class Plugin : IDshPlugin
    {
        private readonly string _package;
        private readonly Assembly _assembly;

        public Plugin(string package, TypeScriptPluginManifest manifest, Assembly assembly)
        {
            _package = package;
            _assembly = assembly;
            Inject = manifest.Inject.Contains(IPluginHostFactory.ServiceName, StringComparer.Ordinal)
                ? [.. manifest.Inject]
                : [.. manifest.Inject, IPluginHostFactory.ServiceName];
        }

        public string[] Inject { get; }

        public async Task<IDisposable?> ApplyAsync(Context ctx, object? config, CancellationToken cancellationToken = default)
        {
            var factory = ctx.Get<IPluginHostFactory>(IPluginHostFactory.ServiceName, strict: false)
                ?? throw new RuntimeException("PLUGIN_TS_CAPABILITIES_MISSING",
                    $"TypeScript plugin {_package} requires the pluginCapabilities service.");
            var host = factory.Create(_package, ctx);
            var runtime = new TypeScriptPluginRuntime(_package, ctx, _assembly, host);
            try
            {
                await runtime.StartAsync(config, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
                DisposeHost(host);
                throw;
            }
            return new Lease(runtime, host);
        }

        private static void DisposeHost(IPluginHost host)
        {
            if (host is IDisposable disposable)
                disposable.Dispose();
        }

        private sealed class Lease(TypeScriptPluginRuntime runtime, IPluginHost host) : IAsyncDisposable, IDisposable
        {
            private int _disposed;

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                try
                {
                    await runtime.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    DisposeHost(host);
                }
            }

            public void Dispose() => _ = DisposeAsync().AsTask();
        }
    }
}
