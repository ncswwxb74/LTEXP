#pragma once
#include <stddef.h>
#include <stdint.h>
#include <string.h>
struct fuse_args { int argc; char **argv; int allocated; };
#define FUSE_ARGS_INIT(argc, argv) { argc, argv, 0 }
struct fuse_opt { const char *templ; unsigned long offset; int value; };
#define FUSE_OPT_END { NULL, 0, 0 }
/* The formatter uses only the default Windows tape backend options.
 * Reject backend overrides instead of linking the WinFsp option parser. */
static inline int fuse_opt_parse(struct fuse_args *args, void *data,
    const struct fuse_opt *options, int (*callback)(void *, const char *, int, struct fuse_args *))
{
    (void)data; (void)options; (void)callback;
    if (!args) return -1;
    for (int i = 1; i < args->argc; ++i)
        if (args->argv[i] && !strncmp(args->argv[i], "-o", 2)) return -1;
    return 0;
}
typedef int64_t fuse_off_t;
struct fuse_timespec { int64_t tv_sec, tv_nsec; };
struct fuse_statvfs { uint64_t unused; };
