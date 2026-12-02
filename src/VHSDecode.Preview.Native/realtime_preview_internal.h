#ifndef REALTIME_PREVIEW_INTERNAL_H
#define REALTIME_PREVIEW_INTERNAL_H

#include "gui_rf_preview_session.h"
#include "preview_worker.h"
#include "gui_beta_hifi.h"
#include "gui_rf_resampler.h"
#include "gui_vhs_hifi.h"
#include "gui_ld_rf_analog.h"
#include "gui_ld_rf_digital.h"
#include "gui_ld_rf_ac3.h"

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

typedef struct {
    preview_audio_track track;
    union {
        gui_vhs_hifi_decoder_t *vhs;
        gui_beta_hifi_decoder_t *beta;
        gui_ld_rf_analog_t *ld_analog;
        gui_ld_rf_digital_t *ld_digital;
        gui_ld_rf_ac3_t *ld_ac3;
    } decoder;
} preview_audio;

typedef void (*preview_pcm_fn)(void *context, const float *pcm, size_t frames,
                              uint64_t end_sample, int locked);

typedef struct {
    size_t frames;
    uint64_t end;
    int locked;
} preview_audio_block;

/* Codec block boundaries and timestamps survive buffering, recovery and seeks. */
typedef struct {
    preview_audio_block *blocks;
    float *samples;
    size_t block_cap, sample_cap, block_count, sample_count;
    bool failed;
} preview_audio_buffer;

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
    preview_audio_buffer buffered_audio;
} preview_handle;

typedef struct {
    const float *samples;
    size_t count;
    uint64_t first_sample;
} preview_block;

bool preview_audio_open(preview_audio *audio, int track, bool pal, uint32_t sample_rate);
void preview_audio_close(preview_audio *audio);
bool preview_audio_locked(const preview_audio *audio);
void preview_audio_reset(preview_audio *audio);
void preview_audio_finish(preview_audio *audio, preview_pcm_fn sink, void *context);
void preview_audio_decode(preview_audio *audio, const preview_block *block,
                          preview_pcm_fn sink, void *context);

void preview_audio_buffer_clear(preview_audio_buffer *buffer);
void preview_audio_buffer_release(preview_audio_buffer *buffer);
void preview_buffer_audio(void *context, const float *pcm, size_t frames, uint64_t end, int locked);
void preview_audio_buffer_publish(const preview_audio_buffer *buffer, preview_pcm_fn sink, void *context);

PREVIEW_EXPORT void realtime_reset(preview_handle *handle);

#endif
