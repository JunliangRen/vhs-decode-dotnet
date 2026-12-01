/* S-VHS color reconstruction for the GPL-3.0 RF preview. */
#include "gui_rf_preview_render_internal.h"
#include "gui_rf_preview_filters.h"
#include "gui_rf_preview_geometry.h"
#include <float.h>

bool rf_svhs_reverse_prepare(gui_rf_decoder_t *d,const double *lines,
                                     const double *periods,int rows) {
    enum { CHUNK=1024, PAD=128 };
    double shift=d->chroma_delay-d->svhs_reverse_delay-d->sync_delay;
    /* All quiet/active reads have an offset inside this measured line.
     * Cover their union plus interpolation margin before publishing the
     * prepared ring; this does not assume perfectly ordered H anchors. */
    double minimum=lines[0]+shift,maximum=minimum+periods[0];
    for(int y=1;y<rows;y++) {
        minimum=fmin(minimum,lines[y]+shift);
        maximum=fmax(maximum,lines[y]+periods[y]+shift);
    }
    int64_t first=(int64_t)floor(minimum)-16;
    int64_t last=(int64_t)ceil(maximum)+16;
    if(first<0 || first<(int64_t)d->low_first || last+PAD>(int64_t)d->low_last || last<=first) return false;
    int64_t start=first;
#if GUI_RF_PACKED_IQ
    /* Each lane owns one chunk's I or Q recursive state. Pair only two
     * complete chunks; scalar tails retain their exact pad and end point. */
    for(;start+2*CHUNK<=last;start+=2*CHUNK) {
        rf_biquad4_t filters[2]={0};
        for(int s=0;s<2;s++) for(int lane=0;lane<4;lane++) {
            const rf_biquad_t *f=&d->svhs_reverse_lp[s];
            filters[s].b0[lane]=f->b0;filters[s].b1[lane]=f->b1;filters[s].b2[lane]=f->b2;
            filters[s].a1[lane]=f->a1;filters[s].a2[lane]=f->a2;
        }
        for(int k=CHUNK+PAD-1;k>=0;k--) {
            unsigned a=(unsigned)((start+k)&RF_RING_MASK);
            unsigned b=(unsigned)((start+CHUNK+k)&RF_RING_MASK);
            __m128 value=_mm_setr_ps(d->ci[a],d->cq[a],d->ci[b],d->cq[b]);
            value=rf_filter4_sample(&filters[0],value);
            value=rf_filter4_sample(&filters[1],value);
            if(k<CHUNK) {
                float out[4];_mm_storeu_ps(out,value);
                d->mesecam_i[a]=out[0];d->mesecam_q[a]=out[1];
                d->mesecam_i[b]=out[2];d->mesecam_q[b]=out[3];
            }
        }
    }
#endif
    for(;start<last;start+=CHUNK) {
        int take=(int)(last-start);if(take>CHUNK) take=CHUNK;
        rf_biquad_t fi[2]={d->svhs_reverse_lp[0],d->svhs_reverse_lp[1]};
        rf_biquad_t fq[2]={d->svhs_reverse_lp[0],d->svhs_reverse_lp[1]};
        /* With the largest pole radius .7955,128samples suppress the
         * chunk-end initialization below1e-12, beneath float32 precision. */
        for(int k=take+PAD-1;k>=0;k--) {
            unsigned at=(unsigned)((start+k)&RF_RING_MASK);
            float re=d->ci[at],im=d->cq[at];
            for(int s=0;s<2;s++) {
                re=rf_filter_sample(&fi[s],re);im=rf_filter_sample(&fq[s],im);
            }
            if(k<take) {d->mesecam_i[at]=re;d->mesecam_q[at]=im;}
        }
    }
    d->svhs_reverse_first=first;d->svhs_reverse_last=last;
    d->svhs_reverse_prepared=true;
    return true;
}

/* In-place selection for finite S-VHS samples. The selected rank is exact;
 * the rest of the temporary array is deliberately left unordered. */
