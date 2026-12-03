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
#include "gui_rf_preview_internal.h"
#include "gui_rf_preview_filters.h"
#include <float.h>
#include <stdio.h>
#include <stdlib.h>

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

static void rf_process_laserdisc(gui_rf_decoder_t *d, const float *samples, size_t count,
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

void gui_rf_decoder_set_lane_runner(gui_rf_decoder_t *d, const gui_rf_lane_runner_t *runner) {
    if (!d) return;
    d->have_lane_runner=runner && runner->start && runner->wait;
    if (d->have_lane_runner) d->lane_runner=*runner;
    else memset(&d->lane_runner,0,sizeof(d->lane_runner));
}

/* Profiles that use the scalar (non-packed, non-ED) front end. Packed-SIMD
 * Beta/SECAM and ED's four-phase schedule keep the fused single loop. */
static bool rf_lane_split_eligible(const gui_rf_decoder_t *d) {
    if (d->profile==GUI_RF_PROFILE_NTSC_ED_BETA) return false;
#if GUI_RF_PACKED_IQ
    if (d->p.beta_rotation || rf_secam_fm(d)) return false;
#endif
    return true;
}

#define RF_LANE_CHUNK 16384u

/* 20M front end for one chunk (lane_samples/lane_count/lane_first) into
 * buffer set lane_set: decimated yi|yq|ci|cq plus lane_produced/first_pos.
 * It owns rf_hp/rf_lp, both oscillators, the chroma DC tracker and the
 * yi/yq/ui/uq filters; the back end never reads them. Y and C stay in one
 * loop so the core still overlaps their independent filter chains. State is
 * local for the chunk so the two threads never write neighbouring fields
 * per sample. Same operations, in the same order, as the scalar non-ED
 * branch of the fused loop. */
static void rf_front_end_job(void *arg) {
    gui_rf_decoder_t *d=arg;
    const float *samples=d->lane_samples;
    const size_t count=d->lane_count;
    const uint64_t first_sample=d->lane_first;
    const bool svhs=d->profile==GUI_RF_PROFILE_PAL_SVHS || d->profile==GUI_RF_PROFILE_NTSC_SVHS;
    const int hp_sections=d->p.rf_highpass_sections, sections=d->p.chroma_sections;
    const uint64_t mask=d->raw_decimation-1u;
    rf_biquad_t hp[6],lp=d->rf_lp,fyi[4],fyq[4],ui[4],uq[4];
    memcpy(hp,d->rf_hp,sizeof hp); memcpy(fyi,d->yi,sizeof fyi); memcpy(fyq,d->yq,sizeof fyq);
    memcpy(ui,d->ui,sizeof ui); memcpy(uq,d->uq,sizeof uq);
    double y_cos=d->y_cos,y_sin=d->y_sin,c_cos=d->c_cos,c_sin=d->c_sin;
    const double y_step_cos=d->y_step_cos,y_step_sin=d->y_step_sin;
    const double c_step_cos=d->c_step_cos,c_step_sin=d->c_step_sin;
    float chroma_dc=d->chroma_dc; bool chroma_dc_valid=d->chroma_dc_valid;
    const float chroma_dc_alpha=d->chroma_dc_alpha;
#if GUI_RF_PACKED_IQ
    /* Load stages 0-1 of the four IQ chains into registers for the chunk. */
    const bool packed=sections>=2;
    __m128 pb0[2],pb1[2],pb2[2],pa1[2],pa2[2],pz1[2],pz2[2];
    if (packed) for (int st=0;st<2;++st) {
        const rf_biquad_t *l[4]={&fyi[st],&fyq[st],&ui[st],&uq[st]};
        pb0[st]=_mm_setr_ps(l[0]->b0,l[1]->b0,l[2]->b0,l[3]->b0);
        pb1[st]=_mm_setr_ps(l[0]->b1,l[1]->b1,l[2]->b1,l[3]->b1);
        pb2[st]=_mm_setr_ps(l[0]->b2,l[1]->b2,l[2]->b2,l[3]->b2);
        pa1[st]=_mm_setr_ps(l[0]->a1,l[1]->a1,l[2]->a1,l[3]->a1);
        pa2[st]=_mm_setr_ps(l[0]->a2,l[1]->a2,l[2]->a2,l[3]->a2);
        pz1[st]=_mm_setr_ps(l[0]->z1,l[1]->z1,l[2]->z1,l[3]->z1);
        pz2[st]=_mm_setr_ps(l[0]->z2,l[1]->z2,l[2]->z2,l[3]->z2);
    }
#endif
#if GUI_RF_PACKED_IQ
    __m128d osc_cos=_mm_set_pd(c_cos,y_cos),osc_sin=_mm_set_pd(c_sin,y_sin);
    const __m128d step_cos=_mm_set_pd(c_step_cos,y_step_cos),step_sin=_mm_set_pd(c_step_sin,y_step_sin);
    const __m128d sign=_mm_set1_pd(-0.0);
#endif
    float *out=d->lane_buf+(size_t)d->lane_set*4u*d->lane_cap;
    float *out_yi=out,*out_yq=out+d->lane_cap,*out_ci=out+2u*d->lane_cap,*out_cq=out+3u*d->lane_cap;
    size_t k=0;
    uint64_t first_pos=0;
    for (size_t n=0; n<count; ++n) {
        uint64_t raw_pos=first_sample+n;
        float raw=isfinite(samples[n]) ? samples[n] : 0.0f;
        float chroma_raw=raw;
        if(svhs) {
            if(!chroma_dc_valid) { chroma_dc=raw; chroma_dc_valid=true; }
            chroma_dc+=chroma_dc_alpha*(raw-chroma_dc);
            chroma_raw-=chroma_dc;
        }
        float band=raw;
        for (int s=0;s<hp_sections;++s) band=rf_filter_sample(&hp[s],band);
        band=rf_filter_sample(&lp,band);
        float yi,yq,ci,cq;
#if GUI_RF_PACKED_IQ
        if (packed) {
            /* Both mixers in one double pair: lane 0 = Y, lane 1 = C. Same
             * per-lane products and rotation as the scalar code; negation is
             * an exact sign flip. Unpack gives yi|yq|ci|cq. */
            __m128d amp=_mm_set_pd((double)chroma_raw,(double)band);
            __m128 mixed=_mm_unpacklo_ps(_mm_cvtpd_ps(_mm_mul_pd(amp,osc_cos)),
                _mm_cvtpd_ps(_mm_xor_pd(_mm_mul_pd(amp,osc_sin),sign)));
            __m128d next_cos=_mm_sub_pd(_mm_mul_pd(osc_cos,step_cos),_mm_mul_pd(osc_sin,step_sin));
            osc_sin=_mm_add_pd(_mm_mul_pd(osc_sin,step_cos),_mm_mul_pd(osc_cos,step_sin));
            osc_cos=next_cos;
            if ((raw_pos&1023u)==0u) {
                double cs[2],sn[2]; _mm_storeu_pd(cs,osc_cos); _mm_storeu_pd(sn,osc_sin);
                double ym=hypot(cs[0],sn[0]), cm=hypot(cs[1],sn[1]);
                if (ym>0.0) { cs[0]/=ym; sn[0]/=ym; }
                if (cm>0.0) { cs[1]/=cm; sn[1]/=cm; }
                osc_cos=_mm_loadu_pd(cs); osc_sin=_mm_loadu_pd(sn);
            }
            /* Stages 0-1 of yi|yq|ci|cq as one 4-lane biquad each: per lane
             * the same y=b0x+z1, z1=(b1x-a1y)+z2, z2=b2x-a2y as the scalar
             * filter. Further chroma-only stages stay scalar. */
            __m128 x=mixed;
            __m128 y=_mm_add_ps(_mm_mul_ps(pb0[0],x),pz1[0]);
            pz1[0]=_mm_add_ps(_mm_sub_ps(_mm_mul_ps(pb1[0],x),_mm_mul_ps(pa1[0],y)),pz2[0]);
            pz2[0]=_mm_sub_ps(_mm_mul_ps(pb2[0],x),_mm_mul_ps(pa2[0],y));
            x=y;
            y=_mm_add_ps(_mm_mul_ps(pb0[1],x),pz1[1]);
            pz1[1]=_mm_add_ps(_mm_sub_ps(_mm_mul_ps(pb1[1],x),_mm_mul_ps(pa1[1],y)),pz2[1]);
            pz2[1]=_mm_sub_ps(_mm_mul_ps(pb2[1],x),_mm_mul_ps(pa2[1],y));
            float lanes[4]; _mm_storeu_ps(lanes,y);
            yi=lanes[0]; yq=lanes[1]; ci=lanes[2]; cq=lanes[3];
            for (int s=2;s<sections;++s) { ci=rf_filter_sample(&ui[s],ci); cq=rf_filter_sample(&uq[s],cq); }
        } else
#endif
        {
            yi=(float)(band*y_cos); yq=(float)(-band*y_sin);
            ci=(float)(chroma_raw*c_cos); cq=(float)(-chroma_raw*c_sin);
            for (int s=0; s<2; ++s) { yi=rf_filter_sample(&fyi[s],yi); yq=rf_filter_sample(&fyq[s],yq); }
            for (int s=0;s<sections;++s) { ci=rf_filter_sample(&ui[s],ci); cq=rf_filter_sample(&uq[s],cq); }
            double yc=y_cos*y_step_cos-y_sin*y_step_sin;
            y_sin=y_sin*y_step_cos+y_cos*y_step_sin; y_cos=yc;
            double cc=c_cos*c_step_cos-c_sin*c_step_sin;
            c_sin=c_sin*c_step_cos+c_cos*c_step_sin; c_cos=cc;
            if ((raw_pos&1023u)==0u) {
                double ym=hypot(y_cos,y_sin), cm=hypot(c_cos,c_sin);
                if (ym>0.0) { y_cos/=ym; y_sin/=ym; }
                if (cm>0.0) { c_cos/=cm; c_sin/=cm; }
            }
        }
        if ((raw_pos&mask)!=0u) continue;
        if (!k) first_pos=raw_pos/d->raw_decimation;
        out_yi[k]=yi; out_yq[k]=yq; out_ci[k]=ci; out_cq[k]=cq; ++k;
    }
#if GUI_RF_PACKED_IQ
    if (packed) {
        double cs[2],sn[2]; _mm_storeu_pd(cs,osc_cos); _mm_storeu_pd(sn,osc_sin);
        y_cos=cs[0]; c_cos=cs[1]; y_sin=sn[0]; c_sin=sn[1];
    }
    if (packed) for (int st=0;st<2;++st) {
        rf_biquad_t *l[4]={&fyi[st],&fyq[st],&ui[st],&uq[st]};
        float z1[4],z2[4]; _mm_storeu_ps(z1,pz1[st]); _mm_storeu_ps(z2,pz2[st]);
        for (int lane=0;lane<4;++lane) { l[lane]->z1=z1[lane]; l[lane]->z2=z2[lane]; }
    }
#endif
    memcpy(d->rf_hp,hp,sizeof hp); d->rf_lp=lp;
    memcpy(d->yi,fyi,sizeof fyi); memcpy(d->yq,fyq,sizeof fyq);
    memcpy(d->ui,ui,sizeof ui); memcpy(d->uq,uq,sizeof uq);
    d->y_cos=y_cos; d->y_sin=y_sin; d->c_cos=c_cos; d->c_sin=c_sin;
    d->chroma_dc=chroma_dc; d->chroma_dc_valid=chroma_dc_valid;
    d->lane_produced[d->lane_set]=k; d->lane_first_pos[d->lane_set]=first_pos;
}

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

/* Two alternating blocks, with four components per decimated sample. */
static bool rf_reserve_lane_buffer(gui_rf_decoder_t *d,size_t samples) {
    if (samples<=d->lane_cap) return true;
    float *buffer=realloc(d->lane_buf,2u*4u*samples*sizeof(float));
    if (!buffer) return false;
    d->lane_buf=buffer;
    d->lane_cap=samples;
    return true;
}

#if GUI_RF_PACKED_IQ
/* Keep the rounding order used by the original fused RF loop, including
 * when GCC vectorizes adjacent delay states under -ffast-math. */
static inline float rf_beta_filter(rf_biquad_t *f, float x) {
    float y = f->b0*x + f->z1;
    float z = f->b1*x + f->z2;
#if __has_builtin(__builtin_assoc_barrier)
    z = __builtin_assoc_barrier(z);
#else
    /* Older GCC and Clang can keep the rounded intermediate in an XMM register. */
    __asm__("" : "+x"(z));
#endif
    f->z1 = z - f->a1*y;
    f->z2 = f->b2*x - f->a2*y;
    return y;
}
static inline __m128 rf_beta_filter4(rf_biquad4_t *f, __m128 x) {
    __m128 y = _mm_mul_ps(_mm_loadu_ps(f->b0), x) + _mm_loadu_ps(f->z1);
    __m128 z = _mm_loadu_ps(f->b1)*x + _mm_loadu_ps(f->z2);
#if __has_builtin(__builtin_assoc_barrier)
    z = __builtin_assoc_barrier(z);
#else
    __asm__("" : "+x"(z));
#endif
    _mm_storeu_ps(f->z1, z - _mm_loadu_ps(f->a1)*y);
    _mm_storeu_ps(f->z2, _mm_loadu_ps(f->b2)*x - _mm_loadu_ps(f->a2)*y);
    return y;
}

/* The HiFi profile uses six RF high-pass sections and four packed IQ
 * sections. Keep the RF front end independent of field rendering so the
 * filter states stay hot while processing successive RF samples. */
typedef struct {
    gui_rf_decoder_t *decoder;
    const float *samples;
    size_t count;
    uint64_t first;
    float (*iq)[4];
    size_t produced;
} rf_beta_front_job;

static void rf_beta_hifi_front(void *context) {
    rf_beta_front_job *job=context;
    gui_rf_decoder_t *d=job->decoder;
    size_t used=0;
    rf_biquad_t hp[6], lp=d->rf_lp;
    rf_biquad4_t filters[4];
    memcpy(hp,d->rf_hp,sizeof(hp));
    memcpy(filters,d->beta_iq,sizeof(filters));
    const float *samples=job->samples;
    float (*iq)[4]=job->iq;
    size_t count=job->count;
    uint64_t first=job->first;
    __m128d cosine = _mm_set_pd(d->c_cos, d->y_cos), sine = _mm_set_pd(d->c_sin, d->y_sin);
    const __m128d step_c = _mm_set_pd(d->c_step_cos, d->y_step_cos);
    const __m128d step_s = _mm_set_pd(d->c_step_sin, d->y_step_sin);
    for (size_t i = 0; i < count; ++i) {
        uint64_t pos = first + i;
        float raw = samples[i];
        float band = raw;
        for (int stage = 0; stage < 6; ++stage)
            band = rf_beta_filter(&hp[stage], band);
        band = rf_beta_filter(&lp, band);
        __m128d amp = _mm_set_pd(raw, band);
        __m128 mixed = _mm_unpacklo_ps(_mm_cvtpd_ps(_mm_mul_pd(amp, cosine)),
            _mm_cvtpd_ps(_mm_sub_pd(_mm_setzero_pd(), _mm_mul_pd(amp, sine))));
        __m128 y = rf_beta_filter4(&filters[1], rf_beta_filter4(&filters[0], mixed));
        __m128 c = rf_beta_filter4(&filters[3], rf_beta_filter4(&filters[2], y));
        if ((pos & 3u) == 0)
            _mm_storeu_ps(iq[used++], _mm_movelh_ps(y, _mm_movehl_ps(c, c)));

        __m128d next = _mm_sub_pd(_mm_mul_pd(cosine, step_c), _mm_mul_pd(sine, step_s));
        sine = _mm_add_pd(_mm_mul_pd(sine, step_c), _mm_mul_pd(cosine, step_s));
        cosine = next;
        if ((pos & 1023u) == 0) {
            double cs[2], sn[2];
            _mm_storeu_pd(cs, cosine);
            _mm_storeu_pd(sn, sine);
            __m128d norm = _mm_set_pd(hypot(cs[1], sn[1]), hypot(cs[0], sn[0]));
            cosine = _mm_div_pd(cosine, norm);
            sine = _mm_div_pd(sine, norm);
        }
    }
    double cs[2], sn[2];
    _mm_storeu_pd(cs, cosine);
    _mm_storeu_pd(sn, sine);
    d->y_cos = cs[0]; d->c_cos = cs[1]; d->y_sin = sn[0]; d->c_sin = sn[1];
    memcpy(d->rf_hp,hp,sizeof(hp));
    memcpy(d->beta_iq,filters,sizeof(filters));
    d->rf_lp=lp;
    job->produced=used;
}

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
    bool fast_phase=(_mm_getcsr() & _MM_ROUND_MASK)==_MM_ROUND_NEAREST;
    /* Each front end carries IIR and oscillator state into the next chunk.
     * Only overlap it with the ordered backend of the preceding chunk. */
    if (d->have_lane_runner && count>=2*chunk && rf_reserve_lane_buffer(d,chunk/4)) {
        float (*iq)[chunk/4][4]=(float (*)[chunk/4][4])d->lane_buf;
        rf_beta_front_job jobs[2]={{d,samples,chunk,first,iq[0],0}};
        rf_beta_hifi_front(&jobs[0]);
        int previous=0;
        for (size_t at=chunk;at<count;at+=chunk) {
            int next=1-previous;
            size_t n=count-at<chunk ? count-at : chunk;
            jobs[next]=(rf_beta_front_job){d,samples+at,n,first+at,iq[next],0};
            d->lane_runner.start(d->lane_runner.context,rf_beta_hifi_front,&jobs[next]);
            rf_beta_hifi_backend(&jobs[previous],fast_phase,callback,context);
            d->lane_runner.wait(d->lane_runner.context);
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

void gui_rf_decoder_process(gui_rf_decoder_t *d, const float *samples, size_t count,
                            uint64_t first_sample, gui_rf_frame_callback_t callback,
                            void *context) {
    if (!d || !count || !samples) return;
    if (d->have_raw && first_sample!=d->next_raw) {
        gui_rf_decoder_reset_profile(d,d->profile);
        snprintf(d->status.reason,sizeof(d->status.reason),"RF gap; reacquiring sync");
    }
    d->have_raw=true; d->next_raw=first_sample+count;
    if (rf_laserdisc(d)) {
        rf_process_laserdisc(d,samples,count,first_sample,callback,context);
        return;
    }
#if GUI_RF_PACKED_IQ
    if (d->profile == GUI_RF_PROFILE_NTSC_BETAMAX_HIFI) {
        rf_beta_hifi_block(d, samples, count, first_sample, callback, context);
        return;
    }
#endif
    const bool ed=d->profile==GUI_RF_PROFILE_NTSC_ED_BETA;
    const bool svhs=d->profile==GUI_RF_PROFILE_PAL_SVHS || d->profile==GUI_RF_PROFILE_NTSC_SVHS;
    /* Two-stage pipeline: the runner computes the 20M front end of chunk i+1
     * while this thread runs the 5M back end (sync, fields, callbacks) of
     * chunk i. The whole block still completes before returning. With SSE2
     * the staged front end is faster even on one thread, so without a runner
     * (or for a short block) the same stages run inline and x86 output never
     * depends on thread availability or block size. Scalar builds (ARM) only
     * stage while a runner is attached; inline they keep the fused loop. */
    if (rf_lane_split_eligible(d) && (GUI_RF_PACKED_IQ || d->have_lane_runner)) {
        size_t need=RF_LANE_CHUNK/d->raw_decimation+1u;
        if (rf_reserve_lane_buffer(d,need)) {
            const bool threaded=d->have_lane_runner && count>=2u*RF_LANE_CHUNK;
            const size_t chunks=(count+RF_LANE_CHUNK-1u)/RF_LANE_CHUNK;
            for (size_t i=0;i<=chunks;++i) {
                if (i<chunks) {
                    size_t at=i*RF_LANE_CHUNK;
                    d->lane_samples=samples+at;
                    d->lane_count=count-at<RF_LANE_CHUNK ? count-at : RF_LANE_CHUNK;
                    d->lane_first=first_sample+at;
                    d->lane_set=(unsigned)(i&1u);
                    if (threaded) d->lane_runner.start(d->lane_runner.context,rf_front_end_job,d);
                    else rf_front_end_job(d);
                }
                if (i) {
                    const unsigned set=(unsigned)((i-1u)&1u);
                    const float *in=d->lane_buf+(size_t)set*4u*d->lane_cap;
                    const size_t produced=d->lane_produced[set];
                    const uint64_t first_pos=d->lane_first_pos[set];
                    for (size_t k=0;k<produced;++k)
                        rf_backend_sample(d,first_pos+k,in[k],in[d->lane_cap+k],in[2u*d->lane_cap+k],
                                          in[3u*d->lane_cap+k],false,svhs,false,callback,context);
                }
                if (i<chunks && threaded) d->lane_runner.wait(d->lane_runner.context);
            }
            if (!rf_preview_beta(d)) rf_acquire_beta_levels(d);
            return;
        }
    }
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
