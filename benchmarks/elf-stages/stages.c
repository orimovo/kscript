#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <time.h>

static uint64_t stamps[7];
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
    __real_InitializeModules(module, modules, count, functions, nfunctions);
    stamps[4] = timestamp();
}

extern int __real___managed__Main(int argc, char **argv);
int __wrap___managed__Main(int argc, char **argv) {
    stamps[5] = timestamp();
    int result = __real___managed__Main(argc, argv);
    stamps[6] = timestamp();
    // Write only after managed Main returns, leaving all startup phases free of diagnostic I/O.
    for (unsigned i = 0; i < sizeof(stamps) / sizeof(stamps[0]); ++i)
        fprintf(stderr, "%s%llu", i ? " " : "", (unsigned long long)stamps[i]);
    fputc('\n', stderr);
    return result;
}
