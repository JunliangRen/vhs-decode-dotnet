#include "gui_rf_preview_internal.h"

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
bool rf_cvbs_reconcile_candidate(gui_rf_decoder_t *d, double pulse) {
    if (!d->cvbs_mode || d->format!=GUI_RF_NTSC || !d->field_timing.have_field ||
        !d->status.h_locked || !d->status.v_locked) return false;
    double line=d->p.line_us*5.0;
    if (fabs((double)d->last_level_field-d->field_timing.field_start)>line) return false;
    double offset=(pulse-d->field_timing.field_start)/line;
    if (offset>=3 && offset<=8) return true;
    offset-=d->field_timing.field_parity==0 ? 263 : 262;
    if (offset<3 || offset>7.5 || d->field_timing.cvbs_checked_start==d->field_timing.field_start) return false;
    d->field_timing.cvbs_pending_candidate_start=d->field_timing.field_start;
    return true;
}

/* A split broad pulse can interrupt the streaming three-pulse detector.
 * Once the complete vertical interval has arrived, check its measured
 * equalizers and broads on the expected half-line grid. Try once per field
 * and only after a validated line map at the preceding boundary. */
void rf_cvbs_check_vertical(gui_rf_decoder_t *d, uint64_t now,
                                   gui_rf_frame_callback_t callback, void *context) {
    if (!d->field_timing.have_field || !d->status.h_locked || !d->status.fields_decoded ||
        d->field_timing.cvbs_checked_start==d->field_timing.field_start) return;
    double nominal=d->p.line_us*5.0;
    double expected=d->field_timing.field_start+(d->field_timing.field_parity==0 ? 263 : 262)*nominal;
    if ((double)now<expected+7.5*nominal) return;
    d->field_timing.cvbs_checked_start=d->field_timing.field_start;
    bool pending=d->field_timing.cvbs_pending_candidate_start==d->field_timing.field_start && d->field_timing.field_start>0;
    d->field_timing.cvbs_pending_candidate_start=0;
    if ((double)now>expected+9*nominal ||
        fabs((double)d->last_level_field-d->field_timing.field_start)>nominal) {
        if (pending) rf_reject_field(d,RF_REJECT_CADENCE,"unconfirmed composite vertical candidate");
        return;
    }
    double start;
    int parity=1-d->field_timing.field_parity;
    if (!rf_ntsc_buffered_boundary(d,expected,parity,nominal,&start)) {
        if (pending) rf_reject_field(d,RF_REJECT_CADENCE,"unconfirmed composite vertical candidate");
        return;
    }
    if (rf_render_field(d,d->field_timing.field_start,d->field_timing.field_parity,(uint64_t)llround(start*4),callback,context)) {
        d->field_timing.field_start=start;
        d->field_timing.field_parity=parity;
        d->status.vsync_count++;
    }
}

static bool rf_pal_has_field_reference(const gui_rf_decoder_t *d) {
    return !d->cvbs_mode && d->profile==GUI_RF_PROFILE_PAL_VHS
        && d->field_timing.have_field && d->status.h_locked && d->status.fields_decoded
        && fabs((double)d->last_level_field-d->field_timing.field_start)<d->p.line_us*5.0;
}

static double rf_pal_expected_boundary(const gui_rf_decoder_t *d, double nominal) {
    return d->field_timing.field_start+(d->field_timing.field_parity==0 ? 312.0 : 313.0)*nominal;
}

bool rf_pal_pending_vertical(const gui_rf_decoder_t *d, double pulse) {
    if (!rf_pal_has_field_reference(d) || d->field_timing.pal_checked_field_start==d->field_timing.field_start)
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
    if (!rf_pal_has_field_reference(d) || d->field_timing.pal_checked_field_start==d->field_timing.field_start) return;
    double nominal=d->p.line_us*5.0;
    double expected=rf_pal_expected_boundary(d,nominal);
    /* Include the last post-EQ slot and its porch before reading the ring. */
    if ((double)now<expected+8.75*nominal) return;
    d->field_timing.pal_checked_field_start=d->field_timing.field_start;
    if ((double)now>expected+9.25*nominal) return;
    double start;
    int parity=1-d->field_timing.field_parity;
    if (rf_pal_buffered_boundary(d,expected,parity,nominal,&start)
        && rf_render_field(d,d->field_timing.field_start,d->field_timing.field_parity,(uint64_t)llround(start*4),callback,context)) {
        d->field_timing.field_start=start;
        d->field_timing.field_parity=parity;
        d->status.vsync_count++;
    }
}

