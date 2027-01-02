using Dsh.Core;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Llm.PiAi;

/**
 * Automatically registers and unregisters signed-in OAuth providers into LlmRuntime when no
 * explicit settings entry owns the provider ID, enabling `/login <provider>` to work immediately.
 */
internal sealed class PiAiOAuthRouteSync : IDisposable
{
    private readonly Context _ctx;
    private readonly LlmRuntime _llm;
    private readonly IAuthFlowService _authFlows;
    private readonly PiAiCatalog _catalog;
    private readonly PiAiAdapterFactory _factory;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IDisposable> _handles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<bool> _unsubscribeReady;
    private readonly Func<bool> _unsubscribeFactories;
    private bool _ready;
    private bool _disposed;

    public PiAiOAuthRouteSync(
        Context ctx,
        LlmRuntime llm,
        IAuthFlowService authFlows,
        PiAiCatalog catalog,
        PiAiAdapterFactory factory)
    {
        _ctx = ctx;
        _llm = llm;
        _authFlows = authFlows;
        _catalog = catalog;
        _factory = factory;
        _authFlows.Changed += OnAuthChanged;
        _unsubscribeReady = ctx.On<CompositionReadyNotification>(_ =>
        {
            _ready = true;
            SyncAll();
        });
        _unsubscribeFactories = ctx.On<LlmAdapterFactoriesUpdatedNotification>(_ => SyncAll());
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _authFlows.Changed -= OnAuthChanged;
        _unsubscribeReady();
        _unsubscribeFactories();
        ReleaseAll();
    }

    internal void SyncAll()
    {
        if (_disposed || !_ready)
            return;
        foreach (var snapshot in _authFlows.GetAllSnapshots())
            SyncProvider(snapshot);
    }

    private void OnAuthChanged(string providerId)
    {
        if (_disposed || !_ready)
            return;
        SyncProvider(_authFlows.GetSnapshot(providerId));
    }

    private void SyncProvider(OAuthFlowSnapshot snapshot)
    {
        var providerId = snapshot.ProviderId;
        var hasAccounts = snapshot.Accounts.Count > 0;
        lock (_gate)
        {
            if (_disposed)
                return;
            if (!hasAccounts)
            {
                if (_handles.Remove(providerId, out var existing))
                    existing.Dispose();
                return;
            }
            if (_handles.ContainsKey(providerId) || _llm.HasAdapter(providerId))
                return;
            var preset = _catalog.Find(providerId);
            var resolved = new ResolvedLlmProvider(
                providerId,
                ProviderTypes.PiAi,
                preset?.BaseUrl ?? "",
                preset?.ApiKeyEnv ?? "",
                null,
                preset?.Models ?? [],
                preset?.ApiStyle);
            try
            {
                _handles[providerId] = _llm.RegisterAdapter([providerId], _factory.Create(resolved));
            }
            catch (Exception error)
            {
                // 注册失败不能静默: 用户登录成功却选不到模型时, 日志里要能看到原因。
                _ctx.LoggerFor("llm-piai").Warn("%s",
                    $"OAuth route sync failed to register provider \"{providerId}\": {error.Message}");
            }
        }
    }

    private void ReleaseAll()
    {
        List<IDisposable> handles;
        lock (_gate)
        {
            handles = [.. _handles.Values];
            _handles.Clear();
        }
        foreach (var handle in handles)
            handle.Dispose();
    }
}
