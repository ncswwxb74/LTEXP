using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using LTEXP.Desktop.Core;

// Exercises the Windows Shell filesystem drop target without moving the desktop pointer.
internal static class ShellDropTest
{
    internal static Task Run(string destination, ExplorerDataObject data)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Drop(destination, data); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static void Drop(string destination, ExplorerDataObject data)
    {
        Marshal.ThrowExceptionForHR(OleInitialize(0));
        try
        {
            var itemId = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(destination, 0, ref itemId, out var item));
            try
            {
                var handler = new Guid("3981E225-F559-11D3-8E3A-00C04F6837D5"); // BHID_SFUIObject
                var targetId = typeof(IDropTarget).GUID;
                Marshal.ThrowExceptionForHR(item.BindToHandler(0, ref handler, ref targetId, out var target));
                try
                {
                    uint effect = OleDrag.Copy;
                    Marshal.ThrowExceptionForHR(target.DragEnter(data, 1, default, ref effect));
                    if (effect != OleDrag.Copy) throw new InvalidOperationException($"Shell rejected the virtual files ({effect}).");
                    effect = OleDrag.Copy;
                    Marshal.ThrowExceptionForHR(target.Drop(data, 0, default, ref effect));
                    var completed = data.CompleteDrag(OleDrag.Drop, effect);
                    if (!completed.IsCompleted)
                    {
                        var handle = ((IAsyncResult)completed).AsyncWaitHandle.SafeWaitHandle;
                        Marshal.ThrowExceptionForHR(CoWaitForMultipleHandles(0x18, 20_000, 1, [handle.DangerousGetHandle()], out _));
                        GC.KeepAlive(handle);
                    }
                    var result = completed.GetAwaiter().GetResult();
                    Marshal.ThrowExceptionForHR(result.Status);
                    if (result.Effect != OleDrag.Copy) throw new InvalidOperationException($"Unexpected Shell copy effect {result.Effect}.");
                }
                finally { Marshal.FinalReleaseComObject(target); }
            }
            finally { Marshal.FinalReleaseComObject(item); }
        }
        finally { OleUninitialize(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Point { private readonly int X, Y; }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint context, ref Guid handler, ref Guid iid, out IDropTarget target);
    }

    [ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTarget
    {
        [PreserveSig] int DragEnter(IDataObject data, uint keys, Point point, ref uint effect);
        [PreserveSig] int DragOver(uint keys, Point point, ref uint effect);
        [PreserveSig] int DragLeave();
        [PreserveSig] int Drop(IDataObject data, uint keys, Point point, ref uint effect);
    }

    [DllImport("ole32.dll")] private static extern int OleInitialize(nint reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")]
    private static extern int CoWaitForMultipleHandles(uint flags, uint timeout, uint count, nint[] handles, out uint index);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out IShellItem shellItem);
}
