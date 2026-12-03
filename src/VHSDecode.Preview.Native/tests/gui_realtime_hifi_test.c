/* Positive-signal and state continuity tests for the native Hi-Fi decoders. */
#include "gui_beta_hifi.h"
#include "gui_vhs_hifi.h"

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#define TEST_PI 3.14159265358979323846
#define TEST_PCM_FRAMES 24000u

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
        exit(EXIT_FAILURE); \
    } \
} while (0)

typedef struct {
    float pcm[TEST_PCM_FRAMES * 2];
    size_t count;
    uint64_t first_sample, last_end;
    gui_beta_hifi_status_t status;
} pcm_capture;

static void capture_pcm(void *context, const float *stereo, size_t frames,
                       uint64_t end, const gui_beta_hifi_status_t *status) {
    pcm_capture *capture=context;
    CHECK(frames != 0 && frames <= TEST_PCM_FRAMES - capture->count);
    CHECK(end > capture->first_sample && end > capture->last_end);
    CHECK(status->pcm_frames == capture->count + frames);
    memcpy(capture->pcm + capture->count * 2, stereo, frames * 2 * sizeof(float));
    capture->count += frames;
    capture->last_end = end;
    capture->status = *status;
}

static void check_audible(const pcm_capture *capture, size_t frames, uint64_t resets) {
    CHECK(capture->count == frames);
    CHECK(capture->status.locked);
    CHECK(capture->status.resets == resets);
    for (size_t n=0; n<256; ++n) CHECK(capture->pcm[n] == 0);
    double power[2]={0,0};
    for (size_t n=capture->count/2; n<capture->count; ++n) {
        for (size_t c=0; c<2; ++c) {
            uint32_t bits;
            memcpy(&bits,capture->pcm+n*2+c,sizeof(bits));
            CHECK((bits & UINT32_C(0x7f800000)) != UINT32_C(0x7f800000));
            float sample;
            memcpy(&sample,&bits,sizeof(sample));
            CHECK(fabsf(sample) <= 1.0f);
            power[c] += (double)sample*sample;
        }
    }
    CHECK(power[0] > .001 && power[1] > .001);
}

static double tone_power(const pcm_capture *capture, size_t channel, double frequency) {
    double sine=0,cosine=0;
    for (size_t n=capture->count*2/3; n<capture->count; ++n) {
        double phase=2*TEST_PI*frequency*n/GUI_BETA_HIFI_AUDIO_RATE_HZ;
        float level=capture->pcm[n*2+channel];
        sine += level*sin(phase);
        cosine += level*cos(phase);
    }
    return sine*sine+cosine*cosine;
}

static void check_stereo_tones(const pcm_capture *capture, double left_hz, double right_hz) {
    CHECK(tone_power(capture,0,left_hz) > 4 * tone_power(capture,0,right_hz));
    CHECK(tone_power(capture,1,right_hz) > 4 * tone_power(capture,1,left_hz));
}

static void compare_pcm(const pcm_capture *first, const pcm_capture *second, float tolerance) {
    CHECK(first->count == second->count);
    CHECK(first->last_end - first->first_sample == second->last_end - second->first_sample);
    CHECK(first->status.locked == second->status.locked);
    CHECK(first->status.head_switches == second->status.head_switches);
    CHECK(first->status.dropouts == second->status.dropouts);
    CHECK(strcmp(first->status.reason,second->status.reason) == 0);
    for (size_t n=0; n<first->count*2; ++n) {
        if (fabsf(first->pcm[n] - second->pcm[n]) > tolerance) {
            fprintf(stderr,"PCM differs at %zu: %.9g vs %.9g (tolerance %.9g)\n",
                    n, first->pcm[n], second->pcm[n], tolerance);
            exit(EXIT_FAILURE);
        }
    }
}

static float *sample_buffer(size_t count) {
    float *samples=malloc(count*sizeof(*samples));
    CHECK(samples != NULL);
    return samples;
}

static double modulated_phase(double t, double carrier_hz, double audio_hz, double deviation) {
    return 2*TEST_PI*carrier_hz*t + deviation/audio_hz*sin(2*TEST_PI*audio_hz*t);
}

static void split_range(void *context, gui_rf_range_fn fn, void *job, int count, int grain) {
    unsigned *calls=context;
    CHECK(count > 0 && grain > 0);
    ++*calls;
    int middle=count/2;
    fn(job,middle,count);
    if (middle) fn(job,0,middle);
}

static size_t chunk_length(size_t index, size_t remaining) {
    static const size_t sizes[]={37,8191,1,33001,153,78133,513,17};
    size_t length=sizes[index % (sizeof(sizes)/sizeof(sizes[0]))];
    return length < remaining ? length : remaining;
}

