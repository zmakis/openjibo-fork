using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using Jibo.Cloud.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Jibo TV (fork): "Hey Jibo, show me Alpha" plays a live channel on his face, "Hey Jibo, stop TV"
/// switches it off, "what channels do you have" lists them. The channels live on the settings page
/// (/jibo-settings); the converting and playing is done by the "tv" helper service
/// (OPENJIBO_TV_URL, e.g. http://tv:8092). Off when OPENJIBO_TV_URL is not set.
/// </summary>
public sealed partial class JiboInteractionService
{
    internal const string JiboTvIntent = "jibo_tv";

    private static readonly HttpClient TvHttp = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly HttpClient TvStatusHttp = new() { Timeout = TimeSpan.FromMilliseconds(1500) };

    private static readonly Regex TvVolumePattern = new(
        @"\b(?:volume|louder|quieter|softer|mute|unmute|too\s+loud|too\s+quiet|can'?t\s+hear)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "Hey Jibo, stop" while the TV plays.
    private static readonly Regex TvPlainStopPattern = new(
        @"^\s*(?:hey\s+)?(?:jibo[\s,]+)?(?:stop|stop\s+it|stop\s+that|enough|quiet|be\s+quiet|shut\s+up|turn\s+it\s+off|that'?s\s+enough)(?:\s+(?:please|now|jibo))*\s*[.!]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TvPlayPattern = new(
        @"\b(?:show(?:\s+me)?|(?:so|sure|shall|shoe)\s+(?:me|meet|mi|my)|put\s+on|play|watch|turn\s+on|switch\s+to|change\s+to|go\s+to|open)\s+(?<name>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TvStopPattern = new(
        @"\b(?:stop|turn\s+off|switch\s+off|close|end|exit|enough)\b.*\b(?:tv|television|telly|channel|stream|video)\b|" +
        @"\bno\s+more\s+(?:tv|television)\b|\btv\s+off\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TvListPattern = new(
        @"\b(?:what|which|list)\b.*\b(?:tv\s+)?channels\b|\bjibo\s+tv\s+channels\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TvGridPattern = new(
        @"\b(?:show|so|sure|shall|shoe|open|bring\s+up)\s+(?:me\s+|meet\s+|mi\s+|my\s+)?(?:the\s+)?(?:tv\s+)?(?:channels|channel\s+list|tv\s+menu|tv\s+guide)\b|" +
        @"\btv\s+(?:menu|guide)\b|^\s*(?:hey\s+)?(?:jibo[\s,]+)?(?:jibo\s+)?tv\s*[.!?]?\s*$|\b(?:turn\s+on|open)\s+(?:the\s+)?(?:tv|television|jibo\s+tv)\s*[.!?]?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Words that don't help tell channels apart ("Alpha HD", "Star Channel", "Open TV").
    private static readonly HashSet<string> TvFillerWords = new(StringComparer.Ordinal)
    {
        "the", "channel", "tv", "hd", "fhd", "uhd", "sd", "hevc", "gr", "greece", "greek", "live", "on", "me", "please", "now"
    };

    private static readonly Dictionary<string, string> TvNumberWords = new(StringComparer.Ordinal)
    {
        ["zero"] = "0", ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5",
        ["six"] = "6", ["seven"] = "7", ["eight"] = "8", ["nine"] = "9", ["ten"] = "10"
    };

    private static string? TvServiceUrl()
    {
        var raw = Environment.GetEnvironmentVariable("OPENJIBO_TV_URL")?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(raw) || IsOffValue(raw) ? null : raw;
    }

    private static bool IsJiboTvConfigured() => TvServiceUrl() is not null;

    internal static bool IsTvStopRequest(string lowered) =>
        !string.IsNullOrWhiteSpace(lowered) && TvStopPattern.IsMatch(lowered);

    internal static bool IsTvGridRequest(string lowered) =>
        !string.IsNullOrWhiteSpace(lowered) && TvGridPattern.IsMatch(lowered);

    internal static bool IsTvPlainStopRequest(string lowered) =>
        !string.IsNullOrWhiteSpace(lowered) && TvPlainStopPattern.IsMatch(lowered);

    /// <summary>
    /// TV volume request → amixer change for Jibo's "Media Out" knob: "40%" (set), "10%+" / "10%-" (step).
    /// Null when the words are not about volume.
    /// </summary>
    internal static string? ParseTvVolumeChange(string lowered)
    {
        if (string.IsNullOrWhiteSpace(lowered) || !TvVolumePattern.IsMatch(lowered)) return null;
        if (Regex.IsMatch(lowered, @"\bunmute\b")) return "60%";
        if (Regex.IsMatch(lowered, @"\bmute\b")) return "0%";
        var number = Regex.Match(SpokenNumbersToDigits(lowered), @"\b(\d{1,3})\s*(?:%|percent)?");
        if (number.Success && int.TryParse(number.Groups[1].Value, out var percent))
            return $"{Math.Clamp(percent, 0, 100)}%";
        if (Regex.IsMatch(lowered, @"\b(?:max|maximum|full)\b")) return "100%";
        if (Regex.IsMatch(lowered, @"\b(?:louder|up|higher|increase|raise|too\s+quiet|can'?t\s+hear)\b")) return "15%+";
        if (Regex.IsMatch(lowered, @"\b(?:quieter|softer|down|lower|decrease|reduce|too\s+loud)\b")) return "15%-";
        return null;
    }

    private static readonly Dictionary<string, int> SpokenOnes = new(StringComparer.Ordinal)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6,
        ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12,
        ["fifteen"] = 15, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60,
        ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90, ["hundred"] = 100
    };

    /// <summary>"twenty five percent" → "25 percent", "ten percent" → "10 percent".</summary>
    internal static string SpokenNumbersToDigits(string text) =>
        Regex.Replace(text,
            @"\b(twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety)[\s-]+(one|two|three|four|five|six|seven|eight|nine)\b|\b(zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fifteen|twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred)\b",
            m => m.Groups[1].Success
                ? (SpokenOnes[m.Groups[1].Value] + SpokenOnes[m.Groups[2].Value]).ToString()
                : SpokenOnes[m.Groups[3].Value].ToString());

    private static async Task<string?> SetTvVolumeAsync(string serviceUrl, string change, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await TvHttp.PostAsJsonAsync(serviceUrl + "/volume", new { change }, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.TryGetProperty("volume", out var volume) ? volume.GetString() : null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<bool> IsTvPlayingAsync(string serviceUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(
                await TvStatusHttp.GetStringAsync(serviceUrl + "/playing", cancellationToken));
            return document.RootElement.TryGetProperty("playing", out var playing) &&
                   playing.ValueKind == System.Text.Json.JsonValueKind.String;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal static bool IsTvChannelListRequest(string lowered) =>
        !string.IsNullOrWhiteSpace(lowered) && TvListPattern.IsMatch(lowered);

    /// <summary>"alpha hd" / "Ant 1" / "ant one" → "alpha" / "ant1" / "ant1": lower case, no accents, filler words dropped.</summary>
    internal static string NormalizeTvName(string text)
    {
        var decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var plain = new StringBuilder();
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                plain.Append(char.IsLetterOrDigit(c) ? c : ' ');
        var words = plain.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => TvNumberWords.TryGetValue(w, out var digit) ? digit : w)
            .Where(w => !TvFillerWords.Contains(w));
        return string.Concat(words);
    }

    /// <summary>The ticked channel the request names, or null when it names none of them.</summary>
    internal static TvChannelSetting? MatchTvChannel(string lowered, IEnumerable<TvChannelSetting> channels)
    {
        if (string.IsNullOrWhiteSpace(lowered)) return null;
        var cleaned = lowered.Trim().TrimEnd('.', '!', '?');
        var match = TvPlayPattern.Match(cleaned);
        string spoken;
        if (match.Success)
            spoken = NormalizeTvName(match.Groups["name"].Value);
        else
        {
            // Just the channel name, e.g. "Alpha" or "Hey Jibo, Skai": must equal a name exactly.
            var bare = NormalizeTvName(Regex.Replace(cleaned, @"^\s*(?:hey\s+)?jibo[\s,]*", string.Empty));
            var exact = channels.FirstOrDefault(c => c.Enabled && !string.IsNullOrWhiteSpace(c.Url) &&
                new[] { c.Name }.Concat(c.Aliases.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    .Any(n => NormalizeTvName(n) is { Length: >= 3 } key && key == bare));
            return exact;
        }
        if (spoken.Length == 0) return null;

        TvChannelSetting? best = null;
        var bestLength = 0;
        foreach (var channel in channels.Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.Url)))
        {
            var names = new[] { channel.Name }.Concat(channel.Aliases.Split(',', StringSplitOptions.RemoveEmptyEntries));
            foreach (var name in names)
            {
                var key = NormalizeTvName(name);
                if (key.Length == 0) continue;
                if (spoken == key) return channel;
                // "show me alpha please now" etc.: a longer spoken phrase that starts with the name.
                if (key.Length >= 3 && spoken.StartsWith(key, StringComparison.Ordinal) && key.Length > bestLength)
                {
                    best = channel;
                    bestLength = key.Length;
                }
            }
        }

        return best;
    }

    private async Task<JiboInteractionDecision?> TryBuildJiboTvDecisionAsync(string lowered, CancellationToken cancellationToken)
    {
        var serviceUrl = TvServiceUrl();
        if (serviceUrl is null) return null;

        if (IsTvStopRequest(lowered))
        {
            var ok = await CallTvServiceAsync(serviceUrl + "/stop", new { }, cancellationToken);
            return TvDecision(ok ? "Okay, TV off." : "I couldn't reach my TV helper just now.", "Jibo TV\nOff");
        }

        var settings = JiboSettings.Load();
        var enabled = settings.TvChannels.Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.Url)).ToList();

        if (IsTvGridRequest(lowered))
        {
            if (enabled.Count == 0)
                return TvDecision("I don't have any TV channels yet. Add them on my settings page.", "Jibo TV\nNo channels yet");
            var shown = await CallTvServiceAsync(serviceUrl + "/grid",
                new { channels = enabled.Select(c => new { name = c.Name, url = c.Url }), maxMinutes = settings.TvMaxMinutes },
                cancellationToken);
            return TvDecision(shown ? "Here are my channels. Tap one to watch." : "My TV helper isn't answering right now.",
                "Jibo TV");
        }

        if (IsTvChannelListRequest(lowered))
        {
            if (enabled.Count == 0)
                return TvDecision("I don't have any TV channels yet. Add them on my settings page.", "Jibo TV\nNo channels yet");
            var names = enabled.Select(c => c.Name).ToList();
            var spoken = names.Count <= 12
                ? string.Join(", ", names.Take(names.Count - 1)) + (names.Count > 1 ? ", and " : string.Empty) + names[^1]
                : string.Join(", ", names.Take(12)) + $", and {names.Count - 12} more";
            return TvDecision($"I can show you {CleanSpeech(spoken)}. Just say, show me, and the channel name.",
                "Jibo TV\n" + string.Join("\n", names.Take(10)));
        }

        var channel = MatchTvChannel(lowered, enabled);
        if (channel is null)
        {
            // Not a TV command. While TV plays, Jibo's microphone hears the TV and can wake on it,
            // so anything else is ignored (no answer over the TV) except a plain "stop".
            if (!await IsTvPlayingAsync(serviceUrl, cancellationToken)) return null;
            if (ParseTvVolumeChange(lowered) is { } change)
            {
                var level = await SetTvVolumeAsync(serviceUrl, change, cancellationToken);
                return level is null
                    ? TvDecision("I couldn't change the TV volume.", "Jibo TV")
                    : TvDecision($"Volume {level.TrimEnd('%')} percent.", $"Jibo TV\nVolume {level}");
            }

            if (IsTvPlainStopRequest(lowered))
            {
                await CallTvServiceAsync(serviceUrl + "/stop", new { }, cancellationToken);
                return TvDecision("Okay, TV off.", "Jibo TV\nOff");
            }

            logger?.LogInformation("Jibo TV: ignored while TV plays: \"{Heard}\".",
                lowered.Length > 80 ? lowered[..80] : lowered);
            return BuildTriggerIgnoredDecision() with { IntentName = "tv_ignored" };
        }

        logger?.LogInformation("Jibo TV: starting {Channel}.", channel.Name);
        var started = await CallTvServiceAsync(serviceUrl + "/play",
            new { name = channel.Name, url = channel.Url, maxMinutes = settings.TvMaxMinutes }, cancellationToken);
        return started
            ? TvDecision($"Putting on {CleanSpeech(channel.Name)}. Give me about ten seconds.", $"Jibo TV\n{channel.Name}")
            : TvDecision("My TV helper isn't answering right now.", "Jibo TV\nNot available");
    }

