/* NTSC Beta HiFi live monitor.
 *
 * Carrier definitions, 20 -> 5 -> 0.5 MSPS FIR designs, +/-112.5 kHz RF
 * validity, -24 dB dropout threshold, 48 kHz scaling, and the complete frozen
 * sample-16 EQ/stereo-linked dynamics come from the current local
 * vhs-decode-dotnet BetaHiFiRfDecoder.cs / BetaHiFiAudioProcessor.cs,
 * integration beta-hifi-integration-20261020. AudioProcessor SHA256:
 * 03f63e24d693181b2522747f6e609106ef2d0d23efbd7dc8b167628d4a1c9c71.
 * That empirical compensation is
 * not an exact reconstruction of a Sony noise-reduction circuit.
 *
 * Streaming adaptations are deliberately causal: RF FIRs retain their group
 * delay, power and audio IIRs retain state, the line notch runs twice forward
 * (the same steady-state magnitude as offline filtfilt, different phase), and
 * calibration uses bounded recent power observations. No whole-file mean or
 * normalization is used. Short losses use bounded lookahead interpolation
 * only between valid same-channel anchors; long losses and unlocked input
 * are muted. This is not bit-identical to the offline context-based decoder.
 */
#include "gui_beta_hifi_private.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>
#if defined(__SSE2__)
#include <emmintrin.h>
#endif
#if (defined(__i386__) || defined(__x86_64__)) && \
    (defined(__GNUC__) || defined(__clang__)) && !defined(GUI_BETA_HIFI_DISABLE_AVX2)
#include <immintrin.h>
#define BETA_RUNTIME_AVX2 1
#else
#define BETA_RUNTIME_AVX2 0
#endif

static beta_biquad_t beta_lowpass(double rate, double frequency, double q) {
    double k = tan(BETA_PI * frequency / rate);
    double norm = 1.0 / (1.0 + k / q + k * k);
    return beta_coeff(k*k*norm,2*k*k*norm,k*k*norm,
                      2*(k*k-1)*norm,(1-k/q+k*k)*norm);
}

static beta_biquad_t beta_highpass(double rate, double frequency, double q) {
    double k = tan(BETA_PI * frequency / rate);
    double norm = 1.0 / (1.0 + k / q + k * k);
    return beta_coeff(norm,-2*norm,norm,2*(k*k-1)*norm,(1-k/q+k*k)*norm);
}

static beta_biquad_t beta_first_lowpass(double rate, double frequency) {
    double k = tan(BETA_PI * frequency / rate);
    return beta_coeff(k/(1+k),k/(1+k),0,(k-1)/(k+1),0);
}

static double beta_i0(double x) {
    double sum=1,term=1,squared=x*x/4;
    for(int k=1;k<100;k++) {
        term *= squared/(k*k);
        sum += term;
        if(term < sum*1e-17) break;
    }
    return sum;
}

static void beta_fir_design(float *taps, int count, double cutoff, double beta,
                            double gain) {
    int half=count/2;
    double denominator=beta_i0(beta),sum=0;
    for(int i=0;i<count;i++) {
        double distance=i-half,argument=cutoff*distance;
        double sinc=argument==0 ? 1 : sin(BETA_PI*argument)/(BETA_PI*argument);
        double position=distance/half;
        double window=beta_i0(beta*sqrt(fmax(0,1-position*position)))/denominator;
        taps[i]=(float)(cutoff*sinc*window);
        sum += taps[i];
    }
    for(int i=0;i<count;i++) taps[i]=(float)(taps[i]*gain/sum);
}

/* Independent vector accumulators avoid reassociation/fast-math flags and
 * keep the 639-tap four-carrier front end practical on the x86 GUI target. */
static float beta_dot(const float *a,const float *b,int count) {
    int i=0;
    float sum=0;
#if defined(__SSE2__)
    __m128 acc0=_mm_setzero_ps(),acc1=_mm_setzero_ps();
    for(;i+8<=count;i+=8) {
        acc0=_mm_add_ps(acc0,_mm_mul_ps(_mm_loadu_ps(a+i),_mm_loadu_ps(b+i)));
        acc1=_mm_add_ps(acc1,_mm_mul_ps(_mm_loadu_ps(a+i+4),_mm_loadu_ps(b+i+4)));
    }
    float lane[4];
    _mm_storeu_ps(lane,_mm_add_ps(acc0,acc1));
    sum=lane[0]+lane[1]+lane[2]+lane[3];
#endif
    for(;i<count;i++) sum += a[i]*b[i];
    return sum;
}

