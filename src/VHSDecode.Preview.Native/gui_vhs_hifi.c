/* MISRC GUI PAL/NTSC VHS Hi-Fi preview. GPL-3.0-or-later.
 *
 * VHS carrier frequencies, FM deviation and noise reduction time constants:
 * JVC Video Technical Guide VTG82063, section 7.3. Shelving and expander
 * defaults follow the vhs-decode / vhs-decode-dotnet VHS Hi-Fi post path.
 * This is a causal approximation for monitoring. No whole-file gain
 * normalization, spectral noise reduction or video head timing is used.
 */
#include "gui_vhs_hifi_private.h"

#include <stdlib.h>
#include <string.h>

/* JVC VTG82063 搂7.3.1 specifies the same deviation and emphasis for
 * these systems. Discontinuity repair follows the RF phase, independent
 * of the field cadence. */
static const vhs_hifi_profile_t vhs_hifi_profiles[] = {
    [GUI_RF_PAL] = {
        {1400000, 1800000},
        "Searching for PAL VHS Hi-Fi carriers; muted",
        "PAL VHS Hi-Fi left carrier locked",
        "PAL VHS Hi-Fi right carrier locked",
        "PAL VHS Hi-Fi stereo locked"
    },
    [GUI_RF_NTSC] = {
        {1300000, 1700000},
        "Searching for NTSC VHS Hi-Fi carriers; muted",
        "NTSC VHS Hi-Fi left carrier locked",
        "NTSC VHS Hi-Fi right carrier locked",
        "NTSC VHS Hi-Fi stereo locked"
    }
};

static unsigned vhs_sdr_decimation(uint32_t rate) {
    switch (rate) {
        case 1024000: return 2;
        case 1200000:
        case 1536000: return 3;
        case 2048000: return 4;
        case 2400000: return 5;
        default: return 0;
    }
}

bool gui_vhs_hifi_iq_band_fits_passband(gui_rf_format_t format, uint32_t iq_rate_hz,
                                       uint64_t center_hz, double passband_hz) {
    if (format != GUI_RF_PAL && format != GUI_RF_NTSC) return false;
    const double *carrier = vhs_hifi_profiles[format].carrier_hz;
    const double input_edge = iq_rate_hz / 2.0 - VHS_IQ_EDGE_GUARD_HZ;
    const double span = fmin(input_edge, passband_hz) - VHS_IQ_FILTER_HZ;
    return fabs(carrier[0] - (double)center_hz) <= span &&
           fabs(carrier[1] - (double)center_hz) <= span;
}

bool gui_vhs_hifi_iq_supported(gui_rf_format_t format, uint32_t iq_rate_hz,
                              uint64_t center_hz) {
    return vhs_sdr_decimation(iq_rate_hz) &&
           gui_vhs_hifi_iq_band_fits_passband(format, iq_rate_hz, center_hz, iq_rate_hz / 2.0);
}

