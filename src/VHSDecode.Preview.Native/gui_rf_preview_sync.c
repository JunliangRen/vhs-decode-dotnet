#include "gui_rf_preview_internal.h"
#include "gui_rf_preview_session.h"

#include <stdio.h>

double rf_nearest_h(const gui_rf_decoder_t *d, double target, double radius,
                           bool *measured) {
    double best = radius, result = target;
    *measured = false;
    for (unsigned n=0; n<d->pulses.h_count; ++n) {
        unsigned idx = (d->pulses.h_head + RF_PULSE_SIZE - 1u - n) % RF_PULSE_SIZE;
        double pos = d->pulses.h_positions[idx];
        if (pos < target-radius) break;
        double distance = fabs(pos-target);
        if (distance < best) { best=distance; result=pos; *measured=true; }
    }
    return result;
}

void rf_color_loss(gui_rf_decoder_t *d, const char *reason) {
    if (d->status.color_locked) {
        d->status.color_losses++;
        snprintf(d->status.last_color_loss_reason,
                 sizeof(d->status.last_color_loss_reason),"%s",reason);
    }
    d->status.color_locked=false;
}

/* A stopped/unstable tape can leave the learned threshold outside a healthy
 * signal's sync-to-blank range. H edges cannot then update it back into range.
 * Discard acquisition history once on H loss, keeping source cursors, filters
 * and diagnostic counters continuous. The next frame needs two fresh fields. */
void rf_reacquire_sync(gui_rf_decoder_t *d) {
    rf_color_loss(d,"RF horizontal sync lost");
    d->status.h_locked=d->status.v_locked=false;
    d->sync_est=d->sync_anchor=d->p.sync_hz;
    d->blank_est=d->blank_anchor=d->p.blank_hz;
    d->period=d->p.line_us*5.0;
    d->pulses.good_h=0;d->pulses.last_h=d->pulses.previous_h=0.0;
    d->pulses.last_h_width=d->pulses.previous_h_width=0.0;
    d->pulses.h_head=d->pulses.h_count=0;
    d->pulses.h_width_avg=0.0;
    d->field_timing.pal_checked_field_start=0.0;
    d->pulses.in_pulse=false;d->pulses.last_kind=RF_PULSE_NONE;
    d->pulses.eq_run=d->pulses.v_run=d->pulses.candidate_v_run=0;
    d->pulses.have_short_broad=d->pulses.have_split_broad=false;
    d->pulses.split_follow_count=0;
    d->field_timing.cvbs_pending_candidate_start=0;
    d->ready_fields=0;d->field_timing.have_field=false;
    d->have_luma_wow=false;d->luma_wow=1.0;
    d->display_levels_valid=false;
    d->secam_have_ident=false;d->secam_ident_streak=d->secam_ident_age=0;
    d->display_level_search_after=0;
    snprintf(d->status.reason,sizeof(d->status.reason),"RF sync lost");
}

void rf_reject_field(gui_rf_decoder_t *d, rf_reject_t cause, const char *reason) {
    d->status.fields_rejected++;
    if (cause==RF_REJECT_CADENCE) d->status.reject_cadence++;
    else if (cause==RF_REJECT_PARITY) d->status.reject_parity++;
    else d->status.reject_line_map++;
    snprintf(d->status.last_reject_reason,sizeof(d->status.last_reject_reason),"%s",reason);
    snprintf(d->status.reason,sizeof(d->status.reason),"%s",reason);
    rf_color_loss(d,reason);
    d->status.v_locked=false;
    d->display_levels_valid=false;
    d->display_level_search_after=0;
}