static void beta_dot_iq_scalar(const float *real,const float *imaginary,
                                const float *taps,double *re,double *im) {
    const int count=BETA_IQ_TAPS;
    float r=0,q=0;
    for(int i=0;i<count;i++) r+=real[i]*taps[i];
    for(int i=0;i<count;i++) q+=imaginary[i]*taps[i];
    *re=r;*im=q;
}

#if defined(__SSE2__)
/* One carrier's real/imaginary FIRs share each coefficient load. Each output
 * keeps the original dot's independent accumulators and reduction expression. */
static void beta_dot_iq_sse2(const float *real,const float *imaginary,
                              const float *taps,double *re,double *im) {
    const int count=BETA_IQ_TAPS;
    int i=0;
    __m128 re0=_mm_setzero_ps(),re1=_mm_setzero_ps();
    __m128 im0=_mm_setzero_ps(),im1=_mm_setzero_ps();
    for(;i+8<=count;i+=8) {
        __m128 taps0=_mm_loadu_ps(taps+i),taps1=_mm_loadu_ps(taps+i+4);
        re0=_mm_add_ps(re0,_mm_mul_ps(_mm_loadu_ps(real+i),taps0));
        re1=_mm_add_ps(re1,_mm_mul_ps(_mm_loadu_ps(real+i+4),taps1));
        im0=_mm_add_ps(im0,_mm_mul_ps(_mm_loadu_ps(imaginary+i),taps0));
        im1=_mm_add_ps(im1,_mm_mul_ps(_mm_loadu_ps(imaginary+i+4),taps1));
    }
    float lane[4];
    _mm_storeu_ps(lane,_mm_add_ps(re0,re1));
    float r=lane[0]+lane[1]+lane[2]+lane[3];
    for(int tail=i;tail<count;tail++) r+=real[tail]*taps[tail];
    *re=r;
    _mm_storeu_ps(lane,_mm_add_ps(im0,im1));
    float q=lane[0]+lane[1]+lane[2]+lane[3];
    for(;i<count;i++) q+=imaginary[i]*taps[i];
    *im=q;
}
#endif

#if BETA_RUNTIME_AVX2
/* Each eight-lane accumulator retains the old SSE2 acc0 in its low half
 * and acc1 in its high half. No FMA or wider horizontal reduction is used.
 * The target attribute isolates AVX2 instructions from the baseline binary. */
__attribute__((target("avx2,no-fma")))
static void beta_dot_iq_avx2(const float *real,const float *imaginary,
                             const float *taps,double *re,double *im) {
    const int count=BETA_IQ_TAPS;
    int i=0;
    __m256 r_acc=_mm256_setzero_ps(),q_acc=_mm256_setzero_ps();
    for(;i+8<=count;i+=8) {
        __m256 coefficients=_mm256_loadu_ps(taps+i);
        r_acc=_mm256_add_ps(r_acc,_mm256_mul_ps(_mm256_loadu_ps(real+i),coefficients));
        q_acc=_mm256_add_ps(q_acc,_mm256_mul_ps(_mm256_loadu_ps(imaginary+i),coefficients));
    }
    float lane[4];
    _mm_storeu_ps(lane,_mm_add_ps(_mm256_castps256_ps128(r_acc),_mm256_extractf128_ps(r_acc,1)));
    float r=lane[0]+lane[1]+lane[2]+lane[3];
    for(int tail=i;tail<count;tail++) r+=real[tail]*taps[tail];
    *re=r;
    _mm_storeu_ps(lane,_mm_add_ps(_mm256_castps256_ps128(q_acc),_mm256_extractf128_ps(q_acc,1)));
    float q=lane[0]+lane[1]+lane[2]+lane[3];
    for(;i<count;i++) q+=imaginary[i]*taps[i];
    *im=q;
}
#endif

