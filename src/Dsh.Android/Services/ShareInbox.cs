namespace Dsh.Android.Services;

public sealed record ShareItem(string Text, string Name, string MediaType, byte[] Image, string Error, long ImageGeneration = 0)
{
    public static ShareItem ForText(string text) => new(text, "", "", [], "");

    public static ShareItem ForImage(string name, string mediaType, byte[] image, long imageGeneration = 0)
        => new("", name, mediaType, image, "", imageGeneration);

    public static ShareItem ForError(string error, long imageGeneration = 0)
        => new("", "", "", [], error, imageGeneration);
}

/**
 * 系统分享(ACTION_SEND)的交接点: Activity 把分享内容放进来, ViewModel 取走。
 * 只存解析后的字符串与图片字节, 不持有 Intent、Uri 或输入流。
 */
public static class ShareInbox
{
    private static readonly Lock Gate = new();
    private static readonly Queue<ShareItem> Pending = new();
    private static long _imageGeneration;

    public static event Action? Changed;

    public static long BeginImageSelection()
    {
        lock (Gate)
        {
            var generation = ++_imageGeneration;
            if (Pending.Count > 0)
            {
                var retained = new Queue<ShareItem>(Pending.Count);
                while (Pending.Count > 0)
                {
                    var item = Pending.Dequeue();
                    if (item.ImageGeneration == 0 && item.Image.Length == 0)
                        retained.Enqueue(item);
                }
                while (retained.Count > 0)
                    Pending.Enqueue(retained.Dequeue());
            }
            return generation;
        }
    }

    public static bool IsCurrentImageSelection(long generation)
    {
        lock (Gate)
            return generation > 0 && generation == _imageGeneration;
    }

    public static void Offer(ShareItem item)
    {
        lock (Gate)
            Pending.Enqueue(item);
        Changed?.Invoke();
    }

    public static void OfferImage(ShareItem item, long generation)
    {
        lock (Gate)
        {
            if (generation <= 0 || generation != _imageGeneration)
                return;
            Pending.Enqueue(item with { ImageGeneration = generation });
        }
        Changed?.Invoke();
    }

    public static ShareItem? Take()
    {
        lock (Gate)
        {
            while (Pending.Count > 0)
            {
                var item = Pending.Dequeue();
                if (item.ImageGeneration > 0 && item.ImageGeneration != _imageGeneration)
                    continue;
                return item;
            }
            return null;
        }
    }
}
