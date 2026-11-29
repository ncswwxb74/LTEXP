# Native tape CLI contract

The archive CLI starts `headless/ltexp-headless.exe` relative to its executable directory. `LTEXP_HEADLESS_EXE` can override the helper path for a development build. The CLI accepts `TAPE0` or `\\.\TAPE0` and passes the Win32 device spelling to the helper. Each command uses one read-only session and validates the helper's ready identity against the index from that session.

```text
LTEXP.Archive tape-info --device TAPE0
LTEXP.Archive tape-read --device TAPE0 --path /batch/pack.tar --output C:\restore\pack.tar
LTEXP.Archive tape-restore --device TAPE0 --ranges C:\jobs\ranges.json --destination C:\restore
```

`tape-info` reports `device`, `volumeUuid`, `generation`, `blockSize`, and `fileCount` as JSON. `tape-read` exports a single complete LTFS file. Its output's parent must exist. `tape-restore` restores selected uncompressed member payload ranges from one volume. It creates any needed destination directories. Both commands preserve existing files and report per-file SHA-256, output size, and adapter read counters as JSON. Aggregate counters are decimal strings.

A ranges file uses this shape.

```json
{
  "volumeUuid": "88b0f469-2f38-4d48-99be-3247a661d3a4",
  "generation": 7,
  "ranges": [
    {
      "path": "/batch/pack.tar",
      "offset": 5368709120,
      "length": 4096,
      "output": "notes/member.txt",
      "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      "fileUid": 42
    }
  ]
}
```

- `volumeUuid` is required. When supplied, `generation` must match the current index exactly. Omit it to use the current index for that volume.
- Each entry requires an absolute case-sensitive LTFS `path`, nonnegative `offset` and `length` as 64-bit JSON integers, and a relative `output` using `/` separators. For TAR, use the member payload offset and length from the archive manifest. `sha256` and `fileUid` are optional checks against the intended payload and LTFS file.
- The CLI rejects Windows name collisions, traversal, and reparse points in destination paths. Directories created for a job can remain after a failure. The restore executor stages and hashes files before publication. A later helper close failure is reported as a command failure and can leave already-published outputs.
- The helper protocol sends newline-delimited JSON headers followed by the exact number of announced payload bytes. The CLI requests the index once and then submits logical range reads in the planner's physical order. Ctrl+C or the CLI's `cancel` input signal the helper's Windows cancellation event. The CLI checks its cleanup report and exit status. It terminates an unresponsive child after waiting for cooperative cleanup.

Run the offline harness with the supplied SDK.

```powershell
& 'C:\Users\mbp\.dotnet\dotnet.exe' run --project 'C:\aiproj\LTEXP\tests\TapeCli\LTEXP.TapeCli.Tests.csproj' -c Release
```

## Resume a committed manifest across volumes

```text
LTEXP.Archive tape-recover --manifest FILE --history DIR --device TAPE0 --destination DIR [--select relative/path ...]
```

Pass the same manifest, history, destination, and effective selection after each tape swap. Each invocation handles at most the currently inserted volume. JSON `status` is `awaiting-volume` or `complete`. `pendingVolumeUuids` identifies the remaining tapes. `insertedVolumeUuid` identifies any tape checked during the invocation. The two payload byte counters are decimal strings for the bytes written during that invocation.

The destination must initially be missing or empty. While recovery runs, the files and their NTFS alternate streams live in the hidden sibling directory named `<destination>.ltexp-tape-recover`. This contains a `tree` directory that holds the actual output files. Their file identities survive the final same-volume rename. The sibling directory retains the job identity and checkpoints after publication. The command checks recorded file identities, change timestamps, and stream lengths on resume. It rechecks the hash of an uncertain stream and rereads it from tape if needed. The final metadata pass uses the same Windows restore routines as directory recovery.
