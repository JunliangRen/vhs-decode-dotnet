using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Dsp;
using Xunit;

namespace VHSDecode.Tests;

public sealed class TbcOrderedOutputLifecycleTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("vhs-output-workers-");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedParallelPayloadKeepsBothBuffersUntilChromaFinishes(bool failLuma)
    {
        using DecodeSession session = CreateSession(CliSpecs.Vhs);
        Assert.True(session.ChromaOptions?.WriteChroma);
        int samples = session.TbcFrameSpec.FieldSampleCount;
        var pool = new TbcFieldOutputBufferPool(samples, samples);
        TbcDecodedField field = RentField(pool);
        using var chromaStarted = new ManualResetEventSlim();
        using var releaseChroma = new ManualResetEventSlim();
        using var lumaStarted = new ManualResetEventSlim();
        var lumaFailure = new IOException("The luma stream failed first.");
        using var writer = new TbcFieldFileWriter(
            session,
            new LaserDiscEfmOutputWriter(),
            path => path == TbcOutputPaths.For(session).ChromaPath
                ? new CallbackStream(() =>
                {
                    chromaStarted.Set();
                    WaitFor(releaseChroma);
                })
                : new CallbackStream(() =>
                {
                    lumaStarted.Set();
                    if (failLuma)
                    {
                        throw lumaFailure;
                    }
                }),
            CreateMetadataWriter,
            parallelPayloadWrites: true,
            vhdRestoration: null);

        Exception? actual = InterruptWhileBlocked(
            () =>
            {
                try
                {
                    writer.WriteField(field, FirstFieldDecision());
                }
                finally
                {
                    field.ReleaseOutputBuffers();
                }
            },
            () =>
            {
                WaitFor(chromaStarted);
                WaitFor(lumaStarted);
            },
            () =>
            {
                Assert.NotNull(field.OutputBufferLease);
                Assert.Equal(0, pool.RetainedLumaBufferCount);
                Assert.Equal(0, pool.RetainedChromaBufferCount);
            },
            releaseChroma);

        if (failLuma)
        {
            Assert.Same(lumaFailure, actual);
        }
        else
        {
            Assert.IsType<ThreadInterruptedException>(actual);
        }

        Assert.Null(field.OutputBufferLease);
        Assert.Equal(1, pool.RetainedLumaBufferCount);
        Assert.Equal(1, pool.RetainedChromaBufferCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterruptedOrderedOutputWaitsForPayloadAndKeepsEarlierWriterFault(bool stopQueue, bool failWriter)
    {
        using DecodeSession session = CreateSession(CliSpecs.LaserDisc);
        using var writeStarted = new ManualResetEventSlim();
        using var releaseWriter = new ManualResetEventSlim();
        var writerFailure = new IOException("The ordered payload failed.");
        using var output = new TbcFieldOutputSession(
            session,
            new LaserDiscEfmOutputWriter(),
            _ => new CallbackStream(() =>
            {
                writeStarted.Set();
                WaitFor(releaseWriter);
                if (failWriter)
                {
                    throw writerFailure;
                }
            }),
            CreateMetadataWriter,
            parallelPayloadWrites: false,
            overlapPayloadWrites: true,
            overlapLaserDiscTail: true,
            vhdRestoration: null);

        output.Write([(BuildField(new ushort[session.TbcFrameSpec.FieldSampleCount]), FirstFieldDecision())]);
        Exception? actual = InterruptWhileBlocked(
            stopQueue ? output.DrainPendingWrites : output.WaitForLaserDiscTail,
            () => WaitFor(writeStarted),
            () => Assert.Equal(0, output.WrittenFieldCount),
            releaseWriter);

        if (failWriter)
        {
            Assert.Same(writerFailure, actual);
        }
        else
        {
            Assert.IsType<ThreadInterruptedException>(actual);
            Assert.Equal(1, output.WrittenFieldCount);
        }
    }

    [Fact]
    public void FailedQueueReleasesBothActiveAndAbandonedFieldLeases()
    {
        using var activeStarted = new ManualResetEventSlim();
        using var releaseActive = new ManualResetEventSlim();
        var pool = new TbcFieldOutputBufferPool(lumaLength: 12, chromaLength: 12);
        var failure = new IOException("The first queued field failed.");
        var queuedCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TbcDecodedField active = RentField(pool);
        int writes = 0;
        using var queue = new TbcFieldOutputQueue(work =>
        {
            Interlocked.Increment(ref writes);
            if (ReferenceEquals(work.Field, active))
            {
                activeStarted.Set();
                WaitFor(releaseActive);
                throw failure;
            }
        });

        TbcDecodedField queued;
        try
        {
            try
            {
                queue.Enqueue(new TbcFieldOutputQueue.WorkItem(active));
            }
            finally
            {
                active.ReleaseOutputBuffers();
            }

            WaitFor(activeStarted);
            queued = RentField(pool);
            try
            {
                queue.Enqueue(new TbcFieldOutputQueue.WorkItem(queued, Completion: queuedCompletion));
            }
            finally
            {
                queued.ReleaseOutputBuffers();
            }

            Assert.NotNull(active.OutputBufferLease);
            Assert.NotNull(queued.OutputBufferLease);
            Assert.Equal(0, pool.RetainedLumaBufferCount);
        }
        finally
        {
            releaseActive.Set();
        }

        Assert.Same(failure, queue.Stop(out var interruption)?.SourceException);
        Assert.Null(interruption);
        Assert.True(queuedCompletion.Task.IsCompletedSuccessfully);
        Assert.Equal(1, writes);
        Assert.Null(active.OutputBufferLease);
        Assert.Null(queued.OutputBufferLease);
        Assert.Equal(2, pool.RetainedLumaBufferCount);
        Assert.Equal(2, pool.RetainedChromaBufferCount);
    }

    [Fact]
    public void InterruptedMetadataDisposeWaitsBeforeDeletingSnapshotJournal()
    {
        using DecodeSession session = CreateSession(CliSpecs.Vhs);
        string jsonPath = TbcOutputPaths.For(session).JsonPath;
        string journalPath = jsonPath + ".fields.tmp";
        using var snapshotStarted = new ManualResetEventSlim();
        using var releaseSnapshot = new ManualResetEventSlim();
        using var writer = new TbcOutputMetadataWriter.StreamingWriter(
            session, jsonPath, createSnapshotOutput: path =>
            {
                snapshotStarted.Set();
                WaitFor(releaseSnapshot);
                return File.Create(path);
            });

        writer.Add(BuildField([]), FirstFieldDecision());
        writer.WriteSnapshot();
        Exception? actual = InterruptWhileBlocked(
            writer.Dispose,
            () => WaitFor(snapshotStarted),
            () => Assert.True(File.Exists(journalPath)),
            releaseSnapshot);

        Assert.Null(actual);
        Assert.Null(writer.LastSnapshotFailure);
        Assert.True(File.Exists(jsonPath));
        Assert.False(File.Exists(journalPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedChromaClosePreservesFirstFailureAndClosesRemainingOutputs(bool complete)
    {
        using DecodeSession session = CreateSession(CliSpecs.Vhs);
        var events = new List<string>();
        var chromaFailure = new IOException("The chroma close failed.");
        var lumaFailure = new IOException("The luma close also failed.");
        using var writer = new TbcFieldFileWriter(
            session,
            new AuxiliaryOutput(() => events.Add("auxiliary")),
            path => path == TbcOutputPaths.For(session).ChromaPath
                ? new CallbackStream(onClose: () =>
                {
                    events.Add("chroma");
                    throw chromaFailure;
                })
                : new CallbackStream(onClose: () =>
                {
                    events.Add("luma");
                    throw lumaFailure;
                }),
            (activeSession, path) => new TbcOutputMetadataWriter.StreamingWriter(
                activeSession, path, createFieldsOutput: _ => new CallbackStream(onClose: () => events.Add("journal"))),
            parallelPayloadWrites: false,
            vhdRestoration: null);

        IOException actual = complete
            ? Assert.Throws<IOException>(() => writer.Complete(validateOutputConsistency: true, outputFailure: null))
            : Assert.Throws<IOException>(writer.Dispose);

        Assert.Same(chromaFailure, actual);
        string[] expected = complete
            ? ["journal", "chroma", "luma", "auxiliary"]
            : ["chroma", "luma", "auxiliary", "journal"];
        Assert.Equal(expected, events);
    }

    [Fact]
    public void FailedOpenPreservesOriginalFaultAndClosesEveryOpenedOutput()
    {
        using DecodeSession session = CreateSession(CliSpecs.Vhs);
        var events = new List<string>();
        var openFailure = new IOException("Could not open the metadata journal.");
        IOException actual = Assert.Throws<IOException>(() => new TbcFieldFileWriter(
            session,
            new AuxiliaryOutput(() =>
            {
                events.Add("auxiliary");
                throw new IOException("Auxiliary disposal also failed.");
            }),
            path => new CallbackStream(onClose: () => events.Add(
                path == TbcOutputPaths.For(session).ChromaPath ? "chroma" : "luma")),
            (_, _) => throw openFailure,
            parallelPayloadWrites: false,
            vhdRestoration: null));

        Assert.Same(openFailure, actual);
        Assert.Equal(["auxiliary", "chroma", "luma"], events);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private DecodeSession CreateSession(DecodeCommandSpec spec)
    {
        string[] audioFlags = spec == CliSpecs.LaserDisc ? ["--noEFM", "--disable_analog_audio"] : [];
        return DecodeSessionFactory.Create(new CommandLineParser().Parse(
            spec, ["--pal", "--dsp-backend", "exact", .. audioFlags,
                "input.s16", Path.Combine(_directory.FullName, "ordered")]));
    }

    private static TbcOutputMetadataWriter.StreamingWriter CreateMetadataWriter(DecodeSession session, string path)
        => new(session, path);

    private static TbcFieldOrderDecision FirstFieldDecision() => new(
        SeqNo: 1, IsFirstField: true, DetectedFirstField: true, IsDuplicateField: false,
        WriteField: true, SyncConfidence: 100, DecodeFaults: 0);

    private static TbcDecodedField BuildField(ushort[] luma, ushort[]? chroma = null)
    {
        var range = new SyncRange(0, 0);
        return new TbcDecodedField(
            StartSample: 0, Samples: luma, LineLocations: new LineLocationResult([], []),
            Timing: new SyncTiming(0, 0, 0, range, range, range), SyncThresholdHz: 0, MeanLineLength: 100,
            RawPulseCount: 0, ClassifiedPulseCount: 0, DetectedFirstField: true, DetectedFirstFieldConfidence: 100,
            ChromaSamples: chroma, NextFieldOffsetSamples: 100, NominalFieldLengthSamples: 100);
    }

    private static TbcDecodedField RentField(TbcFieldOutputBufferPool pool)
    {
        TbcFieldOutputBufferPool.TbcFieldOutputBufferLease lease = pool.Rent();
        TbcDecodedField field = BuildField(lease.Luma, lease.Chroma);
        field.AttachOutputBuffers(lease);
        return field;
    }

    private static Exception? InterruptWhileBlocked(
        Action run, Action waitForWorker, Action assertStillBorrowed, ManualResetEventSlim releaseWorker)
    {
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using var returned = new ManualResetEventSlim();
        Exception? failure = null;
        var caller = new Thread(() =>
        {
            try
            {
                run();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                returned.Set();
            }
        }) { IsBackground = true };

        caller.Start();
        try
        {
            waitForWorker();
            Assert.True(SpinWait.SpinUntil(
                () => (caller.ThreadState & ThreadState.WaitSleepJoin) != 0, Timeout));
            caller.Interrupt();
            Assert.False(returned.Wait(TimeSpan.FromMilliseconds(100), cancellation));
            assertStillBorrowed();
        }
        finally
        {
            releaseWorker.Set();
            Assert.True(caller.Join(Timeout));
        }

        return failure;
    }

    private static void WaitFor(ManualResetEventSlim gate)
    {
        if (!gate.Wait(Timeout))
        {
            throw new TimeoutException("Timed out waiting for a test-controlled output worker.");
        }
    }

    private sealed class AuxiliaryOutput(Action onClose) : ILaserDiscEfmOutputWriter, ILaserDiscFieldOutputSession
    {
        public IReadOnlyList<TbcDecodedField> Write(DecodeSession session, IReadOnlyList<TbcDecodedField> fields) => fields;

        public ILaserDiscFieldOutputSession Open(DecodeSession session) => this;

        public TbcDecodedField Write(TbcDecodedField field) => field;

        public void Dispose() => onClose();
    }

    private sealed class CallbackStream(Action? onWrite = null, Action? onClose = null) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => onWrite?.Invoke();

        public override void Write(ReadOnlySpan<byte> buffer) => onWrite?.Invoke();

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                onClose?.Invoke();
            }
        }
    }
}
