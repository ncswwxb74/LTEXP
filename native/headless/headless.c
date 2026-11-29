#include <winsock2.h>
#include <windows.h>
#include <io.h>
#include <inttypes.h>
#include <limits.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "libltfs/ltfs.h"
#include "libltfs/ltfs_fsops.h"
#include "libltfs/tape.h"
#include "libltfs/ltfs_error.h"

#define READ_LIMIT (4U * 1024U * 1024U)
#define COMMAND_LIMIT 16384
_Static_assert(sizeof(off_t) == 8, "64-bit file offsets required");

void ltexp_set_cancel_event(HANDLE event);
unsigned ltexp_get_index_write_attempts(void);

static HANDLE output;
static unsigned blocked, failed_release;
static uint64_t locate_calls, logical_reads;
static bool closing;
static struct tape_ops *driver;

static int block_mutation(void)
{
    ++blocked;
    return -EDEV_WRITE_PROTECTED;
}

static int close_device(void *device)
{
    int result = driver->close(device);
    if (result < 0) ++failed_release;
    return result;
}

static int release_unit(void *device)
{
    int result = driver->release_unit(device);
    if (result < 0) ++failed_release;
    return result;
}

static int locate(void *device, struct tc_position destination, struct tc_position *position)
{
    ++locate_calls;
    return driver->locate(device, destination, position);
}

static int allow_removal(void *device)
{
    int result = driver->allow_medium_removal(device);
    if (closing && result < 0) ++failed_release;
    return result;
}

/* Match the upstream signatures, which requires a complete ops table. */
#define DENY_MUTATION(name, args) static int name args { return block_mutation(); }
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wunused-parameter"
DENY_MUTATION(deny_write, (void *device, const char *buf, size_t count, struct tc_position *pos))
DENY_MUTATION(deny_filemarks, (void *device, size_t count, struct tc_position *pos, bool immed))
DENY_MUTATION(deny_erase, (void *device, struct tc_position *pos, bool long_erase))
DENY_MUTATION(deny_capacity, (void *device, uint16_t proportion))
DENY_MUTATION(deny_format, (void *device, TC_FORMAT_TYPE format, const char *name,
    const char *barcode, const char *uuid))
DENY_MUTATION(deny_modes, (void *device, unsigned char *buf, const size_t size))
DENY_MUTATION(deny_attribute, (void *device, const tape_partition_t part, const unsigned char *buf, const size_t size))
DENY_MUTATION(deny_overwrite, (void *device, const struct tc_position pos))
DENY_MUTATION(deny_xattr, (void *device, const char *name, const char *buf, size_t size))
DENY_MUTATION(deny_alert, (void *device, uint64_t flags))
DENY_MUTATION(deny_key, (void *device, const unsigned char *alias, const unsigned char *key))
DENY_MUTATION(deny_dump, (void *device))
DENY_MUTATION(deny_mam, (void *device, TC_FORMAT_TYPE format, const char *name,
    unsigned int id, const char *barcode, unsigned lockbit))
#pragma GCC diagnostic pop

static struct tape_ops read_only_ops(void)
{
    struct tape_ops ops = *driver;
    ops.close = close_device;
    ops.locate = locate;
    ops.allow_medium_removal = allow_removal;
    ops.release_unit = release_unit;
    ops.write = deny_write;
    ops.writefm = deny_filemarks;
    ops.erase = deny_erase;
    ops.setcap = deny_capacity;
    ops.format = deny_format;
    ops.modeselect = deny_modes;
    ops.write_attribute = deny_attribute;
    ops.allow_overwrite = deny_overwrite;
    ops.set_xattr = deny_xattr;
    ops.clear_tape_alert = deny_alert;
    ops.set_key = deny_key;
    ops.takedump_drive = deny_dump;
    ops.update_mam_attr = deny_mam;
    return ops;
}

static bool write_bytes(const void *data, DWORD size)
{
    const char *buffer = data;
    while (size) {
        DWORD written;
        if (!WriteFile(output, buffer, size, &written, NULL) || !written) return false;
        size -= written;
        buffer += written;
    }
    return true;
}

static bool send_header(const char *header)
{
    return write_bytes(header, (DWORD)strlen(header));
}

static bool send_result(const char *event, const char *status, int code,
    const void *payload, unsigned size, bool eof)
{
    char header[256];
    snprintf(header, sizeof(header),
        "{\"event\":\"%s\",\"status\":\"%s\",\"code\":%d,\"bytes\":%u,\"eof\":%s}\n",
        event, status, code, size, eof ? "true" : "false");
    return send_header(header) && write_bytes(payload, size);
}

