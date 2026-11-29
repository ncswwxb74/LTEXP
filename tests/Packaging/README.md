# LTEXP preview packaging

Run `installer\pack-preview.ps1` with PowerShell 7. It selects the newest complete desktop and archive CLI publication directly under `artifacts` by default. Use `-PublishDirectory` to pin a particular publication. The helper defaults are `native\headless\out` and `native\writer\out`. Use production helper builds for preview distribution.

A complete publication includes the self-contained Windows x64 desktop, Windows App SDK and .NET runtime files, and the Windows x64 archive CLI. The reader and writer each carry their own libltfs, drivers and runtime DLLs in separate directories because their libltfs builds have different behavior. The compiled installer runs per user and has its own LTEXP install path and AppId. Both applications can have independent registrations.

```powershell
Set-Location -LiteralPath C:\aiproj\LTEXP
$package = & C:\aiproj\LTEXP\installer\pack-preview.ps1 -Iscc $iscc
& C:\aiproj\LTEXP\tests\Packaging\Verify-Preview.ps1 `
    -Installer $package.Installer -Manifest $package.Manifest -Innounp $innounp
```

`$iscc` is the absolute path to Inno Setup 6 ISCC.exe. The script can also discover ISCC on PATH or in the standard Inno Setup 6 program directory. `$innounp` is the absolute path to an Innounp version that supports the compiler's setup format. For the local validation, the signed Inno Setup 6.7.4 distribution was extracted with Innounp 2.71.4 to obtain the compiler in a disposable tool directory.

The verifier checks the setup SHA-256 and extracts the payload into a fresh temporary directory. It checks each file's length and hash, launches the extracted archive CLI with System32 on PATH, and compares the extracted setup's LTEXP identity and the LTEXP and LTOG uninstall registry snapshots. Actual setup and uninstaller execution are outside this extraction check.

Use an interactive Windows desktop for the GUI launch regression. Set `$publishDirectory` to the existing publication used to make the preview package. Pass `-GuiPublishDirectory` to check both that publication and the extracted payload after payload verification.

```powershell
& C:\aiproj\LTEXP\tests\Packaging\Verify-Preview.ps1 `
    -Installer $package.Installer -Manifest $package.Manifest -Innounp $innounp `
    -GuiPublishDirectory $publishDirectory
```

For a standalone check of an existing publication, run the same probe directly.

```powershell
& C:\aiproj\LTEXP\tests\Packaging\Verify-GuiLaunch.ps1 -AppDirectory $publishDirectory
```

Each launch uses an empty temporary working directory and System32 on `PATH`. The probe waits up to 30 seconds for the launched process to show a main window titled `LTEXP` and requires the same window to appear on successive polls for one second. It closes its own process and terminates it if graceful shutdown fails.

The root build's `-Installer` route publishes the applications, stages both helper directories when supplied, and compiles `installer\LTEXP.iss`. The remote preview workflow also runs the native builds and tests and uploads the installer. Its documented prerequisites include MSYS2 MINGW64, .NET SDK 8 and ISCC. The hosted Windows Server 2025 image inventory listed Inno Setup 6.7.1 at the time of verification. On November 29, 2026 the public repo API listed zero registered Actions workflows, runs, and artifacts, even though workflow source files were present. The repository Actions settings endpoint required authentication, so workflow dispatch and upload were unverified.
