/* Tape RF scheduling, ordered FM, and ring delivery for the GPL-3.0 native preview. */
#include "gui_rf_preview_frontend.h"
#include "gui_rf_preview_sample.h"
#include "gui_rf_preview_filters.h"
#include <float.h>

/* Per-sample envelope magnitude. glibc >= 2.35 hypotf is a correctly
 * rounded library call that is measurably slow at 5 MSPS; widening to double
 * and rounding once gives the same result for the finite values used here
 * (the front end zeroes non-finite input) without the call. */
static inline float rf_hypotf(float x, float y) {
    double dx=x, dy=y;
    return (float)sqrt(dx*dx+dy*dy);
}

/* Everything after the 20M front end, at the 5M video clock. Shared by the
 * single-thread loop and the split-lane path so both run identical math. */
static inline bool rf_preview_beta(const gui_rf_decoder_t *d) {
    return d->profile == GUI_RF_PROFILE_NTSC_BETAMAX || d->profile == GUI_RF_PROFILE_NTSC_BETAMAX_HIFI;
}

/* MinGW atan2f uses x87 FPATAN. Reduce a finite phase to the nearest
 * tabulated atan(k/16), then round the small residual in double. If the
 * error interval straddles a float boundary, keep the original atan2f. */
static inline float rf_beta_phase(float y, float x) {
    static const double anchor[17] = {
        0x0.0p+0, 0x1.ff55bb72cfdeap-5, 0x1.fd5ba9aac2f6ep-4, 0x1.7b97b4bce5b02p-3,
        0x1.f5b75f92c80ddp-3, 0x1.362773707ebccp-2, 0x1.6f61941e4def0p-2, 0x1.a64eec3cc23fdp-2,
        0x1.dac670561bb4fp-2, 0x1.0657e94db30d0p-1, 0x1.1e00babdefeb4p-1, 0x1.345f01cce37bbp-1,
        0x1.4978fa3269ee1p-1, 0x1.5d58987169b18p-1, 0x1.700a7c5784634p-1, 0x1.819d0b7158a4dp-1,
        0x1.921fb54442d18p-1
    };
    // Inspect the exponent bits even in fast-math/flush-to-zero builds.
    // Keep the library's handling of signed zeros, subnormals and nonfinite inputs.
    uint32_t xb, yb;
    memcpy(&xb, &x, sizeof(xb));
    memcpy(&yb, &y, sizeof(yb));
    unsigned xe = (xb >> 23) & 255u, ye = (yb >> 23) & 255u;
    if (xe == 0 || xe == 255 || ye == 0 || ye == 255) return atan2f(y, x);
    double ay = fabs((double)y), ax = fabs((double)x);
    bool swap = ay > ax;
    double ratio = swap ? ax / ay : ay / ax;
    int k = (int)(ratio * 16.0 + 0.5);
    double a = k * (1.0/16.0);
    double t = (ratio-a) / (1.0+ratio*a), z = t*t;
    double residual = t + (t*z)*(-1.0/3.0 + z*(1.0/5.0 + z*(-1.0/7.0 + z/9.0)));
    double angle = anchor[k] + residual;
    if (swap) angle = RF_PI*0.5 - angle;
    if (x < 0) angle = RF_PI - angle;
    // |t| <= 1/32. The first omitted term is at most |t|^11/11.
    // This margin also covers argument reduction and quadrant rounding.
    if (angle <= FLT_MIN) return atan2f(y, x);
    double margin = angle * 8e-15;
    float lo = (float)(angle-margin), hi = (float)(angle+margin);
    if (lo != hi) return atan2f(y, x);
    return y < 0 ? -lo : lo;
}

