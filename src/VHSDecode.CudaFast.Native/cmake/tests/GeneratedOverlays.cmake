cmake_minimum_required(VERSION 3.26)

include("${CMAKE_CURRENT_LIST_DIR}/../GenerateOverlays.cmake")

# The injected-input pass must isolate CMake's expected fatal error from CTest.
if(DEFINED CUVHS_MUTATED_SOURCE)
    vhsdecode_cuda_fast_generate_overlays("${CUVHS_MUTATED_SOURCE}" "${CUVHS_MUTATED_OUTPUT}")
    return()
endif()

string(RANDOM LENGTH 12 ALPHABET 0123456789abcdef test_id)
set(test_dir "${CUVHS_TEST_ROOT}/${test_id}")
set(script_output "${test_dir}/generated")
vhsdecode_cuda_fast_generate_overlays("${CUVHS_PINNED_SOURCE}" "${script_output}")

# Verify both entry paths, including headers and every compiled translation unit.
set(expected_generated_files
    chroma_decode.cu
    dropout_detect.cu
    fm_demod.cu
    hsync_refine.cu
    include/pipeline/chroma_decode.h
    include/pipeline/dropout_detect.h
    include/pipeline/fm_demod.h
    include/pipeline/hsync_refine.h
    include/pipeline/line_locs.h
    include/pipeline/pipeline.h
    include/pipeline/sync_pulses.h
    include/pipeline/tbc_resample.h
    include/pipeline/vsync_discover.h
    line_locs.cu
    pipeline.cu
    tbc_resample.cu
    vsync_discover.cu)
foreach(output IN ITEMS "${script_output}" "${CUVHS_CONFIGURED_OUTPUT}")
    file(GLOB_RECURSE generated LIST_DIRECTORIES FALSE RELATIVE "${output}" "${output}/*")
    list(SORT generated)
    if(NOT generated STREQUAL expected_generated_files)
        message(FATAL_ERROR "Unexpected generated CUDA file layout in ${output}: ${generated}")
    endif()
endforeach()
foreach(name IN LISTS expected_generated_files)
    file(SHA256 "${script_output}/${name}" script_hash)
    file(SHA256 "${CUVHS_CONFIGURED_OUTPUT}/${name}" configured_hash)
    if(NOT script_hash STREQUAL configured_hash)
        message(FATAL_ERROR "CUDA staged output differs from the configured output for ${name}")
    endif()
endforeach()

set(mutated_source "${test_dir}/mutated-cuvhs")
set(mutated_output "${test_dir}/mutated-generated")
set(original_fm "${CUVHS_PINNED_SOURCE}/src/pipeline/fm_demod.cu")
file(SHA256 "${original_fm}" original_fm_hash)
file(COPY "${CUVHS_PINNED_SOURCE}/src/pipeline" DESTINATION "${mutated_source}/src")
set(mutated_fm "${mutated_source}/src/pipeline/fm_demod.cu")
file(READ "${mutated_fm}" fm_source)
string(REPLACE
    "__global__ void k_copy_and_pad"
    "__global__ void missing_fm_precision_anchor"
    modified_fm_source
    "${fm_source}")
if(fm_source STREQUAL modified_fm_source)
    message(FATAL_ERROR "The pinned FM source no longer contains the test anchor")
endif()
file(WRITE "${mutated_fm}" "${modified_fm_source}")

execute_process(
    COMMAND "${CMAKE_COMMAND}"
        "-DCUVHS_MUTATED_SOURCE=${mutated_source}"
        "-DCUVHS_MUTATED_OUTPUT=${mutated_output}"
        -P "${CMAKE_CURRENT_LIST_FILE}"
    RESULT_VARIABLE mutation_status
    ERROR_VARIABLE mutation_error)
if(mutation_status STREQUAL "0" OR
        NOT mutation_error MATCHES "Pinned cuVHS FM source no longer has the expected precision[ \t\r\n]+boundaries")
    message(FATAL_ERROR "CUDA generation did not reject the missing FM anchor: ${mutation_error}")
endif()
if(EXISTS "${mutated_output}/fm_demod.cu")
    message(FATAL_ERROR "CUDA generation published incompatible FM source")
endif()
file(SHA256 "${original_fm}" verified_fm_hash)
if(NOT original_fm_hash STREQUAL verified_fm_hash)
    message(FATAL_ERROR "CUDA generation changed its pinned FM input")
endif()
