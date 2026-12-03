#pragma once

#include "format/video_format.h"

#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <string>
#include <vector>

class CudaFastTbcFileOutput {
public:
    CudaFastTbcFileOutput() = default;
    ~CudaFastTbcFileOutput();

    CudaFastTbcFileOutput(const CudaFastTbcFileOutput&) = delete;
    CudaFastTbcFileOutput& operator=(const CudaFastTbcFileOutput&) = delete;

    bool open(const std::string& output_base, const VideoFormat& format, bool overwrite);
    void close();
    bool is_open() const { return luma_fp != nullptr || chroma_fp != nullptr; }

    bool write_luma_field(const uint16_t* data);
    bool write_chroma_field(const uint16_t* data);
    void add_dropout(int line, int start_x, int end_x);
    void set_first_field(bool is_first);
    void set_field_phase_id(int phase_id);
    void set_file_loc(size_t file_loc);
    void finish_field();
    void reset_fields();
    bool write_json();
    bool finalize();

    int fields_written() const { return field_count; }

private:
    FILE* luma_fp = nullptr;
    FILE* chroma_fp = nullptr;
    std::string json_path;
    std::string luma_path;
    std::string chroma_path;
    VideoFormat fmt = VideoFormat(VideoProfile::NTSC_525_60_VHS, 28.0);
    int field_count = 0;

    struct FieldMeta {
        bool is_first_field = true;
        int field_phase_id = 0;
        size_t file_loc = 0;
        struct Dropout { int line; int start; int end; };
        std::vector<Dropout> dropouts;
    };
    std::vector<FieldMeta> field_meta;
    FieldMeta current_field;
};
