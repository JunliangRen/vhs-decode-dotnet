vhsdecode_cuda_fast_generate_fp32_source(
    "${CUVHS_GENERATED_DIR}/vsync_discover.cu"
    "${cuvhs_SOURCE_DIR}/src/pipeline/vsync_discover.cu")
vhsdecode_cuda_fast_generate_fp32_source(
    "${CUVHS_GENERATED_DIR}/line_locs.cu"
    "${cuvhs_SOURCE_DIR}/src/pipeline/line_locs.cu")
vhsdecode_cuda_fast_generate_fp32_source(
    "${CUVHS_GENERATED_DIR}/hsync_refine.cu"
    "${cuvhs_SOURCE_DIR}/src/pipeline/hsync_refine.cu")
vhsdecode_cuda_fast_generate_fp32_source(
    "${CUVHS_GENERATED_DIR}/tbc_resample.cu"
    "${cuvhs_SOURCE_DIR}/src/pipeline/tbc_resample.cu")

set(CUVHS_TBC_SOURCE_PATH
    "${CUVHS_GENERATED_DIR}/tbc_resample.cu")
file(READ "${CUVHS_TBC_SOURCE_PATH}" CUVHS_TBC_SOURCE)

set(CUVHS_TBC_KERNEL_GEOMETRY [=[    const float* __restrict__ linelocs,    // [num_fields x lines_per_frame]
    const float* __restrict__ level_adjust,// [num_fields x output_field_lines]]=])
string(FIND
    "${CUVHS_TBC_SOURCE}"
    "${CUVHS_TBC_KERNEL_GEOMETRY}"
    CUVHS_TBC_KERNEL_GEOMETRY_INDEX)
if(CUVHS_TBC_KERNEL_GEOMETRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS TBC kernel no longer has the expected geometry parameters")
endif()
string(REPLACE
    "${CUVHS_TBC_KERNEL_GEOMETRY}"
    [=[    const float* __restrict__ linelocs,    // [num_fields x lines_per_frame]
    const int* __restrict__ is_first_field, // [num_fields], 1=first, 0=second
    const float* __restrict__ level_adjust,// [num_fields x output_field_lines]]=]
    CUVHS_TBC_SOURCE
    "${CUVHS_TBC_SOURCE}")

set(CUVHS_TBC_FIXED_LINE_ORIGIN [=[    int ll_line = out_line + 1;
    int ll_next = ll_line + 1;]=])
string(FIND
    "${CUVHS_TBC_SOURCE}"
    "${CUVHS_TBC_FIXED_LINE_ORIGIN}"
    CUVHS_TBC_FIXED_LINE_ORIGIN_INDEX)
if(CUVHS_TBC_FIXED_LINE_ORIGIN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS TBC kernel no longer has the expected fixed line origin")
endif()
string(REPLACE
    "${CUVHS_TBC_FIXED_LINE_ORIGIN}"
    [=[    int first_output_line = 1;
    if (lines_per_frame == 625 && is_first_field != nullptr) {
        first_output_line = is_first_field[field] == 1 ? 3 : 4;
    }
    int ll_line = out_line + first_output_line;
    int ll_next = ll_line + 1;]=]
    CUVHS_TBC_SOURCE
    "${CUVHS_TBC_SOURCE}")

set(CUVHS_TBC_SAMPLE_PHASE
    "    float coord = line_start + frac * line_len;")
string(FIND
    "${CUVHS_TBC_SOURCE}"
    "${CUVHS_TBC_SAMPLE_PHASE}"
    CUVHS_TBC_SAMPLE_PHASE_INDEX)
if(CUVHS_TBC_SAMPLE_PHASE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS TBC kernel no longer has the expected sample phase")
endif()
string(REPLACE
    "${CUVHS_TBC_SAMPLE_PHASE}"
    [=[    float coord = line_start + frac * line_len;
    // Match the Exact path's observed fractional luma phase without adding
    // another device/host resampling pass to the FP32 preview-oriented path.
    coord += 0.375f * line_len / (float)output_line_len;]=]
    CUVHS_TBC_SOURCE
    "${CUVHS_TBC_SOURCE}")

set(CUVHS_TBC_HOST_GEOMETRY [=[void tbc_resample(const float* d_demod,
                  const float* d_linelocs,
                  const float* d_level_adjust,]=])
string(FIND
    "${CUVHS_TBC_SOURCE}"
    "${CUVHS_TBC_HOST_GEOMETRY}"
    CUVHS_TBC_HOST_GEOMETRY_INDEX)
if(CUVHS_TBC_HOST_GEOMETRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS TBC host entry no longer has the expected geometry parameters")
endif()
string(REPLACE
    "${CUVHS_TBC_HOST_GEOMETRY}"
    [=[void tbc_resample(const float* d_demod,
                  const float* d_linelocs,
                  const int* d_is_first_field,
                  const float* d_level_adjust,]=]
    CUVHS_TBC_SOURCE
    "${CUVHS_TBC_SOURCE}")

set(CUVHS_TBC_KERNEL_CALL_GEOMETRY [=[        d_demod,
        d_linelocs,
        d_level_adjust,]=])
string(FIND
    "${CUVHS_TBC_SOURCE}"
    "${CUVHS_TBC_KERNEL_CALL_GEOMETRY}"
    CUVHS_TBC_KERNEL_CALL_GEOMETRY_INDEX)
if(CUVHS_TBC_KERNEL_CALL_GEOMETRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS TBC host entry no longer has the expected kernel call")
endif()
string(REPLACE
    "${CUVHS_TBC_KERNEL_CALL_GEOMETRY}"
    [=[        d_demod,
        d_linelocs,
        d_is_first_field,
        d_level_adjust,]=]
    CUVHS_TBC_SOURCE
    "${CUVHS_TBC_SOURCE}")

file(WRITE "${CUVHS_TBC_SOURCE_PATH}" "${CUVHS_TBC_SOURCE}")
