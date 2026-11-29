# M1 restore library

`LTEXP.Restore.csproj` targets .NET 8 and has no package dependencies. The library handles one LTFS volume and index generation per plan.

## CLI integration

Add a project reference to `archive/Restore/LTEXP.Restore.csproj`. Supply the volume label and full index XML as readable streams positioned at the start. The parser keeps the streams open. The native session or its adapter supplies the current full index. If the volume has incremental indexes, resolve the chain before supplying the snapshot.

```csharp
using LTEXP.Restore;

var catalogLabel = LtfsXml.ParseLabel(catalogLabelXml);
var catalog = LtfsXml.ParseIndex(catalogIndexXml, catalogLabel);
var preview = RestorePlanner.Build(catalog,
[
    new("whole", "/batch/pack.tar", ExpectedSha256: packSha256),
    new("member", "/batch/pack.tar", memberDataOffset, memberLength, memberSha256, packUid),
], new RestorePlanOptions(MaxGapBytes: 0));

var currentLabel = LtfsXml.ParseLabel(sessionLabelXml);
var currentIndex = LtfsXml.ParseIndex(sessionFullIndexXml, currentLabel);
var plan = RestorePlanner.Rebind(preview, currentIndex);
var result = await RestoreExecutor.ExecuteAsync(plan, reader,
    new Dictionary<string, string> { ["whole"] = tarDestination, ["member"] = memberDestination },
    cancellationToken: cancellationToken);
```

- Inputs to `RestoreRequest` are a unique output ID, a case-sensitive absolute LTFS path with `/` separators, an optional logical byte offset and length, optional SHA-256 hex, and optional source UID. Omit length to read through EOF. Whole export and member restore use the same API. For TAR members, supply the data offset and payload length from the manifest or another TAR-aware component. Parse them as `long`. File UIDs and physical block numbers use `ulong`.
- A preview can expose `plan.Outputs` for lengths and sparse ranges and `plan.Reads` for physical start, LTFS logical source range, output slices, and discarded-byte estimates. The planner sorts by partition, block, and intra-block byte offset. Consecutive pieces from the same extent can share a read. A positive `MaxGapBytes` permits that many discarded bytes per gap. Shared physical regions across distinct extent mappings can cause head movement even with sorted starts.
- Rebinding checks the volume UUID, block size, and generation. For a newer index it resolves the package by its prior UID, follows renames, checks logical source length, and recalculates positions. Use the expected digest to catch same-length content changes. A newer generation without a prior UID fails closed.
- Implement `IRestoreRangeReader` over the open read-only helper session. Its `Version` should be a local snapshot from that session. Read the supplied logical LTFS path, 64-bit offset, and at most `destination.Length` bytes. Copy exactly the reported bytes into the provided memory before completing the call. Positive short reads continue from the next byte. Return zero only for EOF and propagate actual I/O failures and cancellation. The CLI owns opening, canceling, and releasing the session, and should keep it bound to the same snapshot through restore.
- Map each output ID to a trusted host path in an existing directory. Apply the CLI's own root containment and naming rules when deriving destinations from a manifest. The executor compares normalized path strings for collisions. Filesystem aliases through junctions or other links are the caller's responsibility. Existing files are preserved by default. `Overwrite: true` enables replacement.
- The executor uses one configurable payload buffer (256 KiB by default, capped at 8 MiB) and one open staging file at a time. It writes sparse zeros explicitly, so target disk usage can reach the full output length. It hashes each staged output in logical order and publishes only after all outputs pass size and hash checks. Each output is moved individually. On a publication failure, `Exception.Data["RestorePublishedDestinations"]` lists any already-published paths. Cleanup failures are available in `Exception.Data["RestoreCleanupErrors"]`.
- `RestoreResult` includes the output digests, successful reader calls, source bytes, and discarded source bytes. The aggregate counters use `UInt128`. These counters describe calls to the adapter and bytes returned by it. Actual tape positioning and physical transfer measurements belong to the helper.

## Offline verification

Run from `C:\aiproj\LTEXP`:

```powershell
& 'C:\Users\mbp\.dotnet\dotnet.exe' run --project 'C:\aiproj\LTEXP\tests\Restore\LTEXP.Restore.Tests.csproj' -c Release
```

The console test harness uses synthetic LTFS label and index XML, a fake range reader, generated PAX TAR contents, and Windows temporary output files. Coverage includes partition ordering, XML extents recorded out of order, multi-extent scatter writes, >4 GiB source offsets, sparse ranges, empty outputs, short reads, premature EOF, digest mismatch, stale sessions, and cancellation. Tape positioning and native session behavior require hardware acceptance.
