#define _POSIX_C_SOURCE 200809L
#include <stdio.h>
#include <time.h>

int main(int argc, char **argv)
{
    if (argc > 1) {
        struct timespec ts;
        if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0)
            return 1;
        fprintf(stderr, "%lld\n", (long long)ts.tv_sec * 1000000000 + ts.tv_nsec);
    }
    return 0;
}
