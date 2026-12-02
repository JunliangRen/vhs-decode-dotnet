using System.Runtime.ExceptionServices;
using VHSDecode.Core.Dsp;
using VHSDecode.Core.Rf;

namespace VHSDecode.Core.Decode;

internal readonly record struct TbcSequenceFileOutputOptions(
    bool ParallelPayloadWrites,
    bool OverlapPayloadWrites,
    bool OverlapLaserDiscTail,
    bool UseOwnedLaserDiscTail,
    bool CloseMappedInputBeforeReport,
    bool DeferCompletionReport);

internal static class TbcSequenceFileOutput
{
    internal const int TestLdfLookaheadSamples = 1_100_000;

    internal static TbcFieldSequenceDecodeResult DecodeAndWrite(
        DecodeSession session,
        Stream input,
        ILdTestLdfWriter testLdfWriter,
        ILaserDiscEfmOutputWriter efmOutputWriter,
        Func<string, Stream> createTbcOutput,
        Func<DecodeSession, string, TbcOutputMetadataWriter.StreamingWriter> createMetadataWriter,
        TbcSequenceFileOutputOptions options,
        Func<TbcSequenceTarget, TbcSequenceSummary> decode,
        CancellationToken cancellationToken)
    {
        using CvbsVhdLumaRestoration? vhdRestoration = session.RestoreVhdCvbsLuma
            ? new CvbsVhdLumaRestoration(session, TbcOutputPaths.For(session).TbcPath, cancellationToken)
            : null;
        var output = new TbcFieldOutputSession(
            session,
            efmOutputWriter,
            createTbcOutput,
            createMetadataWriter,
            parallelPayloadWrites: options.ParallelPayloadWrites,
            overlapPayloadWrites: options.OverlapPayloadWrites,
            overlapLaserDiscTail: options.OverlapLaserDiscTail,
            vhdRestoration: vhdRestoration);
        bool outputCompleted = false;
        ExceptionDispatchInfo? primaryFailure = null;
        try
        {
            TbcSequenceSummary summary = decode(new TbcSequenceTarget(
                RetainFields: false,
                WriteFields: output.Write,
                WriteMetadataSnapshot: output.WriteMetadataSnapshot,
                OrderedLaserDiscTailOutput: options.OverlapLaserDiscTail ? output : null));
            output.DrainPendingWrites();
            bool closeMappedInputBeforeCompletion = options.CloseMappedInputBeforeReport;
            FfmpegPcm16SampleLoader? mappedInput = closeMappedInputBeforeCompletion
                || (options.UseOwnedLaserDiscTail && session.ExecutionOptions.DspBackend == DspBackend.IppFast)
                ? StaleRawFlacFallbackSampleLoader.GetMappedFallback(session.Loader)?.ActiveMappedReadAhead
                : null;
            if (session.Spec.Name == "cvbs")
            {
                session.RuntimeReporter?.WriteCvbsCompletion(session.TbcRenderer.CvbsAgcStatistics);
            }
            else if (!options.DeferCompletionReport && mappedInput is null)
            {
                session.RuntimeReporter?.WriteCompletionMessage(output.WrittenFieldCount);
            }

            LdTestLdfWriteResult? testLdf = WriteOptionalTestLdf(session, input, summary, testLdfWriter);
            TbcFieldSequenceDecodeResult result = output.Complete();
            outputCompleted = true;
            if (result.Success && vhdRestoration is not null)
            {
                string restoration = vhdRestoration.Apply(output.WrittenFieldCount);
                DecodeSessionLogWriter.Append(session, "INFO", restoration);
            }
            mappedInput?.CompleteMappedReadAhead();
            if (closeMappedInputBeforeCompletion && mappedInput is not null && result.Success)
            {
                // Report once, after the real close and before the caller's CUDA block diagnostics.
                session.RuntimeReporter?.WriteCompletionMessage(output.WrittenFieldCount);
            }

            return testLdf.HasValue
                ? result with
                {
                    Message = result.Message + "; " + testLdf.Value.Message,
                    TestLdf = testLdf
                }
                : result;
        }
        catch (Exception producerFailure)
        {
            if (options.OverlapLaserDiscTail)
            {
                // Pending LD writes were issued before the failing producer action.
                // The ordered writer's primary fault takes precedence over that later fault.
                primaryFailure = output.StopOutputWorker(out _)
                    ?? ExceptionDispatchInfo.Capture(producerFailure);
            }
            if (!outputCompleted)
            {
                try
                {
                    _ = output.Complete(validateOutputConsistency: false);
                }
                catch
                {
                    // Preserve the primary writer or producer fault.
                }
            }

            primaryFailure?.Throw();
            throw;
        }
        finally
        {
            try
            {
                output.Dispose();
            }
            catch when (primaryFailure is not null)
            {
                // Cleanup must preserve the earlier failure.
            }
        }
    }

    private static LdTestLdfWriteResult? WriteOptionalTestLdf(
        DecodeSession session,
        Stream input,
        TbcSequenceSummary summary,
        ILdTestLdfWriter testLdfWriter)
    {
        if (session.Spec.Name != "ld" || string.IsNullOrWhiteSpace(session.TestLdfOutputPath))
        {
            return null;
        }

        long endSample = checked(summary.EndSample + TestLdfLookaheadSamples);
        if (endSample <= summary.StartSample)
        {
            return null;
        }

        session.RuntimeReporter?.BeginTestLdfReport(
            session.TestLdfOutputPath,
            summary.StartSample,
            endSample);
        LdTestLdfWriteResult result = testLdfWriter.Write(
            session,
            summary.StartSample,
            endSample,
            input);
        session.RuntimeReporter?.CompleteTestLdfReport(result);
        return result;
    }
}