static void feed_vhs(gui_vhs_hifi_decoder_t *decoder, const float *i, const float *q,
                     size_t count, pcm_capture *capture, bool chunked) {
    for (size_t offset=0, chunk=0; offset<count; ++chunk) {
        size_t length=chunked ? chunk_length(chunk,count-offset) : count;
        uint64_t position=capture->first_sample+offset;
        if (q) gui_vhs_hifi_process_iq(decoder,i+offset,q+offset,length,position,capture_pcm,capture);
        else gui_vhs_hifi_process(decoder,i+offset,length,position,capture_pcm,capture);
        offset += length;
    }
}

static void test_vhs_rf(void) {
    const unsigned rate=20000000;
    const size_t count=rate/8;
    float *rf=sample_buffer(count);
    for (size_t n=0; n<count; ++n) {
        double t=(double)n/rate;
        double left=modulated_phase(t,1400000,900,28000);
        double right=modulated_phase(t,1800000,1400,34000);
        rf[n]=(float)(.23*cos(left)+.24*cos(right));
    }

    gui_vhs_hifi_decoder_t *serial=gui_vhs_hifi_create(GUI_RF_PAL,rate);
    gui_vhs_hifi_decoder_t *parallel=gui_vhs_hifi_create(GUI_RF_PAL,rate);
    CHECK(serial && parallel);
    unsigned parallel_calls=0;
    CHECK(gui_vhs_hifi_set_parallel(parallel,split_range,&parallel_calls));

    pcm_capture whole={0}, chunked={0}, after_gap={0};
    feed_vhs(serial,rf,NULL,count,&whole,false);
    feed_vhs(parallel,rf,NULL,count,&chunked,true);
    check_audible(&whole,6000,1);
    check_stereo_tones(&whole,900,1400);
    check_audible(&chunked,6000,1);
    CHECK(whole.status.input_samples == count && chunked.status.input_samples == count);
    CHECK(parallel_calls > 0 && gui_vhs_hifi_locked(parallel));
    compare_pcm(&whole,&chunked,2e-5f);

    after_gap.first_sample=count+79;
    feed_vhs(parallel,rf,NULL,count,&after_gap,true);
    check_audible(&after_gap,6000,2);
    CHECK(after_gap.status.input_samples == count);
    compare_pcm(&chunked,&after_gap,0);

    gui_vhs_hifi_destroy(serial);
    gui_vhs_hifi_destroy(parallel);
    free(rf);
}

static void test_vhs_iq(void) {
    const unsigned rate=1024000;
    const size_t count=rate/8;
    float *i=sample_buffer(count), *q=sample_buffer(count);
    for (size_t n=0; n<count; ++n) {
        double t=(double)n/rate;
        double left=modulated_phase(t,-200000,700,24000);
        double right=modulated_phase(t,200000,1500,31000);
        i[n]=(float)(.23*cos(left)+.24*cos(right));
        q[n]=(float)(.23*sin(left)+.24*sin(right));
    }

    CHECK(gui_vhs_hifi_iq_supported(GUI_RF_NTSC,rate,1500000));
    gui_vhs_hifi_decoder_t *decoder=gui_vhs_hifi_create_iq(GUI_RF_NTSC,rate,1500000);
    CHECK(decoder);
    pcm_capture whole={0}, chunked={0};
    feed_vhs(decoder,i,q,count,&whole,false);
    gui_vhs_hifi_reset(decoder);
    CHECK(!gui_vhs_hifi_locked(decoder));
    feed_vhs(decoder,i,q,count,&chunked,true);
    check_audible(&whole,6000,1);
    check_stereo_tones(&whole,700,1500);
    check_audible(&chunked,6000,2);
    compare_pcm(&whole,&chunked,0);

    gui_vhs_hifi_destroy(decoder);
    free(i);
    free(q);
}

typedef struct {
    void (*job)(void *);
    void *arg;
    unsigned calls;
} queued_lane;

static void queue_lane(void *context, void (*job)(void *), void *arg) {
    queued_lane *lane=context;
    CHECK(!lane->job && job);
    lane->job=job;
    lane->arg=arg;
}

static void drain_lane(void *context) {
    queued_lane *lane=context;
    CHECK(lane->job);
    lane->job(lane->arg);
    lane->job=NULL;
    lane->arg=NULL;
    ++lane->calls;
}

static void feed_beta(gui_beta_hifi_decoder_t *decoder, const float *rf, size_t count,
                      pcm_capture *capture, bool chunked) {
    for (size_t offset=0, chunk=0; offset<count; ++chunk) {
        size_t length=chunked ? chunk_length(chunk,count-offset) : count;
        gui_beta_hifi_process(decoder,rf+offset,length,capture->first_sample+offset,capture_pcm,capture);
        offset += length;
    }
}

