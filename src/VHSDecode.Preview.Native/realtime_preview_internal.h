#ifndef REALTIME_PREVIEW_INTERNAL_H
#define REALTIME_PREVIEW_INTERNAL_H

#include "gui_rf_preview_session.h"
#include "gui_rf_resampler.h"
#include "preview_worker.h"

/* Existing realtime_open_v8/v9 wire values; unknown legacy tracks open video only. */
typedef enum {
    PREVIEW_AUDIO_NONE = 0,
    PREVIEW_AUDIO_VHS_HIFI = 1,
    PREVIEW_AUDIO_BETA_HIFI = 2,
    PREVIEW_AUDIO_LD_ANALOG = 3,
    PREVIEW_AUDIO_LD_PCM = 4,
    PREVIEW_AUDIO_LD_DTS = 5,
    PREVIEW_AUDIO_LD_AC3 = 6
} preview_audio_track;

typedef enum {
    PREVIEW_AUDIO_MODE_NONE,
    PREVIEW_AUDIO_MODE_VHS_ONLY,
    PREVIEW_AUDIO_MODE_BETA_VIDEO,
    PREVIEW_AUDIO_MODE_LD_VIDEO
} preview_audio_mode;

typedef struct preview_audio_route preview_audio_route;

typedef struct {
    const preview_audio_route *route;
    void *decoder;
    preview_audio_mode mode;
} preview_audio;

typedef void (*preview_pcm_fn)(void *context, const float *pcm, size_t frames,
                              uint64_t end_sample, int locked);

typedef struct {
    size_t frames;
    uint64_t end;
    int locked;
} preview_pcm_block;

/* Codec block boundaries and timestamps survive buffering, recovery and seeks. */
typedef struct {
    preview_pcm_block *blocks;
    float *samples;
    size_t block_cap, sample_cap, block_count, sample_count;
    bool failed;
} preview_pcm_buffer;

typedef struct {
    const float *samples;
    size_t count;
    uint64_t first_sample;
} preview_block;

/* The input block, audio decoder and reusable PCM buffer are borrowed until the job joins.
 * A pending lane stays marked for delivery even if field scheduling already joined it. */
typedef struct {
    preview_audio *audio;
    const preview_block *block;
    preview_pcm_buffer *buffer;
    preview_pcm_fn sink;
    void *context;
    preview_lane *pending_lane;
} preview_pcm_job;

typedef struct {
    gui_rf_resampler_t *resampler;
    uint64_t next_sample;
    bool have_sample;
    float input[65536];
    float resampled[32768];
} preview_source;

typedef struct {
    preview_lane *lanes;
    int count;
    bool parallel_carriers;
} preview_workers;

typedef struct preview_handle {
    gui_rf_decoder_t *core;
    preview_audio audio;
    bool audio_can_share_first_lane;
    bool flush_video;
    preview_source source;
    preview_workers workers;
    preview_pcm_buffer buffered_audio;
} preview_handle;

void preview_audio_select(preview_audio *audio, int track);
bool preview_audio_open(preview_audio *audio, bool pal, uint32_t sample_rate);
void preview_audio_close(preview_audio *audio);
bool preview_audio_locked(const preview_audio *audio);
void preview_audio_reset(preview_audio *audio);
void preview_audio_finish(preview_audio *audio, preview_pcm_fn sink, void *context);
void preview_audio_decode(preview_audio *audio, const preview_block *block,
                          preview_pcm_fn sink, void *context);
bool preview_audio_set_vhs_parallel(preview_audio *audio, gui_rf_parallel_fn run, void *workers);
bool preview_audio_set_beta_runner(preview_audio *audio, gui_rf_lane_runner_t runner);

typedef void *(*preview_pcm_reallocate_fn)(void *memory, size_t size);

void preview_pcm_buffer_release(preview_pcm_buffer *buffer);
void preview_pcm_buffer_append(preview_pcm_buffer *buffer, const float *pcm, size_t frames,
                               uint64_t end, int locked, preview_pcm_reallocate_fn reallocate);
void preview_pcm_buffer_publish(const preview_pcm_buffer *buffer, preview_pcm_fn sink, void *context);

void preview_pcm_job_start(preview_pcm_job *job, preview_lane *lane);
void preview_pcm_job_deliver(preview_pcm_job *job);

PREVIEW_EXPORT void realtime_reset(preview_handle *handle);

#endif
