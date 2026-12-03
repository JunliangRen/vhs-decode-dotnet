#ifndef GUI_RF_PREVIEW_INTERNAL_H
#define GUI_RF_PREVIEW_INTERNAL_H

#include "gui_rf_preview_session.h"
#include "gui_ld_rf_demod.h"
#include "cvbs_frontend.h"
#include <math.h>
#include <string.h>

#if defined(__SSE2__) && !defined(GUI_RF_FORCE_SCALAR_IQ)
#include <emmintrin.h>
#define GUI_RF_PACKED_IQ 1
#else
#define GUI_RF_PACKED_IQ 0
#endif

#define RF_PI 3.14159265358979323846
#define RF_VIDEO_RATE 5000000.0
#define RF_RING_SIZE (1u << 19)
#define RF_RING_MASK (RF_RING_SIZE - 1u)
#define RF_PULSE_SIZE 2048u
#define RF_MAX_LINES 320
#define RF_LEVEL_GRACE 250000u /* 50 ms at the 5 MHz working rate. */

typedef struct { float b0, b1, b2, a1, a2, z1, z2; } rf_biquad_t;
#if GUI_RF_PACKED_IQ
/* Four independent IIR streams, never four adjacent samples or serial stages.
 * Unaligned loads keep decoder allocation portable on both x86 and x64. */
typedef struct {
    float b0[4],b1[4],b2[4],a1[4],a2[4],z1[4],z2[4];
} rf_biquad4_t;
#endif
typedef struct { double re, im; } rf_complex_t;
typedef enum { RF_PULSE_NONE, RF_PULSE_EQ, RF_PULSE_H, RF_PULSE_V } rf_pulse_kind_t;

/* Hybrid Full-mode background levels: the IRE-domain constants live in
 * gui_rf_preview.h (RF_HYBRID_*) - shared with the CVBS full-frame decode
 * so the two decoders can never drift apart. The derivation is documented
 * there (translated from tbc-tools OutputWriter's fixed 16-bit TBC offsets,
 * commit 063d83e: NTSC 0x0d48, PAL 0x0708). */
typedef struct {
    int width, height, active_first, eq_count;
    double line_us, blank_hz, sync_hz, hz_ire, carrier_hz;
    double burst_start_us, burst_end_us, active_start_us, active_end_us;
    double deemph_zero, deemph_pole;
    double fm_center, rf_low, rf_high, chroma_lowpass;
    int rf_highpass_sections, chroma_sections;
    double shelf_gain, shelf_mid, shelf_q;
    bool beta_rotation;
    double hybrid_black_ire, hybrid_span_ire;
} rf_profile_t;

typedef struct {
    float color_rows[3][RF_MAX_LINES][GUI_RF_FRAME_MAX_WIDTH];
    double nr_pair[3][RF_MAX_LINES/2][(GUI_RF_FRAME_MAX_WIDTH+1)/2];
    double nr_rows[5][RF_MAX_LINES/2][(GUI_RF_FRAME_MAX_WIDTH+1)/2];
    double nr_vertical[5][(GUI_RF_FRAME_MAX_WIDTH+1)/2];
    double nr_derivative[5][(GUI_RF_FRAME_MAX_WIDTH+1)/2];
    double nr_zero[(GUI_RF_FRAME_MAX_WIDTH+1)/2];
    bool nr_valid[RF_MAX_LINES/2];
} rf_svhs_scratch_t;

/* Edge classification and measured horizontal references. */
typedef struct {
    bool in_pulse;
    double pulse_start, previous_sync;
    double last_h, previous_h, last_h_width, previous_h_width;
    double first_eq, last_pulse, last_pulse_end, first_v;
    int eq_run, v_run, candidate_v_run, good_h;
    bool have_short_broad, have_split_broad, split_broad_weak;
    double short_broad_start, short_broad_end, split_broad_start;
    double split_tail_start, split_tail_end;
    double split_follow_start[3], split_follow_end[3];
    int split_follow_count;
    rf_pulse_kind_t last_kind;
    double h_positions[RF_PULSE_SIZE];
    unsigned h_head, h_count;
    double h_width_avg;
} rf_pulse_history;

/* Pending field boundaries and last examined recovery candidates. */
typedef struct {
    double pal_checked_field_start;
    double field_start;
    int field_parity;
    bool have_field;
    double cvbs_checked_start;
    double cvbs_pending_candidate_start;
} rf_field_timing;

