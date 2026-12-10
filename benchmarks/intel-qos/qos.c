#include <mach/mach.h>
#include <pthread.h>
#include <pthread/qos.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

/* Used only by the temporary diagnostic build. Record the calling thread's actual kernel CPU totals. */
static void sample(int stage, int parent, int before, int enabled, int attempted, int result)
{
    const char *descriptor = getenv("KSCRIPT_QOS_REPORT_FD");
    if (!descriptor) return;
    struct timespec ts;
    thread_basic_info_data_t thread = {0};
    mach_msg_type_number_t count = THREAD_BASIC_INFO_COUNT;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) ||
        thread_info(pthread_mach_thread_np(pthread_self()), THREAD_BASIC_INFO, (thread_info_t)&thread, &count) != KERN_SUCCESS)
        _exit(122);
    int64_t values[] = {stage, parent, before, enabled, attempted, result, qos_class_self(),
        (int64_t)ts.tv_sec * 1000000000 + ts.tv_nsec,
        (int64_t)thread.user_time.seconds * 1000000 + thread.user_time.microseconds,
        (int64_t)thread.system_time.seconds * 1000000 + thread.system_time.microseconds};
    if (write(atoi(descriptor), values, sizeof(values)) != sizeof(values)) _exit(123);
}

int ks_parent_qos(void)
{
    return qos_class_self();
}

void ks_begin_worker(int parent)
{
    qos_class_t before = qos_class_self();
    const char *setting = getenv("KSCRIPT_QOS_INHERIT");
    int enabled = setting && !strcmp(setting, "1");
    int high_parent = parent == QOS_CLASS_USER_INITIATED || parent == QOS_CLASS_USER_INTERACTIVE;
    int attempt = enabled && high_parent && (int)before < parent;
    int result = attempt ? pthread_set_qos_class_self_np((qos_class_t)parent, 0) : 0;
    sample(1, parent, before, enabled, attempt, result);
}

void ks_end_worker(int parent)
{
    sample(2, parent, 0, 0, 0, 0);
}
