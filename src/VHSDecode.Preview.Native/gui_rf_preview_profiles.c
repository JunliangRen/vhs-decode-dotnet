#include "gui_rf_preview_frontend.h"
#include "gui_rf_preview_session.h"
#include "gui_rf_preview_filters.h"
#include "gui_rf_preview_geometry.h"

#include <stdio.h>
#include <stdlib.h>

_Static_assert(GUI_LD_RF_INPUT_RATE_HZ == GUI_RF_DECODE_RATE_HZ &&
               GUI_LD_RF_LUMA_RATE_HZ * GUI_LD_RF_DECIMATION == GUI_RF_DECODE_RATE_HZ,
               "LaserDisc must use the shared RF preview clock");

/* SP carrier/IRE/burst/geometry parameters from the referenced format snapshot. */
static const rf_profile_t rf_profiles[] = {
    {768, 576, 22, 5, GUI_RF_PAL_LINE_US, 4100000.0, 3800000.0, 7000.0, 626953.0,
     5.6, 7.85, GUI_RF_PAL_ACTIVE_START_US, GUI_RF_PAL_ACTIVE_END_US, 100e-9, 400e-9,
     4300000.0,1300000.0,6500000.0,400000.0,1,2,0,0,0,false,RF_HYBRID_BLACK_IRE_PAL,RF_HYBRID_SPAN_IRE_PAL},
    {640, 480, 20, 6, GUI_RF_NTSC_LINE_US, 3685714.2857142854, 3400000.0,
     7142.857142857143, 629370.6293706294,
     5.3, 7.8, GUI_RF_NTSC_ACTIVE_START_US, GUI_RF_NTSC_ACTIVE_END_US, 120e-9, 320e-9,
     3900000.0,1300000.0,6500000.0,400000.0,1,2,13.9794,273755.82,.462088186,false,RF_HYBRID_BLACK_IRE_NTSC,RF_HYBRID_SPAN_IRE_NTSC},
    /* .NET format-params.snapshot.json NTSC BETAMAX / BETAMAX_HIFI:
     * IRE0/Hz-per-IRE, 688.374kHz color-under, [2,0] quarter-turn rotation,
     * RF cutoffs and 8dB/100kHz shelf. Preview remains bandwidth-reduced;
     * nonlinear sub-deemphasis, RF equalization and dropout repair are omitted. */
    {640,480,20,6,GUI_RF_NTSC_LINE_US,3942857.1428571427,3600000.0,
     8571.42857142857,688374.125874126,
     5.3,7.8,GUI_RF_NTSC_ACTIVE_START_US,GUI_RF_NTSC_ACTIVE_END_US,120e-9,320e-9,
     4200000.0,1600000.0,5380000.0,600000.0,1,2,8.0,100000.0,.5,true,RF_HYBRID_BLACK_IRE_NTSC,RF_HYBRID_SPAN_IRE_NTSC},
    {640,480,20,6,GUI_RF_NTSC_LINE_US,4200000.0,3800000.0,
     10000.0,688374.125874126,
     5.3,7.8,GUI_RF_NTSC_ACTIVE_START_US,GUI_RF_NTSC_ACTIVE_END_US,120e-9,320e-9,
     4500000.0,2000000.0,5880000.0,350000.0,6,4,8.0,100000.0,.5,true,RF_HYBRID_BLACK_IRE_NTSC,RF_HYBRID_SPAN_IRE_NTSC},
    /* Ordinary NTSC SuperBeta: 4.4MHz sync tip / 5.6MHz peak white
     * (Sencore TT135 service reference), with -40/100 IRE endpoints.
     * Both audio choices share this video modulation; Hi-Fi is routed by the
     * worker. The lightweight RF/chroma cutoffs are preview engineering
     * choices, retaining 20MSPS input / 5MSPS processing, not tape standards. */
    {640,480,20,6,GUI_RF_NTSC_LINE_US,4742857.142857143,4400000.0,
     8571.42857142857,688374.125874126,
     5.3,7.8,GUI_RF_NTSC_ACTIVE_START_US,GUI_RF_NTSC_ACTIVE_END_US,120e-9,320e-9,
     5000000.0,2000000.0,6880000.0,350000.0,6,4,8.0,100000.0,.5,true,RF_HYBRID_BLACK_IRE_NTSC,RF_HYBRID_SPAN_IRE_NTSC},
    {640,480,20,6,GUI_RF_NTSC_LINE_US,4742857.142857143,4400000.0,
     8571.42857142857,688374.125874126,
     5.3,7.8,GUI_RF_NTSC_ACTIVE_START_US,GUI_RF_NTSC_ACTIVE_END_US,120e-9,320e-9,
     5000000.0,2000000.0,6880000.0,350000.0,6,4,8.0,100000.0,.5,true,RF_HYBRID_BLACK_IRE_NTSC,RF_HYBRID_SPAN_IRE_NTSC},
    /* Native SECAM VHS divides the FM chroma carrier/deviation by four.
     * This is not PAL color-under and not heterodyne MESECAM. The luma
     * modulation and 625/50 geometry are shared with PAL VHS SP. A steeper
     * RF high-pass rejects its higher 1.06/1.10MHz chroma band. */
    {768,576,22,5,GUI_RF_PAL_LINE_US,4100000.0,3800000.0,7000.0,1082031.25,
     5.6,7.85,GUI_RF_PAL_ACTIVE_START_US,GUI_RF_PAL_ACTIVE_END_US,100e-9,400e-9,
     4300000.0,1600000.0,6500000.0,350000.0,2,4,0,0,0,false,RF_HYBRID_BLACK_IRE_PAL,RF_HYBRID_SPAN_IRE_PAL},
    /* MESECAM preserves studio FM deviation and inverts the chroma band
     * through the PAL converter LO, 5.060571875MHz. Rest Dr/Db therefore
     * land at 654321.875/810571.875Hz, without PAL head/line rotation.
     * The wider sideband filter is a preview choice, not a recording spec. */
    {768,576,22,5,GUI_RF_PAL_LINE_US,4100000.0,3800000.0,7000.0,732446.875,
     5.6,7.85,GUI_RF_PAL_ACTIVE_START_US,GUI_RF_PAL_ACTIVE_END_US,100e-9,400e-9,
     4300000.0,1300000.0,6500000.0,600000.0,2,4,0,0,0,false,RF_HYBRID_BLACK_IRE_PAL,RF_HYBRID_SPAN_IRE_PAL},
    /* Sony EDV-9500: 6.8MHz sync / 9.3MHz 100IRE white, 688kHz C.
     * Use the reduced 20MSPS preview band; upper FM sidebands are omitted.
     * Flat preview de-emphasis deliberately omits Sony's nonlinear LCR
     * expansion. RF/IQ bandwidths are streaming-preview engineering choices. */
    {640,480,20,6,GUI_RF_NTSC_LINE_US,7514285.714285714,6800000.0,
     17857.14285714286,688374.125874126,
     5.3,7.8,GUI_RF_NTSC_ACTIVE_START_US,GUI_RF_NTSC_ACTIVE_END_US,0,0,
     8050000.0,4200000.0,9500000.0,350000.0,2,4,0,1000000.0,.70710678,true,RF_HYBRID_BLACK_IRE_NTSC,RF_HYBRID_SPAN_IRE_NTSC},
    /* S-VHS: 5.4MHz sync / 7.0MHz white, ordinary VHS color-under and
     * head rotation. IRE calibration and 2.0--8.98MHz RF band follow
     * vhs-decode's PAL/NTSC S-VHS profiles. The 20MSPS input retains the
     * high carrier; the shared 5MSPS picture path remains bandwidth-reduced. */
    {768,576,22,5,GUI_RF_PAL_LINE_US,5880000.0,5400000.0,11200.0,626953.0,
     5.6,7.85,GUI_RF_PAL_ACTIVE_START_US,GUI_RF_PAL_ACTIVE_END_US,100e-9,400e-9,
     6200000.0,2000000.0,8980000.0,500000.0,1,2,13.9794,273755.82,.462088186,false,RF_HYBRID_BLACK_IRE_PAL,RF_HYBRID_SPAN_IRE_PAL},
    {640,480,20,6,GUI_RF_NTSC_LINE_US,5857142.857142857,5400000.0,
     11428.57142857143,629370.6293706294,
     5.3,7.8,GUI_RF_NTSC_ACTIVE_START_US,GUI_RF_NTSC_ACTIVE_END_US,120e-9,320e-9,
     6200000.0,2000000.0,8980000.0,500000.0,1,2,13.9794,273755.82,.462088186,false,RF_HYBRID_BLACK_IRE_NTSC,RF_HYBRID_SPAN_IRE_NTSC},
    /* LaserDisc stores composite video as one FM signal. Its dedicated
     * demodulator supplies IRE directly to the shared line/field timing. */
    {.width=768,.height=576,.active_first=22,.eq_count=5,.line_us=GUI_RF_PAL_LINE_US,
     .blank_hz=0,.sync_hz=-300.0/7.0,.hz_ire=1,.carrier_hz=4433618.75,
     .burst_start_us=5.6,.burst_end_us=7.85,
     .active_start_us=GUI_RF_PAL_ACTIVE_START_US,.active_end_us=GUI_RF_PAL_ACTIVE_END_US,
     .hybrid_black_ire=RF_HYBRID_BLACK_IRE_PAL,.hybrid_span_ire=RF_HYBRID_SPAN_IRE_PAL},
    {.width=640,.height=480,.active_first=20,.eq_count=6,.line_us=GUI_RF_NTSC_LINE_US,
     .blank_hz=0,.sync_hz=-40,.hz_ire=1,.carrier_hz=315000000.0/88.0,
     .burst_start_us=5.3,.burst_end_us=7.8,
     .active_start_us=GUI_RF_NTSC_ACTIVE_START_US,.active_end_us=GUI_RF_NTSC_ACTIVE_END_US,
     .hybrid_black_ire=RF_HYBRID_BLACK_IRE_NTSC,.hybrid_span_ire=RF_HYBRID_SPAN_IRE_NTSC},
    /* PAL BETAMAX SP snapshot: 3.8 MHz sync, 4.22 MHz blank, 5.20 MHz white.
     * The two head carriers straddle 687.5 kHz by one eighth of line frequency. */
    {768,576,22,5,GUI_RF_PAL_LINE_US,4220000.0,3800000.0,9800.0,687500.0,
     5.6,7.85,GUI_RF_PAL_ACTIVE_START_US,GUI_RF_PAL_ACTIVE_END_US,100e-9,400e-9,
     4500000.0,1900000.0,6100000.0,500000.0,1,2,12.5,330000.0,.5,false,RF_HYBRID_BLACK_IRE_PAL,RF_HYBRID_SPAN_IRE_PAL}
};

