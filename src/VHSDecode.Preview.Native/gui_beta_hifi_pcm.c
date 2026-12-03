/* Causal NTSC Beta HiFi compensation and stereo PCM emission. GPL-3.0-or-later. */
#include "gui_beta_hifi_private.h"

#include <math.h>

static double beta_clamp(double x, double low, double high) {
    return x < low ? low : x > high ? high : x;
}

static beta_stereo_filter_t beta_stereo(double b0, double b1, double b2,
                                        double a1, double a2) {
    beta_stereo_filter_t result;
    result.l = result.r = beta_coeff(b0,b1,b2,a1,a2);
    return result;
}

static void beta_stereo_process(beta_stereo_filter_t *f, double *l, double *r) {
    *l = beta_filter(&f->l,*l);
    *r = beta_filter(&f->r,*r);
}

void gui_beta_hifi_pcm_reset(beta_audio_t *a) {
    memset(a,0,sizeof(*a));
    a->eq=beta_stereo(.09835496353257453,.0722833497364509,0,-.9157105270297415,0);
    a->notch[0]=a->notch[1]=beta_stereo(.9970665887563688,.9360736023894386,
                            .9970665887563688,.9360736023894386,.9941331775127376);
    a->high[0]=beta_stereo(.1866943331163784,.3733886662327568,.1866943331163784,
                          -.16292179235145482,.32719796013797375);
    a->high[1]=beta_stereo(1,-2,1,-1.482760782667161,.6409433532780014);
    a->fallback[0]=beta_stereo(.4136239424029401,.8272478848058802,.4136239424029401,
                              .45893731156438367,.21104050922719947);
    a->fallback[1]=beta_stereo(1,-2,1,-1.9814884366082797,.9816596948720536);
    a->top[0]=beta_stereo(.07223087532575317,-.14446175065150635,.07223087532575317,
                         -.28296446826868,.626020355471084);
    a->top[1]=beta_stereo(1,2,1,.49771451813574963,.6360053478162506);
    a->low=beta_stereo(.061511768503621556,.061511768503621556,0,-.8769764629927568,0);
    a->top_low=beta_stereo(.4341737512063021,.4341737512063021,0,-.13165249758739583,0);
    a->upper=beta_stereo(.7158873405487501,-.7984346476182613,.286893473882612,
                        -1.2667540248817235,.47110019169482453);
    a->wide_power=pow(10,-22.4264/10);
    a->high_power=pow(10,(-22.4264-18)/10);
    a->fallback_power=pow(10,(-22.4264-18+10)/10);
    a->top_power=pow(10,-55.54927441601673/10);
    a->gain=a->start_gain=-2.530979500375161;
}

static double beta_envelope(double previous,double target,double attack,double release) {
    double a=exp(-1/(target>previous ? attack : release));
    return a*previous+(1-a)*target;
}

static double beta_db(double x) { return 10*log10(fmax(x,1e-30)); }

