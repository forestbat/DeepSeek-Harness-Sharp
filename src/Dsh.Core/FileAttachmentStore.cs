using System.Security.Cryptography;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Core;

/** 附件字节以内容寻址(sha256)落盘在附件分区(<root>/attachments); 幂等去重, 支持会话 resume 后按 id 重新解析。 */
public sealed class FileAttachmentStore : Service, IAttachmentStore
{
    public const string ServiceName = "attachments";

    private readonly string _root;

    public FileAttachmentStore(Context ctx)
        : this(ctx, ResolveRoot(ctx))
    {
    }

    public FileAttachmentStore(Context ctx, string attachmentsDirectory)
        : base(ctx, ServiceName)
        => _root = attachmentsDirectory;

    public ImageAttachmentRef Put(byte[] bytes, string mediaType, int width, int height, string? name = null)
    {
        if (bytes.Length == 0)
            throw new ArgumentException("attachment is empty");
        if (bytes.Length > ImageAttachments.MaxBytes)
            throw new ArgumentException($"attachment exceeds {ImageAttachments.MaxBytes} bytes");
        var sniffed = ImageAttachments.Sniff(bytes)
            ?? throw new ArgumentException("unsupported image format (expected png/jpeg/gif/webp/avif)");
        if (!string.Equals(sniffed, mediaType, StringComparison.OrdinalIgnoreCase))
            mediaType = sniffed;
        var stored = PutBytes(bytes);
        return new ImageAttachmentRef(stored.AttachmentId, mediaType, bytes.Length, width, height, name);
    }

    public StoredAttachment PutBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
            throw new ArgumentException("attachment is empty");
        var id = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var path = PathFor(id);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temp, bytes);
            try
            {
                File.Move(temp, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                File.Delete(temp);
            }
        }
        return new StoredAttachment(id, path);
    }

    public bool Exists(string attachmentId) => ResolveExistingPath(attachmentId) is not null;

    public bool TryRead(string attachmentId, out byte[] bytes)
    {
        if (ResolveExistingPath(attachmentId) is not { } path)
        {
            bytes = [];
            return false;
        }
        bytes = File.ReadAllBytes(path);
        return true;
    }

    public string? TryResolveReadPath(string attachmentId) => ResolveExistingPath(attachmentId);

    private string? ResolveExistingPath(string attachmentId)
    {
        if (attachmentId.Length != 64 || !attachmentId.All(Uri.IsHexDigit))
            return null;
        var path = PathFor(attachmentId.ToLowerInvariant());
        return File.Exists(path) ? path : null;
    }

    private string PathFor(string id) => Path.Combine(_root, id[..2], id);

    private static string ResolveRoot(Context ctx)
        => DshPaths.FromContext(ctx)?.AttachmentsPath
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
                ".dsh",
                DshPaths.Attachments);
}
