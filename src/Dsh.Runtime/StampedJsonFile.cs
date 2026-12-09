using System.Text.Json.Serialization.Metadata;

namespace Dsh.Runtime;

/** Manages stamp-verified atomic JSON persistence and cross-process locking for a single state file. */
public sealed class StampedJsonFile<T>
{
    private readonly string? _path;
    private readonly JsonTypeInfo<T> _typeInfo;
    private readonly Func<T> _createEmpty;
    private FileStatStamp _lastStamp = FileStatStamp.Missing;

    public StampedJsonFile(string? path, JsonTypeInfo<T> typeInfo, Func<T> createEmpty)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        ArgumentNullException.ThrowIfNull(createEmpty);
        _path = path;
        _typeInfo = typeInfo;
        _createEmpty = createEmpty;
    }

    public bool IsBacked => _path is not null;

    public string? Path => _path;

    public FileStatStamp LastStamp => _lastStamp;

    public void MarkMissing() => _lastStamp = FileStatStamp.Missing;

    public FileStatStamp ReadDiskStamp() => OwnerOnlyAtomicFile.ReadStatStamp(_path);

    public bool MatchesDiskStamp() => _lastStamp == OwnerOnlyAtomicFile.ReadStatStamp(_path);

    public FileStream? AcquireLock(bool createDirectory = true)
        => _path is null ? null : OwnerOnlyAtomicFile.AcquireLock(_path, createDirectory);

    public (bool Changed, T Value) Refresh()
    {
        if (_path is null)
            return (false, _createEmpty());
        var current = OwnerOnlyAtomicFile.ReadStatStamp(_path);
        if (_lastStamp == current)
            return (false, default!);
        if (!current.Exists)
        {
            _lastStamp = FileStatStamp.Missing;
            return (true, _createEmpty());
        }
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(_path, createDirectory: false);
        if (fileLock is null)
        {
            _lastStamp = FileStatStamp.Missing;
            return (true, _createEmpty());
        }
        return (true, ReloadFromDisk());
    }

    public T ReloadFromDisk()
    {
        if (_path is null)
            return _createEmpty();
        var (loaded, stamp) = OwnerOnlyAtomicFile.ReadJsonWithVerifiedStamp(_path, _typeInfo);
        _lastStamp = stamp;
        return loaded ?? _createEmpty();
    }

    public void Write(T value)
    {
        if (_path is null)
            return;
        OwnerOnlyAtomicFile.WriteJson(_path, value, _typeInfo);
        _lastStamp = OwnerOnlyAtomicFile.ReadStatStamp(_path);
    }

    public void Delete()
    {
        if (_path is null)
            return;
        OwnerOnlyAtomicFile.TryDelete(_path);
        _lastStamp = FileStatStamp.Missing;
    }
}
