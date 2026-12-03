#include "cuda_preview_error.h"
#include "cuda_preview_nvenc_session.h"
#include "cuda_preview_window.h"

#include <cstdio>
#include <cstdlib>
#include <initializer_list>
#include <limits>
#include <string>
#include <vector>

namespace {

using vhsdecode::cuda_fast::detail::CudaPreviewFieldAction;
using vhsdecode::cuda_fast::detail::CudaPreviewNvencSession;
using vhsdecode::cuda_fast::detail::CudaPreviewWindow;
using vhsdecode::cuda_fast::detail::preview_fail;

void check(bool condition, const char* expression, int line)
{
    if (condition) return;
    std::fprintf(stderr, "CUDA preview output test failed on line %d: %s\n", line, expression);
    std::abort();
}

#define CHECK(expression) check((expression), #expression, __LINE__)

int VHSDECODE_CUDA_FAST_CALL discard_packet(void*, const uint8_t*, size_t)
{
    return 0;
}

struct CancelProbe {
    int polls = 0;
    bool cancel = false;
};

int VHSDECODE_CUDA_FAST_CALL poll_cancel(void* context)
{
    auto& probe = *static_cast<CancelProbe*>(context);
    ++probe.polls;
    return probe.cancel ? 1 : 0;
}

CudaPreviewOutputSettings valid_settings()
{
    CudaPreviewOutputSettings settings;
    settings.width = 720;
    settings.height = 480;
    settings.frame_rate_numerator = 60'000;
    settings.frame_rate_denominator = 1'001;
    settings.gop_length = 2;
    settings.requested_frames = 2;
    settings.bitstream_callback = discard_packet;
    return settings;
}

void test_window_configuration()
{
    const auto settings = valid_settings();
    CHECK(CudaPreviewWindow::valid(settings));
    CHECK(!CudaPreviewWindow::valid({}));

    auto invalid = settings;
    invalid.width = 721;
    CHECK(!CudaPreviewWindow::valid(invalid));
    invalid = settings;
    invalid.height = 482;
    CHECK(!CudaPreviewWindow::valid(invalid));
    invalid = settings;
    invalid.frame_rate_denominator = 0;
    CHECK(!CudaPreviewWindow::valid(invalid));
    invalid = settings;
    invalid.constant_qp = 52;
    CHECK(!CudaPreviewWindow::valid(invalid));
    invalid = settings;
    invalid.gop_length = 0;
    CHECK(!CudaPreviewWindow::valid(invalid));
    invalid = settings;
    invalid.requested_frames = 0;
    CHECK(!CudaPreviewWindow::valid(invalid));
    invalid = settings;
    invalid.bitstream_callback = nullptr;
    CHECK(!CudaPreviewWindow::valid(invalid));

    CudaPreviewWindow window;
    window.reset(settings, true);
    auto next = settings;
    next.target_sample = 160;
    next.requested_frames = 8;
    next.cancel_callback = poll_cancel;
    next.user_data = &window;
    CHECK(window.can_reuse_encoder(next));

    next = settings;
    ++next.device_id;
    CHECK(!window.can_reuse_encoder(next));
    next = settings;
    next.width += 2;
    CHECK(!window.can_reuse_encoder(next));
    next = settings;
    next.height += 4;
    CHECK(!window.can_reuse_encoder(next));
    next = settings;
    ++next.frame_rate_numerator;
    CHECK(!window.can_reuse_encoder(next));
    next = settings;
    ++next.frame_rate_denominator;
    CHECK(!window.can_reuse_encoder(next));
    next = settings;
    ++next.constant_qp;
    CHECK(!window.can_reuse_encoder(next));
    next = settings;
    ++next.gop_length;
    CHECK(!window.can_reuse_encoder(next));
}

void test_window_field_selection()
{
    constexpr int field_count = 7;
    const int parity[field_count] = {1, -1, 1, 0, 0, -1, 0};
    const size_t offsets[field_count] = {4, 10, 15, 20, 30, 40, 50};
    const int phases[field_count] = {5, 6, 7, 8, 9, 10, 11};
    constexpr size_t raw_offset = 100;

    auto settings = valid_settings();
    settings.target_sample = 115;
    CudaPreviewWindow window;
    window.reset(settings, true);
    const auto scan = [&](int field) {
        return window.scan_field(parity, offsets, phases, raw_offset, field, field_count);
    };
    CHECK(scan(0).action == CudaPreviewFieldAction::Skip);  // Before target.
    CHECK(scan(1).action == CudaPreviewFieldAction::Skip);  // Invalid field.
    CHECK(window.fields_scanned == 2);
    CHECK(!window.complete());

    const auto first = scan(2);
    CHECK(first.action == CudaPreviewFieldAction::Render);
    CHECK(first.first_field);
    CHECK(first.phase_id == 7);
    CHECK(first.paired_field == 3);
    CHECK(!first.paired_first_field);
    CHECK(first.paired_phase_id == 8);

    const auto second = scan(3);
    CHECK(second.action == CudaPreviewFieldAction::Render);
    CHECK(!second.first_field);
    CHECK(second.paired_field == 2);
    CHECK(second.paired_first_field);
    CHECK(second.paired_phase_id == 7);

    const auto repeated = scan(4);
    CHECK(repeated.first_field);  // Duplicate reported parity is corrected.
    CHECK(repeated.paired_field == 6);  // Pair direction uses corrected parity.
    CHECK(repeated.paired_phase_id == 11);

    window.frames_encoded = settings.requested_frames;
    window.encoded_bytes = 31;
    CHECK(window.complete());

    settings.target_sample = 120;
    window.reset(settings, true);
    CHECK(!window.complete());
    CHECK(window.fields_scanned == 0);
    CHECK(window.frames_encoded == 0);
    CHECK(window.encoded_bytes == 0);
    const auto after_seek = window.scan_field(parity, offsets, nullptr, raw_offset, 3, field_count);
    CHECK(after_seek.action == CudaPreviewFieldAction::Render);
    CHECK(!after_seek.first_field);
    CHECK(after_seek.phase_id == 1);
    CHECK(after_seek.paired_field == 2);  // A neighboring field can precede the target.
    CHECK(after_seek.paired_first_field);
    CHECK(after_seek.paired_phase_id == 1);

    window.reset(settings, false);
    const auto no_pair = scan(6);
    CHECK(no_pair.action == CudaPreviewFieldAction::Render);
    CHECK(no_pair.paired_field == -1);
    CHECK(no_pair.paired_phase_id == 1);
    window.reset(settings, true);
    const auto unpaired_tail = scan(6);
    CHECK(unpaired_tail.paired_field == 2);  // Scan through same-parity and invalid fields.
}

void test_cancel_and_offset_order()
{
    const int parity[] = {-1, 1};
    const size_t offsets[] = {6, 9};
    const auto huge_offset = std::numeric_limits<size_t>::max();
    CancelProbe probe;
    auto settings = valid_settings();
    settings.cancel_callback = poll_cancel;
    settings.user_data = &probe;
    CudaPreviewWindow window;
    window.reset(settings, true);

    probe.cancel = true;
    CHECK(window.scan_field(parity, offsets, nullptr, huge_offset, 0, 2).action
        == CudaPreviewFieldAction::Cancelled);
    CHECK(probe.polls == 1);
    CHECK(window.fields_scanned == 1);

    probe.cancel = false;
    CHECK(window.scan_field(parity, offsets, nullptr, huge_offset, 0, 2).action
        == CudaPreviewFieldAction::Skip);
    CHECK(window.scan_field(parity, offsets, nullptr, huge_offset, 1, 2).action
        == CudaPreviewFieldAction::PositionOverflow);
    CHECK(probe.polls == 3);
    CHECK(window.fields_scanned == 3);

    const auto last_in_range = window.scan_field(parity, offsets, nullptr, huge_offset - 9, 1, 2);
    CHECK(last_in_range.action == CudaPreviewFieldAction::Render);
    CHECK(last_in_range.first_field);
}

enum class Operation { Map, Encode, Lock, Deliver, Unlock, Unmap, DestroyBits, Unregister, Destroy };
using Ops = Operation;

struct FakeEncoder {
    std::vector<Operation> operations;
    NVENCSTATUS map_status = NV_ENC_SUCCESS;
    NVENCSTATUS encode_status = NV_ENC_SUCCESS;
    NVENCSTATUS lock_status = NV_ENC_SUCCESS;
    NVENCSTATUS unlock_status = NV_ENC_SUCCESS;
    NVENCSTATUS unmap_status = NV_ENC_SUCCESS;
    bool sink_rejects = false;
    uint32_t packet_bytes = 4;
    uint64_t timestamp = 0;
    uint32_t flags = 0;
    uint32_t pitch = 0;
    uint8_t packet[4] = {0x00, 0x00, 0x01, 0x65};
    int registration = 0;
    int mapping = 0;
    int bits = 0;

