/* Internal NTSC Beta HiFi decoder state. GPL-3.0-or-later. */
#ifndef GUI_BETA_HIFI_PRIVATE_H
#define GUI_BETA_HIFI_PRIVATE_H

#include "gui_beta_hifi.h"

#include <string.h>

#define BETA_PI 3.14159265358979323846
#define BETA_RF_TAPS 81
#define BETA_IQ_TAPS 639
#define BETA_AUDIO_TAPS 2501
#define BETA_AUDIO_HISTORY 224
#define BETA_CAL_POINTS 300
#define BETA_REPAIR_DELAY 96
#define BETA_PCM_BATCH 256
#define BETA_IQ_RATE 500000.0
#define BETA_FIELD_IQ (500000.0 * 1001.0 / 60000.0)

typedef struct { double b0, b1, b2, a1, a2, z1, z2; } beta_biquad_t;
typedef struct { beta_biquad_t l, r; } beta_stereo_filter_t;
typedef void (*beta_iq_pair_t)(const float *,const float *,const float *,
                               double *,double *);

typedef struct {
    beta_stereo_filter_t eq, notch[2], high[2], fallback[2], top[2];
    beta_stereo_filter_t low, top_low, upper;
    double wide_power, high_power, fallback_power, top_power;
    double wide_sum, high_sum, fallback_sum, top_sum;
    double gain, shelf, top_gain, start_gain, start_shelf, start_top;
    int tick;
} beta_audio_t;

typedef struct {
    float real[BETA_IQ_TAPS * 2], imag[BETA_IQ_TAPS * 2];
    double osc_re, osc_im, step_re, step_im;
    double prev_re, prev_im, reference;
    beta_biquad_t power_filter;
    bool previous;
} beta_carrier_t;

typedef struct {
    double previous_good;
    double pending[BETA_REPAIR_DELAY];
    bool invalid[BETA_REPAIR_DELAY], previous_valid;
    int bad_run;
} beta_repair_t;

enum { BETA_GROUP_BATCH=8192 };
typedef struct {
    double real[2],imag[2],power[2];
} beta_pair_sample;
typedef struct {
    float reduced[BETA_GROUP_BATCH];
    beta_pair_sample result[2][BETA_GROUP_BATCH/10+1];
} beta_group_buffer;

typedef struct {
    gui_beta_hifi_status_t status;
    float rf_taps[BETA_RF_TAPS], iq_taps[BETA_IQ_TAPS];
    float rf_history[BETA_RF_TAPS * 2];
    float resample_taps[BETA_AUDIO_TAPS];
    double audio_history[2][BETA_AUDIO_HISTORY];
    beta_carrier_t carrier[4];
    beta_biquad_t audio_low[2][3], audio_high[2];
    beta_repair_t repair[2];
    beta_audio_t audio;
    double calibration[BETA_CAL_POINTS][5];
    double midpoint, input_power, gate;
    float pcm[BETA_PCM_BATCH * 2];
    size_t pcm_count;
    uint64_t last_pcm_end;
    uint64_t expected_sample, iq_count, resample_count, resample_next;
    uint64_t last_switch, last_good_switch, calibration_iq_start;
    int rf_pos, rf_phase, iq_pos, iq_phase, cal_phase, cal_count, cal_next;
    int candidate_run, candidate_head, head;
    int bad_count;
    bool have_position, have_head;
} beta_stream_t;

typedef struct {
    gui_beta_hifi_iq_kernel_t requested, active;
    beta_iq_pair_t iq_pair;
} beta_kernel_t;

/* The caller owns the lane itself; the decoder retains the reusable buffer across resets. */
typedef struct {
    gui_rf_lane_runner_t runner;
    beta_group_buffer *buffer;
} beta_workspace_t;

struct gui_beta_hifi_decoder {
    beta_stream_t stream;
    beta_kernel_t kernel;
    beta_workspace_t workspace;
};

/* Production builds enable fast-math; arithmetic isfinite() checks can then
 * disappear. Inspect IEEE bits so malformed RF cannot enter filter history. */
static inline bool beta_finite(double value) {
    uint64_t bits;
    _Static_assert(sizeof(bits)==sizeof(value),"IEEE binary64 required");
    memcpy(&bits,&value,sizeof(bits));
    return (bits&UINT64_C(0x7ff0000000000000))!=UINT64_C(0x7ff0000000000000);
}

static inline double beta_filter(beta_biquad_t *f, double x) {
    double y = f->b0 * x + f->z1;
    f->z1 = f->b1 * x - f->a1 * y + f->z2;
    f->z2 = f->b2 * x - f->a2 * y;
    return y;
}

static inline beta_biquad_t beta_coeff(double b0, double b1, double b2,
                                double a1, double a2) {
    beta_biquad_t result = {b0,b1,b2,a1,a2,0,0};
    return result;
}


void gui_beta_hifi_set_reason(gui_beta_hifi_decoder_t *decoder, const char *reason);
void gui_beta_hifi_unlock(gui_beta_hifi_decoder_t *decoder, const char *reason);
void gui_beta_hifi_recover_iq(gui_beta_hifi_decoder_t *decoder,
                              double real[4], double imaginary[4], double power[4],
                              uint64_t end_sample, gui_beta_hifi_pcm_callback_t callback,
                              void *context);

void gui_beta_hifi_pcm_reset(beta_audio_t *audio);
void gui_beta_hifi_pcm_resample(gui_beta_hifi_decoder_t *decoder, double left, double right,
                                uint64_t end_sample, gui_beta_hifi_pcm_callback_t callback,
                                void *context);
void gui_beta_hifi_pcm_emit(gui_beta_hifi_decoder_t *decoder,
                           gui_beta_hifi_pcm_callback_t callback, void *context);

#endif
