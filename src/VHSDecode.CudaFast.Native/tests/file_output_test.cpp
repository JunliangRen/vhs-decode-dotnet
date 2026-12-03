#include "cuda_fast_tbc_file_output.h"

#include <chrono>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <stdexcept>
#include <string>
#include <vector>

namespace {

namespace fs = std::filesystem;

void require(bool condition, const char* message) {
    if (!condition) {
        throw std::runtime_error(message);
    }
}

class TestDirectory {
public:
    TestDirectory()
        : path_(fs::current_path() / ("cuda-fast-file-test-"
              + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()))) {
        require(fs::create_directory(path_), "Could not create the test output directory.");
    }

    ~TestDirectory() {
        std::error_code ignored;
        fs::remove_all(path_, ignored);
    }

    const fs::path& path() const { return path_; }

private:
    fs::path path_;
};

std::string read_text(const fs::path& path) {
    std::ifstream input(path, std::ios::binary);
    require(input.is_open(), "Could not read output.");
    return {std::istreambuf_iterator<char>(input), {}};
}

void require_plane(
    const fs::path& path,
    const std::vector<uint16_t>& first,
    const std::vector<uint16_t>& second) {
    const std::string actual = read_text(path);
    const size_t first_size = first.size() * sizeof(uint16_t);
    const size_t second_size = second.size() * sizeof(uint16_t);
    require(actual.size() == first_size + second_size, "Unexpected TBC plane byte count.");
    require(actual.compare(0, first_size, reinterpret_cast<const char*>(first.data()), first_size) == 0,
        "First field's samples were changed.");
    require(actual.compare(first_size, second_size, reinterpret_cast<const char*>(second.data()),
            second_size) == 0,
        "Second field's samples were changed.");
}

void test_tbc_planes_and_metadata(const fs::path& directory) {
    const fs::path base = directory / fs::u8path(u8"tbc-測試");
    const fs::path luma_path = fs::u8path(base.u8string() + ".tbc");
    const fs::path chroma_path = fs::u8path(base.u8string() + "_chroma.tbc");
    const fs::path json_path = fs::u8path(base.u8string() + ".tbc.json");
    const fs::path temp_json = fs::u8path(json_path.u8string() + ".tmp");
    const VideoFormat format(VideoProfile::PAL_625_50_VHS, 20.0);
    const auto samples = static_cast<size_t>(format.output_line_len)
        * static_cast<size_t>(format.output_field_lines);
    std::vector<uint16_t> first(samples, 0x1234);
    std::vector<uint16_t> second(samples, 0xABCD);

    CudaFastTbcFileOutput output;
    require(!output.is_open() && !output.write_luma_field(first.data())
            && !output.write_chroma_field(first.data()),
        "A closed writer accepted a plane.");
    require(output.open(base.u8string(), format, false) && output.is_open(),
        "Could not open Unicode TBC output.");
    require(output.write_luma_field(first.data()) && output.write_chroma_field(second.data()),
        "Could not write the first field.");
    output.set_field_phase_id(3);
    output.set_file_loc(172);
    output.add_dropout(11, 10, 15);
    output.finish_field();
    require(output.fields_written() == 1 && output.write_json(),
        "Could not checkpoint the first field's metadata.");
    require(read_text(json_path).find("\"numberOfSequentialFields\": 1") != std::string::npos,
        "Checkpoint omitted the first field.");
    require(output.write_luma_field(second.data()) && output.write_chroma_field(first.data()),
        "Could not write the second field.");
    output.set_first_field(false);
    output.set_file_loc(8512);
    output.finish_field();
    require(output.fields_written() == 2 && output.finalize(), "Could not finalize TBC output.");
    output.close();
    require(!output.is_open() && output.fields_written() == 2,
        "Closing the TBC files changed the completed result.");
    require_plane(luma_path, first, second);
    require_plane(chroma_path, second, first);
    require(!fs::exists(temp_json), "Metadata replacement left a temporary file.");
    const std::string json = read_text(json_path);
    for (const std::string& entry : {
             std::string("\"system\": \"PAL\""), std::string("\"numberOfSequentialFields\": 2"),
             "\"fieldWidth\": " + std::to_string(format.output_line_len),
             "\"fieldHeight\": " + std::to_string(format.output_field_lines),
             std::string("\"isFirstField\": true,\n      \"seqNo\": 1,\n      \"fileLoc\": 172,"),
             std::string("\"isFirstField\": false,\n      \"seqNo\": 2,\n      \"fileLoc\": 8512,"),
             std::string("\"fieldPhaseID\": 3,"), std::string("\"fieldLine\": [11]"),
             std::string("\"startx\": [10]"), std::string("\"endx\": [15]")}) {
        require(json.find(entry) != std::string::npos, "Final metadata lost a field property.");
    }
    require(json.find("\"fieldPhaseID\":", json.find("\"seqNo\": 2")) == std::string::npos,
        "Field metadata carried the previous field's phase ID.");
    require(json.find("\"fieldLine\": []", json.find("\"seqNo\": 2")) != std::string::npos,
        "Field metadata carried the previous field's dropouts.");

    require(!output.open(base.u8string(), format, false), "Overwrite guard allowed existing files.");
    require_plane(luma_path, first, second);
    require(read_text(json_path) == json, "An overwrite rejection changed existing metadata.");
    require(output.open(base.u8string(), format, true) && output.fields_written() == 0,
        "An authorized reopen did not reset the field count.");
    require(output.finalize(), "Could not finalize an empty replacement.");
    output.close();
    require(fs::file_size(luma_path) == 0 && fs::file_size(chroma_path) == 0,
        "An authorized reopen did not truncate both planes.");
    require(read_text(json_path).find("\"numberOfSequentialFields\": 0") != std::string::npos,
        "An authorized reopen retained the old metadata.");
}

