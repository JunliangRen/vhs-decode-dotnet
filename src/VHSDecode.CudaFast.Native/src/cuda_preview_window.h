#pragma once

#include "cuda_preview_output.h"

#include <limits>

namespace vhsdecode::cuda_fast::detail {

enum class CudaPreviewFieldAction {
    Skip,
    Render,
    Cancelled,
    PositionOverflow
};

struct CudaPreviewFieldSelection {
    CudaPreviewFieldAction action = CudaPreviewFieldAction::Skip;
    bool first_field = false;
    int phase_id = 1;
    int paired_field = -1;
    bool paired_first_field = false;
    int paired_phase_id = 1;
};

class CudaPreviewWindow {
public:
    CudaPreviewOutputSettings settings;
    uint32_t frames_encoded = 0;
    uint32_t fields_scanned = 0;
    uint64_t encoded_bytes = 0;

    static bool valid(const CudaPreviewOutputSettings& settings)
    {
        return settings.width != 0 && settings.height != 0
            && (settings.width & 1U) == 0 && (settings.height & 3U) == 0
            && settings.frame_rate_numerator != 0 && settings.frame_rate_denominator != 0
            && settings.constant_qp <= 51 && settings.gop_length != 0
            && settings.requested_frames != 0 && settings.bitstream_callback != nullptr;
    }

    bool can_reuse_encoder(const CudaPreviewOutputSettings& next) const
    {
        return settings.device_id == next.device_id
            && settings.width == next.width && settings.height == next.height
            && settings.frame_rate_numerator == next.frame_rate_numerator
            && settings.frame_rate_denominator == next.frame_rate_denominator
            && settings.constant_qp == next.constant_qp
            && settings.gop_length == next.gop_length;
    }

    void reset(const CudaPreviewOutputSettings& next, bool cross_field_dropout)
    {
        settings = next;
        frames_encoded = 0;
        fields_scanned = 0;
        encoded_bytes = 0;
        cross_field_dropout_ = cross_field_dropout;
        have_parity_ = false;
        last_parity_ = false;
    }

    bool complete() const
    {
        return frames_encoded >= settings.requested_frames;
    }

    CudaPreviewFieldSelection scan_field(
        const int* is_first_field,
        const size_t* offsets,
        const int* phase_ids,
        size_t raw_offset,
        int field,
        int field_count)
    {
        ++fields_scanned;
        if (settings.cancel_callback != nullptr
            && settings.cancel_callback(settings.user_data) != 0) {
            return {CudaPreviewFieldAction::Cancelled};
        }
        if (is_first_field[field] < 0) return {};
        if (raw_offset > std::numeric_limits<size_t>::max() - offsets[field]) {
            return {CudaPreviewFieldAction::PositionOverflow};
        }
        if (raw_offset + offsets[field] < settings.target_sample) return {};

        bool first_field = is_first_field[field] == 1;
        if (have_parity_ && first_field == last_parity_) {
            first_field = !last_parity_;
        }
        have_parity_ = true;
        last_parity_ = first_field;
        CudaPreviewFieldSelection selection{
            CudaPreviewFieldAction::Render, first_field,
            phase_ids != nullptr ? phase_ids[field] : 1
        };
        if (cross_field_dropout_) {
            const int step = first_field ? 1 : -1;
            for (int candidate = field + step;
                 candidate >= 0 && candidate < field_count;
                 candidate += step) {
                if (is_first_field[candidate] < 0) continue;
                const bool candidate_first = is_first_field[candidate] == 1;
                if (candidate_first != first_field) {
                    selection.paired_field = candidate;
                    selection.paired_first_field = candidate_first;
                    selection.paired_phase_id = phase_ids != nullptr ? phase_ids[candidate] : 1;
                    break;
                }
            }
        }
        return selection;
    }

private:
    bool cross_field_dropout_ = false;
    bool have_parity_ = false;
    bool last_parity_ = false;
};

}  // namespace vhsdecode::cuda_fast::detail
