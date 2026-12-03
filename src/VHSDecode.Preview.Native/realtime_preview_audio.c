#include "realtime_preview_internal.h"
#include "gui_beta_hifi.h"
#include "gui_ld_rf_ac3.h"
#include "gui_ld_rf_analog.h"
#include "gui_ld_rf_digital.h"
#include "gui_vhs_hifi.h"

typedef struct {
    preview_pcm_fn sink;
    void *context;
} preview_pcm_sink;

typedef struct {
    preview_pcm_sink output;
    gui_ld_rf_analog_t *decoder;
    preview_fp_state host_mode;
} preview_ld_analog_sink;

struct preview_audio_route {
    preview_audio_mode mode;
    void *(*create)(bool pal, uint32_t sample_rate);
    void (*close)(void *decoder);
    bool (*locked)(const void *decoder);
    void (*reset)(void *decoder);
    void (*decode)(void *decoder, const preview_block *block, preview_pcm_sink output);
    void (*finish)(void *decoder, preview_pcm_sink output);
};

static void send_analog_pcm(void *context, const float *pcm, size_t frames, uint64_t end_sample) {
    preview_ld_analog_sink *output = context;
    preview_fp_state dsp_mode = preview_fp_get();
    preview_fp_set(output->host_mode);
    output->output.sink(output->output.context, pcm, frames, end_sample,
                        gui_ld_rf_analog_locked(output->decoder));
    preview_fp_set(dsp_mode);
}

/* Digital gaps remain gaps on the RF clock; only validated PCM is delivered. */
static void send_digital_pcm(void *context, const float *pcm, size_t frames, uint64_t end_sample) {
    preview_pcm_sink *output = context;
    output->sink(output->context, pcm, frames, end_sample, 1);
}

static void send_hifi_pcm(void *context, const float *pcm, size_t frames, uint64_t end_sample,
                          const gui_beta_hifi_status_t *status) {
    preview_pcm_sink *output = context;
    output->sink(output->context, pcm, frames, end_sample, status->locked ? 1 : 0);
}

static void *open_vhs_hifi(bool pal, uint32_t sample_rate) {
    return gui_vhs_hifi_create(pal ? GUI_RF_PAL : GUI_RF_NTSC, sample_rate);
}

static void close_vhs_hifi(void *decoder) {
    gui_vhs_hifi_destroy(decoder);
}

static bool vhs_hifi_locked(const void *decoder) {
    return gui_vhs_hifi_locked(decoder);
}

static void reset_vhs_hifi(void *decoder) {
    gui_vhs_hifi_reset(decoder);
}

static void decode_vhs_hifi(void *decoder, const preview_block *block, preview_pcm_sink output) {
    gui_vhs_hifi_process(decoder, block->samples, block->count, block->first_sample,
                         send_hifi_pcm, &output);
}

static void *open_beta_hifi(bool pal, uint32_t sample_rate) {
    (void)pal;
    (void)sample_rate;
    return gui_beta_hifi_create();
}

static void close_beta_hifi(void *decoder) {
    gui_beta_hifi_destroy(decoder);
}

static bool beta_hifi_locked(const void *decoder) {
    gui_beta_hifi_status_t status;
    gui_beta_hifi_get_status(decoder, &status);
    return status.locked;
}

static void reset_beta_hifi(void *decoder) {
    gui_beta_hifi_reset(decoder);
}

static void decode_beta_hifi(void *decoder, const preview_block *block, preview_pcm_sink output) {
    gui_beta_hifi_process(decoder, block->samples, block->count, block->first_sample,
                          send_hifi_pcm, &output);
}

static void *open_ld_analog(bool pal, uint32_t sample_rate) {
    (void)sample_rate;
    return gui_ld_rf_analog_create(pal ? GUI_LD_RF_PAL : GUI_LD_RF_NTSC);
}

static void close_ld_analog(void *decoder) {
    gui_ld_rf_analog_destroy(decoder);
}

static bool ld_analog_locked(const void *decoder) {
    return gui_ld_rf_analog_locked(decoder);
}

static void reset_ld_analog(void *decoder) {
    gui_ld_rf_analog_reset(decoder);
}

static void decode_ld_analog(void *decoder, const preview_block *block, preview_pcm_sink output) {
    preview_ld_analog_sink analog = {output, decoder, preview_fp_get()};
    preview_fp_set(preview_fp_flush_subnormals(analog.host_mode));
    gui_ld_rf_analog_process(decoder, block->samples, block->count, block->first_sample,
                             send_analog_pcm, &analog);
    preview_fp_set(analog.host_mode);
}

static void *open_ld_pcm(bool pal, uint32_t sample_rate) {
    (void)pal;
    (void)sample_rate;
    return gui_ld_rf_digital_create(false);
}

static void *open_ld_dts(bool pal, uint32_t sample_rate) {
    (void)pal;
    (void)sample_rate;
    return gui_ld_rf_digital_create(true);
}

static void close_ld_digital(void *decoder) {
    gui_ld_rf_digital_destroy(decoder);
}

