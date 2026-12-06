using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Dsh.Federation.Core;

namespace Dsh.Org.Mesh;

public sealed record OrgReputationStats(int TotalReceipts, int PassedReceipts)
{
    public double PassRate => TotalReceipts == 0 ? 0.5 : (double)PassedReceipts / TotalReceipts;
}

/** Enforces strict Worker/Verifier separation (never allowing self-signing) and issues hybrid PQ (Ed25519 + ML-DSA-65) signed verification receipts. */
public sealed class VerificationMeshService(TimeProvider? clock = null)
{
    private const int Sha256HexLength = 64;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly List<VerificationReceipt> _receipts = [];

    public VerificationReceipt IssueReceipt(
        string taskId,
        ReadOnlySpan<byte> deliverablePayload,
        string workerPrincipalId,
        string verifierPrincipalId,
        HybridSigningKeyPair verifierSigningKey,
        bool passed,
        string summary,
        string? workerOrgSlug = null,
        string? verifierOrgSlug = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerPrincipalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(verifierPrincipalId);
        ArgumentNullException.ThrowIfNull(verifierSigningKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);

        if (ViolatesSeparationOfDuties(workerPrincipalId, verifierPrincipalId, workerOrgSlug, verifierOrgSlug))
            throw new InvalidOperationException("Worker/Verifier separation violation: worker and verifier must be distinct principals and organizations.");

        var receiptId = $"rcpt-{Guid.NewGuid():N}";
        var digestHex = Convert.ToHexStringLower(SHA256.HashData(deliverablePayload));
        var issuedAt = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var canonical = CanonicalReceiptBytes(receiptId, taskId, digestHex, workerPrincipalId, verifierPrincipalId, workerOrgSlug, verifierOrgSlug, passed, summary, issuedAt);
        var signature = HybridPqCrypto.Sign(verifierSigningKey, canonical);

        var receipt = new VerificationReceipt(
            receiptId,
            taskId,
            digestHex,
            workerPrincipalId,
            verifierPrincipalId,
            workerOrgSlug,
            verifierOrgSlug,
            passed,
            summary,
            issuedAt,
            HybridSignatureDto.FromSignature(signature));

        lock (_gate)
            _receipts.Add(receipt);
        return receipt;
    }

    public static bool VerifyReceipt(
        VerificationReceipt receipt,
        HybridSigningPublicKey verifierPublicKey,
        ReadOnlySpan<byte> deliverablePayload = default)
    {
        if (receipt is null
            || verifierPublicKey is null
            || string.IsNullOrWhiteSpace(receipt.SubjectDigestSha256)
            || receipt.SubjectDigestSha256.Length != Sha256HexLength)
        {
            return false;
        }
        if (ViolatesSeparationOfDuties(receipt.WorkerPrincipalId, receipt.VerifierPrincipalId, receipt.WorkerOrgSlug, receipt.VerifierOrgSlug))
            return false;
        if (!deliverablePayload.IsEmpty)
        {
            var actualDigest = Convert.ToHexStringLower(SHA256.HashData(deliverablePayload));
            if (!string.Equals(actualDigest, receipt.SubjectDigestSha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        var canonical = CanonicalReceiptBytes(
            receipt.ReceiptId,
            receipt.TaskId,
            receipt.SubjectDigestSha256,
            receipt.WorkerPrincipalId,
            receipt.VerifierPrincipalId,
            receipt.WorkerOrgSlug,
            receipt.VerifierOrgSlug,
            receipt.Passed,
            receipt.Summary,
            receipt.IssuedAt);
        try
        {
            return HybridPqCrypto.Verify(verifierPublicKey, canonical, receipt.Signature.ToSignature());
        }
        catch (Exception error) when (error is FormatException or ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    public OrgReputationStats GetOrgReputation(string orgSlug)
    {
        if (string.IsNullOrWhiteSpace(orgSlug))
            return new(0, 0);
        lock (_gate)
        {
            var matching = _receipts.Where(r => string.Equals(r.WorkerOrgSlug, orgSlug, StringComparison.OrdinalIgnoreCase)).ToList();
            return new OrgReputationStats(matching.Count, matching.Count(r => r.Passed));
        }
    }

    public IReadOnlyList<VerificationReceipt> ListReceipts()
    {
        lock (_gate)
            return [.. _receipts];
    }

    private static bool ViolatesSeparationOfDuties(
        string workerPrincipalId,
        string verifierPrincipalId,
        string? workerOrgSlug,
        string? verifierOrgSlug)
    {
        if (string.IsNullOrWhiteSpace(workerPrincipalId)
            || string.IsNullOrWhiteSpace(verifierPrincipalId)
            || string.Equals(workerPrincipalId.Trim(), verifierPrincipalId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return !string.IsNullOrWhiteSpace(workerOrgSlug)
            && !string.IsNullOrWhiteSpace(verifierOrgSlug)
            && string.Equals(workerOrgSlug.Trim(), verifierOrgSlug.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] CanonicalReceiptBytes(
        string receiptId,
        string taskId,
        string digestHex,
        string workerPrincipalId,
        string verifierPrincipalId,
        string? workerOrgSlug,
        string? verifierOrgSlug,
        bool passed,
        string summary,
        long issuedAt)
    {
        using var stream = new MemoryStream();
        WriteField(stream, "dsh-verify-receipt-v1");
        WriteField(stream, receiptId);
        WriteField(stream, taskId);
        WriteField(stream, digestHex);
        WriteField(stream, workerPrincipalId);
        WriteField(stream, verifierPrincipalId);
        WriteField(stream, workerOrgSlug ?? string.Empty);
        WriteField(stream, verifierOrgSlug ?? string.Empty);
        stream.WriteByte(passed ? (byte)1 : (byte)0);
        WriteField(stream, summary);
        Span<byte> tsBuf = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(tsBuf, issuedAt);
        stream.Write(tsBuf);
        return stream.ToArray();
    }

    private static void WriteField(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lenBuf = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, bytes.Length);
        stream.Write(lenBuf);
        stream.Write(bytes);
    }
}