_Static_assert(sizeof(rf_profiles)/sizeof(rf_profiles[0])==GUI_RF_PROFILE_NTSC_VHS_HIFI,
               "RF picture profile table must match the video profile IDs");

enum {
    RF_PROFILE_SVHS = 1u << 0,
    RF_PROFILE_LASERDISC = 1u << 1,
    RF_PROFILE_HIFI = 1u << 2
};

typedef struct {
    const char *name;
    gui_rf_format_t format;
    unsigned flags;
} rf_profile_info;

static const rf_profile_info profile_info[] = {
    [GUI_RF_PROFILE_PAL_VHS] = {"PAL VHS SP", GUI_RF_PAL, 0},
    [GUI_RF_PROFILE_NTSC_VHS] = {"NTSC VHS SP", GUI_RF_NTSC, 0},
    [GUI_RF_PROFILE_NTSC_BETAMAX] = {"NTSC Betamax", GUI_RF_NTSC, 0},
    [GUI_RF_PROFILE_NTSC_BETAMAX_HIFI] = {"NTSC Beta Hi-Fi", GUI_RF_NTSC, RF_PROFILE_HIFI},
    [GUI_RF_PROFILE_NTSC_SUPERBETA] = {"NTSC SuperBeta", GUI_RF_NTSC, 0},
    [GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI] = {"NTSC SuperBeta Hi-Fi", GUI_RF_NTSC, RF_PROFILE_HIFI},
    [GUI_RF_PROFILE_SECAM_VHS] = {"SECAM VHS SP", GUI_RF_PAL, 0},
    [GUI_RF_PROFILE_MESECAM_VHS] = {"MESECAM VHS SP", GUI_RF_PAL, 0},
    [GUI_RF_PROFILE_NTSC_ED_BETA] = {"NTSC ED Beta", GUI_RF_NTSC, RF_PROFILE_HIFI},
    [GUI_RF_PROFILE_PAL_SVHS] = {"PAL S-VHS", GUI_RF_PAL, RF_PROFILE_SVHS},
    [GUI_RF_PROFILE_NTSC_SVHS] = {"NTSC S-VHS", GUI_RF_NTSC, RF_PROFILE_SVHS},
    [GUI_RF_PROFILE_PAL_LASERDISC] = {"PAL LaserDisc", GUI_RF_PAL, RF_PROFILE_LASERDISC},
    [GUI_RF_PROFILE_NTSC_LASERDISC] = {"NTSC LaserDisc", GUI_RF_NTSC, RF_PROFILE_LASERDISC},
    [GUI_RF_PROFILE_PAL_BETAMAX] = {"PAL Betamax", GUI_RF_PAL, 0},
    [GUI_RF_PROFILE_NTSC_VHS_HIFI] = {"NTSC VHS Hi-Fi", GUI_RF_NTSC, RF_PROFILE_HIFI},
    [GUI_RF_PROFILE_PAL_VHS_HIFI] = {"PAL VHS Hi-Fi", GUI_RF_PAL, RF_PROFILE_HIFI}
};