static double rf_svhs_nth(double *values,int count,int rank) {
    int first=0,last=count-1;
    while(first<last) {
        int middle=first+(last-first)/2;
        double a=values[first],b=values[middle],c=values[last];
        double pivot=a<b ? (b<c ? b : a<c ? c : a)
                         : (a<c ? a : b<c ? c : b);
        int lower=first,at=first,upper=last;
        /* Three-way partition avoids repeatedly visiting equal populations. */
        while(at<=upper) {
            if(values[at]<pivot) {
                double value=values[at];values[at++]=values[lower];values[lower++]=value;
            } else if(values[at]>pivot) {
                double value=values[at];values[at]=values[upper];values[upper--]=value;
            } else at++;
        }
        if(rank<lower) last=lower-1;
        else if(rank>upper) first=upper+1;
        else return values[rank];
    }
    return values[rank];
}

double rf_svhs_median(double *values,int count) {
    /* The generic comparator treats -0 and +0 as equal. Preserve its exact
     * chosen zero sign in that degenerate case by retaining the old path. */
    for(int at=0;at<count;at++) {
        uint64_t bits;memcpy(&bits,&values[at],sizeof(bits));
        if(bits==UINT64_C(0x8000000000000000)) return rf_median(values,count);
    }
    int middle=count/2;
    double upper=rf_svhs_nth(values,count,middle);
    if(count&1) return upper;
    /* All earlier positions are <= the selected upper middle, so their
     * maximum is exactly the lower middle, including repeated medians. */
    double lower=values[0];
    for(int at=1;at<middle;at++) if(values[at]>lower) lower=values[at];
    return (lower+upper)*.5;
}

/* FM frequencies change with physical tape/clock speed, not ADC amplitude.
 * Estimate only from neighboring measured H anchors; missing or grossly
 * stretched lines cannot modulate display levels. Median/MAD rejection and
 * approximately one-field smoothing keep this independent of noisy porch
 * pixels. This deliberately corrects only a small trustworthy speed range. */

/* Field-local U/V have already had recording-track and PAL burst phase
 * removed. Preserve the original adjacent-line PAL cancellation, then use
 * only agreeing neighboring pairs; no luma, opposite field, or temporal
 * history participates in color averaging. All row storage is decoder-owned. */

/* Quiet C need not be zero: remove a measured phase/line-class template,
 * then estimate its incoherent residual AFTER the existing pair/2H weights. */
double rf_svhs_quiet_noise(double quiet[RF_MAX_LINES][6][2],const bool *valid,
                                  int rows,int line_first,int active_first,int active_rows) {
    double reference[4][6][2]={0},values[RF_MAX_LINES];
    for(int group=0;group<4;group++) for(int k=0;k<6;k++) for(int c=0;c<2;c++) {
        int count=0;
        for(int y=group;y<rows;y+=4) if(valid[y] && line_first+y>=active_first && line_first+y<active_first+active_rows)
            values[count++]=quiet[y][k][c];
        if(count<8) return 0;
        reference[group][k][c]=rf_svhs_median(values,count);
    }
    for(int y=0;y<rows;y++) if(valid[y]) for(int k=0;k<6;k++) for(int c=0;c<2;c++)
        quiet[y][k][c]-=reference[y&3][k][c];
    int count=0;
    for(int y=2;y+3<rows;y+=2) {
        bool use=true;
        for(int k=-2;k<=3;k++) if(!valid[y+k] || line_first+y+k<active_first || line_first+y+k>=active_first+active_rows) use=false;
        if(!use) continue;
        double power=0;
        for(int k=0;k<6;k++) for(int c=0;c<2;c++) {
            double v=.125*(quiet[y-2][k][c]+quiet[y-1][k][c]+quiet[y+2][k][c]+quiet[y+3][k][c])
                +.25*(quiet[y][k][c]+quiet[y+1][k][c]);
            power+=v*v/6;
        }
        values[count++]=power;
    }
    if(count<32) return 0;
    qsort(values,(size_t)count,sizeof(*values),rf_compare_double);
    /* A Wiener variance uses mean power; winsorize the highest decile
     * rather than underestimating it with the median power. */
    double ceiling=values[count*9/10],power=0;
    for(int k=0;k<count;k++) power+=fmin(values[k],ceiling);
    return power/count;
}

