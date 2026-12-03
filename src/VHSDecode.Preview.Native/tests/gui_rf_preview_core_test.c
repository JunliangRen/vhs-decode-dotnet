#include "../gui_rf_preview_render_internal.h"

#include <stdio.h>

static bool expect(bool passed, const char *message) {
    if (!passed) fprintf(stderr, "Realtime RF core: %s\n", message);
    return passed;
}

static void run_lane(void *context, void (*job)(void *), void *arg) {
    (void)context;
    job(arg);
}

static void wait_lane(void *context) {
    (void)context;
}

static bool check_nearest_h(gui_rf_decoder_t *d) {
    d->pulses.h_head = 1;
    d->pulses.h_count = 3;
    d->pulses.h_positions[0] = 2160.25;
    d->pulses.h_positions[RF_PULSE_SIZE - 1] = 1840.25;
    d->pulses.h_positions[RF_PULSE_SIZE - 2] = 1520.25;
    bool measured;
    double at = rf_nearest_h(d, 1845.25, 10.0, &measured);
    if (!expect(measured && at == 1840.25, "wrapped H anchor was missed")) return false;
    at = rf_nearest_h(d, 2000.25, 161.0, &measured);
    if (!expect(measured && at == 2160.25, "equidistant H anchors lost newest-first ordering")) return false;
    at = rf_nearest_h(d, 1000.0, 100.0, &measured);
    return expect(!measured && at == 1000.0, "missing H anchor did not preserve the target");
}

static bool check_ring_and_reset(gui_rf_decoder_t *d) {
    float samples[513] = {0};
    uint64_t first = (RF_RING_SIZE - 2u) * d->raw_decimation + 1u;
    gui_rf_decoder_process(d, samples, sizeof(samples) / sizeof(samples[0]), first, NULL, NULL);
    if (!expect(d->have_raw && d->next_raw == first + 513u, "RF input cursor did not advance")
        || !expect(d->have_low && d->low_first == RF_RING_SIZE - 1u
                    && d->low_last == RF_RING_SIZE + 126u, "nonaligned RF block lost its absolute decimation phase"))
        return false;

    d->luma[RF_RING_SIZE - 1u] = 10.0f;
    d->luma[0] = 20.0f;
    if (!expect(rf_read(d, d->luma, RF_RING_SIZE - 0.5) == 15.0f,
                "interpolation across the ring boundary selected the wrong samples")
        || !expect(rf_read(d, d->luma, d->low_first - 0.5) == 0.0f
                   && rf_read(d, d->luma, (double)d->low_last) == 0.0f,
                   "ring interpolation read outside the available window"))
        return false;

    if (!check_nearest_h(d)) return false;
    d->status.h_locked = d->status.v_locked = d->status.color_locked = true;
    d->status.fields_decoded = 5;
    d->ready_fields = 2;
    d->field_timing.have_field = true;
    d->sync_est = d->blank_est = -1.0;
    rf_reacquire_sync(d);
    if (!expect(d->have_raw && d->have_low && d->status.fields_decoded == 5u,
                "H-loss reacquisition discarded RF or diagnostic history")
        || !expect(!d->status.h_locked && !d->status.v_locked && !d->status.color_locked
                   && d->status.color_losses == 1u && !d->pulses.h_count && !d->ready_fields && !d->field_timing.have_field,
                   "H-loss reacquisition retained sync or partial field state")
        || !expect(d->sync_est == d->p.sync_hz && d->blank_est == d->p.blank_hz,
                   "H-loss reacquisition did not restore nominal slicer levels"))
        return false;

    if (!expect(gui_rf_decoder_enable_signal_scope(d), "signal scope allocation failed")) return false;
    const int16_t *scope = gui_rf_decoder_signal_scope(d);
    float *storage = d->storage;
    float *sync_luma = d->sync_luma;
    float *mesecam_q = d->mesecam_q;
    uint8_t *rgba = d->rgba;
    rf_svhs_scratch_t *scratch = d->svhs_scratch;
    gui_rf_decoder_set_frame_mode(d, true);
    const gui_rf_lane_runner_t lane = {run_lane, wait_lane, d};
    gui_rf_decoder_set_lane_runner(d, &lane);
    gui_rf_decoder_reset_profile(d, GUI_RF_PROFILE_PAL_VHS_HIFI);
    if (!expect(d->profile == GUI_RF_PROFILE_PAL_SVHS && d->have_low,
                "audio-only profile reset replaced live video state"))
        return false;

    gui_rf_decoder_process(d, samples, 8u, 4001u, NULL, NULL);
    if (!expect(d->next_raw == 4009u && d->have_low && d->low_first == 1001u
                && d->low_last == 1002u && !d->status.fields_decoded
                && strcmp(d->status.reason, "RF gap; reacquiring sync") == 0,
                "discontinuous input did not restart the ring and diagnostics"))
        return false;

    rgba[0] = 1;
    d->secam_pixel_valid[0][0] = 1;
    d->secam_rows[0][0] = 1;
    gui_rf_decoder_reset_profile(d, GUI_RF_PROFILE_NTSC_SVHS);
    if (!expect(d->profile == GUI_RF_PROFILE_NTSC_SVHS && d->format == GUI_RF_NTSC
                   && !d->have_raw && !d->have_low && !d->status.fields_decoded,
                "valid profile reset retained stale signal or counters")
        || !expect(d->full_frame && d->front.have_runner && d->front.runner.context == d
                    && d->storage == storage && d->svhs_scratch == scratch
                    && d->rgba == rgba && gui_rf_decoder_signal_scope(d) == scope
                    && d->sync_luma == sync_luma && d->mesecam_q == mesecam_q,
                   "profile reset replaced owner wiring, ring views, or reusable buffers")
        || !expect(!rgba[0] && !d->secam_pixel_valid[0][0] && !d->secam_rows[0][0],
                   "profile reset left stale field or SECAM scratch samples"))
        return false;

    gui_rf_decoder_reset_profile(d, GUI_RF_PROFILE_NTSC_VHS);
    return expect(!d->svhs_scratch && d->storage == storage,
                  "leaving S-VHS did not discard only its field scratch");
}

