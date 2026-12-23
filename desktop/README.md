# LTEXP Desktop

LTEXP is an unpackaged x64 WinUI app. It browses LTFS XML, backup manifests and completion receipts offline. It runs archive jobs through the sibling `LTEXP.Archive.exe`.

## Build and run

From `C:\aiproj\LTEXP` in PowerShell:

```powershell
$dotnet = 'C:\Users\mbp\.dotnet\dotnet.exe'
& $dotnet build .\desktop\LTEXP.Desktop.csproj -c Release -p:Platform=x64
$app = '.\desktop\bin\x64\Release\net8.0-windows10.0.19041.0\win-x64'
& "$app\LTEXP.exe"
```

Deploy `LTEXP.Archive.exe` and its dependencies alongside `LTEXP.exe`. Physical tape operations require the CLI's native tape backend and the corresponding device permissions.

## Dual-pane window

LTEXP opens the live dual-pane window by default. Use `--ui-preview` for the simulated demo and `--legacy-ui` for the previous archive and Explorer virtual-file tools.

- Use **Drives → Read inserted tape** to confirm the LTFS volume. **Import completed batches from tape** adds verified completion records to the local backup history.
- Set the history directory, backup mode, archive layout and optional readback in **Settings**. In **Files**, choose a source folder or enter its path. With **New backup** open on the right, drag a selection from the left and choose **Execute**. A full volume pauses the queue until the next cartridge is identified.
- Use **Backup catalog** to open a completed batch. Drag a selection to an empty source-side directory to queue recovery. Recovery preserves manifest-relative paths and uses resumable state on the target disk. **Verify batch** runs readback separately.
- The tape bars use indexed LTFS block ranges on the last inspected tape. Write locations are assigned by LTFS during execution. Physical wraps, motion counts and remaining capacity are not available in this window. Direct Explorer drag-out is not connected in the dual-pane window.

Startup requests administrator rights for access to physical tape devices. On the dual-pane Drives page, insert a cartridge and select **Load and read LTFS index**. If an LTFS session fails to open, check **Logs** for native diagnostics. The elevated window can use its built-in file panes and folder picker. Dragging from a standard, unelevated Explorer window into LTEXP is subject to Windows integrity-level restrictions.

The folder icon beside the left address opens the Windows source folder picker. The folder icon beside the right address opens completed backup records, including a **Verify batch** action for the selected record. Verification queues a tape readback; it does not write or restore files. Set the local backup history folder under **Settings → Archive settings**. History may share a common ancestor with a partial selection, but may not overlap any selected subtree. For a whole-drive backup, select a history folder on another drive.

**Eject** requests a Windows tape unload. **Format…** uses the isolated LTFS formatter from the `format` directory. It destroys existing data, only passes force when explicitly checked, and reads the new LTFS index after a successful formatter exit. Never use an in-use drive or valuable cartridge to test this feature.

## Browse and copy in the legacy window

- **Files** opens to an archive and folder tree on the left and a sortable details list on the right. Use the address bar, Back, Forward, and Up to navigate. Search covers paths in the selected archive. The language button in the title bar offers System default, English, and Simplified Chinese. Restart LTEXP to apply changes.

- Import LTFS XML into **Files → Open**, open a backup manifest or `.ltexp-record`, or choose **Open backup history** to browse completion records. LTFS XML snapshots are copied to `%LOCALAPPDATA%\LTEXP\Indexes`.
- Select files and folders and use **Drag to Explorer** to copy them as virtual files. Choose directory-backed volumes or physical tape under **Restore media**. Imported LTFS XML uses the configured tape device and its recorded volume UUID and generation.
- To restore inside LTEXP, drop a local empty folder onto **Restore target** or pick one. Open the manifest and use **Drag to restore target**. **Prepare restore** opens the job form with editable selection paths.
- Explorer copies the primary file stream. The staging cache budgets 8 GiB of file payloads per transfer. Manifest-based tape recovery reserves room for its temporary copy, leaving up to 4 GiB per requested file. Use a restore job for larger files or to recover alternate streams.

## Queue and resume jobs

- Drop original files and folders onto a plan or backup form or use the selection pickers. LTEXP previews one scope per Windows drive or share and queues one job per scope. Each job passes a common ancestor and relative paths to the CLI. The CLI needs a history directory and archive volumes outside the source ancestor.
- Backup, restore, verify and physical tape jobs are available in **Jobs**. Jobs run serially in the window. Select a job for its output or to cancel it. The queue and its last 500 lines per job are held for the session.
- **Awaiting volume** offers **Resume**. For tape backup, enter the next cartridge UUID to continue the original batch. For tape recovery or verification, insert a listed cartridge and resume the same job.
- **Import completed batches from tape** reads completion records from the inserted tape into the chosen history directory and opens the offline library. The optional batch UUID restricts the import.
- **已备份 (Backed up)** reflects a completed backup. **已回读校验 (Readback verified)** counts files whose current version has matching receipts for all streams. Set a history directory when verifying to save the receipts.

## Tests

```powershell
$dotnet = 'C:\Users\mbp\.dotnet\dotnet.exe'
$fixture = Join-Path $PWD 'desktop\tests\Fixture\bin\Debug\net8.0'
& $dotnet run --project .\desktop\tests\Desktop.Tests.csproj -- $fixture
```

The fixture tests the command adapter, cancellation, native stream calls, cache eviction, and a copy into the Windows Shell filesystem drop target. To include the directory-backed CLI round trip, pass the real executable's directory as the second test argument.