static bool beta_select_iq_kernel(gui_beta_hifi_decoder_t *d,
                                   gui_beta_hifi_iq_kernel_t requested) {
    gui_beta_hifi_iq_kernel_t selected=requested;
    bool avx2=false;
#if BETA_RUNTIME_AVX2
    __builtin_cpu_init();
    avx2=__builtin_cpu_supports("avx2")!=0;
#endif
    if(selected==GUI_BETA_HIFI_IQ_AUTO) {
        if(avx2) selected=GUI_BETA_HIFI_IQ_AVX2;
#if defined(__SSE2__)
        else selected=GUI_BETA_HIFI_IQ_SSE2;
#else
        else selected=GUI_BETA_HIFI_IQ_SCALAR;
#endif
    }
    beta_iq_pair_t pair=NULL;
    if(selected==GUI_BETA_HIFI_IQ_SCALAR) pair=beta_dot_iq_scalar;
#if defined(__SSE2__)
    else if(selected==GUI_BETA_HIFI_IQ_SSE2) pair=beta_dot_iq_sse2;
#endif
#if BETA_RUNTIME_AVX2
    else if(selected==GUI_BETA_HIFI_IQ_AVX2 && avx2) pair=beta_dot_iq_avx2;
#endif
    if(!pair) return false;
    d->kernel.requested=requested;d->kernel.active=selected;d->kernel.iq_pair=pair;
    return true;
}
static inline void beta_mix_carrier(beta_carrier_t *c,int pos,float sample) {
    float re=(float)(sample*c->osc_re),im=(float)(sample*c->osc_im);
    c->real[pos]=c->real[pos+BETA_IQ_TAPS]=re;
    c->imag[pos]=c->imag[pos+BETA_IQ_TAPS]=im;
    double next_re=c->osc_re*c->step_re-c->osc_im*c->step_im;
    c->osc_im=c->osc_im*c->step_re+c->osc_re*c->step_im;
    c->osc_re=next_re;
}

static inline void beta_observe_carrier(gui_beta_hifi_decoder_t *d,beta_carrier_t *c,int pos,
                                        uint64_t tick,double *real,double *imaginary,double *power) {
    double re,im;
    d->kernel.iq_pair(c->real+pos,c->imag+pos,d->stream.iq_taps,&re,&im);
    *real=re;
    *imaginary=im;
    *power=fmax(1e-30,beta_filter(&c->power_filter,re*re+im*im));
    /* Renormalize on the sample clock, including across input block boundaries. */
    if ((tick&4095)==0) {
        double scale=1/sqrt(c->osc_re*c->osc_re+c->osc_im*c->osc_im);
        c->osc_re*=scale;
        c->osc_im*=scale;
    }
}

static void beta_reduced_sample(gui_beta_hifi_decoder_t *d,float sample,
                                 uint64_t end_sample,gui_beta_hifi_pcm_callback_t callback,
                                 void *context) {
    int pos=d->stream.iq_pos;
    for(int branch=0;branch<4;branch++) {
        beta_carrier_t *c=&d->stream.carrier[branch];
        beta_mix_carrier(c,pos,sample);
    }
    d->stream.iq_pos=(pos+1)%BETA_IQ_TAPS;
    if(++d->stream.iq_phase!=10) return;
    d->stream.iq_phase=0;
    double real[4],imaginary[4],power[4];
    for(int branch=0;branch<4;branch++) {
        beta_carrier_t *c=&d->stream.carrier[branch];
        beta_observe_carrier(d,c,d->stream.iq_pos,d->stream.iq_count,&real[branch],&imaginary[branch],&power[branch]);
    }
    gui_beta_hifi_recover_iq(d,real,imaginary,power,end_sample,callback,context);
}

typedef struct {
    gui_beta_hifi_decoder_t *decoder;
    size_t count;
    int group;
} beta_group_job;

static void beta_carrier_group(void *context) {
    beta_group_job *job=context;
    gui_beta_hifi_decoder_t *d=job->decoder;
    beta_group_buffer *buffer=d->workspace.buffer;
    int pos=d->stream.iq_pos,phase=d->stream.iq_phase;
    size_t tick=0;
    beta_carrier_t *pair=&d->stream.carrier[2*job->group];
    beta_pair_sample *result=buffer->result[job->group];
    for(size_t i=0;i<job->count;i++) {
        for(int j=0;j<2;j++)
            beta_mix_carrier(&pair[j],pos,buffer->reduced[i]);
        pos=(pos+1)%BETA_IQ_TAPS;
        if(++phase!=10) continue;
        phase=0;
        for(int j=0;j<2;j++)
            beta_observe_carrier(d,&pair[j],pos,d->stream.iq_count+tick,&result[tick].real[j],
                                 &result[tick].imag[j],&result[tick].power[j]);
        tick++;
    }
}

