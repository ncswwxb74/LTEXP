#include <winsock2.h>
#include <windows.h>
#include <io.h>
#include <ctype.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "libltfs/ltfs.h"
#include "libltfs/ltfs_fsops.h"
#include "libltfs/tape.h"

#define FRAME_LIMIT (16U * 1024U * 1024U)
#define PATH_LIMIT 16384U
_Static_assert(sizeof(off_t) == 8, "64-bit file offsets required");

void ltexp_writer_expect_uuid(const char *uuid);
void ltexp_writer_enable_mutation(bool enabled);
unsigned ltexp_writer_index_writes(void);

static HANDLE input, output;
static struct ltfs_volume *volume;
static struct dentry *file;
static bool writing, file_failed, uncertain;
static uint64_t offset;
static char root[48], pending[56];
static unsigned verified_generation;
static struct tape_ops *driver;
static int release_error;
#ifdef LTEXP_FILE_DRIVER
static bool test_skip_dirty_sync, test_no_space;
#endif

static bool transfer(HANDLE handle, void *data, DWORD size, bool send)
{
    unsigned char *p = data;
    while (size) {
        DWORD count = 0;
        BOOL result = send ? WriteFile(handle, p, size, &count, NULL) : ReadFile(handle, p, size, &count, NULL);
        if (!result || !count) return false;
        p += count;
        size -= count;
    }
    return true;
}

static bool respond(unsigned char status, void *payload, uint32_t size)
{
    unsigned char header[5] = {status};
    memcpy(header + 1, &size, sizeof(size));
    return transfer(output, header, sizeof(header), true) && transfer(output, payload, size, true);
}

static bool no_space(int code)
{
    return code == -LTFS_NO_SPACE || code == -LTFS_LESS_SPACE || code == -ENOSPC;
}

static bool result(int code)
{
    if (code >= 0) return respond(0, NULL, 0);
    return respond(code == -LTFS_NO_DENTRY ? 1 : no_space(code) ? 2 : 3, &code, sizeof(code));
}