_Static_assert(sizeof(profile_info)/sizeof(profile_info[0])==GUI_RF_PROFILE_COUNT,
               "RF profile information must cover every profile ID");

static bool rf_profile_valid(gui_rf_profile_t profile) {
    return profile>=GUI_RF_PROFILE_PAL_VHS && profile<GUI_RF_PROFILE_COUNT;
}

uint32_t gui_rf_profile_video_rate_hz(gui_rf_profile_t profile) {
    /* Keep the clock constants visible when compiling the mixer initialization. */
    return profile==GUI_RF_PROFILE_NTSC_ED_BETA ? GUI_RF_ED_BETA_RATE_HZ : GUI_RF_DECODE_RATE_HZ;
}

gui_rf_format_t gui_rf_profile_format(gui_rf_profile_t profile) {
    return rf_profile_valid(profile) ? profile_info[profile].format : GUI_RF_NTSC;
}

const char *gui_rf_profile_name(gui_rf_profile_t profile) {
    return rf_profile_valid(profile) ? profile_info[profile].name : "Unknown RF profile";
}

bool gui_rf_profile_has_hifi(gui_rf_profile_t profile) {
    return rf_profile_valid(profile) && (profile_info[profile].flags & RF_PROFILE_HIFI) != 0;
}

bool gui_rf_profile_is_laserdisc(gui_rf_profile_t profile) {
    return rf_profile_valid(profile) && (profile_info[profile].flags & RF_PROFILE_LASERDISC) != 0;
}

