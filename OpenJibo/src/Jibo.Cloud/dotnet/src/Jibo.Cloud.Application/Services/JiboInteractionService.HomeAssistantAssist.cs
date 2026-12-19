using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jibo.Runtime.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Light and thermostat commands without the Home Assistant companion app (fork): when this Jibo has no
/// linked Home Assistant, the sentence goes to Home Assistant's own built-in Assist agent through the REST
/// API, with the house report's OPENJIBO_HA_URL / OPENJIBO_HA_TOKEN. Assist matches lights and areas by
/// name ("turn off the office light") and answers in its own words. Only for sentences already recognised
/// as a light or thermostat command. OPENJIBO_HA_ASSIST=false turns it off; OPENJIBO_HA_ASSIST_AGENT
/// picks the agent (default: the built-in conversation.home_assistant, not an LLM); OPENJIBO_HA_JIBO_AREA
/// names Jibo's room for "turn off the lights" without a name.
/// </summary>
public sealed partial class JiboInteractionService
{
    private static readonly TimeSpan HaAssistTimeout = TimeSpan.FromSeconds(6);

    private static readonly Regex HaAssistLeadIn = new(
        @"^(?:(?:hey|hi|ok|okay)\s+)?(?:jibo[\s,]+)?(?:please\s+)?(?:can\s+you\s+|could\s+you\s+)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex HaAssistHasTarget = new(
        @"\b(?:in|on)\s+the\s+\w+|\b(?:all|every)\b|\b\w+\s+(?:light|lights|lamp|lamps)\b(?<!\bthe\s+lights?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsHaAssistEnabled() =>
        Environment.GetEnvironmentVariable("OPENJIBO_HA_ASSIST")?.Trim().ToLowerInvariant() is not ("false" or "off" or "0") &&
        HomeAssistantReadConfig() is not null;

    private static string HaAssistAgent() =>
        Environment.GetEnvironmentVariable("OPENJIBO_HA_ASSIST_AGENT")?.Trim() is { Length: > 0 } agent
            ? agent
            : "conversation.home_assistant";

    /// <summary>
    /// The sentence as Assist should hear it: no "Hey Jibo"/"please", and Jibo's room added to
    /// "turn off the lights" when OPENJIBO_HA_JIBO_AREA is set and no light or room was named.
    /// </summary>
    internal static string BuildHaAssistText(string transcript)
    {
        var text = HaAssistLeadIn.Replace(transcript.Trim(), string.Empty).Trim().TrimEnd('.', '!', '?').Trim();
        var area = Environment.GetEnvironmentVariable("OPENJIBO_HA_JIBO_AREA")?.Trim();
        if (!string.IsNullOrEmpty(area) && Regex.IsMatch(text, @"\blights?\b", RegexOptions.IgnoreCase) &&
            !HaAssistHasTarget.IsMatch(text))
            text += " in the " + area;
        return text;
    }

    /// <summary>Asks Home Assistant's Assist to carry out the sentence. Null when Assist is off or unreachable.</summary>
    private async Task<JiboInteractionDecision?> TryHomeAssistantAssistAsync(
        TurnContext turn, string intentName, CancellationToken cancellationToken)
    {
        if (!IsHaAssistEnabled() || HomeAssistantReadConfig() is not { } config) return null;
        var transcript = turn.NormalizedTranscript ?? turn.RawTranscript;
        if (string.IsNullOrWhiteSpace(transcript)) return null;
        var text = BuildHaAssistText(transcript);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HaAssistTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(HomeAssistantBase(config.BaseUri), "api/conversation/process"))
            {
                Content = JsonContent.Create(new Dictionary<string, string>
                {
                    ["text"] = text,
                    ["language"] = "en",
                    ["agent_id"] = HaAssistAgent()
                })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
            using var response = await HomeAssistantHttp.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("HA Assist: Home Assistant answered {Status}.", (int)response.StatusCode);
                return new JiboInteractionDecision(intentName, "Home Assistant didn't accept that just now.");
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var (speech, kind) = ReadAssistReply(doc.RootElement);
            logger?.LogInformation("HA Assist: \"{Text}\" -> {Kind}.", text, kind ?? "?");
            if (string.IsNullOrWhiteSpace(speech))
                speech = kind == "error" ? "Home Assistant couldn't do that." : "Done.";
            return new JiboInteractionDecision(intentName, speech!);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning("HA Assist: Home Assistant not reachable ({Error}).", exception.GetType().Name);
            return new JiboInteractionDecision(intentName, "I couldn't reach Home Assistant just now.");
        }
    }

    /// <summary>response.speech.plain.speech and response.response_type from /api/conversation/process.</summary>
    internal static (string? Speech, string? Kind) ReadAssistReply(JsonElement root)
    {
        if (!root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
            return (null, null);
        var kind = response.TryGetProperty("response_type", out var k) ? k.GetString() : null;
        string? speech = null;
        if (response.TryGetProperty("speech", out var s) && s.ValueKind == JsonValueKind.Object &&
            s.TryGetProperty("plain", out var plain) && plain.ValueKind == JsonValueKind.Object &&
            plain.TryGetProperty("speech", out var text))
            speech = text.GetString();
        return (speech?.Trim(), kind);
    }
}
