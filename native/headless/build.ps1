param([string]$MsysRoot = 'C:\msys64', [string]$SourceZip)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ('LTEXP-headless-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
if (!$SourceZip) {
    $SourceZip = Join-Path $work 'source.zip'
    curl.exe -fsSL 'https://codeload.github.com/rlaphoenix/WinLtfs/zip/refs/tags/v1.2.0' -o $SourceZip
    if ($LASTEXITCODE) { throw 'Unable to retrieve WinLtfs v1.2.0 source.' }
}
if ((Get-FileHash -LiteralPath $SourceZip).Hash -ne 'B0EFF59B2BF8EE6FFB7F20F4025062E8E20714652BE33F3BD9976310FD77B959') {
    throw 'Unable to verify WinLtfs v1.2.0 source.'
}
Expand-Archive -LiteralPath $SourceZip -DestinationPath $work
$upstream = Join-Path $work 'WinLtfs-1.2.0'
function Edit-Source($relative, $old, $new) {
    $path = Join-Path $upstream "ltfs/$relative"
    $text = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    $new = $new.Replace("`r`n", "`n")
    if ([regex]::Matches($text,[regex]::Escape($old)).Count -ne 1) { throw "Unexpected source anchor in $relative" }
    [IO.File]::WriteAllText($path, $text.Replace($old,$new))
}
Edit-Source configure.ac 'FUSE_MODULE_LIBS="-L$winfsp_dir/lib -lwinfsp-x64"' 'FUSE_MODULE_LIBS=""'
# Disable automatic repair and coherency bookkeeping in the private library.
Edit-Source src/libltfs/ltfs_internal.c "`t`tltfs_update_cart_coherency(vol);" '        /* Headless sessions never update cartridge memory on mount. */'
Edit-Source src/libltfs/ltfs_fsops_raw.c 'while (entry_fileoffset_end > next_off && read_count < count) {' @"
while (entry_fileoffset_end > next_off && read_count < count) {
                INTERRUPTED_GOTO(ret, out_unlock);
"@
# Stop before the recovery path can seek and issue filemark writes.
Edit-Source src/libltfs/ltfs_internal.c '/* fill in missing file marks if necessary */' @"
/* Headless access rejects indexes that require missing file marks to be restored. */
    if ((dp_have_index && !dp_blocks_after && !dp_fm_after) ||
        (ip_have_index && !ip_blocks_after && !ip_fm_after)) {
        ret = -LTFS_INCONSISTENT;
        goto out_unlock;
    }
"@
# Explicit writer sync can leave a fully terminated DP index newer than the IP copy.
# The upstream mount requests repair for this state even after validating both indexes.
Edit-Source src/libltfs/ltfs_internal.c '/* If necessary, restore consistency by writing index files. */' @"
/* Read the newer committed DP index without updating its IP copy. */
    if (!fix && ip_have_index && dp_have_index && ip_fm_after && dp_fm_after &&
        !ip_blocks_after && !dp_blocks_after && vol->index == dp_index &&
        dp_index->generation > ip_index->generation) {
        ltfs_unset_index_dirty(false, vol->index);
        ret = 0;
        goto out_unlock;
    }
    /* If necessary, restore consistency by writing index files. */
"@
Edit-Source src/libltfs/ltfs.c "`n`t`tret = ltfs_check_medium(true, deep_recovery" "`n`t`tret = ltfs_check_medium(false, deep_recovery"
$writeIndex = "int ltfs_write_index(char partition, char *reason, struct ltfs_volume *vol)`n{"
Edit-Source src/libltfs/ltfs.c $writeIndex @"
static unsigned ltexp_index_write_attempts;
unsigned ltexp_get_index_write_attempts(void) { return ltexp_index_write_attempts; }
$writeIndex
    ++ltexp_index_write_attempts;
    return -LTFS_WRITE_PROTECT;
"@
Edit-Source src/libltfs/ltfs.c "bool ltfs_is_interrupted(void)`n{`n`treturn interrupted;" @"
static HANDLE ltexp_cancel_event;
void ltexp_set_cancel_event(HANDLE event) { ltexp_cancel_event = event; }
bool ltfs_is_interrupted(void)
{
    return interrupted || (ltexp_cancel_event && WaitForSingleObject(ltexp_cancel_event, 0) == WAIT_OBJECT_0);
"@
# The emulator normally initializes missing cartridge memory during load.
Edit-Source src/tape_drivers/generic/file/filedebug_tc.c "`telse`n`t`tret = _set_wp(vstate, (uint64_t)1);`n`n`treturn ret;" '    return 0; /* Leave missing fixture cartridge memory absent. */'
# Block media mutations before SCSI pass-through. MODE SELECT is limited to volatile settings.
Edit-Source src/tape_drivers/windows/ltotape/ltotape_platform.c '  h = (HANDLE)scsi_io->fd;' @"
  switch (scsi_io->cdb[0]) {
  case 0x00: case 0x01: case 0x03: case 0x05: case 0x08:
  case 0x11: case 0x12: case 0x16: case 0x17: case 0x1a:
  case 0x1b: case 0x1e: case 0x2b: case 0x34: case 0x44:
  case 0x4d: case 0x56: case 0x57: case 0x5a: case 0x8c:
  case 0x92: case 0xa2:
    break;
  case 0x15: case 0x55:
    if (!(scsi_io->cdb[1] & 1)) break;
    /* fall through */
  default:
    fprintf(stderr, "LTEXP blocked SCSI opcode 0x%02x\n", scsi_io->cdb[0]);
    return -1;
  }
  h = (HANDLE)scsi_io->fd;
"@
# Skip the mount frontend's rewind and filesystem dismount. Closing the
# owned handle releases the volume lock acquired by the backend's open.
$closePath = 'src/tape_drivers/windows/ltotape/ltotape_platform.c'
$platform = [IO.File]::ReadAllText((Join-Path $upstream "ltfs/$closePath")).Replace("`r`n", "`n")
$oldClose = [regex]::Match($platform, '(?ms)^int ltotape_close\(void \*device\)\n\{.*?^\}').Value
if (!$oldClose) { throw 'Unable to locate Windows tape close function.' }
Edit-Source $closePath $oldClose @"
int ltotape_close(void *device)
{
    ltotape_scsi_io_type *handle = device;
    int result = 0;
    if (handle && handle->fd && !CloseHandle((HANDLE)handle->fd))
        result = -EDEV_INTERNAL_ERROR;
    free(handle);
    return result;
}
"@
$env:MSYSTEM = 'MINGW64'
$env:LTEXP_HEADLESS = $PSScriptRoot
$env:LTEXP_UPSTREAM = $upstream
Write-Host "Building in $work"
& (Join-Path $MsysRoot 'usr/bin/bash.exe') -lc 'bash "$(cygpath -u "$LTEXP_HEADLESS")/build.sh"'
if ($LASTEXITCODE) { throw "Native build failed. Source and logs are in $work" }
Write-Host "Runtime at $PSScriptRoot\out"

