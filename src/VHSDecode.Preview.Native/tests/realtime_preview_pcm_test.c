#include "realtime_preview_internal.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
        abort(); \
    } \
} while (0)

#ifdef _WIN32
typedef DWORD test_thread;
static test_thread current_thread(void) { return GetCurrentThreadId(); }
static bool on_thread(test_thread thread) { return current_thread() == thread; }
#else
typedef pthread_t test_thread;
static test_thread current_thread(void) { return pthread_self(); }
static bool on_thread(test_thread thread) { return pthread_equal(current_thread(), thread) != 0; }
#endif

typedef struct {
    test_thread caller;
    preview_fp_state host_mode;
    uint64_t ends[32];
    size_t frames[32];
    int locks[32];
    float stereo[64];
    size_t count, sample_count;
} capture;

static void receive_pcm(void *context, const float *samples, size_t frames, uint64_t end, int locked) {
    capture *result = context;
    preview_fp_state current_mode = preview_fp_get();
    CHECK(on_thread(result->caller));
    CHECK(memcmp(&current_mode, &result->host_mode, sizeof(current_mode)) == 0);
    CHECK(result->count < 32 && result->sample_count + 2 * frames <= 64);
    result->ends[result->count] = end;
    result->frames[result->count] = frames;
    result->locks[result->count++] = locked;
    memcpy(result->stereo + result->sample_count, samples, 2 * frames * sizeof(*samples));
    result->sample_count += 2 * frames;
}

typedef struct {
    test_thread caller;
    const preview_block *expected_block;
    unsigned calls;
} test_decoder;

/* Link the real worker and PCM path, and provide a decoder that reuses its borrowed PCM. */
void preview_audio_decode(preview_audio *audio, const preview_block *block,
                          preview_pcm_fn sink, void *context) {
    test_decoder *decoder = audio->decoder;
    CHECK(!on_thread(decoder->caller));
    CHECK(block == decoder->expected_block);
    ++decoder->calls;
    float pcm[] = {0.25f, -0.5f, 0.5f, -0.75f};
    sink(context, pcm, 2, block->first_sample + 2, 0);
    pcm[0] = -0.125f;
    pcm[1] = 0.375f;
    sink(context, pcm, 1, block->first_sample + 3, 1);
}

static void check_delivery(bool join_before_delivery) {
    preview_lane lane = {0};
    CHECK(preview_init_lane(&lane));
    float input[] = {1, 2, 3};
    preview_block block = {input, 3, (UINT64_C(1) << 32) + 1};
    capture result = {.caller = current_thread(), .host_mode = preview_fp_get()};
    test_decoder decoder = {result.caller, &block, 0};
    preview_audio audio = {.decoder = &decoder};
    preview_pcm_buffer buffer = {0};
    preview_pcm_job job = {
        .audio = &audio, .block = &block, .buffer = &buffer,
        .sink = receive_pcm, .context = &result
    };
    buffer.failed = true; /* Previous block failure does not poison the next job. */

    preview_pcm_job_start(&job, &lane);
    if (join_before_delivery) preview_wait_lane(&lane);
    CHECK(result.count == 0);
    preview_pcm_job_deliver(&job);
    CHECK(!lane.busy && !job.pending_lane);
    preview_pcm_job_deliver(&job);
    CHECK(!buffer.failed && decoder.calls == 1 && result.count == 2);
    CHECK(result.ends[0] == block.first_sample + 2 && result.ends[1] == block.first_sample + 3);
    CHECK(result.frames[0] == 2 && result.frames[1] == 1);
    CHECK(result.locks[0] == 0 && result.locks[1] == 1);
    const float expected[] = {0.25f, -0.5f, 0.5f, -0.75f, -0.125f, 0.375f};
    CHECK(result.sample_count == 6 && memcmp(result.stereo, expected, sizeof(expected)) == 0);

    preview_stop_lane(&lane);
    preview_pcm_buffer_release(&buffer);
}

static void *reject_allocation(void *memory, size_t bytes) {
    (void)memory;
    (void)bytes;
    return NULL;
}

static void check_sample_allocation_failure(void) {
    preview_pcm_buffer buffer = {0};
    const float pcm[] = {0.25f, -0.5f, 0.5f, -0.75f};
    preview_pcm_buffer_append(&buffer, pcm, 1, 80, 1, realloc);
    preview_pcm_buffer_append(&buffer, pcm, 2, 160, 0, reject_allocation);
    CHECK(buffer.failed && buffer.block_count == 1 && buffer.sample_count == 2);
    preview_pcm_buffer_append(&buffer, pcm, 1, 240, 0, realloc);

    capture result = {.caller = current_thread(), .host_mode = preview_fp_get()};
    preview_pcm_buffer_publish(&buffer, receive_pcm, &result);
    CHECK(result.count == 1 && result.ends[0] == 80 && result.locks[0] == 1);
    CHECK(result.sample_count == 2 && memcmp(result.stereo, pcm, 2 * sizeof(*pcm)) == 0);
    preview_pcm_buffer_release(&buffer);
}

static void check_metadata_allocation_failure(void) {
    preview_pcm_buffer buffer = {0};
    const float pcm[] = {0.25f, -0.5f};
    for (unsigned i = 1; i <= 16; ++i) {
        preview_pcm_buffer_append(&buffer, pcm, 1, i, i % 2, realloc);
    }
    preview_pcm_buffer_append(&buffer, pcm, 1, 17, 0, reject_allocation);
    CHECK(buffer.failed && buffer.block_count == 16 && buffer.sample_count == 32);

    capture result = {.caller = current_thread(), .host_mode = preview_fp_get()};
    preview_pcm_buffer_publish(&buffer, receive_pcm, &result);
    CHECK(result.count == 16 && result.ends[0] == 1 && result.ends[15] == 16);
    for (size_t i = 0; i < result.count; ++i) {
        CHECK(result.frames[i] == 1 && result.locks[i] == (int)((i + 1) % 2));
        CHECK(memcmp(result.stereo + i * 2, pcm, sizeof(pcm)) == 0);
    }
    preview_pcm_buffer_release(&buffer);
}

static void check_excessive_capacity(void) {
    preview_pcm_buffer buffer = {0};
    const float pcm[] = {0.25f, -0.5f};
    preview_pcm_buffer_append(&buffer, pcm, 1, 1, 0, realloc);
    preview_pcm_buffer_append(&buffer, pcm, SIZE_MAX, 2, 0, realloc);
    CHECK(buffer.failed && buffer.block_count == 1 && buffer.sample_count == 2);
    preview_pcm_buffer_release(&buffer);
}

int main(void) {
    check_delivery(false);
    check_delivery(true);
    check_sample_allocation_failure();
    check_metadata_allocation_failure();
    check_excessive_capacity();
    return 0;
}
