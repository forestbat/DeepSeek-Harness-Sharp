using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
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
    bool VerifyToolchain = false,
    string? CacheDirectory = null,
    bool Hosted = true);

public sealed record TypeScriptPluginBuildResult(
    string Package,
    string OutputDirectory,
    string ManifestPath,
    string ArtifactPath,
    string EntryPath,
    bool CacheHit = false);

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

    private static readonly Dictionary<string, string[]> NodeDirectCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fs"] = ["read", "write"],
        ["fs/promises"] = ["read", "write"],
        ["child_process"] = ["write"],
        ["http"] = ["network"],
        ["https"] = ["network"],
        ["http2"] = ["network"],
        ["net"] = ["network"],
        ["tls"] = ["network"],
        ["dns"] = ["network"],
        ["dns/promises"] = ["network"],
        ["dgram"] = ["network"],
    };
    private static readonly string[] UnsupportedNodeModules = ["sqlite", "sqlite/promises"];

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
        RejectNativeNodeAddons(source);
        string? cacheDirectory = null;
        string? cacheKey = null;
        if (!string.IsNullOrWhiteSpace(options.CacheDirectory))
        {
            cacheDirectory = Path.GetFullPath(options.CacheDirectory);
            cacheKey = ComputeCacheKey(source, output, package, options, toolchain);
            if (TryRestoreCache(Path.Combine(cacheDirectory, cacheKey), output))
                return new TypeScriptPluginBuildResult(package.Package, output,
                    Path.Combine(output, TypeScriptPluginManifest.FileName), Path.Combine(output, "Plugin.dll"),
                    package.EntryPath, CacheHit: true);
        }
        var stage = Path.Combine(output, $".build-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            var sdk = ExtractSdk(stage);
            var wrapper = Path.Combine(stage, "entry.ts");
            await File.WriteAllTextAsync(wrapper, WrapperSource(stage, package), cancellationToken).ConfigureAwait(false);
            var bundle = Path.Combine(stage, "bundle.mjs");
            var metafile = Path.Combine(stage, "bundle.meta.json");
            try
            {
                await RunEsbuildAsync(options.EsbuildCommand, wrapper, bundle, metafile, sdk,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException error) when (error.Message.Contains(".node", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "TypeScript plugin uses a native Node addon (*.node), which is not supported by the first-version plugin runtime.", error);
            }
            NormalizeEsbuildBundle(bundle);
            var nodeModules = ReadExternalNodeModules(metafile);
            foreach (var unsupported in UnsupportedNodeModules)
                if (nodeModules.Contains(unsupported, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"TypeScript plugin uses node:{unsupported}, which is not supported by the first-version plugin runtime; use a host service instead.");
            var directCapabilities = NodeCapabilities(nodeModules);
            var compiled = Path.Combine(stage, "out");
            Directory.CreateDirectory(compiled);
            await RunSharpTSAsync(options.SharpTSCompiler, options.ContractAssembly, bundle, compiled, options.Hosted,
                cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(output);
            var builtFiles = Directory.EnumerateFiles(compiled)
                .Select(file => Path.GetFileName(file))
                .ToList();
            foreach (var file in builtFiles)
                File.Copy(Path.Combine(compiled, file), Path.Combine(output, file), overwrite: true);
            var manifest = WriteManifest(output, package, toolchain, directCapabilities);
            builtFiles.Add(Path.GetFileName(manifest));
            if (cacheDirectory is not null && cacheKey is not null)
                StoreCache(Path.Combine(cacheDirectory, cacheKey), output, builtFiles);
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
        SharpTsToolchainCheck toolchain, IReadOnlyList<string> directCapabilities)
    {
        var manifest = new JsonObject
        {
            ["schemaVersion"] = TypeScriptPluginManifest.CurrentSchemaVersion,
            ["package"] = package.Package,
            ["artifact"] = "Plugin.dll",
            ["inject"] = new JsonArray([.. package.Inject.Select(value => JsonValue.Create(value))]),
            ["directCapabilities"] = new JsonArray([.. directCapabilities.Select(value => JsonValue.Create(value))]),
        ["toolchain"] = new JsonObject
        {
            ["compiler"] = toolchain.CompilerSlug,
            ["compilerSha256"] = toolchain.CompilerSha256,
            ["hostingAbstractionsSha256"] = toolchain.HostingAbstractionsSha256,
            ["commit"] = SharpTsToolchain.Commit,
            ["version"] = SharpTsToolchain.Version,
            ["sdk"] = SharpTsToolchain.BuildSdk,
            ["verified"] = toolchain.Verified,
        },
        };
        if (package.ClientEntry is not null)
            manifest["clientEntry"] = Path.GetFileName(package.ClientEntry);
        var path = TypeScriptPluginManifest.PathIn(output);
        File.WriteAllText(path, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    /** Packs one built TypeScript plugin directory into a gzip-tar archive without an outer directory. */
    public static string Pack(string packageDirectory, string archivePath)
    {
        var source = Path.GetFullPath(packageDirectory);
        if (!TypeScriptPluginManifest.ExistsIn(source))
            throw new InvalidOperationException($"TypeScript plugin directory has no {TypeScriptPluginManifest.FileName}: {source}");
        var archive = Path.GetFullPath(archivePath);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        var temporary = archive + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = File.Create(temporary))
            using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
                TarFile.CreateFromDirectory(source, gzip, includeBaseDirectory: false);
            File.Move(temporary, archive, overwrite: true);
            return archive;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static string ComputeCacheKey(string source, string output,
        (string Package, string EntryPath, string? ClientEntry, IReadOnlyList<string> Inject) package,
        TypeScriptPluginBuildOptions options, SharpTsToolchainCheck toolchain)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }
        Add("cache-v1");
        Add(package.Package);
        Add(Path.GetRelativePath(source, package.EntryPath).Replace('\\', '/'));
        Add(package.ClientEntry is null ? "" : Path.GetRelativePath(source, package.ClientEntry).Replace('\\', '/'));
        Add(string.Join('\n', package.Inject));
        Add(toolchain.CompilerSha256);
        Add(toolchain.HostingAbstractionsSha256 ?? "");
        Add(options.EsbuildCommand);
        Add(SharpTsToolchain.Sha256(options.ContractAssembly));
        Add(typeof(TypeScriptPluginBuilder).Assembly.ManifestModule.ModuleVersionId.ToString());
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var outputRoot = Path.TrimEndingDirectorySeparator(output) + Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                     .Where(path => !path.StartsWith(outputRoot, comparison))
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            if (relative.Split('/').Any(segment => segment == ".git" || segment.StartsWith(".build-", StringComparison.Ordinal)))
                continue;
            Add(relative);
            var length = new FileInfo(file).Length;
            Add(length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var stream = File.OpenRead(file);
            hash.AppendData(SHA256.HashData(stream));
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static bool TryRestoreCache(string cached, string output)
    {
        if (!Directory.Exists(cached)
            || !File.Exists(Path.Combine(cached, TypeScriptPluginManifest.FileName))
            || !File.Exists(Path.Combine(cached, "Plugin.dll")))
            return false;
        Directory.CreateDirectory(output);
        foreach (var file in Directory.EnumerateFiles(cached, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(cached, file);
            var target = Path.Combine(output, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        return true;
    }

    private static void StoreCache(string cached, string output, IReadOnlyList<string> files)
    {
        var parent = Path.GetDirectoryName(cached)!;
        Directory.CreateDirectory(parent);
        if (Directory.Exists(cached))
            return;
        var temporary = Path.Combine(parent, $".tmp-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(temporary);
            foreach (var file in files)
                File.Copy(Path.Combine(output, file), Path.Combine(temporary, file), overwrite: true);
            Directory.Move(temporary, cached);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
            if (!Directory.Exists(cached))
                throw;
        }
    }

    private static void RejectNativeNodeAddons(string source)
    {
        string? native;
        try
        {
            native = Directory.EnumerateFiles(source, "*.node", SearchOption.AllDirectories).FirstOrDefault();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (native is not null)
            throw new InvalidOperationException(
                $"TypeScript plugin contains a native Node addon ({Path.GetRelativePath(source, native)}), which is not supported by the first-version plugin runtime.");
    }

    private static IReadOnlyList<string> ReadExternalNodeModules(string metafile)
    {
        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(File.ReadAllText(metafile));
        var root = document.RootElement;
        foreach (var sectionName in new[] { "inputs", "outputs" })
        {
            if (!root.TryGetProperty(sectionName, out var section) || section.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var entry in section.EnumerateObject())
            {
                if (!entry.Value.TryGetProperty("imports", out var imports) || imports.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var import in imports.EnumerateArray())
                {
                    if (!import.TryGetProperty("path", out var pathProperty)
                        || pathProperty.ValueKind != JsonValueKind.String)
                        continue;
                    var path = pathProperty.GetString() ?? "";
                    if (path.StartsWith("node:", StringComparison.OrdinalIgnoreCase))
                        modules.Add(path[5..]);
                    else if (NodeDirectCapabilities.ContainsKey(path) || UnsupportedNodeModules.Contains(path, StringComparer.OrdinalIgnoreCase))
                        modules.Add(path);
                }
            }
        }
        return [.. modules.OrderBy(module => module, StringComparer.Ordinal)];
    }

    /**
     * SharpTS rejects a bare comma expression directly after return; esbuild emits that form in
     * its bundled helper functions. Parenthesizing it keeps the JavaScript semantics unchanged.
     */
    private static void NormalizeEsbuildBundle(string path)
    {
        var source = File.ReadAllText(path);
        var output = new StringBuilder(source.Length + 16);
        var index = 0;
        while (index < source.Length)
        {
            var current = source[index];
            if (current is '\'' or '"')
            {
                var end = SkipString(source, index, current);
                output.Append(source, index, end - index);
                index = end;
                continue;
            }
            if (current == '`')
            {
                var end = SkipTemplate(source, index);
                output.Append(source, index, end - index);
                index = end;
                continue;
            }
            if (current == '/' && index + 1 < source.Length && source[index + 1] == '/')
            {
                var end = SkipLineComment(source, index);
                output.Append(source, index, end - index);
                index = end;
                continue;
            }
            if (current == '/' && index + 1 < source.Length && source[index + 1] == '*')
            {
                var end = SkipBlockComment(source, index);
                output.Append(source, index, end - index);
                index = end;
                continue;
            }
            if (IsIdentifierPart(current))
            {
                var start = index;
                while (index < source.Length && IsIdentifierPart(source[index]))
                    index++;
                var word = source.AsSpan(start, index - start);
                output.Append(source, start, index - start);
                if (!(word.SequenceEqual("return") || word.SequenceEqual("throw"))
                    || (start > 0 && source[start - 1] == '.'))
                    continue;
                var expressionStart = index;
                var end = index;
                var depth = 0;
                var hasTopLevelComma = false;
                while (end < source.Length)
                {
                    var value = source[end];
                    if (value is '\'' or '"')
                    {
                        end = SkipString(source, end, value);
                        continue;
                    }
                    if (value == '`')
                    {
                        end = SkipTemplate(source, end);
                        continue;
                    }
                    if (value == '/' && end + 1 < source.Length && source[end + 1] == '/')
                    {
                        end = SkipLineComment(source, end);
                        continue;
                    }
                    if (value == '/' && end + 1 < source.Length && source[end + 1] == '*')
                    {
                        end = SkipBlockComment(source, end);
                        continue;
                    }
                    if (value is '(' or '[' or '{')
                        depth++;
                    else if (value is ')' or ']' or '}')
                    {
                        if (depth == 0)
                            break;
                        depth--;
                    }
                    else if (value == ';' && depth == 0)
                        break;
                    else if (value == ',' && depth == 0)
                        hasTopLevelComma = true;
                    end++;
                }
                if (hasTopLevelComma)
                {
                    output.Append('(');
                    output.Append(source, expressionStart, end - expressionStart);
                    output.Append(')');
                }
                else
                    output.Append(source, expressionStart, end - expressionStart);
                index = end;
                continue;
            }
            output.Append(current);
            index++;
        }
        if (output.Length != source.Length)
            File.WriteAllText(path, output.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static bool IsIdentifierPart(char value)
        => char.IsLetterOrDigit(value) || value is '_' or '$';

    private static int SkipString(string source, int index, char quote)
    {
        index++;
        while (index < source.Length)
        {
            if (source[index] == '\\')
            {
                index += 2;
                continue;
            }
            if (source[index] == quote)
                return index + 1;
            index++;
        }
        return index;
    }

    private static int SkipTemplate(string source, int index)
    {
        index++;
        while (index < source.Length)
        {
            if (source[index] == '\\')
            {
                index += 2;
                continue;
            }
            if (source[index] == '`')
                return index + 1;
            index++;
        }
        return index;
    }

    private static int SkipLineComment(string source, int index)
    {
        while (index < source.Length && source[index] is not ('\r' or '\n'))
            index++;
        return index;
    }

    private static int SkipBlockComment(string source, int index)
    {
        index += 2;
        while (index + 1 < source.Length)
        {
            if (source[index] == '*' && source[index + 1] == '/')
                return index + 2;
            index++;
        }
        return source.Length;
    }

    private static IReadOnlyList<string> NodeCapabilities(IReadOnlyList<string> modules)
    {
        var capabilities = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var module in modules)
            if (NodeDirectCapabilities.TryGetValue(module, out var mapped))
                foreach (var capability in mapped)
                    capabilities.Add(capability);
        return [.. capabilities];
    }

    private static async Task RunEsbuildAsync(string esbuild, string entry, string output, string metafile,
        IReadOnlyDictionary<string, string> aliases, CancellationToken cancellationToken)
    {
        var arguments = new List<string>
        {
            entry,
            "--bundle",
            "--format=esm",
            "--platform=node",
            "--outfile=" + output,
            "--metafile=" + metafile,
            "--external:dotnet:*",
        };
        foreach (var (module, path) in aliases)
            arguments.Add($"--alias:{module}={path.Replace('\\', '/')}");
        await RunExternalAsync(esbuild, arguments, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RunSharpTSAsync(string compiler, string contract, string entry, string output, bool hosted,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var arguments = new List<string> { compiler, "--compile", entry, "-t", "dll" };
        if (hosted)
            arguments.Add("--hosted");
        arguments.AddRange(["--ref-asm", "--verify", "--checkJs=false", "-r", contract, "-o", Path.Combine(output, "Plugin.dll")]);
        foreach (var argument in arguments)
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
