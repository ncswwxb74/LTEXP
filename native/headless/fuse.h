#pragma once
#include <stddef.h>
#include <stdint.h>
struct fuse_args;
struct fuse_opt { const char *templ; unsigned long offset; int value; };
#define FUSE_OPT_END { NULL, 0, 0 }
static inline int fuse_opt_parse(struct fuse_args *args, void *data,
    const struct fuse_opt *options, int (*callback)(void *, const char *, int, struct fuse_args *))
{
    (void)args; (void)data; (void)options; (void)callback;
    return -1;
}
typedef int64_t fuse_off_t;
struct fuse_timespec { int64_t tv_sec, tv_nsec; };
struct fuse_statvfs { uint64_t unused; };
