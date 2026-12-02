#include "realtime_preview_internal.h"
#include <stdlib.h>
#include <string.h>

bool preview_audio_open(preview_audio *audio, int track, bool pal, uint32_t sample_rate) {
    switch (track) {
    case PREVIEW_AUDIO_VHS_HIFI:
        audio->track = PREVIEW_AUDIO_VHS_HIFI;
        audio->decoder.vhs = gui_vhs_hifi_create(pal ? GUI_RF_PAL : GUI_RF_NTSC, sample_rate);
        return audio->decoder.vhs != NULL;
    case PREVIEW_AUDIO_BETA_HIFI:
        audio->track = PREVIEW_AUDIO_BETA_HIFI;
        audio->decoder.beta = gui_beta_hifi_create();
        return audio->decoder.beta != NULL;
    case PREVIEW_AUDIO_LD_ANALOG:
        audio->track = PREVIEW_AUDIO_LD_ANALOG;
        audio->decoder.ld_analog = gui_ld_rf_analog_create(pal ? GUI_LD_RF_PAL : GUI_LD_RF_NTSC);
        return audio->decoder.ld_analog != NULL;
    case PREVIEW_AUDIO_LD_PCM:
    case PREVIEW_AUDIO_LD_DTS:
        audio->track = (preview_audio_track)track;
        audio->decoder.ld_digital = gui_ld_rf_digital_create(track == PREVIEW_AUDIO_LD_DTS);
        return audio->decoder.ld_digital != NULL;
    case PREVIEW_AUDIO_LD_AC3:
        audio->track = PREVIEW_AUDIO_LD_AC3;
        audio->decoder.ld_ac3 = gui_ld_rf_ac3_create();
        return audio->decoder.ld_ac3 != NULL;
    default:
        audio->track = PREVIEW_AUDIO_NONE;
        return true;
    }
}

void preview_audio_close(preview_audio *audio) {
    switch (audio->track) {
    case PREVIEW_AUDIO_VHS_HIFI: gui_vhs_hifi_destroy(audio->decoder.vhs); break;
    case PREVIEW_AUDIO_BETA_HIFI: gui_beta_hifi_destroy(audio->decoder.beta); break;
    case PREVIEW_AUDIO_LD_ANALOG: gui_ld_rf_analog_destroy(audio->decoder.ld_analog); break;
    case PREVIEW_AUDIO_LD_PCM:
    case PREVIEW_AUDIO_LD_DTS: gui_ld_rf_digital_destroy(audio->decoder.ld_digital); break;
    case PREVIEW_AUDIO_LD_AC3: gui_ld_rf_ac3_destroy(audio->decoder.ld_ac3); break;
    case PREVIEW_AUDIO_NONE: break;
    }
}

bool preview_audio_locked(const preview_audio *audio) {
    switch (audio->track) {
    case PREVIEW_AUDIO_VHS_HIFI: return gui_vhs_hifi_locked(audio->decoder.vhs);
    case PREVIEW_AUDIO_BETA_HIFI: {
        gui_beta_hifi_status_t status;
        gui_beta_hifi_get_status(audio->decoder.beta, &status);
        return status.locked;
    }
    case PREVIEW_AUDIO_LD_ANALOG: return gui_ld_rf_analog_locked(audio->decoder.ld_analog);
    case PREVIEW_AUDIO_LD_PCM:
    case PREVIEW_AUDIO_LD_DTS: return gui_ld_rf_digital_locked(audio->decoder.ld_digital);
    case PREVIEW_AUDIO_LD_AC3: return gui_ld_rf_ac3_locked(audio->decoder.ld_ac3);
    case PREVIEW_AUDIO_NONE: return false;
    }
    return false;
}

