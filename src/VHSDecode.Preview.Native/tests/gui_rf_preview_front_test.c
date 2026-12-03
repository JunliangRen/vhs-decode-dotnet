/* Native RF front-end, clock and workspace contracts. */
#include "gui_rf_preview_frontend.h"
#include <stdio.h>
#include <stdlib.h>

#define CHECK(condition) do { \
    if (!(condition)) { \
        fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #condition); \
        exit(EXIT_FAILURE); \
    } \
} while (0)

enum { TEST_RF_SAMPLES = 3 * RF_TAPE_FRONT_CHUNK + 45 };

static uint64_t first_video_sample(uint64_t first) {
    return first/4u+(first%4u!=0u);
}

static uint64_t last_video_sample(uint64_t first, size_t count) {
    return (first+count-1u)/4u;
}

static void check_clock(const gui_rf_decoder_t *d, uint64_t first, size_t count) {
    uint64_t start=first_video_sample(first), stop=last_video_sample(first,count);
    CHECK(d->have_raw && d->next_raw==first+count);
    CHECK(d->have_low==(start<=stop));
    if (start<=stop) {
        CHECK(d->low_first==start);
        CHECK(d->low_last==stop);
    }
}

static void compare_rings(const gui_rf_decoder_t *whole, const gui_rf_decoder_t *other) {
    CHECK(whole->have_low && other->have_low);
    CHECK(whole->low_first==other->low_first && whole->low_last==other->low_last);
    CHECK(whole->next_raw==other->next_raw);
    const float *planes1[]={whole->luma,whole->sync,whole->sync_luma,whole->ci,whole->cq,
                           whole->envelope,whole->secam_fm,whole->mesecam_i,whole->mesecam_q};
    const float *planes2[]={other->luma,other->sync,other->sync_luma,other->ci,other->cq,
                           other->envelope,other->secam_fm,other->mesecam_i,other->mesecam_q};
    bool has_signal=false;
    for (uint64_t n=whole->low_first;n<=whole->low_last;n++) {
        size_t at=(size_t)(n&RF_RING_MASK);
        for (size_t plane=0;plane<sizeof(planes1)/sizeof(*planes1);plane++) {
            if (memcmp(&planes1[plane][at],&planes2[plane][at],sizeof(float))!=0) {
                fprintf(stderr,"Profile %d CVBS %d plane %zu at %llu: %.9g vs %.9g\n",
                        whole->profile,whole->cvbs_mode,plane,(unsigned long long)n,
                        planes1[plane][at],planes2[plane][at]);
                exit(EXIT_FAILURE);
            }
        }
        has_signal |= fabsf(whole->luma[at])>1.0f;
    }
    CHECK(has_signal);
}

static void feed_fragmented(gui_rf_decoder_t *d, const float *samples, size_t count, uint64_t first) {
    static const size_t sizes[]={1,3,7,128,9,1023,8192,16379,37,701};
    for (size_t offset=0, i=0;offset<count;i++) {
        size_t take=sizes[i%(sizeof(sizes)/sizeof(*sizes))];
        if (take>count-offset) take=count-offset;
        gui_rf_decoder_process(d,samples+offset,take,first+offset,NULL,NULL);
        offset+=take;
    }
}

