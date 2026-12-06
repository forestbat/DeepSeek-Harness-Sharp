using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using Dsh.Federation.Core;

namespace Dsh.Federation;

public sealed record AtProtoRepoCommit(
    string Did,
    int Version,
    string DataRootCid,
    string Rev,
    string? PrevCommitCid,
    HybridSignatureDto Signature);

public sealed record AtProtoRepoEntry(
    string Collection,
    string Rkey,
    string RecordCid,
    byte[] CborBytes)
{
    public string Path => $"{Collection}/{Rkey}";
}

/** Signed DAG-CBOR + Merkle Search Tree (MST) repository commit store using System.Formats.Cbor and HybridPqCrypto commit signatures. */
public sealed class AtProtoRepoStore(string did, HybridSigningKeyPair signingKey, TimeProvider? clock = null)
{
    private const byte CidVersion1 = 0x01;
    private const byte DagCborMulticodec = 0x71;
    private const byte Sha256MultihashCode = 0x12;
    private const byte Sha256DigestLength = 0x20;
    private const int CidBinaryLength = 36;
    private const int RepoVersion = 3;
    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, AtProtoRepoEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _blocks = new(StringComparer.Ordinal);
    private AtProtoRepoCommit? _head;
    private string? _headCid;

    public string Did => did;

    public AtProtoRepoCommit? Head
    {
        get
        {
            lock (_gate)
                return _head;
        }
    }

    public (AtProtoRepoEntry Entry, AtProtoRepoCommit Commit, string CommitCid) PutRecord(
        string collection,
        string rkey,
        byte[] recordCborBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        ArgumentException.ThrowIfNullOrWhiteSpace(rkey);
        ArgumentNullException.ThrowIfNull(recordCborBytes);

        var path = $"{collection}/{rkey}";
        var recordCid = ComputeDagCborCid(recordCborBytes);
        var entry = new AtProtoRepoEntry(collection, rkey, recordCid, [.. recordCborBytes]);

        lock (_gate)
        {
            _entries[path] = entry;
            _blocks[recordCid] = entry.CborBytes;

            var rootCid = RebuildMstLocked();
            var rev = GenerateTid(_clock.GetUtcNow().ToUnixTimeMilliseconds());
            var unsignedCommitBytes = EncodeUnsignedCommit(did, RepoVersion, rootCid, rev, _headCid);
            var sig = HybridPqCrypto.Sign(signingKey, unsignedCommitBytes);
            var commit = new AtProtoRepoCommit(did, RepoVersion, rootCid, rev, _headCid, HybridSignatureDto.FromSignature(sig));
            var signedCommitBytes = EncodeSignedCommit(commit);
            var commitCid = ComputeDagCborCid(signedCommitBytes);

            _blocks[commitCid] = signedCommitBytes;
            _head = commit;
            _headCid = commitCid;
            return (entry, commit, commitCid);
        }
    }

    public AtProtoRepoEntry? GetRecord(string collection, string rkey)
    {
        lock (_gate)
            return _entries.GetValueOrDefault($"{collection}/{rkey}");
    }

    public IReadOnlyList<AtProtoRepoEntry> ListRecords(string collection)
    {
        var prefix = $"{collection}/";
        lock (_gate)
            return [.. _entries.Values.Where(e => e.Path.StartsWith(prefix, StringComparison.Ordinal))];
    }

    public byte[]? GetBlock(string cid)
    {
        lock (_gate)
            return _blocks.TryGetValue(cid, out var bytes) ? [.. bytes] : null;
    }

    public bool VerifyCommit(AtProtoRepoCommit commit, HybridSigningPublicKey publicKey)
    {
        if (commit is null || publicKey is null)
            return false;
        var unsigned = EncodeUnsignedCommit(commit.Did, commit.Version, commit.DataRootCid, commit.Rev, commit.PrevCommitCid);
        try
        {
            if (!HybridPqCrypto.Verify(publicKey, unsigned, commit.Signature.ToSignature()))
                return false;
        }
        catch (FormatException)
        {
            return false;
        }

        lock (_gate)
            return VerifyMstNodeLocked(commit.DataRootCid, new HashSet<string>(StringComparer.Ordinal));
    }

    public static byte[] EncodeJsonStringMapAsDagCbor(IReadOnlyDictionary<string, string> fields)
    {
        var writer = new CborWriter(CborConformanceMode.Canonical);
        writer.WriteStartMap(fields.Count);
        var sorted = fields
            .Select(pair => (Key: pair.Key, Utf8: Encoding.UTF8.GetBytes(pair.Key), Value: pair.Value))
            .OrderBy(item => item.Utf8.Length)
            .ThenBy(item => item, DagCborKeyComparer.Instance);
        foreach (var item in sorted)
        {
            writer.WriteTextString(item.Key);
            writer.WriteTextString(item.Value);
        }
        writer.WriteEndMap();
        return writer.Encode();
    }

