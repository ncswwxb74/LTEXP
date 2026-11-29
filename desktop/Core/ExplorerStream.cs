using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace LTEXP.Desktop.Core;

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class ExplorerStream(DragEntry entry, ExplorerCache cache, Action<Exception> failure, long position = 0) : IOleReadStream
{
    private const int InvalidPointer = unchecked((int)0x80030009);
    private const int Canceled = unchecked((int)0x800704C7);
    private const int ReadFault = unchecked((int)0x8003001E);
    private readonly object _positionLock = new();

    public int Read(nint buffer, int count, nint read)
    {
        if (read != 0) Marshal.WriteInt32(read, 0);
        if (count < 0 || (count > 0 && buffer == 0)) return InvalidPointer;
        if (count == 0) return 0;
        lock (_positionLock)
        {
            byte[] bytes = ArrayPool<byte>.Shared.Rent(Math.Min(count, 128 * 1024));
            int total = 0;
            try
            {
                while (total < count)
                {
                    int length = WaitForRead(cache.ReadAsync(entry, position, bytes, Math.Min(count - total, 128 * 1024)));
                    if (length == 0) break;
                    Marshal.Copy(bytes, 0, buffer + total, length);
                    total += length;
                    position += length;
                }
                return total == count ? 0 : 1; // S_FALSE at EOF.
            }
            catch (OperationCanceledException) { return Canceled; }
            catch (Exception error) { failure(error); return ReadFault; }
            finally
            {
                if (read != 0) Marshal.WriteInt32(read, total);
                ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
            }
        }
    }

    private static int WaitForRead(Task<int> task)
    {
        // A synchronous Shell target can read on the WinUI STA. Pump COM and window
        // messages while waiting so the operator can respond to a tape prompt.
        if (!task.IsCompleted && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            var handle = ((IAsyncResult)task).AsyncWaitHandle.SafeWaitHandle;
            Marshal.ThrowExceptionForHR(CoWaitForMultipleHandles(0x18, uint.MaxValue,
                1, [handle.DangerousGetHandle()], out _));
            GC.KeepAlive(handle);
        }
        return task.GetAwaiter().GetResult();
    }

    [DllImport("ole32.dll")]
    private static extern int CoWaitForMultipleHandles(uint flags, uint timeout, uint count, nint[] handles, out uint index);

    public int Seek(long offset, int origin, nint newPosition)
    {
        lock (_positionLock)
        {
            try
            {
                long next = origin switch { 0 => offset, 1 => checked(position + offset), 2 => checked(entry.Size + offset), _ => -1 };
                if (next < 0) return OleDrag.InvalidFunction;
                position = next;
                if (newPosition != 0) Marshal.WriteInt64(newPosition, position);
                return 0;
            }
            catch (OverflowException) { return OleDrag.InvalidFunction; }
        }
    }

    public int CopyTo(nint target, long count, nint read, nint written)
    {
        if (read != 0) Marshal.WriteInt64(read, 0);
        if (written != 0) Marshal.WriteInt64(written, 0);
        if (target == 0 || count < 0) return OleDrag.InvalidFunction;
        if (count == 0) return 0;
        // IStream::Write is slot 4. Keep the caller-owned pointer borrowed for this call.
        var write = Marshal.GetDelegateForFunctionPointer<WriteStream>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(target), 4 * IntPtr.Size));
        var block = Marshal.AllocCoTaskMem(128 * 1024 + 4);
        var actual = block + 128 * 1024;
        long totalRead = 0, totalWritten = 0;
        try
        {
            while (totalRead < count)
            {
                int status = Read(block, (int)Math.Min(count - totalRead, 128 * 1024), actual);
                var bytes = Marshal.ReadInt32(actual);
                totalRead += bytes;
                if (status < 0) return status;
                if (bytes == 0) break;
                Marshal.WriteInt32(actual, 0);
                int result = write(target, block, bytes, actual);
                int accepted = Marshal.ReadInt32(actual);
                totalWritten += accepted;
                if (result < 0) return result;
                if (accepted != bytes) return unchecked((int)0x8003001D); // STG_E_WRITEFAULT
                if (status == 1) break;
            }
            return totalRead == count ? 0 : 1;
        }
        finally
        {
            if (read != 0) Marshal.WriteInt64(read, totalRead);
            if (written != 0) Marshal.WriteInt64(written, totalWritten);
            Marshal.FreeCoTaskMem(block);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int WriteStream(nint self, nint buffer, int count, nint written);

    public int Stat(out STATSTG stat, int flags)
    {
        stat = new STATSTG { type = 2, cbSize = entry.Size, pwcsName = (flags & 1) == 0 ? entry.ShellName : null! };
        if (entry.Times is { } times)
        {
            stat.ctime = FileTime(times.Created);
            stat.mtime = FileTime(times.Modified);
            stat.atime = FileTime(times.Accessed);
        }
        return 0;
    }

    private static FILETIME FileTime(long time) => new() { dwHighDateTime = (int)(time >> 32), dwLowDateTime = (int)time };

    public int Clone(out IOleReadStream copy)
    {
        lock (_positionLock) copy = new ExplorerStream(entry, cache, failure, position);
        return 0;
    }
    public int Write(nint buffer, int count, nint written)
    {
        if (written != 0) Marshal.WriteInt32(written, 0);
        return OleDrag.AccessDenied;
    }
    public int SetSize(long size) => OleDrag.AccessDenied;
    public int Commit(int flags) => OleDrag.AccessDenied;
    public int Revert() => OleDrag.AccessDenied;
    public int LockRegion(long offset, long length, int type) => OleDrag.InvalidFunction;
    public int UnlockRegion(long offset, long length, int type) => OleDrag.InvalidFunction;
}
