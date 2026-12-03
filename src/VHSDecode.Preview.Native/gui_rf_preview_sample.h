#ifndef GUI_RF_PREVIEW_SAMPLE_H
#define GUI_RF_PREVIEW_SAMPLE_H

#include "gui_rf_preview_internal.h"

/* Consume the current 5 MHz sync observation on the ordered caller. */
static inline void rf_process_sync(gui_rf_decoder_t *d, uint64_t pos,
                                   gui_rf_frame_callback_t callback, void *context) {
    if (!d->have_low) {
        d->low_first=pos; d->have_low=true;
        d->level_search_after=pos+RF_LEVEL_GRACE;
    }
    d->low_last=pos;
    if (pos-d->low_first>=RF_RING_SIZE) d->low_first=pos-RF_RING_SIZE+1u;
    if (pos-d->low_first<128u) { d->pulses.previous_sync=d->sync_y; return; }
    double threshold=(d->sync_est+d->blank_est)*.5;
    bool low=d->sync_y<threshold;
    if (low && !d->pulses.in_pulse) {
        double delta=d->sync_y-d->pulses.previous_sync;
        double f=fabs(delta)>1e-9 ? (threshold-d->pulses.previous_sync)/delta : 1.0;
        d->pulses.pulse_start=(double)pos-1.0+rf_clamp(f,0,1);
        d->pulses.in_pulse=true;
    } else if (!low && d->pulses.in_pulse) {
        double delta=d->sync_y-d->pulses.previous_sync;
        double f=fabs(delta)>1e-9 ? (threshold-d->pulses.previous_sync)/delta : 1.0;
        rf_commit_pulse(d,d->pulses.pulse_start,(double)pos-1.0+rf_clamp(f,0,1),callback,context);
        d->pulses.in_pulse=false;
    }
    if (d->pulses.last_h>0.0 && (double)pos-d->pulses.last_h>d->period*40.0)
        rf_reacquire_sync(d);
    d->pulses.previous_sync=d->sync_y;
}

#endif