    public static IReadOnlyDictionary<string, string> DecodeStringMapFromDagCbor(ReadOnlyMemory<byte> cborBytes)
    {
        var reader = new CborReader(cborBytes, CborConformanceMode.Canonical);
        var count = reader.ReadStartMap() ?? throw new InvalidDataException("Indefinite DAG-CBOR map is invalid.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var key = reader.ReadTextString();
            var value = reader.ReadTextString();
            result[key] = value;
        }
        reader.ReadEndMap();
        return result;
    }

    public static int ComputeMstKeyHeight(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var leadingZeros = 0;
        foreach (var b in hash)
        {
            if (b == 0)
            {
                leadingZeros += 8;
                continue;
            }
            for (var bit = 7; bit >= 0; bit--)
            {
                if (((b >> bit) & 1) == 0)
                    leadingZeros++;
                else
                    return leadingZeros / 2;
            }
        }
        return leadingZeros / 2;
    }

    private string RebuildMstLocked()
    {
        var items = _entries.Values.ToList();
        return BuildMstNodeLocked(items, depth: -1);
    }

    private string BuildMstNodeLocked(List<AtProtoRepoEntry> items, int depth)
    {
        if (items.Count == 0)
        {
            var emptyNode = EncodeMstNode(null, []);
            var emptyCid = ComputeDagCborCid(emptyNode);
            _blocks[emptyCid] = emptyNode;
            return emptyCid;
        }

        var targetDepth = depth >= 0 ? depth : items.Max(item => ComputeMstKeyHeight(item.Path));
        var nodeItems = items.Where(item => ComputeMstKeyHeight(item.Path) == targetDepth).ToList();
        if (nodeItems.Count == 0 && targetDepth > 0)
        {
            var childCid = BuildMstNodeLocked(items, targetDepth - 1);
            var bridgeBytes = EncodeMstNode(childCid, []);
            var bridgeCid = ComputeDagCborCid(bridgeBytes);
            _blocks[bridgeCid] = bridgeBytes;
            return bridgeCid;
        }

        var firstSplit = items.TakeWhile(item => ComputeMstKeyHeight(item.Path) < targetDepth).ToList();
        var leftCid = firstSplit.Count > 0 ? BuildMstNodeLocked(firstSplit, targetDepth - 1) : null;

        var entries = new List<(int PrefixLen, byte[] Suffix, string ValueCid, string? RightCid)>();
        var prevKeyBytes = Array.Empty<byte>();
        for (var i = 0; i < items.Count; i++)
        {
            var current = items[i];
            if (ComputeMstKeyHeight(current.Path) != targetDepth)
                continue;

            var rightSlice = new List<AtProtoRepoEntry>();
            for (var j = i + 1; j < items.Count && ComputeMstKeyHeight(items[j].Path) < targetDepth; j++)
                rightSlice.Add(items[j]);
            var rightCid = rightSlice.Count > 0 ? BuildMstNodeLocked(rightSlice, targetDepth - 1) : null;

            var currentBytes = Encoding.UTF8.GetBytes(current.Path);
            var prefixLen = SharedPrefixLength(prevKeyBytes, currentBytes);
            var suffix = currentBytes[prefixLen..];
            entries.Add((prefixLen, suffix, current.RecordCid, rightCid));
            prevKeyBytes = currentBytes;
        }

        var nodeBytes = EncodeMstNode(leftCid, entries);
        var nodeCid = ComputeDagCborCid(nodeBytes);
        _blocks[nodeCid] = nodeBytes;
        return nodeCid;
    }

