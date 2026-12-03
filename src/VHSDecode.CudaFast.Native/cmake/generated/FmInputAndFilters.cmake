file(READ "${cuvhs_SOURCE_DIR}/src/pipeline/fm_demod.cu" CUVHS_FM_DEMOD_SOURCE)
# The pinned source has trailing horizontal whitespace in this kernel. Normalize
# that non-semantic whitespace so exact overlay guards work identically with
# LF and CRLF checkouts.
string(REGEX REPLACE
    "[ \t]+\r\n"
    "\r\n"
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REGEX REPLACE
    "[ \t]+\n"
    "\n"
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    "static const double TAU = 2.0 * PI;"
    "static constexpr double TAU = 6.28318530717958647692;"
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

# cuVHS's generic PAL defaults are intentionally broad and differ materially
# from the PAL VHS profile used by the Exact backend.  Keep NTSC/MPAL's
# upstream overrides, but make the PAL base response follow the checked-in
# format profile: no aggregate band-pass, the same RF skirts, ramp, peaking,
# and post-demodulation low-pass.
set(CUVHS_GENERIC_PAL_FILTER_DEFAULTS [=[    double bpf_low          = 1300000.0;
    double bpf_high         = 7500000.0;
    int    bpf_order        = 8;
    double lpf_extra_freq   = 8000000.0;
    int    lpf_extra_ord    = 8;
    double hpf_extra_freq   = 1000000.0;
    int    hpf_extra_ord    = 8;
    double video_lpf_freq   = 3000000.0;
    int    video_lpf_order  = 9;
    bool   use_rf_ramp      = false;
    double ramp_start_freq  = 0.0;
    double ramp_boost_0     = 0.0;
    double ramp_boost_20    = 1.0;
    bool   ramp_double      = false;
    bool   use_rf_peak      = false;
    double rf_peak_freq     = 0.0;
    double rf_peak_gain     = 0.0;
    double rf_peak_bw       = 0.0;]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_GENERIC_PAL_FILTER_DEFAULTS}"
    CUVHS_GENERIC_PAL_FILTER_DEFAULTS_INDEX)
if(CUVHS_GENERIC_PAL_FILTER_DEFAULTS_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM demod source no longer has the expected PAL filter defaults")
endif()
string(REPLACE
    "${CUVHS_GENERIC_PAL_FILTER_DEFAULTS}"
    [=[    double bpf_low          = 1300000.0;
    double bpf_high         = 5780000.0;
    int    bpf_order        = 0;
    double lpf_extra_freq   = 5910000.0;
    int    lpf_extra_ord    = 20;
    double hpf_extra_freq   = 1320000.0;
    int    hpf_extra_ord    = 12;
    double video_lpf_freq   = 3400000.0;
    int    video_lpf_order  = 6;
    bool   use_rf_ramp      = true;
    double ramp_start_freq  = fmt.chroma_under;
    double ramp_boost_0     = 0.0;
    double ramp_boost_20    = 1.0;
    bool   ramp_double      = false;
    bool   use_rf_peak      = true;
    double rf_peak_freq     = 4300000.0;
    double rf_peak_gain     = 4.0;
    double rf_peak_bw       = 10000000.0;]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

set(CUVHS_FM_DEMOD_VIDEO_FILTER_SETUP [=[    std::vector<cufftDoubleComplex> h_fv(freq_bins), h_fv05(freq_bins);
    const auto filter_deemp_ref = freqz_ba_cpp(
        make_fm_deemphasis_b_cpp(fs, deemph_gain, deemph_mid, deemph_q),
        static_cast<std::size_t>(reference_freq_bins),
        false);
    std::vector<std::complex<double>> ref_fv(reference_freq_bins);]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_FM_DEMOD_VIDEO_FILTER_SETUP}"
    CUVHS_FM_DEMOD_VIDEO_FILTER_SETUP_INDEX)
if(CUVHS_FM_DEMOD_VIDEO_FILTER_SETUP_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM demod source no longer has the expected video filter setup")
endif()
string(REPLACE
    "${CUVHS_FM_DEMOD_VIDEO_FILTER_SETUP}"
    [=[    std::vector<cufftDoubleComplex> h_fv(freq_bins), h_fv05(freq_bins);
    const auto filter_deemp_ref = freqz_ba_cpp(
        make_fm_deemphasis_b_cpp(fs, deemph_gain, deemph_mid, deemph_q),
        static_cast<std::size_t>(reference_freq_bins),
        false);
    const auto video_lpf_response =
        vhsdecode_cuda_fast::build_fm_video_lpf_half_spectrum(
            fmt.profile,
            video_lpf_order,
            video_lpf_freq,
            fs,
            static_cast<std::size_t>(reference_fft_size));
    const bool use_pal_butterworth =
        vhsdecode_cuda_fast::fm_video_lpf_shape(fmt.profile) ==
        vhsdecode_cuda_fast::FmVideoLpfShape::Butterworth;
    if (use_pal_butterworth) {
        fprintf(stderr,
                "  [FM demod] PAL luma LPF: %.3f MHz, Butterworth order %d\n",
                video_lpf_freq / 1.0e6,
                video_lpf_order);
    }
    std::vector<std::complex<double>> ref_fv(reference_freq_bins);]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

set(CUVHS_FM_DEMOD_VIDEO_FILTER_MAGNITUDE
    "        double vlpf = supergauss_mag(f_hz, video_lpf_freq, video_lpf_order);")
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_FM_DEMOD_VIDEO_FILTER_MAGNITUDE}"
    CUVHS_FM_DEMOD_VIDEO_FILTER_MAGNITUDE_INDEX)
if(CUVHS_FM_DEMOD_VIDEO_FILTER_MAGNITUDE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM demod source no longer has the expected video filter magnitude")
endif()
string(REPLACE
    "${CUVHS_FM_DEMOD_VIDEO_FILTER_MAGNITUDE}"
    [=[        double vlpf = video_lpf_response[static_cast<std::size_t>(k)];]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

# Upstream's analytic-difference kernel overwrites each sample while the next
# thread can still read it.  Use the already allocated full analytic buffer as
# an out-of-place destination so scheduling cannot change spike replacement.
set(CUVHS_ANALYTIC_DIFF_KERNEL [=[__global__ void k_diff_analytic_inplace(cufftDoubleComplex* analytic, int fft_size, int total_fields) {
    int idx = blockIdx.x * blockDim.x + threadIdx.x;
    int total = total_fields * fft_size;
    if (idx >= total) return;
    int pos = idx % fft_size;
    cufftDoubleComplex out{};
    if (pos != 0) {
        cufftDoubleComplex cur = analytic[idx];
        cufftDoubleComplex prev = analytic[idx - 1];
        out.x = cur.x - prev.x;
        out.y = cur.y - prev.y;
    }
    analytic[idx] = out;
}]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_ANALYTIC_DIFF_KERNEL}"
    CUVHS_ANALYTIC_DIFF_KERNEL_INDEX)
if(CUVHS_ANALYTIC_DIFF_KERNEL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM demod source no longer has the expected in-place analytic difference kernel")
endif()
string(REPLACE
    "${CUVHS_ANALYTIC_DIFF_KERNEL}"
    [=[__global__ void k_diff_analytic(
    const cufftDoubleComplex* analytic,
    cufftDoubleComplex* difference,
    int fft_size,
    int total_fields)
{
    int idx = blockIdx.x * blockDim.x + threadIdx.x;
    int total = total_fields * fft_size;
    if (idx >= total) return;
    int pos = idx % fft_size;
    cufftDoubleComplex out{};
    if (pos != 0) {
        cufftDoubleComplex cur = analytic[idx];
        cufftDoubleComplex prev = analytic[idx - 1];
        out.x = cur.x - prev.x;
        out.y = cur.y - prev.y;
    }
    difference[idx] = out;
}]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

set(CUVHS_ANALYTIC_DIFF_CALL [=[        k_diff_analytic_inplace<<<blocks, T>>>(state.d_kept_analytic, spf, num_fields);
        k_compute_angles<<<blocks, T>>>(state.d_kept_analytic, state.d_angle_work, total_trimmed);]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_ANALYTIC_DIFF_CALL}"
    CUVHS_ANALYTIC_DIFF_CALL_INDEX)
if(CUVHS_ANALYTIC_DIFF_CALL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS FM demod source no longer has the expected analytic difference call")
endif()
string(REPLACE
    "${CUVHS_ANALYTIC_DIFF_CALL}"
    [=[        k_diff_analytic<<<blocks, T>>>(
            state.d_kept_analytic, state.d_analytic, spf, num_fields);
        k_compute_angles<<<blocks, T>>>(state.d_analytic, state.d_angle_work, total_trimmed);]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
vhsdecode_cuda_fast_protect_fm_filter_design(CUVHS_FM_DEMOD_SOURCE)
vhsdecode_cuda_fast_convert_pipeline_to_fp32(CUVHS_FM_DEMOD_SOURCE)
vhsdecode_cuda_fast_finish_fm_mixed_precision(CUVHS_FM_DEMOD_SOURCE)
string(REPLACE
    [=[        while (delta > TAU) delta -= TAU;

        out[i] = delta * scale;]=]
    [=[        while (delta > TAU) delta -= TAU;
        out[i] = delta * scale;]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

# Phase differences are sample-local; the upstream kernel assigned an entire
# ~850k-sample field to one CUDA thread.  Map one output sample to one thread
# while retaining the exact same arithmetic and field-local indexing.
set(CUVHS_SERIAL_UNWRAP_KERNEL [=[__global__ void k_unwrap_to_hz(
    const float* angles, float* demod, int fft_size, int samples_per_field,
    float freq_hz, int num_fields, int overlap)
{
    int field = blockIdx.x * blockDim.x + threadIdx.x;
    if (field >= num_fields) return;

    const float* a = angles + (size_t)field * fft_size;
    float* out = demod + (size_t)field * samples_per_field;

    float scale = freq_hz / TAU;

    for (int i = 0; i < samples_per_field; i++) {
        int a_idx = overlap + i;
        if (a_idx <= 0) {
            out[i] = 0.0;
            continue;
        }
        float delta = a[a_idx] - a[a_idx - 1];

        while (delta < 0.0) delta += TAU;
        while (delta > TAU) delta -= TAU;
        out[i] = delta * scale;
    }
}]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_SERIAL_UNWRAP_KERNEL}"
    CUVHS_SERIAL_UNWRAP_KERNEL_INDEX)
if(CUVHS_SERIAL_UNWRAP_KERNEL_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS FM source no longer has the expected serial unwrap kernel")
endif()
string(REPLACE
    "${CUVHS_SERIAL_UNWRAP_KERNEL}"
    [=[__global__ void k_unwrap_to_hz_serial(
    const float* angles, float* demod, int fft_size, int samples_per_field,
    float freq_hz, int num_fields, int overlap)
{
    const int field = blockIdx.x * blockDim.x + threadIdx.x;
    if (field >= num_fields) return;

    const float* field_angles = angles + static_cast<size_t>(field) * fft_size;
    float* field_demod = demod + static_cast<size_t>(field) * samples_per_field;
    const float scale = freq_hz / TAU;
    for (int sample = 0; sample < samples_per_field; ++sample) {
        const int angle_index = overlap + sample;
        if (angle_index <= 0) {
            field_demod[sample] = 0.0f;
            continue;
        }

        float delta = field_angles[angle_index] - field_angles[angle_index - 1];
        while (delta < 0.0f) delta += TAU;
        while (delta > TAU) delta -= TAU;
        field_demod[sample] = delta * scale;
    }
}

__global__ void k_unwrap_to_hz_parallel(
    const float* angles, float* demod, int fft_size, int samples_per_field,
    float freq_hz, int num_fields, int overlap)
{
    const int index = blockIdx.x * blockDim.x + threadIdx.x;
    const int total = num_fields * samples_per_field;
    if (index >= total) return;

    const int field = index / samples_per_field;
    const int sample = index - field * samples_per_field;
    const int angle_index = overlap + sample;
    if (angle_index <= 0) {
        demod[index] = 0.0f;
        return;
    }

    const float* field_angles = angles + static_cast<size_t>(field) * fft_size;
    const float scale = freq_hz / TAU;
    float delta = field_angles[angle_index] - field_angles[angle_index - 1];
    while (delta < 0.0f) delta += TAU;
    while (delta > TAU) delta -= TAU;
    demod[index] = delta * scale;
}]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
