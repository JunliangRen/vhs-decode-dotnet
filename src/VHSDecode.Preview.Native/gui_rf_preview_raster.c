#include "gui_rf_preview_render_internal.h"
#include <stdio.h>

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

gui_rf_field_sink_t gui_rf_decoder_swap_field_sink(gui_rf_decoder_t *d, gui_rf_field_sink_t sink) {
    gui_rf_field_sink_t previous = d->field_sink;
    d->field_sink = sink;
    return previous;
}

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

void rf_draw_field_pairs(rf_draw_field *draw) {
    gui_rf_decoder_t *d = draw->decoder;
    if (d->parallel) d->parallel(d->draw_context, rf_draw_pairs, draw, (draw->rows + 1) / 2, 4);
    else rf_draw_pairs(draw, 0, (draw->rows + 1) / 2);
}

void rf_publish_field(gui_rf_decoder_t *d, const rf_line_map *map, int parity, bool color,
                      double field_start, uint64_t end_sample, gui_rf_frame_callback_t callback,
                      void *context) {
    int rows = map->rows, frame_height = map->frame_height;
    int active_x0 = map->active_x0, active_x1 = map->active_x1;
    double average = map->average;
    /* PAL parity-0 (312 lines) can never write row 624 and NTSC parity-1
     * never writes row 525; each field clears its own beyond-last row so no
     * stale content survives from earlier geometry or mode switches. */
    if (rows*2+parity<frame_height)
        memset(&d->rgba[(size_t)(rows*2+parity)*d->p.width*4u],0,
               (size_t)d->p.width*4u);
    d->svhs_reverse_prepared=false;
    if (d->field_sink.callback) {
        int active_x = d->full_frame ? active_x0 : 0;
        int active_width = d->full_frame ? active_x1 - active_x0 : d->p.width;
        int active_y = d->full_frame ? d->p.active_first : 0;
        int active_height = d->p.height / 2;
        if (active_height > rows - active_y) active_height = rows - active_y;
        d->field_sink.callback(d->field_sink.context, d->rgba, d->p.width, rows, parity,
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
