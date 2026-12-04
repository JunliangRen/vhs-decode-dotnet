#pragma once

#include "vhsdecode_cuda_fast.h"

namespace vhsdecode::cuda_fast::detail {

int32_t run_file_decode(
    const vhsdecode_cuda_fast_config_v1& config,
    vhsdecode_cuda_fast_result_v1& result);

}  // namespace vhsdecode::cuda_fast::detail
