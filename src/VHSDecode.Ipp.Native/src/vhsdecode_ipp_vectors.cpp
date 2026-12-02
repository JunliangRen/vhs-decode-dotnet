#include "vhsdecode_ipp_internal.h"

#if defined(VHSDECODE_IPP_MAC_LEGACY)
#  include <ippvm.h>
#else
#  include <ipp/ippvm.h>
#endif

using vhsdecode_ipp_detail::as_ipp_complex;
using vhsdecode_ipp_detail::ensure_ipp_initialized;

int32_t VHSDECODE_IPP_CALL
vhsdecode_ipp_complex64_multiply(
    const vhsdecode_ipp_complex64* lhs,
    const vhsdecode_ipp_complex64* rhs,
    vhsdecode_ipp_complex64* output,
    int32_t length)
{
    if (lhs == nullptr || rhs == nullptr || output == nullptr) {
        return VHSDECODE_IPP_STATUS_NULL_POINTER;
    }
    if (length <= 0) {
        return VHSDECODE_IPP_STATUS_INVALID_ARGUMENT;
    }

    const int32_t initialization_status = ensure_ipp_initialized();
    if (initialization_status != VHSDECODE_IPP_STATUS_OK) {
        return initialization_status;
    }
    return static_cast<int32_t>(ippsMul_64fc(
        as_ipp_complex(lhs), as_ipp_complex(rhs), as_ipp_complex(output), length));
}

int32_t VHSDECODE_IPP_CALL
vhsdecode_ipp_complex64_magnitude_phase(
    const vhsdecode_ipp_complex64* input,
    double* magnitude,
    double* phase,
    int32_t length)
{
    if (input == nullptr || (magnitude == nullptr && phase == nullptr)) {
        return VHSDECODE_IPP_STATUS_NULL_POINTER;
    }
    if (length <= 0) {
        return VHSDECODE_IPP_STATUS_INVALID_ARGUMENT;
    }

    const int32_t initialization_status = ensure_ipp_initialized();
    if (initialization_status != VHSDECODE_IPP_STATUS_OK) {
        return initialization_status;
    }
    if (magnitude != nullptr) {
        const IppStatus status = ippsMagnitude_64fc(as_ipp_complex(input), magnitude, length);
        if (status != ippStsNoErr) {
            return static_cast<int32_t>(status);
        }
    }
    if (phase != nullptr) {
        return static_cast<int32_t>(ippsPhase_64fc(as_ipp_complex(input), phase, length));
    }
    return VHSDECODE_IPP_STATUS_OK;
}

int32_t VHSDECODE_IPP_CALL
vhsdecode_ipp_atan2_64f(const double* imaginary, const double* real, double* result, int32_t length)
{
    if (imaginary == nullptr || real == nullptr || result == nullptr) {
        return VHSDECODE_IPP_STATUS_NULL_POINTER;
    }
    if (length <= 0) {
        return VHSDECODE_IPP_STATUS_INVALID_ARGUMENT;
    }
    const int32_t initialization_status = ensure_ipp_initialized();
    if (initialization_status != VHSDECODE_IPP_STATUS_OK) {
        return initialization_status;
    }
    return static_cast<int32_t>(ippsAtan2_64f_A53(imaginary, real, result, length));
}
