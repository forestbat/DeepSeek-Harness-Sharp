using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;

namespace Dsh.Software.Storage;

/**
 * In-process file, block, JSON, YAML, INI, line, symlink, keep, and per-key/whole-file rollback engine.
 * Eliminates all child process invocations for config mutations and pre-mutation backups.
 */
public sealed class SoftwareFs(string backupsRoot, string homeDir)
{
    public string BackupsRoot { get; } = backupsRoot;

    public bool CheckNativeStep(NativeStepSpec step)
    {
        var p = step.Params;
        return step.Kind switch
        {
            NativeStepKind.FsWrite => CheckWrite(ResolvePath(p["path"]), p["content"]),
            NativeStepKind.FsBlock => CheckBlock(ResolvePath(p["path"]), p["id"], p.GetValueOrDefault("comment", "#"), p["content"]),
            NativeStepKind.FsJsonSet => CheckStructuredSet(ResolvePath(p["file"]), "json", p["key"], SoftwareCatalogParser.ParseScalarOrRaw(p["value"])),
            NativeStepKind.FsYamlSet => CheckStructuredSet(ResolvePath(p["file"]), "yaml", p["key"], SoftwareCatalogParser.ParseScalarOrRaw(p["value"])),
            NativeStepKind.FsIniSet => CheckIniSet(ResolvePath(p["file"]), p["section"], p["key"], p["value"]),
            NativeStepKind.FsLine => CheckLine(ResolvePath(p["file"]), p["match"], p["line"]),
            NativeStepKind.FsLink => CheckLink(ResolvePath(p["target"]), ResolvePath(p["link"])),
            NativeStepKind.FsKeep => IsKept(ResolvePath(p["path"])),
            _ => false,
        };
    }

    public void ApplyNativeStep(NativeStepSpec step)
    {
        var p = step.Params;
        switch (step.Kind)
        {
            case NativeStepKind.FsWrite:
                Write(ResolvePath(p["path"]), p["content"], p.GetValueOrDefault("mode", "644"));
                break;
            case NativeStepKind.FsBlock:
                Block(ResolvePath(p["path"]), p["id"], p.GetValueOrDefault("comment", "#"), p["content"]);
                break;
            case NativeStepKind.FsBlockRemove:
                RemoveBlock(ResolvePath(p["path"]), p["id"], p.GetValueOrDefault("comment", "#"));
                break;
            case NativeStepKind.FsJsonSet:
                StructuredSet(ResolvePath(p["file"]), "json", p["key"], SoftwareCatalogParser.ParseScalarOrRaw(p["value"]));
                break;
            case NativeStepKind.FsYamlSet:
                StructuredSet(ResolvePath(p["file"]), "yaml", p["key"], SoftwareCatalogParser.ParseScalarOrRaw(p["value"]));
                break;
            case NativeStepKind.FsIniSet:
                IniSet(ResolvePath(p["file"]), p["section"], p["key"], p["value"]);
                break;
            case NativeStepKind.FsLine:
                Line(ResolvePath(p["file"]), p["match"], p["line"], p.GetValueOrDefault("after"));
                break;
            case NativeStepKind.FsLink:
                Link(ResolvePath(p["target"]), ResolvePath(p["link"]));
                break;
            case NativeStepKind.FsKeep:
                Keep(ResolvePath(p["path"]));
                break;
            case NativeStepKind.FsRestore:
                Restore(ResolvePath(p.TryGetValue("path", out var pathVal) ? pathVal : p["file"]), p.GetValueOrDefault("key"));
                break;
            default:
                throw new InvalidOperationException($"Unsupported native filesystem action '{step.Kind}'.");
        }
    }

    public bool CheckWrite(string path, string desiredContent)
    {
        var resolved = FollowSymlinkTarget(path);
        return File.Exists(resolved) && string.Equals(File.ReadAllText(resolved), desiredContent, StringComparison.Ordinal);
    }

    public void Write(string path, string content, string? mode = "644")
    {
        var resolved = FollowSymlinkTarget(path);
        EnsureWholeBackup(resolved);
        AtomicWriteText(resolved, content, ParseUnixMode(mode));
    }