/* Wait for commands without letting a quiet parent prevent cancellation. */
static int next_command(HANDLE input, HANDLE cancel, char *line)
{
    static char pending[4096];
    static DWORD cursor, length;
    size_t used = 0;
    bool invalid = false;
    for (;;) {
        if (ltfs_is_interrupted()) return 0;
        if (cursor == length) {
            DWORD available;
            if (!PeekNamedPipe(input, NULL, 0, NULL, &available, NULL)) return 0;
            if (!available) {
                WaitForSingleObject(cancel, 20);
                continue;
            }
            DWORD wanted = available < sizeof(pending) ? available : (DWORD)sizeof(pending);
            if (!ReadFile(input, pending, wanted, &length, NULL) || !length) return 0;
            cursor = 0;
        }
        char byte = pending[cursor++];
        if (byte == '\n') break;
        if (!byte || used == COMMAND_LIMIT - 1) invalid = true;
        if (!invalid) line[used++] = byte;
    }
    if (used && line[used - 1] == '\r') --used;
    line[used] = 0;
    return invalid ? -1 : 1;
}

static bool decimal(const char *text, uint64_t max, uint64_t *value)
{
    uint64_t result = 0;
    if (!*text) return false;
    for (; *text; ++text) {
        if (*text < '0' || *text > '9') return false;
        unsigned digit = (unsigned)(*text - '0');
        if (result > max / 10 || (result == max / 10 && digit > max % 10)) return false;
        result = result * 10 + digit;
    }
    *value = result;
    return true;
}

static struct dentry *lookup_file(const char *path, struct dentry *directory)
{
    if (*path != '/') return NULL;
    ++path;
    while (*path && directory && directory->isdir && !directory->isslink) {
        size_t length = strcspn(path, "/");
        if (!length || (length == 1 && path[0] == '.') ||
            (length == 2 && path[0] == '.' && path[1] == '.')) return NULL;
        struct dentry *match = NULL;
        for (struct name_list *child = directory->child_list; child; child = child->hh.next) {
            const char *name = child->d->name;
            if (name && strlen(name) == length && !memcmp(path, name, length)) {
                match = child->d;
                break;
            }
        }
        path += length;
        if (!*path) return match && !match->isdir && !match->isslink ? match : NULL;
        ++path;
        directory = match;
    }
    return NULL;
}

static bool read_range(char *request, struct ltfs_volume *volume, char *buffer)
{
    ++logical_reads;
    char *length_text = strchr(request, '\t');
    if (!length_text) return send_result("read", "bad_request", 0, NULL, 0, false);
    *length_text++ = 0;
    char *path = strchr(length_text, '\t');
    if (!path) return send_result("read", "bad_request", 0, NULL, 0, false);
    *path++ = 0;
    uint64_t offset, length;
    if (!decimal(request, INT64_MAX, &offset) || !decimal(length_text, READ_LIMIT, &length) ||
        length > (uint64_t)INT64_MAX - offset || strpbrk(path, "\t\r") ||
        *path != '/' || !MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, path, -1, NULL, 0))
        return send_result("read", "bad_request", 0, NULL, 0, false);
    struct dentry *file = lookup_file(path, volume->index->root);
    if (!file) return send_result("read", "not_file", 0, NULL, 0, false);
    if (offset >= file->size || !length)
        return send_result("read", "ok", 0, NULL, 0, offset >= file->size);
    if (length > file->size - offset) length = file->size - offset;
    ssize_t count = ltfs_fsops_read(file, buffer, (size_t)length, (off_t)offset, volume);
    if (ltfs_is_interrupted()) return send_result("read", "cancelled", -LTFS_INTERRUPTED, NULL, 0, false);
    if (count < 0) return send_result("read", "ltfs_error", (int)count, NULL, 0, false);
    if ((uint64_t)count != length)
        return send_result("read", "unexpected_short_read", 0, NULL, 0, false);
    return send_result("read", "ok", 0, buffer, (unsigned)count, offset + (uint64_t)count == file->size);
}

static bool read_index(struct ltfs_volume *volume)
{
    struct tape_offset index = ltfs_get_index_selfpointer(volume);
    struct tc_position position = {0};
    position.partition = ltfs_part_id2num(index.partition, volume);
    position.block = index.block;
    size_t block_size = volume->label->blocksize;
    char *buffer = malloc(block_size);
    if (!buffer) return send_result("index", "out_of_memory", 0, NULL, 0, false);
    int status = tape_seek(volume->device, &position);
    bool output_ok = true;
    while (status == 0 && !ltfs_is_interrupted()) {
        ssize_t count = tape_read(volume->device, buffer, block_size, false, volume->kmi_handle);
        if (count <= 0) {
            status = (int)count;
            break;
        }
        if (!send_result("index_chunk", "ok", 0, buffer, (unsigned)count, false)) {
            output_ok = false;
            break;
        }
    }
    free(buffer);
    if (ltfs_is_interrupted())
        return output_ok && send_result("index", "cancelled", -LTFS_INTERRUPTED, NULL, 0, false);
    return output_ok && send_result("index", status < 0 ? "ltfs_error" : "ok", status, NULL, 0, status == 0);
}

