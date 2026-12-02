/* Field reconstruction and rendering for the GPL-3.0 RF preview. */
#include "gui_rf_preview_render_internal.h"
#include "gui_rf_preview_session.h"
#include "gui_rf_preview_geometry.h"
#include <stdio.h>

/* Prepared C occupies the two existing rings used only by MESECAM in
 * its own mutually exclusive profile. Original ci/cq are never overwritten. */
static double rf_svhs_c_delay(const gui_rf_decoder_t *d) {
    return d->chroma_delay-(d->svhs_reverse_prepared ? d->svhs_reverse_delay : 0);
}

static float rf_svhs_c_read(const gui_rf_decoder_t *d,bool quadrature,double pos) {
    const float *plane=quadrature ? d->cq : d->ci;
    if(d->svhs_reverse_prepared) plane=quadrature ? d->mesecam_q : d->mesecam_i;
    return rf_read(d,plane,pos);
}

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

/* Use a local half-amplitude crossing for the display clock. The field
 * detector uses a slower slice which can walk during vertical blanking.
 * Measure on the picture-bandwidth sync plane before the sync low-pass. */
static double rf_cvbs_display_edge(const gui_rf_decoder_t *d, double start) {
    double delay=d->sync_delay-d->sync_luma_delay;
    double edge=start-delay;
    int64_t center=(int64_t)floor(edge);
    if (center-6<(int64_t)d->low_first || center+10>(int64_t)d->low_last) return start;
    double porch=(rf_read(d,d->sync_luma,edge-5)+rf_read(d,d->sync_luma,edge-3))*.5;
    double tip=(rf_read(d,d->sync_luma,edge+6)+rf_read(d,d->sync_luma,edge+9))*.5;
    if (porch-tip < .45*(d->blank_est-d->sync_est)) return start;
    double level=(porch+tip)*.5;
    for (int64_t i=center-3; i<=center+3; i++) {
        float a=d->sync_luma[i & RF_RING_MASK], b=d->sync_luma[(i+1) & RF_RING_MASK];
        if (a>=level && b<level)
            return (double)i+(a-level)/(a-b)+delay;
    }
    return start;
}

static void rf_prepare_luma_wow(gui_rf_decoder_t *d, const double *periods,
                                const bool *anchors, int rows, double nominal,
                                double *factors) {
    double measured[RF_MAX_LINES], deviations[RF_MAX_LINES];
    int count=0;
    for (int y=0; y<rows; ++y) {
        double factor=periods[y]/nominal;
        factors[y]=factor;
        if (anchors[y] && anchors[y+1] && factor>=.98 && factor<=1.02)
            measured[count++]=factor;
    }
    if (count<rows/2) {
        for (int y=0; y<rows; ++y) factors[y]=d->luma_wow;
        return;
    }
    double median=rf_median(measured,count);
    for (int y=0; y<count; ++y) deviations[y]=fabs(measured[y]-median);
    double threshold=fmax(.001,15.0*rf_median(deviations,count));
    if (!d->have_luma_wow) {
        d->luma_wow=median;
        d->have_luma_wow=true;
    }
    double alpha=1.0/(d->format==GUI_RF_PAL ? 312.5 : 262.5);
    for (int y=0; y<rows; ++y) {
        double target=factors[y];
        if (!anchors[y] || !anchors[y+1] || target<.98 || target>1.02
            || fabs(target-median)>threshold) target=median;
        d->luma_wow=rf_clamp(d->luma_wow+(target-d->luma_wow)*alpha,.98,1.02);
        factors[y]=d->luma_wow;
    }
}

/* Chroma-only 2x2 averaging matches field-local display sampling. Both rows
 * belong to this actual field; luma and the other field are never averaged.
 * A weak burst supplies no color samples, so a valid neighbor is reused
 * without importing the weak line's noise. */