void preview_audio_reset(preview_audio *audio) {
    switch (audio->track) {
    case PREVIEW_AUDIO_VHS_HIFI: gui_vhs_hifi_reset(audio->decoder.vhs); break;
    case PREVIEW_AUDIO_BETA_HIFI: gui_beta_hifi_reset(audio->decoder.beta); break;
    case PREVIEW_AUDIO_LD_ANALOG: gui_ld_rf_analog_reset(audio->decoder.ld_analog); break;
    case PREVIEW_AUDIO_LD_PCM:
    case PREVIEW_AUDIO_LD_DTS: gui_ld_rf_digital_reset(audio->decoder.ld_digital); break;
    case PREVIEW_AUDIO_LD_AC3: gui_ld_rf_ac3_reset(audio->decoder.ld_ac3); break;
    case PREVIEW_AUDIO_NONE: break;
    }
}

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

static void preview_send_pcm(void *context, const float *pcm, size_t frames,
                             uint64_t end_sample, const gui_beta_hifi_status_t *status) {
    preview_pcm_context *output = context;
    output->sink(output->context, pcm, frames, end_sample, status->locked ? 1 : 0);
}

void preview_audio_finish(preview_audio *audio, preview_pcm_fn sink, void *context) {
    preview_pcm_context output = {.sink = sink, .context = context};
    switch (audio->track) {
    case PREVIEW_AUDIO_LD_AC3:
        gui_ld_rf_ac3_finish(audio->decoder.ld_ac3, preview_send_digital_pcm, &output);
        break;
    case PREVIEW_AUDIO_LD_PCM:
    case PREVIEW_AUDIO_LD_DTS:
        gui_ld_rf_digital_finish(audio->decoder.ld_digital, preview_send_digital_pcm, &output);
        break;
    default:
        break;
    }
}

void preview_audio_decode(preview_audio *audio, const preview_block *block,
                          preview_pcm_fn sink, void *context) {
    preview_pcm_context output = {.sink = sink, .context = context};
    const float *samples = block->samples;
    size_t count = block->count;
    uint64_t first_sample = block->first_sample;
    switch (audio->track) {
    case PREVIEW_AUDIO_VHS_HIFI:
        gui_vhs_hifi_process(audio->decoder.vhs, samples, count, first_sample, preview_send_pcm, &output);
        break;
    case PREVIEW_AUDIO_BETA_HIFI:
        gui_beta_hifi_process(audio->decoder.beta, samples, count, first_sample, preview_send_pcm, &output);
        break;
    case PREVIEW_AUDIO_LD_ANALOG:
        output.ld_audio = audio->decoder.ld_analog;
        output.host_mode = preview_fp_get();
        preview_fp_set(preview_fp_flush_subnormals(output.host_mode));
        gui_ld_rf_analog_process(output.ld_audio, samples, count, first_sample, preview_send_ld_pcm, &output);
        preview_fp_set(output.host_mode);
        break;
    case PREVIEW_AUDIO_LD_AC3:
        gui_ld_rf_ac3_process(audio->decoder.ld_ac3, samples, count, first_sample, preview_send_digital_pcm, &output);
        break;
    case PREVIEW_AUDIO_LD_PCM:
    case PREVIEW_AUDIO_LD_DTS:
        gui_ld_rf_digital_process(audio->decoder.ld_digital, samples, count, first_sample, preview_send_digital_pcm, &output);
        break;
    case PREVIEW_AUDIO_NONE:
        break;
    }
}

void preview_audio_buffer_clear(preview_audio_buffer *buffer) {
    buffer->block_count = buffer->sample_count = 0;
    buffer->failed = false;
}

void preview_audio_buffer_release(preview_audio_buffer *buffer) {
    free(buffer->samples);
    free(buffer->blocks);
}

void preview_buffer_audio(void *context,const float *pcm,size_t frames,uint64_t end,int locked) {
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

void preview_audio_buffer_publish(const preview_audio_buffer *buffer, preview_pcm_fn sink, void *context) {
    size_t offset = 0;
    for (size_t i = 0; i < buffer->block_count; ++i) {
        preview_audio_block block = buffer->blocks[i];
        sink(context, buffer->samples + offset, block.frames, block.end, block.locked);
        offset += 2 * block.frames;
    }
}