void gui_rf_decoder_set_frame_mode(gui_rf_decoder_t *d, bool full_frame) {
    if (!d) return;
    d->full_frame = full_frame;
    /* Assemble the next frame with the new geometry: drop any half-built
     * interlace pair so a mode switch cannot mix modes inside one frame. */
    d->ready_fields = 0;
}

/* Retain allocations and host bindings across a full signal reset. Keep the
 * decoder's existing storage layout for the compiled streaming kernels. */
typedef struct {
    float *storage;
    uint8_t *rgba;
    int16_t *signal;
    rf_svhs_scratch_t *svhs_scratch;
    rf_front_workspace front;
    gui_rf_parallel_fn parallel;
    void *draw_context;
    gui_rf_field_sink_t field_sink;
    int cvbs_mode;
    bool full_frame;
} rf_reset_resources;

static rf_reset_resources retain_resources(gui_rf_decoder_t *d, bool svhs) {
    rf_svhs_scratch_t *scratch = d->svhs_scratch;
    /* Each field writes its scratch before reading it. Keep the allocation
     * across S-VHS resets, and fall back to ordinary color rendering if it
     * cannot be allocated. Other profiles never retain it. */
    if (svhs) {
        if (!scratch) scratch = calloc(1, sizeof(*scratch));
    } else {
        free(scratch);
        scratch = NULL;
    }
    return (rf_reset_resources){
        .storage = d->storage, .rgba = d->rgba, .signal = d->signal,
        .svhs_scratch = scratch, .front = d->front, .parallel = d->parallel,
        .draw_context = d->draw_context, .field_sink = d->field_sink,
        .cvbs_mode = d->cvbs_mode, .full_frame = d->full_frame
    };
}

