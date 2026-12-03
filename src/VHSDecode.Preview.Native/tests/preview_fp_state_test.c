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

typedef struct preview_handle preview_handle;
typedef preview_handle *(*preview_open_rf_fn)(int source, int pal, int full, uint32_t rate, int audio);
typedef preview_handle *(*preview_open_cvbs_fn)(int pal, int full, uint32_t rate, int restore);
typedef void (*preview_close_fn)(preview_handle *handle);

static bool expect_handle(preview_handle *handle, bool valid, preview_close_fn close) {
    bool opened = handle != NULL;
    if (opened) close(handle);
    return opened == valid;
}

static bool check_open_contract(preview_open_rf_fn open_v8, preview_open_rf_fn open_v9,
                                preview_open_cvbs_fn open_cvbs, preview_close_fn close) {
    static const uint32_t video_rates[] = {20000000u, 40000000u};
    static const uint32_t vhs_hifi_rates[] = {8000000u, 8192000u, 10000000u, 20000000u, 40000000u};
    for (int pal = 0; pal <= 1; ++pal) {
        for (int source = 0; source <= 10; ++source) {
            for (size_t i = 0; i < sizeof(video_rates) / sizeof(video_rates[0]); ++i) {
                const bool supported_v9 = source != 10 || pal != 0;
                if (!expect_handle(open_v8(source, pal, 1, video_rates[i], 0), true, close) ||
                    !expect_handle(open_v9(source, pal, 1, video_rates[i], 0), supported_v9, close)) {
                    fprintf(stderr, "Unexpected video open result for wire source %d, PAL %d, rate %u\n",
                            source, pal, (unsigned)video_rates[i]);
                    return false;
                }
            }
        }
        for (size_t i = 0; i < sizeof(vhs_hifi_rates) / sizeof(vhs_hifi_rates[0]); ++i)
            if (!expect_handle(open_v9(0, pal, 0, vhs_hifi_rates[i], 1), true, close)) return false;
        for (size_t i = 0; i < sizeof(video_rates) / sizeof(video_rates[0]); ++i) {
            if (!expect_handle(open_cvbs(pal, 0, video_rates[i], 0), true, close) ||
                !expect_handle(open_cvbs(pal, 1, video_rates[i], 1), true, close)) return false;
        }
    }
    /* v8 deliberately retains the legacy default for unknown source numbers. */
    return expect_handle(open_v8(99, 0, 0, 20000000u, 0), true, close)
        && expect_handle(open_v8(-1, 1, 0, 20000000u, -1), true, close)
        && expect_handle(open_v8(0, 0, 0, 20000000u, 99), true, close)
        && expect_handle(open_v9(0, 0, 0, 20000000u, -1), true, close)
        && expect_handle(open_v8(0, 1, 0, 8000000u, 1), true, close)
        && expect_handle(open_v9(0, 0, 0, 10000000u, 1), true, close)
        && expect_handle(open_v9(99, 0, 0, 20000000u, 0), false, close)
        && expect_handle(open_v9(-1, 1, 0, 20000000u, 0), false, close)
        && expect_handle(open_v9(10, 0, 0, 20000000u, 0), false, close)
        && expect_handle(open_v9(10, 1, 0, 20000000u, 5), false, close)
        && expect_handle(open_v9(10, 1, 0, 20000000u, 99), false, close)
        && expect_handle(open_v9(10, 1, 0, 20000000u, 3), true, close)
        && expect_handle(open_v9(10, 1, 0, 20000000u, 4), true, close)
        && expect_handle(open_v9(10, 1, 0, 20000000u, 6), false, close)
        && expect_handle(open_v9(0, 1, 0, 12000000u, 1), false, close)
        && expect_handle(open_cvbs(0, 0, 10000000u, 1), false, close);
}

static int check_library(const char *path) {
    static const char *const exported_names[] = {
        "realtime_close", "realtime_enable_signal", "realtime_finish", "realtime_has_dts",
        "realtime_lock_flags", "realtime_open_cvbs", "realtime_open_v8", "realtime_open_v9",
        "realtime_process", "realtime_reset", "realtime_set_threads", "realtime_signal"
    };
#ifdef _WIN32
    (void)path;
    HMODULE library = LoadLibraryW(L"vhsdecode_realtime_preview.dll");
    if (!library) {
        fprintf(stderr, "Could not load Realtime library: %lu\n", (unsigned long)GetLastError());
        return 10;
    }
    int result = 0;
#else
    if (fesetround(FE_UPWARD) != 0) return 9;
    const preview_fp_state before = preview_fp_get();
    void *library = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!library) {
        fprintf(stderr, "Could not load Realtime library: %s\n", dlerror());
        return 10;
    }
    const preview_fp_state after = preview_fp_get();
    int result = memcmp(&before, &after, sizeof(before)) == 0 ? 0 : 11;
#endif

    for (size_t i = 0; i < sizeof(exported_names) / sizeof(exported_names[0]); ++i) {
#ifdef _WIN32
        if (GetProcAddress(library, exported_names[i])) continue;
#else
        if (dlsym(library, exported_names[i])) continue;
#endif
        fprintf(stderr, "Missing Realtime ABI symbol: %s\n", exported_names[i]);
        if (!result) result = 13;
    }

    if (!result) {
#ifdef _WIN32
        preview_open_rf_fn open_v8 = (preview_open_rf_fn)GetProcAddress(library, "realtime_open_v8");
        preview_open_rf_fn open_v9 = (preview_open_rf_fn)GetProcAddress(library, "realtime_open_v9");
        preview_open_cvbs_fn open_cvbs = (preview_open_cvbs_fn)GetProcAddress(library, "realtime_open_cvbs");
        preview_close_fn close = (preview_close_fn)GetProcAddress(library, "realtime_close");
#else
        preview_open_rf_fn open_v8 = (preview_open_rf_fn)dlsym(library, "realtime_open_v8");
        preview_open_rf_fn open_v9 = (preview_open_rf_fn)dlsym(library, "realtime_open_v9");
        preview_open_cvbs_fn open_cvbs = (preview_open_cvbs_fn)dlsym(library, "realtime_open_cvbs");
        preview_close_fn close = (preview_close_fn)dlsym(library, "realtime_close");
#endif
        if (!check_open_contract(open_v8, open_v9, open_cvbs, close)) result = 14;
    }

#ifdef _WIN32
    FreeLibrary(library);
#else
    dlclose(library);
#endif
    return result;
}

int main(int argc, char **argv) {
    const preview_fp_state initial = preview_fp_get();
    int result = check_fp_state();
    if (!result) result = check_worker_fp_state();
#ifdef _WIN32
    (void)argc;
    (void)argv;
    if (!result) result = check_library(NULL);
#else
    if (!result) result = argc == 2 ? check_library(argv[1]) : 12;
#endif
    preview_fp_set(initial);
    if (result) fprintf(stderr, "Realtime floating-point state test failed at check %d\n", result);
    return result;
}
