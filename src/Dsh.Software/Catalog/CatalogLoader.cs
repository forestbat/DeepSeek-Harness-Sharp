using Dsh.Software.Serialization;

namespace Dsh.Software.Catalog;

/** Loads embedded, user-directory, and explicit YAML/JSON catalog layers and merges them cleanly. */
public static class CatalogLoader
{
    public const int SupportedSchema = 1;
    private const string EmbeddedPrefix = "Dsh.Software.Catalog.Embedded.";
    private static readonly string[] CatalogExtensions = [".yaml", ".yml", ".json"];

    public static CatalogLoadResult Load(
        string? configDir = null,
        IReadOnlyList<string>? extraOverlayPaths = null,
        string? stateDir = null)
    {
        List<CatalogLayer> layers = [];
        List<string> warnings = [];

        var embedded = ReadEmbeddedSources();
        var merged = MergeLayer(embedded, "embedded", warnings);
        layers.AddRange(embedded.Select(source => new CatalogLayer(source.Name, "embedded")));

        List<(string Name, string Text)> overlays = [];
        if (!string.IsNullOrWhiteSpace(stateDir))
        {
            foreach (var ext in CatalogExtensions)
            {
                var rootCatalog = Path.Combine(stateDir, $"catalog{ext}");
                if (File.Exists(rootCatalog))
                    overlays.Add((Path.GetFileName(rootCatalog), File.ReadAllText(rootCatalog)));
            }
            CollectDirectoryOverlays(Path.Combine(stateDir, "catalogs"), overlays);
        }

        if (!string.IsNullOrWhiteSpace(configDir))
            CollectDirectoryOverlays(Path.Combine(configDir, "catalog.d"), overlays);

        if (extraOverlayPaths is not null)
        {
            foreach (var rawPath in extraOverlayPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
            {
                var path = Path.GetFullPath(rawPath);
                if (Directory.Exists(path))
                {
                    CollectDirectoryOverlays(path, overlays);
                }
                else if (File.Exists(path))
                {
                    overlays.Add((Path.GetFileName(path), File.ReadAllText(path)));
                }
                else
                {
                    warnings.Add($"Catalog overlay not found: {path}");
                }
            }
        }

        if (overlays.Count > 0)
        {
            var overlayMap = MergeLayer(overlays, "overlay", warnings, merged);
            merged = SoftwareCatalogParser.MergeMaps(merged, overlayMap);
            layers.AddRange(overlays.Select(source => new CatalogLayer(source.Name, "overlay")));
        }

        var document = ParseDocument(merged);
        return new CatalogLoadResult(document, layers, warnings);
    }

    public static CatalogLoadResult LoadFromTexts(params (string Name, string Text)[] sources)
    {
        List<string> warnings = [];
        var merged = MergeLayer(sources, "custom", warnings);
        var document = ParseDocument(merged);
        List<CatalogLayer> layers = [.. sources.Select(source => new CatalogLayer(source.Name, "custom"))];
        return new CatalogLoadResult(document, layers, warnings);
    }

    private static void CollectDirectoryOverlays(string directory, List<(string Name, string Text)> overlays)
    {
        if (!Directory.Exists(directory))
            return;
        foreach (var file in Directory.GetFiles(directory)
            .Where(static path => IsCatalogExtension(Path.GetExtension(path)))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            overlays.Add((Path.GetFileName(file), File.ReadAllText(file)));
        }
    }

    private static bool IsCatalogExtension(string? ext)
        => !string.IsNullOrEmpty(ext) && CatalogExtensions.Any(candidate => candidate.Equals(ext, StringComparison.OrdinalIgnoreCase));

    private static List<(string Name, string Text)> ReadEmbeddedSources()
    {
        var assembly = typeof(CatalogLoader).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(static name => name.StartsWith(EmbeddedPrefix, StringComparison.Ordinal) &&
                IsCatalogExtension(Path.GetExtension(name)))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToList();

        List<(string Name, string Text)> result = new(names.Count);
        foreach (var resourceName in names)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Missing embedded catalog resource '{resourceName}'.");
            using var reader = new StreamReader(stream);
            result.Add((resourceName[EmbeddedPrefix.Length..], reader.ReadToEnd()));
        }
        return result;
    }

