#include "cuda_preview_render.h"

#include "cuda_preview_error.h"
#include "pipeline/dropout_detect.h"

#include <limits>

namespace {

constexpr float kMinimumBurstMagnitude = 64.0f;
constexpr float kNtscUScale = -3.8f / 256.0f;
constexpr float kNtscVScale = -2.75f / 256.0f;
constexpr float kPalUScale = -2.445f / 256.0f;
constexpr float kPalVScale = 1.733f / 256.0f;

__device__ __forceinline__ uint8_t clamp_video_luma(float value)
{
    const int rounded = __float2int_rn(value);
    return static_cast<uint8_t>(max(16, min(235, rounded)));
}

__device__ __forceinline__ uint8_t clamp_video_chroma(float value)
{
    const int rounded = __float2int_rn(value);
    return static_cast<uint8_t>(max(16, min(240, rounded)));
}

__device__ __forceinline__ float luma_to_video_range(
    uint16_t sample,
    float output_zero,
    float output_scale,
    float vsync_ire)
{
    const float ire = (static_cast<float>(sample) - output_zero) / output_scale
        + vsync_ire;
    return 16.0f + ire * 2.19f;
}

__global__ void mark_preview_dropouts(
    uint8_t* __restrict__ mask,
    int width,
    int height,
    int source_first_line,
    int active_start,
    int active_end,
    const int* __restrict__ dropout_lines,
    const int* __restrict__ dropout_starts,
    const int* __restrict__ dropout_ends,
    const int* __restrict__ dropout_count)
{
    const int dropout = blockIdx.y;
    const int count = min(*dropout_count, MAX_DROPOUTS_PER_FIELD);
    if (dropout >= count) return;

    const int source_line = dropout_lines[dropout];
    const int field_y = source_line - source_first_line;
    if (field_y < 0 || field_y >= height / 2) return;

    const int active_width = active_end - active_start;
    for (int x = blockIdx.x * blockDim.x + threadIdx.x;
         x < width;
         x += blockDim.x * gridDim.x) {
        const int source_x = active_start
            + static_cast<int>((static_cast<long long>(x) * active_width) / width);
        if (source_x >= dropout_starts[dropout]
            && source_x < dropout_ends[dropout]) {
            const int output_y0 = field_y * 2;
            mask[static_cast<size_t>(output_y0) * width + x] = 1;
            if (output_y0 + 1 < height) {
                mask[static_cast<size_t>(output_y0 + 1) * width + x] = 1;
            }
        }
    }
}

__global__ void render_preview_luma(
    const uint16_t* __restrict__ source,
    const uint16_t* __restrict__ paired_source,
    cudaSurfaceObject_t destination,
    const uint8_t* __restrict__ dropout_mask,
    const uint8_t* __restrict__ paired_dropout_mask,
    int width,
    int height,
    int source_line_length,
    int source_line_count,
    int source_first_line,
    int active_start,
    int active_end,
    int is_first_field,
    float output_zero,
    float output_scale,
    float vsync_ire)
{
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = blockIdx.y * blockDim.y + threadIdx.y;
    if (x >= width || y >= height) return;

    const int active_width = active_end - active_start;
    const int source_x = active_start
        + static_cast<int>((static_cast<long long>(x) * active_width) / width);
    int field_y = y / 2;
    const size_t output_index = static_cast<size_t>(y) * width + x;
    const bool dropout = dropout_mask[output_index] != 0;
    if (dropout && paired_source != nullptr
        && (paired_dropout_mask == nullptr || paired_dropout_mask[output_index] == 0)) {
        const int paired_source_y = min(
            source_line_count - 1,
            source_first_line + field_y);
        const uint16_t paired_sample = paired_source[
            static_cast<size_t>(paired_source_y) * source_line_length + source_x];
        surf2Dwrite(
            clamp_video_luma(luma_to_video_range(
                paired_sample,
                output_zero,
                output_scale,
                vsync_ire)),
            destination,
            x * sizeof(uint8_t),
            y);
        return;
    }
    const bool direct_line = (y & 1) == (is_first_field != 0 ? 0 : 1);
    int field_y0 = field_y;
    int field_y1 = field_y;
    if (!direct_line) {
        if (is_first_field != 0) {
            field_y1 = min(height / 2 - 1, field_y + 1);
        } else {
            field_y0 = max(0, field_y - 1);
        }
    }

    if (dropout) {
        const int previous = field_y0 - 1;
        const int next = field_y1 + 1;
        if (previous >= 0) {
            field_y0 = previous;
            field_y1 = previous;
        } else if (next < height / 2) {
            field_y0 = next;
            field_y1 = next;
        }
    }

    const int source_y0 = min(source_line_count - 1, source_first_line + field_y0);
    const int source_y1 = min(source_line_count - 1, source_first_line + field_y1);
    const uint16_t sample0 = source[static_cast<size_t>(source_y0) * source_line_length + source_x];
    const uint16_t sample1 = source[static_cast<size_t>(source_y1) * source_line_length + source_x];
    const float value = 0.5f
        * (luma_to_video_range(sample0, output_zero, output_scale, vsync_ire)
            + luma_to_video_range(sample1, output_zero, output_scale, vsync_ire));
    surf2Dwrite(clamp_video_luma(value), destination, x * sizeof(uint8_t), y);
}

__global__ void detect_preview_bursts(
    const uint16_t* __restrict__ chroma,
    float2* __restrict__ bursts,
    int line_length,
    int line_count,
    int burst_start,
    int burst_end)
{
    const int line = blockIdx.x * blockDim.x + threadIdx.x;
    if (line >= line_count) return;

    float real = 0.0f;
    float imaginary = 0.0f;
    const int count = max(1, burst_end - burst_start);
    const size_t line_offset = static_cast<size_t>(line) * line_length;
    for (int x = burst_start; x < burst_end; ++x) {
        const float value = static_cast<float>(chroma[line_offset + x]) - 32767.0f;
        switch (x & 3) {
            case 0: real += value; break;
            case 1: imaginary -= value; break;
            case 2: real -= value; break;
            default: imaginary += value; break;
        }
    }
    bursts[line] = make_float2(real / count, imaginary / count);
}

__device__ bool decode_preview_chroma_line(
    const uint16_t* source,
    const float2* bursts,
    int source_line,
    int source_line_count,
    int source_line_length,
    int start,
    int end,
    bool pal,
    bool first_field,
    int field_phase_id,
    float* output_u,
    float* output_v)
{
    if (source_line < 0 || source_line >= source_line_count || end <= start) {
        return false;
    }
    const float2 burst = bursts[source_line];
    const float magnitude = sqrtf(burst.x * burst.x + burst.y * burst.y);
    if (!(magnitude >= kMinimumBurstMagnitude)) return false;

    float real = 0.0f;
    float imaginary = 0.0f;
    const size_t line_offset = static_cast<size_t>(source_line) * source_line_length;
    for (int x = start; x < end; ++x) {
        const float value = static_cast<float>(source[line_offset + x]) - 32767.0f;
        switch (x & 3) {
            case 0: real += value; break;
            case 1: imaginary -= value; break;
            case 2: real -= value; break;
            default: imaginary += value; break;
        }
    }
    const float scale = 1.0f / static_cast<float>(end - start);
    real *= scale;
    imaginary *= scale;
    const float burst_real = burst.x / magnitude;
    const float burst_imaginary = burst.y / magnitude;
    const float rotated_real = real * burst_real + imaginary * burst_imaginary;
    const float rotated_imaginary = imaginary * burst_real - real * burst_imaginary;

    if (!pal) {
        *output_u = 128.0f + rotated_real * kNtscUScale;
        *output_v = 128.0f + rotated_imaginary * kNtscVScale;
        return true;
    }

    int v_switch = 0;
    if (source_line >= 2 && source_line + 2 < source_line_count) {
        const float2 delayed = bursts[source_line - 2];
        const float2 advanced = bursts[source_line + 2];
        const float2 previous = bursts[source_line - 1];
        const float2 next = bursts[source_line + 1];
        const float current_real = (burst.x - 0.5f * (delayed.x + advanced.x)) * 0.5f;
        const float current_imaginary = (burst.y - 0.5f * (delayed.y + advanced.y)) * 0.5f;
        const float opposite_real = (next.x - previous.x) * 0.5f;
        const float opposite_imaginary = (next.y - previous.y) * 0.5f;
        const float current_magnitude = current_real * current_real
            + current_imaginary * current_imaginary;
        const float difference_real = current_real - opposite_real;
        const float difference_imaginary = current_imaginary - opposite_imaginary;
        const float difference_magnitude = difference_real * difference_real
            + difference_imaginary * difference_imaginary;
        if (current_magnitude > 0.0f) {
            v_switch = difference_magnitude < current_magnitude * 2.0f ? 1 : -1;
        }
    }
    if (v_switch == 0) {
        v_switch = first_field == ((source_line & 1) == 0) ? 1 : -1;
        const int phase = max(1, min(8, field_phase_id));
        if (phase == 3 || phase == 4 || phase == 7 || phase == 8) {
            v_switch = -v_switch;
        }
    }
    *output_u = 128.0f
        + (rotated_real + static_cast<float>(v_switch) * rotated_imaginary) * kPalUScale;
    *output_v = 128.0f
        + (rotated_real - static_cast<float>(v_switch) * rotated_imaginary) * kPalVScale;
    return true;
}

__global__ void render_preview_chroma(
    const uint16_t* __restrict__ source,
    const float2* __restrict__ bursts,
    const uint16_t* __restrict__ paired_source,
    const float2* __restrict__ paired_bursts,
    cudaSurfaceObject_t destination_uv,
    const uint8_t* __restrict__ dropout_mask,
    const uint8_t* __restrict__ paired_dropout_mask,
    uchar2* __restrict__ previous_chroma,
    int width,
    int height,
    int source_line_length,
    int source_line_count,
    int source_first_line,
    int active_start,
    int active_end,
    int is_first_field,
    int field_phase_id,
    int paired_is_first_field,
    int paired_field_phase_id,
    int pal,
    int have_previous_chroma,
    float temporal_weight)
{
    const int chroma_x = blockIdx.x * blockDim.x + threadIdx.x;
    const int chroma_y = blockIdx.y * blockDim.y + threadIdx.y;
    const int chroma_width = width / 2;
    const int chroma_height = height / 2;
    if (chroma_x >= chroma_width || chroma_y >= chroma_height) return;

    const int field_chroma_y = chroma_y / 2;
    const int luma_x = min(width - 1, chroma_x * 2);
    const int luma_y = min(height - 1, chroma_y * 2);
    const bool dropout = dropout_mask[static_cast<size_t>(luma_y) * width + luma_x] != 0
        || dropout_mask[static_cast<size_t>(luma_y) * width + min(width - 1, luma_x + 1)] != 0
        || dropout_mask[static_cast<size_t>(min(height - 1, luma_y + 1)) * width + luma_x] != 0;
    const bool paired_dropout = paired_dropout_mask != nullptr
        && (paired_dropout_mask[static_cast<size_t>(luma_y) * width + luma_x] != 0
            || paired_dropout_mask[static_cast<size_t>(luma_y) * width
                + min(width - 1, luma_x + 1)] != 0
            || paired_dropout_mask[static_cast<size_t>(min(height - 1, luma_y + 1))
                * width + luma_x] != 0);
    const bool use_paired = dropout && paired_source != nullptr
        && paired_bursts != nullptr && !paired_dropout;
    const uint16_t* selected_source = use_paired ? paired_source : source;
    const float2* selected_bursts = use_paired ? paired_bursts : bursts;
    const int selected_first_field = use_paired
        ? paired_is_first_field
        : is_first_field;
    const int selected_phase_id = use_paired
        ? paired_field_phase_id
        : field_phase_id;
    int source_line0 = source_first_line + field_chroma_y * 2;
    int source_line1 = min(source_line_count - 1, source_line0 + 1);
    if (dropout && !use_paired) {
        if (source_line0 >= source_first_line + 2) {
            source_line0 -= 2;
            source_line1 -= 2;
        } else if (source_line1 + 2 < source_line_count) {
            source_line0 += 2;
            source_line1 += 2;
        }
    }

    const int active_width = active_end - active_start;
    const int center = active_start + static_cast<int>(
        (static_cast<long long>(chroma_x * 2 + 1) * active_width)
        / (static_cast<long long>(chroma_width) * 2));
    const int start = max(active_start, center - 4);
    const int end = min(active_end, center + 6);
    float u0 = 128.0f;
    float v0 = 128.0f;
    float u1 = 128.0f;
    float v1 = 128.0f;
    const bool valid0 = decode_preview_chroma_line(
        selected_source,
        selected_bursts,
        source_line0,
        source_line_count,
        source_line_length,
        start,
        end,
        pal != 0,
        selected_first_field != 0,
        selected_phase_id,
        &u0,
        &v0);
    const bool valid1 = decode_preview_chroma_line(
        selected_source,
        selected_bursts,
        source_line1,
        source_line_count,
        source_line_length,
        start,
        end,
        pal != 0,
        selected_first_field != 0,
        selected_phase_id,
        &u1,
        &v1);
    float u = 128.0f;
    float v = 128.0f;
    if (valid0 && valid1) {
        u = 0.5f * (u0 + u1);
        v = 0.5f * (v0 + v1);
    } else if (valid0) {
        u = u0;
        v = v0;
    } else if (valid1) {
        u = u1;
        v = v1;
    }

    const uchar2 current = make_uchar2(clamp_video_chroma(u), clamp_video_chroma(v));
    uchar2 output = current;
    const size_t chroma_index = static_cast<size_t>(chroma_y) * chroma_width + chroma_x;
    if (previous_chroma != nullptr) {
        if (have_previous_chroma != 0 && temporal_weight > 0.0f) {
            const uchar2 previous = previous_chroma[chroma_index];
            output = make_uchar2(
                clamp_video_chroma(
                    static_cast<float>(current.x) * (1.0f - temporal_weight)
                        + static_cast<float>(previous.x) * temporal_weight),
                clamp_video_chroma(
                    static_cast<float>(current.y) * (1.0f - temporal_weight)
                        + static_cast<float>(previous.y) * temporal_weight));
        }
        previous_chroma[chroma_index] = current;
    }
    surf2Dwrite(output, destination_uv, chroma_x * sizeof(uchar2), chroma_y);
}

}  // namespace

