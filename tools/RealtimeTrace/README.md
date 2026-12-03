# Realtime behavior trace

Run the same input and calls through two native builds on the same platform. The trace uses the public `RealtimePreviewSession.Process`, `Reset` and `Finish` methods. It records the locks before and after each call, callback order, field geometry, parity, timestamp, BGRA and scope hashes, and audio clocks, lock and PCM hashes. It also verifies that the first callback's data stays owned through disposal.

## Run the PAL VHS example

Generate the package-smoke input from the repository root.

```text
python -B tools/generate-realtime-pal-rf.py .artifacts/realtime-trace/pal-vhs-40msps.s16
dotnet run --project tools/RealtimeTrace -c Release -- record tools/RealtimeTrace/pal-vhs.json <before-native-library> .artifacts/realtime-trace/before.json
dotnet run --project tools/RealtimeTrace -c Release -- record tools/RealtimeTrace/pal-vhs.json <after-native-library> .artifacts/realtime-trace/after.json
dotnet run --project tools/RealtimeTrace -c Release -- compare .artifacts/realtime-trace/before.json .artifacts/realtime-trace/after.json
```

The example covers the same waveform at 20 and 40 MSPS, including stepped chunks, an odd source-clock jump, explicit reset, repeated finish and reuse. Use `-p:RealtimePreviewAssembly=<absolute managed DLL path>` before `--` to compare against a built or packaged managed assembly. Each `record` process loads the native library named in that command and includes both binaries' SHA-256 hashes in the report. Comparison checks the host identity, input fingerprints and ordered output. It validates both reports and requires at least one video field or audio block per report. A suite with positive output can include individual silent or no-lock cases. Replaying the same binaries can check repeatability. A mismatch identifies the first different property.

## Supply another input

Use signed 16-bit little-endian mono input. In each case, `input` resolves relative to its manifest. Optional `fileSampleStride` takes every Nth stored sample. Set `inputSampleRateHz` to the rate delivered to the decoder. `inputStart` addresses the file after applying that stride, and `firstSourceSample` sets the public receiver's absolute clock. `chunks` cycles through the given lengths in samples. `wrapInput` allows a virtual input range to repeat the file. Each `Process` operation defaults to 65,536-sample chunks. A `Process` operation may set its own `minimumFields` across all of its chunks. Use this on a feed after a jump, `Reset`, or `Finish` to require that feed to recover output. The default of zero allows silent or no-lock operations.

Set `minimumFields`, `minimumAudioFrames`, `minimumFinishAudioFrames`, `requireVideoLock`, `requireColorLock` or `requireAudioLock` when a scenario must exercise positive decode. `requireColorLock` requires a field callback whose lock snapshot and enclosing completed `Process` call both report color lock. For example, use a LaserDisc digital RF sample with `audioTrack: "LaserDiscDigitalPcm"` and `minimumFinishAudioFrames: 1` to check that end-of-input actually drains PCM. The exact field position exposed by the public API is `timestampTicks`. The report's `timestampSourceSample` is derived from it at the input sample rate.

Use `minimumOrderedAudioVideoBlocks` on a combined audio and video case to require positive output of both kinds from the same native-sized blocks, with all PCM callbacks before the first field callback in each block. Set `chunks` to sizes up to 65,536 samples to exercise this check.
