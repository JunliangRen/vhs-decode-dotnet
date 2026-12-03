file(MAKE_DIRECTORY "${CUVHS_GENERATED_DIR}")
file(MAKE_DIRECTORY "${CUVHS_GENERATED_DIR}/include/pipeline")

# Generate a complete, internally consistent FP32 view of the pipeline
# interfaces. The original pinned source remains untouched and Exact/IPP never
# include these headers.
set(CUVHS_FP32_PIPELINE_HEADERS
    fm_demod.h
    sync_pulses.h
    line_locs.h
    hsync_refine.h
    tbc_resample.h
    chroma_decode.h
    vsync_discover.h
    pipeline.h)
foreach(header_name IN LISTS CUVHS_FP32_PIPELINE_HEADERS)
    vhsdecode_cuda_fast_generate_fp32_source(
        "${CUVHS_GENERATED_DIR}/include/pipeline/${header_name}"
        "${cuvhs_SOURCE_DIR}/src/pipeline/${header_name}")
endforeach()

# PAL VHS specifies video_lpf_freq as a Butterworth corner frequency, while
# NTSC VHS explicitly uses the pinned cuVHS Super-Gaussian interpretation.
# Apply that profile distinction consistently to preview and full decode.

# PAL fields do not share the same first output line: Exact starts the first
# field at line 3 and the second field at line 4. Pass the already detected
# parity into K5 instead of using cuVHS's fixed line-1 origin.
set(CUVHS_TBC_HEADER_PATH
    "${CUVHS_GENERATED_DIR}/include/pipeline/tbc_resample.h")
file(READ "${CUVHS_TBC_HEADER_PATH}" CUVHS_TBC_HEADER_SOURCE)
set(CUVHS_TBC_HEADER_GEOMETRY [=[                  const float* d_linelocs,
                  const float* d_level_adjust,]=])
string(FIND
    "${CUVHS_TBC_HEADER_SOURCE}"
    "${CUVHS_TBC_HEADER_GEOMETRY}"
    CUVHS_TBC_HEADER_GEOMETRY_INDEX)