static gui_vhs_hifi_decoder_t *vhs_create(gui_rf_format_t format, uint32_t rf_rate_hz,
                                         uint64_t iq_center_hz) {
    gui_vhs_hifi_decoder_t *decoder = calloc(1,sizeof(*decoder));
    if (!decoder) return NULL;
    decoder->profile = &vhs_hifi_profiles[format];
    /* The real RF path uses absolute carrier frequencies (zero center). */
    decoder->complex_input = iq_center_hz != 0;

    /* Use the 5 MSPS front end for 20 and 10 MSPS. At 8/8.192 MSPS
     * filter the carriers at the input rate to avoid folding nearby RF
     * into the upper Hi-Fi sideband with a preliminary 2:1 decimation. */
    unsigned rf_factor = rf_rate_hz == GUI_RF_DECODE_RATE_HZ ? 4 :
                         rf_rate_hz == 10000000u ? 2 : 1;
    decoder->rf_decimation = rf_factor;
    unsigned iq_input_rate = rf_rate_hz / rf_factor;
    decoder->iq_decimation = decoder->complex_input ? vhs_sdr_decimation(iq_input_rate) :
                                                       iq_input_rate / VHS_IQ_RATE;
    unsigned iq_rate = iq_input_rate / decoder->iq_decimation;
    decoder->iq_half = (VHS_IQ_HALF * iq_input_rate + VHS_RF_RATE / 2) / VHS_RF_RATE;
    decoder->lock_window = iq_rate / 100;
    decoder->demod_hz_per_rad = (float)(iq_rate / (2 * VHS_HIFI_PI));

    if (rf_factor > 1) {
        for (unsigned k = 0; k <= VHS_RF_HALF; ++k)
            decoder->rf_taps[k] = k && k % rf_factor == 0 ? 0 :
                (float)vhs_lowpass(k, VHS_RF_HALF, 0.5 / rf_factor, 6.5);
    }

    for (unsigned c = 0; c < 2; ++c) {
        double frequency = decoder->profile->carrier_hz[c] - (double)iq_center_hz;
        double rotation = 2 * VHS_HIFI_PI * frequency / iq_rate;
        decoder->center_i[c] = (float)cos(rotation);
        decoder->center_q[c] = (float)sin(rotation);
        for (int k = 0; k <= decoder->iq_half; ++k) {
            double tap = vhs_lowpass(k, decoder->iq_half, (double)VHS_IQ_FILTER_HZ / iq_input_rate, 6.4);
            double angle = 2 * VHS_HIFI_PI * frequency * k / iq_input_rate;
            decoder->iq_i[c][k] = (float)(tap * cos(angle));
            decoder->iq_q[c][k] = (float)(tap * sin(angle));
        }
    }

    gui_vhs_hifi_pcm_init(decoder, iq_rate);
    decoder->dc_step = (float)(1 - exp(-2 * VHS_HIFI_PI * 12 / iq_rate));
    memset(&decoder->stream, 0, sizeof(decoder->stream));
    if (decoder->parallel) {
        memset(decoder->parallel->input,0,VHS_IQ_RING*sizeof(float));
        memset(decoder->parallel->raw,0,VHS_RF_RING*sizeof(float));
    }
    gui_vhs_hifi_reset(decoder);
    return decoder;
}

gui_vhs_hifi_decoder_t *gui_vhs_hifi_create(gui_rf_format_t format, uint32_t rf_rate_hz) {
    if (format != GUI_RF_PAL && format != GUI_RF_NTSC) return NULL;
    if (rf_rate_hz != GUI_RF_DECODE_RATE_HZ && !gui_vhs_hifi_is_native_low_rate(rf_rate_hz))
        return NULL;
    return vhs_create(format, rf_rate_hz, 0);
}

gui_vhs_hifi_decoder_t *gui_vhs_hifi_create_iq(gui_rf_format_t format, uint32_t iq_rate_hz,
                                             uint64_t center_hz) {
    if (!gui_vhs_hifi_iq_supported(format, iq_rate_hz, center_hz)) return NULL;
    return vhs_create(format, iq_rate_hz, center_hz);
}

void gui_vhs_hifi_destroy(gui_vhs_hifi_decoder_t *decoder) {
    if (decoder) free(decoder->parallel);
    free(decoder);
}

bool gui_vhs_hifi_set_parallel(gui_vhs_hifi_decoder_t *d,gui_rf_parallel_fn run,void *pool) {
    if (d->parallel || d->complex_input) return false;
    d->parallel=calloc(1,sizeof(*d->parallel));
    if (!d->parallel) return false;
    d->parallel->run=run; d->parallel->pool=pool;
    return true;
}

bool gui_vhs_hifi_locked(const gui_vhs_hifi_decoder_t *decoder) {
    return decoder && decoder->stream.status.locked;
}

void gui_vhs_hifi_reset(gui_vhs_hifi_decoder_t *decoder) {
    if (!decoder) return;
    uint64_t resets = decoder->stream.status.resets + 1;
    memset(&decoder->stream, 0, sizeof(decoder->stream));
    if (decoder->parallel) {
        memset(decoder->parallel->input,0,VHS_IQ_RING*sizeof(float));
        memset(decoder->parallel->raw,0,VHS_RF_RING*sizeof(float));
    }
    decoder->stream.status.resets = resets;
    strcpy(decoder->stream.status.reason, decoder->profile->searching);
}

