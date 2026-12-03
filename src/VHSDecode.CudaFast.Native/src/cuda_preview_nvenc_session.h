#pragma once

#include "cuda_preview_output.h"

#include <ffnvcodec/nvEncodeAPI.h>

namespace vhsdecode::cuda_fast::detail {

// The function table is loaded by the owner. This state owns the session's
// handles and performs synchronous submission without requiring a CUDA context
// or driver import at link time.
struct CudaPreviewNvencSession {
    NV_ENCODE_API_FUNCTION_LIST api{};
    void* encoder = nullptr;
    NV_ENC_REGISTERED_PTR registered_input = nullptr;
    NV_ENC_INPUT_PTR mapped_input = nullptr;
    NV_ENC_OUTPUT_PTR bitstream = nullptr;

    bool encode(
        const CudaPreviewOutputSettings& settings, uint32_t nv12_allocation_width,
        uint32_t frames_encoded, uint64_t& encoded_bytes, std::string& error);
    void release();

    static bool check_status(std::string& error, const char* operation, NVENCSTATUS status);
};

}  // namespace vhsdecode::cuda_fast::detail
