using System.Text.RegularExpressions;
using Jibo.Cloud.Domain.Models;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Follow-up listening: after Jibo finishes a reply the mic reopens for a few seconds without
/// "Hey Jibo". Speech heard in that window is the next turn of the same conversation; silence
/// returns Jibo to wake-word mode.
/// Off by default: OPENJIBO_FOLLOW_UP_LISTEN=true turns it on; OPENJIBO_FOLLOW_UP_SECONDS sets the
/// window (default 6, 2-30).
/// </summary>
public static partial class FollowUpListening
{
    public const string LastReplyMetadataKey = "lastReplyText";
    public const string PromptSentMetadataKey = "followUpPromptSentUtc";

    /// <summary>Follow-up speech gets a longer pause allowance than a hotphrase command ("how about ... Germany").</summary>
    public static readonly TimeSpan SilenceWindow = TimeSpan.FromMilliseconds(1200);

    /// <summary>
    /// Safety net (runs whether follow-up is on or off): a listen that keeps streaming on a finished transID
    /// this long is closed with EOS, so the robot's mic is free for the next "Hey Jibo".
    /// </summary>
    public static readonly TimeSpan StaleStreamLimit = TimeSpan.FromMilliseconds(1500);

    // The robot reopens its mic after speaking the answer, so allow for the speech plus the pause.
    private static readonly TimeSpan PromptListenWindow = TimeSpan.FromSeconds(45);

    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "mm", "mmm", "hmm", "mm hmm", "mhm", "uh", "um", "uh huh", "ah", "oh", "huh"
    };

    public static bool IsFiller(string? transcript) =>
        Fillers.Contains(string.Join(' ', Tokens(transcript)));

    /// <summary>Remember that the last reply ended as a question prompt (the robot will reopen its mic).</summary>
    public static void MarkPromptSent(CloudSession session, bool sent)
    {
        if (sent) session.Metadata[PromptSentMetadataKey] = DateTimeOffset.UtcNow.ToString("O");
        else session.Metadata.Remove(PromptSentMetadataKey);
    }

    /// <summary>
    /// A listen is a follow-up when the robot reports our "follow-up" context, or when it is not a hotphrase
    /// listen and our last reply ended as a prompt a moment ago.
    /// </summary>
    public static bool IsFollowUpListen(IEnumerable<string> listenRules, bool hotphrase, CloudSession session)
    {
        if (listenRules.Any(static rule => string.Equals(rule, ListenContext, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (hotphrase) return false;
        return session.Metadata.TryGetValue(PromptSentMetadataKey, out var sent) &&
               DateTimeOffset.TryParse(sent?.ToString(), out var sentUtc) &&
               DateTimeOffset.UtcNow - sentUtc <= PromptListenWindow;
    }

    public static bool IsEnabled()
    {
        var value = Environment.GetEnvironmentVariable("OPENJIBO_FOLLOW_UP_LISTEN")?.Trim();
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "on", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "1", StringComparison.Ordinal);
    }

    /// <summary>Listen context the robot reports back on a follow-up turn (the cloud treats the rule "follow-up" as cloud-owned).</summary>
    public const string ListenContext = "follow-up";

    /// <summary>Intents whose reply is an ordinary answer: Jibo ends it as a question so the robot listens again.</summary>
    public static bool EndsAsPrompt(string? intentName) =>
        string.Equals(intentName, "knowledge_search", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The robot owns the mic: it only listens after speaking when the reply is a question MIM with a
    /// listen block (like the household-list prompt). Keeps any existing keys (e.g. esml, animation).
    /// </summary>
    public static IDictionary<string, object?> AsConversationPrompt(IDictionary<string, object?>? payload)
    {
        var result = payload is null
            ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(payload, StringComparer.OrdinalIgnoreCase);
        result["mim_type"] = "question";
        result["prompt_sub_category"] = "Q";
        result["listen_contexts"] = new[] { ListenContext };
        result["listen_asr_hints"] = new[] { "$ANYTHING" };
        return result;
    }

    public static TimeSpan Window =>
        TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("OPENJIBO_FOLLOW_UP_SECONDS"), out var seconds)
            ? Math.Clamp(seconds, 2, 30)
            : 6);

    /// <summary>
    /// True when the transcript is just Jibo's own previous reply picked up by his microphone
    /// (the reopened mic can hear the tail of his speech). Real follow-ups are not echoes of the reply.
    /// </summary>
    public static bool IsEchoOfReply(string? transcript, string? lastReply)
    {
        var heard = Tokens(transcript);
        var said = Tokens(lastReply);
        if (heard.Length == 0 || said.Length == 0) return false;

        var spoken = new HashSet<string>(said, StringComparer.Ordinal);
        var overlap = heard.Count(spoken.Contains);
        if (heard.Length <= 2) return overlap == heard.Length && heard.Length > 0 && IsRunInside(heard, said);
        return overlap >= Math.Ceiling(heard.Length * 0.8) && IsRunInside(heard.Take(3).ToArray(), said);
    }

    private static bool IsRunInside(string[] run, string[] reply)
    {
        for (var i = 0; i + run.Length <= reply.Length; i++)
            if (reply.AsSpan(i, run.Length).SequenceEqual(run)) return true;
        return false;
    }

    private static string[] Tokens(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : NonWord().Replace(value.ToLowerInvariant(), " ")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    [GeneratedRegex(@"[^\p{L}\p{N}']+", RegexOptions.CultureInvariant)]
    private static partial Regex NonWord();
}
