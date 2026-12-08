using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;

namespace Jibo.Cloud.Tests.Application;

public sealed class JiboTvTests
{
    private static readonly TvChannelSetting[] Channels =
    [
        new() { Name = "Alpha HD", Url = "https://example.test/alpha/index.m3u8" },
        new() { Name = "Open", Url = "https://example.test/open/index.m3u8" },
        new() { Name = "Skai", Aliases = "sky, skye", Url = "https://example.test/skai/index.m3u8" },
        new() { Name = "ANT1", Aliases = "antenna", Url = "https://example.test/ant1/index.m3u8" },
        new() { Name = "Star Channel", Url = "https://example.test/star/index.m3u8" },
        new() { Name = "Mega", Url = "https://example.test/mega/index.m3u8", Enabled = false }
    ];

    [Theory]
    [InlineData("show me alpha", "Alpha HD")]
    [InlineData("hey jibo, put on the alpha channel.", "Alpha HD")]
    [InlineData("show me open", "Open")]
    [InlineData("can you show me sky", "Skai")]
    [InlineData("turn on ant one", "ANT1")]
    [InlineData("show me antenna", "ANT1")]
    [InlineData("switch to star", "Star Channel")]
    [InlineData("watch star channel please", "Star Channel")]
    [InlineData("so me alpha", "Alpha HD")]
    [InlineData("so meet open", "Open")]
    [InlineData("alpha", "Alpha HD")]
    [InlineData("hey jibo, skai.", "Skai")]
    public void MatchTvChannel_FindsTheNamedChannel(string text, string expected)
    {
        Assert.Equal(expected, JiboInteractionService.MatchTvChannel(text, Channels)?.Name);
    }

    [Theory]
    [InlineData("show me a picture")]
    [InlineData("play some music")]
    [InlineData("turn on the lights")]
    [InlineData("show me mega")] // not ticked
    [InlineData("what time is it")]
    [InlineData("i am alpha")]
    public void MatchTvChannel_IgnoresOtherRequests(string text)
    {
        Assert.Null(JiboInteractionService.MatchTvChannel(text, Channels));
    }

    [Theory]
    [InlineData("stop tv", true)]
    [InlineData("hey jibo turn off the tv", true)]
    [InlineData("stop the channel", true)]
    [InlineData("no more tv", true)]
    [InlineData("turn off the lights", false)]
    [InlineData("stop", false)]
    public void IsTvStopRequest_MatchesStopPhrases(string text, bool expected)
    {
        Assert.Equal(expected, JiboInteractionService.IsTvStopRequest(text));
    }

    [Theory]
    [InlineData("turn volume down to ten percent", "10%")]
    [InlineData("volume 30 percent", "30%")]
    [InlineData("volume twenty five percent", "25%")]
    [InlineData("set the volume to 45%", "45%")]
    [InlineData("louder", "15%+")]
    [InlineData("turn the volume up", "15%+")]
    [InlineData("it's too loud", "15%-")]
    [InlineData("volume down", "15%-")]
    [InlineData("mute", "0%")]
    [InlineData("unmute", "60%")]
    [InlineData("what time is it", null)]
    public void ParseTvVolumeChange_ReadsVolumeRequests(string text, string? expected)
    {
        Assert.Equal(expected, JiboInteractionService.ParseTvVolumeChange(text));
    }

    [Theory]
    [InlineData("stop", true)]
    [InlineData("hey jibo, stop.", true)]
    [InlineData("stop it please", true)]
    [InlineData("that's enough", true)]
    [InlineData("stop the music and tell me a joke", false)]
    [InlineData("what is the weather", false)]
    public void IsTvPlainStopRequest_MatchesPlainStop(string text, bool expected)
    {
        Assert.Equal(expected, JiboInteractionService.IsTvPlainStopRequest(text));
    }

    [Theory]
    [InlineData("what channels do you have", true)]
    [InlineData("which tv channels can you show", true)]
    [InlineData("what time is it", false)]
    public void IsTvChannelListRequest_MatchesListPhrases(string text, bool expected)
    {
        Assert.Equal(expected, JiboInteractionService.IsTvChannelListRequest(text));
    }

    [Theory]
    [InlineData("show me the channels", true)]
    [InlineData("hey jibo, tv", true)]
    [InlineData("jibo tv", true)]
    [InlineData("so meet the channels", true)]
    [InlineData("open the tv menu", true)]
    [InlineData("turn on the tv", true)]
    [InlineData("show me alpha", false)]
    [InlineData("stop tv", false)]
    [InlineData("turn on the tv in the kitchen", false)]
    public void IsTvGridRequest_MatchesMenuPhrases(string text, bool expected)
    {
        Assert.Equal(expected, JiboInteractionService.IsTvGridRequest(text));
    }

    [Fact]
    public void Playlist_ReadsNamesAndAddresses()
    {
        const string m3u = """
            #EXTM3U
            #EXTINF:-1 tvg-id="alpha" group-title="Greek",Alpha HD
            https://example.test/alpha/index.m3u8
            #EXTINF:-1 aliases="open beyond, opn",Open
            http://example.test/open/index.m3u8
            not a link
            https://example.test/noname/index.m3u8
            """;
        var channels = TvPlaylist.Parse(m3u);
        Assert.Equal(new[] { "Alpha HD", "Open", "noname" }, channels.Select(c => c.Name));
        Assert.Equal("http://example.test/open/index.m3u8", channels[1].Url);
        Assert.Equal("open beyond, opn", channels[1].Aliases);
        Assert.Equal(string.Empty, channels[0].Aliases);
    }
}