    public bool CheckBlock(string path, string blockId, string commentPrefix, string content)
    {
        var resolved = FollowSymlinkTarget(path);
        if (!File.Exists(resolved))
            return false;
        var text = File.ReadAllText(resolved);
        var (startMarker, endMarker) = BlockMarkers(blockId, commentPrefix);
        var rendered = BuildBlock(startMarker, content, endMarker);
        var startIdx = text.IndexOf(startMarker, StringComparison.Ordinal);
        if (startIdx < 0)
            return false;
        var endIdx = text.IndexOf(endMarker, startIdx, StringComparison.Ordinal);
        if (endIdx < 0)
            return false;
        var existing = text[startIdx..(endIdx + endMarker.Length)];
        return string.Equals(existing.TrimEnd('\r', '\n'), rendered.TrimEnd('\r', '\n'), StringComparison.Ordinal);
    }

    public void Block(string path, string blockId, string commentPrefix, string content)
    {
        var resolved = FollowSymlinkTarget(path);
        EnsureWholeBackup(resolved);
        var existing = File.Exists(resolved) ? File.ReadAllText(resolved) : "";
        var (startMarker, endMarker) = BlockMarkers(blockId, commentPrefix);
        var blockText = BuildBlock(startMarker, content, endMarker);
        var updated = ReplaceOrAppendBlock(existing, startMarker, endMarker, blockText);
        AtomicWriteText(resolved, updated, unixMode: null);
    }

    public void RemoveBlock(string path, string blockId, string commentPrefix)
    {
        var resolved = FollowSymlinkTarget(path);
        if (!File.Exists(resolved))
            return;
        var existing = File.ReadAllText(resolved);
        var (startMarker, endMarker) = BlockMarkers(blockId, commentPrefix);
        var startIdx = existing.IndexOf(startMarker, StringComparison.Ordinal);
        if (startIdx < 0)
            return;
        var endIdx = existing.IndexOf(endMarker, startIdx, StringComparison.Ordinal);
        if (endIdx < 0)
            return;
        var removeEnd = endIdx + endMarker.Length;
        while (removeEnd < existing.Length && existing[removeEnd] is '\r' or '\n')
            removeEnd++;
        var updated = string.Concat(existing.AsSpan(0, startIdx), existing.AsSpan(removeEnd));
        AtomicWriteText(resolved, updated, unixMode: null);
        RestoreIfEmptyOrRemoveWholeBackup(resolved, updated);
    }

    public bool CheckJsonSet(string file, string dottedKey, CatalogValue value)
        => CheckStructuredSet(file, "json", dottedKey, value);

    public void JsonSet(string file, string dottedKey, CatalogValue value)
        => StructuredSet(file, "json", dottedKey, value);

    public bool CheckYamlSet(string file, string dottedKey, CatalogValue value)
        => CheckStructuredSet(file, "yaml", dottedKey, value);

    public void YamlSet(string file, string dottedKey, CatalogValue value)
        => StructuredSet(file, "yaml", dottedKey, value);

