using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;

namespace Jibo.Cloud.Tests.Application;

public sealed class MorningHelloTests
{
    private static readonly TimeSpan Toronto = TimeSpan.FromHours(-5);

    [Fact]
    public void FirstGreetingOfDay_WhenNeverGreeted()
    {
        Assert.True(JiboInteractionService.IsFirstGreetingOfDay(null, new DateTimeOffset(2026, 11, 23, 8, 0, 0, Toronto)));
    }

    [Fact]
    public void FirstGreetingOfDay_UsesRobotLocalDate()
    {
        var now = new DateTimeOffset(2026, 11, 23, 8, 0, 0, Toronto);
        // 03:00 UTC on Nov 23 is still Nov 22 in Toronto: yesterday.
        Assert.True(JiboInteractionService.IsFirstGreetingOfDay(new DateTimeOffset(2026, 11, 23, 3, 0, 0, TimeSpan.Zero), now));
        // 12:00 UTC on Nov 23 is 7 AM in Toronto: already greeted today.
        Assert.False(JiboInteractionService.IsFirstGreetingOfDay(new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero), now));
    }

    [Fact]
    public void WeatherSentence_UsesTemperatureConditionAndHigh()
    {
        var snapshot = new WeatherReportSnapshot("Toronto", "cloudy", 3, 6, -1, "Light Snow", true);
        Assert.Equal("Right now it's 3 degrees with light snow, with a high of 6 today.",
            JiboInteractionService.BuildMorningWeatherSentence(snapshot));
    }

    [Theory]
    [InlineData(8, "Makis", "Good morning, Makis!")]
    [InlineData(14, null, "Good afternoon!")]
    [InlineData(21, "Mary", "Good evening, Mary!")]
    public void FirstAnswerHello_MatchesTimeOfDay(int hour, string? name, string expected)
    {
        Assert.Equal(expected, JiboInteractionService.BuildFirstAnswerHello(hour, name));
    }

    [Fact]
    public void MorningHello_IsClaimedOncePerDay()
    {
        var morning = new DateTimeOffset(2002, 5, 6, 8, 0, 0, Toronto);
        Assert.True(JiboDailyStats.TryClaimMorningHello(morning));
        Assert.False(JiboDailyStats.TryClaimMorningHello(morning.AddHours(2)));
        Assert.True(JiboDailyStats.TryClaimMorningHello(morning.AddDays(1)));
    }

    [Fact]
    public void TodaySentence_SaysWeekdayMonthAndDay()
    {
        Assert.Equal("It's Wednesday, December 9.",
            JiboInteractionService.BuildTodaySentence(new DateTimeOffset(2026, 12, 9, 7, 30, 0, TimeSpan.FromHours(-5))));
    }
}