static inline void rf_backend_sample(gui_rf_decoder_t *d,uint64_t pos,float yi,float yq,
                                     float ci,float cq,bool ed,bool svhs,bool beta_fast_phase,
                                     gui_rf_frame_callback_t callback,void *context) {
    double cross=(double)d->prev_i*yq-(double)d->prev_q*yi;
    double dot=(double)d->prev_i*yi+(double)d->prev_q*yq;
    /* ED and S-VHS use a full-quadrant bounded approximation; MESECAM keeps
     * its small-angle path. Beta HiFi uses a guarded float phase. */
    double yphase=d->profile==GUI_RF_PROFILE_MESECAM_VHS
        ? rf_mesecam_phase(cross,dot) : (ed || svhs) ? gui_rf_preview_phase(cross,dot)
            : beta_fast_phase ? rf_beta_phase((float)cross,(float)dot) : atan2f((float)cross,(float)dot);
    double frequency=d->fm_center+yphase*(RF_VIDEO_RATE/(2.0*RF_PI));
    d->prev_i=yi; d->prev_q=yq;
    if (!isfinite(frequency)) frequency=d->p.blank_hz;
    float x=(float)(frequency-d->fm_center);
    float y=d->deemph_b0*x+d->deemph_b1*d->deemph_x-d->deemph_a1*d->deemph_y;
    d->deemph_x=x; d->deemph_y=y;
    float luma=d->use_shelf_deemph ? rf_filter_sample(&d->luma_deemph,x) : y;
    y+=(float)d->fm_center;
    /* Beta record emphasis requires its matched inverse shelf for timing too.
     * The VHS legacy plane fragments real Beta EQ/broad pulses, losing
     * fields despite a valid display luma signal. Preserve VHS timing. */
    float sync_input=d->p.beta_rotation ? luma+(float)d->fm_center : y;
    d->sync_y=d->sync_alpha*d->sync_y+(1.0f-d->sync_alpha)*sync_input;
    unsigned at=(unsigned)(pos&RF_RING_MASK);
    d->luma[at]=luma+(float)d->fm_center; d->sync[at]=d->sync_y;
    d->sync_luma[at]=sync_input;
    if(d->profile==GUI_RF_PROFILE_MESECAM_VHS) {
        d->mesecam_i[at]=ci;d->mesecam_q[at]=cq;
        /* Field preparation fills only the buffered, bounded interval.
         * Any unavailable margin remains explicitly without carrier. */
        d->secam_fm[at]=(float)d->p.carrier_hz;
        d->ci[at]=(float)d->p.carrier_hz;d->cq[at]=0.0f;
    } else if(rf_secam_fm(d)) {
        double ccross=(double)d->secam_prev_i*cq-(double)d->secam_prev_q*ci;
        double cdot=(double)d->secam_prev_i*ci+(double)d->secam_prev_q*cq;
        /* Most deviations are small around the mixed-down centre.
         * atan(r) through r^7 has error <= 4.3e-7 rad for |r|<=.25
         * (under .35Hz at 5MSPS). Keep atan2 for fades/clicks/quadrants. */
        double phase;
        if(cdot>0.0 && fabs(ccross)<=.25*cdot) {
            double r=ccross/cdot,r2=r*r;
            phase=r*(1.0+r2*(-1.0/3.0+r2*(1.0/5.0-r2/7.0)));
        } else phase=atan2f((float)ccross,(float)cdot);
        double cf=d->p.carrier_hz+phase*(RF_VIDEO_RATE/(2.0*RF_PI));
        d->secam_prev_i=ci;d->secam_prev_q=cq;
        /* Clamp in the recorded carrier domain before LF recovery.
         * MESECAM inverts the studio rails, native divides by four. */
        double low=rf_native_secam(d) ? 975000.0 : 304321.875;
        double high=rf_native_secam(d) ? 1189062.5 : 1160571.875;
        /* Unclipped frequency makes a quiet reference independent of
         * the limiter, LF network, post-filter and active content. */
        if(!rf_native_secam(d)) d->secam_fm[at]=(float)cf;
        float cx=(float)(rf_clamp(cf,low,high)-d->p.carrier_hz);
        float cy=d->secam_b0*cx+d->secam_b1*d->secam_deemph_x
            -d->secam_a1*d->secam_deemph_y;
        d->secam_deemph_x=cx;d->secam_deemph_y=cy;
        for(int stage=0;stage<2;++stage) cy=rf_filter_sample(&d->secam_video_lp[stage],cy);
        d->ci[at]=cy+(float)d->p.carrier_hz;
        d->cq[at]=rf_hypotf(ci,cq);
    } else {d->ci[at]=ci;d->cq[at]=cq;}
    d->envelope[at]=(ed || d->profile==GUI_RF_PROFILE_MESECAM_VHS)
        ? rf_mesecam_magnitude(yi,yq) : rf_hypotf(yi,yq);
    rf_process_sync(d,pos,callback,context);
    if ((pos & 63u)==63u && d->profile==GUI_RF_PROFILE_PAL_VHS)
        rf_pal_check_vertical(d,pos,callback,context);
    // The host may split RF anywhere. Schedule Beta level acquisition on the
    // 5 MSPS sample clock so it does not depend on capture callback sizes.
    if ((pos & 8191u) == 8191u && rf_preview_beta(d))
        rf_acquire_beta_levels(d);
}

