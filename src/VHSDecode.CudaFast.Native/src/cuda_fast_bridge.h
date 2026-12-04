#pragma once

#include "format/video_format.h"

#include <cstdint>

struct GPUDevice;

namespace vhsdecode::cuda_fast::detail {

int32_t fail(int32_t status, const char* message);
void clear_error();
VideoProfile map_profile(uint32_t profile);
TapeSpeed map_tape_speed(uint32_t speed);
bool device_is_supported(const GPUDevice& device);

}  // namespace vhsdecode::cuda_fast::detail
