/* SECAM and MESECAM field color for the GPL-3.0 RF preview. */
#include "gui_rf_preview_render_internal.h"
#include "gui_rf_preview_filters.h"
#include "gui_rf_preview_geometry.h"
#include <float.h>

/* SECAM VHS: ITU-R BT.470-6 Table 2 and JVC VTG82063 section 3.14.
 * MESECAM instead mixes below LO=5.060571875MHz, with inverted spectrum
 * and full studio deviation. Its H references are separately usable.
 * In the native method:
 * The tape divider records fOB/4=1.0625MHz and fOR/4=1.1015625MHz, with
 * deviations 230kHz/4 and 280kHz/4. No PAL burst, phase rotation, or cloche
 * restoration belongs in this direct FM path. ITU-R BT.470-6 Table 2.18
 * identifies components from references, never active picture frequency:
 * saturated legal magenta reverses the two active medians. Native divider
 * settling makes the H porch unreliable on this tape, so identify the VBI
 * bottles by their opposite ramps AND known plateau frequencies. A gap
 * discards the four-field confirmation and bounded identification flywheel. */
/* Take colour-under from the already buffered MESECAM IQ. The 600kHz
 * sideband filter alone admits low RF near its negative-frequency edge;
 * its phase discriminator can then count spurious cycles even with a strong
 * carrier. Remodulate at 5MSPS and reject that ingress in both directions.
 * This adds no highpass group delay to the legal full-deviation FM. The
 * 128-sample padding bounds each IIR transient outside the committed chunk;
 * both pads must already be present, including after gaps and reacquisition.
 * The 200kHz preview cutoff is below the legal 304kHz instantaneous rail:
 * RF sidebands extend beyond those rails and may not be hard-clipped there. */