static void check_fragmented_profiles(const float *samples) {
    static const struct { gui_rf_profile_t profile; int cvbs; rf_video_path path; } configs[]={
        {GUI_RF_PROFILE_PAL_VHS,0,RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_NTSC_VHS,0,RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_PAL_SVHS,0,RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_NTSC_SVHS,0,RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_NTSC_ED_BETA,0,RF_VIDEO_FUSED_TAPE},
        {GUI_RF_PROFILE_NTSC_BETAMAX,0,GUI_RF_PACKED_IQ ? RF_VIDEO_FUSED_TAPE : RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_NTSC_BETAMAX_HIFI,0,GUI_RF_PACKED_IQ ? RF_VIDEO_PACKED_BETA : RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_PAL_BETAMAX,0,RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_NTSC_SUPERBETA,0,GUI_RF_PACKED_IQ ? RF_VIDEO_FUSED_TAPE : RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI,0,GUI_RF_PACKED_IQ ? RF_VIDEO_FUSED_TAPE : RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_SECAM_VHS,0,GUI_RF_PACKED_IQ ? RF_VIDEO_FUSED_TAPE : RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_MESECAM_VHS,0,GUI_RF_PACKED_IQ ? RF_VIDEO_FUSED_TAPE : RF_VIDEO_STAGED_TAPE},
        {GUI_RF_PROFILE_PAL_LASERDISC,0,RF_VIDEO_COMPOSITE},
        {GUI_RF_PROFILE_NTSC_LASERDISC,0,RF_VIDEO_COMPOSITE},
        {GUI_RF_PROFILE_PAL_LASERDISC,1,RF_VIDEO_COMPOSITE},
        {GUI_RF_PROFILE_PAL_LASERDISC,2,RF_VIDEO_COMPOSITE},
        {GUI_RF_PROFILE_NTSC_LASERDISC,1,RF_VIDEO_COMPOSITE},
        {GUI_RF_PROFILE_NTSC_LASERDISC,2,RF_VIDEO_COMPOSITE}
    };
    for (size_t mode=0;mode<sizeof(configs)/sizeof(*configs);mode++) {
        gui_rf_profile_t profile=configs[mode].profile;
        int cvbs=configs[mode].cvbs;
        gui_rf_decoder_t *whole=gui_rf_decoder_create_with_cvbs_mode(profile,cvbs);
        gui_rf_decoder_t *split=gui_rf_decoder_create_with_cvbs_mode(profile,cvbs);
        CHECK(whole && split && whole->video_path==configs[mode].path && split->video_path==configs[mode].path);
        for (uint64_t phase=0;phase<4;phase++) {
            uint64_t first=(UINT64_C(1)<<34)+phase;
            size_t count=TEST_RF_SAMPLES-(size_t)phase;
            gui_rf_decoder_reset_profile(whole,profile);
            gui_rf_decoder_reset_profile(split,profile);
            gui_rf_decoder_process(split,samples,0,first,NULL,NULL);
            CHECK(!split->have_raw && !split->have_low);
            gui_rf_decoder_process(whole,samples,count,first,NULL,NULL);
            feed_fragmented(split,samples,count,first);
            check_clock(whole,first,count);
            check_clock(split,first,count);
            compare_rings(whole,split);
        }
        gui_rf_decoder_destroy(split);
        gui_rf_decoder_destroy(whole);
    }
}

typedef struct {
    gui_rf_decoder_t *decoder;
    void (*job)(void *);
    void *arg, *last_arg;
    const float *input, *queued_samples;
    const float *last_planes, *prior_planes;
    uint64_t first, queued_start;
    size_t count, queued_count;
    unsigned starts, waits;
} deferred_lane;

static void collect_job(const deferred_lane *lane, void (*job)(void *), const void *arg,
    const float **samples, size_t *count, uint64_t *first, const float **planes) {
    if (job==rf_front_end_job) {
        const rf_planar_front_job *front=arg;
        CHECK(front->decoder==lane->decoder && front->plane_stride==lane->decoder->front.capacity);
        *samples=front->samples;
        *count=front->count;
        *first=front->first_sample;
        *planes=front->planes;
        return;
    }
#if GUI_RF_PACKED_IQ
    CHECK(job==rf_beta_hifi_front);
    const rf_beta_front_job *front=arg;
    CHECK(front->decoder==lane->decoder);
    *samples=front->samples;
    *count=front->count;
    *first=front->first;
    *planes=&front->iq[0][0];
#else
    CHECK(false);
#endif
}

