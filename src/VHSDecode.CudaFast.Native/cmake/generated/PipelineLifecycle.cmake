set(CUVHS_PIPELINE_RUN_ENTRY [=[bool Pipeline::run() {
    if (!allocate_buffers())
        return false;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_RUN_ENTRY}"
    CUVHS_PIPELINE_RUN_ENTRY_INDEX)
if(CUVHS_PIPELINE_RUN_ENTRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected run entry")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_RUN_ENTRY}"
    [=[bool Pipeline::run() {
    stop_raw_prefetch();
    field_offsets.clear();
    k2b_prev_first_field = -1;
    k2b_startup_hsync_streak = 0;
    output_have_parity = false;
    output_last_parity = false;
    k2b_prev_progressive_field = -1;
    k2b_prev_first_hsync_readloc = -1;
    k2b_prev_first_hsync_loc = -1.0f;
    k2b_prev_first_hsync_diff = -1.0f;
    chroma_state.valid = false;
    chroma_state.current_track = 0;
    chroma_state.good_metric_threshold = 0.0f;
    chroma_state.cycle_start = 0;
    chroma_state.prev_quadrant = -1;

    // The first managed FLAC read and CUDA/cuFFT initialization are both
    // substantial one-time costs. Start the bounded read first so device
    // allocation and plan construction can overlap it. The normal batch is
    // capped at 16; an explicit diagnostic override is honored as well.
    int initial_prefetch_fields = 16;
    const char* initial_batch_override = env_string("CUVHS_BATCH_SIZE");
    if (initial_batch_override != nullptr) {
        initial_prefetch_fields = std::max(1, atoi(initial_batch_override));
    }
    start_raw_prefetch(0, initial_prefetch_fields);
    if (d_raw == nullptr && !allocate_buffers()) {
        stop_raw_prefetch();
        return false;
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_RUN_LOOP [=[    while (true) {
        int fields_this_chunk = batch_size;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_RUN_LOOP}"
    CUVHS_PIPELINE_RUN_LOOP_INDEX)
if(CUVHS_PIPELINE_RUN_LOOP_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected output-completion loop")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_RUN_LOOP}"
    [=[    while (true) {
        if (writer.output_complete()) break;
        int fields_this_chunk = batch_size;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_PROCESS_FAILURE [=[        if (processed < 0) {
            free_buffers();
            return false;
        }]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_PROCESS_FAILURE}"
    CUVHS_PIPELINE_PROCESS_FAILURE_INDEX)
if(CUVHS_PIPELINE_PROCESS_FAILURE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected process failure cleanup")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_PROCESS_FAILURE}"
    [=[        if (processed < 0) {
            stop_raw_prefetch();
            demod_state.destroy();
            chroma_state_release(&chroma_state);
            free_buffers();
            return false;
        }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_FINALIZE [=[    return writer.finalize();]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_FINALIZE}"
    CUVHS_PIPELINE_FINALIZE_INDEX)
if(CUVHS_PIPELINE_FINALIZE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected finalization return")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_FINALIZE}"
    [=[    stop_raw_prefetch();
    return writer.finalize();]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_CHECKPOINT_STATE [=[    auto t_start = std::chrono::steady_clock::now();
    int total_fields = 0;
    size_t raw_offset = 0;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_CHECKPOINT_STATE}"
    CUVHS_PIPELINE_CHECKPOINT_STATE_INDEX)
if(CUVHS_PIPELINE_CHECKPOINT_STATE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected checkpoint state")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_CHECKPOINT_STATE}"
    [=[    auto t_start = std::chrono::steady_clock::now();
    auto last_json_checkpoint = t_start;
    int total_fields = 0;
    size_t raw_offset = 0;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_JSON_CHECKPOINT [=[        // Write JSON after each chunk so partial results are usable if we crash/get killed
        writer.write_json();]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_JSON_CHECKPOINT}"
    CUVHS_PIPELINE_JSON_CHECKPOINT_INDEX)
if(CUVHS_PIPELINE_JSON_CHECKPOINT_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected JSON checkpoint")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_JSON_CHECKPOINT}"
    [=[        // Keep partial metadata usable without rewriting a growing JSON
        // document every ~0.1-second GPU batch. A crash can lose roughly one
        // second of metadata, and finalize() always writes the complete file.
        const auto checkpoint_now = std::chrono::steady_clock::now();
        if (env_flag_enabled("CUVHS_FORCE_JSON_EVERY_CHUNK")
            || checkpoint_now - last_json_checkpoint >= std::chrono::seconds(1)) {
            writer.write_json();
            last_json_checkpoint = checkpoint_now;
        }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PROCESS_CHUNK_ENTRY
    "int Pipeline::process_chunk(size_t raw_offset, int num_fields, size_t& next_raw_offset) {")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PROCESS_CHUNK_ENTRY}"
    CUVHS_PROCESS_CHUNK_ENTRY_INDEX)
if(CUVHS_PROCESS_CHUNK_ENTRY_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS pipeline no longer has the expected stage timing entry")
endif()
string(REPLACE
    "${CUVHS_PROCESS_CHUNK_ENTRY}"
    [=[int Pipeline::process_chunk(size_t raw_offset, int num_fields, size_t& next_raw_offset) {
    const bool stage_timing = env_flag_enabled("CUVHS_STAGE_TIMING");
    auto stage_last = std::chrono::steady_clock::now();
    auto stage_mark = [&](const char* name) {
        if (!stage_timing) return;
        cudaDeviceSynchronize();
        const auto now = std::chrono::steady_clock::now();
        const double milliseconds =
            std::chrono::duration<double, std::milli>(now - stage_last).count();
        std::fprintf(stderr, "  [cuda-fast stage] pipeline/%s %.3f ms\n", name, milliseconds);
        stage_last = now;
    };]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

string(REPLACE
    [=[    // ================================================================
    // NEW: Global Pulse Discovery (Replaces uniform-stride K2/K3)]=]
    [=[    stage_mark("upload-and-fm");

    // ================================================================
    // NEW: Global Pulse Discovery (Replaces uniform-stride K2/K3)]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
string(REPLACE
    [=[    // K4: Refine Line Locations via Hsync Zero-Crossing]=]
    [=[    stage_mark("field-discovery-and-k2b");

    // K4: Refine Line Locations via Hsync Zero-Crossing]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
string(REPLACE
    [=[    // K5: TBC Resample]=]
    [=[    stage_mark("hsync-and-chroma");

    // K5: TBC Resample]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
string(REPLACE
    [=[    if (!dropout_detect(static_cast<float*>(d_envelope),]=]
    [=[    stage_mark("luma-resample");
    if (!dropout_detect(static_cast<float*>(d_envelope),]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
string(REPLACE
    [=[    // Download TBC results + dropout metadata and write to disk]=]
    [=[    stage_mark("dropout");

    if (writer.accepts_device_fields()) {
        std::vector<int> h_preview_is_first(static_cast<size_t>(fields_loaded));
        const cudaError_t parity_status = cudaMemcpy(
            h_preview_is_first.data(),
            d_is_first_field,
            static_cast<size_t>(fields_loaded) * sizeof(int),
            cudaMemcpyDeviceToHost);
        const int* h_preview_phase_ids =
            field_phase_ids.size() >= static_cast<size_t>(fields_loaded)
            ? field_phase_ids.data()
            : nullptr;
        const bool output_ok = parity_status == cudaSuccess
            && writer.write_preview_device_fields(
                static_cast<const uint16_t*>(d_tbc_luma),
                static_cast<const uint16_t*>(d_tbc_chroma),
                static_cast<const int*>(d_do_lines),
                static_cast<const int*>(d_do_starts),
                static_cast<const int*>(d_do_ends),
                static_cast<const int*>(d_do_count),
                h_preview_is_first.data(),
                chunk_field_offsets.data(),
                h_preview_phase_ids,
                raw_offset,
                fields_loaded);
        delete[] h_k3_debug;
        if (d_k3_debug) cudaFree(d_k3_debug);
        cudaFree(d_field_offsets);
        stage_mark("gpu-preview-render-and-encode");
        return output_ok ? fields_loaded : -1;
    }

    // Download TBC results + dropout metadata and write to disk]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PROCESS_CHUNK_RETURN [=[    if (d_k3_debug) cudaFree(d_k3_debug);
    cudaFree(d_field_offsets);

    return fields_loaded;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PROCESS_CHUNK_RETURN}"
    CUVHS_PROCESS_CHUNK_RETURN_INDEX)
if(CUVHS_PROCESS_CHUNK_RETURN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected chunk return")
endif()
string(REPLACE
    "${CUVHS_PROCESS_CHUNK_RETURN}"
    [=[    if (d_k3_debug) cudaFree(d_k3_debug);
    cudaFree(d_field_offsets);
    stage_mark("download-and-write");

    return fields_loaded;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

string(REPLACE
    [=[#include "pipeline/pipeline.h"]=]
    [=[#include "pipeline/pipeline.h"
#include "cuda_fast_decimator.h"
#include "cuda_fast_geometry.h"]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_K5_HOST_GEOMETRY_BLOCK [=[    auto* h_k5_linelocs = new float[(size_t)fields_loaded * fmt.lines_per_frame];
    auto* h_k5_is_first = new int[fields_loaded];
    std::vector<float> h_k5_level_adjust;
    cudaMemcpy(h_k5_linelocs, k5_linelocs,
               (size_t)fields_loaded * fmt.lines_per_frame * sizeof(float),
               cudaMemcpyDeviceToHost);
    cudaMemcpy(h_k5_is_first, d_is_first_field,
               (size_t)fields_loaded * sizeof(int),
               cudaMemcpyDeviceToHost);
    compute_k5_level_adjust(h_k5_linelocs, h_k5_is_first, fields_loaded, fmt, &h_k5_level_adjust);
    cudaMemcpy(d_k5_level_adjust, h_k5_level_adjust.data(),
               (size_t)fields_loaded * fmt.output_field_lines * sizeof(float),
               cudaMemcpyHostToDevice);]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K5_HOST_GEOMETRY_BLOCK}"
    CUVHS_K5_HOST_GEOMETRY_BLOCK_INDEX)
if(CUVHS_K5_HOST_GEOMETRY_BLOCK_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected K5 host geometry block")
endif()
string(REPLACE
    "${CUVHS_K5_HOST_GEOMETRY_BLOCK}"
    [=[    if (env_flag_enabled("CUVHS_FORCE_HOST_GEOMETRY") ||
        !cuda_fast_compute_k5_level_adjust(
            k5_linelocs,
            static_cast<int*>(d_is_first_field),
            static_cast<float*>(d_k5_level_adjust),
            fields_loaded,
            fmt)) {
        auto* h_k5_linelocs = new float[(size_t)fields_loaded * fmt.lines_per_frame];
        auto* h_k5_is_first = new int[fields_loaded];
        std::vector<float> h_k5_level_adjust;
        cudaMemcpy(h_k5_linelocs, k5_linelocs,
                   (size_t)fields_loaded * fmt.lines_per_frame * sizeof(float),
                   cudaMemcpyDeviceToHost);
        cudaMemcpy(h_k5_is_first, d_is_first_field,
                   (size_t)fields_loaded * sizeof(int),
                   cudaMemcpyDeviceToHost);
        compute_k5_level_adjust(h_k5_linelocs, h_k5_is_first, fields_loaded, fmt, &h_k5_level_adjust);
        cudaMemcpy(d_k5_level_adjust, h_k5_level_adjust.data(),
                   (size_t)fields_loaded * fmt.output_field_lines * sizeof(float),
                   cudaMemcpyHostToDevice);
        delete[] h_k5_linelocs;
        delete[] h_k5_is_first;
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

# The old unconditional delete statements belonged to the host geometry path;
# the fallback above owns its temporary arrays locally now.
string(REPLACE
    [=[    delete[] h_k5_linelocs;
    delete[] h_k5_is_first;]=]
    ""
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_K5_PAL_LEVEL_ORIGIN
    "        const int lineoffset = (fmt.lines_per_frame == 525) ? (is_first ? 2 : 3) : 1;")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K5_PAL_LEVEL_ORIGIN}"
    CUVHS_K5_PAL_LEVEL_ORIGIN_INDEX)
if(CUVHS_K5_PAL_LEVEL_ORIGIN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected K5 level origin")
endif()
string(REPLACE
    "${CUVHS_K5_PAL_LEVEL_ORIGIN}"
    [=[        const int lineoffset = (fmt.lines_per_frame == 625)
            ? (is_first ? 1 : 2)
            : ((fmt.lines_per_frame == 525) ? (is_first ? 2 : 3) : 1);]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_K5_REFINED_CALL [=[    tbc_resample(static_cast<float*>(d_demod),
                 k5_linelocs,
                 static_cast<float*>(d_k5_level_adjust),]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K5_REFINED_CALL}"
    CUVHS_K5_REFINED_CALL_INDEX)
if(CUVHS_K5_REFINED_CALL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected refined K5 call")
endif()
string(REPLACE
    "${CUVHS_K5_REFINED_CALL}"
    [=[    tbc_resample(static_cast<float*>(d_demod),
                 k5_linelocs,
                 static_cast<int*>(d_is_first_field),
                 static_cast<float*>(d_k5_level_adjust),]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_K5_COARSE_CALL [=[        tbc_resample(static_cast<float*>(d_demod),
                     static_cast<float*>(d_linelocs_coarse),
                     static_cast<float*>(d_k5_level_adjust),]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K5_COARSE_CALL}"
    CUVHS_K5_COARSE_CALL_INDEX)
if(CUVHS_K5_COARSE_CALL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected coarse K5 call")
endif()
string(REPLACE
    "${CUVHS_K5_COARSE_CALL}"
    [=[        tbc_resample(static_cast<float*>(d_demod),
                     static_cast<float*>(d_linelocs_coarse),
                     static_cast<int*>(d_is_first_field),
                     static_cast<float*>(d_k5_level_adjust),]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

file(WRITE
    "${CUVHS_GENERATED_DIR}/pipeline.cu"
    "${CUVHS_PIPELINE_SOURCE}")
