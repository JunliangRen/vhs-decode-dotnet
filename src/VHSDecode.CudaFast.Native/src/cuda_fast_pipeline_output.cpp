#include "io/tbc_writer.h"

TBCWriter::~TBCWriter() {
    close();
}

bool TBCWriter::open(
    const std::string& output_base,
    const VideoFormat& format,
    bool overwrite) {
    close();
    return file_output.open(output_base, format, overwrite);
}

bool TBCWriter::open_preview(
    const VideoFormat& format,
    const CudaPreviewOutputSettings& settings) {
    if (file_output.is_open()) {
        return false;
    }
    file_output.reset_fields();
    if (preview_output == nullptr) {
        preview_output = std::make_unique<CudaPreviewOutput>();
    }
    if (!preview_output->open(format, settings)) {
        return false;
    }
    return true;
}

void TBCWriter::close() {
    if (preview_output != nullptr) {
        preview_output->close();
        preview_output.reset();
    }
    file_output.close();
}

bool TBCWriter::finalize() {
    if (preview_output != nullptr) {
        return preview_output->finalize();
    }
    return file_output.finalize();
}

bool TBCWriter::write_preview_device_fields(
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
    int fields) {
    return preview_output != nullptr
        && preview_output->write_device_fields(
            d_luma,
            d_chroma,
            d_dropout_lines,
            d_dropout_starts,
            d_dropout_ends,
            d_dropout_counts,
            host_is_first_field,
            host_field_offsets,
            host_field_phase_ids,
            raw_offset,
            fields);
}

bool TBCWriter::output_complete() const {
    return preview_output != nullptr && preview_output->complete();
}

uint32_t TBCWriter::preview_frames_encoded() const {
    return preview_output != nullptr ? preview_output->frames_encoded() : 0;
}

uint32_t TBCWriter::preview_fields_scanned() const {
    return preview_output != nullptr ? preview_output->fields_scanned() : 0;
}

uint64_t TBCWriter::preview_encoded_bytes() const {
    return preview_output != nullptr ? preview_output->encoded_bytes() : 0;
}

const std::string& TBCWriter::preview_error() const {
    static const std::string empty;
    return preview_output != nullptr ? preview_output->error() : empty;
}