static void rf_commit_pulse_mode(gui_rf_decoder_t *d, double start, double end,
                                gui_rf_frame_callback_t callback, void *context,
                                bool allow_recovery) {
    double us=(end-start)/5.0, spacing=start-d->pulses.last_pulse;
    double nominal=d->p.line_us*5.0;
    rf_pulse_kind_t kind=RF_PULSE_NONE;
    /* A broadened equalizer within a measured PAL Beta pre-EQ train can
     * reach the lower edge of H width. Keep its half-line slot and the
     * preceding real H reference. Vertical lock still requires broad pulses. */
    bool beta_equalizer=d->profile==GUI_RF_PROFILE_PAL_BETAMAX &&
        us>=3.5 && us<=3.8 && d->pulses.last_kind==RF_PULSE_EQ &&
        d->pulses.eq_run>=2 && d->pulses.eq_run<d->p.eq_count &&
        fabs(spacing-nominal*.5)<nominal*.08;
    if ((us>=1.0 && us<3.5) || beta_equalizer) kind=RF_PULSE_EQ;
    else if (us>=3.5 && us<=8.0) kind=RF_PULSE_H;
    else if (us>=19.0 && us<=36.0) kind=RF_PULSE_V;
    /* Only the first broad slot after a real EQ train may be reconstructed.
     * Some tapes split it into 19..20 us + an EQ tail, or 13..18 us + an H
     * tail. Both low pieces must fit one half-line and their total span must
     * still meet the ordinary broad width. No global pulse class changes.
     * Defer subsequent broad pulses until their cadence confirms the split;
     * an interruption replays the original tail and all deferred pulses. */
    if (allow_recovery && d->pulses.have_short_broad) {
        d->pulses.have_short_broad=false;
        double span=(end-d->pulses.short_broad_start)/5.0;
        if ((kind==RF_PULSE_EQ || kind==RF_PULSE_H)
            && start-d->pulses.short_broad_end<=nominal*.12
            && end-d->pulses.short_broad_start<=nominal*.5 && span>=19.0 && span<=36.0) {
            d->pulses.have_split_broad=true; d->pulses.split_broad_weak=true;
            d->pulses.split_broad_start=d->pulses.short_broad_start;
            d->pulses.split_tail_start=start; d->pulses.split_tail_end=end; d->pulses.split_follow_count=0;
            return;
        }
    }
    if (kind==RF_PULSE_NONE) {
        if (allow_recovery && !d->pulses.have_split_broad && d->pulses.last_kind==RF_PULSE_EQ
            && d->pulses.eq_run>=3 && d->pulses.last_h>0.0 && d->pulses.first_eq-d->pulses.last_h<=nominal*2.1
            && fabs(spacing-nominal*.5)<nominal*.12 && us>=13.0 && us<19.0) {
            d->pulses.have_short_broad=true;d->pulses.short_broad_start=start;d->pulses.short_broad_end=end;
        }
        return;
    }
    if (allow_recovery && d->pulses.have_split_broad) {
        int count=d->pulses.split_follow_count;
        double previous=count ? d->pulses.split_follow_start[count-1] : d->pulses.split_broad_start;
        if (kind==RF_PULSE_V && fabs(start-previous-nominal*.5)<nominal*.12) {
            d->pulses.split_follow_start[count]=start;d->pulses.split_follow_end[count]=end;
            d->pulses.split_follow_count=++count;
            int needed=d->pulses.split_broad_weak ? 3 : 2;
            if (count<needed) return;
            d->pulses.have_split_broad=false;
            if (d->pulses.split_broad_weak) {
                /* The uncertain first piece never counts as a broad pulse:
                 * three following complete broad pulses prove the EQ origin. */
                d->pulses.last_kind=RF_PULSE_V;d->pulses.last_pulse=d->pulses.split_broad_start;
                d->pulses.v_run=0;d->pulses.candidate_v_run=0;
            }
            for (int i=0; i<count; ++i)
                rf_commit_pulse_mode(d,d->pulses.split_follow_start[i],d->pulses.split_follow_end[i],callback,context,false);
            return;
        }
        d->pulses.have_split_broad=false;
        rf_commit_pulse_mode(d,d->pulses.split_tail_start,d->pulses.split_tail_end,callback,context,false);
        for (int i=0; i<count; ++i)
            rf_commit_pulse_mode(d,d->pulses.split_follow_start[i],d->pulses.split_follow_end[i],callback,context,false);
        spacing=start-d->pulses.last_pulse;
    }
    double combined=(end-d->pulses.last_pulse)/5.0;
    if (allow_recovery && (kind==RF_PULSE_EQ || kind==RF_PULSE_H)
        && d->pulses.last_kind==RF_PULSE_V && d->pulses.v_run==1 && d->pulses.eq_run>=3
        && d->pulses.last_pulse==d->pulses.first_v
        && start-d->pulses.last_pulse_end<=nominal*.12 && end-d->pulses.last_pulse<=nominal*.5
        && combined>=19.0 && combined<=36.0) {
        d->pulses.have_split_broad=true;d->pulses.split_broad_weak=false;d->pulses.split_broad_start=d->pulses.last_pulse;
        d->pulses.split_tail_start=start;d->pulses.split_tail_end=end;d->pulses.split_follow_count=0;
        return;
    }
    /* Threshold ripple during a real EQ train can insert a narrow pulse a
     * few microseconds after a valid EQ. Keep the measured half-line cadence;
     * otherwise one noisy extra edge makes every second field disappear. */
    if (kind==RF_PULSE_EQ && d->pulses.last_kind==RF_PULSE_EQ && d->pulses.eq_run>=3
        && spacing<nominal*.35) return;
    if (kind==RF_PULSE_V) {
        d->pulses.candidate_v_run=d->pulses.last_kind==RF_PULSE_V
            && fabs(spacing-nominal*.5)<nominal*.12 ? d->pulses.candidate_v_run+1 : 1;
        if (d->pulses.candidate_v_run==3) d->status.vsync_candidates++;
    } else d->pulses.candidate_v_run=0;
    if (kind==RF_PULSE_H) {
        /* LaserDisc contributes calibrated IRE; tape profiles contribute Hz. */
        double level_tolerance=rf_laserdisc(d) ? 25.0 : 400000.0;
        if (d->pulses.last_h>0.0) {
            double step=start-d->pulses.last_h;
            if (fabs(step-nominal)<nominal*.12) {
                d->period=d->period*.95+step*.05;
                if (d->pulses.good_h<20) d->pulses.good_h++;
            }
            /* A preceding complete H line supplies blanking independently of
             * picture extrema; sync tips are measured inside the pulse. */
            double blank=0.0; int n=0;
            for (double at=8.3*5; at<9.0*5; at+=1) {
                blank+=rf_read(d,d->sync_luma,d->pulses.last_h+at+d->sync_luma_delay-d->sync_delay); n++;
            }
            blank/=n;
            if (fabs(blank-d->blank_anchor)<level_tolerance)
                d->blank_est=d->blank_est*.99+blank*.01;
        }
        double tip=0.0; int n=0;
        for (double at=1.7*5; at<3.5*5; at+=1) {
            tip+=rf_read(d,d->sync_luma,start+at+d->sync_luma_delay-d->sync_delay); n++;
        }
        tip/=n;
        if (fabs(tip-d->sync_anchor)<level_tolerance) d->sync_est=d->sync_est*.99+tip*.01;
        d->pulses.previous_h=d->pulses.last_h;d->pulses.previous_h_width=d->pulses.last_h_width;
        d->pulses.last_h=start;d->pulses.last_h_width=us;
        /* Native SECAM's higher colour-under band can disturb the falling
         * sync threshold while the H trailing edge remains clean. Use the
         * measured end of THIS pulse and the physical 4.7us H duration for
         * rendering; retain its original start for pulse/cadence tracking.
         * No neighbouring line position is smoothed into the tape timing. */
        double h_position=start;
        if (rf_secam_fm(d)) {
            h_position=end-4.7*5.0*d->luma_wow;
        } else if (!d->cvbs_mode && d->profile==GUI_RF_PROFILE_PAL_VHS) {
            // PAL VHS: favor the cleaner trailing edge while preserving the
            // timing reference at the sync pulse's leading edge.
            double width=end-start;
            if (width>4.0*5.0 && width<5.5*5.0) {
                d->pulses.h_width_avg=d->pulses.h_width_avg>0.0 ? .98*d->pulses.h_width_avg+.02*width : width;
                h_position=.3*start+.7*(end-d->pulses.h_width_avg);
            }
        }
        d->pulses.h_positions[d->pulses.h_head]=h_position;
        d->pulses.h_head=(d->pulses.h_head+1u)%RF_PULSE_SIZE;
        if (d->pulses.h_count<RF_PULSE_SIZE) d->pulses.h_count++;
        d->status.hsync_count++;
        d->status.h_locked=d->pulses.good_h>=20;
        d->pulses.eq_run=0; d->pulses.v_run=0;
    } else if (kind==RF_PULSE_EQ) {
        if (d->pulses.last_kind==RF_PULSE_EQ && fabs(spacing-nominal*.5)<nominal*.12)
            d->pulses.eq_run++;
        else { d->pulses.eq_run=1; d->pulses.first_eq=start; }
        d->pulses.v_run=0;
    } else if (kind==RF_PULSE_V) {
        /* Broad pulses may confirm an intact preceding EQ train after a
         * fragmented first broad pulse. H or an isolated EQ invalidates that
         * origin: later broad pulses must not revive its stale first_eq. */
        if (d->pulses.eq_run>=3 && d->pulses.last_kind==RF_PULSE_V
            && fabs(spacing-nominal*.5)<nominal*.12)
            d->pulses.v_run++;
        else if (d->pulses.last_kind==RF_PULSE_EQ && d->pulses.eq_run>=3
                 && fabs(spacing-nominal*.5)<nominal*.12) {
            d->pulses.v_run=1; d->pulses.first_v=start;
        } else d->pulses.v_run=0;
        if (d->pulses.v_run==3) rf_vertical_start(d,d->pulses.first_eq,callback,context);
        else if (d->pulses.candidate_v_run==3 && d->pulses.v_run==0
                 && !rf_pal_pending_vertical(d,start) && !rf_cvbs_reconcile_candidate(d,start))
            rf_reject_field(d,RF_REJECT_CADENCE,"vertical broad pulses lack EQ cadence");
    } else { d->pulses.eq_run=0; d->pulses.v_run=0; }
    d->pulses.last_kind=kind; d->pulses.last_pulse=start;d->pulses.last_pulse_end=end;
}

void rf_commit_pulse(gui_rf_decoder_t *d, double start, double end,
                            gui_rf_frame_callback_t callback, void *context) {
    rf_commit_pulse_mode(d,start,end,callback,context,true);
}

int gui_rf_decoder_video_lock_flags(const gui_rf_decoder_t *d) {
    /* H-only input can continue indefinitely without a new vertical pulse. */
    uint64_t now = d->next_raw / d->raw_decimation;
    uint64_t last = d->last_level_field;
    double field_lines = d->format == GUI_RF_PAL ? 312.5 : 262.5;
    bool vertical = d->status.v_locked && now >= last &&
        (double)(now - last) <= 2.0 * field_lines * d->period;
    return (d->status.h_locked ? 1 : 0) | (vertical ? 2 : 0) | (vertical && d->status.color_locked ? 4 : 0);
}
