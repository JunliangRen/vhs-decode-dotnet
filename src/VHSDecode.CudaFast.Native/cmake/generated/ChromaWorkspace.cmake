set(CUVHS_CHROMA_FILTER_BUILD [=[    float final_lower = (fmt.chroma_under / 1e6) * 0.9;
    float final_upper = (fmt.chroma_under / 1e6) * 0.75;
    float final_lo_hz = fmt.fsc - final_lower * 1e6;
    float final_hi_hz = fmt.fsc + final_upper * 1e6;
    auto final_bpf_resp = zpk_freqz_local(
        butter_digital_bandpass_zpk_local(4, final_lo_hz, final_hi_hz, fmt.output_rate),
        static_cast<std::size_t>(field_fft_size),
        true);
    auto* h_final_bpf = new float[field_freq_bins];
    for (int i = 0; i < field_freq_bins; i++) {
        h_final_bpf[i] = std::norm(final_bpf_resp[(size_t)i]) * field_fft_norm;
    }

    float* d_final_bpf_filter = nullptr;
    cudaMalloc(&d_final_bpf_filter, (size_t)field_freq_bins * sizeof(float));
    cudaMemcpy(d_final_bpf_filter, h_final_bpf,
               (size_t)field_freq_bins * sizeof(float), cudaMemcpyHostToDevice);
    delete[] h_final_bpf;]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_FILTER_BUILD}"
    CUVHS_CHROMA_FILTER_BUILD_INDEX)
