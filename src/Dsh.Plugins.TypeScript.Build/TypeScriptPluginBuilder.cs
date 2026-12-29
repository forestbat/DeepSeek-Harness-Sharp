using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Plugins.TypeScript.Build;

public sealed record TypeScriptPluginBuildOptions(
    string SourceDirectory,
    string OutputDirectory,
    string SharpTSCompiler,
    string ContractAssembly,
    string? Entry = null,
    string EsbuildCommand = "npx --yes esbuild",
    bool VerifyToolchain = false);

public sealed record TypeScriptPluginBuildResult(
    string Package,
    string OutputDirectory,
    string ManifestPath,
    string ArtifactPath,
    string EntryPath);

/** A fetched plugin source directory; downloaded sources own a workspace that is removed on dispose. */
public sealed class TypeScriptPluginSource(string directoryPath, string? workspace) : IDisposable
{
    public string DirectoryPath { get; } = directoryPath;

    public void Dispose()
    {
        if (workspace is null)
            return;
        TypeScriptPluginBuilder.RemoveWorkspace(workspace);
    }
}

/** Builds a DSH npm/TypeScript host plugin into a hosted SharpTS DLL and dsh-plugin.json package directory. */
public static class TypeScriptPluginBuilder
{
    private static readonly string[] BuiltinAliases =
    [
        "@deepseek-ai/cordis",
        "@deepseek-ai/schemastery",
        "@deepseek-ai/dsh-tools",
        "@deepseek-ai/dsh-llm",
    ];

    private static readonly Dictionary<string, string[]> CompatSpecifiers = new(StringComparer.Ordinal)
    {
        ["dsh-session"] = ["@deepseek-ai/dsh-session", "@deepseek-ai/dsh-session/types"],
        ["dsh-tools-pipeline"] = ["@deepseek-ai/dsh-tools/pipeline"],
        ["dsh-typert-protocol-remote-info"] = ["@deepseek-ai/dsh-typert-protocol/remote-info"],
    };