    static FakeEncoder& from(void* context)
    {
        return *static_cast<FakeEncoder*>(context);
    }

    static NVENCSTATUS NVENCAPI map(void* context, NV_ENC_MAP_INPUT_RESOURCE* params)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Map);
        CHECK(params->registeredResource == &self.registration);
        params->mappedResource = &self.mapping;
        params->mappedBufferFmt = NV_ENC_BUFFER_FORMAT_NV12;
        return self.map_status;
    }

    static NVENCSTATUS NVENCAPI encode(void* context, NV_ENC_PIC_PARAMS* params)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Encode);
        CHECK(params->inputBuffer == &self.mapping);
        CHECK(params->outputBitstream == &self.bits);
        CHECK(params->bufferFmt == NV_ENC_BUFFER_FORMAT_NV12);
        CHECK(params->inputWidth == 720 && params->inputHeight == 480);
        CHECK(params->inputDuration == 1);
        self.timestamp = params->inputTimeStamp;
        self.flags = params->encodePicFlags;
        self.pitch = params->inputPitch;
        return self.encode_status;
    }

    static NVENCSTATUS NVENCAPI lock(void* context, NV_ENC_LOCK_BITSTREAM* params)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Lock);
        CHECK(params->outputBitstream == &self.bits);
        CHECK(params->doNotWait == 0);
        params->bitstreamSizeInBytes = self.packet_bytes;
        params->bitstreamBufferPtr = self.packet;
        return self.lock_status;
    }

    static int VHSDECODE_CUDA_FAST_CALL deliver(void* context, const uint8_t* bytes, size_t count)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Deliver);
        CHECK(bytes == self.packet);
        CHECK(count == self.packet_bytes);
        return self.sink_rejects ? 1 : 0;
    }

    static NVENCSTATUS NVENCAPI unlock(void* context, NV_ENC_OUTPUT_PTR bitstream)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Unlock);
        CHECK(bitstream == &self.bits);
        return self.unlock_status;
    }

    static NVENCSTATUS NVENCAPI unmap(void* context, NV_ENC_INPUT_PTR input)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Unmap);
        CHECK(input == &self.mapping);
        return self.unmap_status;
    }

    static NVENCSTATUS NVENCAPI destroy_bits(void* context, NV_ENC_OUTPUT_PTR bitstream)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::DestroyBits);
        CHECK(bitstream == &self.bits);
        return NV_ENC_SUCCESS;
    }

    static NVENCSTATUS NVENCAPI unregister(void* context, NV_ENC_REGISTERED_PTR input)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Unregister);
        CHECK(input == &self.registration);
        return NV_ENC_SUCCESS;
    }

    static NVENCSTATUS NVENCAPI destroy(void* context)
    {
        auto& self = from(context);
        self.operations.push_back(Ops::Destroy);
        return NV_ENC_SUCCESS;
    }

    CudaPreviewNvencSession session()
    {
        CudaPreviewNvencSession state;
        state.encoder = this;
        state.registered_input = &registration;
        state.bitstream = &bits;
        state.api.nvEncMapInputResource = map;
        state.api.nvEncEncodePicture = encode;
        state.api.nvEncLockBitstream = lock;
        state.api.nvEncUnlockBitstream = unlock;
        state.api.nvEncUnmapInputResource = unmap;
        state.api.nvEncDestroyBitstreamBuffer = destroy_bits;
        state.api.nvEncUnregisterResource = unregister;
        state.api.nvEncDestroyEncoder = destroy;
        return state;
    }

    void expect(std::initializer_list<Operation> expected)
    {
        CHECK(operations == std::vector<Operation>(expected));
        operations.clear();
    }

    CudaPreviewOutputSettings settings()
    {
        auto settings = valid_settings();
        settings.bitstream_callback = deliver;
        settings.user_data = this;
        return settings;
    }
};

