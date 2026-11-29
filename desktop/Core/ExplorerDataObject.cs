using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace LTEXP.Desktop.Core;

[ComImport, ComVisible(true), Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOleDropSource
{
    [PreserveSig] int QueryContinueDrag(int escapePressed, uint keyState);
    [PreserveSig] int GiveFeedback(uint effect);
}

[ComImport, ComVisible(true), Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOleAsyncData
{
    [PreserveSig] int SetAsyncMode(int enabled);
    [PreserveSig] int GetAsyncMode(out int enabled);
    [PreserveSig] int StartOperation(nint bindingContext);
    [PreserveSig] int InOperation(out int active);
    [PreserveSig] int EndOperation(int result, nint bindingContext, uint effects);
}

[ComImport, ComVisible(true), Guid("0000000C-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IOleReadStream
{
    [PreserveSig] int Read(nint buffer, int count, nint read);
    [PreserveSig] int Write(nint buffer, int count, nint written);
    [PreserveSig] int Seek(long offset, int origin, nint newPosition);
    [PreserveSig] int SetSize(long size);
    [PreserveSig] int CopyTo(nint target, long count, nint read, nint written);
    [PreserveSig] int Commit(int flags);
    [PreserveSig] int Revert();
    [PreserveSig] int LockRegion(long offset, long length, int type);
    [PreserveSig] int UnlockRegion(long offset, long length, int type);
    [PreserveSig] int Stat(out STATSTG stat, int flags);
    [PreserveSig] int Clone(out IOleReadStream copy);
}

internal static class OleDrag
{
    internal const int Copy = 1;
    internal const int Drop = 0x00040100;
    internal const int Canceled = 0x00040101;
    internal const int DefaultCursors = 0x00040102;
    internal const int InvalidFormat = unchecked((int)0x80040064);
    internal const int InvalidIndex = unchecked((int)0x80040068);
    internal const int InvalidMedium = unchecked((int)0x80040069);
    internal const int InvalidAspect = unchecked((int)0x8004006B);
    internal const int AccessDenied = unchecked((int)0x80030005);
    internal const int InvalidFunction = unchecked((int)0x80030001);

    internal static readonly short Descriptors = Register("FileGroupDescriptorW");
    internal static readonly short Contents = Register("FileContents");
    internal static readonly short Effect = Register("Preferred DropEffect");

    internal static (int Status, uint Effect) Run(ExplorerDataObject data)
    {
        Marshal.ThrowExceptionForHR(OleInitialize(0));
        try
        {
            int result = DoDragDrop(data, new DropSource(), Copy, out uint effect);
            Marshal.ThrowExceptionForHR(result);
            return (result, effect);
        }
        finally { OleUninitialize(); }
    }

    internal static FORMATETC Format(short format, TYMED medium, int index = -1) => new()
    {
        cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = medium
    };

    internal static STGMEDIUM Global(byte[] data)
    {
        var handle = GlobalAlloc(0x42, (nuint)data.Length); // GMEM_MOVEABLE | GMEM_ZEROINIT
        if (handle == 0) throw new OutOfMemoryException();
        var pointer = GlobalLock(handle);
        if (pointer == 0)
        {
            GlobalFree(handle);
            throw new OutOfMemoryException();
        }
        try { Marshal.Copy(data, 0, pointer, data.Length); }
        finally { GlobalUnlock(handle); }
        return new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = handle };
    }

    private static short Register(string name)
    {
        var format = RegisterClipboardFormatW(name);
        if (format == 0) throw new System.ComponentModel.Win32Exception();
        return unchecked((short)format);
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string format);
    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern int DoDragDrop(IDataObject data, IOleDropSource source, uint allowed, out uint effect);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] internal static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] internal static extern int GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
    [DllImport("ole32.dll")] internal static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class DropSource : IOleDropSource
    {
        public int QueryContinueDrag(int escapePressed, uint keyState) => escapePressed != 0 || (keyState & 2) != 0
            ? Canceled : (keyState & 1) == 0 ? Drop : 0;
        public int GiveFeedback(uint effect) => DefaultCursors;
    }
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class ExplorerDataObject : IDataObject, IOleAsyncData
{
    internal const int DescriptorSize = 592; // FILEDESCRIPTORW on both x86 and x64.
    private readonly IReadOnlyList<DragEntry> _entries;
    private readonly ExplorerCache _cache;
    private readonly Action<Exception> _failure;
    private readonly object _operationLock = new();
    private readonly TaskCompletionSource<(int Status, uint Effect)> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _asyncMode = true;
    private bool _inOperation;

    public ExplorerDataObject(IReadOnlyList<DragEntry> entries, ExplorerCache cache, Action<Exception> failure)
    {
        _entries = entries;
        _cache = cache;
        _failure = failure;
    }

    public Task<(int Status, uint Effect)> CompleteDrag(int status, uint effect)
    {
        lock (_operationLock)
        {
            if (!_inOperation) _completed.TrySetResult((status, effect));
            return _completed.Task;
        }
    }

    public int SetAsyncMode(int enabled) { lock (_operationLock) _asyncMode = enabled != 0; return 0; }
    public int GetAsyncMode(out int enabled) { lock (_operationLock) enabled = _asyncMode ? 1 : 0; return 0; }
    public int InOperation(out int active) { lock (_operationLock) active = _inOperation ? 1 : 0; return 0; }
    public int StartOperation(nint bindingContext)
    {
        lock (_operationLock)
        {
            if (_completed.Task.IsCompleted || _inOperation) return OleDrag.InvalidFunction;
            _inOperation = true;
            return 0;
        }
    }
    public int EndOperation(int result, nint bindingContext, uint effects)
    {
        lock (_operationLock)
        {
            if (!_inOperation) return OleDrag.InvalidFunction;
            _inOperation = false;
            _completed.TrySetResult((result, effects));
            return 0;
        }
    }

    public int QueryGetData(ref FORMATETC format)
    {
        if (format.dwAspect != DVASPECT.DVASPECT_CONTENT) return OleDrag.InvalidAspect;
        if (format.cfFormat == OleDrag.Descriptors || format.cfFormat == OleDrag.Effect)
            return format.lindex != -1 ? OleDrag.InvalidIndex : HasMedium(format, TYMED.TYMED_HGLOBAL);
        if (format.cfFormat != OleDrag.Contents) return OleDrag.InvalidFormat;
        if (format.lindex == -1 && _entries.Any(entry => !entry.IsDirectory)) return HasMedium(format, TYMED.TYMED_ISTREAM);
        return IsFileIndex(format.lindex) ? HasMedium(format, TYMED.TYMED_ISTREAM) : OleDrag.InvalidIndex;
    }

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        Marshal.ThrowExceptionForHR(QueryGetData(ref format));
        if (format.cfFormat == OleDrag.Descriptors) medium = OleDrag.Global(DescriptorBytes(_entries));
        else if (format.cfFormat == OleDrag.Effect) medium = OleDrag.Global(BitConverter.GetBytes(OleDrag.Copy));
        else
        {
            if (!IsFileIndex(format.lindex)) Marshal.ThrowExceptionForHR(OleDrag.InvalidIndex);
            var stream = new ExplorerStream(_entries[format.lindex], _cache, _failure);
            medium = new STGMEDIUM { tymed = TYMED.TYMED_ISTREAM,
                unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IOleReadStream)) };
        }
    }

    internal static byte[] DescriptorBytes(IReadOnlyList<DragEntry> entries)
    {
        var data = new byte[checked(4 + entries.Count * DescriptorSize)];
        BinaryPrimitives.WriteInt32LittleEndian(data, entries.Count);
        for (int index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var descriptor = data.AsSpan(4 + index * DescriptorSize, DescriptorSize);
            uint flags = 0x80000004; // FD_UNICODE | FD_ATTRIBUTES
            if (entry.Times is not null) flags |= 0x38; // creation, access, write
            if (!entry.IsDirectory) flags |= 0x40 | 0x4000; // file size, progress UI
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor, flags);
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[36..], entry.IsDirectory ? 0x10u : 0x80u);
            if (entry.Times is { } times)
            {
                BinaryPrimitives.WriteInt64LittleEndian(descriptor[40..], times.Created);
                BinaryPrimitives.WriteInt64LittleEndian(descriptor[48..], times.Accessed);
                BinaryPrimitives.WriteInt64LittleEndian(descriptor[56..], times.Modified);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[64..], (uint)(entry.Size >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(descriptor[68..], (uint)entry.Size);
            Encoding.Unicode.GetBytes(entry.ShellName, descriptor[72..]);
        }
        return data;
    }

    private static int HasMedium(FORMATETC format, TYMED expected) => (format.tymed & expected) != 0 ? 0 : OleDrag.InvalidMedium;
    private bool IsFileIndex(int index) => index >= 0 && index < _entries.Count && !_entries[index].IsDirectory;

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET) throw new COMException("Unsupported data direction", OleDrag.InvalidFunction);
        var formats = new List<FORMATETC> { OleDrag.Format(OleDrag.Descriptors, TYMED.TYMED_HGLOBAL), OleDrag.Format(OleDrag.Effect, TYMED.TYMED_HGLOBAL) };
        if (_entries.Any(entry => !entry.IsDirectory)) formats.Add(OleDrag.Format(OleDrag.Contents, TYMED.TYMED_ISTREAM));
        return new FormatEnumerator(formats);
    }

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => Marshal.ThrowExceptionForHR(OleDrag.InvalidMedium);
    public int GetCanonicalFormatEtc(ref FORMATETC format, out FORMATETC canonical) { canonical = format; canonical.ptd = 0; return 0x00040130; }
    public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release) => Marshal.ThrowExceptionForHR(OleDrag.InvalidFormat);
    public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection) { connection = 0; return unchecked((int)0x80040003); }
    public void DUnadvise(int connection) => Marshal.ThrowExceptionForHR(unchecked((int)0x80040003));
    public int EnumDAdvise(out IEnumSTATDATA enumerator) { enumerator = null!; return unchecked((int)0x80040003); }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class FormatEnumerator(IReadOnlyList<FORMATETC> formats, int position = 0) : IEnumFORMATETC
    {
        public int Next(int count, FORMATETC[] output, int[] fetched)
        {
            if (count < 0 || count > output.Length || (count != 1 && fetched is not { Length: > 0 }))
                return unchecked((int)0x80070057);
            var copied = Math.Min(count, formats.Count - position);
            for (int index = 0; index < copied; index++) output[index] = formats[position++];
            if (fetched is { Length: > 0 }) fetched[0] = copied;
            return copied == count ? 0 : 1;
        }
        public int Skip(int count)
        {
            if (count < 0) return unchecked((int)0x80070057);
            var skipped = Math.Min(count, formats.Count - position);
            position += skipped;
            return count == skipped ? 0 : 1;
        }
        public int Reset() { position = 0; return 0; }
        public void Clone(out IEnumFORMATETC copy) => copy = new FormatEnumerator(formats, position);
    }
}