static void rf_render_rows(gui_rf_decoder_t *d, int first, int count, int parity,
                           bool first_valid, bool second_valid,
                           float field_rows[2][3][GUI_RF_FRAME_MAX_WIDTH]) {
    for (int x=0; x<d->p.width; x+=2) {
        int columns=x+1<d->p.width ? 2 : 1;
        double u=0.0,v=0.0; int samples=0;
        for (int r=0; r<count; ++r) if (r ? second_valid : first_valid) {
            for (int c=0; c<columns; ++c) {
                u+=field_rows[r][1][x+c]; v+=field_rows[r][2][x+c];
                samples++;
            }
        }
        if (samples) { u/=samples; v/=samples; }
        for (int r=0; r<count; ++r) {
            size_t row=(size_t)((first+r)*2+parity)*d->p.width*4u;
            for (int c=0; c<columns; ++c) {
                double luminance=field_rows[r][0][x+c];
                d->rgba[row+(x+c)*4u]=rf_byte(luminance+1.140*v);
                d->rgba[row+(x+c)*4u+1u]=rf_byte(luminance-.395*u-.581*v);
                d->rgba[row+(x+c)*4u+2u]=rf_byte(luminance+2.032*u);
                d->rgba[row+(x+c)*4u+3u]=255;
            }
        }
    }
}

static _Thread_local gui_rf_field_sink_t rf_field_sink;

gui_rf_field_sink_t gui_rf_decoder_swap_field_sink(gui_rf_field_sink_t sink) {
    gui_rf_field_sink_t previous = rf_field_sink;
    rf_field_sink = sink;
    return previous;
}

typedef struct {
    double start, first_offset, pixel_step, rotate_re, rotate_im, step_re, step_im, gain, wow;
    int vswitch;
    bool color;
    double blank;
} rf_draw_line;

typedef struct {
    gui_rf_decoder_t *decoder;
    int rows, parity, line_first, active_x0, active_x1;
    bool laserdisc;
    rf_draw_line lines[RF_MAX_LINES];
} rf_draw_field;

/* Each task owns whole row pairs, including the two-line chroma average. */
static void rf_draw_pairs(void *context,int first_pair,int end_pair) {
    rf_draw_field *f=context;
    gui_rf_decoder_t *d=f->decoder;
    rf_svhs_scratch_t *scratch=d->svhs_scratch;
    float field_rows[2][3][GUI_RF_FRAME_MAX_WIDTH];
    for (int y=2*first_pair;y<2*end_pair && y<f->rows;y++) {
        const rf_draw_line *line=&f->lines[y];
        double rotate_re=line->rotate_re,rotate_im=line->rotate_im;
        const bool active_line=f->line_first+y>=d->p.active_first;
        for (int x=0; x<d->p.width; ++x) {
            double offset=line->first_offset+x*line->pixel_step;
            double hz=rf_read(d,d->luma,line->start+offset+d->luma_delay-d->sync_delay);
            bool leveled=!d->full_frame
                       || (active_line && x>=f->active_x0 && x<f->active_x1);
            double luminance;
            if (d->p.beta_rotation && leveled) {
                /* Retain the validated Beta active-picture transfer exactly.
                 * VHS keeps the upstream monitor range below; Full-mode VBI
                 * and porches use the shared hybrid mapping for every tape. */
                luminance=rf_clamp((hz*line->wow-d->display_blank_hz)
                                   /(100.0*d->display_hz_ire),0.0,1.0);
            } else {
                double ire=(hz*line->wow-line->blank)/d->display_hz_ire;
                luminance=leveled ? rf_display_level(ire/100.0)
                    : rf_clamp((ire-d->p.hybrid_black_ire)/d->p.hybrid_span_ire,0.0,1.0);
            }
            double u=0.0,v=0.0;
            if (line->color) {
                double pos=line->start+offset+rf_svhs_c_delay(d)-d->sync_delay;
                double re=rf_svhs_c_read(d,false,pos),im=rf_svhs_c_read(d,true,pos);
                u=(re*rotate_re-im*rotate_im)*line->gain;
                /* With e^-i(w*t), NTSC color-under U*cos+V*sin yields
                 * U-iV. The .NET path instead multiplies by -cos((fsc+fcc)t),
                 * conjugating it before its negative-U/negative-V renderer.
                 * We skip that upconversion, so recover V from -Im here.
                 * PAL uses its separately resolved swinging-burst basis. */
                double imaginary=re*rotate_im+im*rotate_re;
                v=imaginary*line->gain*line->vswitch*(!f->laserdisc && d->format==GUI_RF_NTSC ? -1.0 : 1.0);
            }
            if(d->signal) rf_store_signal(d,x,y,(hz*line->wow-line->blank)/d->display_hz_ire,u,v);
            double next_re=rotate_re*line->step_re-rotate_im*line->step_im;
            rotate_im=rotate_im*line->step_re+rotate_re*line->step_im; rotate_re=next_re;
            field_rows[y&1][0][x]=(float)luminance;
            field_rows[y&1][1][x]=(float)u;
            field_rows[y&1][2][x]=(float)v;
            if(scratch) {
                scratch->color_rows[0][y][x]=(float)luminance;
                scratch->color_rows[1][y][x]=(float)u;
                scratch->color_rows[2][y][x]=(float)v;
            }
        }
        if (!scratch && ((y&1) || y+1==f->rows)) {
            int first=y&~1;
            rf_render_rows(d,first,y-first+1,f->parity,f->lines[first].color,line->color,field_rows);
        }
    }
}

