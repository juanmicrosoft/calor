using Calor.RoundTrip.Harness;
using Xunit;

namespace Calor.RoundTrip.Harness.Tests;

/// <summary>
/// #1964: scheduled runs saw `dotnet --info` end with exit 143 on single attempts. A transient
/// exit is retried and recorded as a limitation; only exhausting every attempt blocks the report.
/// </summary>
public class DotnetInfoProvenanceTests
{
    [Fact]
    public async Task TransientExit_IsRetried_AndRecordedAsLimitation()
    {
        var exits = new Queue<int>([143, 0]);
        var evidence = new RunEvidence();

        await RoundTripPipeline.CaptureDotnetInfoAsync(
            () => Task.FromResult((exits.Dequeue(), "info", "terminated")), evidence);

        Assert.Empty(exits);
        Assert.Empty(evidence.Failures);
        Assert.Equal("infoterminated", evidence.Provenance.DotnetInfo);
        Assert.Contains(evidence.Limitations, l => l.Contains("attempt 1 of 3 exited 143"));
    }

    [Fact]
    public async Task EveryAttemptFailing_IsAnEvidenceFailure()
    {
        var calls = 0;
        var evidence = new RunEvidence();

        await RoundTripPipeline.CaptureDotnetInfoAsync(
            () => { calls++; return Task.FromResult((143, "", "terminated")); }, evidence);

        Assert.Equal(RoundTripPipeline.DotnetInfoAttempts, calls);
        Assert.Equal("dotnet --info failed with exit 143 on all 3 attempts.", Assert.Single(evidence.Failures));
    }
}
