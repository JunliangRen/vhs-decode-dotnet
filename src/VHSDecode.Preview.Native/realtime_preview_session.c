#include "gui_rf_preview_session.h"
#include "preview_worker.h"
#include "gui_beta_hifi.h"
#include "gui_rf_resampler.h"
#include "gui_vhs_hifi.h"
#include "gui_ld_rf_analog.h"
#include "gui_ld_rf_digital.h"
#include "gui_ld_dts.h"
#include "gui_ld_rf_ac3.h"
#include <stdlib.h>
#include <string.h>

typedef struct {
    size_t frames;
    uint64_t end;
    int locked;
} preview_audio_block;

/* Grow on demand and reuse across Process calls. Codec block boundaries and
 * timestamps must reach the host unchanged, even on recovery or a seek. */
typedef struct {
    preview_audio_block *blocks;
    float *samples;
    size_t block_cap, sample_cap, block_count, sample_count;
    bool failed;
} preview_audio_buffer;

typedef struct {
    gui_rf_decoder_t *core;
    gui_vhs_hifi_decoder_t *audio;
    gui_beta_hifi_decoder_t *beta_audio;
    bool parallel_carriers;
    gui_ld_rf_analog_t *ld_audio;
    gui_ld_rf_ac3_t *ld_ac3;
    gui_ld_rf_digital_t *ld_digital;
    gui_rf_resampler_t *resampler;
    uint64_t next_source_sample;
    bool have_source_sample;
    preview_lane *lanes;
    int lane_count;
    preview_audio_buffer buffered_audio;
    float input[65536];
    float resampled[32768];
} preview_handle;

PREVIEW_EXPORT int realtime_has_dts(void) {
    return gui_ld_dts_available();
}

static preview_handle *preview_open(int source, int pal, int full, uint32_t input_rate,
                                    int audio_track, int cvbs_mode) {
    preview_handle *handle = calloc(1, sizeof(*handle));
    if (!handle) return NULL;
    if (audio_track == 1) {
        uint32_t audio_rate = input_rate;
        if (audio_rate == 40000000u) {
            handle->resampler = gui_rf_resampler_create(input_rate);
            if (!handle->resampler) { free(handle); return NULL; }
            audio_rate = GUI_RF_DECODE_RATE_HZ;
        }
        handle->audio = gui_vhs_hifi_create(pal ? GUI_RF_PAL : GUI_RF_NTSC, audio_rate);
        if (!handle->audio) {
            gui_rf_resampler_destroy(handle->resampler);
            free(handle);
            return NULL;
        }
        return handle;
    }

    gui_rf_profile_t profile = cvbs_mode ? (pal ? GUI_RF_PROFILE_PAL_LASERDISC : GUI_RF_PROFILE_NTSC_LASERDISC)
        : source == 10 ? GUI_RF_PROFILE_PAL_LASERDISC
        : source == 9 ? GUI_RF_PROFILE_NTSC_ED_BETA
        : source == 8 ? GUI_RF_PROFILE_MESECAM_VHS
        : source == 7 ? GUI_RF_PROFILE_SECAM_VHS
        : source == 6 ? GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI
        : source == 5 ? GUI_RF_PROFILE_NTSC_SUPERBETA
        : source == 4 ? (pal ? GUI_RF_PROFILE_PAL_SVHS : GUI_RF_PROFILE_NTSC_SVHS)
        : source == 3 ? GUI_RF_PROFILE_NTSC_LASERDISC
        : source == 2 ? GUI_RF_PROFILE_NTSC_BETAMAX_HIFI
        : source == 1 ? (pal ? GUI_RF_PROFILE_PAL_BETAMAX : GUI_RF_PROFILE_NTSC_BETAMAX)
        : pal ? GUI_RF_PROFILE_PAL_VHS : GUI_RF_PROFILE_NTSC_VHS;
    if (input_rate != GUI_RF_DECODE_RATE_HZ) {
        handle->resampler = gui_rf_resampler_create(input_rate);
        if (!handle->resampler) {
            free(handle);
            return NULL;
        }
    }
    handle->core = gui_rf_decoder_create_with_cvbs_mode(profile, cvbs_mode);
    if (audio_track == 2) handle->beta_audio = gui_beta_hifi_create();
    if (audio_track == 3) handle->ld_audio = gui_ld_rf_analog_create(pal ? GUI_LD_RF_PAL : GUI_LD_RF_NTSC);
    if (audio_track == 6) handle->ld_ac3 = gui_ld_rf_ac3_create();
    bool digital = audio_track == 4 || audio_track == 5;
    if (digital) handle->ld_digital = gui_ld_rf_digital_create(audio_track == 5);
    if (!handle->core || (audio_track == 6 && !handle->ld_ac3) || (digital && !handle->ld_digital) || (audio_track == 2 && !handle->beta_audio) || (audio_track == 3 && !handle->ld_audio)) {
        gui_ld_rf_digital_destroy(handle->ld_digital);
        gui_ld_rf_ac3_destroy(handle->ld_ac3);
        gui_ld_rf_analog_destroy(handle->ld_audio);
        if (handle->core) gui_rf_decoder_destroy(handle->core);
        gui_beta_hifi_destroy(handle->beta_audio);
        gui_rf_resampler_destroy(handle->resampler);
        free(handle);
        return NULL;
    }
    gui_rf_decoder_set_frame_mode(handle->core, full != 0);
    return handle;
}