static void start_lane(void *context, void (*job)(void *), void *arg) {
    deferred_lane *lane=context;
    CHECK(!lane->job && job && arg!=lane->last_arg && lane->starts==lane->waits);
    lane->job=job;
    lane->arg=arg;
    const float *planes=NULL;
    collect_job(lane,job,arg,&lane->queued_samples,&lane->queued_count,&lane->queued_start,&planes);
    size_t chunk=job==rf_front_end_job ? RF_TAPE_FRONT_CHUNK : 8192;
    size_t offset=(lane->starts+(job==rf_front_end_job ? 0u : 1u))*chunk;
    CHECK(lane->queued_start==lane->first+offset && lane->queued_samples==lane->input+offset);
    CHECK(offset<lane->count && lane->queued_count==(lane->count-offset<chunk ? lane->count-offset : chunk));
    CHECK(planes!=lane->last_planes && (!lane->prior_planes || planes==lane->prior_planes));
    lane->last_arg=arg;
    lane->prior_planes=lane->last_planes;
    lane->last_planes=planes;
    lane->starts++;
}

/* Execute the job only at the join, so a producer cannot accidentally be
 * read before it finishes even when the test machine has one CPU. */
static void wait_lane(void *context) {
    deferred_lane *lane=context;
    CHECK(lane->job && lane->waits+1==lane->starts);
    if (lane->queued_start==lane->first)
        CHECK(!lane->decoder->have_low);
    else {
        CHECK(lane->decoder->have_low);
        CHECK(lane->decoder->low_last==(lane->queued_start-1u)/4u);
    }
    const float *samples=NULL,*planes=NULL;
    size_t count=0;
    uint64_t first=0;
    collect_job(lane,lane->job,lane->arg,&samples,&count,&first,&planes);
    CHECK(samples==lane->queued_samples && count==lane->queued_count &&
          first==lane->queued_start && planes==lane->last_planes);
    lane->job(lane->arg);
    lane->job=NULL;
    lane->waits++;
}

static void check_runner(const float *samples, gui_rf_profile_t profile) {
    const size_t count=TEST_RF_SAMPLES;
    const uint64_t first=UINT64_C(1048579);
    gui_rf_decoder_t *worker=gui_rf_decoder_create_profile(profile);
    gui_rf_decoder_t *inline_decoder=gui_rf_decoder_create_profile(profile);
    CHECK(worker && inline_decoder);

    deferred_lane lane={.decoder=worker,.input=samples,.first=first,.count=count};
    deferred_lane other={.decoder=inline_decoder,.input=samples,.first=first,.count=count};
    gui_rf_lane_runner_t runner={start_lane,wait_lane,&lane};
    gui_rf_lane_runner_t inline_runner={start_lane,wait_lane,&other};
    gui_rf_decoder_set_lane_runner(worker,&runner);
    gui_rf_decoder_set_lane_runner(inline_decoder,&inline_runner);
    gui_rf_decoder_process(worker,samples,count,first,NULL,NULL);
    feed_fragmented(inline_decoder,samples,count,first);
    unsigned expected_worker_jobs=worker->video_path==RF_VIDEO_PACKED_BETA ? 6 : 4;
    CHECK(lane.starts==expected_worker_jobs && lane.waits==lane.starts && !lane.job);
    CHECK(other.starts==0 && other.waits==0 && !other.job);
    check_clock(worker,first,count);
    compare_rings(worker,inline_decoder);

    float *buffer=worker->front.buffer;
    size_t capacity=worker->front.capacity;
    CHECK(buffer && capacity);

    /* Source discontinuity resets the filter history and leaves the borrowed
     * runner/scratch configured. Timing is absolute even near ring wrap. */
    lane=(deferred_lane){.decoder=worker,.input=samples,.first=4u*RF_RING_SIZE-9u,.count=count};
    gui_rf_decoder_reset_profile(inline_decoder,profile);
    feed_fragmented(inline_decoder,samples,count,lane.first);
    gui_rf_decoder_process(worker,samples,count,lane.first,NULL,NULL);
    CHECK(lane.starts==expected_worker_jobs && lane.waits==lane.starts && !lane.job);
    CHECK(worker->front.buffer==buffer && worker->front.capacity==capacity);
    CHECK(worker->front.runner.context==&lane);
    check_clock(worker,lane.first,count);
    compare_rings(worker,inline_decoder);

    gui_rf_decoder_set_lane_runner(worker,NULL);
    CHECK(!worker->front.have_runner && worker->front.buffer==buffer);
    gui_rf_decoder_destroy(inline_decoder);
    gui_rf_decoder_destroy(worker);
}

