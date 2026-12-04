// Run against libjayjvm on Android. No JVM or game window is required.
#include <assert.h>
#include <pthread.h>
#include <stdint.h>
#include <time.h>
#include <unistd.h>

extern void jay_input_wait(uint64_t observed, double timeout);
extern void jay_input_wake(void);
extern void jay_input_set_movement(float x, float y);
extern void jay_input_add_key(int32_t key);

static double seconds(clockid_t clock) {
    struct timespec now;
    assert(clock_gettime(clock, &now) == 0);
    return (double)now.tv_sec + now.tv_nsec / 1e9;
}

static void *move_after_delay(void *unused) {
    (void)unused;
    struct timespec delay = { .tv_nsec = 20000000 };
    nanosleep(&delay, NULL);
    jay_input_set_movement(0.0f, -1.0f);
    return NULL;
}

int main(void) {
    // Also bounds failures of the indefinite waits below.
    alarm(5);
    double start = seconds(CLOCK_MONOTONIC);
    double cpu = seconds(CLOCK_THREAD_CPUTIME_ID);
    jay_input_wait(0, 0.080);
    assert(seconds(CLOCK_MONOTONIC) - start >= 0.078);
    assert(seconds(CLOCK_THREAD_CPUTIME_ID) - cpu < 0.020);

    jay_input_wake();
    jay_input_wait(0, -1.0);  // An empty event posted before waiting is visible.
    pthread_t input;
    assert(pthread_create(&input, NULL, move_after_delay, NULL) == 0);
    jay_input_wait(1, -1.0);  // A movement event can wake a sleeping main thread.
    assert(pthread_join(input, NULL) == 0);
    jay_input_add_key(257);
    jay_input_wait(3, -1.0);  // Even with matching generations a queued key needs dispatch.
    return 0;
}
