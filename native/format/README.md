# LTEXP formatter runtime

This separately built WinLtfs v1.2.0 `mkltfs` frontend is packaged as `format/ltexp-format.exe`. It uses its own unmodified LTFS media formatting engine and Windows driver, not the write helper (which intentionally blocks erase and format operations). The build removes WinFsp linkage, uses a declaration and default-options shim, and rejects WinFsp and MSYS imports in the dependency closure. The adjacent config selects only the Windows tape driver, no mount frontend.

Use the same MSYS2 MinGW64 prerequisites as the reader and writer. Run `native/format/build.ps1 -MsysRoot <MSYS2 root>` in PowerShell. Pass `-FormatDirectory native/format/out` to the root build script to include the entire formatter runtime in the packaged desktop app. Run `ltexp-format.exe -i ltfs.conf --help` in that directory for a non-destructive runtime check. Verify actual formatting only on a dedicated expendable cartridge and read the resulting index before attempting a backup.
