#include "gui_rf_preview_internal.h"
#include "gui_rf_preview_session.h"

#include <stdio.h>

#define RF_LEVEL_POINTS 2048
#define RF_LEVEL_PULSES 256

double rf_nearest_h(const gui_rf_decoder_t *d, double target, double radius,
                           bool *measured) {
    double best = radius, result = target;
    *measured = false;
    for (unsigned n=0; n<d->h_count; ++n) {
        unsigned idx = (d->h_head + RF_PULSE_SIZE - 1u - n) % RF_PULSE_SIZE;
        double pos = d->h_positions[idx];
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
    d->good_h=0;d->last_h=d->previous_h=0.0;
    d->last_h_width=d->previous_h_width=0.0;
    d->h_head=d->h_count=0;
    d->h_width_avg=0.0;
    d->pal_checked_field_start=0.0;
    d->in_pulse=false;d->last_kind=RF_PULSE_NONE;
    d->eq_run=d->v_run=d->candidate_v_run=0;
    d->have_short_broad=d->have_split_broad=false;
    d->split_follow_count=0;
    d->cvbs_pending_candidate_start=0;
    d->ready_fields=0;d->have_field=false;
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

static bool rf_ntsc_pulse_slice(const gui_rf_decoder_t *d, uint64_t at, double *slice) {
    if (!d->cvbs_mode) {
        *slice=(d->sync_est+d->blank_est)*.5;
        return true;
    }
    /* During AC-coupled composite VBI the baseline can move by half the
     * sync span. Use the porch before THIS edge and the interior of its tip. */
    double porch=d->sync[(at-6)&RF_RING_MASK],tip=d->sync[(at+8)&RF_RING_MASK];
    if (porch-tip < .45*(d->blank_est-d->sync_est)) return false;
    *slice=(porch+tip)*.5;
    return true;
}

/* Locate a damaged NTSC vertical interval near the supplied field phase
 * in the buffered sync plane. Require actual
 * narrow pre-equalizers and serrated broad pulses on the same half-line grid. */
static bool rf_ntsc_buffered_boundary(const gui_rf_decoder_t *d, double expected,
                                      int parity, double period, double *boundary) {
    double first_broad=expected+(parity==0 ? 4.0 : 3.5)*period;
    for (int slot=0; slot<6; ++slot) {
        double center=first_broad+slot*.5*period;
        for (uint64_t t=(uint64_t)(center-.30*period); t<=(uint64_t)(center+.30*period); ++t) {
            double edge;
            if (!rf_ntsc_pulse_slice(d,t,&edge) ||
                d->sync[(t-1)&RF_RING_MASK]<edge || d->sync[t&RF_RING_MASK]>=edge) continue;
            double origin=(double)t-slot*.5*period;
            int broad=0, narrow=0;
            /* At 5 MHz the probes are 1.6, 4, 11.2, 20 and 29.8 us
             * into each half-line. EQ must already be high at 4 us;
             * a broad must span both interior probes and end before the next slot. */
            for (int j=-6; j<6; ++j) {
                uint64_t at=(uint64_t)llround(origin+j*.5*period);
                double slice;
                if (!rf_ntsc_pulse_slice(d,at,&slice) || d->sync[(at+8)&RF_RING_MASK]>=slice ||
                    d->sync[(at+149)&RF_RING_MASK]<slice) continue;
                bool middle=d->sync[(at+56)&RF_RING_MASK]<slice;
                bool late=d->sync[(at+100)&RF_RING_MASK]<slice;
                if (j<0 && d->sync[(at+20)&RF_RING_MASK]>=slice && !middle && !late) narrow++;
                if (j>=0 && middle && late) broad++;
            }
            if (broad>=3 && narrow>=3) {
                *boundary=origin-(parity==0 ? 4.0 : 3.5)*period;
                return true;
            }
        }
    }
    return false;
}

/* A fragmented VBI can produce another sequence of three broads before
 * the buffered check, or after this same boundary was already accepted.
 * Only reconcile candidates inside that VBI on an established line map. */
static bool rf_cvbs_reconcile_candidate(gui_rf_decoder_t *d, double pulse) {
    if (!d->cvbs_mode || d->format!=GUI_RF_NTSC || !d->have_field ||
        !d->status.h_locked || !d->status.v_locked) return false;
    double line=d->p.line_us*5.0;
    if (fabs((double)d->last_level_field-d->field_start)>line) return false;
    double offset=(pulse-d->field_start)/line;
    if (offset>=3 && offset<=8) return true;
    offset-=d->field_parity==0 ? 263 : 262;
    if (offset<3 || offset>7.5 || d->cvbs_checked_start==d->field_start) return false;
    d->cvbs_pending_candidate_start=d->field_start;
    return true;
}

/* A split broad pulse can interrupt the streaming three-pulse detector.
 * Once the complete vertical interval has arrived, check its measured
 * equalizers and broads on the expected half-line grid. Try once per field
 * and only after a validated line map at the preceding boundary. */
void rf_cvbs_check_vertical(gui_rf_decoder_t *d, uint64_t now,
                                   gui_rf_frame_callback_t callback, void *context) {
    if (!d->have_field || !d->status.h_locked || !d->status.fields_decoded ||
        d->cvbs_checked_start==d->field_start) return;
    double nominal=d->p.line_us*5.0;
    double expected=d->field_start+(d->field_parity==0 ? 263 : 262)*nominal;
    if ((double)now<expected+7.5*nominal) return;
    d->cvbs_checked_start=d->field_start;
    bool pending=d->cvbs_pending_candidate_start==d->field_start && d->field_start>0;
    d->cvbs_pending_candidate_start=0;
    if ((double)now>expected+9*nominal ||
        fabs((double)d->last_level_field-d->field_start)>nominal) {
        if (pending) rf_reject_field(d,RF_REJECT_CADENCE,"unconfirmed composite vertical candidate");
        return;
    }
    double start;
    int parity=1-d->field_parity;
    if (!rf_ntsc_buffered_boundary(d,expected,parity,nominal,&start)) {
        if (pending) rf_reject_field(d,RF_REJECT_CADENCE,"unconfirmed composite vertical candidate");
        return;
    }
    if (rf_render_field(d,d->field_start,d->field_parity,(uint64_t)llround(start*4),callback,context)) {
        d->field_start=start;
        d->field_parity=parity;
        d->status.vsync_count++;
    }
}

static bool rf_pal_has_field_reference(const gui_rf_decoder_t *d) {
    return !d->cvbs_mode && d->profile==GUI_RF_PROFILE_PAL_VHS
        && d->have_field && d->status.h_locked && d->status.fields_decoded
        && fabs((double)d->last_level_field-d->field_start)<d->p.line_us*5.0;
}

static double rf_pal_expected_boundary(const gui_rf_decoder_t *d, double nominal) {
    return d->field_start+(d->field_parity==0 ? 312.0 : 313.0)*nominal;
}

static bool rf_pal_pending_vertical(const gui_rf_decoder_t *d, double pulse) {
    if (!rf_pal_has_field_reference(d) || d->pal_checked_field_start==d->field_start)
        return false;
    double nominal=d->p.line_us*5.0;
    double offset=(pulse-rf_pal_expected_boundary(d,nominal))/nominal;
    return offset>=2.5 && offset<=7.5;
}

/* A damaged EQ run can fail the streaming classifier while most serrations
 * survive. Search only around an established alternating field phase, and
 * require both measured broad pulses and narrow EQ on their half-line grid. */
static bool rf_pal_buffered_boundary(const gui_rf_decoder_t *d, double expected,
                                     int parity, double period, double *boundary) {
    const double first_broad_offset=parity==0 ? 3.0 : 3.5;
    const double first_broad=expected+first_broad_offset*period;
    const double threshold=(d->sync_est+d->blank_est)*.5;
    int best_score=0;
    double best_error=0.0;
    /* At 5 MHz the late probe is just inside the 19 us broad pulse cutoff.
     * A 20 us probe would reject a short but valid measured serration. */
    for (int slot=0;slot<5;slot++) {
        double center=first_broad+slot*.5*period;
        for (uint64_t t=(uint64_t)(center-.25*period);t<=(uint64_t)(center+.25*period);t++) {
            if (d->sync[(t-1)&RF_RING_MASK]<threshold || d->sync[t&RF_RING_MASK]>=threshold
                || d->sync[(t+56)&RF_RING_MASK]>=threshold || d->sync[(t+94)&RF_RING_MASK]>=threshold)
                continue;
            double origin=(double)t-slot*.5*period;
            int broad=0,pre_eq=0,post_eq=0;
            for (int j=-5;j<10;j++) {
                uint64_t at=(uint64_t)llround(origin+j*.5*period);
                if (d->sync[(at+149)&RF_RING_MASK]<threshold) continue;
                bool middle=d->sync[(at+56)&RF_RING_MASK]<threshold;
                bool late=d->sync[(at+94)&RF_RING_MASK]<threshold;
                if (j>=0 && j<5) broad+=middle && late;
                else if (d->sync[(at+8)&RF_RING_MASK]<threshold
                    && d->sync[(at+20)&RF_RING_MASK]>=threshold && !middle && !late) {
                    if (j<0) pre_eq++;
                    else post_eq++;
                }
            }
            double error=fabs(origin-first_broad);
            bool normal=broad>=3 && pre_eq+post_eq>=3;
            /* Two serrations suffice only with an almost complete EQ train
             * on one side and tighter agreement with the established phase. */
            bool strong_eq=broad>=2 && (pre_eq>=4 || post_eq>=4) && error<.15*period;
            if (!normal && !strong_eq) continue;
            int score=broad*2+pre_eq+post_eq;
            if (score>best_score || (score==best_score && error<best_error)) {
                best_score=score;
                best_error=error;
                *boundary=origin-first_broad_offset*period;
            }
        }
    }
    return best_score>0;
}

void rf_pal_check_vertical(gui_rf_decoder_t *d, uint64_t now,
                                  gui_rf_frame_callback_t callback, void *context) {
    if (!rf_pal_has_field_reference(d) || d->pal_checked_field_start==d->field_start) return;
    double nominal=d->p.line_us*5.0;
    double expected=rf_pal_expected_boundary(d,nominal);
    /* Include the last post-EQ slot and its porch before reading the ring. */
    if ((double)now<expected+8.75*nominal) return;
    d->pal_checked_field_start=d->field_start;
    if ((double)now>expected+9.25*nominal) return;
    double start;
    int parity=1-d->field_parity;
    if (rf_pal_buffered_boundary(d,expected,parity,nominal,&start)
        && rf_render_field(d,d->field_start,d->field_parity,(uint64_t)llround(start*4),callback,context)) {
        d->field_start=start;
        d->field_parity=parity;
        d->status.vsync_count++;
    }
}

static void rf_vertical_start(gui_rf_decoder_t *d, double first_eq,
                              gui_rf_frame_callback_t callback, void *context) {
    double nominal=d->p.line_us*5.0;
    bool recovered_first_eq=false;
    bool pal_five_eq=d->format==GUI_RF_PAL && d->p.eq_count==5;
    bool ntsc_vhs_six_eq=d->profile==GUI_RF_PROFILE_NTSC_VHS && d->p.eq_count==6;
    if((pal_five_eq || ntsc_vhs_six_eq) && d->eq_run==d->p.eq_count-1 &&
        d->last_h_width>=3.5 && d->last_h_width<=(ntsc_vhs_six_eq ? 3.85 : 3.8) &&
        d->previous_h>0.0 && d->previous_h_width>=3.8 &&
        fabs(first_eq-d->last_h-.5*d->period)<.08*d->period &&
        fabs(d->first_v-d->last_h-.5*d->p.eq_count*d->period)<.10*d->period) {
        /* A band-limited first equalizer can straddle the 3.5us H/EQ
         * threshold. The remaining four (PAL) or five (NTSC VHS) equalizers and
         * three measured broad pulses identify the start of the train.
         * Reclassify only that borderline pulse, then retain the earlier
         * clear H for parity: using the equalizer itself would falsely
         * force half-line phase regardless of the real preceding H grid.
         * No global pulse-width threshold or field cadence is relaxed. */
        first_eq=d->last_h;recovered_first_eq=true;
        d->last_h=d->previous_h;d->last_h_width=d->previous_h_width;
        if(d->h_count) {
            d->h_head=(d->h_head+RF_PULSE_SIZE-1u)%RF_PULSE_SIZE;
            d->h_count--;
            /* Classification events may already have reached the worker.
             * Keep published counters monotonic across this correction. */
        }
    }
    if(d->profile==GUI_RF_PROFILE_MESECAM_VHS &&
        d->eq_run!=d->p.eq_count && !recovered_first_eq) {
        /* A genuinely absent equalizer is not the witnessed borderline
         * pulse above. Do not invent its phase from the expected cadence. */
        rf_reject_field(d,RF_REJECT_PARITY,"MESECAM vertical EQ train incomplete");
        return;
    }
    /* A missing or extra leading EQ shifts the apparent start by half a
     * line. A measured first broad supplies the other end of the train.
     * Correct only a repeated parity in an already established field pair. */
    if (ntsc_vhs_six_eq && !recovered_first_eq && d->have_field && d->status.v_locked &&
        (d->eq_run==5 || d->eq_run==7) && d->last_h>0.0) {
        double corrected=d->first_v-3.0*d->period;
        int next=1-d->field_parity;
        double phase=next ? .5 : 0.0;
        double grid=(corrected-d->last_h)/d->period-phase;
        double start=corrected-(next ? .5 : 1.0)*d->period;
        double lines=d->field_parity==0 ? 263.0 : 262.0;
        if (fabs(corrected-first_eq-(d->eq_run-6)*.5*d->period)<.08*d->period &&
            corrected>d->last_h && fabs(grid-round(grid))<.12 &&
            fabs(start-d->field_start-lines*nominal)<.25*nominal)
            first_eq=corrected;
    }
    const bool check_pal=rf_pal_pending_vertical(d,d->first_v);
    if (check_pal && d->eq_run!=d->p.eq_count && !recovered_first_eq) return;
    if (d->last_h<=0.0 || first_eq-d->last_h>nominal*2.1) {
        if (check_pal) return;
        rf_reject_field(d,RF_REJECT_PARITY,"vertical EQ lacks recent H reference");
        return;
    }
    double relative=(first_eq-d->last_h)/d->period;
    double half_distance=fabs(relative-(floor(relative)+.5));
    double integer_distance=fabs(relative-floor(relative+.5));
    bool half=half_distance<integer_distance;
    if (fmin(half_distance,integer_distance)>.18) {
        if (check_pal) return;
        rf_reject_field(d,RF_REJECT_PARITY,"vertical EQ/H parity phase uncertain");
        return;
    }
    int parity=d->format==GUI_RF_PAL ? (half ? 0 : 1) : (half ? 1 : 0);
    double boundary=d->format==GUI_RF_PAL ? (parity==0 ? .5 : 1.0)
                                         : (parity==0 ? 1.0 : .5);
    double start=first_eq-boundary*d->period;
    if (check_pal && (parity==d->field_parity
        || fabs(start-rf_pal_expected_boundary(d,nominal))>.25*nominal))
        return;
    if (d->have_field) {
        /* Last-line H jitter near a tape head switch must not move a field's
         * cadence reference. SECAM uses the robust preceding line-grid clock;
         * allow its initial +/-1% acquisition before that clock is learned. */
        double cadence_period=nominal;
        double cadence_tolerance=2.0;
        if(rf_secam_fm(d)) {
            cadence_period*=d->luma_wow;
            if(!d->have_luma_wow) cadence_tolerance=4.0;
        }
        double field_lines=(start-d->field_start)/cadence_period;
        double expected=d->format==GUI_RF_PAL ? 312.5 : 262.5;
        if (d->cvbs_mode && d->format==GUI_RF_NTSC &&
            fabs(field_lines-expected)<cadence_tolerance &&
            fabs(d->last_level_field-d->field_start)<nominal) {
            /* A widened first EQ can move the apparent origin half a line
             * late or repeat the previous parity. The measured first broad
             * must independently agree with the next interlaced grid. */
            int next=1-d->field_parity;
            double predicted=d->field_start+(next==1 ? 263 : 262)*nominal;
            double from_broad=d->first_v-(next==0 ? 4.0 : 3.5)*nominal;
            if (fabs(from_broad-predicted)<.25*nominal) {
                if (parity!=next) return; /* Confirm from the complete buffered train. */
                if (d->eq_run==5 && fabs(start-from_broad-.5*nominal)<.12*nominal)
                    start=from_broad;
            }
        }
        if (fabs(field_lines-expected)<cadence_tolerance && parity!=d->field_parity) {
            rf_render_field(d,d->field_start,d->field_parity,
                            (uint64_t)llround(start*4.0),callback,context);
        } else if (d->profile==GUI_RF_PROFILE_NTSC_VHS && parity==d->field_parity
            && fabs(field_lines-2.0*expected)<2.0) {
            /* A measured 525-line interval between equal-parity V references can
             * contain one missed V reference. Use its midpoint to seed each
             * field's original H-line validator and reject bad line maps there. */
            double midpoint=(d->field_start+start)*0.5;
            int inferred_lines=parity==0 ? 262 : 263;
            double line_period=(start-midpoint)/inferred_lines;
            double probe=midpoint+(d->p.active_first+8)*line_period;
            bool found;
            double measured=rf_nearest_h(d,probe,nominal*.55,&found);
            if (found) midpoint+=measured-probe;
            rf_render_field(d,d->field_start,d->field_parity,
                (uint64_t)llround(midpoint*4.0),callback,context);
            rf_render_field(d,midpoint,1-d->field_parity,
                (uint64_t)llround(start*4.0),callback,context);
        } else if (ntsc_vhs_six_eq && parity!=d->field_parity &&
                   fabs(field_lines-3*expected)<2.0 && d->status.h_locked &&
                   fabs((double)d->last_level_field-d->field_start)<nominal) {
            /* Two missing V references. Both intermediate vertical patterns
             * must still exist in RF before any callback can be emitted. */
            double first,second;
            int lines=d->field_parity==0 ? 263 : 262;
            double period=(start-d->field_start)/(525+lines);
            if (rf_ntsc_buffered_boundary(d,d->field_start+lines*period,parity,period,&first) &&
                rf_ntsc_buffered_boundary(d,d->field_start+525*period,d->field_parity,period,&second)) {
                rf_render_field(d,d->field_start,d->field_parity,(uint64_t)llround(first*4),callback,context);
                rf_render_field(d,first,parity,(uint64_t)llround(second*4),callback,context);
                rf_render_field(d,second,d->field_parity,(uint64_t)llround(start*4),callback,context);
            } else {
                d->ready_fields=0;
                rf_reject_field(d,RF_REJECT_CADENCE,"missing buffered vertical pulse evidence");
            }
        } else {
            d->ready_fields=0;
            if (fabs(field_lines-expected)>=cadence_tolerance)
                rf_reject_field(d,RF_REJECT_CADENCE,"vertical field cadence outside profile");
            else rf_reject_field(d,RF_REJECT_PARITY,"vertical fields repeat parity");
        }
    }
    d->field_start=start; d->field_parity=parity; d->have_field=true;
    d->status.vsync_count++;
}

static void rf_commit_pulse_mode(gui_rf_decoder_t *d, double start, double end,
                                gui_rf_frame_callback_t callback, void *context,
                                bool allow_recovery) {
    double us=(end-start)/5.0, spacing=start-d->last_pulse;
    double nominal=d->p.line_us*5.0;
    rf_pulse_kind_t kind=RF_PULSE_NONE;
    /* A broadened equalizer within a measured PAL Beta pre-EQ train can
     * reach the lower edge of H width. Keep its half-line slot and the
     * preceding real H reference. Vertical lock still requires broad pulses. */
    bool beta_equalizer=d->profile==GUI_RF_PROFILE_PAL_BETAMAX &&
        us>=3.5 && us<=3.8 && d->last_kind==RF_PULSE_EQ &&
        d->eq_run>=2 && d->eq_run<d->p.eq_count &&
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
    if (allow_recovery && d->have_short_broad) {
        d->have_short_broad=false;
        double span=(end-d->short_broad_start)/5.0;
        if ((kind==RF_PULSE_EQ || kind==RF_PULSE_H)
            && start-d->short_broad_end<=nominal*.12
            && end-d->short_broad_start<=nominal*.5 && span>=19.0 && span<=36.0) {
            d->have_split_broad=true; d->split_broad_weak=true;
            d->split_broad_start=d->short_broad_start;
            d->split_tail_start=start; d->split_tail_end=end; d->split_follow_count=0;
            return;
        }
    }
    if (kind==RF_PULSE_NONE) {
        if (allow_recovery && !d->have_split_broad && d->last_kind==RF_PULSE_EQ
            && d->eq_run>=3 && d->last_h>0.0 && d->first_eq-d->last_h<=nominal*2.1
            && fabs(spacing-nominal*.5)<nominal*.12 && us>=13.0 && us<19.0) {
            d->have_short_broad=true;d->short_broad_start=start;d->short_broad_end=end;
        }
        return;
    }
    if (allow_recovery && d->have_split_broad) {
        int count=d->split_follow_count;
        double previous=count ? d->split_follow_start[count-1] : d->split_broad_start;
        if (kind==RF_PULSE_V && fabs(start-previous-nominal*.5)<nominal*.12) {
            d->split_follow_start[count]=start;d->split_follow_end[count]=end;
            d->split_follow_count=++count;
            int needed=d->split_broad_weak ? 3 : 2;
            if (count<needed) return;
            d->have_split_broad=false;
            if (d->split_broad_weak) {
                /* The uncertain first piece never counts as a broad pulse:
                 * three following complete broad pulses prove the EQ origin. */
                d->last_kind=RF_PULSE_V;d->last_pulse=d->split_broad_start;
                d->v_run=0;d->candidate_v_run=0;
            }
            for (int i=0; i<count; ++i)
                rf_commit_pulse_mode(d,d->split_follow_start[i],d->split_follow_end[i],callback,context,false);
            return;
        }
        d->have_split_broad=false;
        rf_commit_pulse_mode(d,d->split_tail_start,d->split_tail_end,callback,context,false);
        for (int i=0; i<count; ++i)
            rf_commit_pulse_mode(d,d->split_follow_start[i],d->split_follow_end[i],callback,context,false);
        spacing=start-d->last_pulse;
    }
    double combined=(end-d->last_pulse)/5.0;
    if (allow_recovery && (kind==RF_PULSE_EQ || kind==RF_PULSE_H)
        && d->last_kind==RF_PULSE_V && d->v_run==1 && d->eq_run>=3
        && d->last_pulse==d->first_v
        && start-d->last_pulse_end<=nominal*.12 && end-d->last_pulse<=nominal*.5
        && combined>=19.0 && combined<=36.0) {
        d->have_split_broad=true;d->split_broad_weak=false;d->split_broad_start=d->last_pulse;
        d->split_tail_start=start;d->split_tail_end=end;d->split_follow_count=0;
        return;
    }
    /* Threshold ripple during a real EQ train can insert a narrow pulse a
     * few microseconds after a valid EQ. Keep the measured half-line cadence;
     * otherwise one noisy extra edge makes every second field disappear. */
    if (kind==RF_PULSE_EQ && d->last_kind==RF_PULSE_EQ && d->eq_run>=3
        && spacing<nominal*.35) return;
    if (kind==RF_PULSE_V) {
        d->candidate_v_run=d->last_kind==RF_PULSE_V
            && fabs(spacing-nominal*.5)<nominal*.12 ? d->candidate_v_run+1 : 1;
        if (d->candidate_v_run==3) d->status.vsync_candidates++;
    } else d->candidate_v_run=0;
    if (kind==RF_PULSE_H) {
        /* LaserDisc contributes calibrated IRE; tape profiles contribute Hz. */
        double level_tolerance=rf_laserdisc(d) ? 25.0 : 400000.0;
        if (d->last_h>0.0) {
            double step=start-d->last_h;
            if (fabs(step-nominal)<nominal*.12) {
                d->period=d->period*.95+step*.05;
                if (d->good_h<20) d->good_h++;
            }
            /* A preceding complete H line supplies blanking independently of
             * picture extrema; sync tips are measured inside the pulse. */
            double blank=0.0; int n=0;
            for (double at=8.3*5; at<9.0*5; at+=1) {
                blank+=rf_read(d,d->sync_luma,d->last_h+at+d->sync_luma_delay-d->sync_delay); n++;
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
        d->previous_h=d->last_h;d->previous_h_width=d->last_h_width;
        d->last_h=start;d->last_h_width=us;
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
                d->h_width_avg=d->h_width_avg>0.0 ? .98*d->h_width_avg+.02*width : width;
                h_position=.3*start+.7*(end-d->h_width_avg);
            }
        }
        d->h_positions[d->h_head]=h_position;
        d->h_head=(d->h_head+1u)%RF_PULSE_SIZE;
        if (d->h_count<RF_PULSE_SIZE) d->h_count++;
        d->status.hsync_count++;
        d->status.h_locked=d->good_h>=20;
        d->eq_run=0; d->v_run=0;
    } else if (kind==RF_PULSE_EQ) {
        if (d->last_kind==RF_PULSE_EQ && fabs(spacing-nominal*.5)<nominal*.12)
            d->eq_run++;
        else { d->eq_run=1; d->first_eq=start; }
        d->v_run=0;
    } else if (kind==RF_PULSE_V) {
        /* Broad pulses may confirm an intact preceding EQ train after a
         * fragmented first broad pulse. H or an isolated EQ invalidates that
         * origin: later broad pulses must not revive its stale first_eq. */
        if (d->eq_run>=3 && d->last_kind==RF_PULSE_V
            && fabs(spacing-nominal*.5)<nominal*.12)
            d->v_run++;
        else if (d->last_kind==RF_PULSE_EQ && d->eq_run>=3
                 && fabs(spacing-nominal*.5)<nominal*.12) {
            d->v_run=1; d->first_v=start;
        } else d->v_run=0;
        if (d->v_run==3) rf_vertical_start(d,d->first_eq,callback,context);
        else if (d->candidate_v_run==3 && d->v_run==0
                 && !rf_pal_pending_vertical(d,start) && !rf_cvbs_reconcile_candidate(d,start))
            rf_reject_field(d,RF_REJECT_CADENCE,"vertical broad pulses lack EQ cadence");
    } else { d->eq_run=0; d->v_run=0; }
    d->last_kind=kind; d->last_pulse=start;d->last_pulse_end=end;
}

void rf_commit_pulse(gui_rf_decoder_t *d, double start, double end,
                            gui_rf_frame_callback_t callback, void *context) {
    rf_commit_pulse_mode(d,start,end,callback,context,true);
}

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
        d->previous_sync=d->sync_y;
        snprintf(d->status.reason,sizeof(d->status.reason),"%s RF levels acquired; waiting for field sync",
                 rf_secam_fm(d) ? "SECAM" : "Beta");
        return;
    }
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