void test_encoder_synchronous_submission()
{
    FakeEncoder fake;
    auto session = fake.session();
    const auto settings = fake.settings();
    std::string error;
    uint64_t bytes = 0;
    constexpr uint32_t idr = NV_ENC_PIC_FLAG_FORCEIDR | NV_ENC_PIC_FLAG_OUTPUT_SPSPPS;
    for (uint32_t frame : {0u, 1u, 2u, 0u}) {  // Final zero: first frame in a reused window.
        CHECK(session.encode(settings, 768, frame, bytes, error));
        CHECK(session.mapped_input == nullptr);
        CHECK(error.empty());
        CHECK(fake.pitch == 768);
        CHECK(fake.timestamp == frame);
        CHECK(fake.flags == (frame % 2 == 0 ? idr : 0));
        fake.expect({Ops::Map, Ops::Encode, Ops::Lock, Ops::Deliver, Ops::Unlock, Ops::Unmap});
    }
    CHECK(bytes == 16);

    fake.packet_bytes = 0;
    CHECK(session.encode(settings, 768, 1, bytes, error));
    fake.expect({Ops::Map, Ops::Encode, Ops::Lock, Ops::Unlock, Ops::Unmap});
    CHECK(bytes == 16);
    session.release();
    fake.expect({Ops::DestroyBits, Ops::Unregister, Ops::Destroy});
}

