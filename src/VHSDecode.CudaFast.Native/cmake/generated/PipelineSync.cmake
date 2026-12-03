# Exact records dropout metadata but leaves TBC samples untouched; correction
# is a separate export-time operation. The maintained overlay follows Exact's
# sample-wise hysteresis and field geometry while retaining the FP32 data plane.
configure_file(
    "${CUVHS_OVERLAY_DIR}/pipeline/dropout_detect.cu"
    "${CUVHS_GENERATED_DIR}/dropout_detect.cu"
    COPYONLY)

# The upstream fidelity pipeline retains an optional host-side K4 source
# reconstruction pass.  cuda-fast is deliberately the CUDA-full route, so
# compile that fallback out instead of relying on mutable process environment.
# Also keep short decodes from reserving a batch much larger than their input,
# and propagate metadata finalization failures through Pipeline::run().
file(READ "${cuvhs_SOURCE_DIR}/src/pipeline/pipeline.cu" CUVHS_PIPELINE_SOURCE)

set(CUVHS_PIPELINE_CONSTRUCTOR [=[Pipeline::Pipeline(const GPUDevice& gpu_, const VideoFormat& fmt_,
                   RawReader& reader_, TBCWriter& writer_)
    : gpu(gpu_), fmt(fmt_), reader(reader_), writer(writer_) {}]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_CONSTRUCTOR}"
    CUVHS_PIPELINE_CONSTRUCTOR_INDEX)
