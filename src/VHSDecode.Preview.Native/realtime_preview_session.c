#include "realtime_preview_internal.h"
#include "gui_ld_dts.h"
#include <stdlib.h>

/* Existing source wire values match RealtimeNativeSource at the managed boundary. */
enum {
    PREVIEW_SOURCE_VHS = 0,
    PREVIEW_SOURCE_BETAMAX = 1,
    PREVIEW_SOURCE_BETAMAX_HIFI = 2,
    PREVIEW_SOURCE_NTSC_LD = 3,
    PREVIEW_SOURCE_SVHS = 4,
    PREVIEW_SOURCE_SUPERBETA = 5,
    PREVIEW_SOURCE_SUPERBETA_HIFI = 6,
    PREVIEW_SOURCE_SECAM = 7,
    PREVIEW_SOURCE_MESECAM = 8,
    PREVIEW_SOURCE_ED_BETA = 9,
    PREVIEW_SOURCE_PAL_LD = 10,
    PREVIEW_SOURCE_COUNT
};

static const struct { gui_rf_profile_t ntsc, pal; } source_profiles[] = {
    [PREVIEW_SOURCE_VHS] = {GUI_RF_PROFILE_NTSC_VHS, GUI_RF_PROFILE_PAL_VHS},
    [PREVIEW_SOURCE_BETAMAX] = {GUI_RF_PROFILE_NTSC_BETAMAX, GUI_RF_PROFILE_PAL_BETAMAX},
    [PREVIEW_SOURCE_BETAMAX_HIFI] = {GUI_RF_PROFILE_NTSC_BETAMAX_HIFI, GUI_RF_PROFILE_NTSC_BETAMAX_HIFI},
    [PREVIEW_SOURCE_NTSC_LD] = {GUI_RF_PROFILE_NTSC_LASERDISC, GUI_RF_PROFILE_NTSC_LASERDISC},
    [PREVIEW_SOURCE_SVHS] = {GUI_RF_PROFILE_NTSC_SVHS, GUI_RF_PROFILE_PAL_SVHS},
    [PREVIEW_SOURCE_SUPERBETA] = {GUI_RF_PROFILE_NTSC_SUPERBETA, GUI_RF_PROFILE_NTSC_SUPERBETA},
    [PREVIEW_SOURCE_SUPERBETA_HIFI] = {GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI, GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI},
    [PREVIEW_SOURCE_SECAM] = {GUI_RF_PROFILE_SECAM_VHS, GUI_RF_PROFILE_SECAM_VHS},
    [PREVIEW_SOURCE_MESECAM] = {GUI_RF_PROFILE_MESECAM_VHS, GUI_RF_PROFILE_MESECAM_VHS},
    [PREVIEW_SOURCE_ED_BETA] = {GUI_RF_PROFILE_NTSC_ED_BETA, GUI_RF_PROFILE_NTSC_ED_BETA},
    [PREVIEW_SOURCE_PAL_LD] = {GUI_RF_PROFILE_PAL_LASERDISC, GUI_RF_PROFILE_PAL_LASERDISC}
};

_Static_assert(sizeof(source_profiles) / sizeof(source_profiles[0]) == PREVIEW_SOURCE_COUNT,
               "Source routing must cover every existing source ID");

typedef enum { PREVIEW_OPEN_V8, PREVIEW_OPEN_V9, PREVIEW_OPEN_CVBS } preview_open_entry;

typedef struct {
    preview_audio audio;
    gui_rf_profile_t profile;
    uint32_t decoder_rate;
    bool has_video;
    bool resample;
    bool audio_can_share_first_lane;
    bool flush_video;
} preview_open_plan;

static bool preview_resolve_open(preview_open_plan *plan, preview_open_entry entry, int source,
                                 bool pal, uint32_t input_rate, int audio_track) {
    const bool known_source = (unsigned)source < PREVIEW_SOURCE_COUNT;
    if (entry == PREVIEW_OPEN_V9 && (!known_source || (source == PREVIEW_SOURCE_PAL_LD &&
        (!pal || (audio_track != PREVIEW_AUDIO_NONE && audio_track != PREVIEW_AUDIO_LD_ANALOG &&
                  audio_track != PREVIEW_AUDIO_LD_PCM)))))
        return false;
    if (entry == PREVIEW_OPEN_CVBS && input_rate != GUI_RF_DECODE_RATE_HZ && input_rate != 40000000u)
        return false;

    /* The v8 ABI resolves unknown sources to VHS and unknown tracks to video only. */
    if (!known_source) source = PREVIEW_SOURCE_VHS;
    if (entry == PREVIEW_OPEN_CVBS) source = pal ? PREVIEW_SOURCE_PAL_LD : PREVIEW_SOURCE_NTSC_LD;
    const gui_rf_profile_t profile = pal ? source_profiles[source].pal : source_profiles[source].ntsc;
    const bool laserdisc = gui_rf_profile_is_laserdisc(profile);
    preview_audio audio = {0};
    preview_audio_select(&audio, audio_track);
    const bool audio_only = audio.mode == PREVIEW_AUDIO_MODE_VHS_ONLY;
    const bool resample = audio_only ? input_rate == 40000000u : input_rate != GUI_RF_DECODE_RATE_HZ;
    *plan = (preview_open_plan){
        .audio = audio,
        .profile = profile,
        .decoder_rate = resample ? GUI_RF_DECODE_RATE_HZ : input_rate,
        .has_video = !audio_only,
        .resample = resample,
        .audio_can_share_first_lane = !audio_only && (laserdisc || profile == GUI_RF_PROFILE_NTSC_BETAMAX_HIFI),
        .flush_video = !audio_only && (audio.mode == PREVIEW_AUDIO_MODE_BETA_VIDEO || laserdisc ||
                                      profile == GUI_RF_PROFILE_PAL_BETAMAX)
    };
    return true;
}

