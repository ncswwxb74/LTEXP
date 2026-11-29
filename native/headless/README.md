# LTEXP native read helper (M1)

`out/ltexp-headless.exe` is a Windows x64 helper built from the actual WinLtfs v1.2.0 Windows sources. Deploy the entire `out` directory together. The executable uses the adjacent `libltfs.dll` and selects the adjacent Windows LTO or filedebug backend by mode. The build checks the PE import trees for WinFsp and MSYS dependencies.

## Build and test

Use Windows PowerShell 7 and an MSYS2 MINGW64 toolchain. Install the build dependencies in a MINGW64 shell:

```bash
pacman -S --needed autoconf automake libtool make mingw-w64-x86_64-gcc mingw-w64-x86_64-libxml2 mingw-w64-x86_64-icu mingw-w64-x86_64-pkgconf
```

From PowerShell:

```powershell
Set-Location -LiteralPath C:\aiproj\LTEXP
& C:\aiproj\LTEXP\native\headless\build.ps1 -MsysRoot C:\msys64
& C:\aiproj\LTEXP\native\headless\regression.ps1
```

The build downloads and verifies the v1.2.0 source archive, applies exact-source edits in a dedicated Windows temp directory, builds the library and drivers, and stages the executable, runtime DLLs and upstream licenses. The source edits and FUSE declaration shim are local to this target. No FUSE frontend or FUSE option parser is used. The build prints the scratch directory for source and build diagnostics.

## Protocol 1

```text
C:\aiproj\LTEXP\native\headless\out\ltexp-headless.exe tape \\.\TAPE0
C:\aiproj\LTEXP\native\headless\out\ltexp-headless.exe file C:\fixtures\cartridge
```

Redirect both stdin and stdout to pipes. Drain stderr concurrently for libltfs diagnostics. For file mode use an existing absolute drive-letter path to a fixture directory representable in the system code page. The Windows adapter should hold its existing exclusive drive lease until the process exits, including while draining after cancellation.

Write one UTF-8 command per LF-terminated line. Tabs and newlines are reserved. Send commands sequentially and drain each complete response. Every stdout frame is a UTF-8 JSON header terminated by LF immediately followed by exactly `bytes` binary bytes. Read via the raw pipe so a buffered text decoder cannot consume payload bytes.

| Operation | Request | Response |
|---|---|---|
| Open / tape-info | Process arguments | `ready` with `status: "ok"`, `protocol: 1`, `uuid`, `generation`, `blockSize`, `cancelEvent` and `bytes: 0`. On startup failure, `open` carries `stage`, `status`, a numeric LTFS `code` where available and `bytes: 0`. |
| Stream index | `index` | Each `index_chunk` contains consecutive bytes from the selected on-media XML index. An `index` frame with `bytes: 0` terminates the stream. Publish or parse the accumulated index only after the terminal `ok`. Compare its UUID and generation with the handshake. |
| Read file range | `read<TAB>offset<TAB>length<TAB>/absolute/LTFS/path` | `read` contains the returned file bytes and `eof`. Offset and length are decimal nonnegative integers. Offset and offset plus length must fit signed 64-bit. Maximum length is 4 MiB. A range ending past logical EOF returns the available bytes. A zero-length request or one at or beyond EOF can return zero bytes. Paths use exact case-sensitive index names without following symlinks. |
| Release | `close` or EOF on stdin | `closed` is sent after cleanup. Exit code 0 confirms normal cleanup. |

The wire JSON encodes the event name as `"cancelEvent":"Local\\LTEXP.Headless.1234"`. After JSON decoding the Win32 event name is `Local\LTEXP.Headless.1234`. Open the manual-reset event and signal it with `SetEvent` or `EventWaitHandle.Set()`. Before `ready`, a same-session caller may derive the event name from the child PID and retry opening it while the child is alive. Cancellation ends the session. Drain stdout until the terminal frame and process exit. Active reads and index streams can emit a `cancelled` operation frame before `closed`. Startup cancellation emits an `open` terminal frame. The cancelled exit code is 3. Startup or lifecycle failure exits 1 and invalid invocation exits 2. A synchronous drive command may have to finish before cancellation is observed. During index streaming the caller must keep draining the pipe so a write can finish.

`closed` and ordinary `open` failure frames report `blockedWrites`, `indexWriteAttempts`, `releaseErrors`, `locateCalls` and `readRequests`. `locateCalls` counts calls to the selected backend's `locate` callback over the whole session, including startup, index and file reads. Internal SCSI retries and repositioning through other callbacks such as spacing are outside that count. `readRequests` counts logical `read` commands, including rejected ranges. A teardown with a write attempt or a release error reports `lifecycle_error`.

## Read-only lifecycle and validation

The helper loads labels and validates the current index through libltfs. Automatic index repair and mount-time cartridge memory updates are disabled. A cartridge that requires recovery can fail to open. File reads use libltfs extent reads without an I/O scheduler. The helper disables on-media access-time updates and avoids the index-sync/unmount path. Device cleanup unlocks removal, releases reservation and closes the owned handle without asking the frontend to rewind or dismount a filesystem. The backend table rejects media-write requests and the Windows pass-through wrapper permits only the selected read, movement, reservation and volatile drive-configuration opcodes. Windows requires read/write handle access for the pass-through transport. The filedebug build also suppresses its normal initialization write when the VCR record is missing.

The native regression creates a deterministic ustar fixture as two LTFS filedebug partitions. It compares complete TAR and selected member hashes, exact on-media index XML, reverse-ordered cross-extent reads, sparse reads above 4 GiB and empty and EOF responses. It signals the actual named event during index streaming, waits for closure, reopens the fixture and compares each fixture record hash. The canonical TAR SHA-256 is `c9d8e188ae0a6f30900a4d77badb26fd75ad6c826af69c74f3a09450ba62dedc`.

The clean build and fixture run on November 29, 2026 reported eight backend locate callbacks and six logical range requests for the normal session. The cancellation run reported four locate callbacks. Both sessions reported zero blocked media writes, zero index-write attempts and zero release errors. The fixture ran with the child PATH restricted to Windows System32.

Physical acceptance is skipped on this host because its tape device inventory is empty. Drive locking and SCSI behavior on physical media remain unverified.
