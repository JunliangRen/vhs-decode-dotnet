#include "cuda_fast_file_decode.h"

#include "cancellation_latch.h"
#include "cuda_fast_bridge.h"
#include "gpu/device.h"
#include "io/raw_reader.h"
#include "io/tbc_writer.h"
#include "pipeline/pipeline.h"

#include <chrono>
#include <cmath>
#include <exception>
#include <limits>
#include <new>

namespace vhsdecode::cuda_fast::detail {
namespace {

struct FileReadContext {
    const vhsdecode_cuda_fast_config_v1& config;
    CancellationLatch cancellation;
};

bool cancellation_requested(FileReadContext& context) {
    if (context.config.cancel_callback == nullptr) {
        return context.cancellation.requested();
    }
    return context.cancellation.poll([&context]() {
        return context.config.cancel_callback(context.config.user_data) != 0;
    });
}

size_t read_samples(
    void* user_data,
    void* destination,
    uint64_t sample_offset,
    size_t sample_count) {
    auto& context = *static_cast<FileReadContext*>(user_data);
    if (cancellation_requested(context)) {
        return 0;
    }
    return context.config.read_callback(
        context.config.user_data,
        destination,
        sample_offset,
        sample_count);
}

}  // namespace

int32_t run_file_decode(
    const vhsdecode_cuda_fast_config_v1& config,
    vhsdecode_cuda_fast_result_v1& result) {
    const bool decode_rate_matches_decimation =
        (config.device_decimation_factor == 1
            && (std::abs(config.sample_rate_mhz - 40.0) <= 0.0000005
                || std::abs(config.sample_rate_mhz - 20.0) <= 0.0000005))
        || (config.device_decimation_factor == 2
            && std::abs(config.sample_rate_mhz - 20.0) <= 0.0000005);
    if (config.read_callback == nullptr
        || config.output_base_utf8 == nullptr
        || config.output_base_utf8[0] == '\0'
        || config.total_samples == 0
        || config.total_samples > std::numeric_limits<size_t>::max()
        || config.input_sample_format > VHSDECODE_CUDA_FAST_INPUT_INT16
        || (config.device_decimation_factor != 1
            && config.device_decimation_factor != 2)
        || !std::isfinite(config.sample_rate_mhz)
        || config.sample_rate_mhz < 8.0
        || config.sample_rate_mhz > 100.0
        || !decode_rate_matches_decimation) {
        return fail(
            VHSDECODE_CUDA_FAST_STATUS_INVALID_ARGUMENT,
            "CUDA-fast configuration contained an invalid callback, path, sample count, decode rate, or decimation factor.");
    }

    try {
        FileReadContext read_context{config};
        if (cancellation_requested(read_context)) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_CANCELLED,
                "CUDA-fast decode was cancelled before startup.");
        }

        GPUDevice device;
        if (!device.init(config.device_id)) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_CUDA_UNAVAILABLE,
                "No usable CUDA device was found.");
        }
        if (!device_is_supported(device)) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_CUDA_UNAVAILABLE,
                "CUDA-fast requires NVIDIA compute capability 7.5 or newer.");
        }
        device.print_info();

        const VideoFormat format(
            map_profile(config.profile),
            config.sample_rate_mhz,
            map_tape_speed(config.tape_speed));
        RawReader reader;
        if (!reader.open_callback(
                read_samples,
                &read_context,
                static_cast<size_t>(config.total_samples),
                config.input_sample_format == VHSDECODE_CUDA_FAST_INPUT_INT16
                    ? RawReaderCallbackFormat::Int16
                    : RawReaderCallbackFormat::Float32)) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_INPUT_ERROR,
                "CUDA-fast could not initialize its managed RF reader.");
        }
        if (!reader.set_device_decimation_factor(
                static_cast<int>(config.device_decimation_factor))) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_INPUT_ERROR,
                "CUDA-fast could not configure its RF decimation factor.");
        }

        TBCWriter writer;
        if (!writer.open(
                config.output_base_utf8,
                format,
                config.overwrite != 0)) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_OUTPUT_ERROR,
                "CUDA-fast could not open its TBC output files.");
        }

        const auto started = std::chrono::steady_clock::now();
        bool decoded = false;
        {
            Pipeline pipeline(
                device,
                format,
                reader,
                writer,
                config.maximum_output_fields);
            decoded = pipeline.run();
        }
        const auto completed = std::chrono::steady_clock::now();
        writer.close();

        // A managed read can observe cancellation after its entry poll and
        // return a short read. Refresh the external token after the pipeline
        // has joined its prefetch worker before classifying that failure.
        if (cancellation_requested(read_context)) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_CANCELLED,
                "CUDA-fast decode was cancelled.");
        }
        if (!decoded) {
            return fail(
                VHSDECODE_CUDA_FAST_STATUS_DECODE_ERROR,
                "The CUDA-fast full signal pipeline did not complete.");
        }

        result.fields_written = static_cast<uint32_t>(writer.fields_written());
        result.output_line_length = static_cast<uint32_t>(format.output_line_len);
        result.output_field_lines = static_cast<uint32_t>(format.output_field_lines);
        result.elapsed_seconds =
            std::chrono::duration<double>(completed - started).count();
        clear_error();
        return VHSDECODE_CUDA_FAST_STATUS_OK;
    } catch (const std::bad_alloc&) {
        return fail(
            VHSDECODE_CUDA_FAST_STATUS_INTERNAL_ERROR,
            "CUDA-fast ran out of host memory.");
    } catch (const std::exception& error) {
        return fail(VHSDECODE_CUDA_FAST_STATUS_INTERNAL_ERROR, error.what());
    } catch (...) {
        return fail(
            VHSDECODE_CUDA_FAST_STATUS_INTERNAL_ERROR,
            "Unknown exception in the CUDA-fast full signal pipeline.");
    }
}

}  // namespace vhsdecode::cuda_fast::detail
