using System.Security.Cryptography;
using System.Text.Json;
using Dsh.Plugins;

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
        var name = Path.GetFileNameWithoutExtension(sourcePath);
        var files = ArtifactFiles(sourcePath);
        if (files.All(file => PathsEqual(file, Path.Combine(staging, Path.GetFileName(file)))))
            return installed;
        if (!overwrite)
            ValidateNoConflicts(files, staging);
        var stageDir = Path.Combine(pluginsRoot, PluginHost.StagingDirectoryName, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stageDir);
        try
        {
            foreach (var file in files)
            {
                var fileName = Path.GetFileName(file);
                var liveDestination = Path.Combine(staging, fileName);
                if (!overwrite && File.Exists(liveDestination))
                    continue;
                File.Copy(file, Path.Combine(stageDir, fileName), overwrite: true);
            }
            CommitStagedFiles(stageDir, staging, pluginsRoot, name, overwrite);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
        return installed;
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
        Directory.Delete(target, recursive: true);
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

    private static void ValidateNoConflicts(IReadOnlyList<string> files, string staging)
    {
        foreach (var file in files)
        {
            var destination = Path.Combine(staging, Path.GetFileName(file));
            if (!PathsEqual(file, destination) && File.Exists(destination) && !ContentEquals(file, destination))
                throw new InvalidOperationException($"conflicting file already installed: {destination}");
        }
    }

    private static void CommitStagedFiles(string stageDir, string staging, string pluginsRoot, string name, bool overwrite)
    {
        if (!Directory.Exists(staging))
        {
            Directory.Move(stageDir, staging);
            return;
        }
        if (overwrite)
        {
            var backupDir = Path.Combine(pluginsRoot, PluginHost.StagingDirectoryName, $"{name}-backup-{Guid.NewGuid():N}");
            Directory.Move(staging, backupDir);
            var committed = false;
            try
            {
                Directory.Move(stageDir, staging);
                committed = true;
            }
            finally
            {
                if (!committed && Directory.Exists(backupDir) && !Directory.Exists(staging))
                {
                    try
                    {
                        Directory.Move(backupDir, staging);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            TryDeleteDirectory(backupDir);
            return;
        }
        foreach (var stagedFile in Directory.EnumerateFiles(stageDir))
        {
            var destination = Path.Combine(staging, Path.GetFileName(stagedFile));
            if (!File.Exists(destination))
                File.Move(stagedFile, destination, overwrite: false);
        }
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
    }

    private static void TryDeleteDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            return;
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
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
