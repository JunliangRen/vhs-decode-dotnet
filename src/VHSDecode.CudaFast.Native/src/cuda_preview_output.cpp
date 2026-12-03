#include "cuda_preview_output.h"

#include "cuda_preview_error.h"
#include "cuda_preview_nvenc.h"
#include "cuda_preview_render.h"
#include "cuda_preview_window.h"
#include "pipeline/dropout_detect.h"

#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <sstream>

namespace {

using vhsdecode::cuda_fast::detail::CudaPreviewDeviceField;
using vhsdecode::cuda_fast::detail::CudaPreviewFieldAction;
using vhsdecode::cuda_fast::detail::CudaPreviewNvenc;
using vhsdecode::cuda_fast::detail::CudaPreviewRenderWorkspace;
using vhsdecode::cuda_fast::detail::CudaPreviewWindow;
using vhsdecode::cuda_fast::detail::preview_fail;

bool preview_env_enabled(const char* name)
{
    const char* value = std::getenv(name);
    return value != nullptr && value[0] != '\0' && value[0] != '0';
}

float preview_env_weight(const char* name, float default_value)
{
    const char* value = std::getenv(name);
    if (value == nullptr || value[0] == '\0') return default_value;
    char* end = nullptr;
    const float parsed = std::strtof(value, &end);
    if (end == value || !std::isfinite(parsed)) return 0.0f;
    return std::clamp(parsed, 0.0f, 0.5f);
}

}  // namespace

struct CudaPreviewOutput::Impl {
    VideoFormat format = VideoFormat(VideoProfile::NTSC_525_60_VHS, 20.0);
    CudaPreviewWindow window;
    CudaPreviewRenderWorkspace render;
    CudaPreviewNvenc encoder;  // Destroy before the registered CUDA array.
    std::string error;
    bool opened = false;

    void begin_window(const CudaPreviewOutputSettings& settings)
    {
        error.clear();
        window.reset(settings, !preview_env_enabled("CUVHS_DISABLE_PREVIEW_CROSS_FIELD_DROPOUT"));
        render.reset_for_window(preview_env_weight("CUVHS_PREVIEW_CHROMA_TEMPORAL_WEIGHT", 0.25f));
    }

    void release()
    {
        encoder.release_resources();
        render.release();
        encoder.unload_api();
        opened = false;
    }
};

CudaPreviewOutput::CudaPreviewOutput()
    : impl_(std::make_unique<Impl>())
{
}

CudaPreviewOutput::~CudaPreviewOutput()
{
    close();
}

bool CudaPreviewOutput::open(
    const VideoFormat& format,
    const CudaPreviewOutputSettings& settings)
{
    if (!CudaPreviewWindow::valid(settings)) {
        return preview_fail(impl_->error, "CUDA preview output configuration was invalid.");
    }
    if (impl_->opened) {
        if (!impl_->window.can_reuse_encoder(settings)
            || impl_->format.profile != format.profile
            || std::abs(impl_->format.sample_rate - format.sample_rate) > 0.5) {
            return preview_fail(impl_->error,
                "CUDA preview cannot change its persistent NVENC format within a session.");
        }
        impl_->begin_window(settings);
        return true;
    }

    close();
    impl_ = std::make_unique<Impl>();
    impl_->format = format;
    impl_->begin_window(settings);
    if (!impl_->encoder.open(format, settings, impl_->error)
        || !impl_->render.open(format, settings, impl_->error)
        || !impl_->encoder.register_input(
            settings, impl_->render.input_array(), impl_->render.input_pitch(), impl_->error)) {
        impl_->release();
        return false;
    }
    impl_->opened = true;
    return true;
}

bool CudaPreviewOutput::write_device_fields(
    const uint16_t* d_luma,
    const uint16_t* d_chroma,
    const int* d_dropout_lines,
    const int* d_dropout_starts,
    const int* d_dropout_ends,
    const int* d_dropout_counts,
    const int* host_is_first_field,
    const size_t* host_field_offsets,
    const int* host_field_phase_ids,
    size_t raw_offset,
    int field_count)
{
    if (!impl_->opened || d_luma == nullptr || d_chroma == nullptr
        || host_is_first_field == nullptr || host_field_offsets == nullptr
        || field_count < 0) {
        return preview_fail(impl_->error, "CUDA preview received an invalid device field batch.");
    }
    auto& window = impl_->window;
    const size_t field_samples = static_cast<size_t>(impl_->format.output_line_len)
        * impl_->format.output_field_lines;
    const auto device_field = [&](int field, bool first_field, int phase_id) {
        const size_t dropout_base = static_cast<size_t>(field) * MAX_DROPOUTS_PER_FIELD;
        const size_t sample_base = static_cast<size_t>(field) * field_samples;
        return CudaPreviewDeviceField{
            d_luma + sample_base,
            d_chroma + sample_base,
            d_dropout_lines != nullptr ? d_dropout_lines + dropout_base : nullptr,
            d_dropout_starts != nullptr ? d_dropout_starts + dropout_base : nullptr,
            d_dropout_ends != nullptr ? d_dropout_ends + dropout_base : nullptr,
            d_dropout_counts != nullptr ? d_dropout_counts + field : nullptr,
            first_field,
            phase_id
        };
    };
    for (int field = 0; field < field_count && !window.complete(); ++field) {
        const auto selected = window.scan_field(
            host_is_first_field, host_field_offsets, host_field_phase_ids, raw_offset, field, field_count);
        switch (selected.action) {
        case CudaPreviewFieldAction::Skip:
            continue;
        case CudaPreviewFieldAction::Cancelled:
            return preview_fail(impl_->error, "CUDA preview encoding was cancelled.");
        case CudaPreviewFieldAction::PositionOverflow:
            return preview_fail(impl_->error, "CUDA preview field position overflowed.");
        case CudaPreviewFieldAction::Render:
            break;
        }

        const auto current = device_field(field, selected.first_field, selected.phase_id);
        const auto paired = selected.paired_field >= 0
            ? device_field(selected.paired_field, selected.paired_first_field, selected.paired_phase_id)
            : CudaPreviewDeviceField{};
        if (!impl_->render.render_field(impl_->format, window.settings, current, paired, impl_->error)
            || !impl_->encoder.encode(
                window.settings, impl_->render.input_pitch(), window.frames_encoded,
                window.encoded_bytes, impl_->error)) {
            return false;
        }
        ++window.frames_encoded;
    }
    return true;
}

bool CudaPreviewOutput::finalize()
{
    if (!impl_->opened) return impl_->error.empty();
    const auto& window = impl_->window;
    if (window.frames_encoded != window.settings.requested_frames) {
        std::ostringstream message;
        message << "CUDA preview encoded " << window.frames_encoded
            << " frames; expected " << window.settings.requested_frames << '.';
        return preview_fail(impl_->error, message.str());
    }
    // P1 ULL + no B-frames emits each picture synchronously. Do not send EOS:
    // the same encoder starts the next seek window with a forced IDR and SPS/PPS.
    return impl_->error.empty();
}

void CudaPreviewOutput::close()
{
    if (impl_ != nullptr) impl_->release();
}

bool CudaPreviewOutput::complete() const
{
    return impl_->window.complete();
}

uint32_t CudaPreviewOutput::frames_encoded() const
{
    return impl_->window.frames_encoded;
}

uint32_t CudaPreviewOutput::fields_scanned() const
{
    return impl_->window.fields_scanned;
}

uint64_t CudaPreviewOutput::encoded_bytes() const
{
    return impl_->window.encoded_bytes;
}

const std::string& CudaPreviewOutput::error() const
{
    return impl_->error;
}