#if GUI_RF_PACKED_IQ
static void rf_beta_hifi_backend(const rf_beta_front_job *job, bool fast_phase,
                                 gui_rf_frame_callback_t callback, void *context) {
    uint64_t base=(job->first+3u)/4u;
    for (size_t i=0;i<job->produced;i++) {
        const float *iq=job->iq[i];
        rf_backend_sample(job->decoder,base+i,iq[0],iq[1],iq[2],iq[3],false,false,
                          fast_phase,callback,context);
    }
}

static void rf_beta_hifi_block(gui_rf_decoder_t *d, const float *samples, size_t count,
                               uint64_t first, gui_rf_frame_callback_t callback, void *context) {
    enum { chunk=8192, serial_chunk=256 };
    rf_front_workspace *workspace=&d->front;
    bool fast_phase=(_mm_getcsr() & _MM_ROUND_MASK)==_MM_ROUND_NEAREST;
    /* Each front end carries IIR and oscillator state into the next chunk.
     * Only overlap it with the ordered backend of the preceding chunk. */
    if (workspace->have_runner && count>=2*chunk && rf_reserve_front_workspace(workspace,chunk/4)) {
        float (*iq)[chunk/4][4]=(float (*)[chunk/4][4])workspace->buffer;
        rf_beta_front_job jobs[2]={{d,samples,chunk,first,iq[0],0}};
        rf_beta_hifi_front(&jobs[0]);
        int previous=0;
        for (size_t at=chunk;at<count;at+=chunk) {
            int next=1-previous;
            size_t n=count-at<chunk ? count-at : chunk;
            jobs[next]=(rf_beta_front_job){d,samples+at,n,first+at,iq[next],0};
            workspace->runner.start(workspace->runner.context,rf_beta_hifi_front,&jobs[next]);
            rf_beta_hifi_backend(&jobs[previous],fast_phase,callback,context);
            workspace->runner.wait(workspace->runner.context);
            previous=next;
        }
        rf_beta_hifi_backend(&jobs[previous],fast_phase,callback,context);
        return;
    }
    float iq[serial_chunk/4][4];
    for (size_t at=0;at<count;at+=serial_chunk) {
        size_t n=count-at<serial_chunk ? count-at : serial_chunk;
        rf_beta_front_job job={d,samples+at,n,first+at,iq,0};
        rf_beta_hifi_front(&job);
        rf_beta_hifi_backend(&job,fast_phase,callback,context);
    }
}
#endif


/* The current buffer stays with the producer until join. Only the previous
 * buffer is read by the ordered FM consumer while another job is running. */
static bool rf_process_staged_tape(gui_rf_decoder_t *d, const float *samples, size_t count,
                                   uint64_t first_sample, bool svhs,
                                   gui_rf_frame_callback_t callback, void *context) {
    rf_front_workspace *workspace=&d->front;
    size_t need=RF_TAPE_FRONT_CHUNK/d->raw_decimation+1u;
    if (!rf_reserve_front_workspace(workspace,need)) return false;

    size_t stride=workspace->capacity;
    const bool threaded=workspace->have_runner && count>=2u*RF_TAPE_FRONT_CHUNK;
    const size_t chunks=(count+RF_TAPE_FRONT_CHUNK-1u)/RF_TAPE_FRONT_CHUNK;
    rf_planar_front_job jobs[2];
    for (size_t i=0;i<=chunks;++i) {
        if (i<chunks) {
            size_t at=i*RF_TAPE_FRONT_CHUNK;
            rf_planar_front_job *job=&jobs[i&1u];
            *job=(rf_planar_front_job){
                .decoder=d, .samples=samples+at,
                .count=count-at<RF_TAPE_FRONT_CHUNK ? count-at : RF_TAPE_FRONT_CHUNK,
                .first_sample=first_sample+at,
                .planes=workspace->buffer+(i&1u)*4u*stride, .plane_stride=stride
            };
            if (threaded) workspace->runner.start(workspace->runner.context,rf_front_end_job,job);
            else rf_front_end_job(job);
        }
        if (i) {
            const rf_planar_front_job *previous=&jobs[(i-1u)&1u];
            const float *in=previous->planes;
            const size_t produced=previous->produced;
            uint64_t pos=previous->first_video_sample;
            for (size_t k=0;k<produced;++k,++in,++pos) {
                /* Keep one advancing cursor across FM calls. Separate invariant
                 * plane pointers increase register pressure in this hot loop. */
                size_t plane_stride=workspace->capacity;
                rf_backend_sample(d,pos,in[0],in[plane_stride],in[2u*plane_stride],
                                  in[3u*plane_stride],false,svhs,false,callback,context);
            }
        }
        if (i<chunks && threaded) workspace->runner.wait(workspace->runner.context);
    }
    if (!rf_preview_beta(d)) rf_acquire_beta_levels(d);
    return true;
}

