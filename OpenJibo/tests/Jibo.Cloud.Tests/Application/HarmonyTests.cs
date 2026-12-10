using Jibo.Cloud.Application.Services;

namespace Jibo.Cloud.Tests.Application;

public sealed class HarmonyTests
{
    // The Family Room hub's real activity list (select options from Home Assistant).
    private static readonly string[] Options =
    [
        "power_off", "Apple tv", "Bell satellite", "Listen to Music", "Listen to jubox", "Luxman CD player",
        "Nvidia", "Sonos", "Tape deck", "Watch Blu Ray", "Watch rogers Tv"
    ];

    [Theory]
    [InlineData("turn on rogers tv", "Watch rogers Tv")]
    [InlineData("Hey Jibo, turn on Rogers TV please", "Watch rogers Tv")]
    [InlineData("put on cable", "Watch rogers Tv")]
    [InlineData("start apple tv", "Apple tv")]
    [InlineData("switch to the apple tv", "Apple tv")]
    [InlineData("turn on bell", "Bell satellite")]
    [InlineData("put on the satellite", "Bell satellite")]
    [InlineData("start the shield", "Nvidia")]
    [InlineData("watch a movie", "Watch Blu Ray")]
    [InlineData("turn on the blu-ray", "Watch Blu Ray")]
    [InlineData("play music", "Listen to Music")]
    [InlineData("listen to the jukebox", "Listen to jubox")]
    [InlineData("turn on the cd player", "Luxman CD player")]
    [InlineData("put on the tape deck", "Tape deck")]
    [InlineData("start sonos", "Sonos")]
    public void MatchHarmonyActivity_FindsTheActivity(string heard, string expected) =>
        Assert.Equal(expected, JiboInteractionService.MatchHarmonyActivity(heard, Options, null));

    [Theory]
    [InlineData("turn on the kitchen light")]
    [InlineData("turn on the lights")]
    [InlineData("turn on the tv")]
    [InlineData("play a game")]
    [InlineData("show me alpha")]
    [InlineData("what's the weather")]
    [InlineData("turn on power off")]
    public void MatchHarmonyActivity_LeavesOtherCommandsAlone(string heard) =>
        Assert.Null(JiboInteractionService.MatchHarmonyActivity(heard, Options, null));

    [Fact]
    public void MatchHarmonyActivity_UsesAliasesFromTheSettingsPage()
    {
        var aliases = new Dictionary<string, string> { ["Watch rogers Tv"] = "the hockey, ignite" };
        Assert.Equal("Watch rogers Tv", JiboInteractionService.MatchHarmonyActivity("put on the hockey", Options, aliases));
        Assert.Equal("Watch rogers Tv", JiboInteractionService.MatchHarmonyActivity("turn on ignite", Options, aliases));
    }

    [Theory]
    [InlineData("turn off the tv", true)]
    [InlineData("Hey Jibo turn the TV off", true)]
    [InlineData("turn everything off", true)]
    [InlineData("switch off the family room", true)]
    [InlineData("turn off the kitchen light", false)]
    [InlineData("stop", false)]
    public void IsHarmonyOffRequest(string heard, bool expected) =>
        Assert.Equal(expected, JiboInteractionService.IsHarmonyOffRequest(heard));

    [Theory]
    [InlineData("what can I watch", true)]
    [InlineData("Jibo, what can we listen to?", true)]
    [InlineData("show me the activities", true)]
    [InlineData("what channels do you have", false)]
    [InlineData("show me the channels", false)]
    public void IsHarmonyListRequest(string heard, bool expected) =>
        Assert.Equal(expected, JiboInteractionService.IsHarmonyListRequest(heard));

    [Theory]
    [InlineData("Watch rogers Tv", "Rogers TV")]
    [InlineData("Listen to Music", "Music")]
    [InlineData("Luxman CD player", "Luxman CD Player")]
    [InlineData("Apple tv", "Apple TV")]
    public void SpokenHarmonyName(string option, string expected) =>
        Assert.Equal(expected, JiboInteractionService.SpokenHarmonyName(option));

    [Fact]
    public async Task HandleHarmonyTap_RejectsUnknownTokens() =>
        Assert.False(await JiboInteractionService.HandleHarmonyTapAsync("not-a-token", "0", null, CancellationToken.None));

    [Fact]
    public void Harmony_IsOffWithoutTheSetting() => Assert.False(JiboInteractionService.IsHarmonyConfigured());
}