static preview_handle *preview_open(preview_open_entry entry, int source, bool pal, bool full,
                                    uint32_t input_rate, int audio_track, int cvbs_mode) {
    preview_open_plan plan;
    if (!preview_resolve_open(&plan, entry, source, pal, input_rate, audio_track)) return NULL;
    preview_handle *handle = calloc(1, sizeof(*handle));
    if (!handle) return NULL;

    handle->audio = plan.audio;
    if (plan.resample) {
        handle->source.resampler = gui_rf_resampler_create(input_rate);
        if (!handle->source.resampler) {
            free(handle);
            return NULL;
        }
    }
    if (plan.has_video)
        handle->core = gui_rf_decoder_create_with_cvbs_mode(plan.profile, cvbs_mode);
    bool audio_opened = preview_audio_open(&handle->audio, pal, plan.decoder_rate);
    if (!audio_opened || (plan.has_video && !handle->core)) {
        preview_audio_close(&handle->audio);
        if (handle->core) gui_rf_decoder_destroy(handle->core);
        gui_rf_resampler_destroy(handle->source.resampler);
        free(handle);
        return NULL;
    }
    if (plan.has_video) gui_rf_decoder_set_frame_mode(handle->core, full);
    handle->audio_can_share_first_lane = plan.audio_can_share_first_lane;
    handle->flush_video = plan.flush_video;
    return handle;
}

PREVIEW_EXPORT int realtime_has_dts(void) {
    return gui_ld_dts_available();
}

PREVIEW_EXPORT preview_handle *realtime_open_v8(int source, int pal, int full,
                                                    uint32_t input_rate, int audio_track) {
    return preview_open(PREVIEW_OPEN_V8, source, pal != 0, full != 0, input_rate, audio_track, 0);
}

/* A new entry point prevents an older DLL from interpreting an extended source as VHS. */
PREVIEW_EXPORT preview_handle *realtime_open_v9(int source, int pal, int full,
                                                     uint32_t rate, int audio_track) {
    return preview_open(PREVIEW_OPEN_V9, source, pal != 0, full != 0, rate, audio_track, 0);
}

/* Direct baseband reuses the composite field renderer and bypasses all RF demodulation. */
PREVIEW_EXPORT preview_handle *realtime_open_cvbs(int pal, int full, uint32_t rate, int restore) {
    return preview_open(PREVIEW_OPEN_CVBS, PREVIEW_SOURCE_VHS, pal != 0, full != 0, rate,
                        PREVIEW_AUDIO_NONE, restore ? 2 : 1);
}

PREVIEW_EXPORT int realtime_enable_signal(preview_handle *h) {
    return h && h->core && gui_rf_decoder_enable_signal_scope(h->core);
}

PREVIEW_EXPORT const int16_t *realtime_signal(preview_handle *h) {
    return gui_rf_decoder_signal_scope(h->core);
}

PREVIEW_EXPORT void realtime_close(preview_handle *handle) {
    preview_workers *workers = &handle->workers;
    for (int i = 0; i < workers->count; ++i) preview_stop_lane(&workers->lanes[i]);
    free(workers->lanes);
    preview_pcm_buffer_release(&handle->buffered_audio);
    preview_audio_close(&handle->audio);
    if (handle->core) gui_rf_decoder_destroy(handle->core);
    gui_rf_resampler_destroy(handle->source.resampler);
    free(handle);
}

/* Read only at a block boundary after all DSP workers have joined. */
PREVIEW_EXPORT int realtime_lock_flags(const preview_handle *handle) {
    int flags = handle->core ? gui_rf_decoder_video_lock_flags(handle->core) : 0;
    return flags | (preview_audio_locked(&handle->audio) ? 8 : 0);
}

PREVIEW_EXPORT void realtime_reset(preview_handle *handle) {
    handle->source.have_sample = false;
    bool reset_audio_after_video = handle->audio.mode == PREVIEW_AUDIO_MODE_BETA_VIDEO
        || handle->audio.mode == PREVIEW_AUDIO_MODE_VHS_ONLY;
    if (!reset_audio_after_video) preview_audio_reset(&handle->audio);
    if (handle->core) gui_rf_decoder_reset_profile(handle->core, gui_rf_decoder_get_profile(handle->core));
    if (reset_audio_after_video) preview_audio_reset(&handle->audio);
    gui_rf_resampler_reset(handle->source.resampler);
}

PREVIEW_EXPORT void realtime_finish(preview_handle *handle, preview_pcm_fn sink, void *context) {
    preview_audio_finish(&handle->audio, sink, context);
    realtime_reset(handle);
}
