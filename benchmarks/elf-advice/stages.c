#define _GNU_SOURCE
#include <stdbool.h>
#include <unistd.h>
#include <stdlib.h>
#include <errno.h>
#include <sys/mman.h>
#include <stdint.h>
#include <stdio.h>
#include <time.h>

static uint64_t stamps[12];
static int advice_result;
extern unsigned char ks_hydrated_start[], ks_hydrated_end[];
static _Thread_local int tracking;
static uint64_t timestamp(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return UINT64_C(1000000000) * (uint64_t)t.tv_sec + (uint64_t)t.tv_nsec;
}

static void preinit(void) { stamps[0] = timestamp(); }
__attribute__((section(".preinit_array"), used)) static void (*const preinit_ptr)(void) = preinit;

extern bool __real_RhInitialize(bool is_dll);
bool __wrap_RhInitialize(bool is_dll) {
    stamps[1] = timestamp();
    bool ok = __real_RhInitialize(is_dll);
    stamps[2] = timestamp();
    return ok;
}

extern void __real_InitializeModules(void *module, void **modules, int count, void **functions, int nfunctions);
void __wrap_InitializeModules(void *module, void **modules, int count, void **functions, int nfunctions) {
    stamps[3] = timestamp();
    const char *enabled = getenv("KS_PROBE_PREFAULT");
    if (enabled && enabled[0] == '1') {
        uintptr_t page = (uintptr_t)sysconf(_SC_PAGESIZE);
        uintptr_t lo = ((uintptr_t)ks_hydrated_start + page - 1) & ~(page - 1);
        uintptr_t hi = (uintptr_t)ks_hydrated_end & ~(page - 1);
        if (hi <= lo) advice_result = -EINVAL;
        else if (madvise((void *)lo, hi - lo, MADV_POPULATE_WRITE) != 0) advice_result = -errno;
        else advice_result = 1;
    }
    stamps[4] = timestamp();
    tracking = 1;
    __real_InitializeModules(module, modules, count, functions, nfunctions);
    tracking = 0;
    stamps[9] = timestamp();
}

extern void *__real_RhpGetModuleSection(void *handle, int type, int *length);
void *__wrap_RhpGetModuleSection(void *handle, int type, int *length) {
    void *section = __real_RhpGetModuleSection(handle, type, length);
    // ReadyToRunSectionType identifiers from the .NET 10 runtime.
    if (tracking) {
        unsigned slot = type == 207 ? 5 : type == 204 ? 6 : type == 201 ? 7 : type == 206 ? 8 : 0;
        if (slot && !stamps[slot]) stamps[slot] = timestamp();
    }
    return section;
}

extern int __real___managed__Main(int argc, char **argv);
int __wrap___managed__Main(int argc, char **argv) {
    stamps[10] = timestamp();
    int result = __real___managed__Main(argc, argv);
    stamps[11] = timestamp();
    // Write only after managed Main returns, leaving all startup phases free of diagnostic I/O.
    for (unsigned i = 0; i < sizeof(stamps) / sizeof(stamps[0]); ++i)
        fprintf(stderr, "%s%llu", i ? " " : "", (unsigned long long)stamps[i]);
    fprintf(stderr, " %d\n", advice_result);
    return result;
}