    public static async Task<TypeScriptPluginBuildResult> BuildAsync(TypeScriptPluginBuildOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var source = Path.GetFullPath(options.SourceDirectory);
        var packageJson = Path.Combine(source, "package.json");
        if (!File.Exists(packageJson))
            throw new InvalidOperationException($"package.json not found in {source}");
        if (!File.Exists(options.SharpTSCompiler))
            throw new InvalidOperationException($"SharpTS compiler not found: {options.SharpTSCompiler}");
        if (!File.Exists(options.ContractAssembly))
            throw new InvalidOperationException($"TypeScript contract assembly not found: {options.ContractAssembly}");
        var toolchain = SharpTsToolchainCheck.Inspect(options.SharpTSCompiler);
        if (options.VerifyToolchain)
            SharpTsToolchain.RequireVerified(toolchain);
        var output = Path.GetFullPath(options.OutputDirectory);
        var package = ReadPackage(packageJson, source, options.Entry);
        var stage = Path.Combine(output, $".build-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var sdk = ExtractSdk(stage);
            var wrapper = Path.Combine(stage, "entry.ts");
            await File.WriteAllTextAsync(wrapper, WrapperSource(stage, package), cancellationToken).ConfigureAwait(false);
            var bundle = Path.Combine(stage, "bundle.mjs");
            await RunEsbuildAsync(options.EsbuildCommand, wrapper, bundle, sdk,
                cancellationToken).ConfigureAwait(false);
            var compiled = Path.Combine(stage, "out");
            Directory.CreateDirectory(compiled);
            await RunSharpTSAsync(options.SharpTSCompiler, options.ContractAssembly, bundle, compiled,
                cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(output);
            foreach (var file in Directory.EnumerateFiles(compiled))
                File.Copy(file, Path.Combine(output, Path.GetFileName(file)), overwrite: true);
            var manifest = WriteManifest(output, package, toolchain);
            var artifact = Path.Combine(output, "Plugin.dll");
            return new TypeScriptPluginBuildResult(package.Package, output, manifest, artifact, package.EntryPath);
        }
        finally
        {
            try
            {
                if (Directory.Exists(stage))
                    Directory.Delete(stage, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /** Resolves a local package directory, npm package spec, or github:owner/repo source into a buildable directory. */
    public static async Task<TypeScriptPluginSource> FetchSourceAsync(string source, string workspaceRoot,
        CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(source))
            return new TypeScriptPluginSource(Path.GetFullPath(source), null);
        var workspace = Path.Combine(Path.GetFullPath(workspaceRoot), ".sources", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            var pack = Path.Combine(workspace, "pack");
            Directory.CreateDirectory(pack);
            await RunExternalAsync("npm",
                ["pack", NormalizeSourceSpec(source), "--pack-destination", pack], cancellationToken).ConfigureAwait(false);
            var tarball = Directory.EnumerateFiles(pack, "*.tgz").FirstOrDefault()
                ?? throw new InvalidOperationException($"npm pack produced no tarball for {source}");
            var extract = Path.Combine(workspace, "extract");
            Directory.CreateDirectory(extract);
            await Task.Run(() => ExtractTarGzip(tarball, extract), cancellationToken)
                .ConfigureAwait(false);
            var packageDirectory = FindPackageDirectory(extract)
                ?? throw new InvalidOperationException($"downloaded package {source} has no package.json");
            return new TypeScriptPluginSource(packageDirectory, workspace);
        }
        catch
        {
            RemoveWorkspace(workspace);
            throw;
        }
    }

    internal static void RemoveWorkspace(string workspace)
    {
        try
        {
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, recursive: true);
            var parent = Path.GetDirectoryName(workspace);
            if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void ExtractTarGzip(string archive, string destination)
    {
        var tar = Path.Combine(destination, "archive.tar");
        try
        {
            using (var input = File.OpenRead(archive))
            using (var gzip = new GZipStream(input, CompressionMode.Decompress))
            using (var output = File.Create(tar))
                gzip.CopyTo(output);
            TarFile.ExtractToDirectory(tar, destination, overwriteFiles: true);
        }
        finally
        {
            if (File.Exists(tar))
                File.Delete(tar);
        }
    }

    private static string NormalizeSourceSpec(string source)
    {
        if (source.StartsWith("npm:", StringComparison.OrdinalIgnoreCase))
            return source[4..];
        if (source.StartsWith("github:", StringComparison.OrdinalIgnoreCase))
            return source;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri)
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.Segments.Length >= 3)
        {
            var owner = uri.Segments[1].Trim('/');
            var repo = uri.Segments[2].Trim('/');
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                repo = repo[..^4];
            return $"github:{owner}/{repo}";
        }
        return source;
    }

    private static string? FindPackageDirectory(string extract)
    {
        var direct = Path.Combine(extract, "package");
        if (File.Exists(Path.Combine(direct, "package.json")))
            return direct;
        var candidates = Directory.EnumerateFiles(extract, "package.json", SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .OrderBy(info => info.FullName.Count(character => character is '/' or '\\'))
            .ThenBy(info => info.FullName, StringComparer.Ordinal)
            .ToList();
        return candidates.Count == 0 ? null : Path.GetDirectoryName(candidates[0].FullName);
    }

    public static (string Package, string EntryPath, string? ClientEntry, IReadOnlyList<string> Inject)
        ReadPackage(string packageJson, string sourceDirectory, string? explicitEntry = null)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(packageJson));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("package.json must be a JSON object");
        var package = Text(root, "name") ?? throw new InvalidOperationException("package.json has no name");
        var entry = explicitEntry ?? ResolveHostEntry(root)
            ?? throw new InvalidOperationException("package.json has no host entry (exports['.'] or main)");
        var entryPath = ResolvePackageFile(sourceDirectory, entry, "host entry");
        var clientEntry = ResolveClientEntry(root);
        if (clientEntry is not null)
            clientEntry = ResolvePackageFile(sourceDirectory, clientEntry, "client entry");
        var inject = ReadInject(root);
        return (package, entryPath, clientEntry, inject);
    }

    private static string? ResolveHostEntry(JsonElement root)
    {
        if (root.TryGetProperty("exports", out var exports))
        {
            if (exports.ValueKind == JsonValueKind.String)
                return exports.GetString();
            if (exports.ValueKind == JsonValueKind.Object)
            {
                if (exports.TryGetProperty(".", out var dot))
                {
                    var value = ExportTarget(dot);
                    if (value is not null)
                        return value;
                }
                if (exports.TryGetProperty("./dsh", out var dsh))
                {
                    var value = ExportTarget(dsh);
                    if (value is not null)
                        return value;
                }
            }
        }
        return Text(root, "main");
    }

    private static string? ResolveClientEntry(JsonElement root)
    {
        if (root.TryGetProperty("exports", out var exports) && exports.ValueKind == JsonValueKind.Object)
        {
            if (exports.TryGetProperty("./client", out var client))
                return ExportTarget(client);
        }
        return null;
    }

    private static string? ExportTarget(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString();
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "import", "node", "default" })
                if (value.TryGetProperty(key, out var nested) && ExportTarget(nested) is { } target)
                    return target;
        }
        return null;
    }

    private static IReadOnlyList<string> ReadInject(JsonElement root)
    {
        if (!root.TryGetProperty("dsh", out var dsh) || dsh.ValueKind != JsonValueKind.Object
            || !dsh.TryGetProperty("inject", out var inject) || inject.ValueKind != JsonValueKind.Array)
            return [];
        var values = new List<string>();
        foreach (var item in inject.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
                values.Add(value);
        return values;
    }

    private static string? Text(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string ResolvePackageFile(string sourceDirectory, string relative, string label)
    {
        var path = Path.GetFullPath(Path.Combine(sourceDirectory, relative));
        var root = Path.GetFullPath(sourceDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException($"{label} escapes the package directory: {relative}");
        if (!File.Exists(path))
            throw new InvalidOperationException($"{label} not found: {relative}");
        return path;
    }

    private static Dictionary<string, string> ExtractSdk(string stage)
    {
        var directory = Path.Combine(stage, "sdk");
        Directory.CreateDirectory(directory);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var assembly = typeof(TypeScriptPluginBuilder).Assembly;
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            var prefix = "Dsh.TsSdk.";
            if (!resource.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var name = resource[prefix.Length..];
            var relative = name.StartsWith("compat.", StringComparison.Ordinal)
                ? Path.Combine("compat", name["compat.".Length..])
                : name;
            var path = Path.Combine(directory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var input = assembly.GetManifestResourceStream(resource)!)
            using (var output = File.Create(path))
                input.CopyTo(output);
            if (name.StartsWith("compat.", StringComparison.Ordinal))
            {
                var module = Path.GetFileNameWithoutExtension(name["compat.".Length..]);
                if (CompatSpecifiers.TryGetValue(module, out var specifiers))
                {
                    foreach (var specifier in specifiers)
                        aliases[specifier] = path;
                }
                else
                {
                    aliases[$"@deepseek-ai/{module}"] = path;
                }
            }
        }
        foreach (var alias in BuiltinAliases)
            if (!aliases.ContainsKey(alias))
                throw new InvalidOperationException($"embedded compatibility module is missing for {alias}");
        return aliases;
    }

    private static string WrapperSource(string stage,
        (string Package, string EntryPath, string? ClientEntry, IReadOnlyList<string> Inject) package)
    {
        var name = JsonSerializer.Serialize(package.Package);
        var entry = JsonSerializer.Serialize(Path.GetRelativePath(stage, package.EntryPath).Replace('\\', '/'));
        return $$"""
            import { definePlugin } from "./sdk/dsh-plugin.ts";
            import * as plugin from {{entry}};

            const mod: any = plugin;
            const applyKey = "apply";
            const defaultKey = "default";
            const injectKey = "inject";
            let apply: any = null;
            const directApply = mod[applyKey];
            const defaultExport = mod[defaultKey];
            if (typeof directApply === "function") apply = directApply;
            else if (defaultExport && typeof defaultExport[applyKey] === "function") apply = defaultExport[applyKey];
            else if (typeof defaultExport === "function") apply = defaultExport;
            if (typeof apply !== "function") {
              throw new Error("DSH TypeScript plugin has no apply export");
            }
            const directInject = mod[injectKey];
            const defaultInject = defaultExport ? defaultExport[injectKey] : undefined;
            const inject = Array.isArray(directInject) ? directInject
              : (Array.isArray(defaultInject) ? defaultInject : []);
            const configSchema = mod["Config"];
            definePlugin({ name: {{name}}, inject: inject }, apply, configSchema);
            """;
    }

    private static string WriteManifest(string output,
        (string Package, string EntryPath, string? ClientEntry, IReadOnlyList<string> Inject) package,
        SharpTsToolchainCheck toolchain)
    {
        var manifest = new JsonObject
        {
            ["schemaVersion"] = TypeScriptPluginManifest.CurrentSchemaVersion,
            ["package"] = package.Package,
            ["artifact"] = "Plugin.dll",
            ["inject"] = new JsonArray([.. package.Inject.Select(value => JsonValue.Create(value))]),
            ["toolchain"] = new JsonObject
            {
                ["compiler"] = toolchain.CompilerSlug,
                ["compilerSha256"] = toolchain.CompilerSha256,
                ["hostingAbstractionsSha256"] = toolchain.HostingAbstractionsSha256,
                ["pinnedCommit"] = SharpTsToolchain.PinnedCommit,
                ["sdk"] = SharpTsToolchain.PinnedSdk,
                ["verified"] = toolchain.Verified,
            },
        };
        if (package.ClientEntry is not null)
            manifest["clientEntry"] = Path.GetFileName(package.ClientEntry);
        var path = TypeScriptPluginManifest.PathIn(output);
        File.WriteAllText(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    private static async Task RunEsbuildAsync(string esbuild, string entry, string output,
        IReadOnlyDictionary<string, string> aliases, CancellationToken cancellationToken)
    {
        var arguments = new List<string>
        {
            entry,
            "--bundle",
            "--format=esm",
            "--platform=node",
            "--outfile=" + output,
            "--external:dotnet:*",
        };
        foreach (var (module, path) in aliases)
            arguments.Add($"--alias:{module}={path.Replace('\\', '/')}");
        await RunExternalAsync(esbuild, arguments, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RunSharpTSAsync(string compiler, string contract, string entry, string output,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
                 {
                     compiler, "--compile", entry, "-t", "dll", "--hosted", "--ref-asm", "--verify", "--checkJs=false",
                     "-r", contract, "-o", Path.Combine(output, "Plugin.dll"),
                 })
            start.ArgumentList.Add(argument);
        var result = await RunAsync(start, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"SharpTS compile failed ({result.ExitCode}): {result.Output}");
    }

    private static async Task RunExternalAsync(string command, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            start = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("/d");
            start.ArgumentList.Add("/s");
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add(command + " " + string.Join(' ', arguments.Select(QuoteIfNeeded)));
        }
        else
        {
            start = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command + " " + string.Join(' ', arguments.Select(QuoteIfNeeded)));
        }
        var result = await RunAsync(start, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{command} failed ({result.ExitCode}): {result.Output}");
    }

    private static string QuoteIfNeeded(string value)
        => value.Any(character => char.IsWhiteSpace(character) || character is '"' or '&' or '|' or '<' or '>' or '^')
            ? "\"" + value.Replace("\"", "\\\"") + "\""
            : value;

    private static async Task<(int ExitCode, string Output)> RunAsync(ProcessStartInfo start,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new InvalidOperationException($"could not start {start.FileName}");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        var combined = string.IsNullOrEmpty(error) ? output : $"{output}\n{error}";
        return (process.ExitCode, combined.Trim());
    }
}
