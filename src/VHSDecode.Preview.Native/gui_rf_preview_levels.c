#include "gui_rf_preview_internal.h"
#include <stdio.h>

#define RF_LEVEL_POINTS 2048
#define RF_LEVEL_PULSES 256

/* Beta's two video modulations need different nominal FM levels. A mismatched
 * profile can put the initial slicer below every sync tip, before ordinary
 * H-based level tracking has any chance to run. This bounded acquisition path
 * only reads the existing working-rate rings after field progress stops. It
 * never changes RF filters, profile, pulse classes or field acceptance rules. */
float rf_level_quantile(float *values,int count,int target) {
    int left=0,right=count-1;
    while(left<right) {
        float pivot=values[left+(right-left)/2];
        int i=left,j=right;
        do {
            while(i<=right && values[i]<pivot) i++;
            while(j>=left && values[j]>pivot) j--;
            if(i<=j) {
                float swap=values[i];values[i]=values[j];values[j]=swap;
                i++;j--;
            }
        } while(i<=j);
        if(target<=j) right=j;
        else if(target>=i) left=i;
        else break;
    }
    return values[target];
}

static bool rf_level_measure(const gui_rf_decoder_t *d,uint64_t first,
                             uint64_t last,double threshold,
                             double *sync_level,double *blank_level) {
    float tips[RF_LEVEL_PULSES],porches[RF_LEVEL_PULSES],powers[RF_LEVEL_PULSES];
    double nominal=d->p.line_us*5.0;
    uint64_t fall=0,previous_fall=0;
    int count=0,regular=0,run=0,longest=0;
    bool low=d->sync[first&RF_RING_MASK]<threshold,have_fall=false;
    /* Leave the whole back porch available for each candidate H pulse. */
    for(uint64_t at=first+1;at+48<=last;++at) {
        float value=d->sync[at&RF_RING_MASK];
        if(!rf_level_finite(value)) return false;
        bool next_low=value<threshold;
        if(next_low && !low) {fall=at;have_fall=true;}
        else if(!next_low && low && have_fall) {
            double width=(at-fall)/5.0;
            if(width>=3.5 && width<=8.0) {
                if(count==RF_LEVEL_PULSES) return false;
                if(count && fabs((double)(fall-previous_fall)-nominal)<nominal*.12) {
                    regular++;run++;
                } else run=1;
                if(run>longest) longest=run;
                previous_fall=fall;
                double tip=0,porch=0,power=0;
                double origin=(double)fall+d->sync_luma_delay-d->sync_delay;
                for(int n=0;n<9;++n) {
                    tip+=rf_read(d,d->sync_luma,origin+8.5+n);
                    power+=rf_read(d,d->envelope,origin+8.5+n);
                }
                for(int n=0;n<4;++n) porch+=rf_read(d,d->sync_luma,origin+41.5+n);
                tips[count]=(float)(tip/9);porches[count]=(float)(porch/4);
                powers[count]=(float)(power/9);
                if(!rf_level_finite(tips[count]) || !rf_level_finite(porches[count])
                    || !rf_level_finite(powers[count])) return false;
                count++;
            }
            have_fall=false;
        }
        low=next_low;
    }
    /* A few chance noise crossings must not accumulate into a healthy H flag.
     * Require a dense, locally continuous line grid within this single window. */
    if(count<64 || longest<24 || regular*10<(count-1)*7) return false;
    double tip=rf_level_quantile(tips,count,count/2);
    double porch=rf_level_quantile(porches,count,count/2);
    double span=porch-tip,nominal_span=d->p.blank_hz-d->p.sync_hz;
    if(tip<=d->fm_center-1750000.0 || porch>=d->fm_center+1750000.0
        || span<nominal_span*.35 || span>nominal_span*2.5
        || tip>=threshold || porch<=threshold
        || rf_level_quantile(powers,count,count/2)<=1e-8f) return false;
    double tip_spread=rf_level_quantile(tips,count,count*9/10)
                      -rf_level_quantile(tips,count,count/10);
    double porch_spread=rf_level_quantile(porches,count,count*9/10)
                        -rf_level_quantile(porches,count,count/10);
    if(tip_spread>span*.8 || porch_spread>span*.8) return false;
    *sync_level=tip;*blank_level=porch;
    return true;
}

