using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Dsh.Sandbox;

[SupportedOSPlatform("windows")]
internal static class WindowsProjFsNative
{
    internal const int S_OK = 0;
    internal const int E_FAIL = unchecked((int)0x80004005);
    internal const int FILE_NOT_FOUND = unchecked((int)0x80070002);
    internal const int ACCESS_DENIED = unchecked((int)0x80070005);
    internal const int INSUFFICIENT_BUFFER = unchecked((int)0x8007007A);
    internal const uint PRJ_CB_DATA_FLAG_ENUM_RESTART_SCAN = 0x1;

    [StructLayout(LayoutKind.Explicit, Size = 56)]
    internal struct FileBasicInfo
    {
        [FieldOffset(0)] public byte IsDirectory;
        [FieldOffset(8)] public long FileSize;
        [FieldOffset(16)] public long CreationTime;
        [FieldOffset(24)] public long LastAccessTime;
        [FieldOffset(32)] public long LastWriteTime;
        [FieldOffset(40)] public long ChangeTime;
        [FieldOffset(48)] public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Explicit, Size = 344)]
    internal struct PlaceholderInfo
    {
        [FieldOffset(0)] public FileBasicInfo FileBasicInfo;
        [FieldOffset(56)] public uint EaBufferSize;
        [FieldOffset(60)] public uint OffsetToFirstEa;
        [FieldOffset(64)] public uint SecurityBufferSize;
        [FieldOffset(68)] public uint OffsetToSecurityDescriptor;
        [FieldOffset(72)] public uint StreamsInfoBufferSize;
        [FieldOffset(76)] public uint OffsetToFirstStreamInfo;
        [FieldOffset(80)] public Guid ProviderId0;
        [FieldOffset(96)] public Guid ProviderId1;
        [FieldOffset(112)] public Guid ProviderId2;
        [FieldOffset(128)] public Guid ProviderId3;
        [FieldOffset(144)] public Guid ProviderId4;
        [FieldOffset(160)] public Guid ProviderId5;
        [FieldOffset(176)] public Guid ProviderId6;
        [FieldOffset(192)] public Guid ProviderId7;
        [FieldOffset(208)] public Guid ContentId0;
        [FieldOffset(224)] public Guid ContentId1;
        [FieldOffset(240)] public Guid ContentId2;
        [FieldOffset(256)] public Guid ContentId3;
        [FieldOffset(272)] public Guid ContentId4;
        [FieldOffset(288)] public Guid ContentId5;
        [FieldOffset(304)] public Guid ContentId6;
        [FieldOffset(320)] public Guid ContentId7;
        [FieldOffset(336)] public byte VariableData;
    }

    [StructLayout(LayoutKind.Explicit, Size = 96)]
    internal struct CallbackData
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public IntPtr NamespaceVirtualizationContext;
        [FieldOffset(16)] public int CommandId;
        [FieldOffset(20)] public Guid FileId;
        [FieldOffset(36)] public Guid DataStreamId;
        [FieldOffset(56)] public IntPtr FilePathName;
        [FieldOffset(64)] public IntPtr VersionInfo;
        [FieldOffset(72)] public uint TriggeringProcessId;
        [FieldOffset(80)] public IntPtr TriggeringProcessImageFileName;
        [FieldOffset(88)] public IntPtr InstanceContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Callbacks
    {
        public IntPtr StartDirectoryEnumerationCallback;
        public IntPtr EndDirectoryEnumerationCallback;
        public IntPtr GetDirectoryEnumerationCallback;
        public IntPtr GetPlaceholderInfoCallback;
        public IntPtr GetFileDataCallback;
        public IntPtr QueryFileNameCallback;
        public IntPtr NotificationCallback;
        public IntPtr CancelCommandCallback;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NotificationMapping
    {
        public uint NotificationBitMask;
        public IntPtr NotificationRoot;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct StartVirtualizingOptions
    {
        [FieldOffset(0)] public uint Flags;
        [FieldOffset(4)] public uint PoolThreadCount;
        [FieldOffset(8)] public uint ConcurrentThreadCount;
        [FieldOffset(16)] public IntPtr NotificationMappings;
        [FieldOffset(24)] public uint NotificationMappingsCount;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int StartEnumerationFn(IntPtr callbackData, IntPtr enumerationId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int EndEnumerationFn(IntPtr callbackData, IntPtr enumerationId);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetEnumerationFn(IntPtr callbackData, IntPtr enumerationId, IntPtr searchExpression, IntPtr dirEntryBufferHandle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetPlaceholderInfoFn(IntPtr callbackData);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int GetFileDataFn(IntPtr callbackData, ulong byteOffset, uint length);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int QueryFileNameFn(IntPtr callbackData);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int NotificationFn(IntPtr callbackData, byte isDirectory, int notification, IntPtr destinationFileName, IntPtr operationParameters);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void CancelCommandFn(IntPtr callbackData);

    [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
    internal static extern int PrjMarkDirectoryAsPlaceholder(string rootPathName, string? targetPathName,
        IntPtr versionInfo, ref Guid virtualizationInstanceId);
    [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
    internal static extern int PrjStartVirtualizing(string virtualizationRootPath, ref Callbacks callbacks,
        IntPtr instanceContext, IntPtr options, out IntPtr namespaceVirtualizationContext);
    [DllImport("ProjectedFSLib.dll")]
    internal static extern void PrjStopVirtualizing(IntPtr namespaceVirtualizationContext);
    [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
    internal static extern int PrjWritePlaceholderInfo(IntPtr namespaceVirtualizationContext, string destinationFileName,
        ref PlaceholderInfo placeholderInfo, uint placeholderInfoSize);
    [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
    internal static extern int PrjUpdateFileIfNeeded(IntPtr namespaceVirtualizationContext, string destinationFileName,
        ref PlaceholderInfo placeholderInfo, uint placeholderInfoSize, int updateFlags, out int failureReason);
    [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
    internal static extern int PrjDeleteFile(IntPtr namespaceVirtualizationContext, string destinationFileName,
        int updateFlags, out int failureReason);
    [DllImport("ProjectedFSLib.dll")]
    internal static extern int PrjWriteFileData(IntPtr namespaceVirtualizationContext, ref Guid dataStreamId,
        IntPtr buffer, ulong byteOffset, uint length);
    [DllImport("ProjectedFSLib.dll")]
    internal static extern IntPtr PrjAllocateAlignedBuffer(IntPtr namespaceVirtualizationContext, nuint size);
    [DllImport("ProjectedFSLib.dll")]
    internal static extern void PrjFreeAlignedBuffer(IntPtr buffer);
    [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
    internal static extern int PrjFillDirEntryBuffer(string fileName, ref FileBasicInfo fileBasicInfo,
        IntPtr dirEntryBufferHandle);
    [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool PrjFileNameMatch(string fileNameToCheck, string pattern);
}
