using Dsh.Lsp.Toolchain;

namespace Dsh.Tests;

/** 工具链发现的优先级与校验: 显式配置不回落、项目自带优先于 PATH、缺少同目录命令就不算命中。 */
public sealed class LspToolchainTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "toolchain-fixtures", Guid.NewGuid().ToString("N"));

    public LspToolchainTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void ExplicitPath_IsAuthoritative_AndNeverFallsBack()
    {
        var explicitDirectory = Folder("explicit");
        var projectDirectory = Folder("project");
        Write(explicitDirectory, "fixture-tool");
        Write(projectDirectory, "fixture-tool");

        var hit = ToolchainLocator.Locate(new ToolchainQuery("fixture-tool")
        {
            ExplicitPath = Path.Combine(explicitDirectory, Name("fixture-tool")),
            ProjectDirectory = projectDirectory,
            ProjectCandidates = [Name("fixture-tool")],
            SharedDirectories = false,
        });

        Assert.NotNull(hit);
        Assert.Equal(ToolchainSource.Explicit, hit.Source);
        Assert.StartsWith(explicitDirectory, hit.Executable, StringComparison.OrdinalIgnoreCase);

        var missing = ToolchainLocator.Locate(new ToolchainQuery("fixture-tool")
        {
            ExplicitPath = Path.Combine(_root, "not-there", Name("fixture-tool")),
            ProjectDirectory = projectDirectory,
            ProjectCandidates = [Name("fixture-tool")],
            SharedDirectories = false,
        });

        Assert.Null(missing);
    }

    [Fact]
    public void ProjectCandidate_WinsOverThePath()
    {
        var projectDirectory = Folder("project");
        Write(projectDirectory, "dsh-toolchain-fixture");

        var hit = ToolchainLocator.Locate(new ToolchainQuery("dsh-toolchain-fixture")
        {
            ProjectDirectory = Path.Combine(projectDirectory, "src", "nested"),
            ProjectCandidates = [Name("dsh-toolchain-fixture")],
            SharedDirectories = false,
        });

        Assert.NotNull(hit);
        Assert.Equal(ToolchainSource.Project, hit.Source);
        Assert.Equal(projectDirectory, Path.GetDirectoryName(hit.Executable));
    }

    [Fact]
    public void RequiredSibling_RejectsACandidateWithoutIt()
    {
        var directory = Folder("jdk");
        Write(directory, "fixture-java");

        var jreOnly = ToolchainLocator.Locate(new ToolchainQuery("fixture-java")
        {
            ExplicitPath = Path.Combine(directory, Name("fixture-java")),
            RequiredSiblings = ["fixture-javac"],
            SharedDirectories = false,
        });
        Assert.Null(jreOnly);

        Write(directory, "fixture-javac");
        var jdk = ToolchainLocator.Locate(new ToolchainQuery("fixture-java")
        {
            ExplicitPath = Path.Combine(directory, Name("fixture-java")),
            RequiredSiblings = ["fixture-javac"],
            SharedDirectories = false,
        });
        Assert.NotNull(jdk);
    }

    [Fact]
    public void WindowsShim_PrefersTheLaunchableCommandOverAnExtensionlessScript()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("npm 的 .cmd 包装只在 Windows 上出现");

        var directory = Folder("npm-shim");
        // npm 在 Windows 上同时留一份同名的 sh 脚本, 先命中它就会启动不起来。
        File.WriteAllText(Path.Combine(directory, "fixture-cli"), "#!/bin/sh\n");
        File.WriteAllText(Path.Combine(directory, "fixture-cli.cmd"), "@echo fixture");

        var hit = ToolchainLocator.Locate(new ToolchainQuery("fixture-cli")
        {
            ProjectDirectory = directory,
            ProjectCandidates = ["fixture-cli"],
            SharedDirectories = false,
        });

        Assert.NotNull(hit);
        Assert.EndsWith(".cmd", hit.Executable, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Expand_MatchesWildcardDirectoriesOnly()
    {
        var first = Folder("jdk-17");
        Folder("jdk-21");
        File.WriteAllText(Path.Combine(first, "marker.txt"), "x");

        var expanded = ToolchainPlaces.Expand(Path.Combine(_root, "jdk-*")).ToArray();

        Assert.Equal(2, expanded.Length);
        Assert.All(expanded, path => Assert.True(Directory.Exists(path)));
    }

    [Fact]
    public void Version_IsReportedByTheToolItself()
    {
        var directory = Folder("versioned");
        var script = Path.Combine(directory, OperatingSystem.IsWindows() ? "fixture-version.cmd" : "fixture-version");
        if (OperatingSystem.IsWindows())
            File.WriteAllText(script, "@echo fixture 9.9.9");
        else
        {
            File.WriteAllText(script, "#!/bin/sh\necho fixture 9.9.9\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        Assert.Equal("fixture 9.9.9", ToolchainVersions.Read(script));
    }

    /**
     * 一次探测落空不该变成永久的结论: 冷启动或机器繁忙会让第一次读版本失败,
     * 但工具本身是好的。第二次机会足够把它读出来。
     */
    [Fact]
    public void TransientProbeFailure_GetsASecondChance()
    {
        var directory = Folder("transient");
        var marker = Path.Combine(directory, "attempted");
        var script = Path.Combine(directory, OperatingSystem.IsWindows() ? "transient-version.cmd" : "transient-version");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(script, $"""
                @echo off
                if not exist "{marker}" (
                  echo x > "{marker}"
                  exit /b 3
                )
                echo fixture 9.9.9
                """);
        }
        else
        {
            File.WriteAllText(script, $"#!/bin/sh\nif [ ! -f '{marker}' ]; then : > '{marker}'; exit 3; fi\necho fixture 9.9.9\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        // 第一次退出码非 0(不算版本), 第二次照常报出版本。
        Assert.Equal("fixture 9.9.9", ToolchainVersions.Read(script));
    }

    /** 读不出就是读不出: 两次尝试之后记住结论, 不能让每个调用方各等两轮超时。 */
    [Fact]
    public void RepeatedProbeFailure_StopsAfterTwoAttempts()
    {
        var directory = Folder("failing");
        var counter = Path.Combine(directory, "attempts.txt");
        var script = Path.Combine(directory, OperatingSystem.IsWindows() ? "failing-version.cmd" : "failing-version");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(script, $"""
                @echo off
                echo x>> "{counter}"
                exit /b 3
                """);
        }
        else
        {
            File.WriteAllText(script, $"#!/bin/sh\necho x >> '{counter}'\nexit 3\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        Assert.Null(ToolchainVersions.Read(script));
        Assert.Null(ToolchainVersions.Read(script));
        Assert.Equal(2, File.ReadAllLines(counter).Length);
    }

    private string Folder(string name)
    {
        var directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string Name(string command)
        => OperatingSystem.IsWindows() ? $"{command}.exe" : command;

    private static void Write(string directory, string command)
        => File.WriteAllText(Path.Combine(directory, Name(command)), string.Empty);
}
