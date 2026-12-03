/* Stateful RF filters and I/Q producers for the GPL-3.0 native preview. */
#include "gui_rf_preview_frontend.h"
#include <stdlib.h>

void gui_rf_decoder_set_lane_runner(gui_rf_decoder_t *d, const gui_rf_lane_runner_t *runner) {
    if (!d) return;
    d->front.have_runner=runner && runner->start && runner->wait;
    if (d->front.have_runner) d->front.runner=*runner;
    else memset(&d->front.runner,0,sizeof(d->front.runner));
}

/* Two alternating blocks, with four components per decimated sample. */
bool rf_reserve_front_workspace(rf_front_workspace *workspace,size_t samples) {
    if (samples<=workspace->capacity) return true;
    float *buffer=realloc(workspace->buffer,2u*4u*samples*sizeof(float));
    if (!buffer) return false;
    workspace->buffer=buffer;
    workspace->capacity=samples;
    return true;
}

/* The producer owns the RF filters, oscillators and chroma DC tracker.
 * Keep those states in registers or local storage until the chunk completes.
 * The ordered FM consumer never reads them while they are in flight. */
void rf_front_end_job(void *arg) {
    rf_planar_front_job *job=arg;
    gui_rf_decoder_t *d=job->decoder;
    const float *samples=job->samples;
    const size_t count=job->count;
    const uint64_t first_sample=job->first_sample;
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
    float *out=job->planes;
    float *out_yi=out,*out_yq=out+job->plane_stride,*out_ci=out+2u*job->plane_stride,*out_cq=out+3u*job->plane_stride;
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
    job->produced=k; job->first_video_sample=first_pos;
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
void rf_beta_hifi_front(void *context) {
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

#endif
