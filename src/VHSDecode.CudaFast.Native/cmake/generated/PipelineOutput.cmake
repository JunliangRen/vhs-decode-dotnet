set(CUVHS_PIPELINE_DESTRUCTOR [=[Pipeline::~Pipeline() {
    free_buffers();
}]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_DESTRUCTOR}"
    CUVHS_PIPELINE_DESTRUCTOR_INDEX)
if(CUVHS_PIPELINE_DESTRUCTOR_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer contains the expected destructor")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_DESTRUCTOR}"
    [=[Pipeline::~Pipeline() {
    chroma_state_release(&chroma_state);
    free_buffers();
}]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_REMAINING_FIELDS [=[            fields_this_chunk = std::min(batch_size, remaining_fields);
        }

        size_t next_raw_offset;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_REMAINING_FIELDS}"
    CUVHS_PIPELINE_REMAINING_FIELDS_INDEX)
if(CUVHS_PIPELINE_REMAINING_FIELDS_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected remaining-field block")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_REMAINING_FIELDS}"
    [=[            fields_this_chunk = std::min(batch_size, remaining_fields);
        }

        if (maximum_output_fields > 0) {
            const unsigned int written = static_cast<unsigned int>(writer.fields_written());
            if (written >= maximum_output_fields) break;
            const unsigned int needed = maximum_output_fields - written;
            fields_this_chunk = std::min(
                fields_this_chunk,
                static_cast<int>(needed + 4U));
        }

        size_t next_raw_offset;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

# A bounded managed decode deliberately exposes the remaining input so the
# native pipeline can scan past leader/no-signal regions. Report progress
# against the requested output contract, not the whole remaining recording.
set(CUVHS_PIPELINE_PROGRESS_START [=[    if (streaming) {
        fprintf(stderr, "Starting decode: streaming mode, chunks of %d fields\n", batch_size);
    } else {
        fprintf(stderr, "Starting decode: ~%d fields in chunks of %d\n",
                total_fields_est, batch_size);
    }]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_PROGRESS_START}"
    CUVHS_PIPELINE_PROGRESS_START_INDEX)
if(CUVHS_PIPELINE_PROGRESS_START_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress header")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_PROGRESS_START}"
    [=[    if (!writer.accepts_device_fields()) {
        if (maximum_output_fields > 0) {
            fprintf(stderr, "Starting decode: target %u output fields in chunks of %d\n",
                    maximum_output_fields, batch_size);
        } else if (streaming) {
            fprintf(stderr, "Starting decode: streaming mode, chunks of %d fields\n", batch_size);
        } else {
            fprintf(stderr, "Starting decode: ~%d fields in chunks of %d\n",
                    total_fields_est, batch_size);
        }
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_PROGRESS_BODY [=[        if (streaming) {
            fprintf(stderr, "  %d fields | %.1f FPS | %.0fs elapsed (streaming)\n\033[K\n",
                    total_fields, fps, elapsed);
        } else {
            double pct = 100.0 * total_fields / total_fields_est;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_PROGRESS_BODY}"
    CUVHS_PIPELINE_PROGRESS_BODY_INDEX)
if(CUVHS_PIPELINE_PROGRESS_BODY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress body")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_PROGRESS_BODY}"
    [=[        if (maximum_output_fields > 0) {
            const unsigned int written = static_cast<unsigned int>(writer.fields_written());
            const float pct = 100.0f * (float)written / (float)maximum_output_fields;
            const float output_fps = (written / 2.0f) / elapsed;
            const float eta = written > 0
                ? elapsed * (float)(maximum_output_fields - written) / (float)written
                : 0.0f;
            int bar_fill = (int)(pct * 40.0f / 100.0f);
            if (bar_fill > 40) bar_fill = 40;
            char bar[42];
            for (int i = 0; i < 40; i++) bar[i] = (i < bar_fill) ? '#' : '-';
            bar[40] = '\0';
            if (written > 0) {
                fprintf(stderr,
                        "  %u/%u output fields (%.1f%%) | %d scanned | %.1f FPS | ETA %d:%02d\n",
                        written,
                        maximum_output_fields,
                        pct,
                        total_fields,
                        output_fps,
                        (int)(eta / 60.0f),
                        (int)eta % 60);
            } else {
                fprintf(stderr,
                        "  0/%u output fields | %d scanned | awaiting stable sync\n",
                        maximum_output_fields,
                        total_fields);
            }
            fprintf(stderr, "\033[K  [%s]\n", bar);
        } else if (streaming) {
            fprintf(stderr, "  %d fields | %.1f FPS | %.0fs elapsed (streaming)\n\033[K\n",
                    total_fields, fps, elapsed);
        } else {
            float pct = 100.0 * total_fields / total_fields_est;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PIPELINE_PROGRESS_END [=[    fprintf(stderr, "Decode complete: %d fields in %.1f seconds (%.1f FPS)\n\033[K\n",
            total_fields, total_time, (total_fields / 2.0) / total_time);]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PIPELINE_PROGRESS_END}"
    CUVHS_PIPELINE_PROGRESS_END_INDEX)
if(CUVHS_PIPELINE_PROGRESS_END_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress summary")
endif()
string(REPLACE
    "${CUVHS_PIPELINE_PROGRESS_END}"
    [=[    if (maximum_output_fields > 0) {
        const size_t written = writer.fields_written();
        fprintf(stderr,
                "Decode complete: %zu output fields (%d scanned) in %.1f seconds (%.1f FPS)\n\033[K\n",
                written,
                total_fields,
                total_time,
                (written / 2.0) / total_time);
    } else {
        fprintf(stderr, "Decode complete: %d fields in %.1f seconds (%.1f FPS)\n\033[K\n",
                total_fields, total_time, (total_fields / 2.0) / total_time);
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PREVIEW_PROGRESS_PRIMER [=[    // Progress display: print two lines initially so \033[A can move up
    fprintf(stderr, "\n\n");
    fflush(stderr);]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PREVIEW_PROGRESS_PRIMER}"
    CUVHS_PREVIEW_PROGRESS_PRIMER_INDEX)
if(CUVHS_PREVIEW_PROGRESS_PRIMER_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress primer")
endif()
string(REPLACE
    "${CUVHS_PREVIEW_PROGRESS_PRIMER}"
    [=[    if (!writer.accepts_device_fields()) {
        // Progress display: print two lines initially so \033[A can move up
        fprintf(stderr, "\n\n");
        fflush(stderr);
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PREVIEW_PROGRESS_BODY_BEGIN
    "        // Progress dashboard (two lines, rewritten in-place)")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PREVIEW_PROGRESS_BODY_BEGIN}"
    CUVHS_PREVIEW_PROGRESS_BODY_BEGIN_INDEX)
if(CUVHS_PREVIEW_PROGRESS_BODY_BEGIN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress-dashboard start")
endif()
string(REPLACE
    "${CUVHS_PREVIEW_PROGRESS_BODY_BEGIN}"
    [=[        if (!writer.accepts_device_fields()) {
        // Progress dashboard (two lines, rewritten in-place)]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PREVIEW_PROGRESS_BODY_END [=[        fflush(stderr);
    }

    auto t_end = std::chrono::steady_clock::now();]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PREVIEW_PROGRESS_BODY_END}"
    CUVHS_PREVIEW_PROGRESS_BODY_END_INDEX)
if(CUVHS_PREVIEW_PROGRESS_BODY_END_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress-dashboard end")
endif()
string(REPLACE
    "${CUVHS_PREVIEW_PROGRESS_BODY_END}"
    [=[        fflush(stderr);
        }
    }

    auto t_end = std::chrono::steady_clock::now();]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PREVIEW_PROGRESS_SUMMARY_BEGIN
    "    // Final summary (overwrite the progress lines)")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PREVIEW_PROGRESS_SUMMARY_BEGIN}"
    CUVHS_PREVIEW_PROGRESS_SUMMARY_BEGIN_INDEX)
if(CUVHS_PREVIEW_PROGRESS_SUMMARY_BEGIN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress-summary start")
endif()
string(REPLACE
    "${CUVHS_PREVIEW_PROGRESS_SUMMARY_BEGIN}"
    [=[    if (!writer.accepts_device_fields()) {
    // Final summary (overwrite the progress lines)]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PREVIEW_PROGRESS_SUMMARY_END [=[    fflush(stderr);

    writer.finalize();
    return true;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PREVIEW_PROGRESS_SUMMARY_END}"
    CUVHS_PREVIEW_PROGRESS_SUMMARY_END_INDEX)
if(CUVHS_PREVIEW_PROGRESS_SUMMARY_END_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected progress-summary end")
endif()
string(REPLACE
    "${CUVHS_PREVIEW_PROGRESS_SUMMARY_END}"
    [=[    fflush(stderr);
    }

    writer.finalize();
    return true;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_CPU_REBUILD_GUARD
    "if (!env_flag_enabled(\"CUVHS_DISABLE_K4_SOURCE_REBUILD\")) {")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_CPU_REBUILD_GUARD}"
    CUVHS_CPU_REBUILD_GUARD_INDEX)
if(CUVHS_CPU_REBUILD_GUARD_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer contains the expected K4 CPU rebuild guard")
endif()
string(REPLACE
    "${CUVHS_CPU_REBUILD_GUARD}"
    "if constexpr (false) {  // vhs-decode-dotnet cuda-fast: GPU source only"
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_BATCH_SELECTION
    "        batch_size = batch_override > 0 ? batch_override : gpu.max_batch_size(bytes_per_field_est, fraction);")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_BATCH_SELECTION}"
    CUVHS_BATCH_SELECTION_INDEX)
if(CUVHS_BATCH_SELECTION_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer contains the expected batch selection")
endif()
set(CUVHS_BATCH_CAP [=[

        // Preview windows run faster at 12 fields on the validated PAL GPU
        // workload while using less host CPU. Full CUDA-fast decode retains
        // the validated 16-field cap. Larger batches also let the opposite
        // VBlank train influence one geometry solve and can produce chroma
        // discontinuities. Keep an explicit diagnostic override available.
        if (batch_override <= 0) {
            const int automatic_batch_cap = writer.accepts_device_fields()
                    && reader.device_decimation_factor() == 2
                ? 12
                : 16;
            batch_size = std::min(batch_size, automatic_batch_cap);
        }

        // A very short managed window does not need a full-device allocation.
        // Four extra fields retain cuVHS look-ahead/context without changing
        // the normal long-decode batch size.
        if (!reader.is_stream() && fmt.samples_per_field > 0) {
            const size_t input_fields =
                reader.total_samples() / static_cast<size_t>(fmt.samples_per_field)
                + ((reader.total_samples() % static_cast<size_t>(fmt.samples_per_field)) != 0 ? 1 : 0);
            if (input_fields < static_cast<size_t>(batch_size)) {
                batch_size = static_cast<int>(std::min(
                    static_cast<size_t>(batch_size),
                    input_fields + 4));
            }
        }]=])
string(REPLACE
    "${CUVHS_BATCH_SELECTION}"
    "${CUVHS_BATCH_SELECTION}${CUVHS_BATCH_CAP}"
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_FINALIZE_SEQUENCE
    "    writer.finalize();\n    return true;")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_FINALIZE_SEQUENCE}"
    CUVHS_FINALIZE_SEQUENCE_INDEX)
if(CUVHS_FINALIZE_SEQUENCE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer contains the expected writer finalization sequence")
endif()
string(REPLACE
    "${CUVHS_FINALIZE_SEQUENCE}"
    "    return writer.finalize();"
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_DROPOUT_CALL [=[    dropout_detect(static_cast<double*>(d_envelope),
                   static_cast<double*>(d_linelocs),
                   static_cast<uint16_t*>(d_tbc_luma),
                   static_cast<uint16_t*>(d_tbc_chroma),
                   static_cast<int*>(d_do_lines),
                   static_cast<int*>(d_do_starts),
                   static_cast<int*>(d_do_ends),
                   static_cast<int*>(d_do_count),
                   fields_loaded, spf_padded, fmt);]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_DROPOUT_CALL}"
    CUVHS_DROPOUT_CALL_INDEX)
if(CUVHS_DROPOUT_CALL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer contains the expected dropout call")
endif()
string(REPLACE
    "${CUVHS_DROPOUT_CALL}"
    [=[    if (!dropout_detect(static_cast<double*>(d_envelope),
                   static_cast<double*>(d_linelocs),
                   d_field_offsets,
                   static_cast<int*>(d_is_first_field),
                   static_cast<int*>(d_do_lines),
                   static_cast<int*>(d_do_starts),
                   static_cast<int*>(d_do_ends),
                   static_cast<int*>(d_do_count),
                   fields_loaded,
                   spf_padded,
                   static_cast<size_t>(demod_fields_loaded) * spf_padded,
                   fmt)) {
        delete[] h_k3_debug;
        if (d_k3_debug) cudaFree(d_k3_debug);
        cudaFree(d_field_offsets);
        return -1;
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PROCESS_RESULT
    "        if (processed == 0) break;  // EOF or error")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PROCESS_RESULT}"
    CUVHS_PROCESS_RESULT_INDEX)
if(CUVHS_PROCESS_RESULT_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer contains the expected chunk result check")
endif()
string(REPLACE
    "${CUVHS_PROCESS_RESULT}"
    [=[        if (processed < 0) {
            free_buffers();
            return false;
        }
        if (processed == 0) break;  // EOF]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
vhsdecode_cuda_fast_convert_pipeline_to_fp32(CUVHS_PIPELINE_SOURCE)

set(CUVHS_CHROMA_DECODE_CALL [=[    chroma_decode(static_cast<float*>(d_demod_burst),
                  static_cast<float*>(d_linelocs),
                  static_cast<int*>(d_is_first_field),
                  static_cast<uint16_t*>(d_tbc_chroma),
                  fields_loaded,
                  demod_fields_loaded * (int)spf_padded,
                  fmt,
                  field_phase_ids,
                  &chroma_state,
                  raw_offset);]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_CHROMA_DECODE_CALL}"
    CUVHS_CHROMA_DECODE_CALL_INDEX)
if(CUVHS_CHROMA_DECODE_CALL_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected chroma decode call")
endif()
string(REPLACE
    "${CUVHS_CHROMA_DECODE_CALL}"
    [=[    if (!chroma_decode(static_cast<float*>(d_demod_burst),
                  static_cast<float*>(d_linelocs),
                  static_cast<int*>(d_is_first_field),
                  static_cast<uint16_t*>(d_tbc_chroma),
                  fields_loaded,
                  demod_fields_loaded * (int)spf_padded,
                  fmt,
                  field_phase_ids,
                  &chroma_state,
                  raw_offset)) {
        fprintf(stderr, "CUDA-fast chroma decode failed\n");
        delete[] h_k3_debug;
        if (d_k3_debug) cudaFree(d_k3_debug);
        cudaFree(d_field_offsets);
        return -1;
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
