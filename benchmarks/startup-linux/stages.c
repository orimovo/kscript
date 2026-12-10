#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <time.h>

static uint64_t stamps[11];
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
    tracking = 1;
    __real_InitializeModules(module, modules, count, functions, nfunctions);
    tracking = 0;
    stamps[8] = timestamp();
}

extern void *__real_RhpGetModuleSection(void *handle, int type, int *length);
void *__wrap_RhpGetModuleSection(void *handle, int type, int *length) {
    void *section = __real_RhpGetModuleSection(handle, type, length);
    // ReadyToRunSectionType identifiers from the .NET 10 runtime.
    if (tracking) {
        unsigned slot = type == 207 ? 4 : type == 204 ? 5 : type == 201 ? 6 : type == 206 ? 7 : 0;
        if (slot && !stamps[slot]) stamps[slot] = timestamp();
    }
    return section;
}

extern int __real___managed__Main(int argc, char **argv);
int __wrap___managed__Main(int argc, char **argv) {
    stamps[9] = timestamp();
    int result = __real___managed__Main(argc, argv);
    stamps[10] = timestamp();
    // Write only after managed Main returns, leaving all startup phases free of diagnostic I/O.
    for (unsigned i = 0; i < sizeof(stamps) / sizeof(stamps[0]); ++i)
        fprintf(stderr, "%s%llu", i ? " " : "", (unsigned long long)stamps[i]);
    fputc('\n', stderr);
    return result;
}
