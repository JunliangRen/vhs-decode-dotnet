/* Capture-local carrier calibration and ordered NTSC Beta HiFi recovery. GPL-3.0-or-later. */
#include "gui_beta_hifi_private.h"

#include <math.h>
#include <stdio.h>

void gui_beta_hifi_set_reason(gui_beta_hifi_decoder_t *d,const char *reason) {
    snprintf(d->stream.status.reason,sizeof(d->stream.status.reason),"%s",reason);
}

void gui_beta_hifi_unlock(gui_beta_hifi_decoder_t *d,const char *reason) {
    if(d->stream.status.locked) {
        gui_beta_hifi_pcm_reset(&d->stream.audio);
        d->stream.cal_count=d->stream.cal_next=0;
        d->stream.calibration_iq_start=d->stream.iq_count;
    }
    d->stream.status.locked=false;
    d->stream.gate=0;
    gui_beta_hifi_set_reason(d,reason);
}

static double beta_quantile(double *values,int count,double fraction) {
    if(count<1) return 0;
    /* Bounded 300-point insertion sort needs no implementation-dependent
     * qsort scratch allocation on the processing thread. */
    for(int i=1;i<count;i++) {
        double value=values[i];int j=i;
        while(j>0 && values[j-1]>value) {values[j]=values[j-1];j--;}
        values[j]=value;
    }
    double pos=(count-1)*fraction;
    int lo=(int)pos,hi=lo+1<count ? lo+1 : lo;
    return values[lo]+(values[hi]-values[lo])*(pos-lo);
}

/* A rolling acquisition window can straddle a programme/head-level change
 * even while the live head detector still follows regular, usable RF. An
 * invalid refresh must retain the last verified calibration; the independent
 * live cadence and active-carrier loss guards decide when a lock is lost. */
static void beta_calibrate(gui_beta_hifi_decoder_t *d) {
    if(d->stream.cal_count<250 || d->stream.iq_count-d->stream.calibration_iq_start<125000) return;
    double values[BETA_CAL_POINTS],p10,p90;
    for(int i=0;i<d->stream.cal_count;i++) values[i]=d->stream.calibration[i][4];
    p10=beta_quantile(values,d->stream.cal_count,.1);
    p90=beta_quantile(values,d->stream.cal_count,.9);
    if(p90-p10<=10) {
        if(!d->stream.status.locked)
            gui_beta_hifi_unlock(d,"Waiting for alternating NTSC Beta HiFi carriers");
        return;
    }
    double midpoint=(p10+p90)/2,references[4];
    /* Learn the capture's response imbalance before identifying heads. Both
     * physical head states can lie on the same side of zero dominance.
     * Reclassify this ordered 1 ms window with the newly measured midpoint;
     * using the provisional live detector here would deadlock calibration. */
    int oldest=(d->stream.cal_next+BETA_CAL_POINTS-d->stream.cal_count)%BETA_CAL_POINTS;
    int previous_head=0,last_edge=-1,window_switches=0,regular_switches=0;
    for(int i=0;i<d->stream.cal_count;i++) {
        double centered=d->stream.calibration[(oldest+i)%BETA_CAL_POINTS][4]-midpoint;
        int current=centered>=3 ? 1 : centered<=-3 ? -1 : 0;
        if(!current) continue;
        if(previous_head && current!=previous_head) {
            if(last_edge>=0 && fabs((i-last_edge)*500.0/BETA_FIELD_IQ-1)<=.2)
                regular_switches++;
            last_edge=i;window_switches++;
        }
        previous_head=current;
    }
    if(window_switches<8 || regular_switches*10<(window_switches-1)*7) {
        if(!d->stream.status.locked)
            gui_beta_hifi_unlock(d,"Waiting for regular NTSC Beta HiFi head cadence");
        return;
    }
    for(int branch=0;branch<4;branch++) {
        int active=0;
        bool group_a=(branch&1)==0;
        for(int i=0;i<d->stream.cal_count;i++) {
            double dom=d->stream.calibration[i][4]-midpoint;
            if((group_a && dom>3) || (!group_a && dom<-3))
                values[active++]=d->stream.calibration[i][branch];
        }
        references[branch]=beta_quantile(values,active,.9);
        if(active<40 || references[branch]<fmax(1e-20,d->stream.input_power*1e-7)) {
            if(!d->stream.status.locked)
                gui_beta_hifi_unlock(d,"Missing NTSC Beta HiFi carrier");
            return;
        }
        /* Do not require this carrier to be stronger than its other-head
         * residual. Actual Beta captures can have much weaker head B RF,
         * while B-frequency residuals on head A are stronger than head B's
         * programme. The reference .NET decoder calibrates each active
         * carrier independently after joint dominance/cadence classification. */
    }
    /* Commit the candidate as a whole only after every acquisition check. */
    d->stream.midpoint=midpoint;
    for(int i=0;i<4;i++) d->stream.carrier[i].reference=references[i];
    if(!d->stream.status.locked) {
        d->stream.bad_count=0;
        gui_beta_hifi_pcm_reset(&d->stream.audio);
        d->stream.head=previous_head;
        d->stream.have_head=true;
        d->stream.candidate_head=previous_head;d->stream.candidate_run=0;
        /* iq_count already includes this observation; switch timestamps and
         * the same-sample cadence check use its zero-based IQ index. */
        d->stream.last_switch=d->stream.last_good_switch=d->stream.iq_count-1
                             -(uint64_t)(d->stream.cal_count-1-last_edge)*500;
    }
    d->stream.status.locked=true;
    gui_beta_hifi_set_reason(d,"NTSC Beta HiFi locked");
}

