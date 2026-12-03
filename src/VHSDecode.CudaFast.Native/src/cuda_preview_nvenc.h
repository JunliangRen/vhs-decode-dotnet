#pragma once

#include "cuda_preview_nvenc_session.h"

#include <cuda.h>

namespace vhsdecode::cuda_fast::detail {

class CudaPreviewNvenc {
public:
    CudaPreviewNvenc() = default;
    ~CudaPreviewNvenc();
    CudaPreviewNvenc(const CudaPreviewNvenc&) = delete;
    CudaPreviewNvenc& operator=(const CudaPreviewNvenc&) = delete;

    bool open(const VideoFormat& format, const CudaPreviewOutputSettings& settings, std::string& error);
    bool register_input(
        const CudaPreviewOutputSettings& settings, CUarray nv12_array,
        uint32_t nv12_allocation_width, std::string& error);
    bool encode(
        const CudaPreviewOutputSettings& settings, uint32_t nv12_allocation_width,
        uint32_t frames_encoded, uint64_t& encoded_bytes, std::string& error);
    void release_resources();
    void unload_api();

private:
#if defined(_WIN32)
    HMODULE nvenc_module = nullptr;
#endif
    CudaPreviewNvencSession session_;
};

}  // namespace vhsdecode::cuda_fast::detail