static char *source_arg(bool is_tape, const wchar_t *arg)
{
    UINT codepage = CP_ACP;
    BOOL substituted = FALSE;
    if (is_tape) {
        const wchar_t prefix[] = L"\\\\.\\TAPE";
        const size_t prefix_len = (sizeof(prefix) / sizeof(*prefix)) - 1;
        if (_wcsnicmp(arg, prefix, prefix_len) || !arg[prefix_len]) return NULL;
        for (const wchar_t *digit = arg + prefix_len; *digit; ++digit)
            if (*digit < L'0' || *digit > L'9') return NULL;
        arg += 4; /* WinLtfs prepends the Win32 device namespace itself. */
        if (wcslen(arg) > 13) return NULL;
    } else {
        if (wcslen(arg) < 3 || !((arg[0] >= L'A' && arg[0] <= L'Z') ||
            (arg[0] >= L'a' && arg[0] <= L'z')) || arg[1] != L':' ||
            (arg[2] != L'\\' && arg[2] != L'/')) return NULL;
        DWORD attributes = GetFileAttributesW(arg);
        if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) ||
            (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) return NULL;
    }
    if (GetACP() == CP_UTF8) codepage = CP_UTF8;
    DWORD flags = codepage == CP_UTF8 ? WC_ERR_INVALID_CHARS : WC_NO_BEST_FIT_CHARS;
    BOOL *used_default = codepage == CP_UTF8 ? NULL : &substituted;
    int count = WideCharToMultiByte(codepage, flags, arg, -1, NULL, 0, NULL, used_default);
    if (!count || substituted) return NULL;
    char *result = malloc((size_t)count);
    if (result && !WideCharToMultiByte(codepage, flags, arg, -1, result, count, NULL, used_default)) {
        free(result);
        return NULL;
    }
    return result;
}