static void beta_audio_process(beta_audio_t *a,double *left,double *right) {
    beta_stereo_process(&a->eq,left,right);
    beta_stereo_process(&a->notch[0],left,right);
    beta_stereo_process(&a->notch[1],left,right);
    double hl=*left,hr=*right,fl=*left,fr=*right,tl=*left,tr=*right;
    for(int k=0;k<2;k++) {
        beta_stereo_process(&a->high[k],&hl,&hr);
        beta_stereo_process(&a->fallback[k],&fl,&fr);
        beta_stereo_process(&a->top[k],&tl,&tr);
    }
    double hp=(hl*hl+hr*hr)/2,fp=(fl*fl+fr*fr)/2,tp=(tl*tl+tr*tr)/2;
    a->wide_sum += fp+63.09573444801933*hp;
    a->high_sum += hp; a->fallback_sum += fp; a->top_sum += tp;
    double ll=*left,lr=*right;
    beta_stereo_process(&a->low,&ll,&lr);
    double fraction=(a->tick+1.0)/48;
    double gain=pow(10,(a->start_gain+fraction*(a->gain-a->start_gain))/20);
    double shelf=pow(10,(a->start_shelf+fraction*(a->shelf-a->start_shelf))/20);
    double top=pow(10,(a->start_top+fraction*(a->top_gain-a->start_top))/20);
    *left=(*left+(shelf-1)*(*left-ll))*gain;
    *right=(*right+(shelf-1)*(*right-lr))*gain;
    beta_stereo_process(&a->upper,left,right);
    ll=*left;lr=*right;
    beta_stereo_process(&a->top_low,&ll,&lr);
    *left += (top-1)*(*left-ll); *right += (top-1)*(*right-lr);
    if(++a->tick==48) {
        a->wide_power=beta_envelope(a->wide_power,a->wide_sum/48,5,20);
        a->high_power=beta_envelope(a->high_power,a->high_sum/48,5,35);
        a->fallback_power=beta_envelope(a->fallback_power,a->fallback_sum/48,5,35);
        a->top_power=beta_envelope(a->top_power,a->top_sum/48,5,35);
        double level=beta_db(a->wide_power),balance=beta_db(a->high_power)-beta_db(a->fallback_power)+10;
        double wide=-2.530979500375161+beta_clamp((level+22.4264)*.6434244433339258,-12,6);
        double sh=beta_clamp(2.0820134934911185+.04346560836625418*(level+22.4264)
                             +.18803176557402168*balance,-6,3);
        double tg=beta_clamp(.26618843764941263*(beta_db(a->top_power)+55.54927441601673),-1.5,1.5);
        a->start_gain=a->gain;a->start_shelf=a->shelf;a->start_top=a->top_gain;
        a->gain=beta_envelope(a->gain,wide,3,50);
        a->shelf=beta_envelope(a->shelf,sh,3,50);
        a->top_gain=beta_envelope(a->top_gain,tg,3,50);
        a->wide_sum=a->high_sum=a->fallback_sum=a->top_sum=0;a->tick=0;
    }
}

void gui_beta_hifi_pcm_emit(gui_beta_hifi_decoder_t *d,
                       gui_beta_hifi_pcm_callback_t callback,void *context) {
    if(d->stream.pcm_count && callback) callback(context,d->stream.pcm,d->stream.pcm_count,d->stream.last_pcm_end,&d->stream.status);
    d->stream.pcm_count=0;
}

void gui_beta_hifi_pcm_resample(gui_beta_hifi_decoder_t *d,double left,double right,
                           uint64_t end_sample,gui_beta_hifi_pcm_callback_t callback,
                           void *context) {
    uint64_t index=d->stream.resample_count++;
    d->stream.audio_history[0][index%BETA_AUDIO_HISTORY]=left;
    d->stream.audio_history[1][index%BETA_AUDIO_HISTORY]=right;
    while(d->stream.resample_next/12<=index) {
        uint64_t center=d->stream.resample_next;
        double output[2]={0,0};
        uint64_t newest=center/12;
        for(int k=0;k<BETA_AUDIO_HISTORY;k++) {
            if((uint64_t)k>newest) break;
            uint64_t source=newest-(uint64_t)k;
            uint64_t coefficient=center-source*12;
            if(coefficient>=BETA_AUDIO_TAPS) break;
            for(int ch=0;ch<2;ch++)
                output[ch] += d->stream.audio_history[ch][source%BETA_AUDIO_HISTORY]*d->stream.resample_taps[coefficient];
        }
        beta_audio_process(&d->stream.audio,&output[0],&output[1]);
        if(!beta_finite(output[0]) || !beta_finite(output[1])) {
            output[0]=output[1]=0;
            gui_beta_hifi_unlock(d,"Invalid Beta HiFi audio muted");
        }
        if(d->stream.status.locked) d->stream.gate=fmin(1,d->stream.gate+1.0/480);
        else d->stream.gate=0;
        for(int ch=0;ch<2;ch++) {
            double value=output[ch]*d->stream.gate;
            d->stream.pcm[d->stream.pcm_count*2+(size_t)ch]=(float)beta_clamp(value,-.98,.98);
        }
        d->stream.last_pcm_end=end_sample;
        d->stream.pcm_count++; d->stream.status.pcm_frames++;
        if(d->stream.pcm_count==BETA_PCM_BATCH) gui_beta_hifi_pcm_emit(d,callback,context);
        d->stream.resample_next+=125;
    }
}