    private static CatalogMapValue MergeLayer(
        IEnumerable<(string Name, string Text)> sources,
        string layerName,
        List<string> warnings,
        CatalogMapValue? baseMap = null)
    {
        var root = CatalogMapValue.Empty;
        HashSet<string> definedTools = new(StringComparer.Ordinal);
        HashSet<string> definedConfigs = new(StringComparer.Ordinal);

        foreach (var (name, text) in sources)
        {
            var map = SoftwareCatalogParser.Parse(text, name);
            map = InjectCategories(map, name, baseMap, root);

            CheckDuplicates(map, "tools", definedTools, name, layerName, warnings);
            CheckDuplicates(map, "configs", definedConfigs, name, layerName, warnings);
            root = SoftwareCatalogParser.MergeMaps(root, map);
        }

        return root;
    }

    private static CatalogMapValue InjectCategories(
        CatalogMapValue map,
        string fileName,
        CatalogMapValue? baseMap,
        CatalogMapValue? layerMap)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem is "templates" or "sets")
            return map;

        Dictionary<string, CatalogValue> updatedRoot = new(map.Entries, StringComparer.Ordinal);
        foreach (var section in new[] { "tools", "configs" })
        {
            if (!updatedRoot.TryGetValue(section, out var sectionVal) || sectionVal is not CatalogMapValue sectionMap)
                continue;
            Dictionary<string, CatalogValue> updatedSection = new(sectionMap.Entries, StringComparer.Ordinal);
            foreach (var (id, itemVal) in sectionMap.Entries)
            {
                if (itemVal is not CatalogMapValue itemMap ||
                    itemMap.Entries.ContainsKey("category") ||
                    HasExistingCategory(baseMap, section, id) ||
                    HasExistingCategory(layerMap, section, id))
                {
                    continue;
                }
                Dictionary<string, CatalogValue> withCategory = new(itemMap.Entries, StringComparer.Ordinal)
                {
                    ["category"] = new CatalogStringValue(stem),
                };
                updatedSection[id] = new CatalogMapValue(withCategory);
            }
            updatedRoot[section] = new CatalogMapValue(updatedSection);
        }
        return new CatalogMapValue(updatedRoot);
    }

    private static bool HasExistingCategory(CatalogMapValue? map, string section, string id)
        => map is not null &&
           map.Entries.TryGetValue(section, out var sectionVal) &&
           sectionVal is CatalogMapValue sectionMap &&
           sectionMap.Entries.TryGetValue(id, out var itemVal) &&
           itemVal is CatalogMapValue itemMap &&
           itemMap.Entries.ContainsKey("category");

    private static void CheckDuplicates(
        CatalogMapValue map,
        string section,
        HashSet<string> seen,
        string fileName,
        string layerName,
        List<string> warnings)
    {
        if (!map.Entries.TryGetValue(section, out var sectionVal) || sectionVal is not CatalogMapValue sectionMap)
            return;
        foreach (var id in sectionMap.Entries.Keys)
        {
            if (!seen.Add(id))
                warnings.Add($"Duplicate {section} entry '{id}' in {layerName} file {fileName}.");
        }
    }

    public static CatalogDocument ParseDocument(CatalogMapValue root)
    {
        var schema = root.Entries.TryGetValue("schema", out var schemaVal) ? (int)(schemaVal.AsInt() ?? SupportedSchema) : SupportedSchema;
        var minVersion = root.Entries.TryGetValue("min_engine", out var minVal) ? minVal.AsString() : null;
        var env = root.Entries.TryGetValue("env", out var envVal) && envVal is CatalogMapValue envMap
            ? ParseEnv(envMap)
            : new EnvSettings([], [], new BinDirs());

        var methods = ParseSection(root, "methods", ParseMethod);
        var actions = ParseSection(root, "actions", ParseAction);
        var tools = ParseSection(root, "tools", ParseTool);
        var configs = ParseSection(root, "configs", ParseConfig);
        var bundles = ParseSection(root, "bundles", ParseBundle);

        return new CatalogDocument(schema, minVersion, env, methods, actions, tools, configs, bundles);
    }

    private static Dictionary<string, T> ParseSection<T>(CatalogMapValue root, string key, Func<CatalogMapValue, T> parser)
    {
        Dictionary<string, T> result = new(StringComparer.Ordinal);
        if (!root.Entries.TryGetValue(key, out var val) || val is not CatalogMapValue map)
            return result;
        foreach (var (id, itemVal) in map.Entries)
        {
            if (itemVal is not CatalogMapValue itemMap)
                throw new FormatException($"Expected mapping for {key}.{id}.");
            result[id] = parser(itemMap);
        }
        return result;
    }

    private static EnvSettings ParseEnv(CatalogMapValue map)
    {
        var path = ReadStringList(map, "path");
        var shellPath = ReadStringList(map, "shell_path");
        BinDirs binDir = new();
        if (map.Entries.TryGetValue("bin_dir", out var bdVal) && bdVal is CatalogMapValue bd)
        {
            binDir = new BinDirs(
                User: ReadOptionalString(bd, "user") ?? "~/.local/bin",
                System: ReadOptionalString(bd, "system") ?? "/usr/local/bin",
                WindowsUser: ReadOptionalString(bd, "windows_user") ?? "~/AppData/Local/dsh-software/bin");
        }
        return new EnvSettings(path, shellPath, binDir);
    }

    private static MethodSpec ParseMethod(CatalogMapValue map) => new(
        Desc: ReadOptionalString(map, "desc"),
        When: ReadStringList(map, "when"),
        Scope: ParseScope(ReadOptionalString(map, "scope")),
        Expects: ReadStringList(map, "expects"),
        Defaults: ReadSubMap(map, "defaults"),
        Install: ReadOptionalString(map, "install"),
        Update: ReadOptionalString(map, "update"),
        Installed: ParseQuery(map, "installed"),
        Latest: ParseQuery(map, "latest"));

    private static ActionSpec ParseAction(CatalogMapValue map) => new(
        Desc: ReadOptionalString(map, "desc"),
        Defaults: ReadSubMap(map, "defaults"),
        Check: ReadOptionalString(map, "check"),
        Apply: ReadOptionalString(map, "apply"),
        Revert: ReadOptionalString(map, "revert"));

    private static ToolSpec ParseTool(CatalogMapValue map)
    {
        var explicitEmptyBins = map.Entries.TryGetValue("bins", out var binsVal) &&
            binsVal is CatalogArrayValue binsArr && binsArr.Items.Count == 0;
        List<InstallEntry> entries = [];
        if (map.Entries.TryGetValue("install", out var installVal) && installVal is CatalogArrayValue arr)
        {
            foreach (var item in arr.Items)
            {
                if (item is not CatalogMapValue entryMap)
                    throw new FormatException("Tool install entry must be a mapping.");
                entries.Add(ParseInstallEntry(entryMap));
            }
        }
        return new ToolSpec(
            Desc: ReadOptionalString(map, "desc"),
            Category: ReadOptionalString(map, "category"),
            Bin: ReadOptionalString(map, "bin"),
            Bins: ReadStringList(map, "bins"),
            ExplicitEmptyBins: explicitEmptyBins,
            Detect: ParseDetect(map),
            Install: entries,
            Manual: ReadOptionalString(map, "manual"),
            Depends: ReadStringList(map, "depends"),
            When: ReadStringList(map, "when"),
            Shell: ParseShell(map));
    }

    private static InstallEntry ParseInstallEntry(CatalogMapValue map)
    {
        HashSet<string> reserved = new(["method", "run", "depends", "when", "scope", "portable", "lanes", "update", "latest"], StringComparer.Ordinal);
        Dictionary<string, CatalogValue> parameters = new(StringComparer.Ordinal);
        foreach (var (key, value) in map.Entries)
        {
            if (!reserved.Contains(key))
                parameters[key] = value;
        }
        return new InstallEntry(
            Method: ReadOptionalString(map, "method"),
            Run: ReadOptionalString(map, "run"),
            Depends: ReadStringList(map, "depends"),
            When: ReadStringList(map, "when"),
            Scope: ParseScope(ReadOptionalString(map, "scope")),
            Portable: map.Entries.TryGetValue("portable", out var portVal) && portVal.AsBool() == true,
            Lanes: ReadStringList(map, "lanes"),
            Update: ReadOptionalString(map, "update"),
            Latest: ParseQuery(map, "latest"),
            Params: parameters);
    }

    private static ConfigSpec ParseConfig(CatalogMapValue map)
    {
        List<StepSpec> steps = [];
        if (map.Entries.TryGetValue("steps", out var stepsVal) && stepsVal is CatalogArrayValue arr)
        {
            foreach (var item in arr.Items)
            {
                if (item is not CatalogMapValue stepMap)
                    throw new FormatException("Config step entry must be a mapping.");
                steps.Add(ParseStep(stepMap));
            }
        }
        return new ConfigSpec(
            Desc: ReadOptionalString(map, "desc"),
            Category: ReadOptionalString(map, "category"),
            Depends: ReadStringList(map, "depends"),
            When: ReadStringList(map, "when"),
            Scope: ParseScope(ReadOptionalString(map, "scope")),
            Steps: steps,
            Check: ReadOptionalString(map, "check"),
            Apply: ReadOptionalString(map, "apply"),
            Revert: ReadOptionalString(map, "revert"));
    }

    private static StepSpec ParseStep(CatalogMapValue map)
    {
        HashSet<string> reserved = new(["use", "check", "run", "revert"], StringComparer.Ordinal);
        Dictionary<string, CatalogValue> parameters = new(StringComparer.Ordinal);
        foreach (var (key, value) in map.Entries)
        {
            if (!reserved.Contains(key))
                parameters[key] = value;
        }
        return new StepSpec(
            Use: ReadOptionalString(map, "use"),
            Check: ReadOptionalString(map, "check"),
            Run: ReadOptionalString(map, "run"),
            Revert: ReadOptionalString(map, "revert"),
            Params: parameters);
    }

    private static BundleSpec ParseBundle(CatalogMapValue map) => new(
        Name: ReadOptionalString(map, "name"),
        Desc: ReadOptionalString(map, "desc"),
        Items: ReadStringList(map, "items"),
        Bundles: ReadStringList(map, "bundles"));

    private static DetectSpec? ParseDetect(CatalogMapValue map)
    {
        if (!map.Entries.TryGetValue("detect", out var val) || val is not CatalogMapValue sub)
            return null;
        return new DetectSpec(ReadOptionalString(sub, "cmd"), ReadOptionalString(sub, "version"));
    }

    private static QuerySpec? ParseQuery(CatalogMapValue map, string key)
    {
        if (!map.Entries.TryGetValue(key, out var val) || val is not CatalogMapValue sub)
            return null;
        return new QuerySpec(
            Cmd: ReadOptionalString(sub, "cmd"),
            Http: ReadOptionalString(sub, "http"),
            Json: ReadOptionalString(sub, "json"),
            Regex: ReadOptionalString(sub, "regex"));
    }

    private static ShellSpec? ParseShell(CatalogMapValue map)
    {
        if (!map.Entries.TryGetValue("shell", out var val) || val is not CatalogMapValue sub)
            return null;
        return new ShellSpec(
            Path: ReadStringList(sub, "path"),
            Env: ReadStringMap(sub, "env"),
            Alias: ReadStringMap(sub, "alias"),
            Init: ReadStringMap(sub, "init"));
    }

    private static ScopeSpec? ParseScope(string? raw) => raw switch
    {
        null => null,
        "user" => ScopeSpec.User,
        "system" => ScopeSpec.System,
        "any" => ScopeSpec.Any,
        _ => throw new FormatException($"Unknown scope '{raw}'."),
    };

    private static string? ReadOptionalString(CatalogMapValue map, string key)
        => map.Entries.TryGetValue(key, out var val) ? val.AsString() ?? throw new FormatException($"Expected string for '{key}'.") : null;

    private static IReadOnlyList<string> ReadStringList(CatalogMapValue map, string key)
    {
        if (!map.Entries.TryGetValue(key, out var val))
            return [];
        if (val is not CatalogArrayValue arr)
            throw new FormatException($"Expected array for '{key}'.");
        return [.. arr.Items.Select(item => item.AsString() ?? throw new FormatException($"Expected string element in '{key}'."))];
    }

    private static IReadOnlyDictionary<string, string> ReadStringMap(CatalogMapValue map, string key)
    {
        if (!map.Entries.TryGetValue(key, out var val))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        if (val is not CatalogMapValue sub)
            throw new FormatException($"Expected mapping for '{key}'.");
        Dictionary<string, string> result = new(sub.Entries.Count, StringComparer.Ordinal);
        foreach (var (k, v) in sub.Entries)
            result[k] = v.AsString() ?? throw new FormatException($"Expected string value for '{key}.{k}'.");
        return result;
    }

    private static IReadOnlyDictionary<string, CatalogValue> ReadSubMap(CatalogMapValue map, string key)
    {
        if (!map.Entries.TryGetValue(key, out var val))
            return new Dictionary<string, CatalogValue>(StringComparer.Ordinal);
        if (val is not CatalogMapValue sub)
            throw new FormatException($"Expected mapping for '{key}'.");
        return sub.Entries;
    }
}
