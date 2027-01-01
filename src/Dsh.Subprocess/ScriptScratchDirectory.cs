namespace Dsh.Subprocess;

/// <summary>Per-call private working directory for script launches that do not declare a workspace directory.</summary>
public sealed class ScriptScratchDirectory : IDisposable
{
    private ScriptScratchDirectory(string path) => Path = path;

    public string Path { get; }

    public static ScriptScratchDirectory Create()
    {
        // Keep the path short: frontends embed the script path under their own temp cache before restoring.
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dsh-{Guid.NewGuid().ToString("N")[..16]}");
        Transport.OwnerOnlyFiles.EnsureDirectory(path);
        return new ScriptScratchDirectory(path);
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
            Directory.Delete(Path, recursive: true);
    }
}
