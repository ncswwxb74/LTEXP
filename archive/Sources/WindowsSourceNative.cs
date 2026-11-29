using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LTEXP.Archive.Sources;

internal static class WindowsSourceNative
{
    private const uint ReadAttributes = 0x80, ReadData = 1, Synchronize = 0x100000;
    // Read/write sharing lets unrelated source work proceed. Holding a base handle denies normal renames/deletes.
    private const uint ShareRead = 1, ShareReadWrite = 3;
    private const int BasicInfo = 0, StandardInfo = 1, StreamInfo = 7, IdInfo = 18;
    private const int DirectoryInfo = 10, DirectoryRestartInfo = 11;
    private const int NoMoreFiles = 18, HandleEof = 38, InsufficientBuffer = 122, MoreData = 234;
    private const int ReparseHeaderSize = 8;

    internal sealed record Metadata(SourceTimes Times, SourceFileIdentity Identity, FileAttributes Attributes,
        uint LinkCount, long Length)
    {
        internal bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
        internal bool IsReparse => (Attributes & FileAttributes.ReparsePoint) != 0;
    }

    internal static SafeFileHandle OpenAnchor(string path, bool listDirectory = false)
    {
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, ReadAttributes | (listDirectory ? ReadData : 0), ShareReadWrite, IntPtr.Zero, 3,
            backupSemantics | openReparsePoint, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw Error("Open source anchor", error);
    }

    internal static SafeFileHandle OpenChild(SafeFileHandle parent, string name, bool ignoreCase = false,
        bool payload = false, bool listDirectory = false)
    {
        const uint caseInsensitive = 0x40, dontReparse = 0x1000;
        const uint synchronousNonAlert = 0x20, openForBackupIntent = 0x4000, openReparsePoint = 0x200000;
        var bytes = checked((ushort)(name.Length * 2));
        IntPtr text = Marshal.StringToHGlobalUni(name);
        IntPtr unicode = IntPtr.Zero;
        try
        {
            unicode = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(new UnicodeString { Length = bytes, MaximumLength = bytes, Buffer = text },
                unicode, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicode, Attributes = dontReparse | (ignoreCase ? caseInsensitive : 0)
            };
            int status = NtCreateFile(out var handle, ReadAttributes | Synchronize | ((payload || listDirectory) ? ReadData : 0),
                ref attributes, out _, IntPtr.Zero, 0, payload ? ShareRead : ShareReadWrite, 1,
                (payload ? 0 : synchronousNonAlert) | openForBackupIntent | openReparsePoint, IntPtr.Zero, 0);
            GC.KeepAlive(parent);
            if (status >= 0 && !handle.IsInvalid) return handle;
            handle.Dispose();
            throw Error($"Open source {(payload ? "stream" : "entry")}", (int)RtlNtStatusToDosError(status));
        }
        finally
        {
            Marshal.FreeHGlobal(unicode);
            Marshal.FreeHGlobal(text);
        }
    }

    internal static Metadata ReadMetadata(SafeFileHandle handle)
    {
        if (!QueryBasic(handle, BasicInfo, out var basic, (uint)Marshal.SizeOf<Basic>())) throw LastError("Read file times");
        if (!QueryStandard(handle, StandardInfo, out var standard, (uint)Marshal.SizeOf<Standard>())) throw LastError("Read file size and link count");
        if (!QueryIdentity(handle, IdInfo, out var identity, (uint)Marshal.SizeOf<Identity>())) throw LastError("Read file identity");
        if (standard.DeletePending != 0 || standard.NumberOfLinks == 0 || standard.EndOfFile < 0)
            throw new IOException("Source is pending deletion or returned invalid file metadata.");
        return new(new(basic.CreationTime, basic.LastWriteTime, basic.LastAccessTime, basic.ChangeTime),
            new(identity.VolumeSerialNumber, identity.FileIdLow, identity.FileIdHigh),
            (FileAttributes)basic.FileAttributes, standard.NumberOfLinks, standard.EndOfFile);
    }