if(CUVHS_CHROMA_FILTER_BUILD_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS chroma source no longer has the expected final-filter build")
endif()
string(REPLACE
    "${CUVHS_CHROMA_FILTER_BUILD}"
    [=[    std::vector<float> local_final_bpf;
    std::vector<float>& h_final_bpf = state != nullptr
        ? state->final_bpf_response
        : local_final_bpf;
    if (state == nullptr || state->final_bpf_size != field_fft_size ||
        h_final_bpf.size() != static_cast<size_t>(field_freq_bins)) {
        const float final_lower = (fmt.chroma_under / 1e6) * 0.9;
        const float final_upper = (fmt.chroma_under / 1e6) * 0.75;
        const float final_lo_hz = fmt.fsc - final_lower * 1e6;
        const float final_hi_hz = fmt.fsc + final_upper * 1e6;
        const auto final_bpf_resp = zpk_freqz_local(
            butter_digital_bandpass_zpk_local(4, final_lo_hz, final_hi_hz, fmt.output_rate),
            static_cast<std::size_t>(field_fft_size),
            true);
        h_final_bpf.resize(static_cast<size_t>(field_freq_bins));
        for (int i = 0; i < field_freq_bins; ++i) {
            h_final_bpf[static_cast<size_t>(i)] =
                std::norm(final_bpf_resp[static_cast<size_t>(i)]) * field_fft_norm;
        }
        if (state != nullptr) state->final_bpf_size = field_fft_size;
    }

    float* d_final_bpf_filter = nullptr;
    cudaMalloc(&d_final_bpf_filter, (size_t)field_freq_bins * sizeof(float));
    cudaMemcpy(d_final_bpf_filter, h_final_bpf.data(),
               (size_t)field_freq_bins * sizeof(float), cudaMemcpyHostToDevice);]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

string(REPLACE
    [=[#include "pipeline/chroma_decode.h"]=]
    [=[#include "pipeline/chroma_decode.h"
#include "cuda_fast_geometry.h"
#include <chrono>]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

string(REPLACE
    [=[// ============================================================================
// Host entry point
// ============================================================================]=]
    [=[struct CudaFastChromaWorkspace {
    int fft_size = 0;
    int field_fft_size = 0;
    int output_field_lines = 0;
    int chunk_lines = 0;
    int fields_per_chunk = 0;
    float* d_het_buf = nullptr;
    float* d_comb_buf = nullptr;
    float* d_metrics = nullptr;
    int* d_first_bad = nullptr;
    float* d_phase_i = nullptr;
    float* d_phase_q = nullptr;
    float* d_phase_adjust = nullptr;
    float* d_field_buf = nullptr;
    cufftComplex* d_field_fft = nullptr;
    cufftHandle plan_field_r2c = 0;
    cufftHandle plan_field_c2r = 0;

    void release() {
        if (plan_field_r2c) cufftDestroy(plan_field_r2c);
        if (plan_field_c2r) cufftDestroy(plan_field_c2r);
        if (d_het_buf) cudaFree(d_het_buf);
        if (d_comb_buf) cudaFree(d_comb_buf);
        if (d_metrics) cudaFree(d_metrics);
        if (d_first_bad) cudaFree(d_first_bad);
        if (d_phase_i) cudaFree(d_phase_i);
        if (d_phase_q) cudaFree(d_phase_q);
        if (d_phase_adjust) cudaFree(d_phase_adjust);
        if (d_field_buf) cudaFree(d_field_buf);
        if (d_field_fft) cudaFree(d_field_fft);
        *this = {};
    }

    bool compatible(int line_fft, int full_field_fft, int field_lines) const {
        return fft_size == line_fft &&
               field_fft_size == full_field_fft &&
               output_field_lines == field_lines &&
               chunk_lines >= field_lines &&
               d_het_buf && d_comb_buf && d_metrics && d_first_bad &&
               d_phase_i && d_phase_q && d_phase_adjust && d_field_buf && d_field_fft &&
               plan_field_r2c && plan_field_c2r;
    }
};

void chroma_state_release(ChromaState* state) {
    if (state == nullptr || state->workspace == nullptr) return;
    auto* workspace = static_cast<CudaFastChromaWorkspace*>(state->workspace);
    workspace->release();
    delete workspace;
    state->workspace = nullptr;
}

static bool ensure_chroma_workspace(
    CudaFastChromaWorkspace& workspace,
    int num_fields,
    int output_field_lines,
    int fft_size,
    int field_fft_size,
    int field_freq_bins)
{
    if (env_flag_enabled_local("CUVHS_FORCE_CHROMA_WORKSPACE_FAILURE")) {
        return false;
    }
    if (workspace.compatible(fft_size, field_fft_size, output_field_lines)) {
        return true;
    }

    workspace.release();
    size_t free_mem = 0;
    size_t total_mem = 0;
    if (cudaMemGetInfo(&free_mem, &total_mem) != cudaSuccess) return false;
    const size_t bytes_per_line =
        2 * static_cast<size_t>(fft_size) * sizeof(float) +
        (static_cast<size_t>(field_fft_size) * sizeof(float) +
         static_cast<size_t>(field_freq_bins) * sizeof(cufftComplex)) /
            static_cast<size_t>(output_field_lines);
    const size_t usable = static_cast<size_t>(free_mem * 0.8);
    int max_lines = static_cast<int>(usable / bytes_per_line);
    if (max_lines < output_field_lines) max_lines = output_field_lines;

    int max_chunk_lines = (4096 / output_field_lines) * output_field_lines;
    if (max_chunk_lines < output_field_lines) max_chunk_lines = output_field_lines;
    max_lines = std::min(max_lines, max_chunk_lines);
    int total_lines = std::max(num_fields, 1) * output_field_lines;
    int candidate_lines = std::min(max_lines, total_lines);
    candidate_lines = (candidate_lines / output_field_lines) * output_field_lines;
    if (candidate_lines < output_field_lines) candidate_lines = output_field_lines;

    int field_n[] = { field_fft_size };
    while (candidate_lines >= output_field_lines) {
        const int candidate_fields = candidate_lines / output_field_lines;
        const size_t het_bytes =
            static_cast<size_t>(candidate_lines) * fft_size * sizeof(float);
        cudaError_t status = cudaMalloc(&workspace.d_het_buf, het_bytes);
        if (status == cudaSuccess) status = cudaMalloc(&workspace.d_comb_buf, het_bytes);
        if (status == cudaSuccess) {
            status = cudaMalloc(&workspace.d_metrics, candidate_fields * sizeof(float));
        }
        if (status == cudaSuccess) status = cudaMalloc(&workspace.d_first_bad, sizeof(int));
        if (status == cudaSuccess) {
            status = cudaMalloc(&workspace.d_phase_i, candidate_fields * sizeof(float));
        }
        if (status == cudaSuccess) {
            status = cudaMalloc(&workspace.d_phase_q, candidate_fields * sizeof(float));
        }
        if (status == cudaSuccess) {
            status = cudaMalloc(&workspace.d_phase_adjust, candidate_fields * sizeof(float));
        }
        if (status == cudaSuccess) {
            status = cudaMalloc(
                &workspace.d_field_buf,
                static_cast<size_t>(candidate_fields) * field_fft_size * sizeof(float));
        }
        if (status == cudaSuccess) {
            status = cudaMalloc(
                &workspace.d_field_fft,
                static_cast<size_t>(candidate_fields) * field_freq_bins * sizeof(cufftComplex));
        }

        bool plans_ok = status == cudaSuccess &&
            cufftPlanMany(&workspace.plan_field_r2c, 1, field_n,
                          nullptr, 1, field_fft_size, nullptr, 1, field_freq_bins,
                          CUFFT_R2C, candidate_fields) == CUFFT_SUCCESS &&
            cufftPlanMany(&workspace.plan_field_c2r, 1, field_n,
                          nullptr, 1, field_freq_bins, nullptr, 1, field_fft_size,
                          CUFFT_C2R, candidate_fields) == CUFFT_SUCCESS;
        if (plans_ok) {
            workspace.fft_size = fft_size;
            workspace.field_fft_size = field_fft_size;
            workspace.output_field_lines = output_field_lines;
            workspace.chunk_lines = candidate_lines;
            workspace.fields_per_chunk = candidate_fields;
            return true;
        }

        workspace.release();
        const int next_fields = std::max(1, candidate_fields / 2);
        const int next_lines = next_fields * output_field_lines;
        if (next_lines == candidate_lines) break;
        candidate_lines = next_lines;
    }

    return false;
}

// ============================================================================
// Host entry point
// ============================================================================]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_CHROMA_ENTRY [=[                   ChromaState* state,
                   size_t raw_offset)
{]=])
string(FIND "${CUVHS_CHROMA_SOURCE}" "${CUVHS_CHROMA_ENTRY}" CUVHS_CHROMA_ENTRY_INDEX)
if(CUVHS_CHROMA_ENTRY_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS chroma source no longer has the expected entry timing point")
endif()
string(REPLACE
    "${CUVHS_CHROMA_ENTRY}"
    [=[                   ChromaState* state,
                   size_t raw_offset)
{
    const bool stage_timing = env_flag_enabled_local("CUVHS_STAGE_TIMING");
    auto stage_last = std::chrono::steady_clock::now();
    auto stage_mark = [&](const char* name) {
        if (!stage_timing) return;
        cudaDeviceSynchronize();
        const auto now = std::chrono::steady_clock::now();
        const double milliseconds =
            std::chrono::duration<double, std::milli>(now - stage_last).count();
        std::fprintf(stderr, "  [cuda-fast stage] chroma/%s %.3f ms\n", name, milliseconds);
        stage_last = now;
    };]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_CHROMA_GEOMETRY_HOST_BLOCK [=[    {
        std::vector<float> h_linelocs((size_t)num_fields * fmt.lines_per_frame);
        std::vector<int> h_is_first(num_fields);
        cudaMemcpy(h_linelocs.data(), d_linelocs,
                   (size_t)num_fields * fmt.lines_per_frame * sizeof(float),
                   cudaMemcpyDeviceToHost);
        cudaMemcpy(h_is_first.data(), d_is_first_field,
                   (size_t)num_fields * sizeof(int),
                   cudaMemcpyDeviceToHost);
        std::vector<float> h_level_adjust;
        compute_chroma_level_adjust_local(h_linelocs.data(), h_is_first.data(), num_fields,
                                          fmt.lines_per_frame, output_field_lines,
                                          fmt.samples_per_line, &h_level_adjust);
        cudaMemcpy(d_level_adjust_pre, h_level_adjust.data(),
                   (size_t)num_fields * output_field_lines * sizeof(float),
                   cudaMemcpyHostToDevice);
        cudaMemcpy(d_level_adjust_post, h_level_adjust.data(),
                   (size_t)num_fields * output_field_lines * sizeof(float),
                   cudaMemcpyHostToDevice);
        std::vector<float> h_source_coords;
        std::vector<float> h_source_level_adjust;
        compute_chroma_scale_field_params_local(h_linelocs.data(), h_is_first.data(), num_fields, fmt,
                                                &h_source_coords, &h_source_level_adjust);
        cudaMemcpy(d_source_coords_post, h_source_coords.data(),
                   (size_t)num_fields * field_samples * sizeof(float),
                   cudaMemcpyHostToDevice);
        cudaMemcpy(d_source_level_adjust_post, h_source_level_adjust.data(),
                   (size_t)num_fields * field_samples * sizeof(float),
                   cudaMemcpyHostToDevice);
    }]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_GEOMETRY_HOST_BLOCK}"
    CUVHS_CHROMA_GEOMETRY_HOST_BLOCK_INDEX)
if(CUVHS_CHROMA_GEOMETRY_HOST_BLOCK_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected initial host geometry block")
endif()
string(REPLACE
    "${CUVHS_CHROMA_GEOMETRY_HOST_BLOCK}"
    [=[    if (env_flag_enabled_local("CUVHS_FORCE_HOST_GEOMETRY") ||
        !cuda_fast_compute_chroma_geometry(
            d_linelocs,
            d_is_first_field,
            d_level_adjust_pre,
            d_level_adjust_post,
            d_source_coords_post,
            d_source_level_adjust_post,
            num_fields,
            fmt)) {
        // Preserve a correctness fallback for CUDA launch failures. The normal
        // cuda-fast path never downloads these geometry arrays.
        std::vector<float> h_linelocs((size_t)num_fields * fmt.lines_per_frame);
        std::vector<int> h_is_first(num_fields);
        cudaMemcpy(h_linelocs.data(), d_linelocs,
                   (size_t)num_fields * fmt.lines_per_frame * sizeof(float),
                   cudaMemcpyDeviceToHost);
        cudaMemcpy(h_is_first.data(), d_is_first_field,
                   (size_t)num_fields * sizeof(int),
                   cudaMemcpyDeviceToHost);
        std::vector<float> h_level_adjust;
        compute_chroma_level_adjust_local(h_linelocs.data(), h_is_first.data(), num_fields,
                                          fmt.lines_per_frame, output_field_lines,
                                          fmt.samples_per_line, &h_level_adjust);
        cudaMemcpy(d_level_adjust_pre, h_level_adjust.data(),
                   (size_t)num_fields * output_field_lines * sizeof(float),
                   cudaMemcpyHostToDevice);
        cudaMemcpy(d_level_adjust_post, h_level_adjust.data(),
                   (size_t)num_fields * output_field_lines * sizeof(float),
                   cudaMemcpyHostToDevice);
        std::vector<float> h_source_coords;
        std::vector<float> h_source_level_adjust;
        compute_chroma_scale_field_params_local(h_linelocs.data(), h_is_first.data(), num_fields, fmt,
                                                &h_source_coords, &h_source_level_adjust);
        cudaMemcpy(d_source_coords_post, h_source_coords.data(),
                   (size_t)num_fields * field_samples * sizeof(float),
                   cudaMemcpyHostToDevice);
        cudaMemcpy(d_source_level_adjust_post, h_source_level_adjust.data(),
                   (size_t)num_fields * field_samples * sizeof(float),
                   cudaMemcpyHostToDevice);
    }]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_CHROMA_POST_GEOMETRY_HOST_BLOCK [=[        std::vector<float> h_level_adjust_post;
        std::vector<int> h_is_first(num_fields);
        cudaMemcpy(h_is_first.data(), d_is_first_field,
                   (size_t)num_fields * sizeof(int),
                   cudaMemcpyDeviceToHost);
        compute_chroma_level_adjust_local(h_linelocs.data(), h_is_first.data(), num_fields,
                                          fmt.lines_per_frame, output_field_lines,
                                          fmt.samples_per_line, &h_level_adjust_post);
        std::vector<float> h_source_coords_post;
        std::vector<float> h_source_level_adjust_post;
        compute_chroma_scale_field_params_local(h_linelocs.data(), h_is_first.data(), num_fields, fmt,
                                                &h_source_coords_post, &h_source_level_adjust_post);
        cudaMemcpy(d_level_adjust_post, h_level_adjust_post.data(),
                   (size_t)num_fields * output_field_lines * sizeof(float),
                   cudaMemcpyHostToDevice);
        cudaMemcpy(d_source_coords_post, h_source_coords_post.data(),
                   (size_t)num_fields * field_samples * sizeof(float),
                   cudaMemcpyHostToDevice);
        cudaMemcpy(d_source_level_adjust_post, h_source_level_adjust_post.data(),
                   (size_t)num_fields * field_samples * sizeof(float),
                   cudaMemcpyHostToDevice);
        cudaMemcpy(d_linelocs, h_linelocs.data(),
                   (size_t)num_fields * fmt.lines_per_frame * sizeof(float),
                   cudaMemcpyHostToDevice);]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_POST_GEOMETRY_HOST_BLOCK}"
    CUVHS_CHROMA_POST_GEOMETRY_HOST_BLOCK_INDEX)
if(CUVHS_CHROMA_POST_GEOMETRY_HOST_BLOCK_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected post-sync host geometry block")
endif()
string(REPLACE
    "${CUVHS_CHROMA_POST_GEOMETRY_HOST_BLOCK}"
    [=[        cudaMemcpy(d_linelocs, h_linelocs.data(),
                   (size_t)num_fields * fmt.lines_per_frame * sizeof(float),
                   cudaMemcpyHostToDevice);
        if (env_flag_enabled_local("CUVHS_FORCE_HOST_GEOMETRY") ||
            !cuda_fast_compute_chroma_geometry(
                d_linelocs,
                d_is_first_field,
                d_level_adjust_post,
                nullptr,
                d_source_coords_post,
                d_source_level_adjust_post,
                num_fields,
                fmt)) {
            std::vector<float> h_level_adjust_post;
            std::vector<int> h_is_first(num_fields);
            cudaMemcpy(h_is_first.data(), d_is_first_field,
                       (size_t)num_fields * sizeof(int),
                       cudaMemcpyDeviceToHost);
            compute_chroma_level_adjust_local(h_linelocs.data(), h_is_first.data(), num_fields,
                                              fmt.lines_per_frame, output_field_lines,
                                              fmt.samples_per_line, &h_level_adjust_post);
            std::vector<float> h_source_coords_post;
            std::vector<float> h_source_level_adjust_post;
            compute_chroma_scale_field_params_local(h_linelocs.data(), h_is_first.data(), num_fields, fmt,
                                                    &h_source_coords_post, &h_source_level_adjust_post);
            cudaMemcpy(d_level_adjust_post, h_level_adjust_post.data(),
                       (size_t)num_fields * output_field_lines * sizeof(float),
                       cudaMemcpyHostToDevice);
            cudaMemcpy(d_source_coords_post, h_source_coords_post.data(),
                       (size_t)num_fields * field_samples * sizeof(float),
                       cudaMemcpyHostToDevice);
            cudaMemcpy(d_source_level_adjust_post, h_source_level_adjust_post.data(),
                       (size_t)num_fields * field_samples * sizeof(float),
                       cudaMemcpyHostToDevice);
        }]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

# Keep the large chroma scratch buffers and cuFFT plans alive for the lifetime
# of a Pipeline.  The original source rebuilt them for every field batch, even
# when the format and transform sizes were unchanged.  A local workspace keeps
# the standalone/null-state contract intact and provides an A/B diagnostic.
set(CUVHS_CHROMA_WORKSPACE_BEGIN
    [=[    // Determine chunk size from available VRAM]=])
set(CUVHS_CHROMA_WORKSPACE_END
    [=[    const char* dump_k4_dir = env_string_local("CUVHS_K4_DUMP_DIR");]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_WORKSPACE_BEGIN}"
    CUVHS_CHROMA_WORKSPACE_BEGIN_INDEX)
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_WORKSPACE_END}"
    CUVHS_CHROMA_WORKSPACE_END_INDEX)
if(CUVHS_CHROMA_WORKSPACE_BEGIN_INDEX EQUAL -1 OR
   CUVHS_CHROMA_WORKSPACE_END_INDEX EQUAL -1 OR
   CUVHS_CHROMA_WORKSPACE_END_INDEX LESS CUVHS_CHROMA_WORKSPACE_BEGIN_INDEX)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected workspace block")
endif()
string(SUBSTRING
    "${CUVHS_CHROMA_SOURCE}"
    0
    ${CUVHS_CHROMA_WORKSPACE_BEGIN_INDEX}
    CUVHS_CHROMA_WORKSPACE_PREFIX)
string(SUBSTRING
    "${CUVHS_CHROMA_SOURCE}"
    ${CUVHS_CHROMA_WORKSPACE_END_INDEX}
    -1
    CUVHS_CHROMA_WORKSPACE_SUFFIX)
set(CUVHS_CHROMA_WORKSPACE_REPLACEMENT [=[    const bool persistent_workspace =
        state != nullptr &&
        !env_flag_enabled_local("CUVHS_DISABLE_PERSISTENT_CHROMA_WORKSPACE");
    CudaFastChromaWorkspace local_workspace;
    CudaFastChromaWorkspace* workspace = &local_workspace;
    if (persistent_workspace) {
        if (state->workspace == nullptr) {
            state->workspace = new CudaFastChromaWorkspace();
        }
        workspace = static_cast<CudaFastChromaWorkspace*>(state->workspace);
    }

    if (!ensure_chroma_workspace(
            *workspace,
            num_fields,
            output_field_lines,
            fft_size,
            field_fft_size,
            field_freq_bins)) {
        fprintf(stderr,
                "  [chroma] Failed to allocate persistent temp buffers/plans even at one-field chunk size\n");
        if (!persistent_workspace) local_workspace.release();
        cudaFree(d_field_track);
        cudaFree(d_field_phase_offset);
        cudaFree(d_level_adjust_pre);
        cudaFree(d_level_adjust_post);
        cudaFree(d_source_coords_post);
        cudaFree(d_source_level_adjust_post);
        cudaFree(d_final_bpf_filter);
        return false;
    }

    const int fields_per_chunk = workspace->fields_per_chunk;
    float* d_het_buf = workspace->d_het_buf;
    float* d_comb_buf = workspace->d_comb_buf;
    float* d_metrics = workspace->d_metrics;
    int* d_first_bad = workspace->d_first_bad;
    float* d_phase_i = workspace->d_phase_i;
    float* d_phase_q = workspace->d_phase_q;
    float* d_phase_adjust = workspace->d_phase_adjust;
    float* d_field_buf = workspace->d_field_buf;
    cufftComplex* d_field_fft = workspace->d_field_fft;
    const cufftHandle plan_field_r2c = workspace->plan_field_r2c;
    const cufftHandle plan_field_c2r = workspace->plan_field_c2r;

]=])
set(CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_WORKSPACE_PREFIX}${CUVHS_CHROMA_WORKSPACE_REPLACEMENT}${CUVHS_CHROMA_WORKSPACE_SUFFIX}")

# A cuFFT plan has a fixed batch count.  Running its full capacity for the last
# partial chunk is safe because transforms are independent and only the valid
# fields are consumed.  It avoids destroying the persistent plans for every
# short final chunk.
set(CUVHS_CHROMA_PARTIAL_REPLAN_BEGIN
    [=[        if (lines_this < chunk_lines) {]=])
set(CUVHS_CHROMA_PARTIAL_REPLAN_END
    [=[        // Retry loop: process chunk, check for track flips, retry if needed]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_PARTIAL_REPLAN_BEGIN}"
    CUVHS_CHROMA_PARTIAL_REPLAN_BEGIN_INDEX)
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_PARTIAL_REPLAN_END}"
    CUVHS_CHROMA_PARTIAL_REPLAN_END_INDEX)
if(CUVHS_CHROMA_PARTIAL_REPLAN_BEGIN_INDEX EQUAL -1 OR
   CUVHS_CHROMA_PARTIAL_REPLAN_END_INDEX EQUAL -1 OR
   CUVHS_CHROMA_PARTIAL_REPLAN_END_INDEX LESS CUVHS_CHROMA_PARTIAL_REPLAN_BEGIN_INDEX)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected partial-chunk replan block")
endif()
string(SUBSTRING
    "${CUVHS_CHROMA_SOURCE}"
    0
    ${CUVHS_CHROMA_PARTIAL_REPLAN_BEGIN_INDEX}
    CUVHS_CHROMA_PARTIAL_REPLAN_PREFIX)
string(SUBSTRING
    "${CUVHS_CHROMA_SOURCE}"
    ${CUVHS_CHROMA_PARTIAL_REPLAN_END_INDEX}
    -1
    CUVHS_CHROMA_PARTIAL_REPLAN_SUFFIX)
set(CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_PARTIAL_REPLAN_PREFIX}${CUVHS_CHROMA_PARTIAL_REPLAN_SUFFIX}")

# Workspace-owned allocations are released by the Pipeline destructor.  The
# null-state/diagnostic path continues to release its local workspace here.
set(CUVHS_CHROMA_WORKSPACE_CLEANUP [=[    cufftDestroy(plan_r2c);
    cufftDestroy(plan_c2r);
    cufftDestroy(plan_field_r2c);
    cufftDestroy(plan_field_c2r);
    cudaFree(d_het_buf);
    cudaFree(d_comb_buf);
    cudaFree(d_fft_buf);
    cudaFree(d_field_buf);
    cudaFree(d_field_fft);
    cudaFree(d_metrics);
    cudaFree(d_first_bad);
    cudaFree(d_phase_adjust);
    cudaFree(d_phase_q);
    cudaFree(d_phase_i);]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_WORKSPACE_CLEANUP}"
    CUVHS_CHROMA_WORKSPACE_CLEANUP_INDEX)
if(CUVHS_CHROMA_WORKSPACE_CLEANUP_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected workspace cleanup block")
endif()
string(REPLACE
    "${CUVHS_CHROMA_WORKSPACE_CLEANUP}"
    [=[    stage_mark("processing");
    if (!persistent_workspace) local_workspace.release();]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

string(REPLACE
    [=[    // Free detection buffers (only needed for initial auto-detect above)]=]
    [=[    stage_mark("setup-and-detect");

    // Free detection buffers (only needed for initial auto-detect above)]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")
string(REPLACE
    [=[    const char* dump_k4_dir = env_string_local("CUVHS_K4_DUMP_DIR");]=]
    [=[    stage_mark("workspace-and-plans");

    const char* dump_k4_dir = env_string_local("CUVHS_K4_DUMP_DIR");]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")
set(CUVHS_CHROMA_SUCCESS_TAIL [=[        state->cycle_start = uses_ntsc_family_phase
            ? (cycle_start + num_fields) % 8
            : 0;
    }
}]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_SUCCESS_TAIL}"
    CUVHS_CHROMA_SUCCESS_TAIL_INDEX)
if(CUVHS_CHROMA_SUCCESS_TAIL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected success tail")
endif()
string(REPLACE
    "${CUVHS_CHROMA_SUCCESS_TAIL}"
    [=[        state->cycle_start = uses_ntsc_family_phase
            ? (cycle_start + num_fields) % 8
            : 0;
    }
    return true;
}]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")
file(WRITE
    "${CUVHS_GENERATED_DIR}/chroma_decode.cu"
    "${CUVHS_CHROMA_SOURCE}")
