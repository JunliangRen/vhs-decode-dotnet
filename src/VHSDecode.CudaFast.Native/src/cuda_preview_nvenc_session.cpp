#include "cuda_preview_nvenc_session.h"

#include "cuda_preview_error.h"

#include <sstream>

namespace {

std::string nvenc_status_message(const char* operation, NVENCSTATUS status)
{
    std::ostringstream stream;
    stream << operation << " failed with NVENC status " << static_cast<int>(status) << '.';
    return stream.str();
}

}  // namespace

namespace vhsdecode::cuda_fast::detail {

bool CudaPreviewNvencSession::check_status(
    std::string& error, const char* operation, NVENCSTATUS status)
{
    return status == NV_ENC_SUCCESS || preview_fail(error, nvenc_status_message(operation, status));
}

bool CudaPreviewNvencSession::encode(
    const CudaPreviewOutputSettings& settings, uint32_t nv12_allocation_width,
    uint32_t frames_encoded, uint64_t& encoded_bytes, std::string& error)
{
    NV_ENC_MAP_INPUT_RESOURCE mapping{};
    mapping.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
    mapping.registeredResource = registered_input;
    if (!check_status(error, "nvEncMapInputResource", api.nvEncMapInputResource(encoder, &mapping))) {
        return false;
    }
    mapped_input = mapping.mappedResource;

    NV_ENC_PIC_PARAMS picture{};
    picture.version = NV_ENC_PIC_PARAMS_VER;
    picture.inputBuffer = mapped_input;
    picture.bufferFmt = mapping.mappedBufferFmt;
    picture.inputWidth = settings.width;
    picture.inputHeight = settings.height;
    picture.inputPitch = nv12_allocation_width;
    picture.outputBitstream = bitstream;
    picture.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
    picture.inputTimeStamp = frames_encoded;
    picture.inputDuration = 1;
    if (frames_encoded % settings.gop_length == 0) {
        picture.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR
            | NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
    }
    const NVENCSTATUS encode_status = api.nvEncEncodePicture(encoder, &picture);
    if (encode_status != NV_ENC_SUCCESS) {
        api.nvEncUnmapInputResource(encoder, mapped_input);
        mapped_input = nullptr;
        if (encode_status == NV_ENC_ERR_NEED_MORE_INPUT) {
            return preview_fail(error, "NVENC unexpectedly buffered a zero-latency preview frame.");
        }
        return preview_fail(error, nvenc_status_message("nvEncEncodePicture", encode_status));
    }

    NV_ENC_LOCK_BITSTREAM lock{};
    lock.version = NV_ENC_LOCK_BITSTREAM_VER;
    lock.outputBitstream = bitstream;
    lock.doNotWait = 0;
    if (!check_status(error, "nvEncLockBitstream", api.nvEncLockBitstream(encoder, &lock))) {
        api.nvEncUnmapInputResource(encoder, mapped_input);
        mapped_input = nullptr;
        return false;
    }
    bool callback_ok = true;
    if (lock.bitstreamSizeInBytes > 0) {
        callback_ok = settings.bitstream_callback(
            settings.user_data,
            static_cast<const uint8_t*>(lock.bitstreamBufferPtr),
            lock.bitstreamSizeInBytes) == 0;
        if (callback_ok) encoded_bytes += lock.bitstreamSizeInBytes;
    }
    const NVENCSTATUS unlock_status = api.nvEncUnlockBitstream(encoder, bitstream);
    const NVENCSTATUS unmap_status = api.nvEncUnmapInputResource(encoder, mapped_input);
    mapped_input = nullptr;
    if (!callback_ok) return preview_fail(error, "The managed H.264 sink rejected NVENC output.");
    if (!check_status(error, "nvEncUnlockBitstream", unlock_status)) return false;
    if (!check_status(error, "nvEncUnmapInputResource", unmap_status)) return false;
    return true;
}

void CudaPreviewNvencSession::release()
{
    if (encoder != nullptr && mapped_input != nullptr) {
        api.nvEncUnmapInputResource(encoder, mapped_input);
        mapped_input = nullptr;
    }
    if (encoder != nullptr && bitstream != nullptr) {
        api.nvEncDestroyBitstreamBuffer(encoder, bitstream);
        bitstream = nullptr;
    }
    if (encoder != nullptr && registered_input != nullptr) {
        api.nvEncUnregisterResource(encoder, registered_input);
        registered_input = nullptr;
    }
    if (encoder != nullptr) {
        api.nvEncDestroyEncoder(encoder);
        encoder = nullptr;
    }
}

}  // namespace vhsdecode::cuda_fast::detail