static void beta_group_batch(gui_beta_hifi_decoder_t *d,size_t n,uint64_t first_end,
                             uint64_t first_input_count,gui_beta_hifi_pcm_callback_t cb,void *ctx) {
    /* Consume both pairs in source order after their independent RF filters finish.
     * Calibration observes input power on the original per-sample clock. */
    beta_group_job jobs[]={{d,n,0},{d,n,1}};
    d->workspace.runner.start(d->workspace.runner.context,beta_carrier_group,&jobs[1]);
    beta_carrier_group(&jobs[0]);
    d->workspace.runner.wait(d->workspace.runner.context);
    size_t tick=0;
    for(size_t i=0;i<n;i++) {
        double x=d->workspace.buffer->reduced[i];
        d->stream.input_power+=.00002*(x*x-d->stream.input_power);
        if (++d->stream.iq_phase!=10) continue;
        d->stream.iq_phase=0;
        double real[4],imag[4],power[4];
        for (int j=0;j<4;j++) {
            beta_pair_sample *p=&d->workspace.buffer->result[j/2][tick];
            real[j]=p->real[j%2];imag[j]=p->imag[j%2];power[j]=p->power[j%2];
        }
        d->stream.status.input_samples=first_input_count+4*i;
        gui_beta_hifi_recover_iq(d,real,imag,power,first_end+4*i,cb,ctx);
        tick++;
    }
    d->stream.iq_pos=(d->stream.iq_pos+n)%BETA_IQ_TAPS;
}

bool gui_beta_hifi_set_runner(gui_beta_hifi_decoder_t *d,gui_rf_lane_runner_t runner) {
    if (!d->workspace.buffer) d->workspace.buffer=malloc(sizeof(*d->workspace.buffer));
    if (!d->workspace.buffer) return false;
    d->workspace.runner=runner;
    return true;
}

gui_beta_hifi_decoder_t *gui_beta_hifi_create(void) {
    gui_beta_hifi_decoder_t *d=calloc(1,sizeof(*d));
    if(d) gui_beta_hifi_reset(d);
    return d;
}

void gui_beta_hifi_destroy(gui_beta_hifi_decoder_t *decoder) {
    if (!decoder) return;
    free(decoder->workspace.buffer);
    free(decoder);
}

void gui_beta_hifi_reset(gui_beta_hifi_decoder_t *d) {
    if(!d) return;
    uint64_t resets=d->stream.status.resets+1;
    gui_beta_hifi_iq_kernel_t requested = d->kernel.requested;
    memset(&d->stream, 0, sizeof(d->stream));
    d->kernel = (beta_kernel_t){0};
    (void)beta_select_iq_kernel(d, requested);
    d->stream.status.resets=resets;
    gui_beta_hifi_set_reason(d,"Calibrating NTSC Beta HiFi; muted");
    beta_fir_design(d->stream.rf_taps,BETA_RF_TAPS,.25,5,1);
    beta_fir_design(d->stream.iq_taps,BETA_IQ_TAPS,110000.0/2500000.0,8.6,1);
    beta_fir_design(d->stream.resample_taps,BETA_AUDIO_TAPS,1.0/125,5,12);
    const double carrier_multiples[4]={87.75,97.25,106.75,116.25};
    for(int branch=0;branch<4;branch++) {
        beta_carrier_t *c=&d->stream.carrier[branch];
        double phase=-2*BETA_PI*carrier_multiples[branch]*(15750000.0/1001)/5000000;
        c->osc_re=1;c->step_re=cos(phase);c->step_im=sin(phase);
        /* Causal power tracking must have a nonnegative step response. The
         * offline Butterworth filtfilt can use future samples; applying one
         * Butterworth pass causally rings below zero at high head imbalance
         * and fabricates enormous logarithmic dominance spikes. */
        c->power_filter=beta_lowpass(BETA_IQ_RATE,1500,.5);
    }
    for(int channel=0;channel<2;channel++) {
        /* Causal Butterworth-5 at the reference's 20 kHz cutoff. */
        d->stream.audio_low[channel][0]=beta_first_lowpass(BETA_IQ_RATE,20000);
        d->stream.audio_low[channel][1]=beta_lowpass(BETA_IQ_RATE,20000,.6180339887498948);
        d->stream.audio_low[channel][2]=beta_lowpass(BETA_IQ_RATE,20000,1.618033988749895);
        d->stream.audio_high[channel]=beta_highpass(BETA_IQ_RATE,15,.7071067811865475);
    }
    gui_beta_hifi_pcm_reset(&d->stream.audio);
}

/* Check RF storage before treating it as a float. In fast-math builds Clang
 * can assume a float already excludes NaN and infinity, even for a bit test. */
static inline uint32_t beta_rf_bits(const float *sample) {
    uint32_t bits;
    _Static_assert(sizeof(bits)==sizeof(*sample),"IEEE binary32 required");
    memcpy(&bits,sample,sizeof(bits));
    return bits;
}