/* SuperBeta recordings do not necessarily reach the nominal FM endpoints.
 * A correct H slicer alone cannot fix the display's independent black/IRE
 * mapping. Calibrate only when an actual field has passed its geometry check;
 * robust measured H tips and porches provide -40/0 IRE without picture extrema.
 * Keep the resulting affine mapping until loss/reacquisition, so fades, noisy
 * individual porches and ordinary picture changes cannot pump brightness. */
void rf_prepare_display_levels(gui_rf_decoder_t *d) {
    if((d->profile!=GUI_RF_PROFILE_NTSC_SUPERBETA &&
        d->profile!=GUI_RF_PROFILE_NTSC_SUPERBETA_HIFI &&
        d->profile!=GUI_RF_PROFILE_NTSC_ED_BETA && !rf_secam_fm(d)) ||
        d->display_levels_valid || !d->have_low ||
        d->low_last<d->display_level_search_after) return;
    uint64_t window=(uint64_t)(d->p.line_us*5.0*192.0);
    if(d->low_last-d->low_first<window) return;
    d->display_level_search_after=d->low_last+RF_LEVEL_GRACE;
    double tip,blank;
    if(!rf_level_measure(d,d->low_last-window,d->low_last,
                         (d->sync_est+d->blank_est)*.5,&tip,&blank)) return;
    double sync_ire=rf_secam_fm(d) ? (d->p.blank_hz-d->p.sync_hz)/d->p.hz_ire : 40.0;
    double hz_ire=(blank-tip)/sync_ire;
    /* Acquisition permits a wider slicer range than a trustworthy display
     * gain. Reject improbable scale changes instead of magnifying noise. */
    if(hz_ire<d->p.hz_ire*.5 || hz_ire>d->p.hz_ire*1.75) return;
    d->display_blank_hz=blank*d->luma_wow;
    d->display_hz_ire=hz_ire*d->luma_wow;
    d->display_levels_valid=true;
    d->display_level_search_after=0;
}

void rf_acquire_beta_levels(gui_rf_decoder_t *d) {
    if((!d->p.beta_rotation && !rf_secam_fm(d)) || !d->have_low || d->low_last<d->level_search_after) return;
    /* Healthy fields take the original path, including its exact level updates.
     * A stale H lock alone is insufficient: H-only input has no field progress. */
    if(d->status.fields_decoded && d->low_last>=d->last_level_field
        && d->low_last-d->last_level_field<RF_LEVEL_GRACE) return;
    uint64_t window=(uint64_t)(d->p.line_us*5.0*192.0);
    if(d->low_last-d->low_first<window) return;
    d->level_search_after=d->low_last+RF_LEVEL_GRACE;
    uint64_t first=d->low_last-window;
    float samples[RF_LEVEL_POINTS];
    for(int n=0;n<RF_LEVEL_POINTS;++n) {
        uint64_t at=first+window*(uint64_t)n/RF_LEVEL_POINTS;
        samples[n]=d->sync[at&RF_RING_MASK];
        if(!rf_level_finite(samples[n])) return;
    }
    double low=rf_level_quantile(samples,RF_LEVEL_POINTS,RF_LEVEL_POINTS/20);
    double high=rf_level_quantile(samples,RF_LEVEL_POINTS,RF_LEVEL_POINTS/4);
    if(high-low<(d->p.blank_hz-d->p.sync_hz)*.2) return;
    /* Bright pictures can raise the upper quantile above the actual porch.
     * Treat quantiles only as brackets; measured H tip/porch must validate it. */
    const double fractions[]={.5,.25,.125,.75};
    for(size_t n=0;n<sizeof(fractions)/sizeof(fractions[0]);++n) {
        double sync_level,blank_level;
        if(!rf_level_measure(d,first,d->low_last,low+(high-low)*fractions[n],
                              &sync_level,&blank_level)) continue;
        if(!rf_level_measure(d,first,d->low_last,(sync_level+blank_level)*.5,
                              &sync_level,&blank_level)) continue;
        /* No old pulse, partial field or line anchor survives a slicer change.
         * The ordinary state machine must validate future alternating fields. */
        rf_reacquire_sync(d);
        d->sync_est=d->sync_anchor=sync_level;
        d->blank_est=d->blank_anchor=blank_level;
        d->pulses.previous_sync=d->sync_y;
        snprintf(d->status.reason,sizeof(d->status.reason),"%s RF levels acquired; waiting for field sync",
                 rf_secam_fm(d) ? "SECAM" : "Beta");
        return;
    }
}