static bool ld_digital_locked(const void *decoder) {
    return gui_ld_rf_digital_locked(decoder);
}

static void reset_ld_digital(void *decoder) {
    gui_ld_rf_digital_reset(decoder);
}

static void decode_ld_digital(void *decoder, const preview_block *block, preview_pcm_sink output) {
    gui_ld_rf_digital_process(decoder, block->samples, block->count, block->first_sample,
                              send_digital_pcm, &output);
}

static void finish_ld_digital(void *decoder, preview_pcm_sink output) {
    gui_ld_rf_digital_finish(decoder, send_digital_pcm, &output);
}

static void *open_ld_ac3(bool pal, uint32_t sample_rate) {
    (void)pal;
    (void)sample_rate;
    return gui_ld_rf_ac3_create();
}

static void close_ld_ac3(void *decoder) {
    gui_ld_rf_ac3_destroy(decoder);
}

static bool ld_ac3_locked(const void *decoder) {
    return gui_ld_rf_ac3_locked(decoder);
}

static void reset_ld_ac3(void *decoder) {
    gui_ld_rf_ac3_reset(decoder);
}

static void decode_ld_ac3(void *decoder, const preview_block *block, preview_pcm_sink output) {
    gui_ld_rf_ac3_process(decoder, block->samples, block->count, block->first_sample,
                          send_digital_pcm, &output);
}

static void finish_ld_ac3(void *decoder, preview_pcm_sink output) {
    gui_ld_rf_ac3_finish(decoder, send_digital_pcm, &output);
}

static const preview_audio_route routes[] = {
    [PREVIEW_AUDIO_NONE] = { .mode = PREVIEW_AUDIO_MODE_NONE },
    [PREVIEW_AUDIO_VHS_HIFI] = {
        PREVIEW_AUDIO_MODE_VHS_ONLY, open_vhs_hifi, close_vhs_hifi, vhs_hifi_locked,
        reset_vhs_hifi, decode_vhs_hifi, NULL
    },
    [PREVIEW_AUDIO_BETA_HIFI] = {
        PREVIEW_AUDIO_MODE_BETA_VIDEO, open_beta_hifi, close_beta_hifi, beta_hifi_locked,
        reset_beta_hifi, decode_beta_hifi, NULL
    },
    [PREVIEW_AUDIO_LD_ANALOG] = {
        PREVIEW_AUDIO_MODE_LD_VIDEO, open_ld_analog, close_ld_analog, ld_analog_locked,
        reset_ld_analog, decode_ld_analog, NULL
    },
    [PREVIEW_AUDIO_LD_PCM] = {
        PREVIEW_AUDIO_MODE_LD_VIDEO, open_ld_pcm, close_ld_digital, ld_digital_locked,
        reset_ld_digital, decode_ld_digital, finish_ld_digital
    },
    [PREVIEW_AUDIO_LD_DTS] = {
        PREVIEW_AUDIO_MODE_LD_VIDEO, open_ld_dts, close_ld_digital, ld_digital_locked,
        reset_ld_digital, decode_ld_digital, finish_ld_digital
    },
    [PREVIEW_AUDIO_LD_AC3] = {
        PREVIEW_AUDIO_MODE_LD_VIDEO, open_ld_ac3, close_ld_ac3, ld_ac3_locked,
        reset_ld_ac3, decode_ld_ac3, finish_ld_ac3
    }
};

void preview_audio_select(preview_audio *audio, int track) {
    if ((unsigned)track >= sizeof(routes) / sizeof(routes[0])) track = PREVIEW_AUDIO_NONE;
    audio->route = &routes[track];
    audio->mode = audio->route->mode;
}

bool preview_audio_open(preview_audio *audio, bool pal, uint32_t sample_rate) {
    if (!audio->route->create) return true;
    audio->decoder = audio->route->create(pal, sample_rate);
    return audio->decoder != NULL;
}

void preview_audio_close(preview_audio *audio) {
    if (audio->route->close) audio->route->close(audio->decoder);
}

bool preview_audio_locked(const preview_audio *audio) {
    return audio->route->locked && audio->route->locked(audio->decoder);
}

void preview_audio_reset(preview_audio *audio) {
    if (audio->route->reset) audio->route->reset(audio->decoder);
}

void preview_audio_finish(preview_audio *audio, preview_pcm_fn sink, void *context) {
    if (audio->route->finish) audio->route->finish(audio->decoder, (preview_pcm_sink){sink, context});
}

void preview_audio_decode(preview_audio *audio, const preview_block *block,
                          preview_pcm_fn sink, void *context) {
    if (audio->route->decode) audio->route->decode(audio->decoder, block, (preview_pcm_sink){sink, context});
}

bool preview_audio_set_vhs_parallel(preview_audio *audio, gui_rf_parallel_fn run, void *workers) {
    return gui_vhs_hifi_set_parallel(audio->decoder, run, workers);
}

bool preview_audio_set_beta_runner(preview_audio *audio, gui_rf_lane_runner_t runner) {
    return gui_beta_hifi_set_runner(audio->decoder, runner);
}
