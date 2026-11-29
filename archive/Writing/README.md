# Archive writer

Reference `LTEXP.Archive.Writing.csproj` from a .NET 8 CLI. Use the `BackupPlan` and `BackupHistory` from `LTEXP.Archive.Planning`. The CLI supplies one adapter per selected volume, an opener for source data streams, and a final source observation.

```csharp
using LTEXP.Archive.Planning;
using LTEXP.Archive.Writing;

IArchiveVolume[] volumes =
[
    new DirectoryArchiveVolume(volumeId, volumeDirectory, reservedBytes: 8 * 1024 * 1024)
];

ArchiveWriteResult result = await ArchiveWriter.WriteAsync(
    plan, history, volumes,
    (entry, stream, ct) => source.OpenPlannedStreamAsync(entry.Path, stream.Name, ct),
    ct => source.ObservePlanEntriesAsync(ct),
    cancellationToken);

BackupManifest manifest = result.Manifest;
CompletedBackup verified = result.Backup;
```

The `source` calls stand for the CLI's source provider. The opener should validate the source identity and metadata around the read. It returns one stream at byte zero, and the writer closes it. The final observer can return freshly scanned planning entries or return the original entries after the scanner independently validates that snapshot. In the shared Windows CLI, those callbacks correspond to `WindowsSourceScanner.OpenStream` and `ValidateSnapshot`. The writer hashes every copied stream, enforces the planned length and any planned SHA-256, and updates the in-memory history after verifying the completion commit. The CLI owns persistence of completed history.

## Restart and volume handling

- Retain the batch ID, original source observation, planning inputs, and original volume order. Recreate the same plan from those inputs on restart. Preserve the original planning budgets if the planner used them to choose package boundaries. New live capacities and added volumes go to the writer through the adapters. Append additional volumes to the original adapter list when `ArchiveNeedsVolumeException` is returned.
- Each participating volume stores a plan binding and a cumulative `volume.json` receipt under `/LTEXP/<batchId>/`. The writer publishes payloads only after their staged files are flushed, closed, and length-checked. It confirms the index after each TAR package or loose-file group. A valid volume receipt records the exact committed prefix and lets restart skip those payloads.
- An interrupted package or loose-file group can leave staging files or published payloads outside a verified receipt. On retry, the writer discards the affected unit's artifacts on the destination before streaming that unit again. If capacity runs out mid-unit, the incomplete files can remain identifiable on the old volume, and the writer retries the entire unit on the next volume. Ensure the current plan keeps the same unit boundaries across restarts.
- The completion volume contains the entire `manifest.json` and its `complete.json` marker. The marker binds the manifest and each participating volume receipt by SHA-256 and index generation. The full manifest preserves empty directories, link records, file times, alternate stream mappings, and historical references. Portable TAR packages contain the planned data members. Empty directories, links, and full Windows metadata are reconstructed from the manifest.
- Reconciliation verifies metadata bytes and indexed payload lengths. Stream hashes support content verification during restore or a separate readback. An already verified completion can be imported into local history without rereading the source. The volume order prefix is checked wherever an on-volume binding exists. The caller needs to retain volumes and their identities even when a particular volume has no committed units.

`DirectoryArchiveVolume` persists a volume UUID and a synthetic index generation for offline exercises. An optional byte quota limits the reported payload space. `reservedBytes` withholds space for cumulative receipts, final metadata, and backend overhead. Use disjoint source, catalog, and volume directories and give the writer exclusive access to the batch namespace. The directory adapter models process restart and atomic publication with the local filesystem. Hardware durability and real index-generation evidence are responsibilities of a physical `IArchiveVolume` implementation.

## Offline check

```powershell
& 'C:\Users\mbp\.dotnet\dotnet.exe' run --project 'C:\aiproj\LTEXP\tests\Writing\LTEXP.Archive.Writing.Tests.csproj' -p:RestoreSources= -p:NuGetAudit=false
```