    private async Task<bool> CallTvServiceAsync(string url, object body, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await TvHttp.PostAsJsonAsync(url, body, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning("Jibo TV: helper not reachable ({Error}).", exception.GetType().Name);
            return false;
        }
    }

    private static JiboInteractionDecision TvDecision(string speech, string screen)
    {
        var decision = ChitchatStateMachine.BuildKnowledgeSearchResponseDecision(speech);
        var payload = decision.SkillPayload is null
            ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(decision.SkillPayload, StringComparer.OrdinalIgnoreCase);
        payload[ScreenTextPayloadKey] = screen;
        return decision with { IntentName = JiboTvIntent, SkillPayload = payload };
    }
}

/// <summary>Reads an M3U / M3U8 channel playlist (the kind IPTV panels export) into name + address pairs.</summary>
public static class TvPlaylist
{
    public static IReadOnlyList<TvChannelSetting> Parse(string text)
    {
        var channels = new List<TvChannelSetting>();
        string? pendingName = null;
        var pendingAliases = string.Empty;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))
            {
                var comma = line.LastIndexOf(',');
                pendingName = comma >= 0 ? line[(comma + 1)..].Trim() : null;
                // Optional spoken alternatives: #EXTINF:-1 aliases="sky, skye",Skai
                var aliases = Regex.Match(line, "aliases=\"([^\"]*)\"", RegexOptions.IgnoreCase);
                pendingAliases = aliases.Success ? aliases.Groups[1].Value.Trim() : string.Empty;
            }
            else if (line.Length > 0 && !line.StartsWith('#') &&
                     Uri.TryCreate(line, UriKind.Absolute, out var uri) &&
                     (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                var name = string.IsNullOrWhiteSpace(pendingName) ? uri.Segments.Length > 1 ? uri.Segments[1].Trim('/') : uri.Host : pendingName!;
                channels.Add(new TvChannelSetting { Name = name[..Math.Min(name.Length, 60)], Aliases = pendingAliases, Url = line, Enabled = true });
                pendingName = null;
                pendingAliases = string.Empty;
            }
        }

        return channels;
    }
}
