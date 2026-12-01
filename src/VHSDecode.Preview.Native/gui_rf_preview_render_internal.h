#ifndef GUI_RF_PREVIEW_RENDER_INTERNAL_H
#define GUI_RF_PREVIEW_RENDER_INTERNAL_H

#include "gui_rf_preview_internal.h"
#include <stdlib.h>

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