struct gui_rf_decoder {
    gui_rf_format_t format;
    gui_rf_profile_t profile;
    rf_profile_t p;
    double raw_rate;
    unsigned raw_decimation;
    gui_ld_rf_demod_t ld_demod;
    int cvbs_mode; /* 0: RF, 1: direct composite, 2: DdD AC restoration */
    cvbs_frontend_t cvbs;
    uint64_t cvbs_sync_retry;
    bool full_frame;   /* Active/Full display mode (see set_frame_mode). */
    float *storage, *luma, *sync, *ci, *cq, *envelope, *sync_luma, *secam_fm;
    uint8_t *rgba;
    int16_t *signal;
    uint64_t next_raw, low_first, low_last;
    bool have_raw, have_low;
    float *mesecam_i,*mesecam_q;
    rf_biquad_t rf_hp[6], rf_lp, yi[4], yq[4], ui[4], uq[4], luma_deemph;
#if GUI_RF_PACKED_IQ
    rf_biquad4_t beta_iq[4];
#endif
    double y_cos, y_sin, y_step_cos, y_step_sin;
    double c_cos, c_sin, c_step_cos, c_step_sin, fm_center;
    float chroma_dc, chroma_dc_alpha;
    bool chroma_dc_valid;
    float prev_i, prev_q, deemph_x, deemph_y, sync_y;
    float secam_prev_i, secam_prev_q, secam_deemph_x, secam_deemph_y;
    float secam_b0, secam_b1, secam_a1;
    rf_biquad_t secam_video_lp[2];
    double mesecam_reference_ratio;
    uint8_t secam_pixel_valid[RF_MAX_LINES][GUI_RF_FRAME_MAX_WIDTH];
    bool secam_have_ident, secam_dr_even;
    int secam_ident_streak, secam_ident_age, secam_last_parity;
    double secam_last_field;
    float deemph_b0, deemph_b1, deemph_a1, sync_alpha;
    double luma_delay, chroma_delay, sync_delay, sync_luma_delay, secam_fm_delay;
    rf_biquad_t svhs_reverse_lp[2];
    double svhs_reverse_delay;
    bool svhs_reverse_prepared;
    int64_t svhs_reverse_first,svhs_reverse_last;
    double luma_wow;
    bool have_luma_wow, use_shelf_deemph;
    gui_rf_parallel_fn parallel;
    void *draw_context;
    gui_rf_field_sink_t field_sink;
    rf_svhs_scratch_t *svhs_scratch;

    /* One field of native line-sequential C, never the opposite field. */
    float secam_rows[RF_MAX_LINES][GUI_RF_FRAME_MAX_WIDTH];
    double sync_est, blank_est, period;
    double sync_anchor, blank_anchor;
    uint64_t level_search_after, last_level_field;
    double display_blank_hz, display_hz_ire;
    uint64_t display_level_search_after;
    bool display_levels_valid;
    rf_pulse_history pulses;
    rf_field_timing field_timing;
    unsigned ready_fields;
    bool ready_color[2];
    gui_rf_decode_status_t status;
    /* Pipelined front end (see gui_rf_decoder_set_lane_runner). lane_buf
     * holds two chunk sets of decimated yi|yq|ci|cq, lane_cap floats per
     * plane; the runner fills one set while the back end drains the other. */
    gui_rf_lane_runner_t lane_runner;
    bool have_lane_runner;
    float *lane_buf;
    size_t lane_cap;
    const float *lane_samples;
    size_t lane_count;
    uint64_t lane_first;
    unsigned lane_set;
    size_t lane_produced[2];
    uint64_t lane_first_pos[2];
};

typedef enum { RF_REJECT_CADENCE, RF_REJECT_PARITY, RF_REJECT_LINE_MAP } rf_reject_t;

static inline bool rf_laserdisc(const gui_rf_decoder_t *d) {
    return d->profile==GUI_RF_PROFILE_PAL_LASERDISC || d->profile==GUI_RF_PROFILE_NTSC_LASERDISC;
}

static inline bool rf_native_secam(const gui_rf_decoder_t *d) {
    return d->profile==GUI_RF_PROFILE_SECAM_VHS;
}

static inline bool rf_secam_fm(const gui_rf_decoder_t *d) {
    return rf_native_secam(d) || d->profile==GUI_RF_PROFILE_MESECAM_VHS;
}

static inline double rf_clamp(double x, double lo, double hi) {
    return x < lo ? lo : x > hi ? hi : x;
}

static inline rf_biquad_t rf_filter(double fs, double fc, double q, bool highpass) {
    double w = 2.0 * RF_PI * fc / fs, c = cos(w), a = sin(w) / (2.0 * q);
    double s = 1.0 / (1.0 + a), b = (1.0 + (highpass ? c : -c)) * .5;
    rf_biquad_t f = {(float)(b*s), (float)((highpass ? -2.0 : 2.0)*b*s),
                    (float)(b*s), (float)(-2.0*c*s), (float)((1.0-a)*s), 0, 0};
    return f;
}

static inline float rf_filter_sample(rf_biquad_t *f, float x) {
    float y = f->b0*x + f->z1;
    f->z1 = f->b1*x - f->a1*y + f->z2;
    f->z2 = f->b2*x - f->a2*y;
    return y;
}

