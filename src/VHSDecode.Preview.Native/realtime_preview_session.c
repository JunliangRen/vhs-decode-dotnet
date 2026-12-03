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
    PREVIEW_SOURCE_PAL_LD = 10
};

static gui_rf_profile_t preview_video_profile(int source, bool pal, int cvbs_mode) {
    if (cvbs_mode) return pal ? GUI_RF_PROFILE_PAL_LASERDISC : GUI_RF_PROFILE_NTSC_LASERDISC;
    switch (source) {
    case PREVIEW_SOURCE_PAL_LD: return GUI_RF_PROFILE_PAL_LASERDISC;
    case PREVIEW_SOURCE_ED_BETA: return GUI_RF_PROFILE_NTSC_ED_BETA;
    case PREVIEW_SOURCE_MESECAM: return GUI_RF_PROFILE_MESECAM_VHS;
    case PREVIEW_SOURCE_SECAM: return GUI_RF_PROFILE_SECAM_VHS;
    case PREVIEW_SOURCE_SUPERBETA_HIFI: return GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI;
    case PREVIEW_SOURCE_SUPERBETA: return GUI_RF_PROFILE_NTSC_SUPERBETA;
    case PREVIEW_SOURCE_SVHS: return pal ? GUI_RF_PROFILE_PAL_SVHS : GUI_RF_PROFILE_NTSC_SVHS;
    case PREVIEW_SOURCE_NTSC_LD: return GUI_RF_PROFILE_NTSC_LASERDISC;
    case PREVIEW_SOURCE_BETAMAX_HIFI: return GUI_RF_PROFILE_NTSC_BETAMAX_HIFI;
    case PREVIEW_SOURCE_BETAMAX: return pal ? GUI_RF_PROFILE_PAL_BETAMAX : GUI_RF_PROFILE_NTSC_BETAMAX;
    default: return pal ? GUI_RF_PROFILE_PAL_VHS : GUI_RF_PROFILE_NTSC_VHS;
    }
}

static preview_handle *preview_open(int source, int pal, int full, uint32_t input_rate,
                                    int audio_track, int cvbs_mode) {
    preview_handle *handle = calloc(1, sizeof(*handle));
    if (!handle) return NULL;

    preview_audio_select(&handle->audio, audio_track);
    bool audio_only = handle->audio.mode == PREVIEW_AUDIO_MODE_VHS_ONLY;
    bool needs_resampler = audio_only ? input_rate == 40000000u : input_rate != GUI_RF_DECODE_RATE_HZ;
    if (needs_resampler) {
        handle->source.resampler = gui_rf_resampler_create(input_rate);
        if (!handle->source.resampler) {
            free(handle);
            return NULL;
        }
    }
    if (!audio_only) {
        gui_rf_profile_t profile = preview_video_profile(source, pal != 0, cvbs_mode);
        handle->core = gui_rf_decoder_create_with_cvbs_mode(profile, cvbs_mode);
    }
    uint32_t decoder_rate = needs_resampler ? GUI_RF_DECODE_RATE_HZ : input_rate;
    bool audio_opened = preview_audio_open(&handle->audio, pal != 0, decoder_rate);
    if (!audio_opened || (!audio_only && !handle->core)) {
        preview_audio_close(&handle->audio);
        if (handle->core) gui_rf_decoder_destroy(handle->core);
        gui_rf_resampler_destroy(handle->source.resampler);
        free(handle);
        return NULL;
    }
    if (!audio_only) {
        gui_rf_decoder_set_frame_mode(handle->core, full != 0);
        bool laserdisc = gui_rf_decoder_is_laserdisc(handle->core);
        gui_rf_profile_t profile = gui_rf_decoder_get_profile(handle->core);
        handle->audio_can_share_first_lane = laserdisc || profile == GUI_RF_PROFILE_NTSC_BETAMAX_HIFI;
        handle->flush_video = handle->audio.mode == PREVIEW_AUDIO_MODE_BETA_VIDEO || laserdisc
            || profile == GUI_RF_PROFILE_PAL_BETAMAX;
    }
    return handle;
}

PREVIEW_EXPORT int realtime_has_dts(void) {
    return gui_ld_dts_available();
}

PREVIEW_EXPORT preview_handle *realtime_open_v8(int source, int pal, int full,
                                                    uint32_t input_rate, int audio_track) {
    return preview_open(source,pal,full,input_rate,audio_track,0);
}

/* A new entry point prevents an older DLL from interpreting an extended source as VHS. */
PREVIEW_EXPORT preview_handle *realtime_open_v9(int source, int pal, int full,
                                                     uint32_t rate, int audio_track) {
    if (source < 0 || source > PREVIEW_SOURCE_PAL_LD || (source == PREVIEW_SOURCE_PAL_LD && (!pal || (audio_track != PREVIEW_AUDIO_NONE
        && audio_track != PREVIEW_AUDIO_LD_ANALOG && audio_track != PREVIEW_AUDIO_LD_PCM)))) return NULL;
    return preview_open(source,pal,full,rate,audio_track,0);
}

/* Direct baseband reuses the composite field renderer and bypasses all RF demodulation. */
PREVIEW_EXPORT preview_handle *realtime_open_cvbs(int pal, int full, uint32_t rate, int restore) {
    if (rate!=20000000 && rate!=40000000) return NULL;
    return preview_open(0,pal,full,rate,0,restore ? 2 : 1);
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