static void check_staged_sample_bits(void) {
    static const uint32_t cases[]={
        0x00000000u,0x80000000u,0x00000001u,0x80000001u,
        0x007fffffu,0x807fffffu,0x00800000u,0x80800000u,
        0x3f812345u,0xbf812345u,0x7f7fffffu,0xff7fffffu,
        0x7f800000u,0xff800000u,0x7fc00000u,0xffc54321u,0x7f800001u
    };
    for (size_t i=0;i<sizeof(cases)/sizeof(*cases);++i) {
        float input;
        memcpy(&input,&cases[i],sizeof(input));
        float output=rf_front_sample_or_zero(&input);
        uint32_t bits;
        memcpy(&bits,&output,sizeof(bits));
        CHECK(bits==(i<12 ? cases[i] : 0u));
    }
}

static void check_staged_nonfinite_rf(void) {
    enum { length=65, stride=length/4+1 };
    float clean[length], malformed[length];
    for (int i=0;i<length;++i) clean[i]=(i-32)*0.015625f;
    clean[0]=clean[17]=clean[57]=0;
    memcpy(malformed,clean,sizeof(clean));
    uint32_t inf=UINT32_C(0x7f800000),nan=UINT32_C(0x7fc94321),negative_inf=UINT32_C(0xff800000);
    memcpy(&malformed[0],&inf,sizeof(inf));
    memcpy(&malformed[17],&nan,sizeof(nan));
    memcpy(&malformed[57],&negative_inf,sizeof(negative_inf));

    gui_rf_decoder_t *d1=gui_rf_decoder_create_profile(GUI_RF_PROFILE_PAL_VHS);
    gui_rf_decoder_t *d2=gui_rf_decoder_create_profile(GUI_RF_PROFILE_PAL_VHS);
    CHECK(d1 && d2);
    float expected[4*stride]={0},actual[4*stride]={0};
    rf_planar_front_job control={
        .decoder=d1,.samples=clean,.count=length,.first_sample=17,
        .planes=expected,.plane_stride=stride
    };
    rf_planar_front_job corrupt={
        .decoder=d2,.samples=malformed,.count=length,.first_sample=17,
        .planes=actual,.plane_stride=stride
    };
    rf_front_end_job(&control);
    rf_front_end_job(&corrupt);
    CHECK(control.produced==16 && corrupt.produced==control.produced);
    CHECK(control.first_video_sample==5 && corrupt.first_video_sample==control.first_video_sample);
    CHECK(memcmp(expected,actual,sizeof(expected))==0);
    gui_rf_decoder_destroy(d2);
    gui_rf_decoder_destroy(d1);
}

int main(void) {
    check_staged_sample_bits();
    check_staged_nonfinite_rf();
    float *samples=malloc(TEST_RF_SAMPLES*sizeof(*samples));
    CHECK(samples);
    for (size_t n=0;n<TEST_RF_SAMPLES;n++) {
        double phase=.13*(double)(n%101);
        double y=.4*cos((double)n*.43+phase);
        double c=.1*sin((double)n*.19);
        samples[n]=(float)(y+c);
    }
    check_fragmented_profiles(samples);
    check_runner(samples,GUI_RF_PROFILE_PAL_VHS);
    check_runner(samples,GUI_RF_PROFILE_NTSC_BETAMAX_HIFI);
    free(samples);
    return 0;
}
