using System.Security.Cryptography;
using System.Text.Json;
using Dsh.Plugins;
using Dsh.Runtime;

namespace Dsh.Boot;

/** /plugins add 的落盘:把目标程序集与 deps.json 声明的托管依赖闭包拷进 plugins/<程序集名>/。
 *  同名文件内容一致则跳过,不一致则拒绝——插件目录是重启后的唯一发现入口,内容分歧必须显式。 */
public static class PluginInstall
{
    private const int MaximumDependencyManifestBytes = 4 * 1024 * 1024;

    internal static string ResolveInstallPath(string sourcePath, string pluginsRoot)
        => Path.Combine(pluginsRoot, Path.GetFileNameWithoutExtension(sourcePath), Path.GetFileName(sourcePath));

    public static string Install(string sourcePath, string pluginsRoot, bool overwrite = false)
    {
        var installed = ResolveInstallPath(sourcePath, pluginsRoot);
        var staging = Path.GetDirectoryName(installed)!;
        Directory.CreateDirectory(staging);
        foreach (var file in ArtifactFiles(sourcePath))
            CopyIfChanged(file, Path.Combine(staging, Path.GetFileName(file)), overwrite);
        return installed;
    }

    /** Installs one compiled TypeScript package directory (dsh-plugin.json + compiled DLL and its files). */
    public static string InstallTypeScriptPackage(string sourceDirectory, string pluginsRoot, bool overwrite = false,
        string? directoryName = null)
    {
        var source = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!TypeScriptPluginManifest.ExistsIn(source))
            throw new InvalidOperationException($"TypeScript plugin directory has no {TypeScriptPluginManifest.FileName}: {source}");
        var name = directoryName ?? Path.GetFileName(source);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException($"TypeScript plugin directory name is invalid: {name}");
        var destination = Path.Combine(Path.GetFullPath(pluginsRoot), name);
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return destination;
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyIfChanged(file, target, overwrite);
        }
        return destination;
    }

    /** Selects the artifact and its declared runtime dependencies for installation. */
    private static IReadOnlyList<string> ArtifactFiles(string sourcePath)
    {
        var hostImage = HostImageNames();
        var files = new List<string> { sourcePath };
        var depsJson = Path.ChangeExtension(sourcePath, ".deps.json");
        if (File.Exists(depsJson))
        {
            files.Add(depsJson);
            files.AddRange(RuntimeDependencies(depsJson, Path.GetDirectoryName(sourcePath)!)
                .Where(file => !hostImage.Contains(Path.GetFileNameWithoutExtension(file))));
        }
        return files.Distinct(StringComparer.Ordinal).ToArray();
    }

    /** 删除 add 落盘的插件目录;只允许 plugins 根下的每插件子目录,拒绝删根或根外路径。 */
    public static void Uninstall(string directory, string pluginsRoot)
    {
        var target = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetFullPath(pluginsRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (target.Length == 0
            || string.Equals(target, root, StringComparison.OrdinalIgnoreCase)
            || !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"拒绝删除 plugins 根或根外目录: {target}");
        if (!Directory.Exists(target))
            return;
        // Native PE unmapping after AssemblyLoadContext unload can lag briefly on Windows.
        FilePathAccess.RetryTransientIo(() =>
        {
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
        });
    }

    /** 宿主镜像(可执行文件旁)的程序集不随插件落盘:它们由宿主解析,拷贝只会制造第二份类型身份。 */
    private static HashSet<string> HostImageNames()
        => new(
            Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll")
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> RuntimeDependencies(string depsJsonPath, string sourceDir)
    {
        using var document = ReadDependencyManifest(depsJsonPath);
        if (!document.RootElement.TryGetProperty("targets", out var targets))
            yield break;
        foreach (var target in targets.EnumerateObject())
        foreach (var library in target.Value.EnumerateObject())
        {
            if (!library.Value.TryGetProperty("runtime", out var runtime))
                continue;
            foreach (var file in runtime.EnumerateObject())
            {
                var candidate = Path.Combine(sourceDir, Path.GetFileName(file.Name));
                if (File.Exists(candidate))
                    yield return candidate;
            }
        }
    }

    private static JsonDocument ReadDependencyManifest(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaximumDependencyManifestBytes)
            throw new InvalidDataException("The plugin dependency manifest exceeds the bounded deployment limit.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new IOException("The plugin dependency manifest changed during inspection.");
        return JsonDocument.Parse(bytes);
    }

    private static void CopyIfChanged(string source, string destination, bool overwrite)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), comparison))
            return;
        if (!File.Exists(destination))
        {
            File.Copy(source, destination, overwrite: false);
            return;
        }
        if (ContentEquals(source, destination))
            return;
        if (!overwrite)
            throw new InvalidOperationException($"conflicting file already installed: {destination}");
        var staged = Path.Combine(Path.GetDirectoryName(destination)!, $"{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, staged, overwrite: true);
            // Replace by rename so hot-reloaded images receive a new inode instead of mutating a previously mapped file in place.
            File.Move(staged, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }
    }

    private static bool ContentEquals(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length)
            return false;
        using var left = File.OpenRead(a);
        using var right = File.OpenRead(b);
        return SHA256.HashData(left).AsSpan().SequenceEqual(SHA256.HashData(right));
    }
}