bool rf_render_field(gui_rf_decoder_t *d, double field_start, int parity,
                            uint64_t end_sample, gui_rf_frame_callback_t callback,
                            void *context) {
    d->svhs_reverse_prepared=false;
    double lines[RF_MAX_LINES+1], periods[RF_MAX_LINES];
    rf_complex_t burst[RF_MAX_LINES], corrected[RF_MAX_LINES];
    double magnitudes[RF_MAX_LINES], gain[RF_MAX_LINES], luma_wow[RF_MAX_LINES];
    bool valid[RF_MAX_LINES], anchors[RF_MAX_LINES+1];
    int measured_count=0, burst_count=0;
    double nominal = d->p.line_us*5.0;
    const bool laserdisc=rf_laserdisc(d);
    const bool svhs=d->profile==GUI_RF_PROFILE_PAL_SVHS || d->profile==GUI_RF_PROFILE_NTSC_SVHS;
    rf_svhs_scratch_t *scratch = d->svhs_scratch;
    rf_complex_t canonical[RF_MAX_LINES];
    double quiet_c[RF_MAX_LINES][6][2];
    bool phase_cuts[RF_MAX_LINES];
    bool phase_reference_valid[RF_MAX_LINES],render_valid[RF_MAX_LINES];
    /* Full mode renders from the field boundary (line 0) so the VBI shows;
     * Active mode crops to the profile's active lines. Unmeasured VBI rows
     * (EQ/broad pulses carry no H anchors) fall back to nominal positions. */
    const int line_first = d->full_frame ? 0 : d->p.active_first;
    /* Full mode widens the horizontal window to the whole line so the sync
     * tip and the color burst render (with their decoded chroma). */
    const double win_start_us = d->full_frame ? 0.0 : d->p.active_start_us;
    const double win_end_us = d->full_frame ? d->p.line_us : d->p.active_end_us;
    /* Hybrid level split (tbc-tools OutputWriter hybrid mode): only the
     * active horizontal window of active lines keeps the leveled mapping.
     * The split is positional, like tbc's activeVideoStart/End check: the
     * rendered window and the active area stay the same fraction of the
     * line at any per-line tape-speed scale. */
    const int active_x0 = (int)ceil(d->p.active_start_us*d->p.width/d->p.line_us-.5);
    const int active_x1 = (int)ceil(d->p.active_end_us*d->p.width/d->p.line_us-.5);
    int field_lines=d->format==GUI_RF_PAL ? (parity==0 ? 312 : 313)
                                         : (parity==0 ? 263 : 262);
    /* Full mode renders every field line, so the woven frame is twice the
     * taller parity's line count (PAL 2x313=626, NTSC 2x263=526); Active
     * mode keeps the profile's cropped active rows and 576/480 height. */
    const int rows = d->full_frame ? field_lines : d->p.height/2;
    const int frame_height = d->full_frame
        ? (d->format==GUI_RF_PAL ? 313 : 263)*2 : d->p.height;
    double average=((double)end_sample*.25-field_start)/field_lines;
    average=rf_clamp(average,nominal*.98,nominal*1.02);
    for (int y=0; y<=rows; ++y) {
        bool measured;
        int line=line_first+y;
        double target=y ? lines[y-1]+average : field_start+line*average;
        lines[y]=rf_nearest_h(d,target,nominal*.30,&measured);
        anchors[y]=measured;
        if (measured && y<rows) measured_count++;
    }
    if (measured_count < rows*3/4) {
        d->ready_fields=0;
        rf_reject_field(d,RF_REJECT_LINE_MAP,"insufficient measured line sync");
        return false;
    }
    if (d->cvbs_mode && d->format==GUI_RF_NTSC) {
        for (int y=0;y<=rows;y++) if (anchors[y])
            lines[y]=rf_cvbs_display_edge(d,lines[y]);
    }
    /* Fill missing H pulses between real neighboring anchors. Never replace
     * every line's measured timing by a nominal constant line length. */
    for (int y=0; y<=rows; ++y) if (!anchors[y]) {
        int left=y-1, right=y+1;
        while (left>=0 && !anchors[left]) left--;
        while (right<=rows && !anchors[right]) right++;
        if (left>=0 && right<=rows)
            lines[y]=lines[left]+(lines[right]-lines[left])*(y-left)/(right-left);
    }
    /* Equalizers and broad pulses are absent from the H-anchor list. In
     * Full view their actual leading edges still locate the blanking lines. */
    if (d->cvbs_mode && d->format==GUI_RF_NTSC && d->full_frame) {
        for (int y=0; y<d->p.active_first; ++y) if (!anchors[y])
            lines[y]=rf_cvbs_display_edge(d,lines[y]);
    }
    for (int y=0; y<rows; ++y)
        periods[y]=rf_clamp(lines[y+1]-lines[y], nominal*.8, nominal*1.2);
    if (laserdisc) {
        for (int y=0; y<rows; ++y) luma_wow[y]=1.0;
    } else {
        rf_prepare_luma_wow(d,periods,anchors,rows,nominal,luma_wow);
        rf_prepare_display_levels(d);
    }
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
    if (d->parallel) d->parallel(d->draw_context,rf_draw_pairs,&draw,(rows+1)/2,4);
    else rf_draw_pairs(&draw, 0, (rows+1)/2);
    if(scratch) {
        double noise=color ? rf_svhs_quiet_noise(quiet_c,render_valid,rows,line_first,d->p.active_first,d->p.height/2) : 0;
        rf_svhs_render_color(d,rows,line_first,parity,render_valid,color,noise);
    }
    }
    /* PAL parity-0 (312 lines) can never write row 624 and NTSC parity-1
     * never writes row 525; each field clears its own beyond-last row so no
     * stale content survives from earlier geometry or mode switches. */
    if (rows*2+parity<frame_height)
        memset(&d->rgba[(size_t)(rows*2+parity)*d->p.width*4u],0,
               (size_t)d->p.width*4u);
    d->svhs_reverse_prepared=false;
    if (rf_field_sink.callback) {
        int active_x = d->full_frame ? active_x0 : 0;
        int active_width = d->full_frame ? active_x1 - active_x0 : d->p.width;
        int active_y = d->full_frame ? d->p.active_first : 0;
        int active_height = d->p.height / 2;
        if (active_height > rows - active_y) active_height = rows - active_y;
        rf_field_sink.callback(rf_field_sink.context, d->rgba, d->p.width, rows, parity,
            (uint64_t)llround(fmax(field_start, 0.0) * 4.0),
            active_x, active_y, active_width, active_height);
    }
    d->status.fields_decoded++;
    d->status.fields_accepted++;
    d->status.h_locked=true;
    d->status.v_locked=true;
    d->last_level_field=end_sample/4u;
    d->status.line_period_us=average/5.0;
    d->ready_color[parity]=color;
    d->ready_fields|=1u<<parity;
    if (d->ready_fields==3u) {
        d->status.frames_decoded++;
        d->status.color_locked=d->ready_color[0] && d->ready_color[1];
        snprintf(d->status.reason,sizeof(d->status.reason),"%s %s",
                 gui_rf_profile_name(d->profile),
                 d->status.color_locked ? "color locked" :
                    rf_secam_fm(d) ? "luma locked; acquiring FM color" : "luma locked; weak burst");
        if (callback) callback(context,d->rgba,d->p.width,frame_height,end_sample,&d->status);
        d->ready_fields=0;
    }
    return true;
}

bool gui_rf_decoder_enable_signal_scope(gui_rf_decoder_t *d) {
    if (!d->signal) {
        d->signal = calloc((size_t)GUI_RF_FRAME_MAX_WIDTH * ((GUI_RF_FRAME_MAX_HEIGHT + 1) / 2) * 3,
                          sizeof(int16_t));
    }
    return d->signal != NULL;
}

const int16_t *gui_rf_decoder_signal_scope(const gui_rf_decoder_t *d) {
    return d->signal;
}

void gui_rf_decoder_set_parallel_renderer(gui_rf_decoder_t *d, gui_rf_parallel_fn parallel, void *context) {
    d->parallel = parallel;
    d->draw_context = context;
}
