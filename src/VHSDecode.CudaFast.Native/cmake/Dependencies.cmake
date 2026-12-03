include(FetchContent)

set(VHSDECODE_CUVHS_COMMIT "c55e72073f44b27e8839efb842e4345af39887f7"
    CACHE STRING "Pinned cuVHS source commit")
set(VHSDECODE_CUVHS_SOURCE_DIR "" CACHE PATH
    "Existing cuVHS source checkout; when empty the pinned source is fetched")

if(VHSDECODE_CUVHS_SOURCE_DIR)
    get_filename_component(cuvhs_SOURCE_DIR "${VHSDECODE_CUVHS_SOURCE_DIR}" ABSOLUTE)
    if(NOT EXISTS "${cuvhs_SOURCE_DIR}/src/pipeline/pipeline.cu")
        message(FATAL_ERROR "VHSDECODE_CUVHS_SOURCE_DIR is not a cuVHS source tree: ${cuvhs_SOURCE_DIR}")
    endif()
else()
    FetchContent_Declare(cuvhs
        GIT_REPOSITORY https://github.com/hunterschuler/cuVHS.git
        GIT_TAG ${VHSDECODE_CUVHS_COMMIT}
        EXCLUDE_FROM_ALL)
    FetchContent_MakeAvailable(cuvhs)
endif()

set(VHSDECODE_NV_CODEC_HEADERS_COMMIT
    "1889e62e2d35ff7aa9baca2bceb14f053785e6f1"
    CACHE STRING "Pinned nv-codec-headers source commit")
set(VHSDECODE_NV_CODEC_HEADERS_SOURCE_DIR "" CACHE PATH
    "Existing nv-codec-headers checkout; when empty the pinned source is fetched")

if(VHSDECODE_NV_CODEC_HEADERS_SOURCE_DIR)
    get_filename_component(
        nv_codec_headers_SOURCE_DIR
        "${VHSDECODE_NV_CODEC_HEADERS_SOURCE_DIR}"
        ABSOLUTE)
    if(NOT EXISTS
        "${nv_codec_headers_SOURCE_DIR}/include/ffnvcodec/nvEncodeAPI.h")
        message(FATAL_ERROR
            "VHSDECODE_NV_CODEC_HEADERS_SOURCE_DIR is not an nv-codec-headers source tree: ${nv_codec_headers_SOURCE_DIR}")
    endif()
else()
    FetchContent_Declare(nv_codec_headers
        GIT_REPOSITORY https://github.com/FFmpeg/nv-codec-headers.git
        GIT_TAG ${VHSDECODE_NV_CODEC_HEADERS_COMMIT}
        EXCLUDE_FROM_ALL)
    FetchContent_MakeAvailable(nv_codec_headers)
endif()