    internal static string ReadNormalizedLeaf(SafeFileHandle handle)
    {
        const int normalizedNameInfo = 24;
        for (int size = 1024; ; size *= 2)
        {
            var buffer = new byte[size];
            if (!QueryBuffer(handle, normalizedNameInfo, buffer, (uint)size))
            {
                int error = Marshal.GetLastWin32Error();
                if ((error is MoreData or InsufficientBuffer) && size < 128 * 1024) continue;
                throw Error("Read the selected source name", error);
            }
            int length = BitConverter.ToInt32(buffer);
            if (length <= 0 || (length & 1) != 0 || length > size - 4)
                throw new IOException("Invalid native source name length.");
            var path = ReadUtf16(buffer, 4, length);
            return path[(path.LastIndexOf('\\') + 1)..];
        }
    }
    internal static List<string> ReadChildren(SafeFileHandle handle, CancellationToken cancellationToken)
    {
        const int nameOffset = 104, nameLengthOffset = 60;
        var result = new List<string>();
        byte[] buffer = new byte[64 * 1024];
        for (int kind = DirectoryRestartInfo; ; kind = DirectoryInfo)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!QueryBuffer(handle, kind, buffer, (uint)buffer.Length))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == NoMoreFiles) break;
                throw Error("Enumerate directory", error);
            }
            foreach (int offset in RecordOffsets(buffer, nameOffset))
            {
                string name = ReadName(buffer, offset, nameOffset, nameLengthOffset);
                if (name is not ("." or "..")) result.Add(name);
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    internal static SourceDataStream[] ReadStreams(SafeFileHandle handle, Metadata metadata)
    {
        const int nameOffset = 24, nameLengthOffset = 4;
        var result = new List<SourceDataStream>();
        for (int size = 4096; ; size = checked(size * 2))
        {
            byte[] buffer = new byte[size];
            if (!QueryBuffer(handle, StreamInfo, buffer, (uint)size))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == HandleEof) break;
                if ((error == MoreData || error == InsufficientBuffer) && size < 64 * 1024 * 1024) continue;
                if ((error is 1 or 50 or 87) && !VolumeSupportsStreams(handle))
                {
                    if (!metadata.IsDirectory) result.Add(new("", metadata.Length, null));
                    break;
                }
                throw Error("Enumerate data streams", error);
            }
            foreach (int offset in RecordOffsets(buffer, nameOffset))
            {
                string nativeName = ReadName(buffer, offset, nameOffset, nameLengthOffset);
                if (!nativeName.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase)) continue;
                if (!nativeName.StartsWith(':')) throw new IOException("Invalid native stream name.");
                string name = nativeName[1..^6];
                if (name.Length == 0 && metadata.IsDirectory) continue;
                if (name.Length != 0 && !SourcePaths.IsSafeStreamName(name))
                    throw new IOException("A data stream has an unsafe name.");
                long length = BitConverter.ToInt64(buffer, offset + 8);
                if (length < 0) throw new IOException("Invalid native stream length.");
                result.Add(new(name, length, null));
            }
            break;
        }
        result.Sort((a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        if (!metadata.IsDirectory && (result.Count == 0 || result[0].Name.Length != 0 || result[0].Length != metadata.Length))
            throw new IOException("The unnamed data stream does not match the file size.");
        for (int i = 1; i < result.Count; i++)
            if (StringComparer.Ordinal.Equals(result[i - 1].Name, result[i].Name))
                throw new IOException("The source returned a duplicate data stream name.");
        return result.ToArray();
    }

    private static bool VolumeSupportsStreams(SafeFileHandle handle)
    {
        const uint namedStreams = 0x00040000;
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out _, out _, out uint flags, IntPtr.Zero, 0))
            throw LastError("Read source volume capabilities");
        return (flags & namedStreams) != 0;
    }

    internal static SourceReparsePoint ReadReparsePoint(SafeFileHandle handle)
    {
        const uint getReparsePoint = 0x000900A8;
        byte[] buffer = new byte[16 * 1024];
        if (!DeviceIoControl(handle, getReparsePoint, IntPtr.Zero, 0, buffer, (uint)buffer.Length,
                out uint length, IntPtr.Zero)) throw LastError("Read reparse data");
        if (length < ReparseHeaderSize) throw new IOException("Truncated reparse data.");
        uint tag = BitConverter.ToUInt32(buffer, 0);
        int payloadEnd = ReparseHeaderSize + BitConverter.ToUInt16(buffer, 4);
        int headerSize = (tag & 0x80000000) != 0 ? ReparseHeaderSize : ReparseHeaderSize + 16;
        if (payloadEnd + headerSize - ReparseHeaderSize != length) throw new IOException("Invalid reparse data length.");
        const uint symlink = 0xA000000C, mountPoint = 0xA0000003;
        string? substituteName = null, printName = null;
        bool relative = false;
        if (tag is symlink or mountPoint)
        {
            int pathOffset = tag == symlink ? 20 : 16;
            if (payloadEnd < pathOffset) throw new IOException("Truncated reparse path header.");
            substituteName = ReadReparseName(buffer, pathOffset, payloadEnd, 8);
            printName = ReadReparseName(buffer, pathOffset, payloadEnd, 12);
            relative = tag == symlink && (BitConverter.ToUInt32(buffer, 16) & 1) != 0;
        }
        return new(tag, substituteName, printName, relative, Convert.ToBase64String(buffer, 0, checked((int)length)));
    }

    private static string ReadReparseName(byte[] buffer, int paths, int end, int field)
    {
        int offset = BitConverter.ToUInt16(buffer, field), size = BitConverter.ToUInt16(buffer, field + 2);
        if ((offset & 1) != 0 || (size & 1) != 0 || paths + offset + size > end)
            throw new IOException("Invalid reparse path bounds.");
        return ReadUtf16(buffer, paths + offset, size);
    }

    private static IEnumerable<int> RecordOffsets(byte[] buffer, int header)
    {
        for (int offset = 0; ; )
        {
            if (offset > buffer.Length - header) throw new IOException("Truncated native file information.");
            yield return offset;
            int next = BitConverter.ToInt32(buffer, offset);
            if (next == 0) yield break;
            if (next < header || (next & 7) != 0 || next > buffer.Length - offset)
                throw new IOException("Invalid native file information offset.");
            offset += next;
        }
    }

    private static string ReadName(byte[] buffer, int offset, int header, int lengthOffset)
    {
        int next = BitConverter.ToInt32(buffer, offset);
        int bytes = BitConverter.ToInt32(buffer, offset + lengthOffset);
        int limit = next == 0 ? buffer.Length - offset : Math.Min(next, buffer.Length - offset);
        if (bytes <= 0 || (bytes & 1) != 0 || bytes > limit - header)
            throw new IOException("Invalid native name length.");
        return ReadUtf16(buffer, offset + header, bytes);
    }

    // Preserve exact UTF-16. Encoding.Unicode would replace unpaired surrogates.
    private static string ReadUtf16(byte[] bytes, int offset, int count) =>
        new(MemoryMarshal.Cast<byte, char>(bytes.AsSpan(offset, count)));

    private static IOException LastError(string operation) => Error(operation, Marshal.GetLastWin32Error());
    private static IOException Error(string operation, int code)
    {
        var inner = new Win32Exception(code);
        return new IOException($"{operation}: {inner.Message} (Win32 {code}).", inner);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Basic
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Standard
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Identity { public ulong VolumeSerialNumber, FileIdLow, FileIdHigh; }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status, Information; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options,
        IntPtr eaBuffer, uint eaLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool QueryBasic(SafeFileHandle handle, int kind, out Basic data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool QueryStandard(SafeFileHandle handle, int kind, out Standard data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool QueryIdentity(SafeFileHandle handle, int kind, out Identity data, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool QueryBuffer(SafeFileHandle handle, int kind, [Out] byte[] data, uint size);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, IntPtr volumeName, uint volumeSize,
        out uint serial, out uint maximumComponentLength, out uint flags, IntPtr fileSystemName, uint fileSystemSize);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, uint inputSize,
        [Out] byte[] output, uint outputSize, out uint returned, IntPtr overlapped);
}



