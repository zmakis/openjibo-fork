using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Domain.Models;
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
    public void DefaultsToOff_WithASixSecondWindow()
    {
        Assert.False(FollowUpListening.IsEnabled());
        Assert.Equal(TimeSpan.FromSeconds(6), FollowUpListening.Window);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("on")]
    [InlineData("1")]
    public void CanBeTurnedOn(string value)
    {
        Environment.SetEnvironmentVariable(EnabledVar, value);
        Assert.True(FollowUpListening.IsEnabled());
    }

    [Theory]
    [InlineData("false")]
    [InlineData("off")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("maybe")]
    public void StaysOffForAnythingElse(string value)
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
    public async Task Broker_CloudSideFollowUpState_DoesNotDependOnTheSetting()
    {
        var broker = new DemoConversationBroker(new JiboInteractionService(
            new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository()),
            new LastItemRandomizer(), new InMemoryPersonalMemoryStore()));
        TurnContext Turn() => new()
        {
            TurnId = "t1", SessionId = "s1", InputMode = TurnInputMode.DirectText,
            RawTranscript = "hello", NormalizedTranscript = "hello"
        };

        foreach (var setting in new string?[] { null, "true", "false" })
        {
            Environment.SetEnvironmentVariable(EnabledVar, setting);
            var plan = await broker.HandleTurnAsync(Turn());
            Assert.True(plan.FollowUp.KeepMicOpen);
            Assert.Equal(TimeSpan.FromSeconds(6), plan.FollowUp.Timeout);
            Assert.Contains(plan.Actions, action => action is ListenAction { Mode: "follow-up" });
        }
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

    [Theory]
    [InlineData("knowledge_search_unavailable")]
    [InlineData("knowledge_search_not_found")]
    [InlineData("not_understood")]
    public void FailureReplies_DoNotReopenTheMic(string intent)
    {
        Assert.False(DemoConversationBroker.ShouldKeepMicOpen(intent));
    }

    private static JsonElement? ListenBlockOf(string intent, out string mimType, out string subCategory)
    {
        var plan = new ResponsePlan
        {
            SessionId = "s",
            IntentName = intent,
            Actions =
            {
                new SpeakAction { Sequence = 0, Text = "The capital of France is Paris.", Voice = "griffin" },
                new InvokeNativeSkillAction
                {
                    Sequence = 1, SkillName = "chitchat-skill",
                    Payload = new Dictionary<string, object?> { ["esml"] = "<speak>Paris.</speak>" }
                }
            }
        };
        var turn = new TurnContext { Attributes = new Dictionary<string, object?> { ["transID"] = "t-follow" } };
        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), true);
        var action = replies.Select(reply => JsonDocument.Parse(reply.Text!).RootElement)
            .First(root => root.GetProperty("type").GetString() == "SKILL_ACTION");
        var config = action.GetProperty("data").GetProperty("action").GetProperty("config")
            .GetProperty("jcp").GetProperty("config");
        var meta = config.GetProperty("play").GetProperty("meta");
        mimType = meta.GetProperty("mim_type").GetString()!;
        subCategory = meta.GetProperty("prompt_sub_category").GetString()!;
        return config.TryGetProperty("listen", out var listen) ? listen.Clone() : null;
    }

    [Fact]
    public void ClaudeAnswer_EndsAsAPrompt_SoTheRobotListensAgain()
    {
        Environment.SetEnvironmentVariable(EnabledVar, "true");
        var listen = ListenBlockOf("knowledge_search", out var mimType, out var sub);
        Assert.Equal("question", mimType);
        Assert.Equal("Q", sub);
        Assert.NotNull(listen);
        Assert.Equal("LISTEN", listen!.Value.GetProperty("type").GetString());
        Assert.Equal(FollowUpListening.ListenContext, listen.Value.GetProperty("contexts")[0].GetString());
    }

    [Fact]
    public void ClaudeAnswer_StaysAnAnnouncement_WhenFollowUpIsOff()
    {
        Environment.SetEnvironmentVariable(EnabledVar, null);
        var listen = ListenBlockOf("knowledge_search", out var mimType, out var sub);
        Assert.Equal("announcement", mimType);
        Assert.Equal("AN", sub);
        Assert.Null(listen);
    }

    [Theory]
    [InlineData("knowledge_search_unavailable")]
    [InlineData("knowledge_search_not_found")]
    [InlineData("not_understood")]
    public void FailureAnswers_StayAnnouncements(string intent)
    {
        Environment.SetEnvironmentVariable(EnabledVar, "true");
        Assert.Null(ListenBlockOf(intent, out var mimType, out _));
        Assert.Equal("announcement", mimType);
    }

    [Fact]
    public void OrdinaryChatReplies_StillReopenTheMic()
    {
        Assert.True(DemoConversationBroker.ShouldKeepMicOpen("chitchat"));
    }

    [Fact]
    public void FollowUpListen_IsRecognisedByContext_OrByARecentPromptOnANonHotphraseListen()
    {
        var session = new CloudSession();
        Assert.False(FollowUpListening.IsFollowUpListen([], hotphrase: false, session));
        Assert.True(FollowUpListening.IsFollowUpListen(["follow-up"], hotphrase: false, session));

        FollowUpListening.MarkPromptSent(session, true);
        Assert.True(FollowUpListening.IsFollowUpListen([], hotphrase: false, session));
        Assert.False(FollowUpListening.IsFollowUpListen(["launch"], hotphrase: true, session)); // "Hey Jibo" is never a follow-up

        FollowUpListening.MarkPromptSent(session, false);
        Assert.False(FollowUpListening.IsFollowUpListen([], hotphrase: false, session));
    }

    [Theory]
    [InlineData("mm hmm", true)]
    [InlineData("Hmm.", true)]
    [InlineData("uh huh", true)]
    [InlineData("France", false)]
    [InlineData("yes", false)]
    public void Fillers_AreNotConversation(string heard, bool expected)
    {
        Assert.Equal(expected, FollowUpListening.IsFiller(heard));
    }

    private static async Task<List<string>> PublishPreludeAsync(bool followUpListen)
    {
        var session = new CloudSession();
        session.TurnState.TransId = "t-prelude";
        session.TurnState.IsFollowUpListen = followUpListen;
        var turn = new TurnContext { Attributes = new Dictionary<string, object?> { ["transID"] = "t-prelude" } };
        var sent = new List<string>();
        using (AmbientTurnProgressPublisher.Begin((reply, _) =>
               {
                   sent.Add(reply.Text!);
                   return Task.CompletedTask;
               }))
        {
            AmbientTurnProgressPublisher.BindTurn(turn, session);
            await new AmbientTurnProgressPublisher().PublishSearchThinkingPreludeAsync();
        }

        return sent;
    }

    [Fact]
    public async Task SearchPrelude_IsSentForHotphraseTurns_ButNotForFollowUpListens()
    {
        Assert.NotEmpty(await PublishPreludeAsync(followUpListen: false));
        // The follow-up's final reply carries the EOS itself (see FollowUpReplyEosTests).
        Assert.Empty(await PublishPreludeAsync(followUpListen: true));
    }

    [Fact]
    public void FollowUpAnswer_WithoutAPrelude_CarriesLeadingEosAndListenBeforeTheSkillAction()
    {
        var plan = new ResponsePlan
        {
            SessionId = "s",
            IntentName = "knowledge_search",
            Actions =
            {
                new SpeakAction { Sequence = 0, Text = "The capital of Germany is Berlin.", Voice = "griffin" },
                new InvokeNativeSkillAction { Sequence = 1, SkillName = "chitchat-skill" }
            }
        };
        var turn = new TurnContext { Attributes = new Dictionary<string, object?> { ["transID"] = "t-follow" } };
        var types = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), true)
            .Select(reply => JsonDocument.Parse(reply.Text!).RootElement.GetProperty("type").GetString())
            .ToArray();

        Assert.Equal(["EOS", "LISTEN", "SKILL_ACTION"], types);
    }

    private sealed class LastItemRandomizer : IJiboRandomizer
    {
        public T Choose<T>(IReadOnlyList<T> items) => items[^1];
    }
}