#if GUI_RF_PACKED_IQ
static inline __m128 rf_filter4_sample(rf_biquad4_t *f,__m128 x) {
    __m128 y=_mm_add_ps(_mm_mul_ps(_mm_loadu_ps(f->b0),x),_mm_loadu_ps(f->z1));
    __m128 z1=_mm_add_ps(_mm_sub_ps(_mm_mul_ps(_mm_loadu_ps(f->b1),x),
                                    _mm_mul_ps(_mm_loadu_ps(f->a1),y)),_mm_loadu_ps(f->z2));
    __m128 z2=_mm_sub_ps(_mm_mul_ps(_mm_loadu_ps(f->b2),x),
                         _mm_mul_ps(_mm_loadu_ps(f->a2),y));
    _mm_storeu_ps(f->z1,z1);_mm_storeu_ps(f->z2,z2);
    return y;
}
#endif

static inline double rf_filter_delay(const rf_biquad_t *f) {
    return (f->b1 + 2.0*f->b2)/(f->b0+f->b1+f->b2)
         - (f->a1 + 2.0*f->a2)/(1.0+f->a1+f->a2);
}

static inline float rf_read(const gui_rf_decoder_t *d, const float *plane, double pos) {
    if (!d->have_low || pos < (double)d->low_first || pos + 1.0 > (double)d->low_last)
        return 0.0f;
    uint64_t at = (uint64_t)floor(pos);
    float f = (float)(pos - (double)at);
    float a = plane[at & RF_RING_MASK], b = plane[(at+1u) & RF_RING_MASK];
    return a + (b-a)*f;
}

static inline bool rf_level_finite(float value) {
    uint32_t bits;
    memcpy(&bits,&value,sizeof(bits));
    return (bits&UINT32_C(0x7f800000))!=UINT32_C(0x7f800000);
}

/* Additional octant reduction covers legal full-deviation phase without
 * a libm call. For .25<|x/z|<=.7, rotation by pi/8 leaves |r|<=.2217;
 * the same r^7 alternating series then errs below.114Hz at5MSPS, less
 * than the existing .35Hz bound on the unchanged small-ratio branch. */
static inline double rf_mesecam_phase(double x,double z) {
    if(z>0 && fabs(x)<=.25*z) {
        double r=x/z,r2=r*r;
        return r*(1+r2*(-1.0/3+r2*(1.0/5-r2/7)));
    }
    if(z>0 && fabs(x)<=.7*z) {
        const double tangent=.4142135623730950488;
        double magnitude=fabs(x),r=(magnitude-tangent*z)/(z+tangent*magnitude),r2=r*r;
        double residual=r*(1+r2*(-1.0/3+r2*(1.0/5-r2/7)));
        return copysign(RF_PI/8.0+residual,x);
    }
    return atan2f((float)x,(float)z);
}

/* A finite float's square and their sum fit in double without underflow.
 * Keep libm's Inf/NaN rules through the exponent-bit finite check, which
 * also survives finite-math-only. Normal RF needs only hardware sqrt. */
static inline float rf_mesecam_magnitude(float i,float q) {
    if(!rf_level_finite(i) || !rf_level_finite(q))return hypotf(i,q);
    return (float)sqrt((double)i*i+(double)q*q);
}

double rf_nearest_h(const gui_rf_decoder_t *d, double target, double radius, bool *measured);
void rf_color_loss(gui_rf_decoder_t *d, const char *reason);
void rf_reacquire_sync(gui_rf_decoder_t *d);
void rf_reject_field(gui_rf_decoder_t *d, rf_reject_t cause, const char *reason);
void rf_cvbs_check_vertical(gui_rf_decoder_t *d, uint64_t now,
                            gui_rf_frame_callback_t callback, void *context);
void rf_pal_check_vertical(gui_rf_decoder_t *d, uint64_t now,
                           gui_rf_frame_callback_t callback, void *context);
bool rf_cvbs_reconcile_candidate(gui_rf_decoder_t *d, double pulse);
bool rf_pal_pending_vertical(const gui_rf_decoder_t *d, double pulse);
void rf_vertical_start(gui_rf_decoder_t *d, double first_eq,
                        gui_rf_frame_callback_t callback, void *context);
void rf_commit_pulse(gui_rf_decoder_t *d, double start, double end,
                     gui_rf_frame_callback_t callback, void *context);
float rf_level_quantile(float *values, int count, int target);
void rf_prepare_display_levels(gui_rf_decoder_t *d);
void rf_acquire_beta_levels(gui_rf_decoder_t *d);
bool rf_render_field(gui_rf_decoder_t *d, double field_start, int parity,
                     uint64_t end_sample, gui_rf_frame_callback_t callback, void *context);

#endif
