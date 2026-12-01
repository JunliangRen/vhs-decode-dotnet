#ifndef GUI_RF_PREVIEW_SESSION_H
#define GUI_RF_PREVIEW_SESSION_H

#include "gui_rf_preview.h"

/* Private bridge between the native session and the RF decoder. */
typedef void (*gui_rf_field_callback_t)(void *context, const uint8_t *rgba, int width,
    int rows, int parity, uint64_t start, int active_x, int active_y,
    int active_width, int active_height);

typedef struct {
    gui_rf_field_callback_t callback;
    void *context;
} gui_rf_field_sink_t;

/* Field delivery runs on the Process caller. Restore the previous binding
 * after each call, including when a callback processes another session. */
gui_rf_field_sink_t gui_rf_decoder_swap_field_sink(gui_rf_field_sink_t sink);

gui_rf_decoder_t *gui_rf_decoder_create_with_cvbs_mode(gui_rf_profile_t profile, int cvbs_mode);
gui_rf_profile_t gui_rf_decoder_get_profile(const gui_rf_decoder_t *decoder);
bool gui_rf_decoder_is_laserdisc(const gui_rf_decoder_t *decoder);
bool gui_rf_decoder_enable_signal_scope(gui_rf_decoder_t *decoder);
const int16_t *gui_rf_decoder_signal_scope(const gui_rf_decoder_t *decoder);
void gui_rf_decoder_set_parallel_renderer(gui_rf_decoder_t *decoder, gui_rf_parallel_fn parallel, void *context);
int gui_rf_decoder_video_lock_flags(const gui_rf_decoder_t *decoder);

#endif
