using System.Runtime.InteropServices;

namespace NaxCopy.Core.Native;

internal static unsafe partial class Win32
{
    public const int ErrorFileNotFound = 2;
    public const int ErrorPathNotFound = 3;
    public const int ErrorAccessDenied = 5;
    public const int ErrorInvalidName = 123;
    public const int ErrorSharingViolation = 32;
    public const int ErrorLockViolation = 33;
    public const int ErrorFileExists = 80;
    public const int ErrorAlreadyExists = 183;
    public const int ErrorRequestAborted = 1235;
    public const int ErrorInvalidFunction = 1;
    public const int ErrorNotSupported = 50;
    public const int ErrorInvalidParameter = 87;
    public const int ErrorDirNotEmpty = 145;

    // FILE_INFO_BY_HANDLE_CLASS.FileDispositionInfoEx and its flags (Windows 10 1809+, NTFS/ReFS).
    public const int FileDispositionInfoEx = 21;
    public const int FileDispositionInfo = 4;
    public const int FileBasicInfo = 0;
    public const uint FileWriteAttributes = 0x0100;

    [StructLayout(LayoutKind.Sequential)]
    public struct FileBasicInformation
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public FileAttributes Attributes;
    }
    public const uint FileDispositionDelete = 0x1;
    public const uint FileDispositionPosixSemantics = 0x2;
    public const uint FileDispositionIgnoreReadOnlyAttribute = 0x10;

    public const uint CopyFileFailIfExists = 0x00000001;
    public const uint CopyFileNoBuffering = 0x00001000;

    public const uint MoveFileReplaceExisting = 0x00000001;

    // COPYFILE2_MESSAGE_TYPE / COPYFILE2_MESSAGE_ACTION
    public const int CopyFile2CallbackChunkFinished = 2;
    public const int CopyFile2ProgressContinue = 0;
    public const int CopyFile2ProgressCancel = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct CopyFile2ExtendedParameters
    {
        public uint Size;
        public uint CopyFlags;
        public int* Cancel;
        public delegate* unmanaged<CopyFile2Message*, void*, int> ProgressRoutine;
        public void* CallbackContext;
    }

    // COPYFILE2_MESSAGE with the ChunkFinished member of the union (the only one we read).
    [StructLayout(LayoutKind.Sequential)]
    public struct CopyFile2Message
    {
        public int Type;
        public uint Padding;
        public uint StreamNumber;
        public uint Flags;
        public nint SourceFile;
        public nint DestinationFile;
        public ulong ChunkNumber;
        public ulong ChunkSize;
        public ulong StreamSize;
        public ulong StreamBytesTransferred;
        public ulong TotalFileSize;
        public ulong TotalBytesTransferred;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int CopyFile2(string existingFileName, string newFileName, CopyFile2ExtendedParameters* extendedParameters);

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MoveFileEx(string existingFileName, string newFileName, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumePathName(string fileName, char* volumePathName, uint bufferLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeNameForVolumeMountPoint(string volumeMountPoint, char* volumeName, uint bufferLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetDiskFreeSpaceEx(string directoryName, out ulong freeBytesAvailable, out ulong totalBytes, out ulong totalFreeBytes);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial Microsoft.Win32.SafeHandles.SafeFileHandle ReOpenFile(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint desiredAccess, uint shareMode, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int informationClass, void* information, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "SetFileAttributesW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileAttributes(string fileName, uint attributes);

    [LibraryImport("kernel32.dll", EntryPoint = "DeleteFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteFile(string fileName);

    [LibraryImport("kernel32.dll", EntryPoint = "RemoveDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RemoveDirectory(string pathName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint ioControlCode, void* inBuffer, uint inBufferSize, void* outBuffer, uint outBufferSize, out uint bytesReturned, nint overlapped);

    public const uint IoctlStorageQueryProperty = 0x002D1400;
    public const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    [StructLayout(LayoutKind.Sequential)]
    public struct StoragePropertyQuery
    {
        public int PropertyId;   // 0 = StorageDeviceProperty, 7 = StorageDeviceSeekPenaltyProperty
        public int QueryType;    // 0 = PropertyStandardQuery
        public byte AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        public byte IncursSeekPenalty;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StorageDeviceDescriptorHeader
    {
        public uint Version;
        public uint Size;
        public byte DeviceType;
        public byte DeviceTypeModifier;
        public byte RemovableMedia;
        public byte CommandQueueing;
        public uint VendorIdOffset;
        public uint ProductIdOffset;
        public uint ProductRevisionOffset;
        public uint SerialNumberOffset;
        public int BusType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DiskExtent
    {
        public uint DiskNumber;
        public long StartingOffset;
        public long ExtentLength;
    }

    public const uint FileReadAttributes = 0x0080;
    public const uint FileListDirectory = 0x0001;
    public const uint FileTraverse = 0x0020;
    public const uint Delete = 0x00010000;
    public const uint Synchronize = 0x00100000;
    public const uint ShareAll = 0x7;
    public const uint OpenExisting = 3;
    public const uint FlagBackupSemantics = 0x02000000;
    public const uint FlagOpenReparsePoint = 0x00200000;

    // FILE_INFO_BY_HANDLE_CLASS.FileIdInfo
    public const int FileIdInfo = 18;

    [StructLayout(LayoutKind.Sequential)]
    public struct FileIdInformation
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, int informationClass, void* information, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    public static partial uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, char* path, uint pathLength, uint flags);

    public const uint VolumeNameDos = 0x0;
    public const uint VolumeNameGuid = 0x1;

    // Native open relative to a directory handle: the delete engine deletes "name inside this folder object", so a
    // folder replaced by a junction after planning can't redirect the delete elsewhere.
    [StructLayout(LayoutKind.Sequential)]
    public struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    public const uint ObjCaseInsensitive = 0x40;
    public const uint FileOpen = 1;
    public const uint FileOpenReparsePointOption = 0x00200000;
    public const uint FileSynchronousIoNonAlert = 0x20;
    public const uint FileOpenForBackupIntent = 0x4000;

    [LibraryImport("ntdll.dll")]
    public static partial int NtCreateFile(out nint fileHandle, uint desiredAccess, ObjectAttributes* objectAttributes, IoStatusBlock* ioStatusBlock,
        long* allocationSize, uint fileAttributes, uint shareAccess, uint createDisposition, uint createOptions, void* eaBuffer, uint eaLength);

    [LibraryImport("ntdll.dll")]
    public static partial int RtlNtStatusToDosError(int status);

    public const uint ProcessQueryLimitedInformation = 0x1000;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint serverProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenProcessToken(Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint desiredAccess, out Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token);

    [LibraryImport("kernel32.dll")]
    public static partial uint GetOEMCP();

    [LibraryImport("shell32.dll")]
    public static partial int SHUpdateRecycleBinIcon();

    /// <summary>Win32 error code carried by an HRESULT_FROM_WIN32 value, or the HRESULT itself.</summary>
    public static int Win32FromHResult(int hr) => (hr & 0xFFFF0000) == 0x80070000 ? hr & 0xFFFF : hr;

    /// <summary>\\?\ form of a full path so Win32 calls accept paths longer than MAX_PATH.</summary>
    public static string Extended(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return fullPath;
        return fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;
    }
}
