#include "gui_rf_preview_render_internal.h"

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

bool rf_prepare_line_map(gui_rf_decoder_t *d, double field_start, int parity,
                         uint64_t end_sample, bool laserdisc, rf_line_map *map) {
    double nominal = d->p.line_us*5.0;
    double *lines = map->lines, *periods = map->periods, *luma_wow = map->luma_wow;
    bool *anchors = map->anchors;
    int measured_count = 0;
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
    map->rows = rows;
    map->frame_height = frame_height;
    map->line_first = line_first;
    map->active_x0 = active_x0;
    map->active_x1 = active_x1;
    map->win_start_us = win_start_us;
    map->win_end_us = win_end_us;
    map->average = average;
    return true;
}
