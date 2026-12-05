using Dsh.Software.Toml;

namespace Dsh.Software.Catalog;

/** Loads embedded, state-dir overlay, and explicit TOML catalog layers and merges them cleanly. */
public static class CatalogLoader
{
    public const int SupportedSchema = 1;
    private const string EmbeddedPrefix = "Dsh.Software.Catalog.Embedded.";

    public static CatalogLoadResult Load(
        string? configDir = null,
        IReadOnlyList<string>? extraOverlayPaths = null)
    {
        List<CatalogLayer> layers = [];
        List<string> warnings = [];

        var embedded = ReadEmbeddedSources();
        var merged = MergeLayer(embedded, "embedded", warnings);
        layers.AddRange(embedded.Select(source => new CatalogLayer(source.Name, "embedded")));

        List<(string Name, string Text)> overlays = [];
        if (!string.IsNullOrWhiteSpace(configDir))
        {
            var overlayDir = Path.Combine(configDir, "catalog.d");
            if (Directory.Exists(overlayDir))
            {
                foreach (var file in Directory.GetFiles(overlayDir, "*.toml").OrderBy(Path.GetFileName, StringComparer.Ordinal))
                    overlays.Add((Path.GetFileName(file), File.ReadAllText(file)));
            }
        }

        if (extraOverlayPaths is not null)
        {
            foreach (var rawPath in extraOverlayPaths.Where(path => !string.IsNullOrWhiteSpace(path)))
            {
                var path = Path.GetFullPath(rawPath);
                if (!File.Exists(path))
                {
                    warnings.Add($"Catalog overlay not found: {path}");
                    continue;
                }
                overlays.Add((Path.GetFileName(path), File.ReadAllText(path)));
            }
        }

        if (overlays.Count > 0)
        {
            var overlayTable = MergeLayer(overlays, "overlay", warnings, merged);
            merged = SoftwareToml.MergeTables(merged, overlayTable);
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

    private static List<(string Name, string Text)> ReadEmbeddedSources()
    {
        var assembly = typeof(CatalogLoader).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(EmbeddedPrefix, StringComparison.Ordinal) && name.EndsWith(".toml", StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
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

    private static TomlTableValue MergeLayer(
        IEnumerable<(string Name, string Text)> sources,
        string layerName,
        List<string> warnings,
        TomlTableValue? baseTable = null)
    {
        Dictionary<string, TomlValue> current = [];
        var root = new TomlTableValue(current);
        HashSet<string> definedTools = new(StringComparer.Ordinal);
        HashSet<string> definedConfigs = new(StringComparer.Ordinal);

        foreach (var (name, text) in sources)
        {
            var table = SoftwareToml.Parse(text, name);
            table = InjectCategories(table, name, baseTable, root);

            CheckDuplicates(table, "tools", definedTools, name, layerName, warnings);
            CheckDuplicates(table, "configs", definedConfigs, name, layerName, warnings);
            root = SoftwareToml.MergeTables(root, table);
        }

        return root;
    }

    private static TomlTableValue InjectCategories(
        TomlTableValue table,
        string fileName,
        TomlTableValue? baseTable,
        TomlTableValue? layerTable)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem is "templates" or "sets")
            return table;

        Dictionary<string, TomlValue> updatedRoot = new(table.Entries, StringComparer.Ordinal);
        foreach (var section in new[] { "tools", "configs" })
        {
            if (!updatedRoot.TryGetValue(section, out var sectionVal) || sectionVal is not TomlTableValue sectionTable)
                continue;
            Dictionary<string, TomlValue> updatedSection = new(sectionTable.Entries, StringComparer.Ordinal);
            foreach (var (id, itemVal) in sectionTable.Entries)
            {
                if (itemVal is not TomlTableValue itemTable ||
                    itemTable.Entries.ContainsKey("category") ||
                    HasExistingCategory(baseTable, section, id) ||
                    HasExistingCategory(layerTable, section, id))
                {
                    continue;
                }
                Dictionary<string, TomlValue> withCategory = new(itemTable.Entries, StringComparer.Ordinal)
                {
                    ["category"] = new TomlStringValue(stem),
                };
                updatedSection[id] = new TomlTableValue(withCategory);
            }
            updatedRoot[section] = new TomlTableValue(updatedSection);
        }
        return new TomlTableValue(updatedRoot);
    }

    private static bool HasExistingCategory(TomlTableValue? table, string section, string id)
        => table is not null &&
           table.Entries.TryGetValue(section, out var sectionVal) &&
           sectionVal is TomlTableValue sectionTable &&
           sectionTable.Entries.TryGetValue(id, out var itemVal) &&
           itemVal is TomlTableValue itemTable &&
           itemTable.Entries.ContainsKey("category");

    private static void CheckDuplicates(
        TomlTableValue table,
        string section,
        HashSet<string> seen,
        string fileName,
        string layerName,
        List<string> warnings)
    {
        if (!table.Entries.TryGetValue(section, out var sectionVal) || sectionVal is not TomlTableValue sectionTable)
            return;
        foreach (var id in sectionTable.Entries.Keys)
        {
            if (!seen.Add(id))
                warnings.Add($"Duplicate {section} entry '{id}' in {layerName} file {fileName}.");
        }
    }

    public static CatalogDocument ParseDocument(TomlTableValue root)
    {
        var schema = root.Entries.TryGetValue("schema", out var schemaVal) ? (int)(schemaVal.AsInt() ?? SupportedSchema) : SupportedSchema;
        var minVersion = root.Entries.TryGetValue("min_engine", out var minVal) ? minVal.AsString() : null;
        var env = root.Entries.TryGetValue("env", out var envVal) && envVal is TomlTableValue envTable
            ? ParseEnv(envTable)
            : new EnvSettings([], [], new BinDirs());

        var methods = ParseSection(root, "methods", ParseMethod);
        var actions = ParseSection(root, "actions", ParseAction);
        var tools = ParseSection(root, "tools", ParseTool);
        var configs = ParseSection(root, "configs", ParseConfig);
        var bundles = ParseSection(root, "bundles", ParseBundle);

        return new CatalogDocument(schema, minVersion, env, methods, actions, tools, configs, bundles);
    }

    private static Dictionary<string, T> ParseSection<T>(TomlTableValue root, string key, Func<TomlTableValue, T> parser)
    {
        Dictionary<string, T> result = new(StringComparer.Ordinal);
        if (!root.Entries.TryGetValue(key, out var val) || val is not TomlTableValue table)
            return result;
        foreach (var (id, itemVal) in table.Entries)
        {
            if (itemVal is not TomlTableValue itemTable)
                throw new FormatException($"Expected table for {key}.{id}.");
            result[id] = parser(itemTable);
        }
        return result;
    }

    private static EnvSettings ParseEnv(TomlTableValue table)
    {
        var path = ReadStringList(table, "path");
        var shellPath = ReadStringList(table, "shell_path");
        BinDirs binDir = new();
        if (table.Entries.TryGetValue("bin_dir", out var bdVal) && bdVal is TomlTableValue bd)
        {
            binDir = new BinDirs(
                User: ReadOptionalString(bd, "user") ?? "~/.local/bin",
                System: ReadOptionalString(bd, "system") ?? "/usr/local/bin",
                WindowsUser: ReadOptionalString(bd, "windows_user") ?? "~/AppData/Local/dsh-software/bin");
        }
        return new EnvSettings(path, shellPath, binDir);
    }

    private static MethodSpec ParseMethod(TomlTableValue table) => new(
        Desc: ReadOptionalString(table, "desc"),
        When: ReadStringList(table, "when"),
        Scope: ParseScope(ReadOptionalString(table, "scope")),
        Expects: ReadStringList(table, "expects"),
        Defaults: ReadSubTable(table, "defaults"),
        Install: ReadOptionalString(table, "install"),
        Update: ReadOptionalString(table, "update"),
        Installed: ParseQuery(table, "installed"),
        Latest: ParseQuery(table, "latest"));

    private static ActionSpec ParseAction(TomlTableValue table) => new(
        Desc: ReadOptionalString(table, "desc"),
        Defaults: ReadSubTable(table, "defaults"),
        Check: ReadOptionalString(table, "check"),
        Apply: ReadOptionalString(table, "apply"),
        Revert: ReadOptionalString(table, "revert"));

    private static ToolSpec ParseTool(TomlTableValue table)
    {
        var explicitEmptyBins = table.Entries.TryGetValue("bins", out var binsVal) &&
            binsVal is TomlArrayValue binsArr && binsArr.Items.Count == 0;
        List<InstallEntry> entries = [];
        if (table.Entries.TryGetValue("install", out var installVal) && installVal is TomlArrayValue arr)
        {
            foreach (var item in arr.Items)
            {
                if (item is not TomlTableValue entryTable)
                    throw new FormatException("Tool install entry must be a table.");
                entries.Add(ParseInstallEntry(entryTable));
            }
        }
        return new ToolSpec(
            Desc: ReadOptionalString(table, "desc"),
            Category: ReadOptionalString(table, "category"),
            Bin: ReadOptionalString(table, "bin"),
            Bins: ReadStringList(table, "bins"),
            ExplicitEmptyBins: explicitEmptyBins,
            Detect: ParseDetect(table),
            Install: entries,
            Manual: ReadOptionalString(table, "manual"),
            Depends: ReadStringList(table, "depends"),
            When: ReadStringList(table, "when"),
            Shell: ParseShell(table));
    }

    private static InstallEntry ParseInstallEntry(TomlTableValue table)
    {
        HashSet<string> reserved = new(["method", "run", "depends", "when", "scope", "portable", "lanes", "update", "latest"], StringComparer.Ordinal);
        Dictionary<string, TomlValue> parameters = new(StringComparer.Ordinal);
        foreach (var (key, value) in table.Entries)
        {
            if (!reserved.Contains(key))
                parameters[key] = value;
        }
        return new InstallEntry(
            Method: ReadOptionalString(table, "method"),
            Run: ReadOptionalString(table, "run"),
            Depends: ReadStringList(table, "depends"),
            When: ReadStringList(table, "when"),
            Scope: ParseScope(ReadOptionalString(table, "scope")),
            Portable: table.Entries.TryGetValue("portable", out var portVal) && portVal.AsBool() == true,
            Lanes: ReadStringList(table, "lanes"),
            Update: ReadOptionalString(table, "update"),
            Latest: ParseQuery(table, "latest"),
            Params: parameters);
    }

    private static ConfigSpec ParseConfig(TomlTableValue table)
    {
        List<StepSpec> steps = [];
        if (table.Entries.TryGetValue("steps", out var stepsVal) && stepsVal is TomlArrayValue arr)
        {
            foreach (var item in arr.Items)
            {
                if (item is not TomlTableValue stepTable)
                    throw new FormatException("Config step entry must be a table.");
                steps.Add(ParseStep(stepTable));
            }
        }
        return new ConfigSpec(
            Desc: ReadOptionalString(table, "desc"),
            Category: ReadOptionalString(table, "category"),
            Depends: ReadStringList(table, "depends"),
            When: ReadStringList(table, "when"),
            Scope: ParseScope(ReadOptionalString(table, "scope")),
            Steps: steps,
            Check: ReadOptionalString(table, "check"),
            Apply: ReadOptionalString(table, "apply"),
            Revert: ReadOptionalString(table, "revert"));
    }

    private static StepSpec ParseStep(TomlTableValue table)
    {
        HashSet<string> reserved = new(["use", "check", "run", "revert"], StringComparer.Ordinal);
        Dictionary<string, TomlValue> parameters = new(StringComparer.Ordinal);
        foreach (var (key, value) in table.Entries)
        {
            if (!reserved.Contains(key))
                parameters[key] = value;
        }
        return new StepSpec(
            Use: ReadOptionalString(table, "use"),
            Check: ReadOptionalString(table, "check"),
            Run: ReadOptionalString(table, "run"),
            Revert: ReadOptionalString(table, "revert"),
            Params: parameters);
    }

    private static BundleSpec ParseBundle(TomlTableValue table) => new(
        Name: ReadOptionalString(table, "name"),
        Desc: ReadOptionalString(table, "desc"),
        Items: ReadStringList(table, "items"),
        Bundles: ReadStringList(table, "bundles"));

    private static DetectSpec? ParseDetect(TomlTableValue table)
    {
        if (!table.Entries.TryGetValue("detect", out var val) || val is not TomlTableValue sub)
            return null;
        return new DetectSpec(ReadOptionalString(sub, "cmd"), ReadOptionalString(sub, "version"));
    }

    private static QuerySpec? ParseQuery(TomlTableValue table, string key)
    {
        if (!table.Entries.TryGetValue(key, out var val) || val is not TomlTableValue sub)
            return null;
        return new QuerySpec(
            Cmd: ReadOptionalString(sub, "cmd"),
            Http: ReadOptionalString(sub, "http"),
            Json: ReadOptionalString(sub, "json"),
            Regex: ReadOptionalString(sub, "regex"));
    }

    private static ShellSpec? ParseShell(TomlTableValue table)
    {
        if (!table.Entries.TryGetValue("shell", out var val) || val is not TomlTableValue sub)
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

    private static string? ReadOptionalString(TomlTableValue table, string key)
        => table.Entries.TryGetValue(key, out var val) ? val.AsString() ?? throw new FormatException($"Expected string for '{key}'.") : null;

    private static IReadOnlyList<string> ReadStringList(TomlTableValue table, string key)
    {
        if (!table.Entries.TryGetValue(key, out var val))
            return [];
        if (val is not TomlArrayValue arr)
            throw new FormatException($"Expected array for '{key}'.");
        return [.. arr.Items.Select(item => item.AsString() ?? throw new FormatException($"Expected string element in '{key}'."))];
    }

    private static IReadOnlyDictionary<string, string> ReadStringMap(TomlTableValue table, string key)
    {
        if (!table.Entries.TryGetValue(key, out var val))
            return new Dictionary<string, string>(StringComparer.Ordinal);
        if (val is not TomlTableValue sub)
            throw new FormatException($"Expected table for '{key}'.");
        Dictionary<string, string> map = new(sub.Entries.Count, StringComparer.Ordinal);
        foreach (var (k, v) in sub.Entries)
            map[k] = v.AsString() ?? throw new FormatException($"Expected string value for '{key}.{k}'.");
        return map;
    }

    private static IReadOnlyDictionary<string, TomlValue> ReadSubTable(TomlTableValue table, string key)
    {
        if (!table.Entries.TryGetValue(key, out var val))
            return new Dictionary<string, TomlValue>(StringComparer.Ordinal);
        if (val is not TomlTableValue sub)
            throw new FormatException($"Expected table for '{key}'.");
        return sub.Entries;
    }
}
