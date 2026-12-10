/* Linux can carry the parent's pre-exec RSS into the child's high-water mark.
 * Start the measured process from this small executable, then read its wait4 counters. */
#define _DEFAULT_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <spawn.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/resource.h>
#include <sys/wait.h>
#include <unistd.h>

extern char **environ;

int main(int argc, char **argv)
{
    if (argc < 3)
        return 1;
    int metrics_fd = atoi(argv[1]);
    if (fcntl(metrics_fd, F_SETFD, FD_CLOEXEC) < 0) {
        perror("metrics fd");
        return 1;
    }
    pid_t pid;
    int error = posix_spawn(&pid, argv[2], NULL, NULL, &argv[2], environ);
    if (error) {
        errno = error;
        perror(argv[2]);
        return 1;
    }
    int status;
    struct rusage usage;
    while (wait4(pid, &status, 0, &usage) < 0) {
        if (errno == EINTR)
            continue;
        perror("wait4");
        return 1;
    }
    if (WIFSIGNALED(status))
        return 128 + WTERMSIG(status);
    if (WEXITSTATUS(status) != 0)
        return WEXITSTATUS(status);

    if (dprintf(metrics_fd, "%ld.%06ld %ld.%06ld %ld\n",
                (long)usage.ru_utime.tv_sec, (long)usage.ru_utime.tv_usec,
                (long)usage.ru_stime.tv_sec, (long)usage.ru_stime.tv_usec,
                usage.ru_maxrss) < 0) {
        perror("write resource counters");
        return 1;
    }
    return 0;
}
