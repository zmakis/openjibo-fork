using System.Text.Json;
using Jibo.Cloud.Application.Services;

namespace Jibo.Cloud.Tests.Application;

[Collection("Environment variable tests")]
public sealed class HomeAssistantAssistTests : IDisposable
{
    private const string AreaVar = "OPENJIBO_HA_JIBO_AREA";

    public HomeAssistantAssistTests() => Environment.SetEnvironmentVariable(AreaVar, null);

    public void Dispose() => Environment.SetEnvironmentVariable(AreaVar, null);

    [Theory]
    [InlineData("Hey Jibo, turn off the office light.", "turn off the office light")]
    [InlineData("please turn on the kitchen lights", "turn on the kitchen lights")]
    [InlineData("can you set the thermostat to 21", "set the thermostat to 21")]
    [InlineData("turn off the lights", "turn off the lights")]
    public void BuildHaAssistText_StripsTheLeadIn(string heard, string expected) =>
        Assert.Equal(expected, JiboInteractionService.BuildHaAssistText(heard));

    [Theory]
    [InlineData("turn off the lights", "turn off the lights in the Office")]
    [InlineData("turn off the office light", "turn off the office light")]
    [InlineData("turn on the lights in the kitchen", "turn on the lights in the kitchen")]
    [InlineData("turn off all the lights", "turn off all the lights")]
    public void BuildHaAssistText_AddsJibosRoomOnlyWhenNoneWasNamed(string heard, string expected)
    {
        Environment.SetEnvironmentVariable(AreaVar, "Office");
        Assert.Equal(expected, JiboInteractionService.BuildHaAssistText(heard));
    }

    [Fact]
    public void ReadAssistReply_TakesHomeAssistantsOwnWords()
    {
        using var doc = JsonDocument.Parse("""
            {"response":{"speech":{"plain":{"speech":"Turned off the light","extra_data":null}},
             "response_type":"action_done","language":"en"},"conversation_id":"x"}
            """);
        Assert.Equal(("Turned off the light", "action_done"), JiboInteractionService.ReadAssistReply(doc.RootElement));
    }

    [Fact]
    public void ReadAssistReply_ReportsErrors()
    {
        using var doc = JsonDocument.Parse("""
            {"response":{"speech":{"plain":{"speech":"Sorry, I am not aware of any device called garage"}},
             "response_type":"error","data":{"code":"no_valid_targets"}}}
            """);
        var (speech, kind) = JiboInteractionService.ReadAssistReply(doc.RootElement);
        Assert.Equal("error", kind);
        Assert.StartsWith("Sorry", speech);
    }

    [Fact]
    public void Assist_IsOffWithoutTheHouseToken() => Assert.False(JiboInteractionService.IsHaAssistEnabled());
}
