#include "vhsdecode_cuda_fast.h"

#include <array>
#include <cstdio>
#include <filesystem>
#include <limits>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>

namespace {

struct CallbackCalls {
    int reads = 0;
    int cancels = 0;
};

size_t VHSDECODE_CUDA_FAST_CALL read_rf(
    void* user_data,
    void*,
    uint64_t,
    size_t) {
    ++static_cast<CallbackCalls*>(user_data)->reads;
    return 0;
}

int32_t VHSDECODE_CUDA_FAST_CALL cancel(void* user_data) {
    ++static_cast<CallbackCalls*>(user_data)->cancels;
    return 1;
}

void require(bool condition, const char* message) {
    if (!condition) {
        throw std::runtime_error(message);
    }
}

void expect_run_status(
    const vhsdecode_cuda_fast_config_v1* config,
    vhsdecode_cuda_fast_result_v1* result,
    int32_t status,
    const char* diagnostic) {
    require(vhsdecode_cuda_fast_run(config, result) == status, "Unexpected file run status.");
    require(std::string(vhsdecode_cuda_fast_get_last_error()).find(diagnostic) != std::string::npos,
        "Unexpected file run diagnostic.");
}

void test_file_preflight() {
    constexpr char output_base[] = "cuda-fast-file-preflight-must-not-create";
    CallbackCalls calls;
    const vhsdecode_cuda_fast_config_v1 accepted{
        sizeof(vhsdecode_cuda_fast_config_v1),
        VHSDECODE_CUDA_FAST_PROFILE_NTSC,
        VHSDECODE_CUDA_FAST_TAPE_SPEED_SP,
        0,
        40.0,
        800'000,
        output_base,
        0,
        VHSDECODE_CUDA_FAST_INPUT_INT16,
        1,
        1,
        read_rf,
        cancel,
        &calls,
    };
    vhsdecode_cuda_fast_result_v1 result{
        sizeof(vhsdecode_cuda_fast_result_v1), 11, 22, 33, 44.0};

    expect_run_status(nullptr, &result, VHSDECODE_CUDA_FAST_STATUS_NULL_POINTER, "pointer was null");
    expect_run_status(&accepted, nullptr, VHSDECODE_CUDA_FAST_STATUS_NULL_POINTER, "pointer was null");

    auto config = accepted;
    --config.struct_size;
    expect_run_status(&config, &result, VHSDECODE_CUDA_FAST_STATUS_INVALID_ARGUMENT, "ABI v6");
    --result.struct_size;
    expect_run_status(&accepted, &result, VHSDECODE_CUDA_FAST_STATUS_INVALID_ARGUMENT, "ABI v6");
    ++result.struct_size;

    const auto expect_invalid_config = [&](const vhsdecode_cuda_fast_config_v1& invalid) {
        expect_run_status(&invalid, &result, VHSDECODE_CUDA_FAST_STATUS_INVALID_ARGUMENT,
            "invalid callback, path, sample count, decode rate, or decimation factor");
    };

    config = accepted;
    config.read_callback = nullptr;
    expect_invalid_config(config);
    config = accepted;
    config.output_base_utf8 = nullptr;
    expect_invalid_config(config);
    config.output_base_utf8 = "";
    expect_invalid_config(config);
    config = accepted;
    config.total_samples = 0;
    expect_invalid_config(config);
    config = accepted;
    config.input_sample_format = 2;
    expect_invalid_config(config);
    config = accepted;
    config.device_decimation_factor = 0;
    expect_invalid_config(config);
    config.device_decimation_factor = 2;
    expect_invalid_config(config);
    config.device_decimation_factor = 3;
    expect_invalid_config(config);
    config = accepted;
    for (const double unsupported_rate : {std::numeric_limits<double>::quiet_NaN(),
             std::numeric_limits<double>::infinity(), 10.0, 20.00001, 41.0}) {
        config.sample_rate_mhz = unsupported_rate;
        expect_invalid_config(config);
    }
    require(calls.reads == 0 && calls.cancels == 0,
        "ABI and config validation must precede managed callbacks.");

    for (const auto& mode : std::array{
             std::pair{40.0, 1U}, std::pair{20.0, 1U}, std::pair{20.0, 2U}}) {
        config = accepted;
        config.sample_rate_mhz = mode.first;
        config.device_decimation_factor = mode.second;
        expect_run_status(&config, &result, VHSDECODE_CUDA_FAST_STATUS_CANCELLED,
            "cancelled before startup");
    }
    require(calls.reads == 0 && calls.cancels == 3,
        "Preflight cancellation must prevent reads and only poll once per call.");
    require(result.fields_written == 11 && result.output_line_length == 22
            && result.output_field_lines == 33 && result.elapsed_seconds == 44.0,
        "A failed run must not publish result fields.");
    for (const char* suffix : {".tbc", "_chroma.tbc", ".tbc.json"}) {
        require(!std::filesystem::exists(std::string(output_base) + suffix),
            "A failed preflight unexpectedly created an output file.");
    }

    const std::string main_diagnostic = vhsdecode_cuda_fast_get_last_error();
    bool saw_thread_diagnostic = false;
    std::thread worker([&] {
        saw_thread_diagnostic = vhsdecode_cuda_fast_run(nullptr, nullptr)
                == VHSDECODE_CUDA_FAST_STATUS_NULL_POINTER
            && std::string(vhsdecode_cuda_fast_get_last_error()).find("pointer was null")
                != std::string::npos;
    });
    worker.join();
    require(saw_thread_diagnostic && vhsdecode_cuda_fast_get_last_error() == main_diagnostic,
        "A failing call overwrote the diagnostic for a different thread.");
}

}  // namespace

int main() {
    try {
        test_file_preflight();
        std::puts("CUDA-fast file ABI validation and startup cancellation passed.");
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "%s\n", error.what());
        return 1;
    }
}