static void clear_stream_state(gui_rf_decoder_t *d, const rf_reset_resources *resources) {
    memset(d, 0, sizeof(*d));
    d->cvbs_mode = resources->cvbs_mode;
    d->storage = resources->storage;
    d->rgba = resources->rgba;
    d->signal = resources->signal;
    d->svhs_scratch = resources->svhs_scratch;
    d->parallel = resources->parallel;
    d->draw_context = resources->draw_context;
    d->field_sink = resources->field_sink;
    d->front = resources->front;
    d->full_frame = resources->full_frame;
    float *storage = d->storage;
    d->luma = storage;
    d->sync = storage + RF_RING_SIZE;
    d->ci = storage + 2u * RF_RING_SIZE;
    d->cq = storage + 3u * RF_RING_SIZE;
    d->envelope = storage + 4u * RF_RING_SIZE;
    d->sync_luma = storage + 5u * RF_RING_SIZE;
    d->secam_fm = storage + 6u * RF_RING_SIZE;
    d->mesecam_i = storage + 7u * RF_RING_SIZE;
    d->mesecam_q = storage + 8u * RF_RING_SIZE;
}

static void initialize_composite_stream(gui_rf_decoder_t *d) {
    if (d->cvbs_mode) {
        cvbs_frontend_reset(&d->cvbs,d->format==GUI_RF_PAL,d->cvbs_mode==2);
        d->luma_delay=d->cvbs.luma_delay;
        d->sync_luma_delay=d->luma_delay;
        d->chroma_delay=d->cvbs.chroma_delay;
    } else {
        gui_ld_rf_demod_reset(&d->ld_demod,d->format==GUI_RF_NTSC ? GUI_LD_RF_NTSC : GUI_LD_RF_PAL);
        d->luma_delay=gui_ld_rf_demod_luma_delay(&d->ld_demod);
        d->chroma_delay=gui_ld_rf_demod_chroma_delay(&d->ld_demod);
    }
    d->sync_alpha=(float)exp(-2.0*RF_PI*500000.0/RF_VIDEO_RATE);
    d->sync_delay=d->luma_delay+d->sync_alpha/(1.0-d->sync_alpha);
}