void test_encoder_failure_cleanup()
{
    FakeEncoder fake;
    auto session = fake.session();
    auto settings = fake.settings();
    std::string error;
    uint64_t bytes = 0;
    constexpr auto generic_failure = NV_ENC_ERR_GENERIC;

    fake.map_status = generic_failure;
    CHECK(!session.encode(settings, 768, 0, bytes, error));
    CHECK(error.find("nvEncMapInputResource") != std::string::npos);
    CHECK(session.mapped_input == nullptr);
    fake.expect({Ops::Map});
    fake.map_status = NV_ENC_SUCCESS;

    error.clear();
    fake.encode_status = NV_ENC_ERR_NEED_MORE_INPUT;
    CHECK(!session.encode(settings, 768, 0, bytes, error));
    CHECK(error == "NVENC unexpectedly buffered a zero-latency preview frame.");
    CHECK(session.mapped_input == nullptr);
    fake.expect({Ops::Map, Ops::Encode, Ops::Unmap});
    fake.encode_status = NV_ENC_SUCCESS;

    error.clear();
    fake.lock_status = generic_failure;
    fake.unmap_status = generic_failure;
    CHECK(!session.encode(settings, 768, 0, bytes, error));
    CHECK(error.find("nvEncLockBitstream") != std::string::npos);
    CHECK(session.mapped_input == nullptr);
    fake.expect({Ops::Map, Ops::Encode, Ops::Lock, Ops::Unmap});
    fake.lock_status = NV_ENC_SUCCESS;

    error.clear();
    fake.unlock_status = generic_failure;
    fake.sink_rejects = true;
    CHECK(!session.encode(settings, 768, 0, bytes, error));
    CHECK(error == "The managed H.264 sink rejected NVENC output.");
    CHECK(bytes == 0);
    CHECK(session.mapped_input == nullptr);
    fake.expect({Ops::Map, Ops::Encode, Ops::Lock, Ops::Deliver, Ops::Unlock, Ops::Unmap});

    error.clear();
    fake.sink_rejects = false;
    CHECK(!session.encode(settings, 768, 0, bytes, error));
    CHECK(error.find("nvEncUnlockBitstream") != std::string::npos);
    CHECK(bytes == 4);
    fake.expect({Ops::Map, Ops::Encode, Ops::Lock, Ops::Deliver, Ops::Unlock, Ops::Unmap});

    error.clear();
    fake.unlock_status = NV_ENC_SUCCESS;
    CHECK(!session.encode(settings, 768, 0, bytes, error));
    CHECK(error.find("nvEncUnmapInputResource") != std::string::npos);
    CHECK(bytes == 8);
    CHECK(!preview_fail(error, "a subsequent error"));
    CHECK(error.find("nvEncUnmapInputResource") != std::string::npos);
    fake.expect({Ops::Map, Ops::Encode, Ops::Lock, Ops::Deliver, Ops::Unlock, Ops::Unmap});
}

void test_encoder_release()
{
    FakeEncoder fake;
    auto session = fake.session();
    session.mapped_input = &fake.mapping;
    fake.unmap_status = NV_ENC_ERR_GENERIC;
    session.release();
    fake.expect({Ops::Unmap, Ops::DestroyBits, Ops::Unregister, Ops::Destroy});
    CHECK(session.encoder == nullptr);
    CHECK(session.mapped_input == nullptr);
    CHECK(session.registered_input == nullptr);
    CHECK(session.bitstream == nullptr);
    session.release();
    fake.expect({});

    auto failed_before_bitstream = fake.session();
    failed_before_bitstream.bitstream = nullptr;
    failed_before_bitstream.release();
    fake.expect({Ops::Unregister, Ops::Destroy});
    auto failed_before_register = fake.session();
    failed_before_register.bitstream = nullptr;
    failed_before_register.registered_input = nullptr;
    failed_before_register.release();
    fake.expect({Ops::Destroy});
}

}  // namespace

int main()
{
    test_window_configuration();
    test_window_field_selection();
    test_cancel_and_offset_order();
    test_encoder_synchronous_submission();
    test_encoder_failure_cleanup();
    test_encoder_release();
    std::puts("CUDA preview window and NVENC output ownership tests passed.");
    return 0;
}
