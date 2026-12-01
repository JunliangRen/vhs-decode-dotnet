#include "../preview_fp_state.h"

#include <fenv.h>
#include <float.h>
#include <stdio.h>
#include <string.h>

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

int main(void) {
    const preview_fp_state initial = preview_fp_get();
    int result = check_fp_state();
    preview_fp_set(initial);
    if (result) fprintf(stderr, "Realtime floating-point state test failed at check %d\n", result);
    return result;
}
