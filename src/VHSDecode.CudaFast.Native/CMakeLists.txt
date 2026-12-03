cmake_minimum_required(VERSION 3.26)

project(VHSDecodeCudaFast LANGUAGES CXX CUDA)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CUDA_STANDARD 17)
set(CMAKE_CUDA_STANDARD_REQUIRED ON)

if(NOT DEFINED CMAKE_CUDA_ARCHITECTURES)
    set(CMAKE_CUDA_ARCHITECTURES "75-real;80-real;86-real;89-real;89-virtual")
endif()

find_package(CUDAToolkit 13.0 REQUIRED)
include("${CMAKE_CURRENT_SOURCE_DIR}/cmake/Dependencies.cmake")

include("${CMAKE_CURRENT_SOURCE_DIR}/cmake/GenerateOverlays.cmake")
vhsdecode_cuda_fast_generate_overlays(
    "${cuvhs_SOURCE_DIR}"
    "${CMAKE_CURRENT_BINARY_DIR}/generated")

set(CUVHS_SOURCES
    "${CMAKE_CURRENT_SOURCE_DIR}/src/cuda_fast_geometry.cu"
    "${cuvhs_SOURCE_DIR}/src/gpu/device.cu"
    "${cuvhs_SOURCE_DIR}/src/format/video_format.cpp"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/pipeline.cu"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/fm_demod.cu"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/vsync_discover.cu"
    "${CMAKE_CURRENT_SOURCE_DIR}/overlay/pipeline/sync_pulses.cu"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/line_locs.cu"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/hsync_refine.cu"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/tbc_resample.cu"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/chroma_decode.cu"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/dropout_detect.cu")

add_library(vhsdecode_cuda_fast SHARED
    src/vhsdecode_cuda_fast.cpp
    src/cuda_fast_file_decode.cpp
    src/cuda_fast_pipeline_output.cpp
    src/cuda_fast_decimator.cu
    src/cuda_fast_ld_efm.cu
    src/cuda_fast_ld_video.cu
    src/cuda_fast_vhs_fft64.cu
    src/cuda_preview_output.cpp
    src/cuda_preview_render.cu
    src/cuda_preview_nvenc.cpp
    src/cuda_preview_nvenc_session.cpp
    src/raw_reader.cpp
    src/tbc_writer.cpp
    ${CUVHS_SOURCES})

target_compile_definitions(vhsdecode_cuda_fast PRIVATE
    VHSDECODE_CUDA_FAST_EXPORTS
    NOMINMAX
    _CRT_SECURE_NO_WARNINGS
    _USE_MATH_DEFINES)
target_include_directories(vhsdecode_cuda_fast PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/include"
    "${CMAKE_CURRENT_SOURCE_DIR}/src"
    "${CMAKE_CURRENT_BINARY_DIR}/generated/include"
    "${CMAKE_CURRENT_SOURCE_DIR}/overlay"
    "${cuvhs_SOURCE_DIR}/src"
    "${nv_codec_headers_SOURCE_DIR}/include")
target_link_libraries(
    vhsdecode_cuda_fast
    PRIVATE CUDA::cudart CUDA::cuda_driver CUDA::cufft)

set_source_files_properties(src/cuda_fast_ld_efm.cu src/cuda_fast_ld_video.cu src/cuda_fast_vhs_fft64.cu PROPERTIES
    COMPILE_OPTIONS "--fmad=false;--ftz=false")

if(MSVC)
    set_property(TARGET vhsdecode_cuda_fast PROPERTY
        MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")
    target_compile_options(vhsdecode_cuda_fast PRIVATE
        $<$<COMPILE_LANGUAGE:CXX>:/O2 /W4 /permissive- /utf-8>
        $<$<COMPILE_LANGUAGE:CUDA>:-O3 -Xcompiler=/O2 -Xcompiler=/utf-8>)
else()
    target_compile_options(vhsdecode_cuda_fast PRIVATE -O3)
endif()

set_target_properties(vhsdecode_cuda_fast PROPERTIES
    OUTPUT_NAME "vhsdecode_cuda_fast"
    CUDA_SEPARABLE_COMPILATION ON
    POSITION_INDEPENDENT_CODE ON)

add_executable(vhsdecode_cuda_fast_smoke tests/smoke.cpp)
target_include_directories(vhsdecode_cuda_fast_smoke PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_link_libraries(vhsdecode_cuda_fast_smoke PRIVATE vhsdecode_cuda_fast)

add_executable(
    vhsdecode_cuda_fast_cancellation_test
    tests/cancellation_latch_test.cpp)
target_include_directories(vhsdecode_cuda_fast_cancellation_test PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/src")
if(MSVC)
    target_compile_options(vhsdecode_cuda_fast_cancellation_test PRIVATE
        /O2 /W4 /permissive- /utf-8)
else()
    target_compile_options(vhsdecode_cuda_fast_cancellation_test PRIVATE -O3)
endif()

add_executable(vhsdecode_cuda_fast_file_abi_test tests/file_abi_test.cpp)
target_link_libraries(vhsdecode_cuda_fast_file_abi_test PRIVATE vhsdecode_cuda_fast)
target_include_directories(vhsdecode_cuda_fast_file_abi_test PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/include")

add_executable(vhsdecode_cuda_fast_file_output_test
    tests/file_output_test.cpp
    src/tbc_writer.cpp
    "${cuvhs_SOURCE_DIR}/src/format/video_format.cpp")
target_include_directories(vhsdecode_cuda_fast_file_output_test PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/src"
    "${cuvhs_SOURCE_DIR}/src")
target_compile_definitions(vhsdecode_cuda_fast_file_output_test PRIVATE
    NOMINMAX _CRT_SECURE_NO_WARNINGS)
if(MSVC)
    target_compile_options(vhsdecode_cuda_fast_file_output_test PRIVATE
        /O2 /W4 /permissive- /utf-8)
endif()

add_executable(
    vhsdecode_cuda_fast_preview_output_test
    tests/preview_output_test.cpp
    src/cuda_preview_nvenc_session.cpp)
target_include_directories(vhsdecode_cuda_fast_preview_output_test PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/include"
    "${CMAKE_CURRENT_SOURCE_DIR}/src"
    "${cuvhs_SOURCE_DIR}/src"
    "${nv_codec_headers_SOURCE_DIR}/include")
target_compile_definitions(vhsdecode_cuda_fast_preview_output_test PRIVATE NOMINMAX)
if(MSVC)
    target_compile_options(vhsdecode_cuda_fast_preview_output_test PRIVATE
        /O2 /W4 /permissive- /utf-8)
else()
    target_compile_options(vhsdecode_cuda_fast_preview_output_test PRIVATE -O3)
endif()

add_executable(
    vhsdecode_cuda_fast_fm_video_lpf_response_test
    tests/fm_video_lpf_response_test.cpp)
target_include_directories(vhsdecode_cuda_fast_fm_video_lpf_response_test PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/src"
    "${cuvhs_SOURCE_DIR}/src")
if(MSVC)
    target_compile_options(vhsdecode_cuda_fast_fm_video_lpf_response_test PRIVATE
        /O2 /W4 /permissive- /utf-8)
else()
    target_compile_options(vhsdecode_cuda_fast_fm_video_lpf_response_test PRIVATE -O3)
endif()

add_executable(vhsdecode_cuda_fast_sync_pulses_test
    tests/sync_pulses_test.cu
    "${CMAKE_CURRENT_SOURCE_DIR}/overlay/pipeline/sync_pulses.cu"
    "${cuvhs_SOURCE_DIR}/src/format/video_format.cpp")
target_include_directories(vhsdecode_cuda_fast_sync_pulses_test PRIVATE
    "${CMAKE_CURRENT_BINARY_DIR}/generated/include"
    "${CMAKE_CURRENT_SOURCE_DIR}/overlay"
    "${cuvhs_SOURCE_DIR}/src")
target_link_libraries(vhsdecode_cuda_fast_sync_pulses_test PRIVATE CUDA::cudart)
if(MSVC)
    target_compile_options(vhsdecode_cuda_fast_sync_pulses_test PRIVATE
        $<$<COMPILE_LANGUAGE:CXX>:/O2 /W4 /permissive- /utf-8>
        $<$<COMPILE_LANGUAGE:CUDA>:-O3 -Xcompiler=/O2 -Xcompiler=/utf-8>)
else()
    target_compile_options(vhsdecode_cuda_fast_sync_pulses_test PRIVATE -O3)
endif()
set_target_properties(vhsdecode_cuda_fast_sync_pulses_test PROPERTIES
    CUDA_SEPARABLE_COMPILATION ON)

add_executable(vhsdecode_cuda_fast_dropout_test
    tests/dropout_detect_test.cu
    "${CMAKE_CURRENT_SOURCE_DIR}/overlay/pipeline/dropout_detect.cu"
    "${cuvhs_SOURCE_DIR}/src/format/video_format.cpp")
target_include_directories(vhsdecode_cuda_fast_dropout_test PRIVATE
    "${CMAKE_CURRENT_BINARY_DIR}/generated/include"
    "${CMAKE_CURRENT_SOURCE_DIR}/overlay"
    "${cuvhs_SOURCE_DIR}/src")
target_link_libraries(vhsdecode_cuda_fast_dropout_test PRIVATE CUDA::cudart)
if(MSVC)
    target_compile_options(vhsdecode_cuda_fast_dropout_test PRIVATE
        $<$<COMPILE_LANGUAGE:CXX>:/O2 /W4 /permissive- /utf-8>
        $<$<COMPILE_LANGUAGE:CUDA>:-O3 -Xcompiler=/O2 -Xcompiler=/utf-8>)
else()
    target_compile_options(vhsdecode_cuda_fast_dropout_test PRIVATE -O3)
endif()
set_target_properties(vhsdecode_cuda_fast_dropout_test PROPERTIES
    CUDA_SEPARABLE_COMPILATION ON)

add_executable(
    vhsdecode_cuda_fast_synthetic_ntsc_test
    tests/synthetic_ntsc_test.cpp)
target_include_directories(vhsdecode_cuda_fast_synthetic_ntsc_test PRIVATE
    "${CMAKE_CURRENT_SOURCE_DIR}/include")
target_link_libraries(
    vhsdecode_cuda_fast_synthetic_ntsc_test
    PRIVATE vhsdecode_cuda_fast)

enable_testing()
add_test(
    NAME cuda_fast_generated_overlays
    COMMAND "${CMAKE_COMMAND}"
        "-DCUVHS_PINNED_SOURCE=${cuvhs_SOURCE_DIR}"
        "-DCUVHS_CONFIGURED_OUTPUT=${CMAKE_CURRENT_BINARY_DIR}/generated"
        "-DCUVHS_TEST_ROOT=${CMAKE_CURRENT_BINARY_DIR}/generated-overlay-tests"
        -P "${CMAKE_CURRENT_SOURCE_DIR}/cmake/tests/GeneratedOverlays.cmake")
add_test(NAME cuda_fast_probe COMMAND vhsdecode_cuda_fast_smoke)
add_test(
    NAME cuda_fast_parallel_preview_cancellation
    COMMAND vhsdecode_cuda_fast_cancellation_test)
add_test(NAME cuda_fast_file_abi COMMAND vhsdecode_cuda_fast_file_abi_test)
add_test(NAME cuda_fast_file_output COMMAND vhsdecode_cuda_fast_file_output_test)
add_test(
    NAME cuda_fast_preview_output
    COMMAND vhsdecode_cuda_fast_preview_output_test)
add_test(
    NAME cuda_fast_fm_video_lpf_response
    COMMAND vhsdecode_cuda_fast_fm_video_lpf_response_test)
add_test(
    NAME cuda_fast_parallel_sync_pulses
    COMMAND vhsdecode_cuda_fast_sync_pulses_test)
add_test(
    NAME cuda_fast_exact_style_dropouts
    COMMAND vhsdecode_cuda_fast_dropout_test)
add_test(
    NAME cuda_fast_synthetic_ntsc
    COMMAND vhsdecode_cuda_fast_synthetic_ntsc_test)

install(TARGETS vhsdecode_cuda_fast vhsdecode_cuda_fast_smoke
    RUNTIME DESTINATION .
    LIBRARY DESTINATION .)
install(FILES
    "${CMAKE_CURRENT_SOURCE_DIR}/THIRD-PARTY-NOTICES-CUDA-FAST.md"
    DESTINATION .)
