#include "realtime_preview_internal.h"
#include <stdlib.h>
#include <string.h>

static void preview_pcm_buffer_clear(preview_pcm_buffer *buffer) {
    buffer->block_count = buffer->sample_count = 0;
    buffer->failed = false;
}

void preview_pcm_buffer_release(preview_pcm_buffer *buffer) {
    free(buffer->samples);
    free(buffer->blocks);
    *buffer = (preview_pcm_buffer){0};
}

static size_t grown_capacity(size_t current, size_t needed, size_t limit) {
    size_t doubled = current <= limit / 2 ? current * 2 : limit;
    return needed > doubled ? needed : doubled;
}

void preview_pcm_buffer_append(preview_pcm_buffer *buffer, const float *pcm, size_t frames,
                               uint64_t end, int locked, preview_pcm_reallocate_fn reallocate) {
    if (buffer->failed) return;
    const size_t block_limit = SIZE_MAX / sizeof(*buffer->blocks);
    const size_t sample_limit = SIZE_MAX / sizeof(*buffer->samples);
    if (buffer->block_count == block_limit || frames > (sample_limit - buffer->sample_count) / 2) {
        buffer->failed = true;
        return;
    }

    if (buffer->block_count == buffer->block_cap) {
        size_t cap = buffer->block_cap ? grown_capacity(buffer->block_cap, buffer->block_count + 1,
                                                          block_limit) : 16;
        preview_pcm_block *blocks = reallocate(buffer->blocks, cap * sizeof(*blocks));
        if (!blocks) {
            buffer->failed = true;
            return;
        }
        buffer->blocks = blocks;
        buffer->block_cap = cap;
    }
    size_t needed = buffer->sample_count + 2 * frames;
    if (needed > buffer->sample_cap) {
        size_t cap = grown_capacity(buffer->sample_cap, needed, sample_limit);
        float *samples = reallocate(buffer->samples, cap * sizeof(*samples));
        if (!samples) {
            buffer->failed = true;
            return;
        }
        buffer->samples = samples;
        buffer->sample_cap = cap;
    }
    memcpy(buffer->samples + buffer->sample_count, pcm, 2 * frames * sizeof(*pcm));
    buffer->sample_count = needed;
    buffer->blocks[buffer->block_count++] = (preview_pcm_block){frames, end, locked};
}

void preview_pcm_buffer_publish(const preview_pcm_buffer *buffer, preview_pcm_fn sink, void *context) {
    size_t offset = 0;
    for (size_t i = 0; i < buffer->block_count; ++i) {
        preview_pcm_block block = buffer->blocks[i];
        sink(context, buffer->samples + offset, block.frames, block.end, block.locked);
        offset += 2 * block.frames;
    }
}

static void capture_pcm(void *context, const float *pcm, size_t frames, uint64_t end, int locked) {
    preview_pcm_buffer_append(context, pcm, frames, end, locked, realloc);
}

static void decode_audio(void *context) {
    preview_pcm_job *job = context;
    preview_audio_decode(job->audio, job->block, capture_pcm, job->buffer);
}

void preview_pcm_job_start(preview_pcm_job *job, preview_lane *lane) {
    job->pending_lane = lane;
    preview_pcm_buffer_clear(job->buffer);
    preview_start_lane(lane, decode_audio, job);
}

/* Only the caller publishes PCM. Deliver exactly once before the first field from
 * this RF block, or at block completion if no field was recovered. */
void preview_pcm_job_deliver(preview_pcm_job *job) {
    if (!job->pending_lane) return;
    if (job->pending_lane->busy) preview_wait_lane(job->pending_lane);
    job->pending_lane = NULL;
    preview_pcm_buffer_publish(job->buffer, job->sink, job->context);
}
