#include <stdint.h>
#include <stddef.h>
#include <sys/mman.h>
#include <unistd.h>
struct fixup { int32_t to_slot, to_value; };
extern const struct fixup __start_ks_fixups[], __stop_ks_fixups[];
static inline uintptr_t slot(const struct fixup *r) { return (uintptr_t)&r->to_slot + (intptr_t)r->to_slot; }
static void apply(void) {
#ifdef PROBE_PREFAULT
    size_t page=(size_t)sysconf(_SC_PAGESIZE);
    uintptr_t first=slot(__start_ks_fixups)&~(page-1), end=(slot(__stop_ks_fixups-1)+page)&~(page-1);
    madvise((void*)first,end-first,MADV_POPULATE_WRITE);
#endif
    for (const struct fixup *r=__start_ks_fixups; r!=__stop_ks_fixups; ++r) {
        *(uintptr_t*)slot(r)=(uintptr_t)&r->to_value + (intptr_t)r->to_value;
    }
}
__attribute__((section(".preinit_array"),used)) static void (*const init)(void)=apply;