void test_output_failures(const fs::path& directory) {
    const VideoFormat format(VideoProfile::NTSC_525_60_VHS, 40.0);
    CudaFastTbcFileOutput output;
    const fs::path failed_base = directory / "blocked-chroma";
    const fs::path failed_chroma = directory / "blocked-chroma_chroma.tbc";
    require(fs::create_directory(failed_chroma), "Could not block the chroma output path.");
    require(!output.open(failed_base.u8string(), format, true) && !output.is_open(),
        "A failed chroma open left the luma file open.");
    require(fs::remove(failed_chroma), "Could not unblock the chroma path.");
    require(output.open(failed_base.u8string(), format, true),
        "Could not reopen file output after a failed chroma open.");

    const fs::path json_path = directory / "blocked-chroma.tbc.json";
    const fs::path temp_json_path = directory / "blocked-chroma.tbc.json.tmp";
    require(output.write_json(), "Could not write the initial checkpoint.");
    const std::string checkpoint = read_text(json_path);
    output.finish_field();
    require(fs::create_directory(temp_json_path), "Could not block the temporary JSON path.");
    require(!output.finalize(), "A failed JSON open was reported as success.");
    require(read_text(json_path) == checkpoint, "A failed checkpoint changed the published JSON.");
    require(fs::remove(temp_json_path) && fs::remove(json_path) && fs::create_directory(json_path),
        "Could not block publishing the metadata replacement.");
    require(!output.finalize(), "A failed JSON replacement was reported as success.");
    require(fs::is_directory(json_path), "Failed JSON replacement damaged the destination.");
    require(fs::remove(json_path) && output.finalize(), "Could not finalize after removing the blocker.");
    require(read_text(json_path).find("\"numberOfSequentialFields\": 1") != std::string::npos
            && !fs::exists(temp_json_path),
        "A successful retry did not publish and clean up the field checkpoint.");
    output.close();
}

}  // namespace

int main() {
    try {
        const TestDirectory temporary;
        test_tbc_planes_and_metadata(temporary.path());
        test_output_failures(temporary.path());
        std::puts("CUDA-fast file output, field metadata and failure recovery passed.");
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "%s\n", error.what());
        return 1;
    }
}
