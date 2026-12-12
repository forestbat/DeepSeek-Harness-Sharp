using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Dsh.Lsp.CSharp;

/**
 * C# 编译期语义用的 Roslyn 程序集: 从 adapter 自己所在的位置与本机 SDK 里找一份版本合得上的。
 *
 * 与宿主共享同一份 Roslyn 时版本必须一致 —— 本 adapter 引用的 Microsoft.CodeAnalysis 版本
 * 高于找到的那份时, 加载会失败或行为错乱, 所以要逐份校验而不是"找到就算"。
 */
public sealed record RoslynToolchain(string? RoslynDirectory, string? Missing)
{
    private const string AdapterName = "Dsh.Lsp.CSharp.dll";

    /** 探测本进程 adapter 程序集旁的 Roslyn。 */
    public static RoslynToolchain Resolve()
    {
        if (typeof(Plugin).Assembly.Location is not { Length: > 0 } location || !File.Exists(location))
            return new RoslynToolchain(null, "the C# adapter assembly location is unknown");

        var adapterDirectory = Path.GetDirectoryName(location)!;
        var candidates = RoslynDirectories(adapterDirectory).Where(HasRoslyn).ToArray();
        if (candidates.Length == 0)
            return new RoslynToolchain(null, "Roslyn compiler assemblies were not found next to the adapter or in an installed SDK");

        var errors = new List<string>();
        foreach (var directory in candidates)
        {
            var error = CheckCompatibility(location, directory);
            if (error is null)
                return new RoslynToolchain(directory, null);
            errors.Add(error);
        }

        return new RoslynToolchain(null, errors[0]);
    }

    /** null 表示这份目录能配上本 adapter; 否则给一句可直接展示的缺失原因。 */
    public static string? CheckCompatibility(string adapterPath, string roslynDirectory)
    {
        if (!File.Exists(adapterPath))
            return "adapter assembly was not found";
        try
        {
            using var stream = File.OpenRead(adapterPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
                return "adapter is not a managed assembly";
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.AssemblyReferences)
            {
                var reference = reader.GetAssemblyReference(handle);
                var name = reader.GetString(reference.Name);
                if (!name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))
                    continue;
                var path = Path.Combine(roslynDirectory, $"{name}.dll");
                if (!File.Exists(path))
                    return $"{name} was not found";
                var actual = AssemblyName.GetAssemblyName(path).Version;
                if (actual is null || actual < reference.Version)
                    return $"{name} {reference.Version} is required but {actual} was found";
            }

            return null;
        }
        catch (BadImageFormatException)
        {
            return "adapter is not a valid managed assembly";
        }
        catch (Exception exception)
        {
            return exception.Message;
        }
    }

    private static IEnumerable<string> RoslynDirectories(string adapterDirectory)
    {
        yield return adapterDirectory;
        yield return Path.Combine(adapterDirectory, "roslyn");
        var dotnetRoots = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        // DOTNET_ROOT 指向 SDK 根: 装在自定义位置时只有它能指对。
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnetRoot && Directory.Exists(dotnetRoot))
            dotnetRoots.Insert(0, dotnetRoot);
        foreach (var root in dotnetRoots)
        {
            foreach (var sdks in new[] { Path.Combine(root, ".dotnet", "sdk"), Path.Combine(root, "dotnet", "sdk") })
            {
                if (!Directory.Exists(sdks))
                    continue;
                foreach (var sdk in Directory.EnumerateDirectories(sdks).OrderDescending())
                {
                    foreach (var directory in SdkRoslynDirectories(sdk))
                        yield return directory;
                }
            }
        }

        var jetBrains = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "JetBrains");
        if (!Directory.Exists(jetBrains))
            yield break;
        foreach (var installation in Directory.EnumerateDirectories(jetBrains, "JetBrains Rider*"))
        {
            var sdks = Path.Combine(installation, "lib", "ReSharperHost", "windows-x64", "dotnet", "sdk");
            if (!Directory.Exists(sdks))
                continue;
            foreach (var sdk in Directory.EnumerateDirectories(sdks).OrderDescending())
            {
                foreach (var directory in SdkRoslynDirectories(sdk))
                    yield return directory;
            }
        }
    }

    /**
     * 一份 SDK 里的 Roslyn 程序集: 编译器在 Roslyn/bincore, Workspaces 只随 SDK 自带的 dotnet 工具
     * (例如 dotnet-format)发货, 所以只扫 DotnetTools —— 整份 SDK 递归有一千多个目录, 每次启动都扫太贵。
     */
    private static IEnumerable<string> SdkRoslynDirectories(string sdk)
    {
        yield return Path.Combine(sdk, "Roslyn", "bincore");
        var tools = Path.Combine(sdk, "DotnetTools");
        if (!Directory.Exists(tools))
            yield break;
        foreach (var tool in Directory.EnumerateDirectories(tools, "*", SearchOption.AllDirectories))
        {
            if (HasWorkspaces(tool))
                yield return tool;
        }
    }

    private static bool HasRoslyn(string directory)
        => File.Exists(Path.Combine(directory, "Microsoft.CodeAnalysis.dll"))
            && File.Exists(Path.Combine(directory, "Microsoft.CodeAnalysis.CSharp.dll"));

    private static bool HasWorkspaces(string directory)
        => File.Exists(Path.Combine(directory, "Microsoft.CodeAnalysis.Workspaces.dll"))
            || File.Exists(Path.Combine(directory, "Microsoft.CodeAnalysis.CSharp.Workspaces.dll"));
}