    private bool VerifyMstNodeLocked(string nodeCid, HashSet<string> visited)
    {
        if (!visited.Add(nodeCid))
            return false;
        if (!_blocks.TryGetValue(nodeCid, out var nodeBytes))
            return false;
        if (!string.Equals(ComputeDagCborCid(nodeBytes), nodeCid, StringComparison.Ordinal))
            return false;

        try
        {
            var reader = new CborReader(nodeBytes, CborConformanceMode.Canonical);
            var mapCount = reader.ReadStartMap();
            if (mapCount != 2)
                return false;

            string? leftCid = null;
            var childCids = new List<string>();
            var valueCids = new List<string>();

            for (var m = 0; m < 2; m++)
            {
                var field = reader.ReadTextString();
                if (field == "e")
                {
                    var entryCount = reader.ReadStartArray();
                    if (entryCount is null)
                        return false;
                    for (var e = 0; e < entryCount.Value; e++)
                    {
                        if (reader.ReadStartMap() != 4)
                            return false;
                        for (var f = 0; f < 4; f++)
                        {
                            var entryKey = reader.ReadTextString();
                            switch (entryKey)
                            {
                                case "k":
                                    _ = reader.ReadByteString();
                                    break;
                                case "p":
                                    if (reader.ReadInt32() < 0)
                                        return false;
                                    break;
                                case "t":
                                    if (reader.PeekState() == CborReaderState.Null)
                                        reader.ReadNull();
                                    else
                                        childCids.Add(ReadCidLink(reader));
                                    break;
                                case "v":
                                    valueCids.Add(ReadCidLink(reader));
                                    break;
                                default:
                                    return false;
                            }
                        }
                        reader.ReadEndMap();
                    }
                    reader.ReadEndArray();
                }
                else if (field == "l")
                {
                    if (reader.PeekState() == CborReaderState.Null)
                        reader.ReadNull();
                    else
                        leftCid = ReadCidLink(reader);
                }
                else
                {
                    return false;
                }
            }
            reader.ReadEndMap();

            foreach (var valueCid in valueCids)
            {
                if (!_blocks.TryGetValue(valueCid, out var valueBytes)
                    || !string.Equals(ComputeDagCborCid(valueBytes), valueCid, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            if (leftCid is not null && !VerifyMstNodeLocked(leftCid, visited))
                return false;
            foreach (var childCid in childCids)
            {
                if (!VerifyMstNodeLocked(childCid, visited))
                    return false;
            }
            return true;
        }
        catch (Exception error) when (error is CborContentException or FormatException or InvalidDataException)
        {
            return false;
        }
    }

    private static byte[] EncodeMstNode(
        string? leftCid,
        IReadOnlyList<(int PrefixLen, byte[] Suffix, string ValueCid, string? RightCid)> entries)
    {
        var writer = new CborWriter(CborConformanceMode.Canonical);
        writer.WriteStartMap(2);
        writer.WriteTextString("e");
        writer.WriteStartArray(entries.Count);
        foreach (var (prefixLen, suffix, valueCid, rightCid) in entries)
        {
            writer.WriteStartMap(4);
            writer.WriteTextString("k");
            writer.WriteByteString(suffix);
            writer.WriteTextString("p");
            writer.WriteInt32(prefixLen);
            writer.WriteTextString("t");
            if (rightCid is null)
                writer.WriteNull();
            else
                WriteCidLink(writer, rightCid);
            writer.WriteTextString("v");
            WriteCidLink(writer, valueCid);
            writer.WriteEndMap();
        }
        writer.WriteEndArray();
        writer.WriteTextString("l");
        if (leftCid is null)
            writer.WriteNull();
        else
            WriteCidLink(writer, leftCid);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static byte[] EncodeUnsignedCommit(string did, int version, string dataRootCid, string rev, string? prevCid)
    {
        var writer = new CborWriter(CborConformanceMode.Canonical);
        writer.WriteStartMap(prevCid is null ? 4 : 5);
        writer.WriteTextString("did");
        writer.WriteTextString(did);
        writer.WriteTextString("rev");
        writer.WriteTextString(rev);
        writer.WriteTextString("data");
        WriteCidLink(writer, dataRootCid);
        if (prevCid is not null)
        {
            writer.WriteTextString("prev");
            WriteCidLink(writer, prevCid);
        }
        writer.WriteTextString("version");
        writer.WriteInt32(version);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static byte[] EncodeSignedCommit(AtProtoRepoCommit commit)
    {
        var edSig = commit.Signature.Ed25519SignatureBase64.Length > 0
            ? Convert.FromBase64String(commit.Signature.Ed25519SignatureBase64)
            : [];
        var dsaSig = commit.Signature.MlDsaSignatureBase64.Length > 0
            ? Convert.FromBase64String(commit.Signature.MlDsaSignatureBase64)
            : [];
        var combinedSig = new byte[edSig.Length + dsaSig.Length];
        edSig.CopyTo(combinedSig, 0);
        dsaSig.CopyTo(combinedSig, edSig.Length);

        var writer = new CborWriter(CborConformanceMode.Canonical);
        writer.WriteStartMap(commit.PrevCommitCid is null ? 5 : 6);
        writer.WriteTextString("did");
        writer.WriteTextString(commit.Did);
        writer.WriteTextString("rev");
        writer.WriteTextString(commit.Rev);
        writer.WriteTextString("sig");
        writer.WriteByteString(combinedSig);
        writer.WriteTextString("data");
        WriteCidLink(writer, commit.DataRootCid);
        if (commit.PrevCommitCid is not null)
        {
            writer.WriteTextString("prev");
            WriteCidLink(writer, commit.PrevCommitCid);
        }
        writer.WriteTextString("version");
        writer.WriteInt32(commit.Version);
        writer.WriteEndMap();
        return writer.Encode();
    }

    private static void WriteCidLink(CborWriter writer, string cid)
    {
        var raw = DecodeCidBytes(cid);
        var tagged = new byte[raw.Length + 1];
        tagged[0] = 0x00;
        raw.CopyTo(tagged, 1);
        writer.WriteTag((CborTag)42);
        writer.WriteByteString(tagged);
    }

    private static string ReadCidLink(CborReader reader)
    {
        var tag = reader.ReadTag();
        if (tag != (CborTag)42)
            throw new FormatException($"Expected DAG-CBOR CID link tag 42, got {tag}.");
        var bytes = reader.ReadByteString();
        if (bytes.Length != CidBinaryLength + 1 || bytes[0] != 0x00)
            throw new FormatException("Invalid DAG-CBOR CID link payload.");
        var cidBytes = bytes.AsSpan(1);
        ValidateBinaryCidHeader(cidBytes);
        return $"b{EncodeBase32Lower(cidBytes)}";
    }

    public static string ComputeDagCborCid(ReadOnlySpan<byte> cborBytes)
    {
        var digest = SHA256.HashData(cborBytes);
        var raw = new byte[4 + digest.Length];
        raw[0] = CidVersion1;
        raw[1] = DagCborMulticodec;
        raw[2] = Sha256MultihashCode;
        raw[3] = Sha256DigestLength;
        digest.CopyTo(raw, 4);
        return $"b{EncodeBase32Lower(raw)}";
    }

    private static byte[] DecodeCidBytes(string cid)
    {
        if (string.IsNullOrEmpty(cid) || cid[0] != 'b')
            throw new FormatException($"Unsupported CID encoding '{cid}'.");
        var raw = DecodeBase32Lower(cid[1..]);
        ValidateBinaryCidHeader(raw);
        return raw;
    }

    private static void ValidateBinaryCidHeader(ReadOnlySpan<byte> raw)
    {
        if (raw.Length != CidBinaryLength
            || raw[0] != CidVersion1
            || raw[1] != DagCborMulticodec
            || raw[2] != Sha256MultihashCode
            || raw[3] != Sha256DigestLength)
        {
            throw new FormatException("Unsupported CIDv1 header; expected dag-cbor sha2-256.");
        }
    }

    private static int SharedPrefixLength(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var limit = Math.Min(a.Length, b.Length);
        var index = 0;
        while (index < limit && a[index] == b[index])
            index++;
        return index;
    }

    private static string GenerateTid(long timestampMs)
    {
        var micro = (ulong)Math.Max(0, timestampMs) * 1000UL;
        const string chars = "234567abcdefghijklmnopqrstuvwxyz";
        var buf = new char[13];
        var val = (micro << 10) | (uint)RandomNumberGenerator.GetInt32(0, 1024);
        for (var i = 12; i >= 0; i--)
        {
            buf[i] = chars[(int)(val & 31)];
            val >>= 5;
        }
        return new string(buf);
    }

    private static string EncodeBase32Lower(ReadOnlySpan<byte> bytes)
    {
        var builder = new StringBuilder((bytes.Length * 8 + 4) / 5);
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var b in bytes)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                builder.Append(Base32Alphabet[(buffer >> bitsLeft) & 31]);
            }
        }
        if (bitsLeft > 0)
            builder.Append(Base32Alphabet[(buffer << (5 - bitsLeft)) & 31]);
        return builder.ToString();
    }

    private static byte[] DecodeBase32Lower(string encoded)
    {
        if (string.IsNullOrEmpty(encoded))
            throw new FormatException("Empty base32 CID.");
        var output = new List<byte>((encoded.Length * 5) / 8);
        var buffer = 0;
        var bitsLeft = 0;
        foreach (var c in encoded)
        {
            var idx = Base32Alphabet.IndexOf(c);
            if (idx < 0)
                throw new FormatException("Invalid base32 character in CID.");
            buffer = (buffer << 5) | idx;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                output.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }
        if (bitsLeft >= 5 || (bitsLeft > 0 && (buffer & ((1 << bitsLeft) - 1)) != 0))
            throw new FormatException("Invalid base32 trailing padding in CID.");
        return [.. output];
    }

    private sealed class DagCborKeyComparer : IComparer<(string Key, byte[] Utf8, string Value)>
    {
        public static readonly DagCborKeyComparer Instance = new();

        public int Compare((string Key, byte[] Utf8, string Value) x, (string Key, byte[] Utf8, string Value) y)
            => x.Utf8.AsSpan().SequenceCompareTo(y.Utf8.AsSpan());
    }
}