void rf_process_tape(gui_rf_decoder_t *d, const float *samples, size_t count,
                     uint64_t first_sample, gui_rf_frame_callback_t callback, void *context) {
#if GUI_RF_PACKED_IQ
    if (d->video_path==RF_VIDEO_PACKED_BETA) {
        rf_beta_hifi_block(d,samples,count,first_sample,callback,context);
        return;
    }
#endif
    const bool ed=d->profile==GUI_RF_PROFILE_NTSC_ED_BETA;
    const bool svhs=d->profile==GUI_RF_PROFILE_PAL_SVHS || d->profile==GUI_RF_PROFILE_NTSC_SVHS;
    /* SSE2 also stages short/serial input. Without SSE2 and an attached
     * worker the original fused loop has lower overhead. */
    if (d->video_path==RF_VIDEO_STAGED_TAPE && (GUI_RF_PACKED_IQ || d->front.have_runner)
        && rf_process_staged_tape(d,samples,count,first_sample,svhs,callback,context)) return;

    /* 20M -> 5M uses an absolute four-phase schedule.
     * Derive it once per call so arbitrary block splits retain the same
     * absolute phase without a 64-bit division on every input sample. */
    unsigned ed_phase=ed ? (unsigned)(first_sample%4u) : 0;
    uint64_t ed_position=ed ? first_sample/4u+(ed_phase!=0u) : 0;
#if GUI_RF_PACKED_IQ
    /* ED's two independent oscillators share SSE2 lanes. Keep their state
     * local across the block; the field renderer never changes RF state. */
    __m128d ed_cos=_mm_set_pd(d->c_cos,d->y_cos),ed_sin=_mm_set_pd(d->c_sin,d->y_sin);
    const __m128d ed_step_cos=_mm_set_pd(d->c_step_cos,d->y_step_cos);
    const __m128d ed_step_sin=_mm_set_pd(d->c_step_sin,d->y_step_sin);
#endif
    for (size_t n=0; n<count; ++n) {
        uint64_t raw_pos=first_sample+n;
        bool picture_tick=ed && ed_phase==0u;
        if(ed && ++ed_phase==4u) ed_phase=0;
        float raw=isfinite(samples[n]) ? samples[n] : 0.0f;
        float chroma_raw=raw;
        if(svhs) {
            /* ADC centering leaves a capture-dependent DC offset. Mixing it
             * directly moves it to color-under, where the preview LP only
             * attenuates it by about 16 dB. Burst AGC then amplifies that false
             * color carrier. A 20 kHz DC tracker rejects it before C mixing;
             * Y, audio and the recorded RF remain on their original paths. */
            if(!d->chroma_dc_valid) {
                d->chroma_dc=raw;
                d->chroma_dc_valid=true;
            }
            d->chroma_dc+=d->chroma_dc_alpha*(raw-d->chroma_dc);
            chroma_raw-=d->chroma_dc;
        }
        float band=raw;
        for (int s=0;s<d->p.rf_highpass_sections;++s) band=rf_filter_sample(&d->rf_hp[s],band);
        band=rf_filter_sample(&d->rf_lp,band);
        float yi=0,yq=0,ci=0,cq=0;
#if GUI_RF_PACKED_IQ
        __m128 mixed;
        if(ed) {
            __m128d amplitude=_mm_set_pd(raw,band);
            mixed=_mm_unpacklo_ps(_mm_cvtpd_ps(_mm_mul_pd(amplitude,ed_cos)),
                _mm_cvtpd_ps(_mm_sub_pd(_mm_setzero_pd(),_mm_mul_pd(amplitude,ed_sin))));
        } else
#endif
        {
            yi=(float)(band*d->y_cos); yq=(float)(-band*d->y_sin);
            ci=(float)(chroma_raw*d->c_cos); cq=(float)(-chroma_raw*d->c_sin);
        }
#if GUI_RF_PACKED_IQ
        if(d->p.beta_rotation || rf_secam_fm(d)) {
            __m128 iq=ed ? mixed : _mm_setr_ps(yi,yq,ci,cq);
            iq=rf_filter4_sample(&d->beta_iq[0],iq);
            iq=rf_filter4_sample(&d->beta_iq[1],iq);
            {
                __m128 luma_iq=iq;
                for(int s=2;s<d->p.chroma_sections;++s)
                    if(!ed || picture_tick) iq=rf_filter4_sample(&d->beta_iq[s],iq);
                // Ordinary Beta preserves Y through its additional C-only stages.
                if(!ed) iq=_mm_movelh_ps(luma_iq,_mm_movehl_ps(iq,iq));
            }
            if(!ed || picture_tick) {
                float filtered[4];_mm_storeu_ps(filtered,iq);
                yi=filtered[0];yq=filtered[1];ci=filtered[2];cq=filtered[3];
            }
        } else
#endif
        {
            for (int s=0; s<2; ++s) {
                yi=rf_filter_sample(&d->yi[s],yi); yq=rf_filter_sample(&d->yq[s],yq);
            }
            for (int s=0;s<d->p.chroma_sections;++s) {
                if(!ed || s<2 || picture_tick) {
                    ci=rf_filter_sample(&d->ui[s],ci); cq=rf_filter_sample(&d->uq[s],cq);
                }
            }
            if(ed) for(int s=2;s<4;++s) if(picture_tick) {
                yi=rf_filter_sample(&d->yi[s],yi); yq=rf_filter_sample(&d->yq[s],yq);
            }
        }
#if GUI_RF_PACKED_IQ
        if(ed) {
            __m128d next_cos=_mm_sub_pd(_mm_mul_pd(ed_cos,ed_step_cos),_mm_mul_pd(ed_sin,ed_step_sin));
            ed_sin=_mm_add_pd(_mm_mul_pd(ed_sin,ed_step_cos),_mm_mul_pd(ed_cos,ed_step_sin));
            ed_cos=next_cos;
            if(!(raw_pos&1023u)) {
                __m128d magnitude=_mm_sqrt_pd(_mm_add_pd(_mm_mul_pd(ed_cos,ed_cos),_mm_mul_pd(ed_sin,ed_sin)));
                ed_cos=_mm_div_pd(ed_cos,magnitude);ed_sin=_mm_div_pd(ed_sin,magnitude);
            }
        } else
#endif
        {
            double yc=d->y_cos*d->y_step_cos-d->y_sin*d->y_step_sin;
            d->y_sin=d->y_sin*d->y_step_cos+d->y_cos*d->y_step_sin; d->y_cos=yc;
            double cc=d->c_cos*d->c_step_cos-d->c_sin*d->c_step_sin;
            d->c_sin=d->c_sin*d->c_step_cos+d->c_cos*d->c_step_sin; d->c_cos=cc;
            if ((raw_pos&1023u)==0u) {
                double ym=hypot(d->y_cos,d->y_sin), cm=hypot(d->c_cos,d->c_sin);
                if (ym>0.0) { d->y_cos/=ym; d->y_sin/=ym; }
                if (cm>0.0) { d->c_cos/=cm; d->c_sin/=cm; }
            }
        }
        uint64_t pos;
        if(ed) {
            if(!picture_tick) continue;
            pos=ed_position++;
        } else {
            if ((raw_pos&(d->raw_decimation-1u))!=0u) continue;
            pos=raw_pos/d->raw_decimation;
        }
        rf_backend_sample(d,pos,yi,yq,ci,cq,ed,svhs,false,callback,context);
    }
#if GUI_RF_PACKED_IQ
    if(ed) {
        double cs[2],sn[2];_mm_storeu_pd(cs,ed_cos);_mm_storeu_pd(sn,ed_sin);
        d->y_cos=cs[0];d->c_cos=cs[1];d->y_sin=sn[0];d->c_sin=sn[1];
    }
#endif
    if (!rf_preview_beta(d)) rf_acquire_beta_levels(d);
}
