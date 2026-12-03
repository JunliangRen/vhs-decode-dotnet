# Floating-point atomic additions produce a different burst RMS when CUDA
# schedules the contributing threads in a different order.  The burst window
# is short, so one thread can sum it in a fixed order before the parallel
# output conversion without a material throughput cost.
file(READ "${cuvhs_SOURCE_DIR}/src/pipeline/chroma_decode.cu" CUVHS_CHROMA_SOURCE)

set(CUVHS_CHROMA_TRACK_STATE "    int detected_track = 0;")
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_TRACK_STATE}"
    CUVHS_CHROMA_TRACK_STATE_INDEX)
if(CUVHS_CHROMA_TRACK_STATE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected track state")
endif()
string(REPLACE
    "${CUVHS_CHROMA_TRACK_STATE}"
    [=[    int detected_track = 0;
    std::vector<int> pal_field_parity;]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

# The pinned prototype only applies per-line head-track rotation to the
# 525-line formats. PAL VHS uses chroma_rotation=[0,-1] as well: one head keeps
# the phase fixed and the other subtracts 90 degrees per line. Leaving PAL in
# phase_mode=0 produces the characteristic moving rainbow bands after export.
set(CUVHS_PAL_PHASE_KERNEL [=[    } else if (phase_mode == 2) {
        int track = field_track[field];
        int rot = track ? 3 : 0;
        int line_phase = (((out_line + 1) * rot) + line_phase_bias) & 3;
        phase_offset = (double)line_phase * (M_PI * 0.5);
    }]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_PAL_PHASE_KERNEL}"
    CUVHS_PAL_PHASE_KERNEL_INDEX)
if(CUVHS_PAL_PHASE_KERNEL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected line-phase kernel")
endif()
string(REPLACE
    "${CUVHS_PAL_PHASE_KERNEL}"
    [=[    } else if (phase_mode == 2) {
        int track = field_track[field];
        int rot = track ? 3 : 0;
        int line_phase = (((out_line + 1) * rot) + line_phase_bias) & 3;
        phase_offset = (double)line_phase * (M_PI * 0.5);
    } else if (phase_mode == 3) {
        // PAL VHS chroma_rotation=[0,-1]. Track 0 is stationary; track 1
        // rotates -90 degrees (quadrant 3) on every output line.
        int track = field_track[field];
        int rot = track ? 3 : 0;
        int line_phase = (((out_line + 1) * rot) + line_phase_bias) & 3;
        phase_offset = (double)line_phase * (M_PI * 0.5);
    }]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_PAL_PHASE_MODE [=[    if (fmt.profile == VideoProfile::NTSC_525_60_VHS) phase_mode = 1;
    else if (fmt.profile == VideoProfile::MPAL_525_60_VHS) phase_mode = 2;]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_PAL_PHASE_MODE}"
    CUVHS_PAL_PHASE_MODE_INDEX)
if(CUVHS_PAL_PHASE_MODE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected phase-mode selection")
endif()
string(REPLACE
    "${CUVHS_PAL_PHASE_MODE}"
    [=[    if (fmt.profile == VideoProfile::NTSC_525_60_VHS) phase_mode = 1;
    else if (fmt.profile == VideoProfile::MPAL_525_60_VHS) phase_mode = 2;
    else if (fmt.profile == VideoProfile::PAL_625_50_VHS) phase_mode = 3;]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_PAL_STATE_BRANCH [=[    } else if (!uses_ntsc_family_phase) {
        field_phase_ids.clear();
    } else if (state && state->valid) {]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_PAL_STATE_BRANCH}"
    CUVHS_PAL_STATE_BRANCH_INDEX)
if(CUVHS_PAL_STATE_BRANCH_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected PAL state branch")
endif()
string(REPLACE
    "${CUVHS_PAL_STATE_BRANCH}"
    [=[    } else if (!uses_ntsc_family_phase) {
        field_phase_ids.clear();
        pal_field_parity.assign((size_t)num_fields, -1);
        cudaMemcpy(
            pal_field_parity.data(),
            d_is_first_field,
            (size_t)num_fields * sizeof(int),
            cudaMemcpyDeviceToHost);
        detected_track = (state && state->valid) ? state->current_track : 0;
        for (int f = 0; f < num_fields; ++f) {
            const int parity = pal_field_parity[(size_t)f];
            if (parity != 0 && parity != 1) continue;
            const int field_track = parity == 0 ? 1 : 0;
            detected_track = (f & 1) ? (1 - field_track) : field_track;
            break;
        }
    } else if (state && state->valid) {]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_PAL_TRACK_ASSIGN [=[    } else {
        field_phase_ids.clear();
    }

    if (fmt.profile == VideoProfile::NTSC_525_60_VHS) {]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_PAL_TRACK_ASSIGN}"
    CUVHS_PAL_TRACK_ASSIGN_INDEX)
if(CUVHS_PAL_TRACK_ASSIGN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected PAL track assignment")
endif()
string(REPLACE
    "${CUVHS_PAL_TRACK_ASSIGN}"
    [=[    } else {
        field_phase_ids.clear();
        for (int f = 0; f < num_fields; ++f) {
            const int cadence_track = (f & 1) ? (1 - current_track) : current_track;
            const int parity = pal_field_parity[(size_t)f];
            h_track[f] = parity == 0 ? 1 : parity == 1 ? 0 : cadence_track;
        }
        cudaMemcpy(d_field_track, h_track.data(), num_fields * sizeof(int), cudaMemcpyHostToDevice);
        cudaMemset(d_field_phase_offset, 0, num_fields * sizeof(int));
    }

    if (fmt.profile == VideoProfile::NTSC_525_60_VHS) {]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_PAL_STATE_SAVE [=[    if (state && uses_ntsc_family_phase) {
        state->valid = true;
        // current_track is the base track for even-indexed fields in this batch.
        // If batch had odd field count, next batch's field 0 needs the opposite parity.
        state->current_track = (num_fields & 1) ? (1 - current_track) : current_track;
        state->good_metric_threshold = good_metric_threshold;
        // Advance cycle_start by num_fields so next batch continues the sequence
        state->cycle_start = (cycle_start + num_fields) % 8;
    } else if (state) {
        state->valid = false;
    }]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_PAL_STATE_SAVE}"
    CUVHS_PAL_STATE_SAVE_INDEX)
if(CUVHS_PAL_STATE_SAVE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected state-save block")
endif()
string(REPLACE
    "${CUVHS_PAL_STATE_SAVE}"
    [=[    if (state) {
        state->valid = true;
        // current_track is the base track for even-indexed fields in this batch.
        // If batch had odd field count, next batch's field 0 needs the opposite parity.
        state->current_track = (num_fields & 1) ? (1 - current_track) : current_track;
        state->good_metric_threshold = uses_ntsc_family_phase ? good_metric_threshold : 0.0;
        // Only 525-line formats use the 8-field colour-frame cycle.
        state->cycle_start = uses_ntsc_family_phase
            ? (cycle_start + num_fields) % 8
            : 0;
    }]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_BURST_REDUCTION [=[    if (threadIdx.x == 0) burst_sum_sq = 0.0;
    __syncthreads();

    int burst_len = burst_end - burst_start;
    for (int i = threadIdx.x; i < burst_len; i += blockDim.x) {
        double val = line_data[burst_start + i] * fft_scale;
        atomicAdd(&burst_sum_sq, val * val);
    }
    __syncthreads();]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_BURST_REDUCTION}"
    CUVHS_BURST_REDUCTION_INDEX)
if(CUVHS_BURST_REDUCTION_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected atomic burst reduction")
endif()
string(REPLACE
    "${CUVHS_BURST_REDUCTION}"
    [=[    int burst_len = burst_end - burst_start;
    if (threadIdx.x == 0) {
        double ordered_sum_sq = 0.0;
        for (int i = 0; i < burst_len; ++i) {
            double val = line_data[burst_start + i] * fft_scale;
            ordered_sum_sq += val * val;
        }
        burst_sum_sq = ordered_sum_sq;
    }
    __syncthreads();]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")
vhsdecode_cuda_fast_protect_chroma_filter_design(CUVHS_CHROMA_SOURCE)
vhsdecode_cuda_fast_convert_pipeline_to_fp32(CUVHS_CHROMA_SOURCE)
vhsdecode_cuda_fast_finish_chroma_mixed_precision(CUVHS_CHROMA_SOURCE)
set(CUVHS_CHROMA_DECODE_DEFINITION "void chroma_decode(")
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_DECODE_DEFINITION}"
    CUVHS_CHROMA_DECODE_DEFINITION_INDEX)
if(CUVHS_CHROMA_DECODE_DEFINITION_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected decode definition")
endif()
string(REPLACE
    "${CUVHS_CHROMA_DECODE_DEFINITION}"
    "bool chroma_decode("
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

# Match Exact's field-dependent source-line origin.  The pinned cuVHS source
# starts every format at physical line 2; Exact starts NTSC at line 1 and PAL
# at line 3/4 for first/second fields.  Keep the per-line heterodyne indexed
# from output line zero: only the RF source coordinates move here.
set(CUVHS_CHROMA_HOST_LEVEL_ORIGIN [=[        const float* field_linelocs = h_linelocs + (size_t)field * lines_per_frame;
        const int lineoffset = 1;
        std::vector<float> wow((size_t)output_field_lines + 1, 1.0);]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_HOST_LEVEL_ORIGIN}"
    CUVHS_CHROMA_HOST_LEVEL_ORIGIN_INDEX)
if(CUVHS_CHROMA_HOST_LEVEL_ORIGIN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected host level origin")
endif()
string(REPLACE
    "${CUVHS_CHROMA_HOST_LEVEL_ORIGIN}"
    [=[        const float* field_linelocs = h_linelocs + (size_t)field * lines_per_frame;
        const int lineoffset = lines_per_frame == 625
            ? (h_is_first_field != nullptr && h_is_first_field[field] == 0 ? 2 : 1)
            : 1;
        std::vector<float> wow((size_t)output_field_lines + 1, 1.0);]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_CHROMA_HOST_SOURCE_ORIGIN [=[        const float* linelocs = h_linelocs + static_cast<size_t>(field) * fmt.lines_per_frame;
        const int lineoffset = 1;
        const int outline_offset = (lineoffset + 1) * outwidth;]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_HOST_SOURCE_ORIGIN}"
    CUVHS_CHROMA_HOST_SOURCE_ORIGIN_INDEX)
if(CUVHS_CHROMA_HOST_SOURCE_ORIGIN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected host source origin")
endif()
string(REPLACE
    "${CUVHS_CHROMA_HOST_SOURCE_ORIGIN}"
    [=[        const float* linelocs = h_linelocs + static_cast<size_t>(field) * fmt.lines_per_frame;
        const int output_first_line = fmt.lines_per_frame == 625
            ? (h_is_first_field != nullptr && h_is_first_field[field] == 0 ? 4 : 3)
            : 1;
        const int outline_offset = output_first_line * outwidth;]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")

set(CUVHS_CHROMA_PROBE_SOURCE_ORIGIN [=[    const int lineoffset = 1;
    int ll_line = out_line + lineoffset + 1;]=])
string(FIND
    "${CUVHS_CHROMA_SOURCE}"
    "${CUVHS_CHROMA_PROBE_SOURCE_ORIGIN}"
    CUVHS_CHROMA_PROBE_SOURCE_ORIGIN_INDEX)
if(CUVHS_CHROMA_PROBE_SOURCE_ORIGIN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS chroma source no longer has the expected probe source origin")
endif()
string(REPLACE
    "${CUVHS_CHROMA_PROBE_SOURCE_ORIGIN}"
    [=[    const int output_first_line = lines_per_frame == 625
        ? (is_first_field != nullptr && is_first_field[field] == 0 ? 4 : 3)
        : 1;
    int ll_line = out_line + output_first_line;]=]
    CUVHS_CHROMA_SOURCE
    "${CUVHS_CHROMA_SOURCE}")
