#include "vhsdecode_ipp_internal.h"

#if defined(VHSDECODE_IPP_MAC_LEGACY)
#  include <ippversion.h>
#endif

#include <algorithm>
#include <cstring>
#include <mutex>

namespace {

std::once_flag g_ipp_init_once;
int32_t g_ipp_init_status = ippStsNoErr;
int32_t g_bridge_init_status = VHSDECODE_IPP_STATUS_INTERNAL_ERROR;
uint64_t g_cpu_features = 0;
uint64_t g_enabled_cpu_features = 0;

static_assert(sizeof(vhsdecode_ipp_runtime_info_v1) == 240);

void initialize_ipp() noexcept
{
    g_ipp_init_status = static_cast<int32_t>(ippInit());
    // IPP reports a positive warning for a non-Intel x86 processor after the
    // dispatcher has initialized. Keep validating the actual ISA mask instead
    // of turning the vendor warning into a bridge failure.
    if (g_ipp_init_status == ippStsNotSupportedCpu) {
        g_bridge_init_status = VHSDECODE_IPP_STATUS_UNSUPPORTED_CPU;
        return;
    }
    if (g_ipp_init_status != ippStsNoErr &&
        g_ipp_init_status != ippStsNonIntelCpu) {
        g_bridge_init_status = g_ipp_init_status;
        return;
    }

    Ipp64u features = 0;
    const IppStatus feature_status = ippGetCpuFeatures(&features, nullptr);
    // The feature query uses the same non-Intel warning while still returning
    // the detected mask. SSE4.2 remains the bridge's minimum execution level.
    if (feature_status == ippStsNotSupportedCpu) {
        g_bridge_init_status = VHSDECODE_IPP_STATUS_UNSUPPORTED_CPU;
        return;
    }
    if (feature_status != ippStsNoErr &&
        feature_status != ippStsNonIntelCpu) {
        g_bridge_init_status = static_cast<int32_t>(feature_status);
        return;
    }
    if ((features & static_cast<Ipp64u>(ippCPUID_SSE42)) == 0) {
        g_bridge_init_status = VHSDECODE_IPP_STATUS_UNSUPPORTED_CPU;
        return;
    }

    g_cpu_features = static_cast<uint64_t>(features);
    g_enabled_cpu_features = static_cast<uint64_t>(ippGetEnabledCpuFeatures());
    g_bridge_init_status = VHSDECODE_IPP_STATUS_OK;
}

template <size_t N>
void copy_string(char (&destination)[N], const char* source) noexcept
{
    destination[0] = '\0';
    if (source == nullptr) {
        return;
    }

    const size_t copy_length = (std::min)(std::strlen(source), N - 1);
    std::memcpy(destination, source, copy_length);
    destination[copy_length] = '\0';
}

} // namespace

namespace vhsdecode_ipp_detail {

int32_t ensure_ipp_initialized() noexcept
{
    try {
        std::call_once(g_ipp_init_once, initialize_ipp);
        return g_bridge_init_status;
    }
    catch (...) {
        return VHSDECODE_IPP_STATUS_INTERNAL_ERROR;
    }
}

} // namespace vhsdecode_ipp_detail

using vhsdecode_ipp_detail::ensure_ipp_initialized;

uint32_t VHSDECODE_IPP_CALL vhsdecode_ipp_get_abi_version(void)
{
    return VHSDECODE_IPP_ABI_VERSION;
}

int32_t VHSDECODE_IPP_CALL
vhsdecode_ipp_get_runtime_info(vhsdecode_ipp_runtime_info_v1* info)
{
    if (info == nullptr) {
        return VHSDECODE_IPP_STATUS_NULL_POINTER;
    }
    if (info->struct_size < sizeof(vhsdecode_ipp_runtime_info_v1)) {
        return VHSDECODE_IPP_STATUS_BUFFER_TOO_SMALL;
    }

    const int32_t initialization_status = ensure_ipp_initialized();
    vhsdecode_ipp_runtime_info_v1 result{};
    result.struct_size = sizeof(result);
    result.abi_version = VHSDECODE_IPP_ABI_VERSION;
    result.ipp_init_status = g_ipp_init_status;
    result.cpu_features = g_cpu_features;
    result.enabled_cpu_features = g_enabled_cpu_features;

    if (initialization_status == VHSDECODE_IPP_STATUS_OK) {
        const IppLibraryVersion* version = ippsGetLibVersion();
        if (version != nullptr) {
            result.ipp_major = version->major;
            result.ipp_minor = version->minor;
#if defined(VHSDECODE_IPP_MAC_LEGACY)
            result.ipp_update = IPP_VERSION_UPDATE;
#else
            result.ipp_update = version->patch;
#endif
            result.ipp_build = version->build;
            copy_string(result.ipp_name, version->Name);
            copy_string(result.ipp_version, version->Version);
            copy_string(result.ipp_build_date, version->BuildDate);
            copy_string(result.ipp_target_cpu, version->targetCpu);
        }
    }

    *info = result;
    return initialization_status;
}

const char* VHSDECODE_IPP_CALL vhsdecode_ipp_status_string(int32_t status)
{
    switch (status) {
    case VHSDECODE_IPP_STATUS_OK:
        return "No error";
    case VHSDECODE_IPP_STATUS_NULL_POINTER:
        return "Bridge received a null pointer";
    case VHSDECODE_IPP_STATUS_INVALID_ARGUMENT:
        return "Bridge received an invalid argument";
    case VHSDECODE_IPP_STATUS_UNSUPPORTED_LENGTH:
        return "FFT length is not a supported power of two";
    case VHSDECODE_IPP_STATUS_BUFFER_TOO_SMALL:
        return "Caller-provided buffer or structure is too small";
    case VHSDECODE_IPP_STATUS_OUT_OF_MEMORY:
        return "Native memory allocation failed";
    case VHSDECODE_IPP_STATUS_INTERNAL_ERROR:
        return "Unexpected native bridge failure";
    case VHSDECODE_IPP_STATUS_UNSUPPORTED_CPU:
        return "CPU does not provide the required SSE4.2 support";
    default: {
        const char* description = ippGetStatusString(static_cast<IppStatus>(status));
        return description != nullptr ? description : "Unknown status code";
    }
    }
}