if(CUVHS_TBC_HEADER_GEOMETRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS TBC header no longer has the expected geometry parameters")
endif()
string(REPLACE
    "${CUVHS_TBC_HEADER_GEOMETRY}"
    [=[                  const float* d_linelocs,
                  const int* d_is_first_field,
                  const float* d_level_adjust,]=]
    CUVHS_TBC_HEADER_SOURCE
    "${CUVHS_TBC_HEADER_SOURCE}")
file(WRITE "${CUVHS_TBC_HEADER_PATH}" "${CUVHS_TBC_HEADER_SOURCE}")

set(CUVHS_PIPELINE_HEADER_PATH
    "${CUVHS_GENERATED_DIR}/include/pipeline/pipeline.h")
file(READ "${CUVHS_PIPELINE_HEADER_PATH}" CUVHS_PIPELINE_HEADER_SOURCE)
set(CUVHS_PIPELINE_VECTOR_INCLUDE "#include <vector>")
string(FIND
    "${CUVHS_PIPELINE_HEADER_SOURCE}"
    "${CUVHS_PIPELINE_VECTOR_INCLUDE}"
    CUVHS_PIPELINE_VECTOR_INCLUDE_INDEX)
if(CUVHS_PIPELINE_VECTOR_INCLUDE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline header no longer has the expected vector include")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_VECTOR_INCLUDE}"
    [=[#include <thread>
#include <vector>]=]
    CUVHS_PIPELINE_HEADER_SOURCE
    "${CUVHS_PIPELINE_HEADER_SOURCE}")
string(REPLACE
    "float64"
    "FP32"
    CUVHS_PIPELINE_HEADER_SOURCE
    "${CUVHS_PIPELINE_HEADER_SOURCE}")
set(CUVHS_PIPELINE_CONSTRUCTOR_DECL [=[    Pipeline(const GPUDevice& gpu, const VideoFormat& fmt,
             RawReader& reader, TBCWriter& writer);]=])
string(FIND
    "${CUVHS_PIPELINE_HEADER_SOURCE}"
    "${CUVHS_PIPELINE_CONSTRUCTOR_DECL}"
    CUVHS_PIPELINE_CONSTRUCTOR_DECL_INDEX)
if(CUVHS_PIPELINE_CONSTRUCTOR_DECL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline header no longer has the expected constructor")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_CONSTRUCTOR_DECL}"
    [=[    Pipeline(const GPUDevice& gpu, const VideoFormat& fmt,
             RawReader& reader, TBCWriter& writer,
             unsigned int maximum_output_fields);]=]
    CUVHS_PIPELINE_HEADER_SOURCE
    "${CUVHS_PIPELINE_HEADER_SOURCE}")
set(CUVHS_PIPELINE_BATCH_STATE "    int batch_size = 0;")
string(FIND
    "${CUVHS_PIPELINE_HEADER_SOURCE}"
    "${CUVHS_PIPELINE_BATCH_STATE}"
    CUVHS_PIPELINE_BATCH_STATE_INDEX)
if(CUVHS_PIPELINE_BATCH_STATE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline header no longer has the expected batch state")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_BATCH_STATE}"
    [=[    int batch_size = 0;
    unsigned int maximum_output_fields = 0;]=]
    CUVHS_PIPELINE_HEADER_SOURCE
    "${CUVHS_PIPELINE_HEADER_SOURCE}")
set(CUVHS_PIPELINE_PARITY_STATE
    "    int k2b_prev_first_field = -1;")
string(FIND
    "${CUVHS_PIPELINE_HEADER_SOURCE}"
    "${CUVHS_PIPELINE_PARITY_STATE}"
    CUVHS_PIPELINE_PARITY_STATE_INDEX)
if(CUVHS_PIPELINE_PARITY_STATE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline header no longer has the expected parity state")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_PARITY_STATE}"
    [=[    int k2b_prev_first_field = -1;
    int k2b_startup_hsync_streak = 0;
    bool output_have_parity = false;
    bool output_last_parity = false; // per-decode writer cadence state]=]
    CUVHS_PIPELINE_HEADER_SOURCE
    "${CUVHS_PIPELINE_HEADER_SOURCE}")
set(CUVHS_PIPELINE_RAW_BUFFER_STATE
    "    void* d_raw = nullptr;         // raw input samples (batch)")
string(FIND
    "${CUVHS_PIPELINE_HEADER_SOURCE}"
    "${CUVHS_PIPELINE_RAW_BUFFER_STATE}"
    CUVHS_PIPELINE_RAW_BUFFER_STATE_INDEX)
if(CUVHS_PIPELINE_RAW_BUFFER_STATE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline header no longer has the expected raw buffer state")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_RAW_BUFFER_STATE}"
    [=[    void* d_raw = nullptr;         // FP32 raw input samples (batch)
    void* d_raw_s16 = nullptr;     // optional native-rate PCM16 staging
    void* d_raw_source_f32 = nullptr; // optional native-rate FP32 staging
    std::vector<int16_t> h_half_rate_raw_s16;
    std::vector<float> h_half_rate_raw_f32;

    // The next seekable PCM16 batch is read while the current batch finishes
    // its GPU and output stages. This remains pageable memory because the
    // measured page-locked variant regressed end-to-end throughput.
    std::thread raw_prefetch_thread;
    int16_t* h_prefetch_raw_s16 = nullptr;
    size_t h_prefetch_capacity_samples = 0;
    size_t prefetch_raw_offset = 0;
    int prefetch_num_fields = 0;
    size_t prefetch_lead_samples = 0;
    size_t prefetch_total_samples = 0;
    size_t prefetch_tail_samples = 0;
    size_t prefetch_n_read = 0;
    size_t prefetch_tail_read = 0;
    size_t prefetch_half_rate_logical_samples_read = 0;
    bool prefetch_half_rate = false;
    bool prefetch_half_rate_read_ok = false;
    bool prefetch_valid = false;]=]
    CUVHS_PIPELINE_HEADER_SOURCE
    "${CUVHS_PIPELINE_HEADER_SOURCE}")
set(CUVHS_PIPELINE_FREE_DECL "    void free_buffers();")
string(FIND
    "${CUVHS_PIPELINE_HEADER_SOURCE}"
    "${CUVHS_PIPELINE_FREE_DECL}"
    CUVHS_PIPELINE_FREE_DECL_INDEX)
if(CUVHS_PIPELINE_FREE_DECL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline header no longer has the expected free declaration")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_FREE_DECL}"
    [=[    void free_buffers();
    void start_raw_prefetch(size_t raw_offset, int num_fields);
    void stop_raw_prefetch();]=]
    CUVHS_PIPELINE_HEADER_SOURCE
    "${CUVHS_PIPELINE_HEADER_SOURCE}")
file(WRITE "${CUVHS_PIPELINE_HEADER_PATH}" "${CUVHS_PIPELINE_HEADER_SOURCE}")

# Cache the expensive field-wide chroma response in the pipeline-owned state.
# This is host control data, not part of the signal data plane, and survives
# across GPU batches of the same decode.
set(CUVHS_CHROMA_HEADER_PATH
    "${CUVHS_GENERATED_DIR}/include/pipeline/chroma_decode.h")
file(READ "${CUVHS_CHROMA_HEADER_PATH}" CUVHS_CHROMA_HEADER_SOURCE)
set(CUVHS_CHROMA_STATE_TAIL
    "    int prev_quadrant = -1;         // burst phase quadrant from last field (for phase delta)")
string(FIND
    "${CUVHS_CHROMA_HEADER_SOURCE}"
    "${CUVHS_CHROMA_STATE_TAIL}"
    CUVHS_CHROMA_STATE_TAIL_INDEX)
if(CUVHS_CHROMA_STATE_TAIL_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS chroma state no longer has the expected cache insertion point")
endif()
string(REPLACE
    "${CUVHS_CHROMA_STATE_TAIL}"
    [=[    int prev_quadrant = -1;         // burst phase quadrant from last field (for phase delta)
    int final_bpf_size = 0;
    std::vector<float> final_bpf_response; // cached host FP32 response for this format
    void* workspace = nullptr;             // persistent opaque GPU workspace]=]
    CUVHS_CHROMA_HEADER_SOURCE
    "${CUVHS_CHROMA_HEADER_SOURCE}")
string(REPLACE
    [=[};

// Kernel 6: Chroma Decode]=]
    [=[};

void chroma_state_release(ChromaState* state);

// Kernel 6: Chroma Decode]=]
    CUVHS_CHROMA_HEADER_SOURCE
    "${CUVHS_CHROMA_HEADER_SOURCE}")
set(CUVHS_CHROMA_DECODE_DECLARATION "void chroma_decode(")
string(FIND
    "${CUVHS_CHROMA_HEADER_SOURCE}"
    "${CUVHS_CHROMA_DECODE_DECLARATION}"
    CUVHS_CHROMA_DECODE_DECLARATION_INDEX)
if(CUVHS_CHROMA_DECODE_DECLARATION_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma header no longer has the expected decode declaration")
endif()
string(REPLACE
    "${CUVHS_CHROMA_DECODE_DECLARATION}"
    "bool chroma_decode("
    CUVHS_CHROMA_HEADER_SOURCE
    "${CUVHS_CHROMA_HEADER_SOURCE}")
file(WRITE "${CUVHS_CHROMA_HEADER_PATH}" "${CUVHS_CHROMA_HEADER_SOURCE}")
vhsdecode_cuda_fast_generate_fp32_source(
    "${CUVHS_GENERATED_DIR}/include/pipeline/dropout_detect.h"
    "${CUVHS_OVERLAY_DIR}/pipeline/dropout_detect.h")
