using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.Python;

/**
 * Python 解释器的定位: 项目虚拟环境 > VIRTUAL_ENV/CONDA_PREFIX > PATH > 已知安装位置。
 *
 * 只接受真正能跑的 3.x: 语义来自 ast/typing, 不是文本匹配。
 */
internal static class PythonInterpreter
{
    private static readonly Lazy<ToolchainInstall?> Install = new(Resolve);

    public static string? Path => Install.Value?.Executable;

    public static ToolchainInstall? Found() => Install.Value;

    private static ToolchainInstall? Resolve()
        => ToolchainLocator.Locate(new ToolchainQuery("python")
        {
            Alternatives = ["python3"],
            ProjectDirectory = Environment.CurrentDirectory,
            ProjectCandidates = [".venv/Scripts/python.exe", ".venv/bin/python", "venv/Scripts/python.exe", "venv/bin/python"],
            EnvironmentHomes = ["VIRTUAL_ENV", "CONDA_PREFIX", "PYTHON_HOME"],
            WellKnown = OperatingSystem.IsWindows()
                ? ["%LOCALAPPDATA%\\Programs\\Python\\Python3*", "%SystemDrive%\\Python3*"]
                : ["/usr/bin", "/usr/local/bin", "~/.pyenv/versions/*/bin"],
        });
}
