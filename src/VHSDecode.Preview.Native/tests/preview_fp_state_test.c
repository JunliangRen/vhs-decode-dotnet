#include "../preview_worker.h"

#include <fenv.h>
#include <float.h>
#include <stdio.h>
#include <string.h>
#ifndef _WIN32
#include <dlfcn.h>
#endif

static int check_fp_state(void) {
    if (fesetround(FE_DOWNWARD) != 0) return 1;
    const preview_fp_state host = preview_fp_get();
    const preview_fp_state dsp = preview_fp_flush_subnormals(host);
    if (memcmp(&host, &dsp, sizeof(host)) == 0) return 2;

    preview_fp_set(dsp);
    const preview_fp_state active = preview_fp_get();
    if (memcmp(&active, &dsp, sizeof(dsp)) != 0 || fegetround() != FE_DOWNWARD) return 3;
    volatile float normal = FLT_MIN;
    volatile float factor = 0.5f;
    float flushed = normal * factor;
    if (flushed != 0.0f) return 4;

    preview_fp_set(host);
    const preview_fp_state restored = preview_fp_get();
    if (memcmp(&restored, &host, sizeof(host)) != 0 || fegetround() != FE_DOWNWARD) return 5;
    float subnormal = normal * factor;
    return subnormal > 0.0f && subnormal < FLT_MIN ? 0 : 6;
}

static void capture_fp_state(void *context) {
    preview_fp_state *state = context;
    *state = preview_fp_get();
}

static int check_worker_fp_state(void) {
    preview_lane lane = {0};
    if (!preview_init_lane(&lane)) return 7;

    const preview_fp_state host = preview_fp_get();
    const preview_fp_state states[] = {preview_fp_flush_subnormals(host), host};
    int result = 0;
    for (size_t i = 0; i < sizeof(states) / sizeof(states[0]); ++i) {
        preview_fp_set(states[i]);
        preview_fp_state received;
        preview_start_lane(&lane, capture_fp_state, &received);
        preview_wait_lane(&lane);
        if (memcmp(&received, &states[i], sizeof(received)) != 0) result = 8;
    }
    preview_stop_lane(&lane);
    return result;
}

#ifndef _WIN32
static int check_library_fp_state(const char *path) {
    if (fesetround(FE_UPWARD) != 0) return 9;
    const preview_fp_state before = preview_fp_get();
    void *library = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!library) {
        fprintf(stderr, "Could not load Realtime library: %s\n", dlerror());
        return 10;
    }
    const preview_fp_state after = preview_fp_get();
    dlclose(library);
    return memcmp(&before, &after, sizeof(before)) == 0 ? 0 : 11;
}
#endif

int main(int argc, char **argv) {
    const preview_fp_state initial = preview_fp_get();
    int result = check_fp_state();
    if (!result) result = check_worker_fp_state();
#ifndef _WIN32
    if (!result) result = argc == 2 ? check_library_fp_state(argv[1]) : 12;
#else
    (void)argc;
    (void)argv;
#endif
    preview_fp_set(initial);
    if (result) fprintf(stderr, "Realtime floating-point state test failed at check %d\n", result);
    return result;
}
