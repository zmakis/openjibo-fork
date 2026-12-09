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
}
