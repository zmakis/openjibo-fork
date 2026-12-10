using Jibo.Cloud.Api.Hosting;
using Jibo.Cloud.Application.Abstractions;

namespace Jibo.Cloud.Tests.Api;

public sealed class JiboSettingsPageTests
{
    [Fact]
    public void Render_IncludesTheRobotStatusPanel()
    {
        var html = JiboSettingsPage.Render(new JiboSettingsData(), saved: false);

        Assert.Contains("Robot status", html);
        Assert.Contains("id=\"rs\"", html);
        Assert.Contains("'/robot'", html);
        Assert.Contains("setInterval(load, 15000)", html);
    }

    [Fact]
    public void Render_PutsStatusTvAndNewsOnTabs()
    {
        var data = new JiboSettingsData();
        data.TvChannels.Add(new TvChannelSetting { Name = "Alpha", Url = "https://example.test/alpha.m3u8" });

        var html = JiboSettingsPage.Render(data, saved: true);

        Assert.Contains("id=\"tab-status\"", html);
        Assert.Contains("id=\"tab-tv\"", html);
        Assert.Contains("id=\"tab-news\"", html);
        Assert.Contains("id=\"tab-house\"", html);
        Assert.Contains("data-tab=\"tv\"", html);
        Assert.Contains("Alpha", html);
        Assert.Contains("id=\"toast\"", html);
    }
}
