using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Domain.Models;
using Jibo.Cloud.Infrastructure.Content;
using Jibo.Cloud.Infrastructure.Persistence;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Tests.WebSockets;

// Follow-up listening: the robot reopens its mic after a Claude answer; the reply must close that listen.
[Collection("Environment variable tests")]
public sealed class FollowUpReplyEosTests : IDisposable
{
    private const string Token = "synthetic-follow-up-eos";
    private readonly InMemoryCloudStateStore _store = new();
    private readonly JiboWebSocketService _service;

    public FollowUpReplyEosTests()
    {
        Environment.SetEnvironmentVariable("OPENJIBO_FOLLOW_UP_LISTEN", "true");
        var content = new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository());
        var broker = new DemoConversationBroker(new JiboInteractionService(content, new LastItemRandomizer(),
            new InMemoryPersonalMemoryStore()));
        var selector = new DefaultSttStrategySelector([new SyntheticBufferedAudioSttStrategy()]);
        var turns = new WebSocketTurnFinalizationService(broker, selector, new NullTurnTelemetrySink());
        _service = new JiboWebSocketService(_store, new NullWebSocketTelemetrySink(), turns);
    }

    public void Dispose() => Environment.SetEnvironmentVariable("OPENJIBO_FOLLOW_UP_LISTEN", null);

    private const string FollowUpListen =
        """{"type":"LISTEN","transID":"follow-1","data":{"hotphrase":false,"rules":["follow-up"]}}""";

    [Theory]
    [InlineData("France")]
    [InlineData("what is the capital of france")]
    [InlineData("how about germany")]
    public async Task FollowUpReply_AlwaysEndsTheListen_WithEosBeforeTheSkillAction(string spoken)
    {
        Assert.Empty(await SendAsync(FollowUpListen));
        var replies = await SendAsync(AsrMessage(spoken));

        var types = replies.Select(TypeOf).ToArray();
        Assert.Contains("EOS", types);
        Assert.DoesNotContain(replies, reply => reply.Text!.Contains("I heard you.", StringComparison.Ordinal));
        var skillAction = Array.IndexOf(types, "SKILL_ACTION");
        if (skillAction >= 0) Assert.True(Array.IndexOf(types, "EOS") < skillAction, "EOS must precede SKILL_ACTION");
    }

    [Theory]
    [InlineData("mm hmm")]
    [InlineData("hmm")]
    public async Task FollowUpFiller_ClosesQuietly_WithoutSpeaking(string filler)
    {
        Assert.Empty(await SendAsync(FollowUpListen));
        Assert.Empty(await SendAsync(JsonSerializer.Serialize(new
        {
            type = "CONTEXT", transID = "follow-1", data = new { audioTranscriptHint = filler }
        })));
        for (var i = 0; i < 2; i++)
            Assert.Empty(await SendBinaryAsync());

        var session = Assert.IsType<CloudSession>(_store.FindSessionByToken(Token));
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(4);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3);
        var replies = await SendBinaryAsync();

        // Nothing to answer: the listen is closed (LISTEN + EOS) and Jibo stays quiet, not "I heard you."
        Assert.Equal(["LISTEN", "EOS"], replies.Select(TypeOf).ToArray());
        Assert.DoesNotContain(replies, reply => reply.Text!.Contains("I heard you.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListenLeftStreamingOnAFinishedTurn_IsClosedWithOneEos_AfterTheLimit()
    {
        Assert.Empty(await SendAsync(FollowUpListen));
        Assert.NotEmpty(await SendAsync(AsrMessage("how about germany")));

        // The robot keeps streaming on the finished transID: dropped, nothing sent yet.
        Assert.Empty(await SendBinaryAsync());

        var session = Assert.IsType<CloudSession>(_store.FindSessionByToken(Token));
        session.TurnState.StaleStreamSinceUtc = DateTimeOffset.UtcNow - FollowUpListening.StaleStreamLimit - TimeSpan.FromSeconds(1);
        var closing = await SendBinaryAsync();
        var eos = Assert.Single(closing);
        using var doc = JsonDocument.Parse(eos.Text!);
        Assert.Equal("EOS", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("follow-1", doc.RootElement.GetProperty("transID").GetString());

        // Logged and sent once only.
        Assert.Empty(await SendBinaryAsync());
    }

    [Fact]
    public async Task StuckListen_IsClosedAlsoWithFollowUpOff()
    {
        Environment.SetEnvironmentVariable("OPENJIBO_FOLLOW_UP_LISTEN", "false");
        Assert.Empty(await SendAsync(
            """{"type":"LISTEN","transID":"hey-1","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""));
        Assert.NotEmpty(await SendAsync(JsonSerializer.Serialize(new
        {
            type = "CLIENT_ASR", transID = "hey-1", data = new { text = "what is the capital of france" }
        })));

        // Trailing frames right after the answer are dropped quietly.
        Assert.Empty(await SendBinaryAsync());

        var session = Assert.IsType<CloudSession>(_store.FindSessionByToken(Token));
        session.TurnState.StaleStreamSinceUtc = DateTimeOffset.UtcNow - FollowUpListening.StaleStreamLimit - TimeSpan.FromSeconds(1);
        var eos = Assert.Single(await SendBinaryAsync());
        using var doc = JsonDocument.Parse(eos.Text!);
        Assert.Equal("EOS", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal("hey-1", doc.RootElement.GetProperty("transID").GetString());
        Assert.Empty(await SendBinaryAsync());
    }

    [Fact]
    public async Task StrayFramesWithAGap_DoNotCountAsAStuckListen()
    {
        Assert.Empty(await SendAsync(FollowUpListen));
        Assert.NotEmpty(await SendAsync(AsrMessage("how about germany")));
        Assert.Empty(await SendBinaryAsync());

        // A stray frame long ago, then silence: the next frame starts a fresh count, no EOS.
        var session = Assert.IsType<CloudSession>(_store.FindSessionByToken(Token));
        session.TurnState.StaleStreamSinceUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30);
        session.TurnState.StaleStreamLastFrameUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(25);
        Assert.Empty(await SendBinaryAsync());
    }

    [Fact]
    public async Task ListenReportingTheFollowUpContext_IsMarkedAsAFollowUpListen()
    {
        Assert.Empty(await SendAsync(FollowUpListen));
        var session = Assert.IsType<CloudSession>(_store.FindSessionByToken(Token));
        Assert.True(session.TurnState.IsFollowUpListen);

        Assert.Empty(await SendAsync(
            """{"type":"LISTEN","transID":"hey-1","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""));
        Assert.False(session.TurnState.IsFollowUpListen);
    }

    private Task<IReadOnlyList<WebSocketReply>> SendBinaryAsync() => _service.HandleMessageAsync(
        new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen", Token = Token,
            Binary = new byte[3000]
        });

    private static string AsrMessage(string text) => JsonSerializer.Serialize(new
    {
        type = "CLIENT_ASR", transID = "follow-1", data = new { text }
    });

    private static string TypeOf(WebSocketReply reply)
    {
        using var doc = JsonDocument.Parse(reply.Text!);
        return doc.RootElement.GetProperty("type").GetString()!;
    }

    private Task<IReadOnlyList<WebSocketReply>> SendAsync(string text) => _service.HandleMessageAsync(
        new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen", Token = Token, Text = text
        });

    private sealed class LastItemRandomizer : IJiboRandomizer
    {
        public T Choose<T>(IReadOnlyList<T> items) => items[^1];
    }
}