enum { RF_SVHS_CHROMA_SUPPORT_PIXELS = 16 };

/* A large isolated PAL chroma excursion can dominate the pair average.
 * Require a near-neutral reference, a much weaker sibling, and low support
 * for the excursion on every adjacent source line before using the sibling. */
static void rf_svhs_limit_isolated_chroma(const rf_svhs_scratch_t *scratch, int y, int x,
                                       const double *pair_u, const double *pair_v,
                                       const double *pair_y, double severe,
                                       double *u, double *v) {
    const double reference_u = .5 * (pair_u[0] + pair_u[2]);
    const double reference_v = .5 * (pair_v[0] + pair_v[2]);
    double du = *u - reference_u;
    double dv = *v - reference_v;
    double center_distance = du*du + dv*dv;
    if (center_distance < .16*severe ||
        reference_u*reference_u + reference_v*reference_v > .10*.10 ||
        fabs(pair_y[0] - pair_y[1]) > .045 || fabs(pair_y[2] - pair_y[1]) > .045)
        return;

    double line_u[2], line_v[2], delta_u[2], delta_v[2], distance[2];
    for (int line=0; line<2; ++line) {
        int row = y + line;
        line_u[line] = .5*(scratch->color_rows[1][row][x] + scratch->color_rows[1][row][x+1]);
        line_v[line] = .5*(scratch->color_rows[2][row][x] + scratch->color_rows[2][row][x+1]);
        delta_u[line] = line_u[line] - reference_u;
        delta_v[line] = line_v[line] - reference_v;
        distance[line] = delta_u[line]*delta_u[line] + delta_v[line]*delta_v[line];
    }
    int good = distance[0] <= distance[1] ? 0 : 1;
    int bad = 1 - good;
    du = delta_u[bad] - delta_u[good];
    dv = delta_v[bad] - delta_v[good];
    if (distance[bad] < severe || distance[good]*9 > distance[bad] ||
        distance[good] >= center_distance || du*du + dv*dv < severe)
        return;

    double y_good = .5*(scratch->color_rows[0][y+good][x] + scratch->color_rows[0][y+good][x+1]);
    if (fabs(y_good - pair_y[1]) > .025)
        return;

    /* Judge the line before clipping, using the same YUV-to-RGB matrix as
     * the renderer. Burst AGC can overestimate a real stripe. Reserve a
     * factor of 1/0.70 for uncertain chroma gain, then 15% RGB headroom. */
    double y_bad = 2*pair_y[1] - y_good;
    double checked_u = .70*line_u[bad];
    double checked_v = .70*line_v[bad];
    double red = y_bad + 1.140*checked_v;
    double green = y_bad - .395*checked_u - .581*checked_v;
    double blue = y_bad + 2.032*checked_u;
    if (red >= -.15 && red <= 1.15 && green >= -.15 && green <= 1.15 &&
        blue >= -.15 && blue <= 1.15)
        return;
    red = y_good + 1.140*line_v[good];
    green = y_good - .395*line_u[good] - .581*line_v[good];
    blue = y_good + 2.032*line_u[good];
    if (red < 0 || red > 1 || green < 0 || green > 1 || blue < 0 || blue > 1)
        return;

    /* Checking actual flank lines preserves a coherent stripe even if it
     * crosses a pair boundary and its color is diluted in the pair mean. */
    for (int side=0; side<2; ++side) {
        int first = side ? y+2 : y-2;
        for (int line=0; line<2; ++line) {
            int row = first + line;
            double su = .5*(scratch->color_rows[1][row][x] + scratch->color_rows[1][row][x+1]) - reference_u;
            double sv = .5*(scratch->color_rows[2][row][x] + scratch->color_rows[2][row][x+1]) - reference_v;
            if (3*(su*delta_u[bad] + sv*delta_v[bad]) >= distance[bad])
                return;
        }
        int column = side ? x+3 : x-2;
        double su = scratch->color_rows[1][y+good][column] - line_u[good];
        double sv = scratch->color_rows[2][y+good][column] - line_v[good];
        if (su*su + sv*sv > .050*.050 ||
            fabs(scratch->color_rows[0][y+good][column] - y_good) > .045)
            return;

        /* Persistent color on the suspect line can be a real thin stripe.
         * Look roughly one microsecond to each side of this local excursion. */
        column = x + (side ? RF_SVHS_CHROMA_SUPPORT_PIXELS : -RF_SVHS_CHROMA_SUPPORT_PIXELS);
        const float *bad_u = scratch->color_rows[1][y+bad];
        const float *bad_v = scratch->color_rows[2][y+bad];
        su = .5*(bad_u[column] + bad_u[column+1]) - reference_u;
        sv = .5*(bad_v[column] + bad_v[column+1]) - reference_v;
        if (2*(su*delta_u[bad] + sv*delta_v[bad]) >= distance[bad])
            return;
    }

    /* Use the sibling chroma for this pair; the field renderer owns Y. */
    *u = line_u[good];
    *v = line_v[good];
}

