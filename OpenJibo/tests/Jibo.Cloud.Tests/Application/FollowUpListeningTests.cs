using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Infrastructure.Content;
using Jibo.Cloud.Infrastructure.Persistence;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Tests.Application;

[Collection("Environment variable tests")]
public sealed class FollowUpListeningTests : IDisposable
{
    private const string EnabledVar = "OPENJIBO_FOLLOW_UP_LISTEN";
    private const string SecondsVar = "OPENJIBO_FOLLOW_UP_SECONDS";

    public FollowUpListeningTests()
    {
        Environment.SetEnvironmentVariable(EnabledVar, null);
        Environment.SetEnvironmentVariable(SecondsVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnabledVar, null);
        Environment.SetEnvironmentVariable(SecondsVar, null);
    }

    [Fact]
    public void DefaultsToOnWithASixSecondWindow()
    {
        Assert.True(FollowUpListening.IsEnabled());
        Assert.Equal(TimeSpan.FromSeconds(6), FollowUpListening.Window);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("off")]
    [InlineData("0")]
    public void CanBeTurnedOff(string value)
    {
        Environment.SetEnvironmentVariable(EnabledVar, value);
        Assert.False(FollowUpListening.IsEnabled());
    }

    [Theory]
    [InlineData("1", 2)]
    [InlineData("9", 9)]
    [InlineData("500", 30)]
    [InlineData("soon", 6)]
    public void WindowIsClamped(string value, int expectedSeconds)
    {
        Environment.SetEnvironmentVariable(SecondsVar, value);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), FollowUpListening.Window);
    }

    [Theory]
    [InlineData("the capital of france is paris", "The capital of France is Paris.", true)] // his own voice, verbatim
    [InlineData("is paris and it is lovely", "The capital of France is Paris and it is lovely this time of year.", true)] // tail of his speech
    [InlineData("lovely this time of year", "The capital of France is Paris and it is lovely this time of year.", true)]
    [InlineData("what about germany", "The capital of France is Paris.", false)]  // a real follow-up question
    [InlineData("paris", "The capital of France is Paris.", true)]                 // a lone echoed word
    [InlineData("yes", "Do you want to hear a joke?", false)]
    [InlineData("tell me more", "The capital of France is Paris.", false)]
    [InlineData("", "The capital of France is Paris.", false)]
    [InlineData("hello", "", false)]
    public void EchoOfHisOwnReply_IsNotANewTurn(string heard, string reply, bool expectedEcho)
    {
        Assert.Equal(expectedEcho, FollowUpListening.IsEchoOfReply(heard, reply));
    }

    [Fact]
    public async Task Broker_ReopensTheMicAfterAReply_AndStaysInWakeWordModeWhenOff()
    {
        var broker = new DemoConversationBroker(new JiboInteractionService(
            new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository()),
            new LastItemRandomizer(), new InMemoryPersonalMemoryStore()));
        TurnContext Turn() => new()
        {
            TurnId = "t1", SessionId = "s1", InputMode = TurnInputMode.DirectText,
            RawTranscript = "hello", NormalizedTranscript = "hello"
        };

        var on = await broker.HandleTurnAsync(Turn());
        Assert.True(on.FollowUp.KeepMicOpen);
        Assert.Equal(TimeSpan.FromSeconds(6), on.FollowUp.Timeout);
        Assert.Contains(on.Actions, action => action is ListenAction { Mode: "follow-up" });

        Environment.SetEnvironmentVariable(EnabledVar, "false");
        var off = await broker.HandleTurnAsync(Turn());
        Assert.False(off.FollowUp.KeepMicOpen);
        Assert.DoesNotContain(off.Actions, action => action is ListenAction);
    }

    [Theory]
    [InlineData("jibo_tv")]
    [InlineData("tv_ignored")]
    [InlineData("harmony_activity")]
    [InlineData("greek_news")]
    [InlineData("house_report")]
    public void TvHarmonyNewsAndHouseReplies_DoNotReopenTheMic(string intent)
    {
        Assert.False(DemoConversationBroker.ShouldKeepMicOpen(intent));
    }

    [Fact]
    public void OrdinaryChatReplies_StillReopenTheMic()
    {
        Assert.True(DemoConversationBroker.ShouldKeepMicOpen("chitchat"));
    }

    private sealed class LastItemRandomizer : IJiboRandomizer
    {
        public T Choose<T>(IReadOnlyList<T> items) => items[^1];
    }
}
