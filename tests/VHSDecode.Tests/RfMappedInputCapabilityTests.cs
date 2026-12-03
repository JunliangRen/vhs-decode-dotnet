using VHSDecode.Core.CommandLine;
using VHSDecode.Core.Decode;
using VHSDecode.Core.Rf;
using Xunit;

namespace VHSDecode.Tests;

public sealed class RfMappedInputCapabilityTests
{
    [Fact]
    public void SessionCapturesTheCapabilityOfItsCurrentLoader()
    {
        ParsedCommand command = new CommandLineParser().Parse(
            CliSpecs.LaserDisc, ["--pal", "--dsp-backend", "exact", "input.s16", "output"]);
        DecodeSessionPlan plan = DecodeSessionPlanResolver.Resolve(
            new FileDecodeRequest(command), DecodeSessionFactory.DefaultBlockLength,
            enforceVhsFieldClass: true, verifyExactLaserDiscRfSixInput: false, usesVhsCudaFft: false);
        var input = new ReadAheadInput([]);
        using DecodeSession session = DecodeSessionComposer.Compose(plan, input);

        Assert.Same(input, session.Loader);
        Assert.Same(input, session.MappedReadAhead);
        Assert.Same(input, session.MappedReadAhead);
        Assert.Equal(1, input.CapabilityQueries);

        var raw = new Int16SampleLoader();
        DecodeSession ordinary = session with { Loader = raw };
        Assert.Same(raw, ordinary.Loader);
        Assert.Null(ordinary.MappedReadAhead);
        Assert.Same(input, session.MappedReadAhead);

        DecodeSession mappedAgain = ordinary with { Loader = input };
        Assert.Same(input, mappedAgain.MappedReadAhead);
        Assert.Equal(2, input.CapabilityQueries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactTailFencesOnlyAfterTheBufferedInputDeclines(bool buffered)
    {
        var events = new List<string>();
        var input = new ReadAheadInput(events, buffered);
        using var scope = ExactBufferedCpuTail.Open(
            () =>
            {
                events.Add("poll writes");
                return true;
            },
            () => events.Add("join writes"),
            TestContext.Current.CancellationToken);

        Assert.Equal(buffered, ExactBufferedCpuTail.TryLoad(input, 19, 2, out double[]? actual));
        Assert.Equal(buffered, ExactBufferedCpuTail.IsActive);
        if (buffered)
        {
            Assert.Equal(new double[] { 8, 9 }, actual);
            Assert.Equal(new[] { "poll writes", "consume 19/2" }, events);
            ExactBufferedCpuTail.Fence();
        }
        else
        {
            Assert.Null(actual);
        }

        Assert.Equal(new[] { "poll writes", "consume 19/2", "join writes" }, events);
    }

    private sealed class ReadAheadInput(List<string> events, bool buffered = false)
        : IRfReadAheadSource, IRfMappedReadAhead
    {
        internal int CapabilityQueries { get; private set; }

        public IRfMappedReadAhead MappedReadAhead
        {
            get
            {
                CapabilityQueries++;
                return this;
            }
        }

        public IRfReadAheadCompletion? ActiveCompletion => null;

        public void EnableMappedReadAhead(CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public bool HasExactFifoWithoutWait() => false;

        public bool TryConsumeExact(long sample, int readLength, out double[]? result)
        {
            events.Add($"consume {sample}/{readLength}");
            result = buffered ? [8, 9] : null;
            return buffered;
        }

        public double[]? Read(Stream stream, long sample, int readLength)
            => throw new InvalidOperationException("Buffered tail attempted to block on the input.");
    }
}
