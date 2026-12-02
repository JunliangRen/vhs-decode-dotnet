#ifndef VHSDECODE_PREVIEW_FP_STATE_H
#define VHSDECODE_PREVIEW_FP_STATE_H

#include <stdint.h>

/* Save the caller's control mode, copy it to each DSP worker, and restore it
 * around host callbacks. Flush subnormals in the DSP paths that opt into it. */
#if defined(__x86_64__) || defined(_M_X64)
#include <xmmintrin.h>
typedef unsigned preview_fp_state;

static inline preview_fp_state preview_fp_get(void) {
    return _mm_getcsr();
}

static inline void preview_fp_set(preview_fp_state state) {
    _mm_setcsr(state);
}

static inline preview_fp_state preview_fp_flush_subnormals(preview_fp_state state) {
    return state | _MM_FLUSH_ZERO_ON | 0x0040u;
}
#elif defined(__aarch64__) || defined(_M_ARM64)
#if !defined(__GNUC__) || defined(__clang__)
#include <arm_acle.h>
#endif
typedef struct {
    uint64_t control;
    uint64_t status;
} preview_fp_state;

static inline preview_fp_state preview_fp_get(void) {
#if defined(__GNUC__) && !defined(__clang__)
    /* GCC 11 provides these built-ins before the generic ACLE register intrinsics. */
    return (preview_fp_state){ __builtin_aarch64_get_fpcr64(), __builtin_aarch64_get_fpsr64() };
#else
    return (preview_fp_state){ __arm_rsr64("fpcr"), __arm_rsr64("fpsr") };
#endif
}

static inline void preview_fp_set(preview_fp_state state) {
#if defined(__GNUC__) && !defined(__clang__)
    __builtin_aarch64_set_fpcr64(state.control);
    __builtin_aarch64_set_fpsr64(state.status);
#else
    __arm_wsr64("fpcr", state.control);
    __arm_wsr64("fpsr", state.status);
#endif
}

static inline preview_fp_state preview_fp_flush_subnormals(preview_fp_state state) {
    state.control |= UINT64_C(1) << 24;  /* FPCR.FZ */
    return state;
}
#else
#error "Realtime Preview requires a supported floating-point control implementation."
#endif

#endif
