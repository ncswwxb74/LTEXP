# Managed tape writer integration

Reference `LTEXP.Archive.TapeWriting.csproj` and use `LTEXP.Archive.TapeWriting.NativeArchiveVolume`. It implements the existing `LTEXP.Archive.Writing.IArchiveVolume` on Windows and owns the native process through `IAsyncDisposable`.

```csharp
await using var volume = await NativeArchiveVolume.OpenAsync(
    writerExecutable, deviceName, expectedVolumeId, plan.BatchId,
    cancellationToken: cancellationToken);

var result = await ArchiveWriter.WriteAsync(plan, history, [volume],
    openSource, observeSource, cancellationToken);
```

Pass the absolute path to the packaged `writer/ltexp-write.exe`, a `TapeN` or Win32 tape device path, the UUID expected on that drive, and the batch ID from the plan. Hold the application's exclusive drive lease for the lifetime of the adapter, including disposal. The native helper also locks the device and prevents removal. Each adapter instance holds one device and one verified cartridge. For sequential swaps on one drive, the host supplies an `IArchiveVolume` proxy that disposes the current binding before swapping and opens a new binding with the next expected UUID. No swapping UI or drive provider is part of this adapter.

`GetAvailableBytesAsync` deducts a reserve that defaults to 128 MiB. Pass the reserve appropriate to the job and avoid applying it twice when using the returned value as a planning budget. `LastCommitEvidence` exposes the WinLtfs result, before and after generation and dirty flags, index position, and successful write count. `CommitAsync` maps verified outcomes into `VolumeCommit`. An uncertain result requires a fresh session and index reconciliation before additional work. The caller can read published payloads back through `OpenReadAsync` and compare their content hashes separately.

A volume supports one stream at a time. Finish disposing the stream before issuing volume operations. Async staging writes use a bounded, block-aligned buffer. Cancellation is checked before a native request starts. Once a request is sent, the adapter waits for its reply to preserve framing and determine whether a mutation took effect. Wait for `DisposeAsync` before giving the drive to another operation.

## Offline regression

```powershell
.\native\writer\build.ps1 -MsysRoot C:\msys64 -WithFileDriver
& 'C:\Users\mbp\.dotnet\dotnet.exe' run -c Release `
  --project archive/TapeWriting/Tests/LTEXP.Archive.TapeWriting.Tests.csproj -- `
  (Resolve-Path native/writer/out-test/ltexp-write.exe).Path `
  (Resolve-Path native/headless/out/ltexp-headless.exe).Path
```

The regression creates LTFS labels and indexes in a Windows temporary directory. It exercises the pinned libltfs using the real filedebug plugin. Simulator fault injection covers the no-space and dirty-skipped-index paths. When given the reader path, it also opens the same fixture in a fresh native read-only process after the writer exits. It verifies the committed UUID and generation from the on-media index, compares loose-file bytes and a TAR member range, and checks that the reader leaves every fixture record unchanged. Physical-drive acceptance is tracked separately.

