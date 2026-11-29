# Windows archive source API

Reference `LTEXP.Archive.Sources.csproj` and import `LTEXP.Archive.Sources`. Both preview and writing use the scan result from `WindowsSourceScanner`.

```csharp
var scanner = new WindowsSourceScanner();
SourceScanResult scan = scanner.Scan(rootPath, SourceScanMode.Strict, cancellationToken);
// Keep the original SourceEntry and SourceDataStream when mapping to planning records.
ValueTask<Stream> OpenArchiveSource(SourceEntry entry, SourceDataStream dataStream, CancellationToken token) =>
    scanner.OpenStream(scan, entry, dataStream, token);
```

- `Scan` takes an absolute Windows drive or UNC share directory, optionally using an extended-length prefix. It returns the normalized extended root path, the scan mode, the entries in ordinal depth-first order, and issues. The selected directory uses the empty relative path. Child paths preserve their case and use `/`. Invalid root syntax, a root that cannot be opened, or a reparse point at or above the selected root throws. Below the selected root, issues identify paths with unsafe names, observation failures, changes during scanning, or skipped hard links. The result can be partial. A caller that needs a complete backup must handle issues before planning or committing it.
- Pass `selection:` as root-relative paths with `/` separators and the original Windows spelling. `null` and `[""]` select the whole root. An empty list is rejected. Selecting a directory includes its subtree. Ancestors of selected paths are recorded without listing their unrelated children. `SourceScanResult.Selection` retains the canonical selection for `ValidateSnapshot`. Selected paths that cannot be opened or that require traversing a reparse point are reported in `Issues`. Ancestor-only directories keep their observed times for the manifest, but unrelated sibling changes to the ancestor write and change times do not invalidate the selection.
- `SourceEntry` preserves file attributes, four raw UTC Windows FILETIME values, 64-bit volume serial and 128-bit file ID, link count, and data stream metadata. File size is the length of the unnamed stream, whose name is `""`. Named streams carry just their name and exact length, including named streams on directories. Quick scans leave SHA-256 null. Strict scans hash eligible streams and return lowercase hexadecimal SHA-256. A non-directory entry with a link count greater than one is skipped and each affected selected path receives an issue, even if the other links lie outside the selection.
- A reparse point is a leaf with its raw reparse buffer and tag. For symbolic links (`0xA000000C`) and junctions (`0xA0000003`), it also has the decoded substitute and print name and a relative-target flag. Reparse points are represented as metadata only. The scanner opens relative to directory handles and refuses to traverse a reparse point. Drive and UNC share anchors are resolved by Windows.
- `OpenStream` takes the original `SourceEntry` and its `SourceDataStream`. It returns a forward-only stream that the caller disposes. A complete read verifies expected length, the scanned metadata and stream inventory, and the SHA-256 when present. It verifies before the last successful read returns. For a zero-length stream, verification occurs in `OpenStream`. Early disposal releases handles. Cancellation can be supplied when opening or when reading asynchronously. Use one reader per stream. `SourceChangedException` can be thrown by either open or read, and the caller should discard any staged output for that stream. `CopyStream` exposes the same checks through a synchronous copy and returns the observed lowercase SHA-256. It leaves the destination open and propagates destination I/O errors.
- `ValidateEntry` reopens a specific source entry and compares its metadata, reparse data and stream inventory. Strict mode also rereads its eligible streams. `ValidateSnapshot` rescans in the original mode and verifies the complete selected tree, including additions, removals and entries with historical references. It reports the first discrepancy as `SourceChangedException`. Access time is recorded but excluded from change detection because reading the source can update it. These checks use live filesystem observations. Quick mode can miss equal-length changes with matching metadata, and neither mode supplies a filesystem-wide atomic snapshot.

The offline tests run on Windows with local NTFS fixtures.

```powershell
& C:\Users\mbp\.dotnet\dotnet.exe run --project C:\aiproj\LTEXP\tests\Sources\LTEXP.Sources.Tests.csproj -c Release
```