static void initialize_tape_stream(gui_rf_decoder_t *d, bool svhs) {
    const gui_rf_profile_t profile = d->profile;
    d->fm_center=d->p.fm_center;
    d->y_cos=d->c_cos=1.0;
    d->y_step_cos=cos(2.0*RF_PI*d->fm_center/d->raw_rate);
    d->y_step_sin=sin(2.0*RF_PI*d->fm_center/d->raw_rate);
    d->c_step_cos=cos(2.0*RF_PI*d->p.carrier_hz/d->raw_rate);
    d->c_step_sin=sin(2.0*RF_PI*d->p.carrier_hz/d->raw_rate);
    for (int n=0;n<d->p.rf_highpass_sections;++n) {
        double q=d->p.rf_highpass_sections==1 ? .70710678
            : 1.0/(2.0*cos((2.0*n+1.0)*RF_PI/(4.0*d->p.rf_highpass_sections)));
        d->rf_hp[n]=rf_filter(d->raw_rate,d->p.rf_low,q,true);
    }
    d->rf_lp=rf_filter(d->raw_rate,d->p.rf_high,.70710678,false);
    const double qs[2]={.5411961,1.3065630};
    if(svhs) {
        for(int n=0;n<2;n++) {
            d->svhs_reverse_lp[n]=rf_filter(RF_VIDEO_RATE,500000.0,qs[n],false);
            d->svhs_reverse_delay+=rf_filter_delay(&d->svhs_reverse_lp[n]);
        }
    }
    /* ED filters before each reduction: Y at 20/20M, C at 20/20/5/5M.
     * Keep absolute raw-sample phases in process(), and account for each
     * section's actual rate when registering the common 5M picture. */
    /* Elliptic order 4: 1.75 MHz edge, 0.2 dB ripple, 40 dB stopband at 20M. */
    static const float ed_pre[2][5]={
        {0.019659819678039651, 0.0077996131655782711, 0.019659819678039651, -1.3876127529628812, 0.52659077574587287},
        {1, -1.0966208836416169, 0.99999999999999978, -1.5179442038870754, 0.83136103141623829}
    };
    for (int n=0; n<2; ++n) {
        double stage_rate=d->raw_rate;
        if(profile==GUI_RF_PROFILE_NTSC_ED_BETA)
            d->yi[n]=d->yq[n]=(rf_biquad_t){ed_pre[n][0],ed_pre[n][1],ed_pre[n][2],ed_pre[n][3],ed_pre[n][4],0,0};
        else d->yi[n]=d->yq[n]=rf_filter(stage_rate,1750000.0,qs[n],false);
        d->luma_delay+=rf_filter_delay(&d->yi[n])/(stage_rate/RF_VIDEO_RATE);
    }
    if(profile==GUI_RF_PROFILE_NTSC_ED_BETA) for(int n=2;n<4;++n) {
        double rate=RF_VIDEO_RATE;
        double cutoff=2000000.0;
        double q=qs[n-2];
        d->yi[n]=d->yq[n]=rf_filter(rate,cutoff,q,false);
        d->luma_delay+=rf_filter_delay(&d->yi[n])/(rate/RF_VIDEO_RATE);
    }
    for (int n=0;n<d->p.chroma_sections;++n) {
        double q=d->p.chroma_sections==2 ? qs[n]
            : 1.0/(2.0*cos((2.0*n+1.0)*RF_PI/(4.0*d->p.chroma_sections)));
        double stage_rate=profile==GUI_RF_PROFILE_NTSC_ED_BETA ?
            (n>=2 ? RF_VIDEO_RATE : d->raw_rate) : d->raw_rate;
        d->ui[n]=d->uq[n]=rf_filter(stage_rate,d->p.chroma_lowpass,q,false);
        d->chroma_delay+=rf_filter_delay(&d->ui[n])/(stage_rate/RF_VIDEO_RATE);
    }
#if GUI_RF_PACKED_IQ
    if(d->p.beta_rotation || rf_secam_fm(d)) for(int stage=0;stage<d->p.chroma_sections;++stage) {
        for(int lane=0;lane<4;++lane) {
            const rf_biquad_t *f=lane>=2 ? (lane==2 ? &d->ui[stage] : &d->uq[stage])
                : stage<(profile==GUI_RF_PROFILE_NTSC_ED_BETA ? 4 : 2) ? (lane==0 ? &d->yi[stage] : &d->yq[stage]) : NULL;
            if(!f) continue; // Extra Hi-Fi chroma stages have no luma stream.
            rf_biquad4_t *packed=&d->beta_iq[stage];
            packed->b0[lane]=f->b0;packed->b1[lane]=f->b1;packed->b2[lane]=f->b2;
            packed->a1[lane]=f->a1;packed->a2[lane]=f->a2;
        }
    }
#endif
    d->secam_fm_delay=d->chroma_delay+.5;
    double k=2.0*RF_VIDEO_RATE, denominator=1.0+k*d->p.deemph_pole;
    d->deemph_b0=(float)((1.0+k*d->p.deemph_zero)/denominator);
    d->deemph_b1=(float)((1.0-k*d->p.deemph_zero)/denominator);
    d->deemph_a1=(float)((1.0-k*d->p.deemph_pole)/denominator);
    d->luma_delay+=.5+(d->p.deemph_pole-d->p.deemph_zero)*RF_VIDEO_RATE;
    /* The higher SuperBeta FM band changes the reduced-bandwidth Y/C path
     * registration. Physical midtone RF edges across clock/jitter cases
     * retain a small chroma lag with DC-only filter delay compensation.
     * Advance sampled chroma by one working sample (200ns), cached here;
     * this is preview calibration, not a normative tape timing parameter. */
    if(profile==GUI_RF_PROFILE_NTSC_SUPERBETA || profile==GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI)
        d->chroma_delay+=1.0;
    d->sync_luma_delay=d->luma_delay;
    d->sync_alpha=(float)exp(-2.0*RF_PI*500000.0/RF_VIDEO_RATE);
    d->sync_delay=d->sync_luma_delay+d->sync_alpha/(1.0-d->sync_alpha);
    if ((d->format==GUI_RF_NTSC || profile==GUI_RF_PROFILE_PAL_SVHS) && gui_rf_deemph_coefficients(RF_VIDEO_RATE,
            d->p.shelf_gain,d->p.shelf_mid,d->p.shelf_q,&d->luma_deemph.b0,&d->luma_deemph.b1,&d->luma_deemph.b2,
            &d->luma_deemph.a1,&d->luma_deemph.a2)) {
        d->use_shelf_deemph=true;
        /* Retain measured display edge registration against legacy sync.
         * The recorded FM is already pre-emphasized: a bare shelf's DC group
         * delay is not the complete recording/decoder/sync path delay. Adding
         * it here advances actual Y edges about ten output pixels. This fixed
         * edge alignment is intentionally not a linear-phase/full-path model. */
        d->luma_delay=d->sync_luma_delay;
        double x=d->p.blank_hz-d->fm_center;
        double dc=(d->luma_deemph.b0+d->luma_deemph.b1+d->luma_deemph.b2)
                 /(1.0+d->luma_deemph.a1+d->luma_deemph.a2);
        double y=x*dc;
        d->luma_deemph.z1=(float)(y-d->luma_deemph.b0*x);
        d->luma_deemph.z2=(float)(d->luma_deemph.b2*x-d->luma_deemph.a2*y);
    }
    d->deemph_x=d->deemph_y=(float)(d->p.blank_hz-d->fm_center);
    if(rf_secam_fm(d)) {
        /* Inverse of SECAM's 85/255kHz LF pre-correction, with phase and
         * continuous state. The divider scales deviation, not video time. */
        double pole=1.0/(2.0*RF_PI*85000.0),zero=pole/3.0;
        double lf_denominator=1.0+2.0*RF_VIDEO_RATE*pole;
        d->secam_b0=(float)((1.0+2.0*RF_VIDEO_RATE*zero)/lf_denominator);
        d->secam_b1=(float)((1.0-2.0*RF_VIDEO_RATE*zero)/lf_denominator);
        d->secam_a1=(float)((1.0-2.0*RF_VIDEO_RATE*pole)/lf_denominator);
        /* The recording's LF pre-correction cancels this inverse network's
         * delay. Compensating its DC delay again advances C about 18 pixels
         * relative to Y. Retain the discriminator's half-sample, plus the
         * three working samples measured on physical midtone RF edges for
         * these reduced-bandwidth filter pairs (physical native/ME RF tests).
         * This 600ns registration trim is not a tape-standard parameter. */
        d->chroma_delay+=3.5;
        /* LF inverse alone retains one third of discriminator HF noise.
         * Limit decoded C separately from the pre-FM sideband filter and
         * register its causal delay against the original luma samples. */
        for(int n=0;n<2;++n) {
            d->secam_video_lp[n]=rf_filter(RF_VIDEO_RATE,250000.0,qs[n],false);
            d->chroma_delay+=rf_filter_delay(&d->secam_video_lp[n]);
        }
    }
    d->sync_y=(float)d->p.blank_hz;
}