void rf_svhs_render_color(gui_rf_decoder_t *d,int rows,int line_first,int parity,
                                 const bool *valid,bool color,double noise) {
    rf_svhs_scratch_t *scratch = d->svhs_scratch;
    const int columns=(d->p.width+1)/2;
    const int active_end=d->p.active_first+d->p.height/2;
    int c0=d->full_frame ? (int)ceil(d->p.active_start_us/d->p.line_us*d->p.width*.5) : 0;
    int c1=d->full_frame ? (int)floor(d->p.active_end_us/d->p.line_us*d->p.width*.5) : columns;
    /* Ignore residuals below two blue-channel output-code RMS levels. */
    const bool denoise=color && noise>8.0/(255.0*255.0*2.032*2.032);
    const bool limit_isolated=denoise && d->format==GUI_RF_PAL;
    const double severe=fmax(.12*.12,16.0*noise);
    for(int y=0;y<rows;y+=2) for(int x=0;x<d->p.width;x+=2) {
        double pair_u[3]={0},pair_v[3]={0},pair_y[3]={0},counts[3]={0};
        for(int pair=0;pair<3;pair++) {
            int first=y+2*(pair-1);
            for(int dy=0;dy<2;dy++) {
                int other=first+dy;
                if(other<0 || other>=rows || !valid[other] ||
                    ((line_first+y>=d->p.active_first)!=(line_first+other>=d->p.active_first))) continue;
                for(int dx=0;dx<2 && x+dx<d->p.width;dx++) {
                    pair_y[pair]+=scratch->color_rows[0][other][x+dx];
                    pair_u[pair]+=scratch->color_rows[1][other][x+dx];
                    pair_v[pair]+=scratch->color_rows[2][other][x+dx];counts[pair]++;
                }
            }
            if(counts[pair]) { pair_y[pair]/=counts[pair];pair_u[pair]/=counts[pair];pair_v[pair]/=counts[pair]; }
        }
        double u=pair_u[1],v=pair_v[1];
        if(limit_isolated && line_first+y-2>=d->p.active_first && line_first+y+3<active_end &&
           x-RF_SVHS_CHROMA_SUPPORT_PIXELS>=2*c0 && x+RF_SVHS_CHROMA_SUPPORT_PIXELS+1<2*c1 &&
           counts[0]==4 && counts[1]==4 && counts[2]==4)
            rf_svhs_limit_isolated_chroma(scratch,y,x,pair_u,pair_v,pair_y,severe,&u,&v);
        double su=2*u,sv=2*v,weight=2;
        if(counts[1]) for(int pair=0;pair<3;pair+=2) if(counts[pair]) {
            double dy=pair_y[pair]-pair_y[1],du=pair_u[pair]-u,dv=pair_v[pair]-v;
            double w=fmax(0,1-fabs(dy)/.10)*fmax(0,1-(du*du+dv*dv)/.04);
            su+=w*pair_u[pair];sv+=w*pair_v[pair];weight+=w;
        }
        u=color ? su/weight : 0;v=color ? sv/weight : 0;
        scratch->nr_pair[0][y/2][x/2]=u;scratch->nr_pair[1][y/2][x/2]=v;
        scratch->nr_pair[2][y/2][x/2]=pair_y[1];
        scratch->nr_valid[y/2]=counts[1]>0;
    }
    const int pairs=(rows+1)/2;
    int r0=(d->p.active_first-line_first+1)/2;
    int r1=(active_end-line_first+1)/2;
    if(r0<0) r0=0;
    if(r1>pairs) r1=pairs;
    /* Horizontal 5-column moments and vertical triangular 9-pair sums keep
     * a nonnegative-response kernel using constant-cost differences. */
    if(denoise) {
        for(int c=0;c<5;c++) {
            memset(scratch->nr_vertical[c],0,(size_t)columns*sizeof(double));
            memset(scratch->nr_derivative[c],0,(size_t)columns*sizeof(double));
        }
        for(int r=r0;r<r1;r++) if(scratch->nr_valid[r]) {
            double sums[5]={0};
            for(int x=c0;x<c1;x++) {
                if(x==c0) {
                    for(int at=c0;at<c1 && at<=c0+2;at++) {
                        double u=scratch->nr_pair[0][r][at],v=scratch->nr_pair[1][r][at],y=scratch->nr_pair[2][r][at];
                        sums[0]+=u;sums[1]+=v;sums[2]+=u*u+v*v;sums[3]+=y;sums[4]+=y*y;
                    }
                } else {
                    int add=x+2,remove=x-3;
                    if(add<c1) {
                        double u=scratch->nr_pair[0][r][add],v=scratch->nr_pair[1][r][add],y=scratch->nr_pair[2][r][add];
                        sums[0]+=u;sums[1]+=v;sums[2]+=u*u+v*v;sums[3]+=y;sums[4]+=y*y;
                    }
                    if(remove>=c0) {
                        double u=scratch->nr_pair[0][r][remove],v=scratch->nr_pair[1][r][remove],y=scratch->nr_pair[2][r][remove];
                        sums[0]-=u;sums[1]-=v;sums[2]-=u*u+v*v;sums[3]-=y;sums[4]-=y*y;
                    }
                }
                for(int c=0;c<5;c++) scratch->nr_rows[c][r][x]=sums[c];
            }
        }
    }
    int valid_rows=0,weighted_rows=0,derivative_rows=0;
    for(int r=0;r<pairs;r++) {
        double inverse[6]={0};
        if(denoise && r>=r0 && r<r1) {
            if(r==r0) {
                for(int at=r0;at<r1 && at<=r0+4;at++) if(scratch->nr_valid[at]) {
                    int w=r0+5-at;weighted_rows+=w;valid_rows++;
                    for(int c=0;c<5;c++) for(int x=c0;x<c1;x++)
                        scratch->nr_vertical[c][x]+=w*scratch->nr_rows[c][at][x];
                }
                for(int at=r0;at<r1 && at<=r0+5;at++) if(scratch->nr_valid[at]) {
                    int sign=at==r0 ? -1 : 1;derivative_rows+=sign;
                    for(int c=0;c<5;c++) for(int x=c0;x<c1;x++)
                        scratch->nr_derivative[c][x]+=sign*scratch->nr_rows[c][at][x];
                }
            } else {
                int add=r+5,remove=r-5;
                bool have_add=add<r1 && scratch->nr_valid[add];
                bool have_center=scratch->nr_valid[r];
                bool have_remove=remove>=r0 && scratch->nr_valid[remove];
                weighted_rows+=derivative_rows;
                derivative_rows+=(int)have_add-2*(int)have_center+(int)have_remove;
                if(r+4<r1 && scratch->nr_valid[r+4]) valid_rows++;
                if(have_remove) valid_rows--;
                for(int c=0;c<5;c++) {
                    const double *a=have_add ? scratch->nr_rows[c][add] : scratch->nr_zero;
                    const double *b=have_center ? scratch->nr_rows[c][r] : scratch->nr_zero;
                    const double *z=have_remove ? scratch->nr_rows[c][remove] : scratch->nr_zero;
                    for(int x=c0;x<c1;x++) {
                        double derivative=scratch->nr_derivative[c][x];
                        scratch->nr_vertical[c][x]+=derivative;
                        scratch->nr_derivative[c][x]=derivative+a[x]-2*b[x]+z[x];
                    }
                }
            }
            if(weighted_rows) for(int n=1;n<=5;n++) inverse[n]=1.0/(weighted_rows*n);
        }
        for(int x=0;x<columns;x++) {
        double u=scratch->nr_pair[0][r][x],v=scratch->nr_pair[1][r][x];
        if(denoise && scratch->nr_valid[r] && r>=r0 && r<r1 && x>=c0 && x<c1) {
            int left=x-2>c0 ? x-2 : c0,right=x+3<c1 ? x+3 : c1;
            if(valid_rows*(right-left)>=9) {
                double inv=inverse[right-left];
                double mu=scratch->nr_vertical[0][x]*inv,mv=scratch->nr_vertical[1][x]*inv,my=scratch->nr_vertical[3][x]*inv;
                double variance=fmax(0,scratch->nr_vertical[2][x]*inv-mu*mu-mv*mv);
                double yvariance=fmax(0,scratch->nr_vertical[4][x]*inv-my*my);
                if(yvariance<.0009) {
                    double keep=variance>noise ? 1-noise/variance : 0;
                    u=mu+keep*(u-mu);v=mv+keep*(v-mv);
                }
            }
        }
        for(int dy=0;dy<2 && r*2+dy<rows;dy++) for(int dx=0;dx<2 && x*2+dx<d->p.width;dx++) {
            double luminance=scratch->color_rows[0][r*2+dy][x*2+dx];
            size_t at=((size_t)((r*2+dy)*2+parity)*d->p.width+x*2+dx)*4u;
            d->rgba[at]=rf_byte(luminance+1.140*v);
            d->rgba[at+1]=rf_byte(luminance-.395*u-.581*v);
            d->rgba[at+2]=rf_byte(luminance+2.032*u);d->rgba[at+3]=255;
        }
    }
}
}


