/* LaserDisc and CVBS RF ingestion for the GPL-3.0 native preview. */
#include "gui_rf_preview_frontend.h"
#include "gui_rf_preview_sample.h"

void rf_process_composite(gui_rf_decoder_t *d, const float *samples, size_t count,
                                 uint64_t first_sample, gui_rf_frame_callback_t callback,
                                 void *context) {
    float luma[256],chroma_i[256],chroma_q[256],sync[256];
    const size_t block_size=GUI_LD_RF_DECIMATION*(sizeof(luma)/sizeof(luma[0]));
    for (size_t offset=0; offset<count; offset+=block_size) {
        size_t block=count-offset;
        if (block>block_size) block=block_size;
        uint64_t first=first_sample+offset;
        if (d->cvbs_mode==1 && d->format==GUI_RF_NTSC) {
            /* Try the other slicer only after measured H without a field for
             * ~100 ms. Keep the selected slicer while it delivers fields. */
            uint64_t now=first/GUI_LD_RF_DECIMATION;
            if (!d->cvbs_sync_retry) d->cvbs_sync_retry=now+RF_VIDEO_RATE/10;
            if (now>=d->cvbs_sync_retry && (d->status.h_locked || d->cvbs.sync_restore)) {
                if (!d->status.fields_decoded || (now>=d->last_level_field &&
                    now-d->last_level_field>=RF_VIDEO_RATE/10)) {
                    d->cvbs.sync_restore=!d->cvbs.sync_restore;
                    d->cvbs.integral=0;
                    d->cvbs.sync.length=0;
                    rf_reacquire_sync(d);
                }
                d->cvbs_sync_retry=now+RF_VIDEO_RATE/10;
            }
        }
        size_t produced=d->cvbs_mode ? cvbs_frontend_process(&d->cvbs,samples+offset,block,first,
            luma,chroma_i,chroma_q,sync) : gui_ld_rf_demod_process(&d->ld_demod,samples+offset,block,first,
            luma,chroma_i,chroma_q,sizeof(luma)/sizeof(luma[0]));
        uint64_t pos=first/GUI_LD_RF_DECIMATION+(first%GUI_LD_RF_DECIMATION!=0u);
        for (size_t n=0; n<produced; ++n,++pos) {
            unsigned at=(unsigned)(pos&RF_RING_MASK);
            float timing=d->cvbs_mode ? sync[n] : luma[n];
            d->sync_y=d->sync_alpha*d->sync_y+(1.0f-d->sync_alpha)*timing;
            d->luma[at]=luma[n];
            d->sync[at]=d->sync_y;
            d->sync_luma[at]=timing;
            /* Composite U*sin + V*cos yields V-iU under e^-i(wt).
             * Rotate into the common renderer's U+iV basis. */
            d->ci[at]=-chroma_q[n];
            d->cq[at]=chroma_i[n];
            rf_process_sync(d,pos,callback,context);
        }
        if (d->cvbs_mode && d->format==GUI_RF_NTSC && produced)
            rf_cvbs_check_vertical(d,pos-1,callback,context);
    }
}
