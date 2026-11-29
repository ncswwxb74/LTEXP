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

## Browse and copy

- Import LTFS XML into **Offline library**, open a backup manifest or `.ltexp-record`, or choose **Open history** to browse completion records. LTFS XML snapshots are copied to `%LOCALAPPDATA%\LTEXP\Indexes`.
- Select files and folders and use **Drag to Explorer** to copy them as virtual files. Choose directory-backed volumes or physical tape under **Restore media**. Imported LTFS XML uses the configured tape device and its recorded volume UUID and generation.
- To restore inside LTEXP, drop a local empty folder onto **Restore target** or pick one. Open the manifest and use **Drag to restore target**. **Add to restore** opens the job form with editable selection paths.
- Explorer copies the primary file stream. The staging cache budgets 8 GiB of file payloads per transfer. Manifest-based tape recovery reserves room for its temporary copy, leaving up to 4 GiB per requested file. Use a restore job for larger files or to recover alternate streams.

## Queue and resume jobs

- Drop original files and folders onto a plan or backup form or use the selection pickers. LTEXP previews one scope per Windows drive or share and queues one job per scope. Each job passes a common ancestor and relative paths to the CLI. The CLI needs a history directory and archive volumes outside the source ancestor.
- Backup, restore, verify and physical tape jobs are available in **Archive jobs**. Jobs run serially in the window. Select a job for its output or to cancel it. The queue and its last 500 lines per job are held for the session.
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
