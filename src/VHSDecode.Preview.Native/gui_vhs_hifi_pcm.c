/* Stateful VHS Hi-Fi carrier recovery and stereo PCM emission. GPL-3.0-or-later. */
#include "gui_vhs_hifi_private.h"

#include <string.h>

static vhs_shelf_t vhs_shelf(double zero, double pole) {
    const double step = 2.0 * GUI_BETA_HIFI_AUDIO_RATE_HZ;
    double den = 1 + step * pole;
    return (vhs_shelf_t){ (float)((1 + step * zero) / den),
                         (float)((1 - step * zero) / den),
                         (float)((1 - step * pole) / den) };
}

static inline float vhs_filter(vhs_shelf_t filter, float *state, float sample) {
    float output = filter.b0 * sample + *state;
    *state = filter.b1 * sample - filter.a1 * output;
    return output;
}

void gui_vhs_hifi_pcm_init(gui_vhs_hifi_decoder_t *decoder, unsigned iq_rate) {
    switch (iq_rate) {
        case 400000: decoder->audio_phases = 3; decoder->audio_step = 25; break;
        case 480000: decoder->audio_phases = 1; decoder->audio_step = 10; break;
        case 512000: decoder->audio_phases = 3; decoder->audio_step = 32; break;
        default: decoder->audio_phases = VHS_AUDIO_MAX_PHASES; decoder->audio_step = 125; break;
    }
    for (unsigned phase = 0; phase < decoder->audio_phases; ++phase) {
        float *taps = decoder->audio_taps[phase];
        double gain = 0;
        for (unsigned i = 0; i < VHS_AUDIO_TAPS; ++i) {
            double offset = (double)i - VHS_AUDIO_HALF + (double)phase / decoder->audio_phases;
            taps[i] = (float)vhs_lowpass(offset, VHS_AUDIO_HALF, 21000.0 / iq_rate, 6);
            gain += taps[i];
        }
        for (unsigned i = 0; i < VHS_AUDIO_TAPS; ++i) taps[i] /= (float)gain;
    }

    decoder->deemphasis = vhs_shelf(20e-6, 56e-6);
    decoder->weighting = vhs_shelf(240e-6, 24e-6);
    decoder->nr_shelf = vhs_shelf(56e-6, 240e-6);
    decoder->attack = (float)(1 - exp(-1 / (6.5e-3 * GUI_BETA_HIFI_AUDIO_RATE_HZ)));
    decoder->release = (float)(1 - exp(-1 / (70e-3 * GUI_BETA_HIFI_AUDIO_RATE_HZ)));
}

static void vhs_update_lock(gui_vhs_hifi_decoder_t *decoder) {
    unsigned window = decoder->lock_window;
    double rf_power = decoder->stream.rf_power_sum / window;
    for (unsigned c = 0; c < 2; ++c) {
        vhs_hifi_channel_t *channel = &decoder->stream.channel[c];
        double mean = channel->valid ? channel->detune_sum / channel->valid : 0;
        double power = channel->power_sum / window;
        double variance = channel->squared_power_sum / window - power * power;
        /* An FM carrier has a steady envelope even when its phase is
         * changing. Power alone would lock to filtered broadband noise. */
        bool good = power > 1e-10 && power > 0.004 * rf_power &&
            variance < 0.75 * power * power && fabs(mean) < 45000 &&
            channel->valid > 0.85 * window && channel->rough < window / 8;
        if (good) {
            channel->bad_windows = 0;
            channel->power_reference = (float)power;
            if (channel->good_windows < 2) ++channel->good_windows;
            if (!channel->locked && channel->good_windows >= 2) {
                channel->dc = (float)mean;
                channel->locked = true;
            }
        } else {
            channel->good_windows = 0;
            if (channel->bad_windows < 2) ++channel->bad_windows;
            if (channel->bad_windows >= 2) {
                channel->locked = false;
                channel->power_reference = 0;
            }
        }
        channel->power_sum = channel->squared_power_sum = channel->detune_sum = 0;
        channel->valid = channel->rough = 0;
    }
    bool left = decoder->stream.channel[0].locked;
    bool right = decoder->stream.channel[1].locked;
    decoder->stream.status.locked = left || right;
    const vhs_hifi_profile_t *profile = decoder->profile;
    strcpy(decoder->stream.status.reason, left && right ? profile->stereo_locked :
           left ? profile->left_locked : right ? profile->right_locked : profile->searching);
    decoder->stream.rf_power_sum = 0;
    decoder->stream.window_count = 0;
}

static float vhs_repair(vhs_hifi_channel_t *channel, unsigned pos, float hz, bool valid,
                        gui_beta_hifi_status_t *status) {
    channel->pending[pos] = valid ? hz - channel->dc : 0;
    if (!valid) {
        if (!channel->bad_run && channel->locked) ++status->dropouts;
        if (channel->bad_run <= VHS_REPAIR_MAX) ++channel->bad_run;
        if (channel->bad_run > VHS_REPAIR_MAX) channel->have_anchor = false;
    } else {
        float sample = channel->pending[pos];
        if (channel->bad_run && channel->have_anchor) {
            unsigned start = pos - channel->bad_run;
            float step = (sample - channel->previous_good) / (channel->bad_run + 1);
            for (unsigned i = 0; i < channel->bad_run; ++i)
                channel->pending[(start + i) & (VHS_REPAIR_RING - 1)] =
                    channel->previous_good + step * (i + 1);
        }
        channel->previous_good = sample;
        channel->have_anchor = true;
        channel->bad_run = 0;
    }
    return channel->pending[(pos + 1) & (VHS_REPAIR_RING - 1)];
}