static void rf_prepare_mesecam_field(gui_rf_decoder_t *d,double field_start) {
    /* 2048 samples commit 409.6us at 5MSPS. Each 25.6us pad is over
     * twelve decay constants of the slowest 200kHz fourth-order pole.
     * Full mode has at most313 rows; cover an extra measured H so its last
     * row's demodulator/post-LP lookahead is still inside prepared data. */
    enum { PAD=128, STEP=2048, N=STEP+2*PAD };
    const double w=2.0*RF_PI*d->p.carrier_hz/RF_VIDEO_RATE;
    const double step_c=cos(w),step_s=sin(w);
    int64_t first=(int64_t)floor(field_start+d->secam_fm_delay-d->sync_delay)-16;
    int64_t last=(int64_t)ceil(field_start+314*d->period+d->secam_fm_delay-d->sync_delay)+32;
    if(first<(int64_t)d->low_first+PAD)first=(int64_t)d->low_first+PAD;
    if(last>(int64_t)d->low_last-PAD)last=(int64_t)d->low_last-PAD;
#if GUI_RF_PACKED_IQ
    /* Lanes0/1 and2/3 are separate chunks' I/Q.
     * Each oscillator seed, pad, filter state, pass order and commit span
     * remains independent. No adjacent samples share recursive state. */
    for(int64_t start=first;start<last;start+=2*STEP) {
        const int blocks=start+STEP<last?2:1;
        int take[2]={0,0},span[2]={0,0};
        int64_t chunk_start[2]={start,start+STEP};
        float re[2][N],im[2][N];
        for(int block=0;block<blocks;block++) {
            int64_t at_start=chunk_start[block];
            take[block]=last-at_start<STEP?(int)(last-at_start):STEP;
            span[block]=take[block]+2*PAD;
            double c=cos(w*(at_start-PAD)),s=sin(w*(at_start-PAD));
            for(int n=0;n<span[block];n++) {
                unsigned at=(unsigned)((at_start-PAD+n)&RF_RING_MASK);
                double i=d->mesecam_i[at],q=d->mesecam_q[at];
                re[block][n]=(float)(i*c-q*s);im[block][n]=(float)(i*s+q*c);
                double next_c=c*step_c-s*step_s;s=s*step_c+c*step_s;c=next_c;
            }
        }
        const double qs[2]={.5411961,1.3065630};
        for(int direction=0;direction<2;direction++) {
            rf_biquad4_t hp[2]={0};
            for(int j=0;j<2;j++) {
                rf_biquad_t f=rf_filter(RF_VIDEO_RATE,200000.0,qs[j],true);
                for(int lane=0;lane<4;lane++) {
                    hp[j].b0[lane]=f.b0;hp[j].b1[lane]=f.b1;hp[j].b2[lane]=f.b2;
                    hp[j].a1[lane]=f.a1;hp[j].a2[lane]=f.a2;
                }
            }
            if(blocks==2 && span[0]==span[1]) {
                /* The common full pair has no per-sample tail branch. */
                for(int k=0;k<span[0];k++) {
                    int n=direction?span[0]-1-k:k;
                    __m128 value=_mm_setr_ps(re[0][n],im[0][n],re[1][n],im[1][n]);
                    value=rf_filter4_sample(&hp[0],value);
                    value=rf_filter4_sample(&hp[1],value);
                    float out[4];_mm_storeu_ps(out,value);
                    re[0][n]=out[0];im[0][n]=out[1];re[1][n]=out[2];im[1][n]=out[3];
                }
            } else {
                /* Backward sample indices are relative to EACH own span.
                 * A short second chunk stops writing at its actual end;
                 * later dummy-lane state is never committed or reused. */
                for(int k=0;k<span[0];k++) {
                    int n0=direction?span[0]-1-k:k;
                    int n1=direction?span[1]-1-k:k;
                    bool second=k<span[1];
                    /* Finished dummy lanes must not run their obsolete state
                     * into subnormals when the host leaves FTZ disabled.
                     * They have no remaining input/output in either pass. */
                    if(k==span[1])for(int j=0;j<2;j++)for(int lane=2;lane<4;lane++)
                        hp[j].z1[lane]=hp[j].z2[lane]=0.0f;
                    __m128 value=_mm_setr_ps(re[0][n0],im[0][n0],
                        second?re[1][n1]:0.0f,second?im[1][n1]:0.0f);
                    value=rf_filter4_sample(&hp[0],value);
                    value=rf_filter4_sample(&hp[1],value);
                    float out[4];_mm_storeu_ps(out,value);re[0][n0]=out[0];im[0][n0]=out[1];
                    if(second){re[1][n1]=out[2];im[1][n1]=out[3];}
                }
            }
        }
        for(int block=0;block<blocks;block++)for(int n=PAD;n<PAD+take[block];n++) {
            double cross=(double)re[block][n-1]*im[block][n]-(double)im[block][n-1]*re[block][n];
            double dot=(double)re[block][n-1]*re[block][n]+(double)im[block][n-1]*im[block][n];
            double x=cross*step_c-dot*step_s,z=dot*step_c+cross*step_s;
            double phase;
            phase=rf_mesecam_phase(x,z);
            unsigned at=(unsigned)((chunk_start[block]+n-PAD)&RF_RING_MASK);
            d->secam_fm[at]=(float)(d->p.carrier_hz+phase*(RF_VIDEO_RATE/(2.0*RF_PI)));
            d->cq[at]=rf_mesecam_magnitude(re[block][n],im[block][n]);
        }
    }
#else
    for(int64_t start=first;start<last;start+=STEP) {
        int take=last-start<STEP?(int)(last-start):STEP,span=take+2*PAD;
        float re[N],im[N];
        double c=cos(w*(start-PAD)),s=sin(w*(start-PAD));
        for(int n=0;n<span;n++) {
            unsigned at=(unsigned)((start-PAD+n)&RF_RING_MASK);
            double i=d->mesecam_i[at],q=d->mesecam_q[at];
            re[n]=(float)(i*c-q*s);im[n]=(float)(i*s+q*c);
            double next_c=c*step_c-s*step_s;s=s*step_c+c*step_s;c=next_c;
        }
        const double qs[2]={.5411961,1.3065630};
        for(int direction=0;direction<2;direction++) {
            rf_biquad_t hi[2],hq[2];
            for(int k=0;k<2;k++)hi[k]=hq[k]=rf_filter(RF_VIDEO_RATE,200000.0,qs[k],true);
            for(int k=0;k<span;k++) {
                int n=direction?span-1-k:k;
                for(int j=0;j<2;j++){re[n]=rf_filter_sample(&hi[j],re[n]);im[n]=rf_filter_sample(&hq[j],im[n]);}
            }
        }
        for(int n=PAD;n<PAD+take;n++) {
            double cross=(double)re[n-1]*im[n]-(double)im[n-1]*re[n];
            double dot=(double)re[n-1]*re[n]+(double)im[n-1]*im[n];
            double x=cross*step_c-dot*step_s,z=dot*step_c+cross*step_s;
            double phase;
            phase=rf_mesecam_phase(x,z);
            unsigned at=(unsigned)((start+n-PAD)&RF_RING_MASK);
            d->secam_fm[at]=(float)(d->p.carrier_hz+phase*(RF_VIDEO_RATE/(2.0*RF_PI)));
            d->cq[at]=rf_mesecam_magnitude(re[n],im[n]);
        }
    }
#endif
}