PREVIEW_EXPORT preview_handle *realtime_open_v8(int source, int pal, int full,
                                                    uint32_t input_rate, int audio_track) {
    return preview_open(source,pal,full,input_rate,audio_track,0);
}

/* A new entry point prevents an older DLL from interpreting an extended source as VHS. */
PREVIEW_EXPORT preview_handle *realtime_open_v9(int source, int pal, int full,
                                                     uint32_t rate, int audio_track) {
    if (source < 0 || source > 10 || (source == 10 && (!pal || (audio_track != 0 && audio_track != 3 && audio_track != 4)))) return NULL;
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

enum { PREVIEW_MAX_THREADS=64 };

typedef struct {
    gui_rf_range_fn work;
    void *context;
    int first,end;
} preview_range_job;

static void preview_run_range(void *context) {
    preview_range_job *job=context;
    job->work(job->context,job->first,job->end);
}

static void preview_parallel_ranges(void *context,gui_rf_range_fn work,void *job,int count,int min_grain) {
    preview_handle *h=context;
    /* Lane zero can already be filtering the next RF chunk. Never wait for it
     * here: the other workers and the caller render the current field. */
    if (h->parallel_carriers) {
        /* A completed audio job has also joined its carrier helper. Both
         * lanes can render while the caller retains the pending PCM. */
        preview_poll_lane(&h->lanes[h->lane_count-1]);
    }
    int first=h->lanes[0].busy ? 1 : 0;
    int workers=h->lane_count-first;
    if (workers>0 && h->lane_count>1 && h->lanes[h->lane_count-1].busy) {
        workers--;
        if (h->parallel_carriers) workers--;
    }
    int max_workers=count/min_grain-1;
    if (max_workers<0) max_workers=0;
    if (workers>max_workers) workers=max_workers;
    preview_range_job jobs[PREVIEW_MAX_THREADS];
    for (int i=0;i<workers;i++) {
        jobs[i]=(preview_range_job){work,job,i*count/(workers+1),(i+1)*count/(workers+1)};
        preview_start_lane(&h->lanes[first+i],preview_run_range,&jobs[i]);
    }
    work(job,workers*count/(workers+1),count);
    for (int i=0;i<workers;i++) preview_wait_lane(&h->lanes[first+i]);
}

PREVIEW_EXPORT int realtime_set_threads(preview_handle *handle,int threads) {
    if (threads<2 || threads>PREVIEW_MAX_THREADS || handle->lanes) return 0;
    handle->lanes=calloc(threads-1,sizeof(*handle->lanes));
    if (!handle->lanes) return 0;
    while (handle->lane_count<threads-1) {
        if (!preview_init_lane(&handle->lanes[handle->lane_count])) {
            while (handle->lane_count>0)
                preview_stop_lane(&handle->lanes[--handle->lane_count]);
            free(handle->lanes);
            handle->lanes=NULL;
            return 0;
        }
        handle->lane_count++;
    }
    if (handle->audio) return gui_vhs_hifi_set_parallel(handle->audio,preview_parallel_ranges,handle);
    gui_rf_lane_runner_t runner={preview_start_lane,preview_wait_lane,handle->lanes};
    /* With one helper the combined Beta session reserves it for audio. */
    if (!handle->beta_audio || handle->lane_count>1)
        gui_rf_decoder_set_lane_runner(handle->core,&runner);
    if (handle->beta_audio && handle->lane_count>=3) {
        runner.context=&handle->lanes[handle->lane_count-2];
        handle->parallel_carriers=gui_beta_hifi_set_runner(handle->beta_audio,runner);
    }
    gui_rf_decoder_set_parallel_renderer(handle->core, preview_parallel_ranges, handle);
    return 1;
}

PREVIEW_EXPORT void realtime_close(preview_handle *handle) {
    for (int i=0;i<handle->lane_count;i++) preview_stop_lane(&handle->lanes[i]);
    free(handle->lanes);
    free(handle->buffered_audio.samples);
    free(handle->buffered_audio.blocks);
    gui_ld_rf_digital_destroy(handle->ld_digital);
    gui_ld_rf_ac3_destroy(handle->ld_ac3);
    gui_ld_rf_analog_destroy(handle->ld_audio);
    if (handle->core) gui_rf_decoder_destroy(handle->core);
    gui_beta_hifi_destroy(handle->beta_audio);
    if (handle->audio) gui_vhs_hifi_destroy(handle->audio);
    gui_rf_resampler_destroy(handle->resampler);
    free(handle);
}

/* Read only at a block boundary after all DSP workers have joined. */
PREVIEW_EXPORT int realtime_lock_flags(const preview_handle *handle) {
    int flags = handle->core ? gui_rf_decoder_video_lock_flags(handle->core) : 0;
    bool audio = gui_vhs_hifi_locked(handle->audio) || gui_ld_rf_analog_locked(handle->ld_audio)
        || gui_ld_rf_digital_locked(handle->ld_digital) || gui_ld_rf_ac3_locked(handle->ld_ac3);
    if (handle->beta_audio) {
        gui_beta_hifi_status_t status;
        gui_beta_hifi_get_status(handle->beta_audio, &status);
        audio = status.locked;
    }
    return flags | (audio ? 8 : 0);
}

PREVIEW_EXPORT void realtime_reset(preview_handle *handle) {
    handle->have_source_sample = false;
    gui_ld_rf_digital_reset(handle->ld_digital);
    gui_ld_rf_ac3_reset(handle->ld_ac3);
    if (handle->ld_audio) gui_ld_rf_analog_reset(handle->ld_audio);
    if (handle->core) gui_rf_decoder_reset_profile(handle->core, gui_rf_decoder_get_profile(handle->core));
    gui_beta_hifi_reset(handle->beta_audio);
    if (handle->audio) gui_vhs_hifi_reset(handle->audio);
    gui_rf_resampler_reset(handle->resampler);
}

typedef void (*preview_pcm_fn)(void *context, const float *pcm, size_t frames,
                              uint64_t end_sample, int locked);

typedef struct {
    preview_pcm_fn sink;
    void *context;
    gui_ld_rf_analog_t *ld_audio;
    preview_fp_state host_mode;
} preview_pcm_context;

static void preview_send_ld_pcm(void *context, const float *pcm, size_t frames, uint64_t end_sample) {
    preview_pcm_context *output = context;
    preview_fp_state dsp_mode = preview_fp_get();
    preview_fp_set(output->host_mode);
    output->sink(output->context, pcm, frames, end_sample, gui_ld_rf_analog_locked(output->ld_audio));
    preview_fp_set(dsp_mode);
}

// Digital PCM is delivered only for validated audio. Gaps are represented
// on the RF clock instead of bridging them with interpolated samples.
static void preview_send_digital_pcm(void *context, const float *pcm, size_t frames, uint64_t end) {
    preview_pcm_context *output = context;
    output->sink(output->context, pcm, frames, end, 1);
}

PREVIEW_EXPORT void realtime_finish(preview_handle *handle, preview_pcm_fn sink, void *context) {
    preview_pcm_context output = {sink, context};
    if (handle->ld_ac3)
        gui_ld_rf_ac3_finish(handle->ld_ac3, preview_send_digital_pcm, &output);
    if (handle->ld_digital)
        gui_ld_rf_digital_finish(handle->ld_digital, preview_send_digital_pcm, &output);
    realtime_reset(handle);
}

static void preview_send_pcm(void *context, const float *pcm, size_t frames,
                             uint64_t end_sample, const gui_beta_hifi_status_t *status) {
    preview_pcm_context *output = context;
    output->sink(output->context, pcm, frames, end_sample, status->locked ? 1 : 0);
}

typedef struct {
    preview_handle *handle;
    const float *samples;
    size_t count;
    uint64_t first_sample;
    preview_pcm_fn sink;
    void *context;
    bool pending;
} preview_audio_job;

static void preview_buffer_audio(void *context,const float *pcm,size_t frames,uint64_t end,int locked) {
    preview_audio_buffer *b=context;
    if (b->failed) return;
    if (b->block_count==b->block_cap) {
        size_t cap=b->block_cap ? 2*b->block_cap : 16;
        preview_audio_block *blocks=realloc(b->blocks,cap*sizeof(*blocks));
        if (!blocks) { b->failed=true; return; }
        b->blocks=blocks;
        b->block_cap=cap;
    }
    size_t needed=b->sample_count+2*frames;
    if (needed>b->sample_cap) {
        size_t cap=needed>2*b->sample_cap ? needed : 2*b->sample_cap;
        float *samples=realloc(b->samples,cap*sizeof(*samples));
        if (!samples) { b->failed=true; return; }
        b->samples=samples;
        b->sample_cap=cap;
    }
    memcpy(b->samples+b->sample_count,pcm,2*frames*sizeof(*pcm));
    b->sample_count=needed;
    b->blocks[b->block_count++]=(preview_audio_block){frames,end,locked};
}

static void preview_decode_audio(void *context_job) {
    preview_audio_job *j=context_job;
    preview_handle *handle=j->handle;
    const float *video=j->samples;
    size_t count=j->count;
    uint64_t first_sample=j->first_sample;
    preview_pcm_fn audio_sink=j->pending ? preview_buffer_audio : j->sink;
    void *context=j->pending ? &handle->buffered_audio : j->context;
    if (handle->beta_audio) {
        preview_pcm_context output = { audio_sink, context };
        gui_beta_hifi_process(handle->beta_audio, video, count, first_sample, preview_send_pcm, &output);
    }
    if (handle->ld_audio) {
        preview_pcm_context output = { audio_sink, context, handle->ld_audio, preview_fp_get() };
        preview_fp_set(preview_fp_flush_subnormals(output.host_mode));
        gui_ld_rf_analog_process(handle->ld_audio, video, count, first_sample, preview_send_ld_pcm, &output);
        preview_fp_set(output.host_mode);
    }
    if (handle->ld_ac3) {
        preview_pcm_context output = { audio_sink, context };
        gui_ld_rf_ac3_process(handle->ld_ac3, video, count, first_sample, preview_send_digital_pcm, &output);
    }
    if (handle->ld_digital) {
        preview_pcm_context output = { audio_sink, context };
        gui_ld_rf_digital_process(handle->ld_digital, video, count, first_sample, preview_send_digital_pcm, &output);
    }
}

/* The serialized public sinks retain audio-before-video order for this block.
 * Only the Process caller drains this buffer, after the worker has stopped. */
static void preview_deliver_audio(preview_audio_job *j) {
    if (!j->pending) return;
    preview_handle *h=j->handle;
    if (h->lanes[h->lane_count-1].busy) preview_wait_lane(&h->lanes[h->lane_count-1]);
    j->pending=false;
    preview_audio_buffer *b=&h->buffered_audio;
    size_t offset=0;
    for (size_t i=0;i<b->block_count;i++) {
        preview_audio_block block=b->blocks[i];
        j->sink(j->context,b->samples+offset,block.frames,block.end,block.locked);
        offset+=2*block.frames;
    }
}

typedef struct {
    gui_rf_field_callback_t sink;
    preview_audio_job *audio;
    void *context;
    preview_fp_state host_mode;
} preview_field_output;

static void preview_field_in_host_mode(void *context, const uint8_t *rgba, int width,
    int rows, int parity, uint64_t start, int x, int y, int active_width, int active_height) {
    preview_field_output *output = context;
    preview_fp_state dsp_mode = preview_fp_get();
    preview_fp_set(output->host_mode);
    preview_deliver_audio(output->audio);
    output->sink(output->context, rgba, width, rows, parity, start, x, y, active_width, active_height);
    preview_fp_set(dsp_mode);
}

PREVIEW_EXPORT int realtime_process(preview_handle *handle, const int16_t *input,
    size_t count, uint64_t first_sample, gui_rf_field_callback_t sink, preview_pcm_fn audio_sink,
    void *context) {
    if (count > sizeof(handle->input) / sizeof(handle->input[0])) return 0;
    bool new_segment = !handle->have_source_sample || first_sample != handle->next_source_sample;
    if (handle->have_source_sample && new_segment) realtime_reset(handle);
    handle->have_source_sample = true;
    handle->next_source_sample = first_sample + count;

    if (!handle->resampler)
        for (size_t i = 0; i < count; i++) handle->input[i] = input[i] * (1.0f / 32768.0f);
    const float *video = handle->input;
    if (handle->resampler) {
        // Keep the decimator on the even source sample clock after every reset.
        if (new_segment && (first_sample & 1u)) {
            ++input;
            ++first_sample;
            --count;
        }
        if (!count) return 1;
        size_t length;
        if (!gui_rf_resampler_process(handle->resampler, input, count, handle->resampled,
                sizeof(handle->resampled) / sizeof(handle->resampled[0]), &length)) return 0;
        video = handle->resampled;
        count = length;
        first_sample = (first_sample + 1u) / 2u;
    }
    if (handle->audio) {
        preview_pcm_context output = { audio_sink, context };
        gui_vhs_hifi_process(handle->audio, video, count, first_sample, preview_send_pcm, &output);
        return 1;
    }

    /* LD and four-carrier Betamax use dedicated video front ends. Their first
     * helper is available for audio even with a two-thread budget. */
    bool parallel_audio=handle->lane_count>0 &&
        (handle->lane_count>=2 || gui_rf_decoder_is_laserdisc(handle->core) ||
         gui_rf_decoder_get_profile(handle->core)==GUI_RF_PROFILE_NTSC_BETAMAX_HIFI) &&
        (handle->beta_audio || handle->ld_audio || handle->ld_digital || handle->ld_ac3);
    preview_audio_job audio={handle,video,count,first_sample,audio_sink,context,parallel_audio};
    if (parallel_audio) {
        handle->buffered_audio.block_count=handle->buffered_audio.sample_count=0;
        handle->buffered_audio.failed=false;
        preview_start_lane(&handle->lanes[handle->lane_count-1],preview_decode_audio,&audio);
    } else preview_decode_audio(&audio);
    gui_rf_field_sink_t saved_sink =
        gui_rf_decoder_swap_field_sink(handle->core, (gui_rf_field_sink_t){sink, context});
    preview_field_output output = { sink, &audio, context, preview_fp_get() };
    bool flush_video = handle->beta_audio || gui_rf_decoder_is_laserdisc(handle->core)
        || gui_rf_decoder_get_profile(handle->core)==GUI_RF_PROFILE_PAL_BETAMAX;
    if (flush_video || parallel_audio) {
        // Silent RF produces subnormal IIR tails in the video front end.
        gui_rf_decoder_swap_field_sink(handle->core, (gui_rf_field_sink_t){preview_field_in_host_mode, &output});
        if (flush_video) preview_fp_set(preview_fp_flush_subnormals(output.host_mode));
    }
    gui_rf_decoder_process(handle->core, video, count, first_sample, NULL, NULL);
    if (flush_video) preview_fp_set(output.host_mode);
    gui_rf_decoder_swap_field_sink(handle->core, saved_sink);
    preview_deliver_audio(&audio);
    return !parallel_audio || !handle->buffered_audio.failed;
}
