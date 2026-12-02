#ifndef GUI_RF_PREVIEW_RENDER_INTERNAL_H
#define GUI_RF_PREVIEW_RENDER_INTERNAL_H

#include "gui_rf_preview_internal.h"
#include <stdlib.h>

/* Prepared C occupies the two existing rings used only by MESECAM in
 * its own mutually exclusive profile. Original ci/cq are never overwritten. */
static inline double rf_svhs_c_delay(const gui_rf_decoder_t *d) {
    return d->chroma_delay-(d->svhs_reverse_prepared ? d->svhs_reverse_delay : 0);
}

static inline float rf_svhs_c_read(const gui_rf_decoder_t *d,bool quadrature,double pos) {
    const float *plane=quadrature ? d->cq : d->ci;
    if(d->svhs_reverse_prepared) plane=quadrature ? d->mesecam_q : d->mesecam_i;
    return rf_read(d,plane,pos);
}

typedef struct {
    double lines[RF_MAX_LINES + 1], periods[RF_MAX_LINES], luma_wow[RF_MAX_LINES];
    bool anchors[RF_MAX_LINES + 1];
    int rows, frame_height, line_first, active_x0, active_x1;
    double win_start_us, win_end_us, average;
} rf_line_map;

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

bool rf_prepare_line_map(gui_rf_decoder_t *d, double field_start, int parity,
                         uint64_t end_sample, bool laserdisc, rf_line_map *map);
void rf_draw_field_pairs(rf_draw_field *draw);
void rf_publish_field(gui_rf_decoder_t *d, const rf_line_map *map, int parity, bool color,
                      double field_start, uint64_t end_sample, gui_rf_frame_callback_t callback,
                      void *context);

static inline uint8_t rf_byte(double value) {
    /* Three calls per preview pixel: clamp then add-and-truncate instead of
     * a libm lrint per call (same result except on exact .5 values). */
    return (uint8_t)(rf_clamp(value*255.0, 0.0, 255.0) + 0.5);
}

/* Scope samples retain pre-display level and per-pixel chroma before RGB clipping. */
static inline void rf_store_signal(gui_rf_decoder_t *d, int x, int y, double ire, double u, double v) {
    int16_t *pixel=d->signal+((size_t)y*d->p.width+x)*3;
    pixel[0]=(int16_t)lrint(rf_clamp(ire*64,-32768,32767));
    pixel[1]=(int16_t)lrint(rf_clamp(u*4096,-32768,32767));
    pixel[2]=(int16_t)lrint(rf_clamp(v*4096,-32768,32767));
}

static int rf_compare_double(const void *a, const void *b) {
    double x=*(const double *)a, y=*(const double *)b;
    return x<y ? -1 : x>y;
}

static inline double rf_median(double *values, int count) {
    qsort(values,(size_t)count,sizeof(*values),rf_compare_double);
    return count&1 ? values[count/2] : (values[count/2-1]+values[count/2])*.5;
}

bool rf_render_secam_field(gui_rf_decoder_t *d, const double *lines,
                                  const double *periods, const double *luma_wow,
                                  int rows, int line_first, int parity,
                                  double field_start);
bool rf_svhs_reverse_prepare(gui_rf_decoder_t *d,const double *lines,
                                     const double *periods,int rows);
double rf_svhs_median(double *values,int count);
double rf_svhs_quiet_noise(double quiet[RF_MAX_LINES][6][2],const bool *valid,
                                  int rows,int line_first,int active_first,int active_rows);
void rf_svhs_render_color(gui_rf_decoder_t *d,int rows,int line_first,int parity,
                                 const bool *valid,bool color,double noise);
void rf_svhs_phase_cuts(const rf_complex_t *canonical,const double *magnitudes,
                               const bool *valid,int rows,int line_first,int active_first,
                               bool *cuts);

#endif
