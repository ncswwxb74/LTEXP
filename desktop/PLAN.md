# LTEXP Desktop · M5 implementation

## Entry and catalog

- Build `LTEXP.exe` as an unpackaged x64 WinUI 3 app. Deploy `LTEXP.Archive.exe` and its dependencies beside it.
- Browse imported LTFS snapshots, backup manifests and completion receipts. Match readback receipts to the completion marker and to every stream of the current file version before marking it verified.

## Job workflow

- Preview drag-in selections by filesystem root and run one scoped plan or backup per root using the original paths. Directory-backed and physical tape jobs share the queue and CLI adapter.
- Preserve tape backup batch identity when switching media. Show waiting jobs in the queue and resume the same job with the required media. Import tape completion records into local history and open the resulting catalog.
- Stream stdout and stderr. Cancel over redirected stdin with `cancel` followed by EOF, allowing 15 seconds for cleanup before terminating a stuck process tree.

## Explorer transfer

- Advertise `FileGroupDescriptorW` and indexed `FileContents` streams through Win32 OLE. Keep descriptor indexes stable for nested files and empty directories. Retain the transfer until the Shell finishes or the operator cancels.
- Stage file data through the requested-path CLI operation on first read. Evict inactive staged data within the cache budget. Open streams can re-stage a file after eviction. Use a per-file tape range for imported LTFS indexes or the manifest recovery path for tape backups.

## Verification

- Build and launch the x64 Release desktop. Test OLE descriptors and stream indexes, actual Windows Shell drop-target writes, reverse-order reads, eviction, cancellation, and transfer cleanup.
- Run a scoped directory-media backup, verify, and restore against the real CLI. Exercise tape command and media state contracts without opening a physical device.
