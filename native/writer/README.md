# Headless LTFS writer

The Windows x64 writer uses the pinned WinLtfs 1.2.0 source archive, Windows tape driver, and MinGW toolchain used by `native/headless`. The builds share the headless header shims. Each build compiles a private libltfs with its own media policy.

## Build and package

```powershell
.\native\writer\build.ps1 -MsysRoot C:\msys64
```

Use `-SourceZip` for an offline build with the same SHA-256-verified ZIP. The build uses MinGW64 GCC, autotools, `pkg-config`, libxml2, and ICU. Copy the complete `native/writer/out` directory under `writer/` in the installed application. It holds `ltexp-write.exe`, `libltfs.dll`, `libdriver-ltotape-win.dll`, their ICU, message bundle, and other runtime DLLs, and upstream license files. Keep this directory separate from the read-only helper because both private engines and driver DLLs have the same filenames. `-WithFileDriver` writes to `out-test`, which is for regression tests. The production helper accepts physical tape device names. Only the test helper accepts `file:<absolute fixture directory>` and simulator fault injection. The installer scripts check `--package-kind` and reject test runtimes before staging the writer.

## Process contract

```text
ltexp-write.exe --stdio --device <TapeN> --uuid <expected-volume-guid-D> --batch <batch-guid-D>
```

The process requires redirected binary stdin and stdout. Stderr carries diagnostics. The Windows driver opens and locks the device, and libltfs prevents medium removal while it owns the drive. The helper checks both LTFS labels, compares the UUID, reads the current index, and checks cartridge protection before enabling media writes. It rejects WORM media and ambiguous index tails. It accepts a complete index on the data partition even when its generation is newer than the index partition's copy. An unindexed suffix on the data partition is retained, and new data appends at the physical end. The writer does not perform automatic repair. No command exposes formatting, erase, or repartitioning. A Windows driver pass-through filter also blocks these operations.

Every request or response is a five-byte header followed by the declared body. The first byte is the opcode for requests and the status for replies. Bytes 1 through 4 contain the unsigned little-endian body size, capped at 16 MiB. Status `0` means success. Status `1` means the requested path is absent, `2` means insufficient space, and `3` means another error. Error bodies contain a signed 32-bit WinLtfs result. The initial success reply contains protocol byte `1`, 36 ASCII bytes for the validated UUID, the unsigned 32-bit current index generation, and the unsigned 32-bit LTFS block size.

Paths are UTF-8, NUL-terminated, and confined to `/LTEXP/<batch UUID in N format>/`. Each command must finish before the client sends the next. The helper holds one sequential read or staging stream at a time.

| Opcode | Request body | Success body |
| --- | --- | --- |
| `1` | empty | unsigned 64-bit data capacity in bytes |
| `2` | path | unsigned 64-bit file length |
| `3` | path to read | empty |
| `4` | absent path under `pending/` | empty |
| `5` | sequential write bytes | empty |
| `6` | unsigned 32-bit maximum read bytes | read bytes, empty at EOF |
| `7` | empty, closes the current stream | empty |
| `8` | closed staging path to flush | empty |
| `9` | replace flag byte, staged path, final path | empty |
| `10` | path to discard within the batch | empty |
| `11` | empty, explicitly synchronizes the index | commit evidence |
| `12` | empty, releases the drive | empty after release |

Publishing uses LTFS rename. The replace flag is allowed for `volume.json`. The discard operation applies to staged or incomplete payload paths, with the orchestrator responsible for identifying incomplete artifacts. Close and EOF release the device without syncing the current namespace. Startup failure exits `1` after reporting the failing phase and engine code. Invalid invocation exits `2`.

The commit reply is 32 bytes. Offsets `0`, `1`, `2`, and `3` contain the outcome, dirty-before flag, dirty-after flag, and index partition ID. The signed engine result starts at `4`. The 32-bit before and after generations start at `8` and `12`. The unsigned 64-bit index block starts at `16`. The count of successful index writes in this sync is a 32-bit field at `24`. The final four bytes are reserved and zero. Outcome `0` requires a successful index write with a clean generation advance. Outcome `1` means the prior observed index was already clean and still represents the namespace. Outcome `2` means the result is uncertain, including a zero return that leaves dirty state. Outcome `3` means sync reported an error. Outcomes `2` and `3` require reopening and reconciling against the readable index. Commit evidence is distinct from payload readback verification.

