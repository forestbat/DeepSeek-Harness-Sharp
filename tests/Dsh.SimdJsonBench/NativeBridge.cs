using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Dsh.SimdJsonBench;

/**
 * simdjson 的最小自封装: 只导出"整份 NDJSON 一次进、结果一次出"的函数,
 * 不暴露 tape、不暴露迭代器、不逐字段往返 —— 我们要量的是"分词+遍历下沉 native"能拿多少,
 * 而不是再造一个 SimdJsonSharp(那套把每个类成员都摊平成导出函数, 结果每 token 两次 P/Invoke)。
 *
 * 缓冲区用 fixed 直接钉住托管数组, 不做 Marshal 拷贝 —— 否则测出来的是 memcpy 不是解析。
 */
internal sealed unsafe class NativeBridge
{
    private readonly delegate* unmanaged[Cdecl]<nint> _version;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, ulong*, ulong*, int> _full;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, ulong*, ulong*, int> _envelope;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, delegate* unmanaged[Cdecl]<byte*, nuint, nint, void>, nint, int> _callback;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, ulong*, ulong*, int> _scan;
    private readonly delegate* unmanaged[Cdecl]<byte*, nuint, long*, long*, int*, int, int*, int> _arrays;

    private NativeBridge(nint module)
    {
        _version = (delegate* unmanaged[Cdecl]<nint>)NativeLibrary.GetExport(module, "sj_version");
        _full = (delegate* unmanaged[Cdecl]<byte*, nuint, ulong*, ulong*, int>)NativeLibrary.GetExport(module, "sj_parse_many_full");
        _envelope = (delegate* unmanaged[Cdecl]<byte*, nuint, ulong*, ulong*, int>)NativeLibrary.GetExport(module, "sj_parse_many_envelope");
        _callback = (delegate* unmanaged[Cdecl]<byte*, nuint, delegate* unmanaged[Cdecl]<byte*, nuint, nint, void>, nint, int>)NativeLibrary.GetExport(module, "sj_parse_many_callback");
        _scan = (delegate* unmanaged[Cdecl]<byte*, nuint, ulong*, ulong*, int>)NativeLibrary.GetExport(module, "sj_scan_seq_only");
        _arrays = (delegate* unmanaged[Cdecl]<byte*, nuint, long*, long*, int*, int, int*, int>)NativeLibrary.GetExport(module, "sj_parse_many_arrays");
    }

    public static NativeBridge Load(string path) => new(NativeLibrary.Load(path));

    public nint Version() => _version();

    public int ParseManyFull(byte[] payload, out ulong documents, out ulong fields)
        => Invoke(_full, payload, out documents, out fields);

    public int ParseManyEnvelope(byte[] payload, out ulong documents, out ulong rest)
        => Invoke(_envelope, payload, out documents, out rest);

    public int ScanSeqOnly(byte[] payload, out ulong documents, out ulong rest)
        => Invoke(_scan, payload, out documents, out rest);

    /** 候选设计: native 填信封数组, 托管侧据此建延迟负载事件。 */
    public int ParseManyArrays(byte[] payload, long[] seqs, long[] times, int[] hashes, out int count)
    {
        fixed (byte* data = payload)
        fixed (long* seqPtr = seqs)
        fixed (long* timePtr = times)
        fixed (int* hashPtr = hashes)
        {
            var used = 0;
            var status = _arrays(data, (nuint)payload.Length, seqPtr, timePtr, hashPtr, seqs.Length, &used);
            count = used;
            return status;
        }
    }

    /** 每文档一次托管回调: 量 interop 往返在百万条量级上的总代价。 */
    public int ParseManyCallback(byte[] payload, out ulong callbacks)
    {
        var count = 0UL;
        fixed (byte* data = payload)
        {
            var status = _callback(data, (nuint)payload.Length, &OnDocument, (nint)(&count));
            callbacks = count;
            return status;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        static void OnDocument(byte* document, nuint length, nint user)
        {
            _ = document;
            _ = length;
            *(ulong*)user += 1;
        }
    }

    private static int Invoke(
        delegate* unmanaged[Cdecl]<byte*, nuint, ulong*, ulong*, int> function,
        byte[] payload,
        out ulong documents,
        out ulong rest)
    {
        fixed (byte* data = payload)
        {
            ulong docs = 0;
            ulong tail = 0;
            var status = function(data, (nuint)payload.Length, &docs, &tail);
            documents = docs;
            rest = tail;
            return status;
        }
    }
}
