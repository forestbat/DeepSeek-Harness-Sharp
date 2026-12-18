using System.Text;
using Dsh.Runtime;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Agent;

namespace Dsh.Interaction;

public static class ModelCommand
{
    public static IDisposable Register(Context ctx, HarnessHome home)
    {
        var commands = ctx.Get<CommandsService>(CommandsService.ServiceName, false)!;
        return commands.Register(new CommandDefinition
        {
            Name = "model",
            Description = "List or switch provider/model",
            Input = new CommandInputDescriptor("provider/model"),
            Handler = invocation =>
            {
                var agent = invocation.Agent as AgentLoopAgent;
                if (agent is null)
                    return Task.FromResult<CommandResult>(new CommandResult.Error("the model command requires an AgentLoopAgent"));
                var settings = HarnessSettings.Load(home);
                var raw = invocation.RawInput.Trim();
                if (raw.Length == 0)
                {
                    var builder = new StringBuilder();
                    if (settings.GlobalDefaultModel is { } defaultModel)
                        builder.AppendLine($"default: {defaultModel}");
                    var runtime = ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false);
                    foreach (var (providerName, providerEntry) in settings.Providers.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                    {
                        // 目录已收录与端点自报的模型都不落盘, 列表要按运行时的有效模型算, 否则会漏掉整段。
                        foreach (var modelId in ProviderCatalog.EffectiveModels(runtime, providerName, providerEntry, agent.Id.Value)
                            .OrderBy(id => id, StringComparer.Ordinal))
                        {
                            builder.AppendLine($"{providerName}/{modelId}");
                        }
                    }
                    // 客户端随会话带来的 provider 只在会话级注册, settings.yaml 里没有它, 但同样要能列出来。
                    foreach (var sessionProvider in runtime?.ProvidersFor(agent.Id.Value) ?? [])
                    {
                        if (settings.Providers.ContainsKey(sessionProvider.Id))
                            continue;
                        foreach (var modelId in runtime!.ListModels(sessionProvider.Id, agent.Id.Value)
                            .Select(model => model.Id).OrderBy(id => id, StringComparer.Ordinal))
                        {
                            builder.AppendLine($"{sessionProvider.Id}/{modelId}");
                        }
                    }
                    return Task.FromResult<CommandResult>(new CommandResult.Success(builder.ToString().TrimEnd()));
                }

                // provider 名取自 settings 键(不含斜杠), 第一个斜杠之后全部是模型名——模型 id 允许包含任意数量的斜杠(如 kilo/anthropic/claude-3-haiku)。
                var separator = raw.IndexOf('/');
                if (separator <= 0 || separator == raw.Length - 1)
                    return Task.FromResult<CommandResult>(new CommandResult.Error("usage: /model <provider/model>"));
                var provider = raw[..separator];
                var model = raw[(separator + 1)..];
                var llm = ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)!;
                try
                {
                    // 带上会话: 远端宿主上按会话绑定的 provider(客户端随请求带来的端点/key)只在该会话里可见。
                    llm.ResolveModelInfo(provider, model, agent.Id.Value);
                }
                catch (LlmException error) when (error.Code == LlmFailureCodes.NoAdapter)
                {
                    // TUI/本机进程在启动时注册过一轮 provider; 之后才写进 settings.yaml(或当时缺 key 被跳过)的
                    // provider 不会自己出现在运行时里。这里按 settings 现场补注册一次, 不必为了 /model 重启进程。
                    var failure = EnsureRegistered(ctx, home, settings, provider) ?? error.Failure.Message;
                    if (failure.Length > 0)
                        return Task.FromResult<CommandResult>(new CommandResult.Error(failure));
                    try
                    {
                        llm.ResolveModelInfo(provider, model, agent.Id.Value);
                    }
                    catch (LlmException retry)
                    {
                        return Task.FromResult<CommandResult>(new CommandResult.Error(retry.Failure.Message));
                    }
                }

                var header = RequestHeader.Canonicalize(new EpochHeader(new LlmCallConfig(provider, model)));
                agent.Session.Append(new RequestHeaderPayload(header, RequestHeaderReasons.Change, true));
                return Task.FromResult<CommandResult>(new CommandResult.Success($"switched to {provider}/{model}"));
            },
        });
    }

    /** 按 settings.yaml 现场注册一条 provider; 返回 null 表示注册成功, 否则返回给用户看的原因。 */
    private static string? EnsureRegistered(Context ctx, HarnessHome home, HarnessSettings settings, string provider)
        => settings.ResolveProvider(provider) is not { } entry
            ? $"provider \"{provider}\" is not configured in settings.yaml"
            : ProviderRegistrar.RegisterProvider(ctx, new HarnessOptions(home), provider, entry, isDefault: false) is { Handle: null } failed
                ? failed.Error ?? $"provider \"{provider}\" could not be activated"
                : null;
}