/* 192 us lookahead retains both valid anchors of the upstream <=80 us
 * repair case. It never substitutes the other audio channel. A longer loss
 * is silent; importantly, a contaminated endpoint is never an anchor. */
static double beta_repair_sample(gui_beta_hifi_decoder_t *d,int channel,
                                  double value,bool valid,uint64_t index) {
    beta_repair_t *r=&d->stream.repair[channel];
    size_t slot=(size_t)(index%BETA_REPAIR_DELAY);
    r->pending[slot]=valid ? value : 0;
    r->invalid[slot]=!valid;
    if(!valid) {
        if(r->bad_run==0) d->stream.status.dropouts++;
        if(r->bad_run<BETA_REPAIR_DELAY) r->bad_run++;
    } else {
        if(r->bad_run>0 && r->bad_run<=40 && r->previous_valid) {
            for(int i=0;i<r->bad_run;i++) {
                uint64_t at=index-(uint64_t)r->bad_run+(uint64_t)i;
                double weight=(i+1.0)/(r->bad_run+1);
                r->pending[at%BETA_REPAIR_DELAY]=r->previous_good*(1-weight)+value*weight;
                r->invalid[at%BETA_REPAIR_DELAY]=false;
            }
        }
        r->bad_run=0;r->previous_good=value;r->previous_valid=true;
    }
    if(r->bad_run>40) r->previous_valid=false;
    if(index<BETA_REPAIR_DELAY-1) return 0;
    size_t emit=(size_t)((index+1)%BETA_REPAIR_DELAY);
    return r->invalid[emit] ? 0 : r->pending[emit];
}

