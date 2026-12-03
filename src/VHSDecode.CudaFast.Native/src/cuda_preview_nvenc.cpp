#include "cuda_preview_nvenc.h"

#include "cuda_preview_error.h"

#include <cuda_runtime.h>

#include <cstring>
#include <sstream>

namespace vhsdecode::cuda_fast::detail {

CudaPreviewNvenc::~CudaPreviewNvenc()
{
    release_resources();
    unload_api();
}

bool CudaPreviewNvenc::open(
    const VideoFormat& format, const CudaPreviewOutputSettings& settings, std::string& error)
{
#if !defined(_WIN32)
    return preview_fail(error, "Direct CUDA/NVENC preview currently supports Windows only.");
#else
    if (cudaSetDevice(settings.device_id) != cudaSuccess) {
        return preview_fail(error, "CUDA preview could not select the configured GPU.");
    }
    if (cudaFree(nullptr) != cudaSuccess) {
        return preview_fail(error, "CUDA preview could not initialize the primary CUDA context.");
    }
    CUcontext cuda_context = nullptr;
    if (cuCtxGetCurrent(&cuda_context) != CUDA_SUCCESS || cuda_context == nullptr) {
        return preview_fail(error, "CUDA preview could not obtain the current CUDA context for NVENC.");
    }

    nvenc_module = LoadLibraryW(L"nvEncodeAPI64.dll");
    if (nvenc_module == nullptr) {
        return preview_fail(error, "nvEncodeAPI64.dll was not found in the NVIDIA display driver.");
    }
    using GetMaxVersion = NVENCSTATUS (NVENCAPI*)(uint32_t*);
    using CreateInstance = NVENCSTATUS (NVENCAPI*)(NV_ENCODE_API_FUNCTION_LIST*);
    auto get_max_version = reinterpret_cast<GetMaxVersion>(
        GetProcAddress(nvenc_module, "NvEncodeAPIGetMaxSupportedVersion"));
    auto create_instance = reinterpret_cast<CreateInstance>(
        GetProcAddress(nvenc_module, "NvEncodeAPICreateInstance"));
    if (get_max_version == nullptr || create_instance == nullptr) {
        return preview_fail(error, "The NVIDIA driver does not expose the required NVENC entry points.");
    }
    uint32_t driver_version = 0;
    if (!CudaPreviewNvencSession::check_status(error, "NvEncodeAPIGetMaxSupportedVersion", get_max_version(&driver_version))) {
        return false;
    }
    const uint32_t requested_version =
        (NVENCAPI_MAJOR_VERSION << 4) | NVENCAPI_MINOR_VERSION;
    if (driver_version < requested_version) {
        std::ostringstream message;
        message << "The NVIDIA driver supports NVENC API 0x" << std::hex
            << driver_version << " but preview requires 0x" << requested_version << '.';
        return preview_fail(error, message.str());
    }

    std::memset(&session_.api, 0, sizeof(session_.api));
    session_.api.version = NV_ENCODE_API_FUNCTION_LIST_VER;
    if (!CudaPreviewNvencSession::check_status(error, "NvEncodeAPICreateInstance", create_instance(&session_.api))) return false;

    NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS open_params{};
    open_params.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
    open_params.deviceType = NV_ENC_DEVICE_TYPE_CUDA;
    open_params.device = cuda_context;
    open_params.apiVersion = NVENCAPI_VERSION;
    if (!CudaPreviewNvencSession::check_status(error,
            "nvEncOpenEncodeSessionEx",
            session_.api.nvEncOpenEncodeSessionEx(&open_params, &session_.encoder))) {
        return false;
    }

    NV_ENC_PRESET_CONFIG preset{};
    preset.version = NV_ENC_PRESET_CONFIG_VER;
    preset.presetCfg.version = NV_ENC_CONFIG_VER;
    if (!CudaPreviewNvencSession::check_status(error,
            "nvEncGetEncodePresetConfigEx",
            session_.api.nvEncGetEncodePresetConfigEx(
                session_.encoder,
                NV_ENC_CODEC_H264_GUID,
                NV_ENC_PRESET_P1_GUID,
                NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY,
                &preset))) {
        return false;
    }

    NV_ENC_CONFIG encode_config = preset.presetCfg;
    encode_config.version = NV_ENC_CONFIG_VER;
    encode_config.profileGUID = NV_ENC_H264_PROFILE_MAIN_GUID;
    encode_config.gopLength = settings.gop_length;
    encode_config.frameIntervalP = 1;
    encode_config.rcParams.rateControlMode = NV_ENC_PARAMS_RC_CONSTQP;
    encode_config.rcParams.constQP.qpIntra = settings.constant_qp;
    encode_config.rcParams.constQP.qpInterP = settings.constant_qp;
    encode_config.rcParams.constQP.qpInterB = settings.constant_qp;
    NV_ENC_CONFIG_H264& h264 = encode_config.encodeCodecConfig.h264Config;
    h264.level = NV_ENC_LEVEL_H264_31;
    h264.idrPeriod = settings.gop_length;
    h264.repeatSPSPPS = 1;
    h264.outputAUD = 1;
    h264.chromaFormatIDC = 1;
    NV_ENC_CONFIG_H264_VUI_PARAMETERS& vui = h264.h264VUIParameters;
    vui.videoSignalTypePresentFlag = 1;
    vui.videoFormat = format.system == VideoSystem::PAL
        ? NV_ENC_VUI_VIDEO_FORMAT_PAL
        : NV_ENC_VUI_VIDEO_FORMAT_NTSC;
    vui.videoFullRangeFlag = 0;
    vui.colourDescriptionPresentFlag = 1;
    vui.colourPrimaries = format.system == VideoSystem::PAL
        ? NV_ENC_VUI_COLOR_PRIMARIES_BT470BG
        : NV_ENC_VUI_COLOR_PRIMARIES_SMPTE170M;
    vui.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_BT709;
    vui.colourMatrix = format.system == VideoSystem::PAL
        ? NV_ENC_VUI_MATRIX_COEFFS_BT470BG
        : NV_ENC_VUI_MATRIX_COEFFS_SMPTE170M;
    vui.timingInfoPresentFlag = 1;
    vui.numUnitInTicks = settings.frame_rate_denominator;
    vui.timeScale = settings.frame_rate_numerator * 2;

    NV_ENC_INITIALIZE_PARAMS initialize{};
    initialize.version = NV_ENC_INITIALIZE_PARAMS_VER;
    initialize.encodeGUID = NV_ENC_CODEC_H264_GUID;
    initialize.presetGUID = NV_ENC_PRESET_P1_GUID;
    initialize.encodeWidth = settings.width;
    initialize.encodeHeight = settings.height;
    initialize.darWidth = settings.width;
    initialize.darHeight = settings.height;
    initialize.frameRateNum = settings.frame_rate_numerator;
    initialize.frameRateDen = settings.frame_rate_denominator;
    initialize.enableEncodeAsync = 0;
    initialize.enablePTD = 1;
    initialize.tuningInfo = NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;
    initialize.encodeConfig = &encode_config;
    initialize.maxEncodeWidth = settings.width;
    initialize.maxEncodeHeight = settings.height;
    if (!CudaPreviewNvencSession::check_status(error,
            "nvEncInitializeEncoder",
            session_.api.nvEncInitializeEncoder(session_.encoder, &initialize))) {
        return false;
    }
    return true;
#endif
}

bool CudaPreviewNvenc::register_input(
    const CudaPreviewOutputSettings& settings, CUarray nv12_array,
    uint32_t nv12_allocation_width, std::string& error)
{
    NV_ENC_REGISTER_RESOURCE registration{};
    registration.version = NV_ENC_REGISTER_RESOURCE_VER;
    registration.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_CUDAARRAY;
    registration.width = settings.width;
    registration.height = settings.height;
    registration.pitch = nv12_allocation_width;
    registration.resourceToRegister = reinterpret_cast<void*>(nv12_array);
    registration.bufferFormat = NV_ENC_BUFFER_FORMAT_NV12;
    registration.bufferUsage = NV_ENC_INPUT_IMAGE;
    if (!CudaPreviewNvencSession::check_status(error,
            "nvEncRegisterResource",
            session_.api.nvEncRegisterResource(session_.encoder, &registration))) {
        return false;
    }
    session_.registered_input = registration.registeredResource;

    NV_ENC_CREATE_BITSTREAM_BUFFER create_bitstream{};
    create_bitstream.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
    if (!CudaPreviewNvencSession::check_status(error,
            "nvEncCreateBitstreamBuffer",
            session_.api.nvEncCreateBitstreamBuffer(session_.encoder, &create_bitstream))) {
        return false;
    }
    session_.bitstream = create_bitstream.bitstreamBuffer;
    return true;
}

bool CudaPreviewNvenc::encode(
    const CudaPreviewOutputSettings& settings, uint32_t nv12_allocation_width,
    uint32_t frames_encoded, uint64_t& encoded_bytes, std::string& error)
{
    return session_.encode(settings, nv12_allocation_width, frames_encoded, encoded_bytes, error);
}

void CudaPreviewNvenc::release_resources()
{
    session_.release();
}

void CudaPreviewNvenc::unload_api()
{
#if defined(_WIN32)
    if (nvenc_module != nullptr) {
        FreeLibrary(nvenc_module);
        nvenc_module = nullptr;
    }
#endif
}

}  // namespace vhsdecode::cuda_fast::detail
