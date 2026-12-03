# The RF-envelope filtfilt is a first-order affine recurrence.  Upstream runs
# both ~850k-sample passes on one thread per field.  Split each direction into
# chunks: summarize each chunk in parallel, scan the small chunk-state array,
# then apply each chunk from its correct entry state.  The old kernel remains
# available behind an internal environment switch for same-binary A/B gates.
string(REPLACE
    [=[__global__ void k_unwrap_to_hz_serial(]=]
    [=[constexpr int ENV_IIR_CHUNK_SAMPLES = 1024;

__global__ void k_prepare_env_extended(
    const float* __restrict__ raw_env,
    float* __restrict__ extended,
    int spf,
    int ext_len,
    int total_fields,
    int roll_shift)
{
    const int index = blockIdx.x * blockDim.x + threadIdx.x;
    const int total = total_fields * ext_len;
    if (index >= total) return;

    constexpr int edge = 6;
    const int field = index / ext_len;
    const int sample = index - field * ext_len;
    const float* field_input = raw_env + static_cast<size_t>(field) * spf;
    extended[index] = odd_ext_value_rolled(field_input, spf, edge, sample, roll_shift);
}

__global__ void k_summarize_env_iir_chunks(
    const float* __restrict__ samples,
    float* __restrict__ chunk_gains,
    float* __restrict__ chunk_biases,
    int samples_per_field,
    int chunks_per_field,
    int total_fields,
    float b0,
    float b1,
    float a1,
    bool reverse)
{
    const int global_chunk = blockIdx.x * blockDim.x + threadIdx.x;
    const int total_chunks = total_fields * chunks_per_field;
    if (global_chunk >= total_chunks) return;

    const int field = global_chunk / chunks_per_field;
    const int chunk = global_chunk - field * chunks_per_field;
    const int begin = chunk * ENV_IIR_CHUNK_SAMPLES;
    const int end = min(begin + ENV_IIR_CHUNK_SAMPLES, samples_per_field);
    const float* field_samples = samples + static_cast<size_t>(field) * samples_per_field;
    const float pole = -a1;
    float gain = 1.0f;
    float state = 0.0f;
    for (int logical = begin; logical < end; ++logical) {
        const int sample = reverse ? (samples_per_field - 1 - logical) : logical;
        const float input = field_samples[sample];
        const float output = b0 * input + state;
        state = b1 * input - a1 * output;
        gain *= pole;
    }

    chunk_gains[global_chunk] = gain;
    chunk_biases[global_chunk] = state;
}

__global__ void k_scan_env_iir_chunk_states(
    const float* __restrict__ samples,
    const float* __restrict__ chunk_gains,
    const float* __restrict__ chunk_biases,
    float* __restrict__ chunk_states,
    int samples_per_field,
    int chunks_per_field,
    int total_fields,
    float zi_base,
    bool reverse)
{
    const int field = blockIdx.x * blockDim.x + threadIdx.x;
    if (field >= total_fields) return;

    const size_t field_base = static_cast<size_t>(field) * samples_per_field;
    const int first_sample = reverse ? (samples_per_field - 1) : 0;
    float state = zi_base * samples[field_base + first_sample];
    const int chunk_base = field * chunks_per_field;
    for (int chunk = 0; chunk < chunks_per_field; ++chunk) {
        const int index = chunk_base + chunk;
        chunk_states[index] = state;
        state = chunk_gains[index] * state + chunk_biases[index];
    }
}

__global__ void k_apply_env_iir_chunks(
    float* __restrict__ samples,
    const float* __restrict__ chunk_states,
    int samples_per_field,
    int chunks_per_field,
    int total_fields,
    float b0,
    float b1,
    float a1,
    bool reverse)
{
    const int global_chunk = blockIdx.x * blockDim.x + threadIdx.x;
    const int total_chunks = total_fields * chunks_per_field;
    if (global_chunk >= total_chunks) return;

    const int field = global_chunk / chunks_per_field;
    const int chunk = global_chunk - field * chunks_per_field;
    const int begin = chunk * ENV_IIR_CHUNK_SAMPLES;
    const int end = min(begin + ENV_IIR_CHUNK_SAMPLES, samples_per_field);
    float* field_samples = samples + static_cast<size_t>(field) * samples_per_field;
    float state = chunk_states[global_chunk];
    for (int logical = begin; logical < end; ++logical) {
        const int sample = reverse ? (samples_per_field - 1 - logical) : logical;
        const float input = field_samples[sample];
        const float output = b0 * input + state;
        state = b1 * input - a1 * output;
        field_samples[sample] = output;
    }
}

__global__ void k_copy_env_core(
    const float* __restrict__ extended,
    float* __restrict__ envelope,
    int spf,
    int ext_len,
    int total_fields)
{
    const int index = blockIdx.x * blockDim.x + threadIdx.x;
    const int total = total_fields * spf;
    if (index >= total) return;
    constexpr int edge = 6;
    const int field = index / spf;
    const int sample = index - field * spf;
    envelope[index] = extended[static_cast<size_t>(field) * ext_len + edge + sample];
}

__global__ void k_unwrap_to_hz_serial(]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

# Preserve the upstream spike-replacement order exactly, but let a full block
# reject 256-sample tiles that contain no over-threshold samples.  Only tiles
# that can change output fall back to the original sequential inner logic.
string(REPLACE
    [=[__global__ void k_apply_rf_filter(]=]
    [=[__global__ void k_replace_spikes_tiled(
    float* demod,
    const float* demod_diffed,
    int spf,
    int total_fields,
    float max_value,
    int replace_start,
    int replace_end)
{
    const int field = blockIdx.x;
    if (field >= total_fields) return;

    float* field_demod = demod + static_cast<size_t>(field) * spf;
    const float* field_diffed = demod_diffed + static_cast<size_t>(field) * spf;
    for (int tile_start = 0; tile_start < spf; tile_start += blockDim.x) {
        const int sample = tile_start + threadIdx.x;
        const int tile_has_spike = __syncthreads_or(
            sample < spf && field_demod[sample] > max_value);
        if (threadIdx.x == 0 && tile_has_spike != 0) {
            const int tile_end = min(tile_start + static_cast<int>(blockDim.x), spf);
            for (int index = tile_start; index < tile_end; ++index) {
                if (field_demod[index] <= max_value) continue;
                int start = max(0, index - replace_start);
                int end = min(index + replace_end, spf - 1);
                float max_a = field_demod[start];
                float max_b = field_diffed[start];
                for (int nearby = start + 1; nearby < end; ++nearby) {
                    if (field_demod[nearby] > max_a) max_a = field_demod[nearby];
                    if (field_diffed[nearby] > max_b) max_b = field_diffed[nearby];
                }
                if (max_b < max_a) {
                    for (int nearby = start; nearby < end; ++nearby) {
                        field_demod[nearby] = field_diffed[nearby];
                    }
                }
            }
        }
        __syncthreads();
    }
}

__global__ void k_apply_rf_filter(]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

set(CUVHS_SERIAL_ENVELOPE_LAUNCH [=[        int field_blocks = (num_fields + T - 1) / T;
        k_roll_and_filtfilt_env_first_order<<<field_blocks, T>>>(
            d_envelope, d_envelope, state.d_env_work, spf, num_fields,
            state.env_b0, state.env_b1, state.env_a1, state.env_zi, 4);]=])
string(FIND
    "${CUVHS_FM_DEMOD_SOURCE}"
    "${CUVHS_SERIAL_ENVELOPE_LAUNCH}"
    CUVHS_SERIAL_ENVELOPE_LAUNCH_INDEX)
if(CUVHS_SERIAL_ENVELOPE_LAUNCH_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS FM source no longer has the expected serial envelope launch")
endif()
string(REPLACE
    "${CUVHS_SERIAL_ENVELOPE_LAUNCH}"
    [=[        if (force_serial_envelope) {
            const int field_blocks = (num_fields + T - 1) / T;
            k_roll_and_filtfilt_env_first_order<<<field_blocks, T>>>(
                d_envelope, d_envelope, state.d_env_work, spf, num_fields,
                state.env_b0, state.env_b1, state.env_a1, state.env_zi, 4);
        } else {
            constexpr int edge = 6;
            const int ext_len = spf + 2 * edge;
            const int total_extended = num_fields * ext_len;
            const int chunks_per_field =
                (ext_len + ENV_IIR_CHUNK_SAMPLES - 1) / ENV_IIR_CHUNK_SAMPLES;
            const int total_chunks = num_fields * chunks_per_field;
            float* chunk_gains = reinterpret_cast<float*>(state.d_fft_half);
            float* chunk_biases = chunk_gains + total_chunks;
            float* chunk_states = chunk_biases + total_chunks;

            k_prepare_env_extended<<<(total_extended + T - 1) / T, T>>>(
                d_envelope, state.d_env_work, spf, ext_len, num_fields, 4);
            for (int direction = 0; direction < 2; ++direction) {
                const bool reverse = direction != 0;
                k_summarize_env_iir_chunks<<<(total_chunks + T - 1) / T, T>>>(
                    state.d_env_work, chunk_gains, chunk_biases,
                    ext_len, chunks_per_field, num_fields,
                    state.env_b0, state.env_b1, state.env_a1, reverse);
                k_scan_env_iir_chunk_states<<<(num_fields + T - 1) / T, T>>>(
                    state.d_env_work, chunk_gains, chunk_biases, chunk_states,
                    ext_len, chunks_per_field, num_fields, state.env_zi, reverse);
                k_apply_env_iir_chunks<<<(total_chunks + T - 1) / T, T>>>(
                    state.d_env_work, chunk_states,
                    ext_len, chunks_per_field, num_fields,
                    state.env_b0, state.env_b1, state.env_a1, reverse);
            }
            k_copy_env_core<<<(total + T - 1) / T, T>>>(
                state.d_env_work, d_envelope, spf, ext_len, num_fields);
        }]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

set(CUVHS_MAIN_UNWRAP_LAUNCH [=[    {
        int blocks = (num_fields + T - 1) / T;
        k_unwrap_to_hz<<<blocks, T>>>(state.d_angle_work, d_demod, fs, spf, fmt.sample_rate, num_fields, OVERLAP_SAMPLES);
    }]=])
set(CUVHS_SYNC_UNWRAP_LAUNCH [=[    {
        int blocks = (num_fields + T - 1) / T;
        k_unwrap_to_hz<<<blocks, T>>>(state.d_angle_work, d_demod_05, spf, spf, fmt.sample_rate, num_fields, 0);]=])
foreach(unwrap_launch IN ITEMS CUVHS_MAIN_UNWRAP_LAUNCH CUVHS_SYNC_UNWRAP_LAUNCH)
    string(FIND
        "${CUVHS_FM_DEMOD_SOURCE}"
        "${${unwrap_launch}}"
        unwrap_launch_index)
    if(unwrap_launch_index EQUAL -1)
        message(FATAL_ERROR "Pinned cuVHS FM source no longer has an expected serial unwrap launch")
    endif()
endforeach()
string(REPLACE
    "${CUVHS_MAIN_UNWRAP_LAUNCH}"
    [=[    {
        if (force_serial_unwrap) {
            const int blocks = (num_fields + T - 1) / T;
            k_unwrap_to_hz_serial<<<blocks, T>>>(state.d_angle_work, d_demod, fs, spf, fmt.sample_rate, num_fields, OVERLAP_SAMPLES);
        } else {
            const int total = num_fields * spf;
            const int blocks = (total + T - 1) / T;
            k_unwrap_to_hz_parallel<<<blocks, T>>>(state.d_angle_work, d_demod, fs, spf, fmt.sample_rate, num_fields, OVERLAP_SAMPLES);
        }
        stage_mark("phase-main");
    }]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    "${CUVHS_SYNC_UNWRAP_LAUNCH}"
    [=[    {
        const int total = num_fields * spf;
        const int blocks = (total + T - 1) / T;
        if (force_serial_unwrap) {
            const int serial_blocks = (num_fields + T - 1) / T;
            k_unwrap_to_hz_serial<<<serial_blocks, T>>>(state.d_angle_work, d_demod_05, spf, spf, fmt.sample_rate, num_fields, 0);
        } else {
            k_unwrap_to_hz_parallel<<<blocks, T>>>(state.d_angle_work, d_demod_05, spf, spf, fmt.sample_rate, num_fields, 0);
        }
        stage_mark("phase-sync");]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")

string(REPLACE
    [=[#include <complex>]=]
    [=[#include <complex>
#include "fm_video_lpf_response.h"
#include <chrono>
#include <cstdlib>]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
set(CUVHS_FM_ENTRY [=[              int num_fields, size_t samples_per_field, const VideoFormat& fmt)
{]=])
string(FIND "${CUVHS_FM_DEMOD_SOURCE}" "${CUVHS_FM_ENTRY}" CUVHS_FM_ENTRY_INDEX)
if(CUVHS_FM_ENTRY_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS FM source no longer has the expected timing entry")
endif()
string(REPLACE
    "${CUVHS_FM_ENTRY}"
    [=[              int num_fields, size_t samples_per_field, const VideoFormat& fmt)
{
    const char* stage_env = std::getenv("CUVHS_STAGE_TIMING");
    const bool stage_timing = stage_env != nullptr && stage_env[0] != '\0' && stage_env[0] != '0';
    const char* serial_unwrap_env = std::getenv("CUVHS_FORCE_SERIAL_UNWRAP");
    const bool force_serial_unwrap = serial_unwrap_env != nullptr &&
        serial_unwrap_env[0] != '\0' && serial_unwrap_env[0] != '0';
    const char* serial_envelope_env = std::getenv("CUVHS_FORCE_SERIAL_ENVELOPE");
    const bool force_serial_envelope = serial_envelope_env != nullptr &&
        serial_envelope_env[0] != '\0' && serial_envelope_env[0] != '0';
    const char* serial_spikes_env = std::getenv("CUVHS_FORCE_SERIAL_SPIKES");
    const bool force_serial_spikes = serial_spikes_env != nullptr &&
        serial_spikes_env[0] != '\0' && serial_spikes_env[0] != '0';
    auto stage_last = std::chrono::steady_clock::now();
    auto stage_mark = [&](const char* name) {
        if (!stage_timing) return;
        cudaDeviceSynchronize();
        const auto now = std::chrono::steady_clock::now();
        const double milliseconds =
            std::chrono::duration<double, std::milli>(now - stage_last).count();
        std::fprintf(stderr, "  [cuda-fast stage] fm/%s %.3f ms\n", name, milliseconds);
        stage_last = now;
    };]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    [=[    cufftExecC2C(state.plan_c2c_inv, state.d_analytic, state.d_analytic, CUFFT_INVERSE);

    if (d_envelope) {]=]
    [=[    cufftExecC2C(state.plan_c2c_inv, state.d_analytic, state.d_analytic, CUFFT_INVERSE);
    stage_mark("analytic");

    if (d_envelope) {]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    [=[    if (d_demod_burst) {]=]
    [=[    stage_mark("envelope");
    if (d_demod_burst) {]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    [=[    {
        int total = num_fields * fs;
        int blocks = (total + T - 1) / T;
        k_compute_angles<<<blocks, T>>>(state.d_analytic, state.d_angle_work, total);
    }]=]
    [=[    stage_mark("burst-source");
    {
        int total = num_fields * fs;
        int blocks = (total + T - 1) / T;
        k_compute_angles<<<blocks, T>>>(state.d_analytic, state.d_angle_work, total);
    }]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    [=[    // ========== PART B: post-demod filtering ==========]=]
    [=[    stage_mark("phase-demod-and-spikes");

    // ========== PART B: post-demod filtering ==========]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    [=[        k_replace_spikes<<<blocks, T>>>(d_demod, d_demod_05, spf, num_fields, 8800000.0, 8, 30);]=]
    [=[        if (force_serial_spikes) {
            const int spike_blocks = (num_fields + T - 1) / T;
            k_replace_spikes<<<spike_blocks, T>>>(
                d_demod, d_demod_05, spf, num_fields, 8800000.0, 8, 30);
        } else {
            k_replace_spikes_tiled<<<num_fields, T>>>(
                d_demod, d_demod_05, spf, num_fields, 8800000.0, 8, 30);
        }
        stage_mark("spike-replace");]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    [=[    {
        int total = num_fields * fb;
        int blocks = (total + T - 1) / T;
        k_apply_complex_filter<<<blocks, T>>>(state.d_fft_half, state.d_post_fft, state.d_fvideo05, fb, total);
    }]=]
    [=[    stage_mark("post-main");
    {
        int total = num_fields * fb;
        int blocks = (total + T - 1) / T;
        k_apply_complex_filter<<<blocks, T>>>(state.d_fft_half, state.d_post_fft, state.d_fvideo05, fb, total);
    }]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
string(REPLACE
    [=[        cudaMemcpy(d_demod_05, d_scratch, static_cast<size_t>(total_dst) * sizeof(float), cudaMemcpyDeviceToDevice);
    }

}]=]
    [=[        cudaMemcpy(d_demod_05, d_scratch, static_cast<size_t>(total_dst) * sizeof(float), cudaMemcpyDeviceToDevice);
    }
    stage_mark("post-sync");

}]=]
    CUVHS_FM_DEMOD_SOURCE
    "${CUVHS_FM_DEMOD_SOURCE}")
