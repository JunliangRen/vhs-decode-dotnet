# The managed FLAC reader can now return libsndfile's native PCM16 samples.
# Upload those two-byte values directly and perform the exact int16-to-FP32
# conversion on the default CUDA stream, avoiding a CPU conversion pass and
# halving the input transfer. The FLOAT32 callback remains an A/B fallback.
set(CUVHS_RAW_ESTIMATE_LINE
    "    size_t raw = (spf_padded + FM_DEMOD_OVERLAP_SAMPLES) * sizeof(float);  // input + lead context")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_ESTIMATE_LINE}"
    CUVHS_RAW_ESTIMATE_LINE_INDEX)
if(CUVHS_RAW_ESTIMATE_LINE_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS pipeline no longer has the expected raw VRAM estimate")
endif()
string(REPLACE
    "${CUVHS_RAW_ESTIMATE_LINE}"
    [=[    size_t raw = (spf_padded + FM_DEMOD_OVERLAP_SAMPLES) * sizeof(float);  // FP32 input + lead context
    const size_t source_staging_samples = reader.device_decimation_factor() == 2
        ? 2 * (spf_padded + FM_DEMOD_OVERLAP_SAMPLES) + 30
        : spf_padded + FM_DEMOD_OVERLAP_SAMPLES;
    size_t raw_s16 = reader.callback_returns_int16()
        ? source_staging_samples * sizeof(int16_t)
        : 0;
    size_t raw_source_f32 = !reader.callback_returns_int16()
            && reader.device_decimation_factor() == 2
        ? source_staging_samples * sizeof(float)
        : 0;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
set(CUVHS_RAW_ESTIMATED_TOTAL
    "        raw + demod + demod_05 + demod + envelope + pulses + linelocs + tbc + chroma +")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_ESTIMATED_TOTAL}"
    CUVHS_RAW_ESTIMATED_TOTAL_INDEX)
if(CUVHS_RAW_ESTIMATED_TOTAL_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS pipeline no longer has the expected VRAM total")
endif()
string(REPLACE
    "${CUVHS_RAW_ESTIMATED_TOTAL}"
    "        raw + raw_s16 + raw_source_f32 + demod + demod_05 + demod + envelope + pulses + linelocs + tbc + chroma +"
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_RAW_DEVICE_ALLOCATION
    "        alloc(&d_raw,        (n * spf_padded + 2 * FM_DEMOD_OVERLAP_SAMPLES) * sizeof(float));")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_DEVICE_ALLOCATION}"
    CUVHS_RAW_DEVICE_ALLOCATION_INDEX)
if(CUVHS_RAW_DEVICE_ALLOCATION_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS pipeline no longer has the expected raw allocation")
endif()
string(REPLACE
    "${CUVHS_RAW_DEVICE_ALLOCATION}"
    [=[        alloc(&d_raw,        (n * spf_padded + 2 * FM_DEMOD_OVERLAP_SAMPLES) * sizeof(float));
        const size_t raw_logical_capacity =
            n * spf_padded + 2 * FM_DEMOD_OVERLAP_SAMPLES;
        const size_t raw_source_capacity = reader.device_decimation_factor() == 2
            ? 2 * raw_logical_capacity + 30
            : raw_logical_capacity;
        if (reader.callback_returns_int16()) {
            alloc(&d_raw_s16, raw_source_capacity * sizeof(int16_t));
        } else if (reader.device_decimation_factor() == 2) {
            alloc(&d_raw_source_f32, raw_source_capacity * sizeof(float));
        }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
set(CUVHS_RAW_DEVICE_FREE "    safe_free(&d_raw);")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_DEVICE_FREE}"
    CUVHS_RAW_DEVICE_FREE_INDEX)
if(CUVHS_RAW_DEVICE_FREE_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS pipeline no longer has the expected raw release")
endif()
string(REPLACE
    "${CUVHS_RAW_DEVICE_FREE}"
    [=[    stop_raw_prefetch();
    delete[] h_prefetch_raw_s16;
    h_prefetch_raw_s16 = nullptr;
    h_prefetch_capacity_samples = 0;
    safe_free(&d_raw);
    safe_free(&d_raw_s16);
    safe_free(&d_raw_source_f32);
    h_half_rate_raw_s16.clear();
    h_half_rate_raw_f32.clear();]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_RAW_HOST_UPLOAD [=[    // Read contiguous raw: num_fields * spf_padded (each field needs spf_padded samples)
    size_t total_samples = (size_t)num_fields * spf_padded;
    auto* h_raw = new float[lead_samples + total_samples + tail_samples];

    if (lead_samples > 0) {
        reader.read_at(h_raw, raw_offset - lead_samples, lead_samples);
    }
    size_t n_read = reader.read_at(h_raw + lead_samples, raw_offset, total_samples);
    if (n_read < spf) {
        delete[] h_raw;
        return 0;
    }
    if (n_read < total_samples) {
        memset(h_raw + lead_samples + n_read, 0, (total_samples - n_read) * sizeof(float));
    }
    size_t tail_read = reader.read_at(h_raw + lead_samples + total_samples, raw_offset + total_samples, tail_samples);
    if (tail_read < tail_samples) {
        memset(h_raw + lead_samples + total_samples + tail_read, 0, (tail_samples - tail_read) * sizeof(float));
    }

    int fields_loaded = (int)(n_read / spf);
    if (fields_loaded > num_fields) fields_loaded = num_fields;
    if (fields_loaded == 0) {
        delete[] h_raw;
        return 0;
    }
    const int demod_fields_loaded = fields_loaded;

    // Upload contiguous raw to GPU
    cudaMemcpy(d_raw, h_raw, (lead_samples + total_samples + tail_samples) * sizeof(float), cudaMemcpyHostToDevice);]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_HOST_UPLOAD}"
    CUVHS_RAW_HOST_UPLOAD_INDEX)
if(CUVHS_RAW_HOST_UPLOAD_INDEX EQUAL -1)
    message(FATAL_ERROR "Pinned cuVHS pipeline no longer has the expected host raw upload block")
endif()
string(REPLACE
    "${CUVHS_RAW_HOST_UPLOAD}"
    [=[    // Read contiguous raw: num_fields * spf_padded (each field needs spf_padded samples)
    size_t total_samples = (size_t)num_fields * spf_padded;
    const size_t raw_sample_count = lead_samples + total_samples + tail_samples;
    float* h_raw = nullptr;
    int16_t* h_raw_s16 = nullptr;
    size_t n_read = 0;
    size_t tail_read = 0;

    if (reader.callback_returns_int16()) {
        h_raw_s16 = new int16_t[raw_sample_count];
        if (lead_samples > 0) {
            reader.read_raw_at(h_raw_s16, raw_offset - lead_samples, lead_samples);
        }
        n_read = reader.read_raw_at(h_raw_s16 + lead_samples, raw_offset, total_samples);
        if (n_read < total_samples) {
            memset(h_raw_s16 + lead_samples + n_read, 0,
                   (total_samples - n_read) * sizeof(int16_t));
        }
        tail_read = reader.read_raw_at(
            h_raw_s16 + lead_samples + total_samples,
            raw_offset + total_samples,
            tail_samples);
        if (tail_read < tail_samples) {
            memset(h_raw_s16 + lead_samples + total_samples + tail_read, 0,
                   (tail_samples - tail_read) * sizeof(int16_t));
        }
    } else {
        h_raw = new float[raw_sample_count];
        if (lead_samples > 0) {
            reader.read_at(h_raw, raw_offset - lead_samples, lead_samples);
        }
        n_read = reader.read_at(h_raw + lead_samples, raw_offset, total_samples);
        if (n_read < total_samples) {
            memset(h_raw + lead_samples + n_read, 0,
                   (total_samples - n_read) * sizeof(float));
        }
        tail_read = reader.read_at(
            h_raw + lead_samples + total_samples,
            raw_offset + total_samples,
            tail_samples);
        if (tail_read < tail_samples) {
            memset(h_raw + lead_samples + total_samples + tail_read, 0,
                   (tail_samples - tail_read) * sizeof(float));
        }
    }

    if (n_read < spf) {
        delete[] h_raw_s16;
        delete[] h_raw;
        return 0;
    }
    int fields_loaded = (int)(n_read / spf);
    if (fields_loaded > num_fields) fields_loaded = num_fields;
    if (fields_loaded == 0) {
        delete[] h_raw_s16;
        delete[] h_raw;
        return 0;
    }
    const int demod_fields_loaded = fields_loaded;

    // Upload contiguous raw to GPU. PCM16 uses half the PCIe payload, then an
    // exact integer-to-FP32 kernel feeds the same d_raw signal buffer.
    cudaError_t raw_upload_status;
    if (h_raw_s16 != nullptr) {
        raw_upload_status = cudaMemcpy(
            d_raw_s16, h_raw_s16, raw_sample_count * sizeof(int16_t), cudaMemcpyHostToDevice);
        if (raw_upload_status == cudaSuccess
            && !cuda_fast_convert_s16_to_float(
                static_cast<const int16_t*>(d_raw_s16),
                static_cast<float*>(d_raw),
                raw_sample_count)) {
            raw_upload_status = cudaPeekAtLastError();
            if (raw_upload_status == cudaSuccess) raw_upload_status = cudaErrorInvalidValue;
        }
        delete[] h_raw_s16;
        h_raw_s16 = nullptr;
    } else {
        raw_upload_status = cudaMemcpy(
            d_raw, h_raw, raw_sample_count * sizeof(float), cudaMemcpyHostToDevice);
    }
    if (raw_upload_status != cudaSuccess) {
        std::fprintf(stderr, "CUDA-fast raw upload/conversion failed: %s\n",
                     cudaGetErrorString(raw_upload_status));
        delete[] h_raw;
        return -1;
    }]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

# The managed callback reads seekable PCM16 input in bounded chunks. Overlap
# the next chunk's disk/decompression work with the current chunk's GPU tail.
# CUVHS_DISABLE_RF_PREFETCH provides an internal same-binary A/B control.
set(CUVHS_RAW_PREFETCH_DECLS [=[    int16_t* h_raw_s16 = nullptr;
    size_t n_read = 0;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_PREFETCH_DECLS}"
    CUVHS_RAW_PREFETCH_DECLS_INDEX)
if(CUVHS_RAW_PREFETCH_DECLS_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected PCM16 host declarations")
endif()
string(REPLACE
    "${CUVHS_RAW_PREFETCH_DECLS}"
    [=[    int16_t* h_raw_s16 = nullptr;
    bool h_raw_s16_is_prefetched = false;
    size_t n_read = 0;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_RAW_DIRECT_READ [=[    if (reader.callback_returns_int16()) {
        h_raw_s16 = new int16_t[raw_sample_count];
        if (lead_samples > 0) {
            reader.read_raw_at(h_raw_s16, raw_offset - lead_samples, lead_samples);
        }
        n_read = reader.read_raw_at(h_raw_s16 + lead_samples, raw_offset, total_samples);
        if (n_read < total_samples) {
            memset(h_raw_s16 + lead_samples + n_read, 0,
                   (total_samples - n_read) * sizeof(int16_t));
        }
        tail_read = reader.read_raw_at(
            h_raw_s16 + lead_samples + total_samples,
            raw_offset + total_samples,
            tail_samples);
        if (tail_read < tail_samples) {
            memset(h_raw_s16 + lead_samples + total_samples + tail_read, 0,
                   (tail_samples - tail_read) * sizeof(int16_t));
        }
    } else {]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_DIRECT_READ}"
    CUVHS_RAW_DIRECT_READ_INDEX)
if(CUVHS_RAW_DIRECT_READ_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected PCM16 direct-read block")
endif()
string(REPLACE
    "${CUVHS_RAW_DIRECT_READ}"
    [=[    if (reader.callback_returns_int16()) {
        if (prefetch_valid
            && prefetch_raw_offset == raw_offset
            && prefetch_num_fields >= num_fields
            && prefetch_lead_samples == lead_samples
            && prefetch_total_samples >= total_samples
            && prefetch_tail_samples == tail_samples) {
            if (raw_prefetch_thread.joinable()) raw_prefetch_thread.join();
            h_raw_s16 = h_prefetch_raw_s16;
            h_raw_s16_is_prefetched = true;
            n_read = std::min(prefetch_n_read, total_samples);
            if (prefetch_total_samples == total_samples) {
                tail_read = prefetch_tail_read;
            } else if (prefetch_n_read > total_samples) {
                tail_read = std::min(
                    prefetch_n_read - total_samples,
                    tail_samples);
            }
            prefetch_valid = false;
        } else {
            stop_raw_prefetch();
            h_raw_s16 = new int16_t[raw_sample_count];
            if (lead_samples > 0) {
                reader.read_raw_at(h_raw_s16, raw_offset - lead_samples, lead_samples);
            }
            n_read = reader.read_raw_at(h_raw_s16 + lead_samples, raw_offset, total_samples);
            if (n_read < total_samples) {
                memset(h_raw_s16 + lead_samples + n_read, 0,
                       (total_samples - n_read) * sizeof(int16_t));
            }
            tail_read = reader.read_raw_at(
                h_raw_s16 + lead_samples + total_samples,
                raw_offset + total_samples,
                tail_samples);
            if (tail_read < tail_samples) {
                memset(h_raw_s16 + lead_samples + total_samples + tail_read, 0,
                       (tail_samples - tail_read) * sizeof(int16_t));
            }
        }
    } else {]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_RAW_DELETE_ON_EARLY_RETURN [=[        delete[] h_raw_s16;
        delete[] h_raw;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_DELETE_ON_EARLY_RETURN}"
    CUVHS_RAW_DELETE_ON_EARLY_RETURN_INDEX)
if(CUVHS_RAW_DELETE_ON_EARLY_RETURN_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected early raw-buffer cleanup")
endif()
string(REPLACE
    "${CUVHS_RAW_DELETE_ON_EARLY_RETURN}"
    [=[        if (!h_raw_s16_is_prefetched) delete[] h_raw_s16;
        delete[] h_raw;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_RAW_DELETE_AFTER_UPLOAD [=[        delete[] h_raw_s16;
        h_raw_s16 = nullptr;]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_DELETE_AFTER_UPLOAD}"
    CUVHS_RAW_DELETE_AFTER_UPLOAD_INDEX)
if(CUVHS_RAW_DELETE_AFTER_UPLOAD_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected uploaded raw-buffer cleanup")
endif()
string(REPLACE
    "${CUVHS_RAW_DELETE_AFTER_UPLOAD}"
    [=[        if (!h_raw_s16_is_prefetched) delete[] h_raw_s16;
        h_raw_s16 = nullptr;]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_HALF_RATE_READ_ENTRY [=[    size_t tail_read = 0;

    if (reader.callback_returns_int16()) {]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_HALF_RATE_READ_ENTRY}"
    CUVHS_HALF_RATE_READ_ENTRY_INDEX)
if(CUVHS_HALF_RATE_READ_ENTRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected GPU half-rate read insertion point")
endif()
string(REPLACE
    "${CUVHS_HALF_RATE_READ_ENTRY}"
    [=[    size_t tail_read = 0;
    const bool gpu_half_rate_input = reader.device_decimation_factor() == 2;

    if (gpu_half_rate_input) {
        size_t logical_samples_read = 0;
        const bool use_half_rate_prefetch = prefetch_valid
            && prefetch_half_rate
            && prefetch_raw_offset == raw_offset
            && prefetch_num_fields >= num_fields
            && prefetch_lead_samples == lead_samples
            && prefetch_total_samples >= total_samples
            && prefetch_tail_samples == tail_samples;
        if (use_half_rate_prefetch) {
            if (raw_prefetch_thread.joinable()) raw_prefetch_thread.join();
            if (!prefetch_half_rate_read_ok
                || !cuda_fast_upload_half_rate_s16(
                    h_half_rate_raw_s16,
                    raw_sample_count,
                    static_cast<int16_t*>(d_raw_s16),
                    static_cast<float*>(d_raw))) {
                return -1;
            }
            logical_samples_read = std::min(
                prefetch_half_rate_logical_samples_read,
                raw_sample_count);
            prefetch_valid = false;
            prefetch_half_rate = false;
            prefetch_half_rate_read_ok = false;
        } else {
            stop_raw_prefetch();
            if (!cuda_fast_read_upload_half_rate(
                    reader,
                    raw_offset - lead_samples,
                    raw_sample_count,
                    static_cast<int16_t*>(d_raw_s16),
                    static_cast<float*>(d_raw_source_f32),
                    static_cast<float*>(d_raw),
                    h_half_rate_raw_s16,
                    h_half_rate_raw_f32,
                    &logical_samples_read)) {
                return -1;
            }
        }
        const size_t available = raw_offset < reader.total_samples()
            ? reader.total_samples() - raw_offset
            : 0;
        n_read = std::min(total_samples, available);
        tail_read = logical_samples_read > lead_samples + n_read
            ? std::min(tail_samples, logical_samples_read - lead_samples - n_read)
            : 0;
    } else if (reader.callback_returns_int16()) {]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_HALF_RATE_UPLOAD_ENTRY [=[    cudaError_t raw_upload_status;
    if (h_raw_s16 != nullptr) {]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_HALF_RATE_UPLOAD_ENTRY}"
    CUVHS_HALF_RATE_UPLOAD_ENTRY_INDEX)
if(CUVHS_HALF_RATE_UPLOAD_ENTRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected GPU half-rate upload insertion point")
endif()
string(REPLACE
    "${CUVHS_HALF_RATE_UPLOAD_ENTRY}"
    [=[    cudaError_t raw_upload_status = cudaSuccess;
    if (gpu_half_rate_input) {
        // The native-rate RF was uploaded and decimated directly into d_raw.
    } else if (h_raw_s16 != nullptr) {]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_PROCESS_CHUNK_ENTRY
    "int Pipeline::process_chunk(size_t raw_offset, int num_fields, size_t& next_raw_offset) {")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_PROCESS_CHUNK_ENTRY}"
    CUVHS_RAW_PREFETCH_ENTRY_INDEX)
if(CUVHS_RAW_PREFETCH_ENTRY_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected prefetch insertion point")
endif()
string(REPLACE
    "${CUVHS_PROCESS_CHUNK_ENTRY}"
    [=[void Pipeline::stop_raw_prefetch() {
    if (raw_prefetch_thread.joinable()) raw_prefetch_thread.join();
    prefetch_half_rate = false;
    prefetch_half_rate_read_ok = false;
    prefetch_valid = false;
}

void Pipeline::start_raw_prefetch(size_t raw_offset, int num_fields) {
    stop_raw_prefetch();
    if (!reader.callback_returns_int16()
        || num_fields <= 0
        || env_flag_enabled("CUVHS_DISABLE_RF_PREFETCH")) {
        return;
    }

    const size_t spf = fmt.samples_per_field;
    const size_t spf_padded = spf + FIELD_MARGIN_LINES * fmt.samples_per_line;
    const size_t lead_samples = std::min(
        raw_offset,
        static_cast<size_t>(FM_DEMOD_OVERLAP_SAMPLES));
    const size_t total_samples = static_cast<size_t>(num_fields) * spf_padded;
    const size_t tail_samples = static_cast<size_t>(FM_DEMOD_OVERLAP_SAMPLES);
    const size_t raw_sample_count = lead_samples + total_samples + tail_samples;

    prefetch_raw_offset = raw_offset;
    prefetch_num_fields = num_fields;
    prefetch_lead_samples = lead_samples;
    prefetch_total_samples = total_samples;
    prefetch_tail_samples = tail_samples;
    prefetch_n_read = 0;
    prefetch_tail_read = 0;
    prefetch_half_rate_logical_samples_read = 0;
    prefetch_half_rate = reader.device_decimation_factor() == 2;
    prefetch_half_rate_read_ok = false;
    prefetch_valid = true;
    if (prefetch_half_rate) {
        raw_prefetch_thread = std::thread([this, raw_sample_count]() {
            prefetch_half_rate_read_ok = cuda_fast_read_half_rate_s16(
                reader,
                prefetch_raw_offset - prefetch_lead_samples,
                raw_sample_count,
                h_half_rate_raw_s16,
                &prefetch_half_rate_logical_samples_read);
        });
        return;
    }

    if (h_prefetch_capacity_samples < raw_sample_count) {
        delete[] h_prefetch_raw_s16;
        h_prefetch_raw_s16 = new int16_t[raw_sample_count];
        h_prefetch_capacity_samples = raw_sample_count;
    }
    raw_prefetch_thread = std::thread([this]() {
        if (prefetch_lead_samples > 0) {
            reader.read_raw_at(
                h_prefetch_raw_s16,
                prefetch_raw_offset - prefetch_lead_samples,
                prefetch_lead_samples);
        }
        prefetch_n_read = reader.read_raw_at(
            h_prefetch_raw_s16 + prefetch_lead_samples,
            prefetch_raw_offset,
            prefetch_total_samples);
        if (prefetch_n_read < prefetch_total_samples) {
            memset(
                h_prefetch_raw_s16 + prefetch_lead_samples + prefetch_n_read,
                0,
                (prefetch_total_samples - prefetch_n_read) * sizeof(int16_t));
        }
        prefetch_tail_read = reader.read_raw_at(
            h_prefetch_raw_s16 + prefetch_lead_samples + prefetch_total_samples,
            prefetch_raw_offset + prefetch_total_samples,
            prefetch_tail_samples);
        if (prefetch_tail_read < prefetch_tail_samples) {
            memset(
                h_prefetch_raw_s16 + prefetch_lead_samples + prefetch_total_samples
                    + prefetch_tail_read,
                0,
                (prefetch_tail_samples - prefetch_tail_read) * sizeof(int16_t));
        }
    });
}

int Pipeline::process_chunk(size_t raw_offset, int num_fields, size_t& next_raw_offset) {]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_RAW_READ_COMPLETE "    if (n_read < spf) {")
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_RAW_READ_COMPLETE}"
    CUVHS_RAW_READ_COMPLETE_INDEX)
if(CUVHS_RAW_READ_COMPLETE_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected raw-read completion point")
endif()
string(REPLACE
    "${CUVHS_RAW_READ_COMPLETE}"
    [=[    stage_mark("raw-read");
    if (n_read < spf) {]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")

set(CUVHS_NEXT_RAW_OFFSET_BLOCK [=[    } else {
        next_raw_offset = raw_offset + predicted_next_field; // Fallback
    }

    // --- REMOVED delete[] h_k3_debug; ---]=])
string(FIND
    "${CUVHS_PIPELINE_SOURCE}"
    "${CUVHS_NEXT_RAW_OFFSET_BLOCK}"
    CUVHS_NEXT_RAW_OFFSET_BLOCK_INDEX)
if(CUVHS_NEXT_RAW_OFFSET_BLOCK_INDEX EQUAL -1)
    message(FATAL_ERROR
        "Pinned cuVHS pipeline no longer has the expected next-offset block")
endif()
string(REPLACE
    "${CUVHS_NEXT_RAW_OFFSET_BLOCK}"
    [=[    } else {
        next_raw_offset = raw_offset + predicted_next_field; // Fallback
    }

    const bool output_likely_complete = maximum_output_fields > 0
        && static_cast<unsigned int>(writer.fields_written() + fields_loaded)
            >= maximum_output_fields;
    if (!output_likely_complete && num_fields == batch_size) {
        start_raw_prefetch(next_raw_offset, batch_size);
    }

    // --- REMOVED delete[] h_k3_debug; ---]=]
    CUVHS_PIPELINE_SOURCE
    "${CUVHS_PIPELINE_SOURCE}")