namespace vhsdecode::cuda_fast::detail {

CudaPreviewRenderWorkspace::~CudaPreviewRenderWorkspace()
{
    release();
}

bool CudaPreviewRenderWorkspace::open(
    const VideoFormat& format, const CudaPreviewOutputSettings& settings, std::string& error)
{
    CUDA_ARRAY3D_DESCRIPTOR nv12_descriptor{};
    nv12_descriptor.Width = settings.width;
    nv12_descriptor.Height = settings.height;
    nv12_descriptor.Format = CU_AD_FORMAT_NV12;
    nv12_descriptor.NumChannels = 3;
    nv12_descriptor.Flags = CUDA_ARRAY3D_SURFACE_LDST
        | CUDA_ARRAY3D_VIDEO_ENCODE_DECODE;
    CUDA_ARRAY3D_DESCRIPTOR nv12_luma_descriptor{};
    if (cuArray3DCreate(&nv12_array, &nv12_descriptor) != CUDA_SUCCESS
        || cuArrayGetPlane(&nv12_luma_plane, nv12_array, 0) != CUDA_SUCCESS
        || cuArrayGetPlane(&nv12_chroma_plane, nv12_array, 1) != CUDA_SUCCESS
        || cuArray3DGetDescriptor(
            &nv12_luma_descriptor,
            nv12_luma_plane) != CUDA_SUCCESS) {
        return preview_fail(error, "CUDA preview could not allocate its block-linear NV12 array.");
    }
    // CU_AD_FORMAT_NV12 is a special multi-planar array: NumChannels=3 on
    // the parent describes its Y/U/V content, not three packed bytes per
    // luma pixel. NVENC therefore needs the byte width of the luma plane,
    // as also used by FFmpeg's CUDA-array registration path. Derive that
    // width from the actual plane descriptor instead of multiplying the
    // parent descriptor by three.
    if (nv12_luma_descriptor.Format != CU_AD_FORMAT_UNSIGNED_INT8
        || nv12_luma_descriptor.NumChannels != 1
        || nv12_luma_descriptor.Width < settings.width
        || nv12_luma_descriptor.Width > std::numeric_limits<uint32_t>::max()) {
        return preview_fail(error, "CUDA preview returned an invalid NV12 luma-plane descriptor.");
    }
    nv12_allocation_width = static_cast<uint32_t>(nv12_luma_descriptor.Width);

    cudaResourceDesc luma_resource{};
    luma_resource.resType = cudaResourceTypeArray;
    luma_resource.res.array.array = reinterpret_cast<cudaArray_t>(nv12_luma_plane);
    cudaResourceDesc chroma_resource{};
    chroma_resource.resType = cudaResourceTypeArray;
    chroma_resource.res.array.array = reinterpret_cast<cudaArray_t>(nv12_chroma_plane);
    if (cudaCreateSurfaceObject(&nv12_luma_surface, &luma_resource) != cudaSuccess
        || cudaCreateSurfaceObject(&nv12_chroma_surface, &chroma_resource) != cudaSuccess) {
        return preview_fail(error, "CUDA preview could not create its block-linear NV12 surfaces.");
    }
    if (cudaMalloc(
            &d_bursts,
            static_cast<size_t>(format.output_field_lines) * sizeof(float2)) != cudaSuccess
        || cudaMalloc(
            &d_paired_bursts,
            static_cast<size_t>(format.output_field_lines) * sizeof(float2)) != cudaSuccess
        || cudaMalloc(
            &d_dropout_mask,
            static_cast<size_t>(settings.width) * settings.height) != cudaSuccess
        || cudaMalloc(
            &d_paired_dropout_mask,
            static_cast<size_t>(settings.width) * settings.height) != cudaSuccess
        || cudaMalloc(
            &d_previous_chroma,
            static_cast<size_t>(settings.width / 2)
                * (settings.height / 2) * sizeof(uchar2)) != cudaSuccess) {
        return preview_fail(error, "CUDA preview could not allocate persistent renderer buffers.");
    }
    return true;
}

void CudaPreviewRenderWorkspace::reset_for_window(float temporal_weight)
{
    chroma_temporal_weight = temporal_weight;
    have_previous_chroma = false;
}

bool CudaPreviewRenderWorkspace::render_field(
    const VideoFormat& format, const CudaPreviewOutputSettings& settings,
    const CudaPreviewDeviceField& field, const CudaPreviewDeviceField& paired, std::string& error)
{
    if (cudaMemset(
            d_dropout_mask,
            0,
            static_cast<size_t>(settings.width) * settings.height) != cudaSuccess) {
        return preview_fail(error, "CUDA preview could not clear its dropout mask.");
    }
    const int source_first_line = format.system == VideoSystem::PAL ? 22 : 20;
    const int active_start = format.system == VideoSystem::PAL ? 185 : 134;
    const int active_end = format.system == VideoSystem::PAL ? 1107 : 894;
    if (field.dropout_count != nullptr) {
        const dim3 dropout_grid((settings.width + 255) / 256, MAX_DROPOUTS_PER_FIELD);
        mark_preview_dropouts<<<dropout_grid, 256>>>(
            d_dropout_mask,
            static_cast<int>(settings.width),
            static_cast<int>(settings.height),
            source_first_line,
            active_start,
            active_end,
            field.dropout_lines,
            field.dropout_starts,
            field.dropout_ends,
            field.dropout_count);
    }
    const bool use_paired = paired.luma != nullptr && paired.chroma != nullptr;
    if (use_paired) {
        if (cudaMemset(
                d_paired_dropout_mask,
                0,
                static_cast<size_t>(settings.width) * settings.height) != cudaSuccess) {
            return preview_fail(error, "CUDA preview could not clear its paired dropout mask.");
        }
        if (paired.dropout_count != nullptr) {
            const dim3 paired_dropout_grid(
                (settings.width + 255) / 256,
                MAX_DROPOUTS_PER_FIELD);
            mark_preview_dropouts<<<paired_dropout_grid, 256>>>(
                d_paired_dropout_mask,
                static_cast<int>(settings.width),
                static_cast<int>(settings.height),
                source_first_line,
                active_start,
                active_end,
                paired.dropout_lines,
                paired.dropout_starts,
                paired.dropout_ends,
                paired.dropout_count);
        }
    }

    const dim3 luma_block(32, 8);
    const dim3 luma_grid(
        (settings.width + luma_block.x - 1) / luma_block.x,
        (settings.height + luma_block.y - 1) / luma_block.y);
    render_preview_luma<<<luma_grid, luma_block>>>(
        field.luma,
        use_paired ? paired.luma : nullptr,
        nv12_luma_surface,
        d_dropout_mask,
        use_paired ? d_paired_dropout_mask : nullptr,
        static_cast<int>(settings.width),
        static_cast<int>(settings.height),
        format.output_line_len,
        format.output_field_lines,
        source_first_line,
        active_start,
        active_end,
        field.first_field ? 1 : 0,
        static_cast<float>(format.output_zero),
        static_cast<float>(format.output_scale),
        static_cast<float>(format.vsync_ire));

    constexpr int burst_threads = 128;
    const int burst_blocks = (format.output_field_lines + burst_threads - 1) / burst_threads;
    const int burst_start = static_cast<int>(
        format.burst_start_us * 1e-6 * format.output_rate + 0.5);
    const int burst_end = static_cast<int>(
        format.burst_end_us * 1e-6 * format.output_rate + 0.5);
    detect_preview_bursts<<<burst_blocks, burst_threads>>>(
        field.chroma,
        d_bursts,
        format.output_line_len,
        format.output_field_lines,
        burst_start,
        burst_end);
    if (use_paired) {
        detect_preview_bursts<<<burst_blocks, burst_threads>>>(
            paired.chroma,
            d_paired_bursts,
            format.output_line_len,
            format.output_field_lines,
            burst_start,
            burst_end);
    }

    const dim3 chroma_block(32, 8);
    const dim3 chroma_grid(
        (settings.width / 2 + chroma_block.x - 1) / chroma_block.x,
        (settings.height / 2 + chroma_block.y - 1) / chroma_block.y);
    render_preview_chroma<<<chroma_grid, chroma_block>>>(
        field.chroma,
        d_bursts,
        use_paired ? paired.chroma : nullptr,
        use_paired ? d_paired_bursts : nullptr,
        nv12_chroma_surface,
        d_dropout_mask,
        use_paired ? d_paired_dropout_mask : nullptr,
        chroma_temporal_weight > 0.0f ? d_previous_chroma : nullptr,
        static_cast<int>(settings.width),
        static_cast<int>(settings.height),
        format.output_line_len,
        format.output_field_lines,
        source_first_line,
        active_start,
        active_end,
        field.first_field ? 1 : 0,
        field.phase_id,
        paired.first_field ? 1 : 0,
        paired.phase_id,
        format.system == VideoSystem::PAL ? 1 : 0,
        have_previous_chroma ? 1 : 0,
        chroma_temporal_weight);

    if (chroma_temporal_weight > 0.0f) {
        have_previous_chroma = true;
    }

    const cudaError_t launch_status = cudaGetLastError();
    if (launch_status != cudaSuccess) {
        return preview_fail(error, std::string("CUDA preview renderer launch failed: ")
            + cudaGetErrorString(launch_status));
    }
    const cudaError_t synchronize_status = cudaStreamSynchronize(nullptr);
    if (synchronize_status != cudaSuccess) {
        return preview_fail(error, std::string("CUDA preview renderer synchronization failed: ")
            + cudaGetErrorString(synchronize_status));
    }
    return true;
}

void CudaPreviewRenderWorkspace::release()
{
    if (d_dropout_mask != nullptr) {
        cudaFree(d_dropout_mask);
        d_dropout_mask = nullptr;
    }
    if (d_paired_dropout_mask != nullptr) {
        cudaFree(d_paired_dropout_mask);
        d_paired_dropout_mask = nullptr;
    }
    if (d_previous_chroma != nullptr) {
        cudaFree(d_previous_chroma);
        d_previous_chroma = nullptr;
    }
    if (d_bursts != nullptr) {
        cudaFree(d_bursts);
        d_bursts = nullptr;
    }
    if (d_paired_bursts != nullptr) {
        cudaFree(d_paired_bursts);
        d_paired_bursts = nullptr;
    }
    if (nv12_chroma_surface != 0) {
        cudaDestroySurfaceObject(nv12_chroma_surface);
        nv12_chroma_surface = 0;
    }
    if (nv12_luma_surface != 0) {
        cudaDestroySurfaceObject(nv12_luma_surface);
        nv12_luma_surface = 0;
    }
    if (nv12_array != nullptr) {
        cuArrayDestroy(nv12_array);
        nv12_array = nullptr;
        nv12_luma_plane = nullptr;
        nv12_chroma_plane = nullptr;
    }
    nv12_allocation_width = 0;
}

}  // namespace vhsdecode::cuda_fast::detail
