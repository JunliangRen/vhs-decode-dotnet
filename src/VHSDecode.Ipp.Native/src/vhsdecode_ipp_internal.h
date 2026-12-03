#ifndef VHSDECODE_IPP_INTERNAL_H
#define VHSDECODE_IPP_INTERNAL_H

#include "vhsdecode_ipp.h"

#if defined(VHSDECODE_IPP_MAC_LEGACY)
#  include <ippcore.h>
#  include <ipps.h>
#else
#  include <ipp/ippcore.h>
#  include <ipp/ipps.h>
#endif

#include <cstddef>

namespace vhsdecode_ipp_detail {

int32_t ensure_ipp_initialized() noexcept;

static_assert(sizeof(vhsdecode_ipp_complex64) == sizeof(Ipp64fc));
static_assert(alignof(vhsdecode_ipp_complex64) == alignof(Ipp64fc));
static_assert(offsetof(vhsdecode_ipp_complex64, real) == offsetof(Ipp64fc, re));
static_assert(offsetof(vhsdecode_ipp_complex64, imag) == offsetof(Ipp64fc, im));

inline const Ipp64fc* as_ipp_complex(const vhsdecode_ipp_complex64* value) noexcept
{
    return reinterpret_cast<const Ipp64fc*>(value);
}

inline Ipp64fc* as_ipp_complex(vhsdecode_ipp_complex64* value) noexcept
{
    return reinterpret_cast<Ipp64fc*>(value);
}

} // namespace vhsdecode_ipp_detail

#endif // VHSDECODE_IPP_INTERNAL_H
