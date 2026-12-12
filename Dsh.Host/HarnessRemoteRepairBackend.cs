using Dsh.Boot;
using Dsh.Llm;
using Dsh.Core;
using Dsh.Persistence.Database;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Host;

/**
 * 会话库修复: 由持有库的宿主执行。
 *
 * 库后端下是真动作(从 jsonl 补导、导出成 jsonl);文件后端下"补导"没有意义(会话本来就是 jsonl),
 * 因此只报告存储位置。对应 `plans/会话库与宿主拓扑-2026-12-08.md` §6.2。
 */
internal sealed class HarnessRemoteRepairBackend(HarnessApp app) : IRepairBackend
{
    public Task<RemoteRepairResult> RepairImportAsync(string? directory, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var paths = Paths();
            if (Persistence() is not DatabaseSessionPersistence database)
                return new RemoteRepairResult(0, $"会话后端是 jsonl, 不需要补导: {paths.SessionsPath}");
            var source = string.IsNullOrWhiteSpace(directory) ? paths.SessionsPath : Path.GetFullPath(directory);
            if (!System.IO.Directory.Exists(source))
                return new RemoteRepairResult(0, $"目录不存在: {source}");
            var imported = database.ImportFrom(source);
            return new RemoteRepairResult(imported, $"从 {source} 补导了 {imported} 份会话");
        }, cancellationToken);

    public Task<RemoteRepairResult> RepairExportAsync(string? sessionId, string? directory, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var paths = Paths();
            var target = string.IsNullOrWhiteSpace(directory)
                ? Path.Combine(paths.Root, "exports")
                : Path.GetFullPath(directory);
            System.IO.Directory.CreateDirectory(target);
            if (Persistence() is not DatabaseSessionPersistence database)
                return new RemoteRepairResult(0, $"会话后端是 jsonl, 直接读这些文件: {paths.SessionsPath}");
            if (string.IsNullOrWhiteSpace(sessionId))
                return new RemoteRepairResult(0, $"指定一份会话才能导出(host.repair.export 的 SessionId); 输出目录: {target}");
            var path = database.ExportTo(target, SessionId.Create(sessionId));
            return new RemoteRepairResult(1, $"已导出到 {path}");
        }, cancellationToken);

    private DshPaths Paths() => DshPaths.FromContext(app.Ctx) ?? DshPaths.Default(app.Home.Root);

    private ISessionPersistence? Persistence()
        => app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
}

