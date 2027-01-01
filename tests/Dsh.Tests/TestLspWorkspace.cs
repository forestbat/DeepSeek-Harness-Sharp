using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;

namespace Dsh.Tests;

/**
 * 语言夹具的临时工作区: 一份源码加该语言的工程标记文件, 用完连目录一起删掉。
 *
 * 目录建在项目内的临时目录下(TempTree), 不写系统临时目录。
 */
internal sealed class TestLspWorkspace : IDisposable
{
    private readonly string _root;

    private TestLspWorkspace(string root, string sourcePath)
    {
        _root = root;
        SourcePath = sourcePath;
    }

    /** 主源码加若干支撑文件(go.mod、Cargo.toml 等), 路径一律相对工作区根。 */
    public static TestLspWorkspace Create(
        string prefix,
        string source,
        string content,
        params (string Path, string Content)[] supportFiles)
    {
        var root = TempTree.CreateDirectory(prefix);
        var sourcePath = Write(root, source, content);
        foreach (var file in supportFiles)
            Write(root, file.Path, file.Content);
        return new TestLspWorkspace(root, sourcePath);
    }

    private static string Write(string root, string relativePath, string content)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string Root => _root;

    /** 主源码的绝对路径。 */
    public string SourcePath { get; }

    /** 工作区里任意文件的绝对路径。 */
    public string PathOf(string relativePath) => Path.Combine(_root, relativePath);

    /** 主源码的文档对象: 行列换算与增量变更都走产品自己的实现。 */
    public LspDocument Document(string languageId)
        => LspDocument.Create(LspDocumentUri.FromPath(SourcePath), languageId, File.ReadAllText(SourcePath));

    public void Dispose() => TempTree.Delete(_root);
}
