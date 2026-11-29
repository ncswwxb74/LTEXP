param([Parameter(Mandatory)][string]$SourceRoot)
$ErrorActionPreference = 'Stop'
function Edit-Source([string]$Relative, [string]$Old, [string]$New) {
    $file = Join-Path $SourceRoot $Relative
    $text = [IO.File]::ReadAllText($file).Replace("`r`n", "`n")
    $Old = $Old.Replace("`r`n", "`n")
    $New = $New.Replace("`r`n", "`n")
    if ([regex]::Matches($text, [regex]::Escape($Old)).Count -ne 1) { throw "Unexpected source anchor in ${Relative}: $Old" }
    [IO.File]::WriteAllText($file, $text.Replace($Old, $New))
}
Edit-Source configure.ac 'FUSE_MODULE_LIBS="-L$winfsp_dir/lib -lwinfsp-x64"' 'FUSE_MODULE_LIBS=""'
$engine = 'src/libltfs/ltfs.c'
Edit-Source $engine 'int ltfs_start_mount(bool trial, struct ltfs_volume *vol)' @"
static const char *ltexp_expected_uuid;
static bool ltexp_mutation_enabled;
static unsigned ltexp_index_writes;
void ltexp_writer_expect_uuid(const char *uuid) { ltexp_expected_uuid = uuid; }
void ltexp_writer_enable_mutation(bool enabled) { ltexp_mutation_enabled = enabled; }
bool ltexp_writer_mutation_enabled(void) { return ltexp_mutation_enabled; }
unsigned ltexp_writer_index_writes(void) { return ltexp_index_writes; }
int ltfs_start_mount(bool trial, struct ltfs_volume *vol)
"@

Edit-Source $engine 'ret = ltfs_read_labels(trial, vol);' @"
ret = ltfs_read_labels(trial, vol);
    if (ret >= 0 && ltexp_expected_uuid && _stricmp(ltexp_expected_uuid, vol->label->vol_uuid))
        return -LTFS_INDEX_INVALID;
"@
Edit-Source $engine "`n`t`tret = ltfs_check_medium(true, deep_recovery" "`n`t`tret = ltfs_check_medium(false, deep_recovery"
Edit-Source $engine 'if (ret == 0 && is_worm) {' 'if (ltexp_expected_uuid && force_full) { ret = 0; } else if (ret == 0 && is_worm) {'
Edit-Source $engine "int ltfs_write_index(char partition, char *reason, struct ltfs_volume *vol)`n{" @"
int ltfs_write_index(char partition, char *reason, struct ltfs_volume *vol)
{
    if (!ltexp_mutation_enabled || !strcmp(reason, SYNC_FORMAT) || !strcmp(reason, SYNC_RECOVERY))
        return -LTFS_WRITE_PROTECT;
"@
Edit-Source $engine "`tltfs_unset_index_dirty(true, vol->index);`n`treturn 0;" "`tltfs_unset_index_dirty(true, vol->index);`n    ++ltexp_index_writes;`n`treturn 0;"
$check = 'src/libltfs/ltfs_internal.c'
Edit-Source $check "`t`tltfs_update_cart_coherency(vol);" '        /* Writer preflight does not update cartridge memory. */'
Edit-Source $check "`t/* fill in missing file marks if necessary */" @"
    if (!fix && (!ip_have_index || !dp_have_index || ip_blocks_after || !ip_fm_after ||
        !dp_fm_after)) {
        ret = -LTFS_INCONSISTENT;
        goto out_unlock;
    }
    /* fill in missing file marks if necessary */
"@
Edit-Source $check 'if (! deep && extra_blocks) {' 'if (fix && !deep && extra_blocks) {'
Edit-Source $check "`t/* If necessary, restore consistency by writing index files. */" @"
    if (!fix) {
        /* Preserve unindexed data at the tail. Future data writes append at physical EOD. */
        if (dp_blocks_after) {
            check_err(tape_set_append_position(vol->device, dp_num, 0), "11228E", out_unlock);
        }
        ltfs_unset_index_dirty(false, vol->index);
        ret = 0;
        goto out_unlock;
    }
    /* If necessary, restore consistency by writing index files. */
"@
Edit-Source $engine "`tvol->ip_index_file_end = true;`n`tvol->dp_index_file_end = true;`n`n`t/* load tape attribute" @"
    if (!(ltexp_expected_uuid && force_full)) {
        vol->ip_index_file_end = true;
        vol->dp_index_file_end = true;
    }

    /* load tape attribute
"@
$driver = 'src/tape_drivers/windows/ltotape/ltotape_platform.c'
Edit-Source $driver '  h = (HANDLE)scsi_io->fd;' @"
  extern bool ltexp_writer_mutation_enabled(void);
  switch (scsi_io->cdb[0]) {
  case 0x00: case 0x01: case 0x03: case 0x05: case 0x08:
  case 0x11: case 0x12: case 0x16: case 0x17: case 0x1a:
  case 0x1b: case 0x1e: case 0x2b: case 0x34: case 0x44:
  case 0x4d: case 0x56: case 0x57: case 0x5a: case 0x8c:
  case 0x92: case 0xa2:
    break;
  case 0x15: case 0x55:
    if (scsi_io->cdb[1] & 1) return -1; /* Block persistent MODE SELECT. */
    break;
  case 0x0a: case 0x10: case 0x82: case 0x8d:
    if (!ltexp_writer_mutation_enabled()) return -1;
    break;
  default:
    return -1; /* Includes format, repartition, capacity adjustment and erase. */
  }
  h = (HANDLE)scsi_io->fd;
"@
$fixture = 'src/tape_drivers/generic/file/filedebug_tc.c'
Edit-Source $fixture "`telse`n`t`tret = _set_wp(vstate, (uint64_t)1);`n`n`treturn ret;" '    return ret; /* Leave missing fixture cartridge memory absent. */'





