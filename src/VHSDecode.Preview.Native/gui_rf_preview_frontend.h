#ifndef GUI_RF_PREVIEW_FRONTEND_H
#define GUI_RF_PREVIEW_FRONTEND_H

#include "gui_rf_preview_internal.h"

enum { RF_TAPE_FRONT_CHUNK = 16384 };

/* Examine binary32 RF storage before Clang can assume a float is finite.
 * Keep every finite bit pattern and replace nonfinite RF with positive zero. */
static inline float rf_front_sample_or_zero(const float *sample) {
    uint32_t bits;
    _Static_assert(sizeof(bits)==sizeof(*sample),"IEEE binary32 required");
    memcpy(&bits,sample,sizeof(bits));
    if ((bits&UINT32_C(0x7f800000))==UINT32_C(0x7f800000)) bits=0;
    float finite;
    memcpy(&finite,&bits,sizeof(finite));
    return finite;
}

typedef struct {
    gui_rf_decoder_t *decoder;
    const float *samples;
    size_t count;
    uint64_t first_sample;
    float *planes;
    size_t plane_stride;
    size_t produced;
    uint64_t first_video_sample;
} rf_planar_front_job;

#if GUI_RF_PACKED_IQ
typedef struct {
    gui_rf_decoder_t *decoder;
    const float *samples;
    size_t count;
    uint64_t first;
    float (*iq)[4];
    size_t produced;
} rf_beta_front_job;

void rf_beta_hifi_front(void *context);
#endif

rf_video_path rf_select_video_path(const gui_rf_decoder_t *d);
bool rf_reserve_front_workspace(rf_front_workspace *workspace, size_t samples);
void rf_front_end_job(void *arg);

void rf_process_composite(gui_rf_decoder_t *d, const float *samples, size_t count,
                          uint64_t first_sample, gui_rf_frame_callback_t callback, void *context);
void rf_process_tape(gui_rf_decoder_t *d, const float *samples, size_t count,
                     uint64_t first_sample, gui_rf_frame_callback_t callback, void *context);

#endif
