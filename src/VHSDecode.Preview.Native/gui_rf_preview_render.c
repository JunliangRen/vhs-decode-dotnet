/* Field reconstruction and rendering for the GPL-3.0 RF preview. */
#include "gui_rf_preview_render_internal.h"
#include "gui_rf_preview_geometry.h"

static rf_complex_t rf_rotate(rf_complex_t z, double phase) {
    double c = cos(phase), s = sin(phase);
    rf_complex_t r = {z.re*c-z.im*s, z.re*s+z.im*c};
    return r;
}

/* Correct the residual color-under carrier produced by local time-base stretch.
 * Both Y and color use the same measured line map. A burst-only rotation would
 * leave a hue ramp across each line when tape speed varies. */
static rf_complex_t rf_color_at(const gui_rf_decoder_t *d, double line_start,
                               double line_period, double field_start,
                               int line, double offset) {
    /* Reference recovery retains the original causal C response. The
     * backward picture filter must not import future active C into burst. */
    double pos = line_start + offset + d->chroma_delay - d->sync_delay;
    rf_complex_t z = {rf_read(d,d->ci,pos),rf_read(d,d->cq,pos)};
    /* Direct NTSC I/Q is mixed on the input sample clock. The measured
     * burst already carries the phase reference for this line. */
    if (d->cvbs_mode && d->format==GUI_RF_NTSC) return z;
    double nominal = d->p.line_us * 5.0;
    double timing = line_start-field_start-line*nominal
                  + offset*(1.0-nominal/line_period);
    return rf_rotate(z, 2.0*RF_PI*d->p.carrier_hz/RF_VIDEO_RATE*timing);
}