static void test_beta_rf(void) {
    const unsigned rate=GUI_BETA_HIFI_INPUT_RATE_HZ;
    const size_t count=rate*2/5;
    const double carriers[]={87.75,97.25,106.75,116.25};
    float *rf=sample_buffer(count);
    for (size_t n=0; n<count; ++n) {
        double t=(double)n/rate;
        int head=(int)(t*(60000.0/1001)) & 1;
        double left=modulated_phase(t,carriers[head]*(15750000.0/1001),700,27000);
        double right=modulated_phase(t,carriers[head+2]*(15750000.0/1001),1400,30000);
        rf[n]=(float)(.26*cos(left)+.21*cos(right));
    }

    gui_beta_hifi_decoder_t *serial=gui_beta_hifi_create();
    gui_beta_hifi_decoder_t *parallel=gui_beta_hifi_create();
    CHECK(serial && parallel);
    gui_beta_hifi_iq_kernel_t selected=gui_beta_hifi_get_iq_kernel(parallel);
    CHECK(gui_beta_hifi_set_iq_kernel(parallel,selected));
    queued_lane lane={0};
    CHECK(gui_beta_hifi_set_runner(parallel,(gui_rf_lane_runner_t){queue_lane,drain_lane,&lane}));

    pcm_capture whole={0}, chunked={0}, after_gap={0};
    feed_beta(serial,rf,count,&whole,false);
    feed_beta(parallel,rf,count,&chunked,true);
    check_audible(&whole,19200,1);
    check_stereo_tones(&whole,700,1400);
    check_audible(&chunked,19200,1);
    CHECK(whole.status.head_switches > 12 && whole.status.dropouts > 0);
    CHECK(lane.calls > 0 && !lane.job);
    gui_beta_hifi_status_t final;
    gui_beta_hifi_get_status(parallel,&final);
    CHECK(final.input_samples == count && final.pcm_frames == chunked.count);
    compare_pcm(&whole,&chunked,2e-5f);

    after_gap.first_sample=count+101;
    size_t calls_before_gap=lane.calls;
    feed_beta(parallel,rf,count,&after_gap,true);
    CHECK(lane.calls > calls_before_gap && !lane.job);
    check_audible(&after_gap,19200,2);
    CHECK(gui_beta_hifi_get_iq_kernel(parallel) == selected);
    compare_pcm(&chunked,&after_gap,0);
    CHECK(!gui_beta_hifi_set_iq_kernel(parallel,GUI_BETA_HIFI_IQ_SCALAR));

    uint32_t invalid_bits=UINT32_C(0x7fc00000);
    float invalid;
    memcpy(&invalid,&invalid_bits,sizeof(invalid));
    gui_beta_hifi_process(parallel,&invalid,1,after_gap.first_sample+count,NULL,NULL);
    gui_beta_hifi_get_status(parallel,&final);
    CHECK(!final.locked);
    CHECK(final.resets == 2);
    CHECK(final.input_samples == count + 1 && final.pcm_frames == after_gap.count);
    CHECK(strcmp(final.reason,"Invalid RF sample; muted") == 0);

    // A nonfinite sample well past the prefix forces the slow path for the whole block.
    float invalid_block[193]={0};
    invalid_bits=UINT32_C(0x7f800000);
    memcpy(&invalid_block[185],&invalid_bits,sizeof(invalid_bits));
    gui_beta_hifi_process(serial,invalid_block,193,count,NULL,NULL);
    gui_beta_hifi_get_status(serial,&final);
    CHECK(!final.locked);
    CHECK(final.resets == 1 && final.input_samples == count + 193);
    CHECK(strcmp(final.reason,"Invalid RF sample; muted") == 0);

    gui_beta_hifi_reset(parallel);
    gui_beta_hifi_get_status(parallel,&final);
    CHECK(!final.locked && final.resets == 3);
    CHECK(final.input_samples == 0 && final.pcm_frames == 0);
    CHECK(final.head_switches == 0 && final.dropouts == 0);
    CHECK(gui_beta_hifi_get_iq_kernel(parallel) == selected);
    size_t calls_before_reset_input=lane.calls;
    gui_beta_hifi_process(parallel,rf,16384,0,NULL,NULL);
    CHECK(lane.calls > calls_before_reset_input && !lane.job);

    gui_beta_hifi_destroy(serial);
    gui_beta_hifi_destroy(parallel);
    free(rf);
}

int main(void) {
    test_vhs_rf();
    test_vhs_iq();
    test_beta_rf();
    return 0;
}