/* Identification survives short missing references; carrier presence does
 * not. Measure the current line's amplitude and unclipped FM before the LF
 * inverse can spread a phase error into the picture. Keep a pixel mask so a
 * local dropout never turns a healthy remainder into one-component colour. */
static int rf_build_mesecam_rows(gui_rf_decoder_t *d,const double *lines,
                                 const double *periods,const double *wow,
                                 int rows,int line_first,bool *valid) {
    /* A PAL line is320 working samples. The64-sample (12.8us) tail covers
     * the250kHz post-LP delay, three-sample display registration and linear
     * interpolation. Confidence covers THIS line only. A17-sample (3.4us)
     * envelope window rejects a brief high noise peak; a bounded24us bridge
     * prevents LF memory from extending a local hole across the picture. */
    enum { N=384, AM_PAD=8, CLICK_PAD=8, MAX_REPAIR=120 };
    const double nominal=d->p.line_us*5.0;
    const double low=304321.875,high=1160571.875;
    const double video_delay=rf_filter_delay(&d->secam_video_lp[0])
                            +rf_filter_delay(&d->secam_video_lp[1]);
    const double win_start=d->full_frame?0.0:d->p.active_start_us;
    const double win_end=d->full_frame?d->p.line_us:d->p.active_end_us;
    int valid_rows=0;
    for(int y=0;y<rows;y++) {
        const int line=line_first+y;
        bool dr=(((line&1)==0)==d->secam_dr_even);
        double rest=dr?654321.875:810571.875;
        double deviation=dr?-280000.0:-230000.0;
        double gain=dr?-1.0/(1.902*1.139883):1.0/(1.505*2.032062);
        double scale=periods[y]/nominal;
        float f[N],decoded[N],relative[N],levels[N];int level_count=0;
        uint8_t amplitude[N],click[N],outside[N],good[N],display[N];
        for(int n=0;n<N;n++) {
            double p=lines[y]+n*scale+d->secam_fm_delay-d->sync_delay;
            f[n]=(float)(rf_read(d,d->secam_fm,p)*wow[y]);
            double env=rf_read(d,d->cq,p);
            double yenv=rf_read(d,d->envelope,lines[y]+n*scale+d->sync_luma_delay-d->sync_delay);
            relative[n]=(float)(env/fmax(yenv,1e-12));
            if(n>=ceil(d->p.active_start_us*5.0) && n<d->p.active_end_us*5.0)levels[level_count++]=relative[n];
            outside[n]=(uint8_t)(f[n]<low-100000.0 || f[n]>high+100000.0);
            click[n]=(uint8_t)(env>1e-7 && (f[n]<0 || f[n]>1500000.0));
        }
        /* A low amplitude quantile follows a genuine picture-only AM fade
         * and SECAM's legal Bell envelope. Cap it by the quiet reference so
         * highly modulated colour cannot raise its own admission threshold.
         * The reference floor and raw-FM rail density reject band noise;
         * no active hue, saturation, or single-tone coherence is assumed. */
        double local=rf_level_quantile(levels,level_count,level_count/10);
        double floor_ratio=fmax(.012,fmax(.25*d->mesecam_reference_ratio,
            .75*fmin(d->mesecam_reference_ratio,local)));
        int amplitude_sum[N+1],click_sum[N+1],outside_sum[N+1];
        amplitude_sum[0]=click_sum[0]=outside_sum[0]=0;
        for(int n=0;n<N;n++) {
            amplitude[n]=(uint8_t)(n<320 && relative[n]>floor_ratio);
            amplitude_sum[n+1]=amplitude_sum[n]+amplitude[n];
            click_sum[n+1]=click_sum[n]+click[n];
            outside_sum[n+1]=outside_sum[n]+outside[n];
        }
        for(int n=0;n<N;n++) {
            int a=n-AM_PAD,b=n+AM_PAD;
            if(a<0)a=0;
            if(b>=N)b=N-1;
            int count=b-a+1,am=amplitude_sum[b+1]-amplitude_sum[a];
            display[n]=(uint8_t)(am*5>=count*4 && (outside_sum[b+1]-outside_sum[a])*5<count);
            int ca=n-CLICK_PAD,cb=n+CLICK_PAD;
            if(ca<0)ca=0;
            if(cb>=N)cb=N-1;
            good[n]=(uint8_t)(display[n] && click_sum[cb+1]==click_sum[ca]);
        }
        /* Interpolate only bounded, witnessed phase/AM holes before LF
         * recovery. Missing-carrier pixels stay muted even when frequency
         * is bridged, and a long unusable run cannot invent colour. */
        for(int n=0;n<N;) {
            if(good[n]) {n++;continue;}
            int first=n;while(n<N && !good[n])n++;
            int last=n-1,left=first-1,right=n;
            bool repair=last-first+1<=MAX_REPAIR && left>=0 && right<N;
            double a=left>=0?f[left]:rest,b=right<N?f[right]:a;
            for(int k=first;k<=last;k++) {
                f[k]=(float)(repair?a+(b-a)*(k-left)/(right-left):rest);
                if(!repair)display[k]=0;
            }
        }
        float dx=0,dy=0;rf_biquad_t lp[2]={d->secam_video_lp[0],d->secam_video_lp[1]};
        lp[0].z1=lp[0].z2=lp[1].z1=lp[1].z2=0;
        for(int n=0;n<N;n++) {
            float x=(float)(rf_clamp(f[n],low,high)-rest);
            float z=d->secam_b0*x+d->secam_b1*dx-d->secam_a1*dy;dx=x;dy=z;
            for(int k=0;k<2;k++)z=rf_filter_sample(&lp[k],z);
            decoded[n]=z;
        }
        int visible=0,carrier=0;
        for(int x=0;x<d->p.width;x++) {
            double physical=(win_start+(x+.5)*(win_end-win_start)/d->p.width)*5.0;
            int raw_index=(int)floor(physical+.5);
            double at=physical+3.0+video_delay;int a=(int)floor(at);double frac=at-a;
            if(a<0)a=0;
            if(a>=N-1)a=N-2;
            bool q=raw_index>=0 && raw_index<N && display[raw_index];
            d->secam_pixel_valid[y][x]=(uint8_t)q;
            d->secam_rows[y][x]=q?(float)((decoded[a]+(decoded[a+1]-decoded[a])*frac)/deviation*gain):0.0f;
            if(physical>=d->p.active_start_us*5.0 && physical<d->p.active_end_us*5.0) {
                visible++;carrier+=q;
            }
        }
        valid[y]=carrier>visible/2;if(valid[y])valid_rows++;
    }
    return valid_rows;
}