static bool check_svhs_noise_gate(gui_rf_decoder_t *d) {
    enum { rows = 20, bump_row = 8, bump_column = 40, parity = 1 };
    rf_svhs_scratch_t *scratch = d->svhs_scratch;
    if (!expect(scratch != NULL, "S-VHS render scratch was not allocated")) return false;

    /* A chromatic background and flat Y isolate Wiener filtering from the
     * PAL limiter for extreme excursions against a near-neutral reference. */
    bool valid[rows];
    for (int y = 0; y < rows; ++y) {
        valid[y] = true;
        for (int x = 0; x < d->p.width; ++x) {
            scratch->color_rows[0][y][x] = 0.20f;
            scratch->color_rows[1][y][x] = 0.10f;
            scratch->color_rows[2][y][x] = 0.05f;
        }
    }
    for (int y = bump_row; y < bump_row + 2; ++y)
        for (int x = bump_column; x < bump_column + 2; ++x)
            scratch->color_rows[1][y][x] = 0.16f;

    const size_t pixel = ((size_t)(bump_row * 2 + parity) * d->p.width + bump_column) * 4u;
    const int line_first = d->p.active_first;
    rf_svhs_render_color(d, rows, line_first, parity, valid, true, 0.0);
    uint8_t quiet[4];
    memcpy(quiet, d->rgba + pixel, sizeof(quiet));
    rf_svhs_render_color(d, rows, line_first, parity, valid, true, 0.00001);
    if (!expect(memcmp(quiet, d->rgba + pixel, sizeof(quiet)) == 0,
                "subthreshold S-VHS noise changed the color")) return false;

    rf_svhs_render_color(d, rows, line_first, parity, valid, true, 0.001);
    const uint8_t *filtered = d->rgba + pixel;
    return expect(filtered[2] < quiet[2] && filtered[2] > filtered[0]
                  && filtered[0] == quiet[0] && filtered[3] == 255,
                  "S-VHS denoising did not reduce the U bump while retaining color");
}