static bool valid_guid(const wchar_t *value)
{
    if (wcslen(value) != 36) return false;
    bool nonzero = false;
    for (unsigned i = 0; i < 36; ++i) {
        wchar_t c = value[i];
        if (i == 8 || i == 13 || i == 18 || i == 23) {
            if (c != L'-') return false;
        } else {
            if (!((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f') || (c >= L'A' && c <= L'F'))) return false;
            if (c != L'0') nonzero = true;
        }
    }
    return nonzero;
}

static char *device_name(const wchar_t *value, bool *fixture)
{
    *fixture = false;
#ifdef LTEXP_FILE_DRIVER
    if (!wcsncmp(value, L"file:", 5)) {
        value += 5;
        *fixture = true;
        DWORD attributes = GetFileAttributesW(value);
        if (wcslen(value) < 3 || value[1] != L':' || (value[2] != L'\\' && value[2] != L'/') ||
            attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) ||
            (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) return NULL;
    } else
#endif
    {
        if (!_wcsnicmp(value, L"\\\\.\\", 4)) value += 4;
        if (_wcsnicmp(value, L"Tape", 4) || wcslen(value) < 5 || wcslen(value) > 13 ||
            wcsspn(value + 4, L"0123456789") != wcslen(value) - 4) return NULL;
    }
    char path[MAX_PATH];
    BOOL substituted = FALSE;
    bool utf8 = GetACP() == CP_UTF8;
    if (!WideCharToMultiByte(CP_ACP, utf8 ? WC_ERR_INVALID_CHARS : WC_NO_BEST_FIT_CHARS, value, -1,
        path, sizeof(path), NULL, utf8 ? NULL : &substituted) || substituted) return NULL;
    return strdup(path);
}

static HMODULE load_driver(bool fixture)
{
    wchar_t path[MAX_PATH];
    DWORD length = GetModuleFileNameW(NULL, path, MAX_PATH);
    if (!length || length == MAX_PATH) return NULL;
    wchar_t *leaf = wcsrchr(path, L'\\');
    const wchar_t *name = fixture ? L"libdriver-file.dll" : L"libdriver-ltotape-win.dll";
    if (!leaf || (size_t)(leaf + 1 - path) + wcslen(name) >= MAX_PATH) return NULL;
    wcscpy(leaf + 1, name);
    return LoadLibraryExW(path, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
}

static int denied(void *device) { (void)device; return -EDEV_WRITE_PROTECTED; }
static int deny_erase(void *d, struct tc_position *p, bool lng) { (void)p; (void)lng; return denied(d); }
static int deny_capacity(void *d, uint16_t p) { (void)p; return denied(d); }
static int deny_format(void *d, TC_FORMAT_TYPE f, const char *n, const char *b, const char *u)
{ (void)f; (void)n; (void)b; (void)u; return denied(d); }
static int close_device(void *d)
{
    int code = driver->close(d);
    if (code < 0 && !release_error) release_error = code;
    return code;
}
static int release_device(void *d)
{
    int code = driver->release_unit(d);
    if (code < 0 && !release_error) release_error = code;
    return code;
}

static bool prefix(const char *path, const char *start)
{
    return !strncmp(path, start, strlen(start));
}

static bool valid_path(const char *path)
{
    if (!prefix(path, root) || strlen(path) >= PATH_LIMIT || !MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
        path, -1, NULL, 0)) return false;
    for (const char *p = path + strlen(root); ; ) {
        size_t length = strcspn(p, "/");
        if (!length || (length == 1 && p[0] == '.') || (length == 2 && !memcmp(p, "..", 2))) return false;
        for (size_t i = 0; i < length; ++i)
            if ((unsigned char)p[i] < 32 || p[i] == '\\' || p[i] == ':') return false;
        if (!p[length]) break;
        p += length + 1;
    }
    return true;
}

static int stat_path(const char *path, struct dentry_attr *attr)
{
    ltfs_file_id id = {0};
    return ltfs_fsops_getattr_path(path, attr, &id, volume);
}

static int check_parents(char *path, bool create)
{
    for (char *p = path + 1; (p = strchr(p, '/')); ++p) {
        *p = '\0';
        struct dentry_attr attr;
        int code = stat_path(path, &attr);
        if (code == -LTFS_NO_DENTRY && create) {
            struct dentry *directory = NULL;
            code = ltfs_fsops_create(path, true, false, &directory, volume);
            if (code >= 0) code = ltfs_fsops_close(directory, true, true, false, volume);
        } else if (code >= 0 && (!attr.isdir || attr.isslink)) code = -LTFS_BAD_ARG;
        *p = '/';
        if (code < 0) return code;
    }
    return 0;
}

static int file_stat(char *path, struct dentry_attr *attr)
{
    int code = check_parents(path, false);
    if (code >= 0) code = stat_path(path, attr);
    if (code >= 0 && (attr->isdir || attr->isslink)) return -LTFS_BAD_ARG;
    return code;
}

static int open_file(char *path, bool write)
{
    struct dentry_attr attr;
    int code = file_stat(path, &attr);
    if (write) {
        if (!prefix(path, pending)) return -LTFS_BAD_ARG;
        if (code >= 0) return -LTFS_DENTRY_EXISTS;
        if (code != -LTFS_NO_DENTRY) return code;
        code = check_parents(path, true);
        if (code >= 0) code = ltfs_fsops_create(path, false, false, &file, volume);
    } else if (code >= 0) code = ltfs_fsops_open(path, false, false, &file, volume);
    if (code >= 0) {
        writing = write;
        offset = 0;
        file_failed = false;
    }
    return code;
}

static int close_file(void)
{
    if (!file) return -LTFS_BAD_ARG;
    int code = ltfs_fsops_close(file, writing, writing, false, volume);
    file = NULL;
    if (code < 0 && !no_space(code)) uncertain = true;
    return code;
}

static int flush_file(char *path)
{
    if (!prefix(path, pending)) return -LTFS_BAD_ARG;
    struct dentry_attr attr;
    int code = file_stat(path, &attr);
    if (code < 0 || !attr.size) return code;
    code = tape_device_lock(volume->device);
    if (code < 0) return code;
    code = tape_write_filemark(volume->device, 0, true, true, false);
    tape_device_unlock(volume->device);
    if (code < 0 && !no_space(code)) uncertain = true;
    return code;
}

static bool ending_at(const char *path, const char *leaf)
{
    return !strcmp(path + strlen(root), leaf);
}

static int publish(char *from, char *to, bool replace)
{
    if (!prefix(from, pending) || prefix(to, pending) || (replace && !ending_at(to, "volume.json")))
        return -LTFS_BAD_ARG;
    struct dentry_attr attr;
    int code = file_stat(from, &attr);
    if (code < 0) return code;
    code = file_stat(to, &attr);
    if (code >= 0 && !replace) return -LTFS_DENTRY_EXISTS;
    if (code < 0 && code != -LTFS_NO_DENTRY) return code;
    code = check_parents(to, true);
    if (code < 0) return code;
    ltfs_file_id id = {0};
    return ltfs_fsops_rename(from, to, &id, volume);
}

static int discard(char *path)
{
    if (!prefix(path, pending) && !prefix(path + strlen(root), "files/") &&
        !prefix(path + strlen(root), "packs/") && !prefix(path + strlen(root), "streams/")) return -LTFS_BAD_ARG;
    struct dentry_attr attr;
    int code = file_stat(path, &attr);
    if (code == -LTFS_NO_DENTRY) return 0;
    ltfs_file_id id = {0};
    return code < 0 ? code : ltfs_fsops_unlink(path, &id, volume);
}

static void put32(unsigned char *at, uint32_t value) { memcpy(at, &value, sizeof(value)); }
static void put64(unsigned char *at, uint64_t value) { memcpy(at, &value, sizeof(value)); }

static bool commit(void)
{
    unsigned char evidence[32] = {0};
    unsigned before = ltfs_get_index_generation(volume);
    bool dirty_before = ltfs_is_dirty(volume);
    unsigned writes_before = ltexp_writer_index_writes();
    int code;
#ifdef LTEXP_FILE_DRIVER
    if (test_skip_dirty_sync && dirty_before) code = 0;
    else
#endif
    code = ltfs_sync_index("LTEXP checkpoint", true, volume);
    unsigned after = ltfs_get_index_generation(volume);
    unsigned writes = ltexp_writer_index_writes() - writes_before;
    bool dirty_after = ltfs_is_dirty(volume);
    struct tape_offset location = ltfs_get_index_selfpointer(volume);
    bool valid_position = (location.partition == ltfs_ip_id(volume) || location.partition == ltfs_dp_id(volume)) && location.block >= 4;
    if (code < 0) evidence[0] = 3;
    else if (dirty_before && !dirty_after && before == verified_generation && after > before && writes && valid_position) {
        evidence[0] = 0;
        verified_generation = after;
    } else if (!dirty_before && !dirty_after && before == after && before == verified_generation && !writes && valid_position)
        evidence[0] = 1;
    else evidence[0] = 2;
    evidence[1] = dirty_before;
    evidence[2] = dirty_after;
    evidence[3] = (unsigned char)location.partition;
    put32(evidence + 4, (uint32_t)code);
    put32(evidence + 8, before);
    put32(evidence + 12, after);
    put64(evidence + 16, location.block);
    put32(evidence + 24, writes);
    if (evidence[0] >= 2) uncertain = true;
    return respond(0, evidence, sizeof(evidence));
}

static bool command(unsigned op, unsigned char *data, uint32_t size)
{
    if (uncertain) return result(-LTFS_INCONSISTENT);
    if (op == 1 && size == 0 && !file) {
        struct device_capacity capacity;
        int code = ltfs_capacity_data(&capacity, volume);
        if (code < 0) return result(code);
        uint64_t bytes = (uint64_t)capacity.remaining_dp * volume->label->blocksize;
        return respond(0, &bytes, sizeof(bytes));
    }
    if (op == 5 && file && writing && !file_failed && size && offset <= INT64_MAX - (uint64_t)size) {
        int code;
#ifdef LTEXP_FILE_DRIVER
        if (test_no_space) code = -LTFS_NO_SPACE;
        else
#endif
        code = ltfs_fsops_write(file, (char *)data, size, (off_t)offset, true, volume);
        if (code >= 0) offset += size;
        else {
            file_failed = true;
            if (!no_space(code)) uncertain = true;
        }
        return result(code);
    }
    if (op == 6 && file && !writing && size == 4) {
        uint32_t count;
        memcpy(&count, data, sizeof(count));
        if (!count || count > FRAME_LIMIT || offset > INT64_MAX - (uint64_t)count) return result(-LTFS_BAD_ARG);
        ssize_t read = ltfs_fsops_read(file, (char *)data, count, (off_t)offset, volume);
        if (read < 0) return result((int)read);
        offset += (uint64_t)read;
        return respond(0, data, (uint32_t)read);
    }
    if (op == 7 && size == 0 && file) return result(close_file());
    if (file) return result(-LTFS_BAD_ARG);
    if (op == 11 && size == 0) return commit();
    if (!size || size > PATH_LIMIT * 2 + 3) return result(-LTFS_BAD_ARG);
    char *path = (char *)data;
    if (op == 9) {
        if (size < 4 || *data > 1) return result(-LTFS_BAD_ARG);
        ++path;
    }
    size_t left = size - (size_t)(path - (char *)data);
    size_t length = strnlen(path, left);
    if (length == left || !valid_path(path)) return result(-LTFS_BAD_ARG);
    if (op == 9) {
        char *to = path + length + 1;
        left -= length + 1;
        if (!left || strnlen(to, left) != left - 1 || !valid_path(to)) return result(-LTFS_BAD_ARG);
        return result(publish(path, to, *data != 0));
    }
    if (length != left - 1) return result(-LTFS_BAD_ARG);
    switch (op) {
    case 2: {
        struct dentry_attr attr;
        int code = file_stat(path, &attr);
        return code < 0 ? result(code) : respond(0, &attr.size, sizeof(attr.size));
    }
    case 3: return result(open_file(path, false));
    case 4: return result(open_file(path, true));
    case 8: return result(flush_file(path));
    case 10: return result(discard(path));
    default: return result(-LTFS_BAD_ARG);
    }
}

int wmain(int argc, wchar_t **argv)
{
    if (argc == 2 && !wcscmp(argv[1], L"--package-kind")) {
#ifdef LTEXP_FILE_DRIVER
        puts("LTEXP writer filedebug");
#else
        puts("LTEXP writer production");
#endif
        return 0;
    }
    bool fixture = false;
    if (argc != 8 || wcscmp(argv[1], L"--stdio") || wcscmp(argv[2], L"--device") ||
        wcscmp(argv[4], L"--uuid") || wcscmp(argv[6], L"--batch") || !valid_guid(argv[5]) || !valid_guid(argv[7])) return 2;
    char *device = device_name(argv[3], &fixture);
    if (!device) return 2;
#ifdef LTEXP_FILE_DRIVER
    test_skip_dirty_sync = fixture && GetEnvironmentVariableW(L"LTEXP_FIXTURE_SKIP_DIRTY_SYNC", NULL, 0) != 0;
    test_no_space = fixture && GetEnvironmentVariableW(L"LTEXP_FIXTURE_NO_SPACE", NULL, 0) != 0;
#endif
    char expected[37];
    for (int i = 0; i < 37; ++i) expected[i] = (char)tolower((unsigned char)argv[5][i]);
    strcpy(root, "/LTEXP/");
    size_t at = strlen(root);
    for (int i = 0; i < 36; ++i) if (argv[7][i] != L'-') root[at++] = (char)tolower((unsigned char)argv[7][i]);
    root[at++] = '/';
    root[at] = '\0';
    snprintf(pending, sizeof(pending), "%spending/", root);
    input = GetStdHandle(STD_INPUT_HANDLE);
    HANDLE original_output = GetStdHandle(STD_OUTPUT_HANDLE);
    if (GetFileType(input) != FILE_TYPE_PIPE || GetFileType(original_output) != FILE_TYPE_PIPE ||
        !DuplicateHandle(GetCurrentProcess(), original_output, GetCurrentProcess(), &output, 0, FALSE, DUPLICATE_SAME_ACCESS) ||
        _dup2(2, 1) != 0) { free(device); return 2; }
    unsigned char *data = NULL;
    HMODULE plugin = NULL;
    void *messages = NULL;
    bool ready = false, shutdown = false;
    const char *phase = "ltfs_init";
    int code = ltfs_init(LTFS_WARN, false, false);
    bool initialized = code >= 0;
    if (!initialized) goto cleanup;
    phase = "load_driver";
    code = -LTFS_BAD_ARG;
    plugin = load_driver(fixture);
    if (!plugin) goto cleanup;
    struct tape_ops *(*get_ops)(void) = (void *)GetProcAddress(plugin, "tape_dev_get_ops");
    const char *(*get_messages)(void **) = (void *)GetProcAddress(plugin, "tape_dev_get_message_bundle_name");
    if (!get_ops || !get_messages || !(driver = get_ops())) goto cleanup;
    void *bundle_data = NULL;
    const char *bundle = get_messages(&bundle_data);
    if (bundle && (code = ltfsprintf_load_plugin(bundle, bundle_data, &messages)) < 0) goto cleanup;
    struct tape_ops ops = *driver;
    ops.format = deny_format;
    ops.erase = deny_erase;
    ops.setcap = deny_capacity;
    ops.close = close_device;
    ops.release_unit = release_device;
    phase = "volume_alloc";
    if ((code = ltfs_volume_alloc("ltexp-write", &volume)) < 0) goto cleanup;
    phase = "device_open";
    if ((code = ltfs_device_open(device, &ops, volume)) < 0) goto cleanup;
    phase = "validate_labels_and_index";
    ltexp_writer_expect_uuid(expected);
    if ((code = ltfs_mount(true, false, false, false, 0, volume)) < 0) goto cleanup;
    const char *uuid = ltfs_get_volume_uuid(volume);
    verified_generation = ltfs_get_index_generation(volume);
    if (!uuid || _stricmp(uuid, expected) || !verified_generation || !volume->index->root ||
        !volume->label->blocksize || volume->label->blocksize > FRAME_LIMIT || ltfs_is_dirty(volume)) {
        code = -LTFS_INDEX_INVALID;
        goto cleanup;
    }
    phase = "validate_writable_media";
    bool worm = false;
    if ((code = tape_get_worm_status(volume->device, &worm)) < 0) goto cleanup;
    if (worm) { code = -LTFS_WRITE_PROTECT; goto cleanup; }
    code = ltfs_get_physically_write_protected(volume);
    if (code > 0) code = -LTFS_WRITE_PROTECT;
    if (code < 0) goto cleanup;
    code = ltfs_get_tape_readonly(volume);
    if (code < 0 && !no_space(code)) goto cleanup;
    phase = "setup_device";
    if ((code = ltfs_setup_device(volume)) < 0) goto cleanup;
    ltfs_use_atime(false, volume);
    data = malloc(FRAME_LIMIT);
    if (!data) { code = -LTFS_NO_MEMORY; goto cleanup; }
    ltexp_writer_enable_mutation(true);
    unsigned char hello[45] = {1};
    memcpy(hello + 1, uuid, 36);
    put32(hello + 37, verified_generation);
    put32(hello + 41, volume->label->blocksize);
    ready = true;
    if (!respond(0, hello, sizeof(hello))) goto cleanup;
    unsigned char header[5];
    while (transfer(input, header, sizeof(header), false)) {
        uint32_t size;
        memcpy(&size, header + 1, sizeof(size));
        if (size > FRAME_LIMIT || !transfer(input, data, size, false)) break;
        if (header[0] == 12 && size == 0) { shutdown = true; break; }
        if (!command(header[0], data, size)) break;
    }
cleanup:
    if (!ready) {
        fprintf(stderr, "Writer open failed at %s (%d)\n", phase, code);
        result(code < 0 ? code : -LTFS_BAD_ARG);
    }
    ltexp_writer_enable_mutation(false);
    if (file) close_file();
    if (volume) {
        if (volume->device->backend_data) ltfs_device_close_skip_append_only_mode(volume);
        ltfs_volume_free(&volume);
    }
    if (messages) ltfsprintf_unload_plugin(messages);
    if (plugin) FreeLibrary(plugin);
    if (initialized) ltfs_finish();
    if (shutdown) result(release_error);
    free(data);
    free(device);
    CloseHandle(output);
    return ready && !release_error ? 0 : 1;
}