bool rf_render_field(gui_rf_decoder_t *d, double field_start, int parity,
                            uint64_t end_sample, gui_rf_frame_callback_t callback,
                            void *context) {
    d->svhs_reverse_prepared=false;
    rf_complex_t burst[RF_MAX_LINES], corrected[RF_MAX_LINES];
    double magnitudes[RF_MAX_LINES], gain[RF_MAX_LINES];
    bool valid[RF_MAX_LINES];
    int burst_count=0;
    double nominal = d->p.line_us*5.0;
    const bool laserdisc=rf_laserdisc(d);
    const bool svhs=d->profile==GUI_RF_PROFILE_PAL_SVHS || d->profile==GUI_RF_PROFILE_NTSC_SVHS;
    rf_svhs_scratch_t *scratch = d->svhs_scratch;
    rf_complex_t canonical[RF_MAX_LINES];
    double quiet_c[RF_MAX_LINES][6][2];
    bool phase_cuts[RF_MAX_LINES];
    bool phase_reference_valid[RF_MAX_LINES],render_valid[RF_MAX_LINES];
    rf_line_map map;
    if (!rf_prepare_line_map(d, field_start, parity, end_sample, laserdisc, &map)) return false;
    const double *lines = map.lines, *periods = map.periods, *luma_wow = map.luma_wow;
    const bool *anchors = map.anchors;
    const int rows = map.rows, line_first = map.line_first;
    const int active_x0 = map.active_x0, active_x1 = map.active_x1;
    const double win_start_us = map.win_start_us, win_end_us = map.win_end_us;
    if(svhs) rf_svhs_reverse_prepare(d,lines,periods,rows);
    bool color;
    if(rf_secam_fm(d)) {
        color=rf_render_secam_field(d,lines,periods,luma_wow,rows,line_first,parity,field_start);
    } else {
    for (int y=0; y<rows; ++y) {
        int line=line_first+y;
        double start=d->p.burst_start_us*5.0*periods[y]/nominal;
        double end=d->p.burst_end_us*5.0*periods[y]/nominal;
        /* Trim filter settling and transitions at both ends of the burst. */
        start+=1.0; end-=1.0;
        rf_complex_t total={0,0}; double envelope=0.0; int n=0;
        for (double at=start; at<end; at+=1.0) {
            rf_complex_t z=rf_color_at(d, lines[y], periods[y], field_start, line, at);
            if (!laserdisc)
                envelope+=rf_read(d,d->envelope,lines[y]+at+d->sync_luma_delay-d->sync_delay);
            total.re+=z.re; total.im+=z.im; n++;
        }
        if (n) { total.re/=n; total.im/=n; }
        burst[y]=total;
        magnitudes[y]=hypot(total.re,total.im);
        envelope=n ? envelope/n : 0.0;
        /* Capture sources have different ADC scaling (12-bit MISRC versus
         * left-aligned DdD). Judge burst strength relative to RF amplitude,
         * so identical signals do not change hue/saturation with input gain. */
        /* LD chroma is already normalized in the demodulated IRE domain.
         * Reject weak porches and spikes before burst-based gain. */
        valid[y]=laserdisc ? magnitudes[y]>=.045 && magnitudes[y]<=.32
                           : envelope>1e-7 && magnitudes[y]>envelope*.005;
        /* The 5 + 5 + 5 PAL vertical-sync half-lines have no color burst.
         * Pulse edges must not participate in color lock or chroma gain. */
        if (!d->cvbs_mode && d->profile==GUI_RF_PROFILE_PAL_VHS
            && line<(3*d->p.eq_count+1)/2+1)
            valid[y]=false;
        if (valid[y]) burst_count++;
    }
    /* VHS PAL heads use 0/-90 degrees per line; NTSC heads use -90/+90.
     * Identify the actual track from burst cadence, not from an assumed first
     * playback head. The final measured line burst absorbs remaining phase. */
    double dot_sum=0.0, cross_sum=0.0, abs_dot=0.0, abs_cross=0.0;
    for (int y=1; y<rows; ++y) if (valid[y] && valid[y-1]) {
        double scale=magnitudes[y]*magnitudes[y-1];
        double dot=(burst[y-1].re*burst[y].re+burst[y-1].im*burst[y].im)/scale;
        double cross=(burst[y-1].re*burst[y].im-burst[y-1].im*burst[y].re)/scale;
        dot_sum+=dot; cross_sum+=cross; abs_dot+=fabs(dot); abs_cross+=fabs(cross);
    }
    /* Beta uses 180/0 degrees per line rather than VHS NTSC +/-90.
     * Infer the recorded track from measured burst cadence, never parity. */
    /* PAL Beta uses a head-dependent frequency offset. Bursts two lines
     * apart have the same PAL switch phase, leaving +/-90 degrees. */
    double beta_step=0.0;
    if (d->profile==GUI_RF_PROFILE_PAL_BETAMAX) {
        double cross=0.0;
        for (int y=2;y<rows;y++) if (valid[y] && valid[y-2])
            cross+=(burst[y-2].re*burst[y].im-burst[y-2].im*burst[y].re)
                /(magnitudes[y]*magnitudes[y-2]);
        beta_step=cross>=0.0 ? RF_PI*.25 : -RF_PI*.25;
    }
    double track_step = (laserdisc || d->profile==GUI_RF_PROFILE_PAL_BETAMAX) ? beta_step : d->p.beta_rotation ? (dot_sum<0.0 ? RF_PI : 0.0)
        : d->format==GUI_RF_PAL ? (abs_dot>abs_cross ? -RF_PI*.5 : 0.0)
        : (cross_sum>=0.0 ? RF_PI*.5 : -RF_PI*.5);
    rf_complex_t common={0,0};
    for (int y=0; y<rows; ++y) {
        corrected[y]=rf_rotate(burst[y], -track_step*y);
        if (valid[y]) { common.re+=corrected[y].re/magnitudes[y];
                       common.im+=corrected[y].im/magnitudes[y]; }
    }
    double common_phase=atan2(common.im,common.re)-RF_PI;
    double coherence=burst_count ? hypot(common.re,common.im)/burst_count : 0.0;
    color = burst_count>rows*3/4 && coherence>(d->format==GUI_RF_PAL ? .40 : .65);
    /* A small source/ADC clock offset can turn the burst through a full
     * revolution across one field while consecutive lines still agree.
     * The renderer uses each line's measured burst, so test that evidence. */
    if (d->cvbs_mode && d->format==GUI_RF_NTSC && burst_count>rows*3/4 &&
        dot_sum>.85*(rows-1)) color=true;
    if (!color) rf_color_loss(d,burst_count<=rows*3/4
        ? "insufficient valid color bursts" :
          laserdisc ? "incoherent composite burst phase" : "incoherent tape track/burst phase");
    /* PAL's swinging burst alternates on every physical line. Infer the
     * field's actual sequence from valid measured bursts; a single damaged
     * burst must not reverse the recovered V component for the entire line. */
    int pal_switch_parity=0;
    if((svhs || laserdisc || d->profile==GUI_RF_PROFILE_PAL_BETAMAX) && d->format==GUI_RF_PAL) {
        int votes=0,count=0;
        for(int y=0;y<rows;y++) if(valid[y]) {
            rf_complex_t aligned=rf_rotate(corrected[y],-common_phase);
            int sign=aligned.im>=0 ? 1 : -1;
            votes+=sign*(y&1 ? -1 : 1);count++;
        }
        if(count>rows*3/4 && abs(votes)>count*.75)
            pal_switch_parity=votes>0 ? 1 : -1;
    }
    /* Remove the inferred recording-track rotation and PAL swing before
     * estimating the local burst reference. Work within this actual field. */
    if(svhs) for(int y=0;y<rows;y++) {
        rf_complex_t aligned=rf_rotate(corrected[y],-common_phase);
        int sign=pal_switch_parity ? pal_switch_parity*(y&1 ? -1 : 1)
            : d->format==GUI_RF_PAL ? (aligned.im>=0 ? 1 : -1) : 1;
        int measured=d->format==GUI_RF_PAL ? (aligned.im>=0 ? 1 : -1) : 1;
        phase_reference_valid[y]=valid[y] && (!pal_switch_parity || measured==sign);
        render_valid[y]=valid[y];
        double reference=d->format==GUI_RF_PAL ? (sign>0 ? 3.0*RF_PI/4.0 : -3.0*RF_PI/4.0) : RF_PI;
        canonical[y]=rf_rotate(corrected[y],-reference);
    }
    if(svhs) rf_svhs_phase_cuts(canonical,magnitudes,phase_reference_valid,rows,line_first,
        d->p.active_first,phase_cuts);
    /* PAL swings its burst about the -U axis. Use neighboring measured burst
     * vectors after the tape rotation is removed, rather than field number. */
    rf_draw_field draw={.decoder=d,.rows=rows,.parity=parity,.line_first=line_first,
        .active_x0=active_x0,.active_x1=active_x1,.laserdisc=laserdisc};
    for (int y=0; y<rows; ++y) {
        rf_complex_t aligned=rf_rotate(corrected[y], -common_phase);
        int vswitch=pal_switch_parity ? pal_switch_parity*(y&1 ? -1 : 1)
            : d->format==GUI_RF_PAL ? (aligned.im>=0.0 ? 1 : -1) : 1;
        double reference_phase = d->format==GUI_RF_PAL
            ? (vswitch>0 ? 3.0*RF_PI/4.0 : -3.0*RF_PI/4.0) : RF_PI;
        double phase = reference_phase-atan2(burst[y].im,burst[y].re);
        bool phase_supported=!svhs || phase_reference_valid[y];
        /* Burst normalization supplies the chroma AGC. Reject weak bursts;
         * suppress color on invalid lines instead of amplifying noise. */
        double burst_reference=laserdisc && d->format==GUI_RF_NTSC ? .20 : 150.0/700.0;
        gain[y]=valid[y] ? burst_reference/magnitudes[y] : 0.0;
        if (y>0 && valid[y] && valid[y-1]) gain[y]=gain[y]*.75+gain[y-1]*.25;
        if(svhs && valid[y]) {
            int phase_first=y>16 ? y-16 : 0,phase_last=y+16<rows ? y+16 : rows-1;
            for(int at=y;at>phase_first;at--) if(phase_cuts[at]) { phase_first=at;break; }
            for(int at=y+1;at<=phase_last;at++) if(phase_cuts[at]) { phase_last=at-1;break; }
            double candidates[33];int count=0;
            for(int k=-16;k<=16;k++) {
                int at=y+k;
                if(at>=0 && at<rows && valid[at] &&
                    ((line_first+y>=d->p.active_first)==(line_first+at>=d->p.active_first)))
                    candidates[count++]=magnitudes[at];
            }
            if(count>=3) {
                double median=rf_svhs_median(candidates,count),amplitude=0,amplitude_weight=0,weight=0;
                rf_complex_t sum={0,0};
                int phase_anchor=phase_reference_valid[y] ? y : -1;
                /* Cadence has proved this particular burst inconsistent.
                 * Select a measured trusted reference in this same segment;
                 * keep the original 45-degree agreement test unchanged. */
                for(int distance=1;phase_anchor<0 && distance<=16;distance++) {
                    for(int side=-1;side<=1;side+=2) {
                        int at=y+side*distance;
                        if(at<phase_first || at>phase_last || !phase_reference_valid[at] ||
                            ((line_first+y>=d->p.active_first)!=(line_first+at>=d->p.active_first)) ||
                            magnitudes[at]<.5*median || magnitudes[at]>1.7*median) continue;
                        phase_anchor=at;break;
                    }
                }
                for(int k=-16;k<=16;k++) {
                    int at=y+k;
                    if(at<0 || at>=rows || !valid[at] ||
                        ((line_first+y>=d->p.active_first)!=(line_first+at>=d->p.active_first)) ||
                        magnitudes[at]<.5*median || magnitudes[at]>1.7*median) continue;
                    double w=16+1-abs(k);
                    /* Burst amplitude has its own robust reference. A bad
                     * center phase must not exclude every healthy amplitude
                     * and fall back to huge single-line color AGC. */
                    amplitude+=w*magnitudes[at];amplitude_weight+=w;
                    /* Phase uses the same robust amplitude candidates, but
                     * does not cross a detected sustained phase step. Smaller
                     * unsupported changes retain the bounded smoothing window. */
                    if(at<phase_first || at>phase_last || !phase_reference_valid[at] || phase_anchor<0) continue;
                    double agreement=(canonical[at].re*canonical[phase_anchor].re+canonical[at].im*canonical[phase_anchor].im)
                        /(magnitudes[at]*magnitudes[phase_anchor]);
                    if(agreement<.70710678) continue;
                    weight+=w;
                    sum.re+=w*canonical[at].re/magnitudes[at];
                    sum.im+=w*canonical[at].im/magnitudes[at];
                }
                if(amplitude_weight) gain[y]=(150.0/700.0)/(amplitude/amplitude_weight);
                if(weight) {
                    if(hypot(sum.re,sum.im)>.65*weight) {
                        phase=-atan2(sum.im,sum.re)-track_step*y;
                        phase_supported=true;
                    }
                }
            }
        }
        if(svhs && !phase_supported) { render_valid[y]=false;gain[y]=0; }
        double scale=periods[y]/nominal;
        /* Display levels stay fixed while locked. SuperBeta may calibrate
         * once from a validated multi-line H grid, never individual rows. */
        double pixel_step=(win_end_us-win_start_us)*5.0*scale/d->p.width;
        double first_offset=win_start_us*5.0*scale+pixel_step*.5;
        double carrier_scale=d->cvbs_mode && d->format==GUI_RF_NTSC ? 0.0
            : 2.0*RF_PI*d->p.carrier_hz/RF_VIDEO_RATE;
        /* Chroma timing follows the actual demodulated line number: Full
         * mode starts at line 0, so VBI rows keep their true burst phase
         * instead of an active-line-shifted one (wrong hue on VBI rows). */
        double timing0=lines[y]-field_start-(line_first+y)*nominal
                      +first_offset*(1.0-nominal/periods[y]);
        double angle=phase+carrier_scale*timing0;
        double burst_center=(d->p.burst_start_us+d->p.burst_end_us)*2.5*scale;
        angle-=beta_step*(first_offset-burst_center)/periods[y];
        double rotate_re=cos(angle), rotate_im=sin(angle);
        double step_angle=carrier_scale*pixel_step*(1.0-nominal/periods[y]);
        step_angle-=beta_step*pixel_step/periods[y];
        double step_re=cos(step_angle), step_im=sin(step_angle);
        if(scratch && color && render_valid[y]) for(int k=0;k<6;k++) {
            double offset=(2.5+.2*k)*5.0*scale;
            double pos=lines[y]+offset+rf_svhs_c_delay(d)-d->sync_delay;
            rf_complex_t z={rf_svhs_c_read(d,false,pos),rf_svhs_c_read(d,true,pos)};
            double timing=lines[y]-field_start-(line_first+y)*nominal+offset*(1.0-nominal/periods[y]);
            z=rf_rotate(z,phase+carrier_scale*timing);
            quiet_c[y][k][0]=z.re*gain[y];
            quiet_c[y][k][1]=z.im*gain[y]*vswitch*(d->format==GUI_RF_NTSC ? -1.0 : 1.0);
        }

        draw.lines[y]=(rf_draw_line){lines[y], first_offset, pixel_step, rotate_re, rotate_im,
            step_re, step_im, gain[y], luma_wow[y], vswitch, color && (svhs ? render_valid[y] : valid[y]), d->display_blank_hz};
        if (d->cvbs_mode==2 && anchors[y] && line_first+y>=d->p.active_first) {
            double porch=0;
            double origin=lines[y]+d->luma_delay-d->sync_delay;
            for (int k=0;k<5;k++) porch+=rf_read(d,d->luma,origin+41+k);
            draw.lines[y].blank=rf_clamp(porch*.2,-25,25);
        }
    }
    rf_draw_field_pairs(&draw);
    if(scratch) {
        double noise=color ? rf_svhs_quiet_noise(quiet_c,render_valid,rows,line_first,d->p.active_first,d->p.height/2) : 0;
        rf_svhs_render_color(d,rows,line_first,parity,render_valid,color,noise);
    }
    }
    rf_publish_field(d, &map, parity, color, field_start, end_sample, callback, context);
    return true;
}