static HMODULE load_driver(bool tape)
{
    wchar_t path[MAX_PATH];
    DWORD length = GetModuleFileNameW(NULL, path, MAX_PATH);
    if (!length || length == MAX_PATH) return NULL;
    wchar_t *leaf = wcsrchr(path, L'\\');
    if (!leaf) return NULL;
    const wchar_t *name = tape ? L"libdriver-ltotape-win.dll" : L"libdriver-file.dll";
    if ((size_t)(leaf + 1 - path) + wcslen(name) >= MAX_PATH) return NULL;
    wcscpy(leaf + 1, name);
    return LoadLibraryExW(path, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
}

int wmain(int argc, wchar_t **argv)
{
    bool tape = argc == 3 && !wcscmp(argv[1], L"tape");
    char *source = argc == 3 && (tape || !wcscmp(argv[1], L"file")) ? source_arg(tape, argv[2]) : NULL;
    HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    HANDLE stdout_handle = GetStdHandle(STD_OUTPUT_HANDLE);
    if (!source || GetFileType(input) != FILE_TYPE_PIPE || GetFileType(stdout_handle) != FILE_TYPE_PIPE) {
        fputs("Usage: ltexp-headless.exe <file|tape> <source> (redirect stdin and stdout to pipes)\n", stderr);
        free(source);
        return 2;
    }
    if (!DuplicateHandle(GetCurrentProcess(), stdout_handle, GetCurrentProcess(), &output,
        0, FALSE, DUPLICATE_SAME_ACCESS)) {
        free(source);
        return 2;
    }
    /* Retain a private binary pipe. Library diagnostics must never enter it. */
    if (_dup2(2, 1) != 0) {
        CloseHandle(output);
        free(source);
        return 2;
    }
    char event_name[64];
    snprintf(event_name, sizeof(event_name), "Local\\LTEXP.Headless.%lu", (unsigned long)GetCurrentProcessId());
    HANDLE cancel = CreateEventA(NULL, TRUE, FALSE, event_name);
    if (!cancel || GetLastError() == ERROR_ALREADY_EXISTS) {
        if (cancel) CloseHandle(cancel);
        send_result("open", "cancel_event_error", 0, NULL, 0, false);
        CloseHandle(output);
        free(source);
        return 1;
    }

    struct ltfs_volume *volume = NULL;
    void *messages = NULL;
    HMODULE plugin = NULL;
    char *buffer = NULL;
    struct tape_ops ops;
    const char *stage = "ltfs_init";
    int result = ltfs_init(LTFS_WARN, false, false);
    bool initialized = result >= 0;
    bool ready = false;
    if (!initialized) goto cleanup;
    ltexp_set_cancel_event(cancel);
    stage = "driver_load";
    result = -1;
    plugin = load_driver(tape);
    if (!plugin) goto cleanup;
    typedef struct tape_ops *(*get_ops_fn)(void);
    typedef const char *(*get_messages_fn)(void **);
    get_ops_fn get_ops = (get_ops_fn)(void *)GetProcAddress(plugin, "tape_dev_get_ops");
    get_messages_fn get_messages = (get_messages_fn)(void *)GetProcAddress(plugin, "tape_dev_get_message_bundle_name");
    if (!get_ops || !get_messages || !(driver = get_ops())) goto cleanup;
    void *bundle_data = NULL;
    const char *bundle = get_messages(&bundle_data);
    if (bundle && (result = ltfsprintf_load_plugin(bundle, bundle_data, &messages)) < 0) goto cleanup;
    ops = read_only_ops();
    stage = "volume_alloc";
    result = ltfs_volume_alloc("ltexp-headless", &volume);
    if (result < 0) goto cleanup;
    stage = "device_open";
    result = ltfs_device_open(source, &ops, volume);
    if (result < 0) goto cleanup;
    stage = "read_index";
    result = ltfs_mount(true, false, false, false, 0, volume);
    if (result < 0) goto cleanup;
    tape_force_read_only(volume->device);
    ltfs_use_atime(false, volume);
    const char *uuid = ltfs_get_volume_uuid(volume);
    if (!uuid || strlen(uuid) != 36 || strspn(uuid, "0123456789abcdefABCDEF-") != 36 ||
        !volume->index->root || !volume->label->blocksize || volume->label->blocksize > 16U * 1024U * 1024U) {
        result = -1;
        goto cleanup;
    }
    stage = "allocation";
    buffer = malloc(READ_LIMIT);
    if (!buffer) {
        result = -1;
        goto cleanup;
    }
    if (ltfs_is_interrupted()) goto cleanup;
    char header[384];
    snprintf(header, sizeof(header), "{\"event\":\"ready\",\"status\":\"ok\",\"protocol\":1,"
        "\"uuid\":\"%s\",\"generation\":%u,\"blockSize\":%lu,\"bytes\":0,"
        "\"cancelEvent\":\"Local\\\\LTEXP.Headless.%lu\"}\n", uuid,
        ltfs_get_index_generation(volume), volume->label->blocksize, (unsigned long)GetCurrentProcessId());
    ready = true;
    if (!send_header(header)) goto cleanup;
    char command[COMMAND_LIMIT];
    while (true) {
        int received = next_command(input, cancel, command);
        if (!received || (received > 0 && !strcmp(command, "close"))) break;
        bool sent;
        if (received < 0) sent = send_result("command", "bad_request", 0, NULL, 0, false);
        else if (!strcmp(command, "index")) sent = read_index(volume);
        else if (!strncmp(command, "read\t", 5)) sent = read_range(command + 5, volume, buffer);
        else sent = send_result("command", "bad_request", 0, NULL, 0, false);
        if (!sent) break;
    }

cleanup:;
    bool cancelled = ltfs_is_interrupted();
    free(buffer);
    if (volume) {
        closing = true;
        if (volume->device->backend_data) ltfs_device_close_skip_append_only_mode(volume);
        ltfs_volume_free(&volume);
    }
    if (messages) ltfsprintf_unload_plugin(messages);
    if (plugin) FreeLibrary(plugin);
    if (initialized) ltfs_finish();
    ltexp_set_cancel_event(NULL);
    CloseHandle(cancel);
    free(source);
    unsigned index_writes = ltexp_get_index_write_attempts();
    const char *status = (blocked || index_writes || failed_release) ? "lifecycle_error" :
        cancelled ? "cancelled" : ready ? "ok" : "ltfs_error";
    snprintf(header, sizeof(header), "{\"event\":\"%s\",\"status\":\"%s\",\"stage\":\"%s\","
        "\"code\":%d,\"bytes\":0,\"blockedWrites\":%u,\"indexWriteAttempts\":%u,\"releaseErrors\":%u,"
        "\"locateCalls\":%" PRIu64 ",\"readRequests\":%" PRIu64 "}\n",
        ready ? "closed" : "open", status, ready ? "cleanup" : stage,
        cancelled ? -LTFS_INTERRUPTED : result, blocked, index_writes, failed_release, locate_calls, logical_reads);
    send_header(header);
    CloseHandle(output);
    return !strcmp(status, "ok") ? 0 : !strcmp(status, "cancelled") ? 3 : 1;
}
