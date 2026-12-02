/* Internal VHS Hi-Fi decoder state. GPL-3.0-or-later. */
#ifndef GUI_VHS_HIFI_PRIVATE_H
#define GUI_VHS_HIFI_PRIVATE_H

#include "gui_vhs_hifi.h"

#include <math.h>

#define VHS_HIFI_PI 3.14159265358979323846

enum {
    VHS_RF_RATE = 5000000,
    VHS_IQ_RATE = 500000,
    VHS_RF_HALF = 23,
    VHS_RF_RING = 64,
    VHS_IQ_HALF = 75,
    VHS_IQ_MAX_HALF = 123,
    VHS_IQ_FILTER_HZ = 170000,
    VHS_IQ_EDGE_GUARD_HZ = 20000,
    VHS_IQ_RING = 256,
    VHS_REPAIR_RING = 128,
    VHS_REPAIR_MAX = 56,
    VHS_AUDIO_HALF = 160,
    VHS_AUDIO_TAPS = 2 * VHS_AUDIO_HALF + 1,
    VHS_AUDIO_RING = 512,
    VHS_AUDIO_MAX_PHASES = 12,
    VHS_PCM_BATCH = 128
};

typedef struct { float b0, b1, a1; } vhs_shelf_t;

typedef struct {
    double carrier_hz[2];
    const char *searching, *left_locked, *right_locked, *stereo_locked;
} vhs_hifi_profile_t;

typedef struct {
    float previous_i, previous_q, power_reference;
    float dc, previous_hz, previous_delta;
    double power_sum, squared_power_sum, detune_sum;
    unsigned valid, rough, streak, good_windows, bad_windows;
    bool have_iq, locked;

    float pending[VHS_REPAIR_RING], previous_good;
    unsigned bad_run;
    bool have_anchor;

    float audio[VHS_AUDIO_RING * 2];
    float deemphasis, weighting, nr_shelf, envelope, fade;
} vhs_hifi_channel_t;

/* Coefficients are independent of stream position and survive seeks. */
/* Buffer one bounded RF block plus the preceding FIR support. Only the
 * independent carrier convolutions run on workers. FM phase, noise reduction,
 * lock tracking and callback delivery consume their results in source order. */
enum { VHS_PARALLEL_BLOCK=32768 };
typedef struct {
    float raw[VHS_RF_RING + VHS_PARALLEL_BLOCK];
    float input[VHS_IQ_RING + VHS_PARALLEL_BLOCK];
    float iq[VHS_PARALLEL_BLOCK][2][2];
    unsigned offset,rf_offset;
    gui_rf_parallel_fn run;
    void *pool;
} vhs_parallel_t;

struct gui_vhs_hifi_decoder {
    vhs_parallel_t *parallel;
    const vhs_hifi_profile_t *profile;
    unsigned rf_decimation, iq_decimation, lock_window, audio_phases, audio_step;
    int iq_half;
    bool complex_input;
    float rf_taps[VHS_RF_HALF + 1];
    float iq_i[2][VHS_IQ_MAX_HALF + 1], iq_q[2][VHS_IQ_MAX_HALF + 1];
    float center_i[2], center_q[2], demod_hz_per_rad;
    float audio_taps[VHS_AUDIO_MAX_PHASES][VHS_AUDIO_TAPS];
    vhs_shelf_t deemphasis, weighting, nr_shelf;
    float attack, release, dc_step;

    struct {
        gui_beta_hifi_status_t status;
        vhs_hifi_channel_t channel[2];
        float rf[VHS_RF_RING * 2], iq_i[VHS_IQ_RING * 2], iq_q[VHS_IQ_RING * 2];
        float pcm[VHS_PCM_BATCH * 2];
        uint64_t next_sample;
        unsigned rf_pos, iq_pos, iq_phase, repair_pos, audio_pos, audio_phase;
        unsigned window_count, pcm_count;
        uint64_t pcm_end_sample;
        double rf_power_sum;
        bool have_input;
    } stream;
};

static inline double vhs_i0(double value) {
    double sum = 1, term = 1;
    for (unsigned i = 1; i <= 12; ++i) {
        term *= (value * value) / (4.0 * i * i);
        sum += term;
    }
    return sum;
}

static inline double vhs_lowpass(double offset, double half, double cutoff, double beta) {
    double n = offset / (half + 1.0);
    double ideal = offset == 0 ? 2.0 * cutoff :
                   sin(2.0 * VHS_HIFI_PI * cutoff * offset) / (VHS_HIFI_PI * offset);
    return ideal * vhs_i0(beta * sqrt(1.0 - n * n)) / vhs_i0(beta);
}


void gui_vhs_hifi_pcm_init(gui_vhs_hifi_decoder_t *decoder, unsigned iq_rate);
void gui_vhs_hifi_pcm_consume_iq(gui_vhs_hifi_decoder_t *decoder, float iq[2][2],
                                uint64_t end_sample, gui_beta_hifi_pcm_callback_t callback,
                                void *context);
void gui_vhs_hifi_pcm_emit(gui_vhs_hifi_decoder_t *decoder,
                          gui_beta_hifi_pcm_callback_t callback, void *context);

#endif
