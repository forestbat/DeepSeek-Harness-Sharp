using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Safety;

namespace Dsh.Safety;
    public sealed class PluginCapabilityHost(
        Func<string, string, JsonElement, ToolRunContext?, CancellationToken, ValueTask<JsonElement>> invoke,
        string package, Context pluginContext, Action? onDispose = null) : IPluginHost, IDisposable
    {
        private readonly Lock _sync = new();
        private readonly Dictionary<int, ToolLease> _registrations = [];
        private int _nextHandle;
        private readonly AsyncLocal<Invocation?> _current = new();
        private readonly CancellationTokenSource _lifetime = new();
        private bool _disposed;

        public IDisposable RegisterTool(PluginToolDefinition definition)
            => RegisterTool(definition, (arguments, run, signal) => InvokeDefinitionAsync(definition, arguments, run, signal));

        public IDisposable RegisterTool(PluginToolDefinition definition,
            Func<JsonElement, ToolRunContext, CancellationToken, ValueTask<JsonElement>> execute)
        {
            var schema = definition.Parameters.GetRawText();
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_registrations.Count >= PluginHostOperations.MaximumTools)
                    throw new RuntimeException("PLUGIN_REGISTRATION_LIMIT", "The plugin exceeded the tool count limit.");
                var tools = pluginContext.Get<ToolRuntime>(ToolRuntime.ServiceName)
                    ?? throw new InvalidOperationException("The tools service is required to register plugin tools.");
                IDisposable registration;
                if (string.IsNullOrWhiteSpace(definition.AgentId))
                {
                    registration = tools.RegisterForPlugin(package, CreateDefinition(definition, schema, execute));
                }
                else
                {
                    var agents = pluginContext.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
                        ?? throw new InvalidOperationException("The agents service is required to register a scoped plugin tool.");
                    var agent = agents.Get(SessionId.Create(definition.AgentId))
                        ?? agents.GetByAgent(AgentId.Create(definition.AgentId))
                        ?? throw new InvalidOperationException($"agent \"{definition.AgentId}\" was not found");
                    registration = tools.Register(CreateDefinition(definition, schema, execute), agent.ScopeKey);
                }
                var handle = checked(++_nextHandle);
                var lease = new ToolLease(this, handle, registration);
                _registrations.Add(handle, lease);
                return lease;
            }
        }

        private static ToolDefinition CreateDefinition(PluginToolDefinition definition, string schema,
            Func<JsonElement, ToolRunContext, CancellationToken, ValueTask<JsonElement>> execute) => new()
        {
            Name = definition.Name,
            Description = definition.Description,
            Parameters = JsonNode.Parse(schema)?.AsObject() ?? throw new ArgumentException("Plugin parameters must be an object schema."),
            Output = CreateOutput(definition),
            TimeoutMs = definition.TimeoutMs,
            IsConcurrencySafe = definition.IsConcurrencySafe,
            FinalizeContent = definition.FinalizeContent is null
                ? null
                : async (execution, result) =>
                {
                    var json = definition.FinalizeContent(SerializeExecution(execution), SerializeResult(result));
                    return json is { Length: > 0 }
                        ? DshJson.Deserialize<IReadOnlyList<ContentBlock>>(json)
                        : null;
                },
            Execute = async (arguments, execution) => await execute(arguments, execution, execution.Signal).ConfigureAwait(false),
        };

        private static ToolOutputDefinition CreateOutput(PluginToolDefinition definition)
        {
            var schema = definition.OutputSchema is { ValueKind: JsonValueKind.Object } output
                ? JsonNode.Parse(output.GetRawText())?.AsObject()
                    ?? throw new ArgumentException("Plugin output schema must be an object.")
                : [];
            return new ToolOutputDefinition(schema, (arguments, value) =>
            {
                if (definition.Render is { } render && render(arguments, value) is { Length: > 0 } json)
                {
                    var blocks = DshJson.Deserialize<IReadOnlyList<ContentBlock>>(json);
                    if (blocks is not null)
                        return blocks;
                }
                return [new TextBlock(value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? "" : value.GetRawText())];
            }, definition.PresentationMeta);
        }

        private static JsonElement SerializeExecution(ToolExecution execution)
        {
            var payload = new JsonObject
            {
                ["callId"] = execution.CallId.Value,
                ["name"] = execution.Name,
                ["arguments"] = execution.Arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                    ? null
                    : JsonNode.Parse(execution.Arguments.GetRawText()),
            };
            if (execution.RootCallId is { } rootCallId)
                payload["rootCallId"] = rootCallId.Value;
            if (execution.Agent is { } agent)
            {
                payload["agent"] = new JsonObject
                {
                    ["id"] = agent.Id.Value,
                    ["agentId"] = agent.AgentId.Value,
                    ["status"] = agent.Status == AgentStatus.Running ? "running" : "idle",
                    ["sessionId"] = agent.Session.Id.Value,
                };
                payload["session"] = new JsonObject
                {
                    ["id"] = agent.Session.Id.Value,
                    ["cwd"] = agent.Session.Header.Cwd,
                };
            }
            return JsonSerializer.SerializeToElement(payload);
        }

        private static JsonElement SerializeResult(ToolExecutionResult result)
        {
            var payload = new JsonObject
            {
                ["isError"] = result.IsError,
                ["content"] = DshJson.ToNode(result.Content),
            };
            if (result is ToolExecutionResult.Success success)
                payload["value"] = JsonNode.Parse(success.Value.GetRawText());
            if (result is ToolExecutionResult.Failure failure)
                payload["error"] = new JsonObject
                {
                    ["message"] = failure.Error.Message,
                    ["code"] = failure.Error.Info?.Code,
                };
            return JsonSerializer.SerializeToElement(payload);
        }

        private async ValueTask<JsonElement> InvokeDefinitionAsync(PluginToolDefinition definition, JsonElement arguments,
            ToolRunContext run, CancellationToken signal)
        {
            Invocation invocation;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                invocation = new Invocation(run, CancellationTokenSource.CreateLinkedTokenSource(signal, _lifetime.Token));
            }
            var previous = _current.Value;
            _current.Value = invocation;
            try
            {
                invocation.Cancellation.Token.ThrowIfCancellationRequested();
                var result = definition.ExecuteWithContext is { } withContext
                    ? await withContext(arguments, SerializeExecution(run), invocation.Cancellation.Token).ConfigureAwait(false)
                    : await definition.Execute(arguments, invocation.Cancellation.Token).ConfigureAwait(false);
                invocation.Cancellation.Token.ThrowIfCancellationRequested();
                return result;
            }
            finally
            {
                _current.Value = previous;
                lock (_sync)
                {
                    invocation.Active = false;
                    invocation.Execution = null;
                }
                try { invocation.Cancellation.Cancel(); }
                finally { invocation.Cancellation.Dispose(); }
            }
        }

        public ValueTask<JsonElement> CallAsync(string operation, JsonElement arguments, CancellationToken cancellationToken = default)
            => CallAsync(operation, arguments, null, cancellationToken, useAmbientInvocation: true);

        public ValueTask<JsonElement> CallAsync(string operation, JsonElement arguments, ToolRunContext? run, CancellationToken cancellationToken)
            => CallAsync(operation, arguments, run, cancellationToken, useAmbientInvocation: false);

        private async ValueTask<JsonElement> CallAsync(string operation, JsonElement arguments, ToolRunContext? run,
            CancellationToken cancellationToken, bool useAmbientInvocation)
        {
            CancellationTokenSource linked;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var invocation = useAmbientInvocation && _current.Value is { Active: true } active ? active : null;
                if (useAmbientInvocation)
                    run = invocation?.Execution;
                var signal = invocation?.Cancellation.Token ?? run?.Signal ?? default;
                linked = signal.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken, signal)
                    : CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
            }
            using (linked)
                return await invoke(package, operation, arguments, run, linked.Token).ConfigureAwait(false);
        }

        public void Log(int level, string message)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var logger = pluginContext.LoggerFor(package);
            switch (level)
            {
                case 0: logger.Debug("%s", message); break;
                case 2: logger.Warn("%s", message); break;
                case 3: logger.Error("%s", message); break;
                default: logger.Info("%s", message); break;
            }
        }

        private void Release(int handle)
        {
            lock (_sync)
            {
                _registrations.Remove(handle);
            }
        }

        public void Dispose()
        {
            ToolLease[] leases;
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                leases = _registrations.Values.ToArray();
                _registrations.Clear();
            }
            try { _lifetime.Cancel(); }
            finally
            {
                _lifetime.Dispose();
                foreach (var lease in leases)
                    lease.Dispose();
                onDispose?.Invoke();
            }
        }

        private sealed class Invocation(ToolRunContext execution, CancellationTokenSource cancellation)
        {
            internal ToolRunContext? Execution { get; set; } = execution;
            internal CancellationTokenSource Cancellation { get; } = cancellation;
            internal bool Active { get; set; } = true;
        }

        private sealed class ToolLease(PluginCapabilityHost owner, int handle, IDisposable registration) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                owner.Release(handle);
                registration.Dispose();
            }
        }
    }