static inline void vhs_filter_carriers(const gui_vhs_hifi_decoder_t *decoder,const float *i,
                                       const float *q,float iq[2][2]) {
    for (unsigned c = 0; c < 2; ++c) {
        const float *tap_i = decoder->iq_i[c], *tap_q = decoder->iq_q[c];
        float re = i[0] * tap_i[0], im = 0;
        if (decoder->complex_input) {
            im = q[0] * tap_i[0];
            for (int k = 1; k <= decoder->iq_half; ++k) {
                re += (i[-k] + i[k]) * tap_i[k] - (q[-k] - q[k]) * tap_q[k];
                im += (q[-k] + q[k]) * tap_i[k] + (i[-k] - i[k]) * tap_q[k];
            }
        } else {
            for (int k = 1; k <= decoder->iq_half; ++k) {
                re += (i[-k] + i[k]) * tap_i[k];
                im += (i[-k] - i[k]) * tap_q[k];
            }
        }
        iq[c][0]=re; iq[c][1]=im;
    }
}

static void vhs_iq_step(gui_vhs_hifi_decoder_t *decoder, uint64_t end_sample,
                        gui_beta_hifi_pcm_callback_t callback, void *context) {
    unsigned center = decoder->stream.iq_pos + VHS_IQ_RING - 1 - decoder->iq_half;
    const float *i = decoder->stream.iq_i + center;
    const float *q = decoder->stream.iq_q + center;
    decoder->stream.rf_power_sum += (double)i[0] * i[0];
    if (decoder->complex_input) decoder->stream.rf_power_sum += (double)q[0] * q[0];
    float iq[2][2];
    vhs_filter_carriers(decoder,i,q,iq);
    gui_vhs_hifi_pcm_consume_iq(decoder,iq,end_sample,callback,context);
}

static void vhs_filter_range(void *context,int first,int end) {
    gui_vhs_hifi_decoder_t *d=context;
    vhs_parallel_t *p=d->parallel;
    const float *center=p->input+VHS_IQ_RING+p->offset-d->iq_half;
    for (int k=first;k<end;k++)
        vhs_filter_carriers(d,center+k*d->iq_decimation,NULL,p->iq[k]);
}

static void vhs_begin_input(gui_vhs_hifi_decoder_t *decoder, size_t count, uint64_t first_sample) {
    if (decoder->stream.have_input && first_sample != decoder->stream.next_sample)
        gui_vhs_hifi_reset(decoder);
    decoder->stream.have_input = true;
    decoder->stream.status.input_samples += count;
}

static inline float vhs_finite_sample(float sample) {
    uint32_t bits;
    memcpy(&bits, &sample, sizeof(bits));
    /* The GUI builds with fast-math, so use the IEEE exponent bits. */
    return (bits & UINT32_C(0x7f800000)) == UINT32_C(0x7f800000) ? 0 : sample;
}

static inline void vhs_feed(gui_vhs_hifi_decoder_t *decoder, float sample, uint64_t end_sample,
                            gui_beta_hifi_pcm_callback_t callback, void *context) {
    unsigned pos = decoder->stream.iq_pos;
    decoder->stream.iq_i[pos] = decoder->stream.iq_i[pos + VHS_IQ_RING] = sample;
    decoder->stream.iq_pos = (pos + 1) & (VHS_IQ_RING - 1);
    if (++decoder->stream.iq_phase == decoder->iq_decimation) {
        decoder->stream.iq_phase = 0;
        vhs_iq_step(decoder, end_sample, callback, context);
    }
}

static void vhs_filter_rf_range(void *context,int first,int end) {
    gui_vhs_hifi_decoder_t *d=context;
    vhs_parallel_t *p=d->parallel;
    const unsigned stride=d->rf_decimation;
    const int tap_step=stride==2 ? 2 : 1;
    for (int i=first;i<end;i++) {
        const float *center=p->raw+VHS_RF_RING+p->rf_offset+i*stride-VHS_RF_HALF;
        float rf=center[0]*d->rf_taps[0];
        for (int k=1;k<=VHS_RF_HALF;k+=tap_step)
            rf+=(center[-k]+center[k])*d->rf_taps[k];
        p->input[VHS_IQ_RING+i]=rf;
    }
}

