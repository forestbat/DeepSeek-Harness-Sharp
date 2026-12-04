using System.Text.Json.Nodes;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Client;

public sealed record LspWorkspaceFolder(string Uri, string Name);

public sealed record LspClientOptions(
    string RootPath,
    string ClientName = "dsh-lsp",
    string ClientVersion = "0.2.0",
    IReadOnlyList<LspWorkspaceFolder>? WorkspaceFolders = null,
    JsonNode? InitializationOptions = null,
    JsonNode? Settings = null,
    TimeSpan? RequestTimeout = null,
    TimeSpan? StartupTimeout = null)
{
    public string RootUri => LspDocumentUri.FromPath(RootPath);

    /**
     * 冷启动与普通请求分开计时: initialize 期间服务器在建索引, 与请求延迟不是一回事。
     * 实测 kotlin-language-server 在 4 万行的 okio 上 initialize 用 72~86 秒, 而普通请求的
     * 30 秒预算在冷启动时一定会先到。
     */
    public TimeSpan EffectiveStartupTimeout => StartupTimeout ?? TimeSpan.FromMinutes(10);

    public IReadOnlyList<LspWorkspaceFolder> EffectiveWorkspaceFolders
        => WorkspaceFolders is { Count: > 0 }
            ? WorkspaceFolders
            : [new LspWorkspaceFolder(RootUri, Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootPath))))];
}
