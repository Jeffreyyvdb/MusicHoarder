// Preloaded into the API to stand in for a music folder on a network mount: every open of a file
// under one of the folders in SLOW_OPEN_UNDER (split by ':') first waits SLOW_OPEN_MS. Reads and directory listings are not delayed.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

static void delay(const char *path, int flags) {
  static const char *under;
  static long ms = -1;
  if (ms < 0) {
    under = getenv("SLOW_OPEN_UNDER");
    const char *given = getenv("SLOW_OPEN_MS");
    ms = given ? atol(given) : 0;
  }
  if (!under || !ms || !path || (flags & O_DIRECTORY)) return;
  const char *folder = under;
  for (;;) {
    size_t length = strcspn(folder, ":");
    if (length && !strncmp(path, folder, length)) break;
    if (!folder[length]) return;
    folder += length + 1;
  }
  struct timespec wait = {ms / 1000, (ms % 1000) * 1000000L};
  nanosleep(&wait, NULL);
}

#define WRAP(name)                                                  \
  int name(const char *path, int flags, ...) {                      \
    static int (*real)(const char *, int, ...);                     \
    if (!real) real = (int (*)(const char *, int, ...))dlsym(RTLD_NEXT, #name); \
    va_list rest;                                                   \
    va_start(rest, flags);                                          \
    mode_t mode = flags & (O_CREAT | O_TMPFILE) ? va_arg(rest, mode_t) : 0; \
    va_end(rest);                                                   \
    delay(path, flags);                                             \
    return real(path, flags, mode);                                 \
  }

WRAP(open)
WRAP(open64)
