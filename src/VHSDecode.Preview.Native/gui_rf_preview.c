/*
 * CPU VHS SP / NTSC Betamax / SuperBeta RF monitor. GPL-3.0, as the containing MISRC GUI project.
 *
 * Algorithm references: machcnz/vhs-decode-dotnet, current fast preview:
 * Formats/format-params.snapshot.json, Dsp/SyncAnalysis.cs,
 * Dsp/VBlankSyncResolver.cs, Decode/VhsChromaDecoder.cs and
 * Preview/PreviewFieldRenderer.cs. Their upstream is oyvindln/vhs-decode.
 * Vendored from MISRC-GUI 3aba80729661176e05f1dee9aaa8eefc871e86e3.
 * Local changes add a field callback, recover missing NTSC field boundaries,
 * and expose the decoder to the .NET preview library.
 * This is a streaming, reduced-bandwidth implementation, not an Exact decoder
 * port. Color-under is demodulated directly into complex baseband; per-line
 * time-base/carrier correction and measured burst replace materializing a
 * second 4fSC carrier. Expensive comb/repair/export processing is omitted.
 */
#include "gui_rf_preview_frontend.h"
#include <stdio.h>

rf_video_path rf_select_video_path(const gui_rf_decoder_t *d) {
    if (rf_laserdisc(d)) return RF_VIDEO_COMPOSITE;
    if (d->profile==GUI_RF_PROFILE_NTSC_ED_BETA) return RF_VIDEO_FUSED_TAPE;
#if GUI_RF_PACKED_IQ
    if (d->profile==GUI_RF_PROFILE_NTSC_BETAMAX_HIFI) return RF_VIDEO_PACKED_BETA;
    if (d->p.beta_rotation || rf_secam_fm(d)) return RF_VIDEO_FUSED_TAPE;
#endif
    return RF_VIDEO_STAGED_TAPE;
}

void gui_rf_decoder_process(gui_rf_decoder_t *d, const float *samples, size_t count,
                            uint64_t first_sample, gui_rf_frame_callback_t callback,
                            void *context) {
    if (!d || !count || !samples) return;
    if (d->have_raw && first_sample!=d->next_raw) {
        gui_rf_decoder_reset_profile(d,d->profile);
        snprintf(d->status.reason,sizeof(d->status.reason),"RF gap; reacquiring sync");
    }
    d->have_raw=true; d->next_raw=first_sample+count;
    if (d->video_path==RF_VIDEO_COMPOSITE)
        rf_process_composite(d,samples,count,first_sample,callback,context);
    else
        rf_process_tape(d,samples,count,first_sample,callback,context);
}
