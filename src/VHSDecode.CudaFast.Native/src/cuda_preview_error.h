#pragma once

#include <string>
#include <utility>

namespace vhsdecode::cuda_fast::detail {

inline bool preview_fail(std::string& error, std::string message)
{
    if (error.empty()) error = std::move(message);
    return false;
}

}  // namespace vhsdecode::cuda_fast::detail