void gui_vhs_hifi_process(gui_vhs_hifi_decoder_t *decoder, const float *samples,
                          size_t count, uint64_t first_sample,
                          gui_beta_hifi_pcm_callback_t callback, void *context) {
    if (!decoder || decoder->complex_input || !samples || !count) return;
    vhs_begin_input(decoder, count, first_sample);
    const unsigned rf_factor=decoder->rf_decimation;
    const int rf_tap_step=rf_factor==2 ? 2 : 1;
    vhs_parallel_t *p=decoder->parallel;
    if (!p) {
        for (size_t i = 0; i < count; ++i) {
            float rf = vhs_finite_sample(samples[i]);
            if (rf_factor > 1) {
                unsigned pos = decoder->stream.rf_pos;
                decoder->stream.rf[pos] = decoder->stream.rf[pos + VHS_RF_RING] = rf;
                decoder->stream.rf_pos = (pos + 1) & (VHS_RF_RING - 1);
                if ((decoder->stream.rf_pos & (rf_factor - 1)) != 0) continue;
                const float *input = decoder->stream.rf + pos + VHS_RF_RING - VHS_RF_HALF;
                rf = input[0] * decoder->rf_taps[0];
                for (int k = 1; k <= VHS_RF_HALF; k += rf_tap_step)
                    rf += (input[-k] + input[k]) * decoder->rf_taps[k];
            }
            vhs_feed(decoder,rf,first_sample+i+1,callback,context);
        }
    } else while (count) {
        unsigned length=count>VHS_PARALLEL_BLOCK ? VHS_PARALLEL_BLOCK : (unsigned)count;
        unsigned first_rf=0,written=length;
        if (rf_factor==1) {
            for (unsigned i=0;i<length;i++) p->input[VHS_IQ_RING+i]=vhs_finite_sample(samples[i]);
        } else {
            for (unsigned i=0;i<length;i++) p->raw[VHS_RF_RING+i]=vhs_finite_sample(samples[i]);
            unsigned phase=decoder->stream.rf_pos % rf_factor;
            first_rf=rf_factor-1-phase;
            written=(length+phase)/rf_factor;
            p->rf_offset=first_rf;
            if (written) p->run(p->pool,vhs_filter_rf_range,decoder,(int)written,512);
            decoder->stream.rf_pos=(phase+length)%rf_factor;
            memmove(p->raw,p->raw+length,VHS_RF_RING*sizeof(float));
        }
        if (written) {
            unsigned stride=decoder->iq_decimation;
            p->offset=stride-1-decoder->stream.iq_phase;
            unsigned outputs=(written+decoder->stream.iq_phase)/stride;
            if (outputs) {
                p->run(p->pool,vhs_filter_range,decoder,(int)outputs,128);
                for (unsigned k=0;k<outputs;k++) {
                    unsigned at=p->offset+k*stride;
                    float sample=p->input[VHS_IQ_RING+at-decoder->iq_half];
                    decoder->stream.rf_power_sum+=(double)sample*sample;
                    gui_vhs_hifi_pcm_consume_iq(decoder,p->iq[k],first_sample+first_rf+at*rf_factor+1,callback,context);
                }
            }
            decoder->stream.iq_phase=(written+decoder->stream.iq_phase)%stride;
            memmove(p->input,p->input+written,VHS_IQ_RING*sizeof(float));
        }
        first_sample+=length; samples+=length; count-=length;
    }
    decoder->stream.next_sample = first_sample + count;
    gui_vhs_hifi_pcm_emit(decoder, callback, context);
}

void gui_vhs_hifi_process_iq(gui_vhs_hifi_decoder_t *decoder, const float *i, const float *q,
                            size_t count, uint64_t first_sample,
                            gui_beta_hifi_pcm_callback_t callback, void *context) {
    if (!decoder || !decoder->complex_input || !i || !q || !count) return;
    vhs_begin_input(decoder, count, first_sample);
    for (size_t n = 0; n < count; ++n) {
        unsigned pos = decoder->stream.iq_pos;
        decoder->stream.iq_q[pos] = decoder->stream.iq_q[pos + VHS_IQ_RING] = vhs_finite_sample(q[n]);
        vhs_feed(decoder, vhs_finite_sample(i[n]), first_sample + n + 1, callback, context);
    }
    decoder->stream.next_sample = first_sample + count;
    gui_vhs_hifi_pcm_emit(decoder, callback, context);
}
