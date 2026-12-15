using System.Text.RegularExpressions;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Follow-up listening: after Jibo finishes a reply the mic reopens for a few seconds without
/// "Hey Jibo". Speech heard in that window is the next turn of the same conversation; silence
/// returns Jibo to wake-word mode.
/// OPENJIBO_FOLLOW_UP_LISTEN=false turns it off (default on); OPENJIBO_FOLLOW_UP_SECONDS sets the
/// window (default 6, 2-30).
/// </summary>
public static partial class FollowUpListening
{
    public const string LastReplyMetadataKey = "lastReplyText";

    public static bool IsEnabled()
    {
        var value = Environment.GetEnvironmentVariable("OPENJIBO_FOLLOW_UP_LISTEN")?.Trim();
        return !(string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(value, "0", StringComparison.Ordinal));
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