    private bool CheckStructuredSet(string file, string format, string dottedKey, CatalogValue value)
    {
        var resolved = FollowSymlinkTarget(file);
        if (!File.Exists(resolved))
            return false;
        var text = File.ReadAllText(resolved);
        var parsed = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase)
            ? SoftwareCatalogParser.ParseJson(text, resolved)
            : SoftwareCatalogParser.ParseYaml(text, resolved);
        return SoftwareCatalogParser.TryGetByPath(parsed, SoftwareCatalogParser.SplitDottedKey(dottedKey), out var current)
            && SoftwareCatalogParser.ValuesEqual(current, value);
    }

    private void StructuredSet(string file, string format, string dottedKey, CatalogValue value)
    {
        var resolved = FollowSymlinkTarget(file);
        var existed = File.Exists(resolved);
        var existing = existed ? File.ReadAllText(resolved) : "";
        var (updated, changed, prior, keyExisted) = SoftwareCatalogParser.SetStructuredDottedKey(existing, format, dottedKey, value);
        RecordKeyBackup(
            resolved,
            existed,
            key: dottedKey,
            kind: format,
            priorValue: keyExisted && prior is not null ? SoftwareCatalogParser.FormatJsonScalar(prior) : null);
        if (changed)
            AtomicWriteText(resolved, updated, unixMode: null);
    }

    public bool CheckIniSet(string file, string section, string key, string value)
    {
        var resolved = FollowSymlinkTarget(file);
        if (!File.Exists(resolved))
            return false;
        var existing = ReadIniValue(File.ReadAllText(resolved), section, key);
        return string.Equals(existing, value, StringComparison.Ordinal);
    }

    public void IniSet(string file, string section, string key, string value)
    {
        var resolved = FollowSymlinkTarget(file);
        var existed = File.Exists(resolved);
        var existing = existed ? File.ReadAllText(resolved) : "";
        var prior = existed ? ReadIniValue(existing, section, key) : null;
        RecordKeyBackup(resolved, existed, key: FormatIniCompoundKey(section, key), kind: "ini", priorValue: prior);
        var (updated, changed) = WriteIniValue(existing, section, key, value);
        if (changed)
            AtomicWriteText(resolved, updated, unixMode: null);
    }

    public bool CheckLine(string file, string matchPattern, string line)
    {
        var resolved = FollowSymlinkTarget(file);
        if (!File.Exists(resolved))
            return false;
        var lines = File.ReadAllLines(resolved);
        var regex = new Regex(matchPattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        return lines.Any(item => regex.IsMatch(item) && string.Equals(item, line, StringComparison.Ordinal));
    }

    public void Line(string file, string matchPattern, string line, string? afterPattern = null)
    {
        var resolved = FollowSymlinkTarget(file);
        var existed = File.Exists(resolved);
        var existing = existed ? File.ReadAllText(resolved) : "";
        var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = existing.Length == 0 ? new List<string>() : [.. existing.Split(["\r\n", "\n"], StringSplitOptions.None)];
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var regex = new Regex(matchPattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        var matchingIndices = lines.Select((item, idx) => (item, idx)).Where(pair => regex.IsMatch(pair.item)).ToList();
        if (matchingIndices.Count > 1 && matchingIndices.Select(pair => pair.item).Distinct(StringComparer.Ordinal).Count() > 1)
            throw new InvalidOperationException($"Pattern '{matchPattern}' matched multiple distinct lines in '{resolved}'.");

        var prior = matchingIndices.Count > 0 ? matchingIndices[0].item : null;
        RecordKeyBackup(resolved, existed, key: matchPattern, kind: "line", priorValue: prior);

        if (matchingIndices.Count > 0)
        {
            foreach (var pair in matchingIndices)
                lines[pair.idx] = line;
        }
        else if (!string.IsNullOrEmpty(afterPattern))
        {
            var afterRegex = new Regex(afterPattern, RegexOptions.None, TimeSpan.FromSeconds(2));
            var afterIdx = lines.FindIndex(item => afterRegex.IsMatch(item));
            if (afterIdx >= 0)
                lines.Insert(afterIdx + 1, line);
            else
                lines.Add(line);
        }
        else
        {
            lines.Add(line);
        }

        var updated = lines.Count == 0 ? "" : string.Join(newline, lines) + newline;
        AtomicWriteText(resolved, updated, unixMode: null);
    }

    public bool CheckLink(string target, string linkPath)
    {
        var info = new FileInfo(linkPath);
        if (info.LinkTarget is { } actual)
            return string.Equals(Path.GetFullPath(actual, Path.GetDirectoryName(linkPath)!), Path.GetFullPath(target), StringComparison.Ordinal);
        return false;
    }

    public void Link(string target, string linkPath)
    {
        EnsureWholeBackup(linkPath);
        var parent = Path.GetDirectoryName(linkPath);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);
        if (File.Exists(linkPath) || Directory.Exists(linkPath))
        {
            var info = new FileInfo(linkPath);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                File.Delete(linkPath);
            else if (File.Exists(linkPath))
                File.Delete(linkPath);
        }
        File.CreateSymbolicLink(linkPath, target);
    }

    public bool IsKept(string path)
    {
        var resolved = FollowSymlinkTarget(path);
        var metaPath = Path.Combine(SlotDirectory(resolved), "meta.json");
        return File.Exists(metaPath);
    }

    public void Keep(string path)
    {
        var resolved = FollowSymlinkTarget(path);
        EnsureWholeBackup(resolved);
    }

    public void Restore(string path, string? key = null)
    {
        var resolved = key is null ? path : FollowSymlinkTarget(path);
        var slotDir = SlotDirectory(resolved);
        var metaPath = Path.Combine(slotDir, "meta.json");
        if (!File.Exists(metaPath))
        {
            var resolvedSlot = SlotDirectory(FollowSymlinkTarget(path));
            if (!File.Exists(Path.Combine(resolvedSlot, "meta.json")))
                return;
            resolved = FollowSymlinkTarget(path);
            slotDir = resolvedSlot;
            metaPath = Path.Combine(slotDir, "meta.json");
        }

        var meta = SoftwareCatalogParser.ParseJson(File.ReadAllText(metaPath), metaPath);
        if (key is null)
        {
            RestoreWhole(resolved, slotDir, meta);
            return;
        }

        RestoreKey(resolved, slotDir, metaPath, meta, key);
    }

    public string ResolvePath(string rawPath)
        => Path.GetFullPath(SoftwareShell.ExpandHome(rawPath, homeDir));

    private string FollowSymlinkTarget(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.LinkTarget is { } target)
                return Path.GetFullPath(target, Path.GetDirectoryName(path) ?? homeDir);
        }
        catch (IOException)
        {
        }
        return path;
    }

    private void EnsureWholeBackup(string path)
    {
        var slotDir = SlotDirectory(path);
        var metaPath = Path.Combine(slotDir, "meta.json");
        var origPath = Path.Combine(slotDir, "orig");
        if (File.Exists(origPath) && !File.Exists(metaPath))
            throw new IOException($"Corrupt backup slot for '{path}': orig exists without meta.json.");

        if (File.Exists(metaPath))
        {
            var existingMeta = SoftwareCatalogParser.ParseJson(File.ReadAllText(metaPath), metaPath);
            if (existingMeta.Entries.TryGetValue("whole", out var wholeVal) && wholeVal.AsBool() == true)
                return;
            Dictionary<string, CatalogValue> updated = new(existingMeta.Entries, StringComparer.Ordinal)
            {
                ["whole"] = new CatalogBoolValue(true),
            };
            WriteMetaAndOrigIfNeeded(path, slotDir, metaPath, origPath, new CatalogMapValue(updated));
            return;
        }

        var info = new FileInfo(path);
        var linkTarget = info.Attributes.HasFlag(FileAttributes.ReparsePoint) ? info.LinkTarget : null;
        var existed = info.Exists || linkTarget is not null;
        Dictionary<string, CatalogValue> metaEntries = new(StringComparer.Ordinal)
        {
            ["path"] = new CatalogStringValue(path),
            ["existed"] = new CatalogBoolValue(existed),
            ["whole"] = new CatalogBoolValue(true),
        };
        if (linkTarget is not null)
            metaEntries["link"] = new CatalogStringValue(linkTarget);
        if (existed && !OperatingSystem.IsWindows())
            metaEntries["mode"] = new CatalogIntValue((long)File.GetUnixFileMode(path));

        WriteMetaAndOrigIfNeeded(path, slotDir, metaPath, origPath, new CatalogMapValue(metaEntries));
    }

    private void WriteMetaAndOrigIfNeeded(string path, string slotDir, string metaPath, string origPath, CatalogMapValue meta)
    {
        Directory.CreateDirectory(slotDir);
        if (File.Exists(path) && !File.Exists(origPath))
        {
            var info = new FileInfo(path);
            if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                File.Copy(path, origPath, overwrite: false);
        }
        AtomicWriteText(metaPath, SoftwareCatalogParser.SerializeJson(meta), OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void RecordKeyBackup(string path, bool fileExisted, string key, string kind, string? priorValue)
    {
        var slotDir = SlotDirectory(path);
        var metaPath = Path.Combine(slotDir, "meta.json");
        Directory.CreateDirectory(slotDir);

        Dictionary<string, CatalogValue> root;
        Dictionary<string, CatalogValue> keys;
        if (File.Exists(metaPath))
        {
            var existing = SoftwareCatalogParser.ParseJson(File.ReadAllText(metaPath), metaPath);
            root = new(existing.Entries, StringComparer.Ordinal);
            keys = existing.Entries.TryGetValue("keys", out var kv) && kv is CatalogMapValue kt
                ? new(kt.Entries, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        else
        {
            root = new(StringComparer.Ordinal)
            {
                ["path"] = new CatalogStringValue(path),
                ["existed"] = new CatalogBoolValue(fileExisted),
                ["whole"] = new CatalogBoolValue(false),
            };
            keys = new(StringComparer.Ordinal);
        }

        if (keys.ContainsKey(key))
            return;

        Dictionary<string, CatalogValue> record = new(StringComparer.Ordinal)
        {
            ["kind"] = new CatalogStringValue(kind),
        };
        if (priorValue is not null)
            record["prior"] = new CatalogStringValue(priorValue);

        keys[key] = new CatalogMapValue(record);
        root["keys"] = new CatalogMapValue(keys);
        AtomicWriteText(metaPath, SoftwareCatalogParser.SerializeJson(new CatalogMapValue(root)), OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void RestoreWhole(string path, string slotDir, CatalogMapValue meta)
    {
        var existed = meta.Entries.TryGetValue("existed", out var exVal) && exVal.AsBool() == true;
        var link = meta.Entries.TryGetValue("link", out var linkVal) ? linkVal.AsString() : null;
        var origPath = Path.Combine(slotDir, "orig");

        if (!existed)
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        else if (link is not null)
        {
            if (File.Exists(path))
                File.Delete(path);
            File.CreateSymbolicLink(path, link);
        }
        else if (File.Exists(origPath))
        {
            UnixFileMode? mode = !OperatingSystem.IsWindows() && meta.Entries.TryGetValue("mode", out var mVal) && mVal.AsInt() is { } rawMode
                ? (UnixFileMode)rawMode
                : null;
            AtomicWriteBytes(path, File.ReadAllBytes(origPath), mode);
        }

        if (Directory.Exists(slotDir))
            Directory.Delete(slotDir, recursive: true);
    }

    private void RestoreKey(string path, string slotDir, string metaPath, CatalogMapValue meta, string key)
    {
        if (!meta.Entries.TryGetValue("keys", out var kv) || kv is not CatalogMapValue keysTable ||
            !keysTable.Entries.TryGetValue(key, out var recVal) || recVal is not CatalogMapValue rec)
        {
            return;
        }

        var kind = rec.Entries.TryGetValue("kind", out var kVal) ? kVal.AsString() : null;
        var prior = rec.Entries.TryGetValue("prior", out var pVal) ? pVal.AsString() : null;
        var fileExisted = meta.Entries.TryGetValue("existed", out var exVal) && exVal.AsBool() == true;

        if (File.Exists(path))
        {
            var content = File.ReadAllText(path);
            var updated = kind switch
            {
                "json" or "yaml" => SoftwareCatalogParser.RestoreStructuredDottedKey(content, kind, key, prior is not null, prior is null ? null : SoftwareCatalogParser.ParseScalarOrRaw(prior)).NewContent,
                "ini" => RestoreIniKey(content, key, prior),
                "line" => RestoreLineKey(content, key, prior),
                _ => content,
            };

            if (!fileExisted && string.IsNullOrWhiteSpace(updated))
                File.Delete(path);
            else if (!string.Equals(content, updated, StringComparison.Ordinal))
                AtomicWriteText(path, updated, unixMode: null);
        }

        Dictionary<string, CatalogValue> mutableKeys = new(keysTable.Entries, StringComparer.Ordinal);
        mutableKeys.Remove(key);
        var whole = meta.Entries.TryGetValue("whole", out var wVal) && wVal.AsBool() == true;
        if (mutableKeys.Count == 0 && !whole)
        {
            Directory.Delete(slotDir, recursive: true);
            return;
        }

        Dictionary<string, CatalogValue> updatedRoot = new(meta.Entries, StringComparer.Ordinal)
        {
            ["keys"] = new CatalogMapValue(mutableKeys),
        };
        AtomicWriteText(metaPath, SoftwareCatalogParser.SerializeJson(new CatalogMapValue(updatedRoot)), OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void RestoreIfEmptyOrRemoveWholeBackup(string resolved, string updated)
    {
        var slotDir = SlotDirectory(resolved);
        var metaPath = Path.Combine(slotDir, "meta.json");
        if (!File.Exists(metaPath))
            return;
        var meta = SoftwareCatalogParser.ParseJson(File.ReadAllText(metaPath), metaPath);
        var existed = meta.Entries.TryGetValue("existed", out var exVal) && exVal.AsBool() == true;
        if (!existed && string.IsNullOrWhiteSpace(updated))
            File.Delete(resolved);
        if (Directory.Exists(slotDir))
            Directory.Delete(slotDir, recursive: true);
    }

    private string SlotDirectory(string path)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32];
        return Path.Combine(BackupsRoot, $"h-{hash}");
    }

    private static (string Start, string End) BlockMarkers(string blockId, string commentPrefix)
        => ($"{commentPrefix} >>> {blockId} >>>", $"{commentPrefix} <<< {blockId} <<<");

    private static string BuildBlock(string startMarker, string content, string endMarker)
    {
        var body = content.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');
        return $"{startMarker}\n{body}\n{endMarker}\n";
    }

    private static string ReplaceOrAppendBlock(string existing, string startMarker, string endMarker, string blockText)
    {
        var normalizedBlock = blockText.Replace("\n", existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n", StringComparison.Ordinal);
        var startIdx = existing.IndexOf(startMarker, StringComparison.Ordinal);
        if (startIdx >= 0)
        {
            var endIdx = existing.IndexOf(endMarker, startIdx, StringComparison.Ordinal);
            if (endIdx >= 0)
            {
                var afterEnd = endIdx + endMarker.Length;
                while (afterEnd < existing.Length && existing[afterEnd] is '\r' or '\n')
                    afterEnd++;
                return string.Concat(existing.AsSpan(0, startIdx), normalizedBlock, existing.AsSpan(afterEnd));
            }
        }
        var nl = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (existing.Length == 0)
            return normalizedBlock;
        return existing.EndsWith('\n') ? existing + normalizedBlock : existing + nl + normalizedBlock;
    }

    private static string FormatIniCompoundKey(string section, string key)
        => string.IsNullOrEmpty(section) ? key : $"{section}.{key}";

    private static (string Section, string Key) SplitIniCompoundKey(string compound)
    {
        var dot = compound.IndexOf('.');
        return dot >= 0 ? (compound[..dot], compound[(dot + 1)..]) : ("", compound);
    }

    private static string? ReadIniValue(string content, string section, string key)
    {
        var currentSection = "";
        foreach (var rawLine in content.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
                continue;
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                currentSection = trimmed[1..^1].Trim();
                continue;
            }
            if (!string.Equals(currentSection, section, StringComparison.Ordinal))
                continue;
            var eq = trimmed.IndexOf('=');
            if (eq > 0 && string.Equals(trimmed[..eq].Trim(), key, StringComparison.Ordinal))
                return trimmed[(eq + 1)..].Trim();
        }
        return null;
    }

    private static (string Content, bool Changed) WriteIniValue(string content, string section, string key, string value)
    {
        var nl = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        List<string> lines = content.Length == 0 ? [] : [.. content.Split(["\r\n", "\n"], StringSplitOptions.None)];
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var currentSection = "";
        var sectionHeaderIdx = string.IsNullOrEmpty(section) ? 0 : -1;
        var sectionInsertIdx = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (string.Equals(currentSection, section, StringComparison.Ordinal) && sectionInsertIdx < 0)
                    sectionInsertIdx = i;
                currentSection = trimmed[1..^1].Trim();
                if (string.Equals(currentSection, section, StringComparison.Ordinal))
                    sectionHeaderIdx = i;
                continue;
            }
            if (!string.Equals(currentSection, section, StringComparison.Ordinal) || trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
                continue;
            var eq = trimmed.IndexOf('=');
            if (eq > 0 && string.Equals(trimmed[..eq].Trim(), key, StringComparison.Ordinal))
            {
                var desiredLine = $"{key} = {value}";
                if (string.Equals(lines[i], desiredLine, StringComparison.Ordinal))
                    return (content, false);
                lines[i] = desiredLine;
                return (string.Join(nl, lines) + nl, true);
            }
        }

        var entryLine = $"{key} = {value}";
        if (string.IsNullOrEmpty(section))
        {
            var topEnd = lines.FindIndex(l => l.TrimStart().StartsWith('['));
            if (topEnd < 0)
                lines.Add(entryLine);
            else
                lines.Insert(topEnd, entryLine);
        }
        else if (sectionHeaderIdx >= 0)
        {
            var insertAt = sectionInsertIdx >= 0 ? sectionInsertIdx : lines.Count;
            lines.Insert(insertAt, entryLine);
        }
        else
        {
            if (lines.Count > 0)
                lines.Add("");
            lines.Add($"[{section}]");
            lines.Add(entryLine);
        }
        return (string.Join(nl, lines) + nl, true);
    }

    private static string RestoreIniKey(string content, string compoundKey, string? prior)
    {
        var (section, key) = SplitIniCompoundKey(compoundKey);
        if (prior is not null)
            return WriteIniValue(content, section, key, prior).Content;

        var nl = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        List<string> lines = [.. content.Split(["\r\n", "\n"], StringSplitOptions.None)];
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);

        var currentSection = "";
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            // Scan forward instead for section state
        }
        List<string> kept = [];
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                currentSection = trimmed[1..^1].Trim();
                kept.Add(line);
                continue;
            }
            var eq = trimmed.IndexOf('=');
            if (string.Equals(currentSection, section, StringComparison.Ordinal) &&
                eq > 0 &&
                string.Equals(trimmed[..eq].Trim(), key, StringComparison.Ordinal))
            {
                continue;
            }
            kept.Add(line);
        }
        return kept.Count == 0 ? "" : string.Join(nl, kept) + nl;
    }

    private static string RestoreLineKey(string content, string matchPattern, string? prior)
    {
        var nl = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        List<string> lines = [.. content.Split(["\r\n", "\n"], StringSplitOptions.None)];
        if (lines.Count > 0 && lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        var regex = new Regex(matchPattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        if (prior is not null)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                if (regex.IsMatch(lines[i]))
                    lines[i] = prior;
            }
        }
        else
        {
            lines.RemoveAll(item => regex.IsMatch(item));
        }
        return lines.Count == 0 ? "" : string.Join(nl, lines) + nl;
    }

    private static UnixFileMode? ParseUnixMode(string? mode)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(mode))
            return null;
        return Convert.ToInt32(mode.Trim(), 8) is var octal
            ? (UnixFileMode)octal
            : null;
    }

    public static void AtomicWriteText(string path, string content, UnixFileMode? unixMode = null)
        => AtomicWriteBytes(path, Encoding.UTF8.GetBytes(content), unixMode);

    public static void AtomicWriteBytes(string path, byte[] bytes, UnixFileMode? unixMode = null)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(parent))
            Directory.CreateDirectory(parent);
        var fileName = Path.GetFileName(path);
        var tempPath = Path.Combine(parent ?? ".", $".{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (!OperatingSystem.IsWindows() && unixMode is { } mode)
                File.SetUnixFileMode(tempPath, mode);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
            throw;
        }
    }
}
