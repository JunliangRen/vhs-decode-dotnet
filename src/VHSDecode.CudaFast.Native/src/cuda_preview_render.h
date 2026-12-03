#pragma once

#include "cuda_preview_output.h"

#include <cuda.h>
#include <cuda_runtime.h>

namespace vhsdecode::cuda_fast::detail {

struct CudaPreviewDeviceField {
    const uint16_t* luma = nullptr;
    const uint16_t* chroma = nullptr;
    const int* dropout_lines = nullptr;
    const int* dropout_starts = nullptr;
    const int* dropout_ends = nullptr;
    const int* dropout_count = nullptr;
    bool first_field = false;
    int phase_id = 1;
};

class CudaPreviewRenderWorkspace {
public:
    CudaPreviewRenderWorkspace() = default;
    ~CudaPreviewRenderWorkspace();
    CudaPreviewRenderWorkspace(const CudaPreviewRenderWorkspace&) = delete;
    CudaPreviewRenderWorkspace& operator=(const CudaPreviewRenderWorkspace&) = delete;

    bool open(const VideoFormat& format, const CudaPreviewOutputSettings& settings, std::string& error);
    void reset_for_window(float temporal_weight);
    bool render_field(
        const VideoFormat& format, const CudaPreviewOutputSettings& settings,
        const CudaPreviewDeviceField& field, const CudaPreviewDeviceField& paired, std::string& error);
    void release();
    CUarray input_array() const { return nv12_array; }
    uint32_t input_pitch() const { return nv12_allocation_width; }

private:
    CUarray nv12_array = nullptr;
    CUarray nv12_luma_plane = nullptr;
    CUarray nv12_chroma_plane = nullptr;
    cudaSurfaceObject_t nv12_luma_surface = 0;
    cudaSurfaceObject_t nv12_chroma_surface = 0;
    uint32_t nv12_allocation_width = 0;
    float2* d_bursts = nullptr;
    float2* d_paired_bursts = nullptr;
    uint8_t* d_dropout_mask = nullptr;
    uint8_t* d_paired_dropout_mask = nullptr;
    uchar2* d_previous_chroma = nullptr;
    bool have_previous_chroma = false;
    float chroma_temporal_weight = 0.0f;
};

}  // namespace vhsdecode::cuda_fast::detail
