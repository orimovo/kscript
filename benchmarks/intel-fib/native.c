#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
#include <sys/resource.h>
#include <unistd.h>

#ifdef CONTROL
/* A fixed amount of work, independent of either runtime and printed to defeat dead-code elimination. */
int main(void)
{
    uint32_t v = 17;
    for (int i = 0; i < 16000000; ++i) {
        v ^= v << 13;
        v ^= v >> 17;
        v ^= v << 5;
    }
    printf("%u\n", v);
    return 0;
}
#else
/* Both runtimes write the same kernel clock and whole-process counters to inherited descriptor 3. */
void fib_mark(int stage)
{
    struct timespec t;
    struct rusage r;
    if (clock_gettime(CLOCK_MONOTONIC, &t) || getrusage(RUSAGE_SELF, &r)) _exit(122);
    int64_t record[] = {stage, (int64_t)t.tv_sec * 1000000000 + t.tv_nsec,
        (int64_t)r.ru_utime.tv_sec * 1000000 + r.ru_utime.tv_usec,
        (int64_t)r.ru_stime.tv_sec * 1000000 + r.ru_stime.tv_usec, r.ru_nvcsw, r.ru_nivcsw};
    if (write(3, record, sizeof(record)) != sizeof(record)) _exit(123);
}
#ifdef NODE_PHASE
#include <node_api.h>
static napi_value call(napi_env env, napi_callback_info info)
{
    size_t argc = 1;
    napi_value arg;
    int32_t stage;
    if (napi_get_cb_info(env, info, &argc, &arg, NULL, NULL) != napi_ok || argc != 1 ||
        napi_get_value_int32(env, arg, &stage) != napi_ok) abort();
    fib_mark(stage);
    return NULL;
}
static napi_value init(napi_env env, napi_value exports)
{
    napi_value callback;
    if (napi_create_function(env, "mark", NAPI_AUTO_LENGTH, call, NULL, &callback) != napi_ok) abort();
    return callback;
}
NAPI_MODULE(fibphase, init)
#endif
#endif
