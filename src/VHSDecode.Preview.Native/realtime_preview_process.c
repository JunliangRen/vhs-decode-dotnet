#include "realtime_preview_internal.h"
#include <stdlib.h>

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
    preview_workers *pool=context;
    /* Lane zero can already be filtering the next RF chunk. Never wait for it
     * here: the other workers and the caller render the current field. */
    if (pool->parallel_carriers) {
        /* A completed audio job has also joined its carrier helper. Both
         * lanes can render while the caller retains the pending PCM. */
        preview_poll_lane(&pool->lanes[pool->count-1]);
    }
    int first=pool->lanes[0].busy ? 1 : 0;
    int workers=pool->count-first;
    if (workers>0 && pool->count>1 && pool->lanes[pool->count-1].busy) {
        workers--;
        if (pool->parallel_carriers) workers--;
    }
    int max_workers=count/min_grain-1;
    if (max_workers<0) max_workers=0;
    if (workers>max_workers) workers=max_workers;
    preview_range_job jobs[PREVIEW_MAX_THREADS];
    for (int i=0;i<workers;i++) {
        jobs[i]=(preview_range_job){work,job,i*count/(workers+1),(i+1)*count/(workers+1)};
        preview_start_lane(&pool->lanes[first+i],preview_run_range,&jobs[i]);
    }
    work(job,workers*count/(workers+1),count);
    for (int i=0;i<workers;i++) preview_wait_lane(&pool->lanes[first+i]);
}

PREVIEW_EXPORT int realtime_set_threads(preview_handle *handle, int threads) {
    preview_workers *workers = &handle->workers;
    if (threads < 2 || threads > PREVIEW_MAX_THREADS || workers->lanes) return 0;
    workers->lanes = calloc(threads - 1, sizeof(*workers->lanes));
    if (!workers->lanes) return 0;
    while (workers->count < threads - 1) {
        if (!preview_init_lane(&workers->lanes[workers->count])) {
            while (workers->count > 0)
                preview_stop_lane(&workers->lanes[--workers->count]);
            free(workers->lanes);
            workers->lanes = NULL;
            return 0;
        }
        workers->count++;
    }
    if (handle->audio.track == PREVIEW_AUDIO_VHS_HIFI)
        return gui_vhs_hifi_set_parallel(handle->audio.decoder.vhs, preview_parallel_ranges, workers);

    gui_rf_lane_runner_t runner = {preview_start_lane, preview_wait_lane, workers->lanes};
    bool beta_audio = handle->audio.track == PREVIEW_AUDIO_BETA_HIFI;
    /* With one helper the combined Beta session reserves it for audio. */
    if (!beta_audio || workers->count > 1)
        gui_rf_decoder_set_lane_runner(handle->core, &runner);
    if (beta_audio && workers->count >= 3) {
        runner.context = &workers->lanes[workers->count - 2];
        workers->parallel_carriers = gui_beta_hifi_set_runner(handle->audio.decoder.beta, runner);
    }
    gui_rf_decoder_set_parallel_renderer(handle->core, preview_parallel_ranges, workers);
    return 1;
}

/* A source block borrows session storage until all lanes for this call have joined. */
static bool preview_prepare_block(preview_handle *handle, const int16_t *input, size_t count,
                                  uint64_t first_sample, preview_block *block) {
    preview_source *source = &handle->source;
    bool new_segment = !source->have_sample || first_sample != source->next_sample;
    if (source->have_sample && new_segment) realtime_reset(handle);
    source->have_sample = true;
    source->next_sample = first_sample + count;

    if (!source->resampler) {
        for (size_t i = 0; i < count; i++) source->input[i] = input[i] * (1.0f / 32768.0f);
        *block = (preview_block){source->input, count, first_sample};
        return true;
    }

    /* Keep the decimator on the even source sample clock after every reset. */
    if (new_segment && (first_sample & 1u)) {
        ++input;
        ++first_sample;
        --count;
    }
    if (!count) {
        *block = (preview_block){0};
        return true;
    }
    size_t length;
    if (!gui_rf_resampler_process(source->resampler, input, count, source->resampled,
            sizeof(source->resampled) / sizeof(source->resampled[0]), &length)) return false;
    *block = (preview_block){source->resampled, length, (first_sample + 1u) / 2u};
    return true;
}

typedef struct {
    preview_audio *audio;
    const preview_block *block;
    preview_lane *lane;
    preview_audio_buffer *buffer;
    preview_pcm_fn sink;
    void *context;
} preview_audio_job;

static void preview_decode_audio(void *context) {
    preview_audio_job *job = context;
    preview_audio_decode(job->audio, job->block, preview_buffer_audio, job->buffer);
}

/* Only the caller publishes audio. It drains once, before a field from the same
 * block or at block completion if there was no field. The worker owns the
 * buffer until it completes, even if another stage already joined that lane. */
static void preview_deliver_audio(preview_audio_job *job) {
    if (!job->lane) return;
    if (job->lane->busy) preview_wait_lane(job->lane);
    job->lane = NULL;
    preview_audio_buffer_publish(job->buffer, job->sink, job->context);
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
    if (count > sizeof(handle->source.input) / sizeof(handle->source.input[0])) return 0;
    preview_block block;
    if (!preview_prepare_block(handle, input, count, first_sample, &block)) return 0;
    if (!block.samples) return 1;

    if (handle->audio.track == PREVIEW_AUDIO_VHS_HIFI) {
        preview_audio_decode(&handle->audio, &block, audio_sink, context);
        return 1;
    }

    preview_workers *workers = &handle->workers;
    /* LD and four-carrier Betamax can reserve the first helper for audio. */
    bool parallel_audio = workers->count > 0 && handle->audio.track != PREVIEW_AUDIO_NONE &&
        (workers->count >= 2 || handle->audio_can_share_first_lane);
    preview_audio_job audio = {
        .audio = &handle->audio, .block = &block, .buffer = &handle->buffered_audio,
        .sink = audio_sink, .context = context
    };
    if (parallel_audio) {
        audio.lane = &workers->lanes[workers->count - 1];
        preview_audio_buffer_clear(audio.buffer);
        preview_start_lane(audio.lane, preview_decode_audio, &audio);
    } else if (handle->audio.track != PREVIEW_AUDIO_NONE) {
        preview_audio_decode(&handle->audio, &block, audio_sink, context);
    }

    gui_rf_field_sink_t saved_sink =
        gui_rf_decoder_swap_field_sink(handle->core, (gui_rf_field_sink_t){sink, context});
    preview_field_output output = {sink, &audio, context, preview_fp_get()};
    bool flush_video = handle->flush_video;
    if (flush_video || parallel_audio) {
        /* Silent RF produces subnormal IIR tails in the video front end. */
        gui_rf_decoder_swap_field_sink(handle->core, (gui_rf_field_sink_t){preview_field_in_host_mode, &output});
        if (flush_video) preview_fp_set(preview_fp_flush_subnormals(output.host_mode));
    }
    gui_rf_decoder_process(handle->core, block.samples, block.count, block.first_sample, NULL, NULL);
    if (flush_video) preview_fp_set(output.host_mode);
    gui_rf_decoder_swap_field_sink(handle->core, saved_sink);
    preview_deliver_audio(&audio);
    return !parallel_audio || !handle->buffered_audio.failed;
}
