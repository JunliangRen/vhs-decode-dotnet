#pragma once

#include "cuda_fast_tbc_file_output.h"
#include "cuda_preview_output.h"

#include <memory>

// Statically binds cuVHS pipeline output to host TBC files or device preview.
struct TBCWriter {
    ~TBCWriter();

    bool open(const std::string& output_base, const VideoFormat& fmt, bool overwrite);
    bool open_preview(
        const VideoFormat& fmt,
        const CudaPreviewOutputSettings& settings);
    void close();

    bool write_luma_field(const uint16_t* data) { return file_output.write_luma_field(data); }
    bool write_chroma_field(const uint16_t* data) { return file_output.write_chroma_field(data); }
    void add_dropout(int line, int start_x, int end_x) {
        file_output.add_dropout(line, start_x, end_x);
    }
    void set_first_field(bool is_first) { file_output.set_first_field(is_first); }
    void set_field_phase_id(int phase_id) { file_output.set_field_phase_id(phase_id); }
    void set_file_loc(size_t file_loc) { file_output.set_file_loc(file_loc); }
    void finish_field() { file_output.finish_field(); }
    bool write_json() { return preview_output != nullptr || file_output.write_json(); }
    bool finalize();

    bool accepts_device_fields() const { return preview_output != nullptr; }
    bool write_preview_device_fields(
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
        int fields);
    bool output_complete() const;
    uint32_t preview_frames_encoded() const;
    uint32_t preview_fields_scanned() const;
    uint64_t preview_encoded_bytes() const;
    const std::string& preview_error() const;

    int fields_written() const {
        return preview_output != nullptr
            ? static_cast<int>(preview_output->frames_encoded())
            : file_output.fields_written();
    }

private:
    CudaFastTbcFileOutput file_output;
    std::unique_ptr<CudaPreviewOutput> preview_output;
};