typedef struct {
    const gui_rf_decoder_t *decoder;
    unsigned calls;
    unsigned fields_at_callback;
    int rows, parity, active_y;
    uint64_t start;
} observed_field;

static void observe_field(void *context, const uint8_t *rgba, int width, int rows,
    int parity, uint64_t start, int active_x, int active_y, int active_width, int active_height) {
    (void)rgba;
    (void)width;
    (void)active_x;
    (void)active_width;
    (void)active_height;
    observed_field *seen = context;
    seen->calls++;
    seen->fields_at_callback = seen->decoder->status.fields_decoded;
    seen->rows = rows;
    seen->parity = parity;
    seen->active_y = active_y;
    seen->start = start;
}

static bool check_field_delivery(gui_rf_decoder_t *decoder) {
    gui_rf_decoder_t *other = gui_rf_decoder_create_profile(GUI_RF_PROFILE_PAL_LASERDISC);
    if (!expect(other != NULL, "PAL LaserDisc profile failed to initialize")) return false;

    const gui_rf_profile_t profile = GUI_RF_PROFILE_PAL_LASERDISC;
    gui_rf_decoder_reset_profile(decoder, profile);
    gui_rf_decoder_set_frame_mode(decoder, true);
    bool passed = true;
    const double start = 1000.25, nominal = decoder->p.line_us * 5.0;
    const int rows = 312;
    const uint64_t end = (uint64_t)llround(4 * (start + rows * nominal));
    rf_line_map map;

    if (!expect(!rf_prepare_line_map(decoder, start, 0, end, true, &map)
        && decoder->status.reject_line_map == 1, "field accepted without measured horizontal anchors"))
        passed = false;

    observed_field first = {.decoder = decoder}, second = {.decoder = other};
    gui_rf_decoder_swap_field_sink(decoder, (gui_rf_field_sink_t){observe_field, &first});
    gui_rf_decoder_swap_field_sink(other, (gui_rf_field_sink_t){observe_field, &second});
    gui_rf_decoder_reset_profile(decoder, profile);

    for (int y = 0; y <= rows; y++) {
        if (y == 48) continue;
        decoder->pulses.h_positions[decoder->pulses.h_head++] = start + y * nominal;
        decoder->pulses.h_count++;
    }
    if (!expect(rf_prepare_line_map(decoder, start, 0, end, true, &map)
        && map.rows == rows && map.frame_height == 626 && map.line_first == 0
        && !map.anchors[48] && map.lines[48] == start + 48 * nominal
        && map.periods[48] == nominal && map.luma_wow[48] == 1.0,
        "field line plan lost its full raster or interpolated anchor")) {
        passed = false;
    } else {
        rf_publish_field(decoder, &map, 0, true, start, end, NULL, NULL);
        if (!expect(first.calls == 1 && first.fields_at_callback == 0 && second.calls == 0
            && first.rows == rows && first.parity == 0 && first.active_y == decoder->p.active_first
            && first.start == (uint64_t)llround(4 * start)
            && decoder->status.fields_decoded == 1 && decoder->status.v_locked,
            "field callback binding or publish-before-commit order changed"))
            passed = false;
    }

    gui_rf_decoder_swap_field_sink(decoder, (gui_rf_field_sink_t){0});
    gui_rf_decoder_destroy(other);
    return passed;
}

int main(void) {
    gui_rf_decoder_t *d = gui_rf_decoder_create_profile(GUI_RF_PROFILE_PAL_SVHS);
    if (!expect(d != NULL, "PAL S-VHS profile failed to initialize")) return 1;
    const bool passed = check_svhs_noise_gate(d) && check_ring_and_reset(d) && check_field_delivery(d);
    gui_rf_decoder_destroy(d);
    return passed ? 0 : 1;
}
