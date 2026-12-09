using Jibo.Cloud.Infrastructure.Audio;

namespace Jibo.Cloud.Tests.Infrastructure;

public sealed class WhisperFailoverTests
{
    [Fact]
    public void RemoteMainServer_GetsTheLocalOneAsBackup()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENJIBO_STT_WHISPER_FALLBACK_URL"))) return;
        Assert.Equal("http://127.0.0.1:8090", WhisperServerFailover.FallbackUrl("http://192.168.13.80:8090"));
        Assert.Null(WhisperServerFailover.FallbackUrl("http://127.0.0.1:8090"));
    }

    [Fact]
    public void AfterAFailure_TheMainServerRestsUntilTheCoolDownEnds_ThenOneSuccessSwitchesBack()
    {
        WhisperServerFailover.Reset();
        var start = new DateTimeOffset(2026, 12, 9, 6, 0, 0, TimeSpan.Zero);

        Assert.True(WhisperServerFailover.ShouldTryPrimary(start));
        Assert.True(WhisperServerFailover.MarkPrimaryDown(start));            // switch to backup (logged once)
        Assert.False(WhisperServerFailover.MarkPrimaryDown(start.AddSeconds(1))); // already on backup: no new switch
        Assert.False(WhisperServerFailover.ShouldTryPrimary(start.AddMinutes(2))); // resting: no flapping
        Assert.True(WhisperServerFailover.ShouldTryPrimary(start.AddMinutes(11)));  // cool-down over: try once
        Assert.True(WhisperServerFailover.MarkPrimaryUp());                    // it answered: switch back (logged once)
        Assert.False(WhisperServerFailover.MarkPrimaryUp());
        WhisperServerFailover.Reset();
    }
}