void gui_rf_decoder_reset_profile(gui_rf_decoder_t *d, gui_rf_profile_t profile) {
    if (!d || !rf_profile_valid(profile) || gui_rf_profile_is_audio_only(profile)) return;
    const rf_profile_info *info = &profile_info[profile];
    const bool svhs = (info->flags & RF_PROFILE_SVHS) != 0;
    const rf_reset_resources resources = retain_resources(d, svhs);
    clear_stream_state(d, &resources);
    d->profile = profile;
    d->format = info->format;
    d->p = rf_profiles[profile];
    d->video_path = rf_select_video_path(d);
    d->raw_rate = gui_rf_profile_video_rate_hz(profile);
    d->raw_decimation=(unsigned)(d->raw_rate/RF_VIDEO_RATE);
    if(svhs)
        d->chroma_dc_alpha=(float)(1.0-exp(-2.0*RF_PI*20000.0/d->raw_rate));
    d->period=d->p.line_us*5.0;
    d->sync_est=d->p.sync_hz; d->blank_est=d->p.blank_hz;
    d->sync_anchor=d->p.sync_hz;d->blank_anchor=d->p.blank_hz;
    d->display_blank_hz=d->p.blank_hz;d->display_hz_ire=d->p.hz_ire;
    d->luma_wow=1.0;
    if (rf_laserdisc(d)) initialize_composite_stream(d);
    else initialize_tape_stream(d, svhs);
    memset(d->rgba, 0, (size_t)GUI_RF_FRAME_MAX_WIDTH * GUI_RF_FRAME_MAX_HEIGHT * 4u);
    snprintf(d->status.reason, sizeof(d->status.reason), "waiting for %s RF sync", info->name);
}