static float vhs_demod(gui_vhs_hifi_decoder_t *decoder, unsigned c, float re, float im) {
    vhs_hifi_channel_t *channel = &decoder->stream.channel[c];
    float power = re * re + im * im;
    bool usable = power > 1e-11f && power > 0.025f * channel->power_reference;
    bool valid = usable && channel->have_iq;
    float hz = 0;
    if (valid) {
        float dot = channel->previous_i * re + channel->previous_q * im;
        float cross = channel->previous_i * im - channel->previous_q * re;
        float real = dot * decoder->center_i[c] + cross * decoder->center_q[c];
        float imag = cross * decoder->center_i[c] - dot * decoder->center_q[c];
        hz = atan2f(imag, real) * decoder->demod_hz_per_rad;
        valid = fabsf(hz) <= 175000;
    }
    channel->previous_i = re;
    channel->previous_q = im;
    channel->have_iq = usable;
    channel->power_sum += power;
    channel->squared_power_sum += (double)power * power;
    if (valid) {
        float delta = hz - channel->previous_hz;
        bool abrupt = channel->streak >= 2 && fabsf(delta - channel->previous_delta) > 30000;
        if (abrupt) ++channel->rough;
        channel->previous_hz = hz;
        channel->previous_delta = delta;
        if (channel->streak < 2) ++channel->streak;
        channel->detune_sum += hz;
        ++channel->valid;
        valid = !abrupt;
    } else {
        channel->streak = 0;
    }
    if (valid) channel->dc += decoder->dc_step * (hz - channel->dc);
    return vhs_repair(channel, decoder->stream.repair_pos, hz, valid,
                      &decoder->stream.status) * (1.0f / 150000.0f);
}

static float vhs_condition(gui_vhs_hifi_decoder_t *decoder, unsigned c, float sample) {
    vhs_hifi_channel_t *channel = &decoder->stream.channel[c];
    float de = vhs_filter(decoder->deemphasis, &channel->deemphasis, sample);
    float side = fabsf(vhs_filter(decoder->weighting, &channel->weighting, de));
    float step = side > channel->envelope ? decoder->attack : decoder->release;
    channel->envelope += step * (side - channel->envelope);
    /* 2:1 logarithmic expansion gives a linear multiplier of the peak
     * envelope. Reference level corresponds to operating FM deviation. */
    float gain = fminf(3.0f * channel->envelope, 2.0f);
    float audio = vhs_filter(decoder->nr_shelf, &channel->nr_shelf, de) * gain;
    if (!channel->locked) audio = 0;
    channel->fade += 0.012f * ((channel->locked ? 1.0f : 0.0f) - channel->fade);
    return fminf(1.0f, fmaxf(-1.0f, audio * channel->fade));
}

void gui_vhs_hifi_pcm_emit(gui_vhs_hifi_decoder_t *decoder,
                     gui_beta_hifi_pcm_callback_t callback, void *context) {
    if (decoder->stream.pcm_count && callback)
        callback(context, decoder->stream.pcm, decoder->stream.pcm_count, decoder->stream.pcm_end_sample,
                 &decoder->stream.status);
    decoder->stream.pcm_count = 0;
}

void gui_vhs_hifi_pcm_consume_iq(gui_vhs_hifi_decoder_t *decoder,float iq[2][2],uint64_t end_sample,
                           gui_beta_hifi_pcm_callback_t callback,void *context) {
    unsigned pos=decoder->stream.audio_pos;
    for (unsigned c=0;c<2;c++) {
        float sample = vhs_demod(decoder, c, iq[c][0], iq[c][1]);
        float *history = decoder->stream.channel[c].audio;
        history[pos] = history[pos + VHS_AUDIO_RING] = sample;
    }
    decoder->stream.repair_pos = (decoder->stream.repair_pos + 1) & (VHS_REPAIR_RING - 1);
    if (++decoder->stream.window_count == decoder->lock_window) vhs_update_lock(decoder);
    decoder->stream.audio_pos = (pos + 1) & (VHS_AUDIO_RING - 1);
    decoder->stream.audio_phase += decoder->audio_phases;
    if (decoder->stream.audio_phase < decoder->audio_step) return;
    decoder->stream.audio_phase -= decoder->audio_step;
    const float *taps = decoder->audio_taps[decoder->stream.audio_phase];
    unsigned start = pos + VHS_AUDIO_RING - VHS_AUDIO_TAPS + 1;
    unsigned pcm_pos = 2 * decoder->stream.pcm_count;
    for (unsigned c = 0; c < 2; ++c) {
        const float *history = decoder->stream.channel[c].audio + start;
        float sample = 0;
        for (unsigned i = 0; i < VHS_AUDIO_TAPS; ++i) sample += history[i] * taps[i];
        decoder->stream.pcm[pcm_pos + c] = vhs_condition(decoder, c, sample);
    }
    ++decoder->stream.status.pcm_frames;
    decoder->stream.pcm_end_sample = end_sample;
    if (++decoder->stream.pcm_count == VHS_PCM_BATCH) gui_vhs_hifi_pcm_emit(decoder, callback, context);
}