void gui_beta_hifi_recover_iq(gui_beta_hifi_decoder_t *d,double real[4],double imaginary[4],
                     double power[4],
                     uint64_t end_sample,gui_beta_hifi_pcm_callback_t callback,
                     void *context) {
    uint64_t index=d->stream.iq_count++;
    double dominance=5/log(10.0)*(log(fmax(power[0],1e-30))+log(fmax(power[2],1e-30))
                         -log(fmax(power[1],1e-30))-log(fmax(power[3],1e-30)));
    double centered=dominance-d->stream.midpoint;
    int candidate=centered>=3 ? 1 : centered<=-3 ? -1 : 0;
    if(candidate && candidate==d->stream.candidate_head) {
        /* Only the qualification threshold matters; bound long single-head RF. */
        if(d->stream.candidate_run<75) d->stream.candidate_run++;
    }
    else {d->stream.candidate_head=candidate;d->stream.candidate_run=candidate ? 1 : 0;}
    bool switched=false;
    if(d->stream.candidate_run>=75 && (!d->stream.have_head || candidate!=d->stream.head)) {
        if(!d->stream.have_head || index-d->stream.last_switch>(uint64_t)(.5*BETA_FIELD_IQ)) {
            if(d->stream.have_head) {
                double period=(double)(index-d->stream.last_switch);
                d->stream.status.head_switches++;
                if(fabs(period/BETA_FIELD_IQ-1)<=.2) {
                    d->stream.last_good_switch=index;
                }
                switched=true;
            }
            d->stream.last_switch=index;d->stream.head=candidate;d->stream.have_head=true;
        }
    }
    if(++d->stream.cal_phase==500) {
        d->stream.cal_phase=0;
        for(int branch=0;branch<4;branch++) d->stream.calibration[d->stream.cal_next][branch]=power[branch];
        d->stream.calibration[d->stream.cal_next][4]=dominance;
        d->stream.cal_next=(d->stream.cal_next+1)%BETA_CAL_POINTS;
        if(d->stream.cal_count<BETA_CAL_POINTS) d->stream.cal_count++;
        if(d->stream.cal_count>=250 && d->stream.cal_next%50==0) beta_calibrate(d);
    }
    if(d->stream.status.locked && index-d->stream.last_good_switch>25000)
        gui_beta_hifi_unlock(d,"Beta HiFi head cadence lost; muted");
    /* Power tracking and calibration can select a different head on this very
     * sample. Demodulate its two carriers only after that decision, retaining
     * all four previous IQ samples so a newly selected head has no phase gap.
     * The inactive pair's atan2 results were never consumed by the audio path. */
    double frequency[4]={0,0,0,0};
    for(int channel=0;channel<2;channel++) {
        int branch=2*channel+(d->stream.head>0 ? 0 : 1);
        beta_carrier_t *c=&d->stream.carrier[branch];
        double re=real[branch],im=imaginary[branch];
        frequency[branch]=c->previous ? atan2(im*c->prev_re-re*c->prev_im,
                              re*c->prev_re+im*c->prev_im)*(BETA_IQ_RATE/(2*BETA_PI)) : 0;
    }
    for(int branch=0;branch<4;branch++) {
        beta_carrier_t *c=&d->stream.carrier[branch];
        c->prev_re=real[branch];c->prev_im=imaginary[branch];c->previous=true;
    }
    double audio[2];bool pair_valid=true;
    for(int channel=0;channel<2;channel++) {
        int branch=2*channel+(d->stream.head>0 ? 0 : 1);
        bool valid=d->stream.status.locked && d->stream.have_head && !switched
                    && beta_finite(frequency[branch]) && fabs(frequency[branch])<=112500
                    && power[branch]>d->stream.carrier[branch].reference*.003981071705534973;
        if(!valid) pair_valid=false;
        audio[channel]=beta_repair_sample(d,channel,frequency[branch],valid,index);
        for(int k=0;k<3;k++) audio[channel]=beta_filter(&d->stream.audio_low[channel][k],audio[channel]);
        audio[channel]=beta_filter(&d->stream.audio_high[channel],audio[channel])*(.5/75000);
    }
    if(!pair_valid) {if(d->stream.bad_count<10000) d->stream.bad_count++;}
    else d->stream.bad_count=0;
    if(d->stream.status.locked && d->stream.bad_count>=5000)
        gui_beta_hifi_unlock(d,"Beta HiFi carrier RF lost; muted");
    gui_beta_hifi_pcm_resample(d,audio[0],audio[1],end_sample,callback,context);
}