if(CUVHS_PIPELINE_CONSTRUCTOR_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected constructor implementation")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_CONSTRUCTOR}"
    [=[Pipeline::Pipeline(const GPUDevice& gpu_, const VideoFormat& fmt_,
                   RawReader& reader_, TBCWriter& writer_,
                   unsigned int maximum_output_fields_)
    : gpu(gpu_), fmt(fmt_), reader(reader_), writer(writer_),
      maximum_output_fields(maximum_output_fields_) {}]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

# Upstream keeps final writer parity in a function-static variable. That leaks
# cadence across two decodes in the same process and flips every isFirstField
# value on alternating runs. Use pipeline-owned state so chunks remain
# continuous while each public ABI invocation starts from a clean cadence.
set(CUVHS_STATIC_WRITER_PARITY [=[    static bool last_parity = false;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_STATIC_WRITER_PARITY}"
    CUVHS_STATIC_WRITER_PARITY_INDEX)
if(CUVHS_STATIC_WRITER_PARITY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected writer parity state")
endif()
string(REPLACE
    "${CUVHS_STATIC_WRITER_PARITY}"
    ""
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
string(REPLACE
    "last_parity"
    "output_last_parity"
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

# A precise start_fileloc can land just before a second field.  Keep the
# VSYNC-derived parity instead of relabelling that field as first, and omit the
# incomplete leading field so every emitted TBC starts on a complete frame.
set(CUVHS_WRITER_LOOP_START [=[    for (int i = 0; i < fields_loaded; i++) {
        // Set fileLoc for JSON output (for debugging field position alignment)]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_WRITER_LOOP_START}"
    CUVHS_WRITER_LOOP_START_INDEX)
if(CUVHS_WRITER_LOOP_START_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected writer loop")
endif()
string(REPLACE
    "${CUVHS_WRITER_LOOP_START}"
    [=[    for (int i = 0; i < fields_loaded; i++) {
        if (h_is_first[i] < 0
            || (!output_have_parity && h_is_first[i] == 0)) {
            continue;
        }
        if (maximum_output_fields > 0
            && writer.fields_written() >= maximum_output_fields) {
            break;
        }
        output_have_parity = true;

        // Set fileLoc for JSON output (for debugging field position alignment)]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

# Preserve whether K2b obtained its anchor from a complete VBlank pulse train
# or merely projected it from the preceding field.  A complete observed
# VBlank is stronger evidence than nominal cross-chunk cadence: damaged VHS
# can legitimately jump by roughly half a field at an edit/servo break.
set(CUVHS_K2B_ANCHOR_STRUCT [=[struct HostK2bAnchor {
    bool valid = false;
    double line0loc = 0.0;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K2B_ANCHOR_STRUCT}"
    CUVHS_K2B_ANCHOR_STRUCT_INDEX)
if(CUVHS_K2B_ANCHOR_STRUCT_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected K2b anchor structure")
endif()
string(REPLACE
    "${CUVHS_K2B_ANCHOR_STRUCT}"
    [=[struct HostK2bAnchor {
    bool valid = false;
    bool observed_vblank = false;
    double line0loc = 0.0;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_K2B_ANCHOR_RESULT [=[    out.valid = true;
    out.line0loc = first_hsync_loc - meanlinelen * hsync_start_line;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K2B_ANCHOR_RESULT}"
    CUVHS_K2B_ANCHOR_RESULT_INDEX)
if(CUVHS_K2B_ANCHOR_RESULT_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected K2b anchor result")
endif()
string(REPLACE
    "${CUVHS_K2B_ANCHOR_RESULT}"
    [=[    out.valid = true;
    out.observed_vblank = !used_estimated;
    out.line0loc = first_hsync_loc - meanlinelen * hsync_start_line;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_FIELD_DISCOVERY_EMPTY_MARKER [=[    if (chunk_field_offsets.empty()) {]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_FIELD_DISCOVERY_EMPTY_MARKER}"
    CUVHS_FIELD_DISCOVERY_EMPTY_MARKER_INDEX)
if(CUVHS_FIELD_DISCOVERY_EMPTY_MARKER_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected field-discovery fallback")
endif()
string(REPLACE
    "${CUVHS_FIELD_DISCOVERY_EMPTY_MARKER}"
    [=[    // A weak/damaged vertical interval can make the pre-scan miss one or
    // more candidates even though the RF for those fields is present. Do not
    // let a sparse candidate list turn into skipped output fields or a large
    // jump in the next chunk. Estimate local cadence only from adjacent
    // one-field gaps, then restore missing decode windows between anchors. The
    // downstream pulse state machine and hsync refinement still determine the
    // actual geometry; this does not duplicate an already-decoded field.
    if (!chunk_field_offsets.empty()
        && !env_flag_enabled("CUVHS_DISABLE_VSYNC_GAP_FILL")) {
        size_t estimated_spf = spf;
        std::vector<size_t> one_field_gaps;
        one_field_gaps.reserve(chunk_field_offsets.size());
        for (size_t i = 1; i < chunk_field_offsets.size(); ++i) {
            size_t gap = chunk_field_offsets[i] - chunk_field_offsets[i - 1];
            if (gap >= (spf * 3) / 4 && gap <= (spf * 5) / 4) {
                one_field_gaps.push_back(gap);
            }
        }
        if (!one_field_gaps.empty()) {
            const size_t middle = one_field_gaps.size() / 2;
            std::nth_element(
                one_field_gaps.begin(),
                one_field_gaps.begin() + middle,
                one_field_gaps.end());
            estimated_spf = one_field_gaps[middle];
        }

        std::vector<size_t> dense_offsets;
        dense_offsets.reserve((size_t)num_fields + 1U);
        int restored_fields = 0;

        if (raw_offset != 0 && estimated_spf > 0) {
            // Every stitched chunk starts ten lines before the predicted next
            // field. Build a cadence lattice from that known boundary, then
            // snap a window only to a nearby candidate. This rejects the
            // half-field false candidates that otherwise shift a whole batch.
            const size_t expected_first = 10U * (size_t)fmt.samples_per_line;
            const size_t snap_tolerance = estimated_spf / 4U;
            const size_t last_complete_offset =
                (size_t)total_chunk_samples > spf_padded
                    ? (size_t)total_chunk_samples - spf_padded
                    : 0U;
            size_t candidate_cursor = 0;
            for (int field = 0; field < num_fields; ++field) {
                const size_t expected =
                    expected_first + (size_t)field * estimated_spf;
                if (expected > last_complete_offset) break;

                while (candidate_cursor < chunk_field_offsets.size()
                    && chunk_field_offsets[candidate_cursor] + snap_tolerance < expected) {
                    candidate_cursor++;
                }

                size_t selected = expected;
                size_t best_candidate = chunk_field_offsets.size();
                size_t best_distance = snap_tolerance + 1U;
                for (size_t candidate = candidate_cursor;
                     candidate < chunk_field_offsets.size();
                     ++candidate) {
                    const size_t offset = chunk_field_offsets[candidate];
                    if (offset > expected + snap_tolerance) break;
                    const size_t distance = offset > expected
                        ? offset - expected
                        : expected - offset;
                    if (distance < best_distance) {
                        best_distance = distance;
                        best_candidate = candidate;
                    }
                }

                if (best_candidate < chunk_field_offsets.size()) {
                    selected = chunk_field_offsets[best_candidate];
                    candidate_cursor = best_candidate + 1U;
                } else {
                    restored_fields++;
                }
                dense_offsets.push_back(selected);
            }
        } else {
            // The first chunk has no cross-chunk cadence anchor. Preserve its
            // detected phase and fill only unambiguous internal whole-field
            // gaps before the existing startup-context trim runs.
            dense_offsets.push_back(chunk_field_offsets.front());
            for (size_t i = 1; i < chunk_field_offsets.size(); ++i) {
                const size_t previous = chunk_field_offsets[i - 1];
                const size_t current = chunk_field_offsets[i];
                const size_t gap = current - previous;
                size_t intervals = estimated_spf > 0
                    ? (size_t)std::llround((double)gap / (double)estimated_spf)
                    : 1U;
                if (intervals > 1U) {
                    for (size_t slot = 1; slot < intervals; ++slot) {
                        size_t restored = previous + (gap * slot) / intervals;
                        if (restored > dense_offsets.back() && restored < current) {
                            dense_offsets.push_back(restored);
                            restored_fields++;
                        }
                    }
                }
                dense_offsets.push_back(current);
            }
        }

        if (env_flag_enabled("CUVHS_VSYNC_GAP_FILL_LOG")) {
            fprintf(stderr,
                    "  [VSYNC gap fill] raw=%zu detected=%zu dense=%zu first=%zu->%zu restored=%d cadence=%zu\n",
                    raw_offset,
                    chunk_field_offsets.size(),
                    dense_offsets.size(),
                    chunk_field_offsets.front(),
                    dense_offsets.empty() ? size_t{0} : dense_offsets.front(),
                    restored_fields,
                    estimated_spf);
        }
        chunk_field_offsets = std::move(dense_offsets);
    }

    if (chunk_field_offsets.empty()) {]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_K2B_LOCAL_PULSE_BLOCK [=[            std::vector<HostValidPulse> validpulses = host_refine_pulses_exactish(
                h_pulse_starts_k2b + (size_t)field * MAX_PULSES,
                h_pulse_lengths_k2b + (size_t)field * MAX_PULSES,
                before,
                fmt);]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K2B_LOCAL_PULSE_BLOCK}"
    CUVHS_K2B_LOCAL_PULSE_BLOCK_INDEX)
if(CUVHS_K2B_LOCAL_PULSE_BLOCK_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected K2b pulse-refinement block")
endif()
string(REPLACE
    "${CUVHS_K2B_LOCAL_PULSE_BLOCK}"
    [=[            // sync_pulses() reports positions in the contiguous chunk,
            // while the copied vhs-decode sync history is defined in the
            // current field window. Keep control calculations local, then add
            // the chunk field offset exactly once at the GPU handoff.
            const size_t field_offset = chunk_field_offsets[(size_t)field];
            std::vector<int> local_pulse_starts((size_t)before);
            for (int pulse = 0; pulse < before; ++pulse) {
                local_pulse_starts[(size_t)pulse] =
                    h_pulse_starts_k2b[(size_t)field * MAX_PULSES + pulse]
                    - (int)field_offset;
            }
            std::vector<HostValidPulse> validpulses = host_refine_pulses_exactish(
                local_pulse_starts.data(),
                h_pulse_lengths_k2b + (size_t)field * MAX_PULSES,
                before,
                fmt);]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_K2B_ABSOLUTE_OUTPUT_PULSE
    [=[h_out_starts_k2b[(size_t)field * MAX_PULSES + i] = validpulses[(size_t)i].pulse.start;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K2B_ABSOLUTE_OUTPUT_PULSE}"
    CUVHS_K2B_ABSOLUTE_OUTPUT_PULSE_INDEX)
if(CUVHS_K2B_ABSOLUTE_OUTPUT_PULSE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected K2b pulse output assignment")
endif()
string(REPLACE
    "${CUVHS_K2B_ABSOLUTE_OUTPUT_PULSE}"
    [=[h_out_starts_k2b[(size_t)field * MAX_PULSES + i] =
                    validpulses[(size_t)i].pulse.start + (int)field_offset;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

# Keep the small host-side sync-control pass deterministic and continuity
# aware.  The pinned prototype snaps every line independently to the nearest
# pulse and falls back to the first raw pulse when a VBlank is weak.  On real
# VHS damage that can lock to a half-line fragment and shear an otherwise
# usable field.  cuda-fast instead projects a missing/outlying field anchor
# from the preceding field, then uses the existing bounded beam tracker for
# the line lattice.  Only pulse summaries cross the PCIe boundary; RF samples
# and all image data stay resident on the GPU.
set(CUVHS_K2B_LINE_TRACK_BLOCK [=[            std::vector<double> locs;
            if (anchor.valid) {
                locs = host_valid_pulses_to_linelocs_exactish(
                    validpulses,
                    anchor.first_hsync_loc,
                    anchor.first_hsync_line,
                    meanlinelen,
                    fmt.lines_per_frame);
                h_out_is_first_k2b[field] = anchor.first_field;
                k2b_prev_first_field = anchor.first_field;
                k2b_prev_progressive_field = anchor.progressive_field;
                k2b_prev_first_hsync_readloc = (long long)(raw_offset + chunk_field_offsets[field]);
                k2b_prev_first_hsync_loc = anchor.first_hsync_loc;
                k2b_prev_first_hsync_diff = anchor.prev_hsync_diff;
            } else {
                locs.resize((size_t)fmt.lines_per_frame);
                double ref = before > 0 ? (double)h_pulse_starts_k2b[(size_t)field * MAX_PULSES] : 0.0;
                for (int line = 0; line < fmt.lines_per_frame; line++) {
                    locs[(size_t)line] = ref + meanlinelen * (double)line;
                }
                h_out_is_first_k2b[field] = (k2b_prev_first_field >= 0) ? (1 - k2b_prev_first_field) : 1;
            }]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_K2B_LINE_TRACK_BLOCK}"
    CUVHS_K2B_LINE_TRACK_BLOCK_INDEX)
if(CUVHS_K2B_LINE_TRACK_BLOCK_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected K2b line-location block")
endif()
string(REPLACE
    "${CUVHS_K2B_LINE_TRACK_BLOCK}"
    [=[            std::vector<double> locs;
            bool projected_anchor = false;
            const int usable_hsync_count = static_cast<int>(std::count_if(
                validpulses.begin(),
                validpulses.end(),
                [](const HostValidPulse& pulse) {
                    return pulse.good && pulse.type == PULSE_HSYNC;
                }));
            if (k2b_prev_first_hsync_readloc != -1 && meanlinelen > 0.0) {
                const int projected_first_field = k2b_prev_first_field >= 0
                    ? 1 - k2b_prev_first_field
                    : (anchor.first_field >= 0 ? anchor.first_field : 1);
                const double current_field_lines = projected_first_field
                    ? (double)fmt.field_lines_first
                    : (double)fmt.field_lines_second;
                const double previous_field_lines = projected_first_field
                    ? (double)fmt.field_lines_second
                    : (double)fmt.field_lines_first;
                const double projected_field_lines = fmt.system == VideoSystem::NTSC
                    ? previous_field_lines
                    : current_field_lines;
                double projected_first_hsync = std::round(
                    (prev_offset_lines
                        + projected_field_lines
                        + (k2b_prev_first_hsync_loc / meanlinelen))
                    * meanlinelen);
                if (k2b_prev_first_hsync_diff >= -0.5
                    && k2b_prev_first_hsync_diff <= 0.5) {
                    projected_first_hsync += meanlinelen * k2b_prev_first_hsync_diff;
                }

                // Project weak/missing anchors, but never overwrite a complete
                // observed VBlank.  The latter is the only trustworthy way to
                // recover phase after a VHS edit or servo break, where the
                // nominal cadence can be wrong by roughly half a field.
                if (!anchor.valid
                    || (!anchor.observed_vblank
                        && std::abs(anchor.first_hsync_loc - projected_first_hsync)
                            > meanlinelen * 0.45)) {
                    const double first_boundary = fmt.system == VideoSystem::NTSC
                        ? (projected_first_field ? 1.0 : 0.5)
                        : (projected_first_field ? 0.5 : 1.0);
                    const double second_boundary = fmt.system == VideoSystem::NTSC
                        ? (projected_first_field ? 0.5 : 1.0)
                        : (projected_first_field ? 0.5 : 1.0);
                    const double first_hsync_line = first_boundary
                        + ((double)fmt.num_eq_pulses * 1.5)
                        - 0.5
                        + second_boundary;
                    anchor.valid = true;
                    anchor.observed_vblank = false;
                    anchor.first_field = projected_first_field;
                    anchor.progressive_field = 0;
                    anchor.first_hsync_loc = projected_first_hsync;
                    anchor.first_hsync_line = first_hsync_line;
                    anchor.line0loc = projected_first_hsync
                        - meanlinelen * first_hsync_line;
                    anchor.prev_hsync_diff = k2b_prev_first_hsync_diff;
                    projected_anchor = true;
                }
            }

            if (anchor.valid) {
                if (!env_flag_enabled("CUVHS_DISABLE_STABLE_LINE_TRACK")) {
                    K3Debug stable_debug{};
                    const HostLineTimings stable_timings = host_get_line_timings(
                        h_pulse_lengths_k2b + (size_t)field * MAX_PULSES,
                        before,
                        fmt);
                    stable_debug.ref_position = anchor.first_hsync_loc;
                    stable_debug.ref_line = anchor.first_hsync_line;
                    stable_debug.meanlinelen = meanlinelen;
                    stable_debug.hsync_offset = stable_timings.hsync_nominal - fmt.hsync_width;
                    std::vector<int> stable_starts((size_t)after);
                    std::vector<int> stable_lengths((size_t)after);
                    std::vector<int> stable_types((size_t)after);
                    for (int pulse = 0; pulse < after; ++pulse) {
                        stable_starts[(size_t)pulse] = validpulses[(size_t)pulse].pulse.start;
                        stable_lengths[(size_t)pulse] = validpulses[(size_t)pulse].pulse.len;
                        stable_types[(size_t)pulse] = validpulses[(size_t)pulse].type;
                    }
                    HostRefTrackResult stable = host_track_linelocs_reference(
                        stable_debug,
                        stable_starts.data(),
                        stable_lengths.data(),
                        stable_types.data(),
                        after,
                        fmt,
                        HOST_MARKERS_BASE);
                    if (stable.valid
                        && stable.locs.size() >= (size_t)fmt.lines_per_frame) {
                        locs = std::move(stable.locs);
                    }
                }
                if (locs.empty()) {
                    locs = host_valid_pulses_to_linelocs_exactish(
                        validpulses,
                        anchor.first_hsync_loc,
                        anchor.first_hsync_line,
                        meanlinelen,
                        fmt.lines_per_frame);
                }
                h_out_is_first_k2b[field] = anchor.first_field;
                k2b_prev_first_field = anchor.first_field;
                k2b_prev_progressive_field = anchor.progressive_field;
                k2b_prev_first_hsync_readloc = (long long)(raw_offset + chunk_field_offsets[field]);
                k2b_prev_first_hsync_loc = anchor.first_hsync_loc;
                k2b_prev_first_hsync_diff = anchor.prev_hsync_diff;
            } else {
                // A complete horizontal lattice is still a usable picture
                // field when a damaged or synthetic VBlank cannot satisfy the
                // stricter field-order state machine. In contrast, leader
                // noise contains only a small scattering of sync-like pulses;
                // keep scanning instead of fabricating a field from it.
                const bool has_usable_hsync_lattice = usable_hsync_count
                    >= std::max(32, fmt.lines_per_frame / 2);
                k2b_startup_hsync_streak = has_usable_hsync_lattice
                    ? k2b_startup_hsync_streak + 1
                    : 0;
                const bool seed_hsync_cadence = has_usable_hsync_lattice
                    && k2b_startup_hsync_streak >= 2;
                const int first_field = k2b_prev_first_field >= 0
                    ? 1 - k2b_prev_first_field
                    : (seed_hsync_cadence ? 0 : 1);
                const double first_boundary = fmt.system == VideoSystem::NTSC
                    ? (first_field ? 1.0 : 0.5)
                    : (first_field ? 0.5 : 1.0);
                const double second_boundary = fmt.system == VideoSystem::NTSC
                    ? (first_field ? 0.5 : 1.0)
                    : (first_field ? 0.5 : 1.0);
                const double first_hsync_line = first_boundary
                    + ((double)fmt.num_eq_pulses * 1.5)
                    - 0.5
                    + second_boundary;
                double ref = meanlinelen * first_hsync_line;
                locs.resize((size_t)fmt.lines_per_frame);
                for (int line = 0; line < fmt.lines_per_frame; line++) {
                    locs[(size_t)line] = ref
                        + meanlinelen * ((double)line - first_hsync_line);
                }
                // The second consecutive lattice establishes this field as a
                // second field, but it is not emitted without its preceding
                // first field. The next projected field starts a complete
                // frame and retains the correct NTSC colour-frame phase.
                h_out_is_first_k2b[field] = -1;
                if (seed_hsync_cadence) {
                    k2b_prev_first_field = first_field;
                    k2b_prev_progressive_field = 0;
                    k2b_prev_first_hsync_readloc =
                        (long long)(raw_offset + chunk_field_offsets[field]);
                    k2b_prev_first_hsync_loc = ref;
                    k2b_prev_first_hsync_diff = 0.0;
                }
            }
            if (anchor.valid
                && (!writer.accepts_device_fields()
                    || env_flag_enabled("CUVHS_FORCE_PREVIEW_LINE_PHASE_GUARD"))
                && !env_flag_enabled("CUVHS_DISABLE_LINE_PHASE_GUARD")) {
                // A real VHS time-base error moves gradually. A sudden
                // quarter/half-line phase switch is a false sync train in the
                // picture, even when its spacing looks nominal. Bound both the
                // absolute correction and its line-to-line slew; K4 still
                // performs the final sub-microsecond edge refinement on GPU.
                double previous_correction = 0.0;
                for (int line = 0; line < fmt.lines_per_frame; ++line) {
                    const double expected = anchor.first_hsync_loc
                        + meanlinelen * ((double)line - anchor.first_hsync_line);
                    double correction = locs[(size_t)line] - expected;
                    correction = std::clamp(
                        correction,
                        -meanlinelen * 0.18f,
                        meanlinelen * 0.18f);
                    if (line > 0
                        && std::abs(correction - previous_correction)
                            > meanlinelen * 0.12f) {
                        correction = previous_correction;
                    }
                    locs[(size_t)line] = expected + correction;
                    previous_correction = correction;
                }
            }
            for (double& loc : locs) {
                loc += (double)field_offset;
            }
            if (log_k2b_host && projected_anchor) {
                fprintf(stderr,
                        "  [K2b continuity] chunk raw_offset=%zu field=%d projected anchor=%.1f mean=%.2f\n",
                        raw_offset,
                        field,
                        anchor.first_hsync_loc,
                        meanlinelen);
            }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