bool rf_render_secam_field(gui_rf_decoder_t *d, const double *lines,
                                  const double *periods, const double *luma_wow,
                                  int rows, int line_first, int parity,
                                  double field_start) {
    const double nominal=d->p.line_us*5.0;
    const bool native=rf_native_secam(d);
    if(!native)rf_prepare_mesecam_field(d,field_start);
    bool valid[RF_MAX_LINES];
    int votes[2]={0,0},components[2]={0,0},observations=0,valid_rows=0;
    int previous_line=-2,previous_ident=-1,ident_run=0,longest_ident_run=0;
    double reference_ratios[RF_MAX_LINES],bottle_ratios[RF_MAX_LINES];
    int reference_count=0,bottle_count=0;
    /* Bottles occupy early VBI lines. Use measured H anchors rather than
     * guessing a row phase from a raw block boundary. Require three late
     * windows at the legal Dr/Db endpoint plus the corresponding ramp;
     * picture colour and a single chance FM click cannot vote here. */
    for(int line=7;line<d->p.active_first;++line) {
        bool measured,next_measured;
        double start=rf_nearest_h(d,field_start+line*d->period,nominal*.30,&measured);
        double next=rf_nearest_h(d,start+d->period,nominal*.30,&next_measured);
        if(!measured || !next_measured) continue;
        double scale=(next-start)/nominal;
        if(scale<.98 || scale>1.02) continue;
        double windows[4]={0},power=0,luma_power=0,plateau_power=0,plateau_luma=0;
        const double begin_us[4]={12,28,36,44};
        for(int w=0;w<4;++w) for(int n=0;n<16;++n) {
            double offset=(begin_us[w]+(n+.5)*.5)*5.0*scale;
            double at=start+offset+(native?d->chroma_delay:d->secam_fm_delay)-d->sync_delay;
            windows[w]+=rf_read(d,native?d->ci:d->secam_fm,at)*scale/16.0;
            power+=rf_read(d,d->cq,at)/64.0;
            double ypower=rf_read(d,d->envelope,start+offset+d->sync_luma_delay-d->sync_delay);
            luma_power+=ypower/64.0;
            if(!native && w) {plateau_power+=rf_read(d,d->cq,at)/48.0;plateau_luma+=ypower/48.0;}
        }
        if(power<=1e-7 || power<=luma_power*.012) continue;
        double plateau=(windows[1]+windows[2]+windows[3])/3.0;
        bool dr=native ? plateau>1082031.25 : plateau<732446.875;
        double rest=native ? (dr ? 1189062.5 : 975000.0)
            : (dr ? 304321.875 : 1160571.875);
        bool plateau_valid=true;
        for(int w=1;w<4;++w) if(fabs(windows[w]-rest)>(native?25000.0:45000.0)) plateau_valid=false;
        double ramp=(plateau-windows[0])*(dr?1.0:-1.0)*(native?1.0:-1.0);
        if(!plateau_valid || ramp<(native?20000.0:80000.0)) continue;
        /* A bottles-only recording may have no quiet H carrier. Its known
         * steady plateaus still measure current chroma strength. Divide by
         * four, conservatively allowing the legal HF Bell boost (below3.5)
         * without treating an amplified identification bottle as picture C. */
        if(!native && bottle_count<RF_MAX_LINES)
            bottle_ratios[bottle_count++]=plateau_power/fmax(4.0*plateau_luma,1e-12);
        int ident=dr==((line&1)==0);
        votes[ident]++;components[dr]++;observations++;
        ident_run=line==previous_line+1 && ident==previous_ident ? ident_run+1 : 1;
        if(ident_run>longest_ident_run) longest_ident_run=ident_run;
        previous_line=line;previous_ident=ident;
    }
    bool bottles=observations>=4 && longest_ident_run>=4 && components[0]>=2 && components[1]>=2
        && (votes[0]>votes[1]?votes[0]:votes[1])>=observations*.85;
    if(!native) {
        /* MESECAM's mixer preserves quiet undeviated H references. Read
         * pre-LF discriminator samples: LF/post-LP memory and picture
         * content may not teach line identity. Both known rest carriers,
         * a long alternating sequence and four agreeing fields are needed.
         * Native VHS keeps its separately validated bottles-only ID. */
        if(!bottles) {
            votes[0]=votes[1]=components[0]=components[1]=observations=0;
            previous_line=-2;previous_ident=-1;ident_run=longest_ident_run=0;
        }
        for(int line=7;line<300;++line) {
            bool measured,next_measured;
            double start=rf_nearest_h(d,field_start+line*d->period,nominal*.30,&measured);
            double next=rf_nearest_h(d,start+d->period,nominal*.30,&next_measured);
            if(!measured || !next_measured) continue;
            double scale=(next-start)/nominal;
            if(scale<.98 || scale>1.02) continue;
            double frequency=0,begin=0,end=0,power=0,luma_power=0;
            for(int n=0;n<20;++n) {
                double offset=(7.3+(n+.5)*.1)*5.0*scale;
                double at=start+offset+d->secam_fm_delay-d->sync_delay;
                double f=rf_read(d,d->secam_fm,at)*d->luma_wow;
                frequency+=f/20.0;
                if(n<10) begin+=f/10.0;else end+=f/10.0;
                power+=rf_read(d,d->cq,at)/20.0;
                luma_power+=rf_read(d,d->envelope,start+offset+d->sync_luma_delay-d->sync_delay)/20.0;
            }
            bool dr=frequency<732446.875;
            double rest=dr?654321.875:810571.875;
            if(power<=1e-7 || power<=luma_power*.012 || fabs(frequency-rest)>45000.0 ||
                fabs(begin-end)>60000.0) continue;
            if(reference_count<RF_MAX_LINES)reference_ratios[reference_count++]=(float)(power/fmax(luma_power,1e-12));
            if(bottles)continue;
            int ident=dr==((line&1)==0);
            votes[ident]++;components[dr]++;observations++;
            ident_run=line==previous_line+1 && ident==previous_ident ? ident_run+1 : 1;
            if(ident_run>longest_ident_run)longest_ident_run=ident_run;
            previous_line=line;previous_ident=ident;
        }
    }
    for(int y=0;native && y<rows;++y) {
        float frequencies[48],powers[48];
        double scale=periods[y]/nominal,luma_power=0.0;
        for(int n=0;n<48;++n) {
            double offset=(12.0+n*(48.0/47.0))*5.0*scale;
            double at=lines[y]+offset+d->chroma_delay-d->sync_delay;
            frequencies[n]=(float)(rf_read(d,d->ci,at)*scale);
            powers[n]=rf_read(d,d->cq,at);
            luma_power+=rf_read(d,d->envelope,lines[y]+offset+d->sync_luma_delay-d->sync_delay);
        }
        double frequency;
        /* This small fixed-size sort is field work, never per RF sample. */
        for(int n=1;n<48;++n) {
            float f=frequencies[n],p=powers[n];int a=n,b=n;
            while(a>0 && frequencies[a-1]>f) {frequencies[a]=frequencies[a-1];--a;}
            frequencies[a]=f;
            while(b>0 && powers[b-1]>p) {powers[b]=powers[b-1];--b;}
            powers[b]=p;
        }
        frequency=.5*(frequencies[23]+frequencies[24]);
        double power=.5*(powers[23]+powers[24]);
        valid[y]=power>1e-7 && power>luma_power/48.0*.012
            && frequency>(native?975000.0:304000.0) && frequency<(native?1190000.0:1161000.0);
        if(valid[y]) valid_rows++;
    }
    bool adjacent=d->secam_have_ident &&
        fabs(field_start-d->secam_last_field-312.5*nominal*d->luma_wow)<2.0*nominal;
    if(adjacent) d->secam_dr_even^=(d->secam_last_parity!=0);
    else {d->secam_have_ident=false;d->secam_ident_streak=0;}
    int selected=votes[1]>votes[0] ? 1 : 0;
    bool decisive=observations>=(native||bottles?4:64) && longest_ident_run>=(native||bottles?4:8)
        && components[0]>=(native||bottles?2:24) && components[1]>=(native||bottles?2:24)
        && votes[selected]>=observations*.85;
    if(decisive) {
        if(!native) {
            double reference=reference_count>=4?rf_median(reference_ratios,reference_count):0.0;
            if(bottles && bottle_count>=4)reference=fmax(reference,rf_median(bottle_ratios,bottle_count));
            if(reference>0.0)d->mesecam_reference_ratio=reference;
        }
        if(!d->secam_have_ident || d->secam_dr_even!=(selected!=0))
            d->secam_ident_streak=1;
        else if(d->secam_ident_streak<4) d->secam_ident_streak++;
        d->secam_dr_even=selected!=0;d->secam_have_ident=true;
        d->secam_ident_age=0;
    } else if(d->secam_have_ident && ++d->secam_ident_age>=32) {
        d->secam_have_ident=false;d->secam_ident_streak=0;
    }
    d->secam_last_field=field_start;d->secam_last_parity=parity;
    if(!native)valid_rows=rf_build_mesecam_rows(d,lines,periods,luma_wow,rows,line_first,valid);
    bool identified=d->secam_have_ident && d->secam_ident_streak>=4;
    /* Field lock is a coverage statistic. A locally healthy colour region
     * still uses its pixel confidence when much of the field has dropped. */
    bool color=identified && valid_rows>rows*3/4;
    /* Historical line order alone cannot authorize sparse noise after a
     * carrier failure. Fresh references permit a healthy local remainder;
     * absent references need broadly usable current carrier for flywheel. */
    bool usable_ident=identified && (decisive || valid_rows>rows*3/4);
    if(!native && !usable_ident)memset(d->secam_rows,0,sizeof(d->secam_rows));
    if(!color) rf_color_loss(d,valid_rows<=rows*3/4
        ? "weak SECAM FM chroma" : "acquiring SECAM line identification");
    const double win_start=d->full_frame ? 0.0 : d->p.active_start_us;
    const double win_end=d->full_frame ? d->p.line_us : d->p.active_end_us;
    const int active_x0=(int)ceil(d->p.active_start_us*d->p.width/d->p.line_us-.5);
    const int active_x1=(int)ceil(d->p.active_end_us*d->p.width/d->p.line_us-.5);
    for(int y=0;native && y<rows;++y) {
        int line=line_first+y;
        bool dr=(((line&1)==0)==d->secam_dr_even);
        double rest=native ? (dr ? 1101562.5 : 1062500.0) : (dr ? 654321.875 : 810571.875);
        double deviation=native ? (dr ? 70000.0 : 57500.0) : (dr ? -280000.0 : -230000.0);
        double gain=dr ? -1.0/(1.902*1.139883) : 1.0/(1.505*2.032062);
        double scale=periods[y]/nominal;
        double step=(win_end-win_start)*5.0*scale/d->p.width;
        for(int x=0;x<d->p.width;++x) {
            double offset=win_start*5.0*scale+(x+.5)*step;
            /* Pixel geometry follows measured H spacing. Frequency scaling
             * uses the robust tape clock, so slicer jitter cannot shift the
             * entire line's colour-difference DC level. */
            double frequency=rf_read(d,d->ci,lines[y]+offset+d->chroma_delay-d->sync_delay)*luma_wow[y];
            d->secam_rows[y][x]=color && valid[y] ? (float)((frequency-rest)/deviation*gain) : 0.0f;
        }
    }
    /* Work on like components two measured lines apart in THIS field.
     * Preserve the original previous rows while filtering in place. The
     * range weight rejects a colour boundary instead of spreading it into
     * its neighbour; VBI and picture never contribute to each other. */
    float previous[2][GUI_RF_FRAME_MAX_WIDTH]={{0}};
    for(int y=0;y<rows;++y) for(int x=0;x<d->p.width;++x) {
        float centre=d->secam_rows[y][x];
        double total=2.0*centre,weight=2.0;
        for(int direction=-2;direction<=2;direction+=4) {
            int neighbour=y+direction;
            if(neighbour<0 || neighbour>=rows ||
                (native ? (!valid[y] || !valid[neighbour])
                    : (!usable_ident || !d->secam_pixel_valid[y][x] || !d->secam_pixel_valid[neighbour][x])) ||
                ((line_first+y>=d->p.active_first)!=(line_first+neighbour>=d->p.active_first))) continue;
            double value=direction<0 ? previous[y&1][x] : d->secam_rows[neighbour][x];
            double w=fmax(0.0,1.0-fabs(value-centre)/.12);
            total+=w*value;weight+=w;
        }
        previous[y&1][x]=centre;
        d->secam_rows[y][x]=(float)(total/weight);
    }
    for(int y=0;y<rows;++y) {
        int line=line_first+y;
        bool dr=(((line&1)==0)==d->secam_dr_even);
        double scale=periods[y]/nominal;
        double step=(win_end-win_start)*5.0*scale/d->p.width;
        size_t row=(size_t)(y*2+parity)*d->p.width*4u;
        for(int x=0;x<d->p.width;++x) {
            double offset=win_start*5.0*scale+(x+.5)*step;
            double hz=rf_read(d,d->luma,lines[y]+offset+d->luma_delay-d->sync_delay);
            double ire=(hz*luma_wow[y]-d->display_blank_hz)/d->display_hz_ire;
            bool leveled=!d->full_frame ||
                (line>=d->p.active_first && x>=active_x0 && x<active_x1);
            double luminance=leveled ? rf_display_level(ire/100.0)
                : rf_clamp((ire-d->p.hybrid_black_ire)/d->p.hybrid_span_ire,0.0,1.0);
            double other=0.0;int count=0;
            for(int direction=-1;direction<=1;direction+=2) {
                int neighbour=y+direction;
                if(neighbour>=0 && neighbour<rows &&
                    (native ? (color && valid[y] && valid[neighbour])
                        : (usable_ident && d->secam_pixel_valid[y][x] && d->secam_pixel_valid[neighbour][x])) &&
                    ((line>=d->p.active_first)==(line_first+neighbour>=d->p.active_first))) {
                    other+=d->secam_rows[neighbour][x];count++;
                }
            }
            if(count) other/=count;
            double own=d->secam_rows[y][x];
            double u=dr ? other : own,v=dr ? own : other;
            if(d->signal) rf_store_signal(d,x,y,ire,u,v);
            d->rgba[row+x*4u]=rf_byte(luminance+1.140*v);
            d->rgba[row+x*4u+1u]=rf_byte(luminance-.395*u-.581*v);
            d->rgba[row+x*4u+2u]=rf_byte(luminance+2.032*u);
            d->rgba[row+x*4u+3u]=255;
        }
    }
    return color;
}