static inline bool beta_rf_finite(uint32_t bits) {
    return (bits&UINT32_C(0x7f800000))!=UINT32_C(0x7f800000);
}

void gui_beta_hifi_process(gui_beta_hifi_decoder_t *d,const float *samples,
                           size_t count,uint64_t first_sample,
                           gui_beta_hifi_pcm_callback_t callback,void *context) {
    if(!d || !samples || !count) return;
    if(d->stream.have_position && first_sample!=d->stream.expected_sample) gui_beta_hifi_reset(d);
    d->stream.have_position=true;
    size_t boundary = count;
    if (count >= 2 * BETA_RF_TAPS) {
        // From the first full RF window onwards the caller's contiguous
        // buffer is the FIR history. Corrupt float input uses the original
        // per-sample mute/reset handling throughout the block.
        uint32_t invalid = 0;
        for (size_t i = 0; i < count; ++i) invalid |= !beta_rf_finite(beta_rf_bits(samples+i));
        if (!invalid) boundary = BETA_RF_TAPS;
    }
    for(size_t i=0;i<boundary;i++) {
        uint32_t bits=beta_rf_bits(samples+i);
        float sample=0;
        if (beta_rf_finite(bits)) memcpy(&sample,&bits,sizeof(sample));
        else gui_beta_hifi_unlock(d,"Invalid RF sample; muted");
        int pos=d->stream.rf_pos;
        d->stream.rf_history[pos]=d->stream.rf_history[pos+BETA_RF_TAPS]=sample;
        d->stream.rf_pos=(pos+1)%BETA_RF_TAPS;
        d->stream.status.input_samples++;
        if(++d->stream.rf_phase==4) {
            d->stream.rf_phase=0;
            float reduced=beta_dot(d->stream.rf_history+d->stream.rf_pos,d->stream.rf_taps,BETA_RF_TAPS);
            d->stream.input_power += .00002*((double)reduced*reduced-d->stream.input_power);
            beta_reduced_sample(d,reduced,first_sample+i+1,callback,context);
        }
    }
    if (boundary < count) {
        size_t i = boundary + (3u - d->stream.rf_phase);
        uint64_t initial_count = d->stream.status.input_samples;
        while (d->workspace.buffer && i<count && count-i>=4096) {
            size_t n=(count-i+3)/4;
            if (n>BETA_GROUP_BATCH) n=BETA_GROUP_BATCH;
            for(size_t k=0;k<n;k++)
                d->workspace.buffer->reduced[k]=beta_dot(samples+i+4*k+1-BETA_RF_TAPS,d->stream.rf_taps,BETA_RF_TAPS);
            beta_group_batch(d,n,first_sample+i+1,initial_count+i+1-boundary,callback,context);
            i+=4*n;
        }
        for (; i < count; i += 4) {
            float reduced = beta_dot(samples+i+1-BETA_RF_TAPS, d->stream.rf_taps, BETA_RF_TAPS);
            d->stream.input_power += .00002*((double)reduced*reduced-d->stream.input_power);
            d->stream.status.input_samples = initial_count+i+1-boundary;
            beta_reduced_sample(d, reduced, first_sample+i+1, callback, context);
        }
        d->stream.status.input_samples = initial_count+count-boundary;
        d->stream.rf_phase = (d->stream.rf_phase + count-boundary) & 3u;
        memcpy(d->stream.rf_history, samples+count-BETA_RF_TAPS, BETA_RF_TAPS*sizeof(float));
        memcpy(d->stream.rf_history+BETA_RF_TAPS, d->stream.rf_history, BETA_RF_TAPS*sizeof(float));
        d->stream.rf_pos = 0;
    }
    d->stream.expected_sample=first_sample+count;
    gui_beta_hifi_pcm_emit(d,callback,context);
}

void gui_beta_hifi_get_status(const gui_beta_hifi_decoder_t *d,
                              gui_beta_hifi_status_t *status) {
    if(status) {
        if(d) *status=d->stream.status;
        else memset(status,0,sizeof(*status));
    }
}

bool gui_beta_hifi_set_iq_kernel(gui_beta_hifi_decoder_t *d,
                                gui_beta_hifi_iq_kernel_t kernel) {
    if(!d || d->stream.status.input_samples) return false;
    return beta_select_iq_kernel(d,kernel);
}

gui_beta_hifi_iq_kernel_t gui_beta_hifi_get_iq_kernel(
    const gui_beta_hifi_decoder_t *d) {
    return d ? d->kernel.active : GUI_BETA_HIFI_IQ_AUTO;
}