void gui_rf_decoder_reset(gui_rf_decoder_t *d, gui_rf_format_t format) {
    gui_rf_decoder_reset_profile(d,format==GUI_RF_NTSC ? GUI_RF_PROFILE_NTSC_VHS : GUI_RF_PROFILE_PAL_VHS);
}

gui_rf_decoder_t *gui_rf_decoder_create_with_cvbs_mode(gui_rf_profile_t profile, int cvbs_mode) {
    if (!rf_profile_valid(profile) || gui_rf_profile_is_audio_only(profile)) return NULL;
    gui_rf_decoder_t *d=calloc(1,sizeof(*d));
    if (!d) return NULL;
    d->storage=calloc(RF_RING_SIZE*9u,sizeof(float));
    d->rgba=calloc((size_t)GUI_RF_FRAME_MAX_WIDTH*GUI_RF_FRAME_MAX_HEIGHT,4u);
    if (!d->storage || !d->rgba) { gui_rf_decoder_destroy(d); return NULL; }
    d->cvbs_mode = cvbs_mode;
    gui_rf_decoder_reset_profile(d, profile);
    return d;
}

gui_rf_decoder_t *gui_rf_decoder_create_profile(gui_rf_profile_t profile) {
    return gui_rf_decoder_create_with_cvbs_mode(profile, 0);
}

gui_rf_decoder_t *gui_rf_decoder_create(gui_rf_format_t format) {
    return gui_rf_decoder_create_profile(format==GUI_RF_NTSC ? GUI_RF_PROFILE_NTSC_VHS : GUI_RF_PROFILE_PAL_VHS);
}

void gui_rf_decoder_destroy(gui_rf_decoder_t *d) {
    if (!d) return;
    free(d->svhs_scratch);
    free(d->front.buffer);
    free(d->signal); free(d->storage); free(d->rgba); free(d);
}

void gui_rf_decoder_get_status(const gui_rf_decoder_t *d, gui_rf_decode_status_t *status) {
    if (status) { if (d) *status=d->status; else memset(status,0,sizeof(*status)); }
}

gui_rf_profile_t gui_rf_decoder_get_profile(const gui_rf_decoder_t *d) {
    return d->profile;
}