void rf_vertical_start(gui_rf_decoder_t *d, double first_eq,
                              gui_rf_frame_callback_t callback, void *context) {
    double nominal=d->p.line_us*5.0;
    bool recovered_first_eq=false;
    bool pal_five_eq=d->format==GUI_RF_PAL && d->p.eq_count==5;
    bool ntsc_vhs_six_eq=d->profile==GUI_RF_PROFILE_NTSC_VHS && d->p.eq_count==6;
    if((pal_five_eq || ntsc_vhs_six_eq) && d->pulses.eq_run==d->p.eq_count-1 &&
        d->pulses.last_h_width>=3.5 && d->pulses.last_h_width<=(ntsc_vhs_six_eq ? 3.85 : 3.8) &&
        d->pulses.previous_h>0.0 && d->pulses.previous_h_width>=3.8 &&
        fabs(first_eq-d->pulses.last_h-.5*d->period)<.08*d->period &&
        fabs(d->pulses.first_v-d->pulses.last_h-.5*d->p.eq_count*d->period)<.10*d->period) {
        /* A band-limited first equalizer can straddle the 3.5us H/EQ
         * threshold. The remaining four (PAL) or five (NTSC VHS) equalizers and
         * three measured broad pulses identify the start of the train.
         * Reclassify only that borderline pulse, then retain the earlier
         * clear H for parity: using the equalizer itself would falsely
         * force half-line phase regardless of the real preceding H grid.
         * No global pulse-width threshold or field cadence is relaxed. */
        first_eq=d->pulses.last_h;recovered_first_eq=true;
        d->pulses.last_h=d->pulses.previous_h;d->pulses.last_h_width=d->pulses.previous_h_width;
        if(d->pulses.h_count) {
            d->pulses.h_head=(d->pulses.h_head+RF_PULSE_SIZE-1u)%RF_PULSE_SIZE;
            d->pulses.h_count--;
            /* Classification events may already have reached the worker.
             * Keep published counters monotonic across this correction. */
        }
    }
    if(d->profile==GUI_RF_PROFILE_MESECAM_VHS &&
        d->pulses.eq_run!=d->p.eq_count && !recovered_first_eq) {
        /* A genuinely absent equalizer is not the witnessed borderline
         * pulse above. Do not invent its phase from the expected cadence. */
        rf_reject_field(d,RF_REJECT_PARITY,"MESECAM vertical EQ train incomplete");
        return;
    }
    /* A missing or extra leading EQ shifts the apparent start by half a
     * line. A measured first broad supplies the other end of the train.
     * Correct only a repeated parity in an already established field pair. */
    if (ntsc_vhs_six_eq && !recovered_first_eq && d->field_timing.have_field && d->status.v_locked &&
        (d->pulses.eq_run==5 || d->pulses.eq_run==7) && d->pulses.last_h>0.0) {
        double corrected=d->pulses.first_v-3.0*d->period;
        int next=1-d->field_timing.field_parity;
        double phase=next ? .5 : 0.0;
        double grid=(corrected-d->pulses.last_h)/d->period-phase;
        double start=corrected-(next ? .5 : 1.0)*d->period;
        double lines=d->field_timing.field_parity==0 ? 263.0 : 262.0;
        if (fabs(corrected-first_eq-(d->pulses.eq_run-6)*.5*d->period)<.08*d->period &&
            corrected>d->pulses.last_h && fabs(grid-round(grid))<.12 &&
            fabs(start-d->field_timing.field_start-lines*nominal)<.25*nominal)
            first_eq=corrected;
    }
    const bool check_pal=rf_pal_pending_vertical(d,d->pulses.first_v);
    if (check_pal && d->pulses.eq_run!=d->p.eq_count && !recovered_first_eq) return;
    if (d->pulses.last_h<=0.0 || first_eq-d->pulses.last_h>nominal*2.1) {
        if (check_pal) return;
        rf_reject_field(d,RF_REJECT_PARITY,"vertical EQ lacks recent H reference");
        return;
    }
    double relative=(first_eq-d->pulses.last_h)/d->period;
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
    if (check_pal && (parity==d->field_timing.field_parity
        || fabs(start-rf_pal_expected_boundary(d,nominal))>.25*nominal))
        return;
    if (d->field_timing.have_field) {
        /* Last-line H jitter near a tape head switch must not move a field's
         * cadence reference. SECAM uses the robust preceding line-grid clock;
         * allow its initial +/-1% acquisition before that clock is learned. */
        double cadence_period=nominal;
        double cadence_tolerance=2.0;
        if(rf_secam_fm(d)) {
            cadence_period*=d->luma_wow;
            if(!d->have_luma_wow) cadence_tolerance=4.0;
        }
        double field_lines=(start-d->field_timing.field_start)/cadence_period;
        double expected=d->format==GUI_RF_PAL ? 312.5 : 262.5;
        if (d->cvbs_mode && d->format==GUI_RF_NTSC &&
            fabs(field_lines-expected)<cadence_tolerance &&
            fabs(d->last_level_field-d->field_timing.field_start)<nominal) {
            /* A widened first EQ can move the apparent origin half a line
             * late or repeat the previous parity. The measured first broad
             * must independently agree with the next interlaced grid. */
            int next=1-d->field_timing.field_parity;
            double predicted=d->field_timing.field_start+(next==1 ? 263 : 262)*nominal;
            double from_broad=d->pulses.first_v-(next==0 ? 4.0 : 3.5)*nominal;
            if (fabs(from_broad-predicted)<.25*nominal) {
                if (parity!=next) return; /* Confirm from the complete buffered train. */
                if (d->pulses.eq_run==5 && fabs(start-from_broad-.5*nominal)<.12*nominal)
                    start=from_broad;
            }
        }
        if (fabs(field_lines-expected)<cadence_tolerance && parity!=d->field_timing.field_parity) {
            rf_render_field(d,d->field_timing.field_start,d->field_timing.field_parity,
                            (uint64_t)llround(start*4.0),callback,context);
        } else if (d->profile==GUI_RF_PROFILE_NTSC_VHS && parity==d->field_timing.field_parity
            && fabs(field_lines-2.0*expected)<2.0) {
            /* A measured 525-line interval between equal-parity V references can
             * contain one missed V reference. Use its midpoint to seed each
             * field's original H-line validator and reject bad line maps there. */
            double midpoint=(d->field_timing.field_start+start)*0.5;
            int inferred_lines=parity==0 ? 262 : 263;
            double line_period=(start-midpoint)/inferred_lines;
            double probe=midpoint+(d->p.active_first+8)*line_period;
            bool found;
            double measured=rf_nearest_h(d,probe,nominal*.55,&found);
            if (found) midpoint+=measured-probe;
            rf_render_field(d,d->field_timing.field_start,d->field_timing.field_parity,
                (uint64_t)llround(midpoint*4.0),callback,context);
            rf_render_field(d,midpoint,1-d->field_timing.field_parity,
                (uint64_t)llround(start*4.0),callback,context);
        } else if (ntsc_vhs_six_eq && parity!=d->field_timing.field_parity &&
                   fabs(field_lines-3*expected)<2.0 && d->status.h_locked &&
                   fabs((double)d->last_level_field-d->field_timing.field_start)<nominal) {
            /* Two missing V references. Both intermediate vertical patterns
             * must still exist in RF before any callback can be emitted. */
            double first,second;
            int lines=d->field_timing.field_parity==0 ? 263 : 262;
            double period=(start-d->field_timing.field_start)/(525+lines);
            if (rf_ntsc_buffered_boundary(d,d->field_timing.field_start+lines*period,parity,period,&first) &&
                rf_ntsc_buffered_boundary(d,d->field_timing.field_start+525*period,d->field_timing.field_parity,period,&second)) {
                rf_render_field(d,d->field_timing.field_start,d->field_timing.field_parity,(uint64_t)llround(first*4),callback,context);
                rf_render_field(d,first,parity,(uint64_t)llround(second*4),callback,context);
                rf_render_field(d,second,d->field_timing.field_parity,(uint64_t)llround(start*4),callback,context);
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
    d->field_timing.field_start=start; d->field_timing.field_parity=parity; d->field_timing.have_field=true;
    d->status.vsync_count++;
}
