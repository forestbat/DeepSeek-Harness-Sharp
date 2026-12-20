using Dsh.Lsp.Workspace;

namespace Dsh.Tests;

/** 预热候选 = 工作区里真的出现过的语言; 构建入口目录里的排在前面, 依赖与产物不算。 */
public sealed class LspWarmupDiscoveryTests
{
    [Fact]
    public void Candidates_PutLanguagesUnderBuildEntriesFirst()
    {
        var root = TempTree.CreateDirectory("lsp-warmup");
        try
        {
            Write(root, "scripts/tool.ts", "export const x = 1;");
            Write(root, "app/App.csproj", "<Project />");
            Write(root, "app/Program.cs", "class Program { }");
            Write(root, "vendor/lib/Thing.java", "class Thing { }");

            var candidates = LspLanguageDiscovery.Candidates(root);

            Assert.Equal("csharp", candidates[0]);
            Assert.Contains("typescript", candidates);
            Assert.DoesNotContain("java", candidates);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void Candidates_IgnoreBuildOutputsAndDependencies()
    {
        var root = TempTree.CreateDirectory("lsp-warmup");
        try
        {
            Write(root, "app/App.csproj", "<Project />");
            Write(root, "app/Program.cs", "class Program { }");
            Write(root, "node_modules/pkg/index.ts", "export const x = 1;");
            Write(root, "app/bin/Debug/Generated.cs", "class Generated { }");
            Write(root, "app/obj/Debug/Build.java", "class Build { }");

            Assert.Equal(["csharp"], LspLanguageDiscovery.Candidates(root));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void Candidates_ReturnEmptyForAMissingRoot()
        => Assert.Empty(LspLanguageDiscovery.Candidates(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));

    [Fact]
    public void FirstSourceFile_FindsAFileOfTheRequestedLanguage()
    {
        var root = TempTree.CreateDirectory("lsp-warmup");
        try
        {
            Write(root, "app/Program.cs", "class Program { }");
            Write(root, "scripts/tool.ts", "export const x = 1;");

            Assert.EndsWith("Program.cs", LspLanguageDiscovery.FirstSourceFile(root, "csharp"), StringComparison.Ordinal);
            Assert.Null(LspLanguageDiscovery.FirstSourceFile(root, "java"));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** 只有顶层有构建入口的目录才算项目根: 扫描 bin 目录或仓库根没有意义。 */    [Fact]
    public void ProjectMarkers_RequireABuildEntryAtTheTopLevel()
    {
        var root = TempTree.CreateDirectory("lsp-warmup");
        try
        {
            Write(root, "app/App.csproj", "<Project />");
            Assert.False(LspLanguageDiscovery.HasProjectMarkers(root));

            Write(root, "App.csproj", "<Project />");
            Assert.True(LspLanguageDiscovery.HasProjectMarkers(root));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** 批量诊断扫目录时只要认得出的源文件, 顺序稳定, 产物与依赖目录不算。 */
    [Fact]
    public void SourceFiles_ListsRecognisedSourcesInAStableOrder()
    {
        var root = TempTree.CreateDirectory("lsp-warmup");
        try
        {
            Write(root, "b/tool.py", "print(1)");
            Write(root, "a/Program.cs", "class Program { }");
            Write(root, "a/bin/Generated.cs", "class Generated { }");
            Write(root, "node_modules/pkg/index.ts", "export const x = 1;");
            Write(root, "README.txt", "not a source file");

            var files = LspLanguageDiscovery.SourceFiles(root);

            Assert.Equal(
                [Path.Combine(root, "a", "Program.cs"), Path.Combine(root, "b", "tool.py")],
                files);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private static void Write(string root, string relative, string text)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