/* Detect sustained channel-phase steps from two short coherent populations,
 * not a single noisy line-to-line delta. A field-local cut limits only the
 * phase reference; amplitude stabilization remains independent. */
void rf_svhs_phase_cuts(const rf_complex_t *canonical,const double *magnitudes,
                               const bool *valid,int rows,int line_first,int active_first,
                               bool *cuts) {
    if (rows <= 0 || rows > RF_MAX_LINES) return;
    double score[RF_MAX_LINES]={0};
    memset(cuts,0,(size_t)rows*sizeof(*cuts));
    for(int boundary=1;boundary<rows;boundary++) {
        rf_complex_t sum[2]={{0,0},{0,0}};int count[2]={0,0};
        for(int side=0;side<2;side++) for(int k=0;k<8;k++) {
            int at=side ? boundary+k : boundary-1-k;
            if(at<0 || at>=rows || !valid[at] ||
                ((line_first+boundary>=active_first)!=(line_first+at>=active_first))) continue;
            sum[side].re+=canonical[at].re/magnitudes[at];
            sum[side].im+=canonical[at].im/magnitudes[at];count[side]++;
        }
        if(count[0]<6 || count[1]<6) continue;
        double coherence0=hypot(sum[0].re,sum[0].im)/count[0];
        double coherence1=hypot(sum[1].re,sum[1].im)/count[1];
        if(coherence0<.96 || coherence1<.96) continue;
        double delta=fabs(atan2(sum[0].re*sum[1].im-sum[0].im*sum[1].re,
            sum[0].re*sum[1].re+sum[0].im*sum[1].im));
        double uncertainty=sqrt(fmax(0,2*(1-coherence0)/count[0]+2*(1-coherence1)/count[1]));
        if(delta>=24.0*RF_PI/180.0 && delta>4*uncertainty) score[boundary]=delta;
    }
    for(int boundary=1;boundary<rows;boundary++) if(score[boundary]>0) {
        bool peak=true;
        for(int k=-7;k<=7;k++) {
            int at=boundary+k;
            if(at>0 && at<rows && (score[at]>score[boundary] ||
                (score[at]==score[boundary] && at<boundary))) { peak=false;break; }
        }
        cuts[boundary]=peak;
    }
}
