using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jibo.Cloud.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Harmony activities through Home Assistant (fork): "Hey Jibo, turn on Rogers TV", "turn off the TV",
/// "what can I watch?". Uses the same Home Assistant token as the house report and changes exactly one
/// thing: the Harmony hub's activity selector named in OPENJIBO_HA_HARMONY
/// (e.g. select.family_room_activities). Off unless that is set.
/// </summary>
public sealed partial class JiboInteractionService
{
    internal const string HarmonyIntent = "harmony_activity";
    internal const string HarmonyPowerOffOption = "power_off";

    private static readonly TimeSpan HarmonyCacheFor = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HarmonyTimeout = TimeSpan.FromSeconds(4);
    private static readonly object HarmonyGate = new();
    private static IReadOnlyList<string> harmonyOptions = [];
    private static string? harmonyCurrent;
    private static string? harmonyRoom;
    private static DateTimeOffset harmonyFetchedAt = DateTimeOffset.MinValue;

    // Taps on the activity squares on Jibo's face: token -> the activities shown, for 10 minutes.
    private static readonly ConcurrentDictionary<string, (IReadOnlyList<string> Options, DateTimeOffset Expires)> HarmonyTapTokens = new();

    private static readonly Regex HarmonyStartPattern = new(
        @"^(?:(?:can|could|would)\s+you\s+)?(?:turn\s+on|switch\s+on|start|put\s+on|switch\s+to|change\s+to|go\s+to|play|watch|" +
        @"i\s+want\s+to\s+(?:watch|listen\s+to)|let'?s\s+(?:watch|listen\s+to)|listen\s+to)\s+(?<name>.+)$",
        RegexOptions.CultureInvariant);

    private static readonly Regex HarmonyOffPattern = new(
        @"^(?:turn|switch|power|shut)\s+(?:off\s+)?(?:the\s+)?(?:tv|television|everything|it\s+all|family\s+room|harmony|entertainment(?:\s+system)?)" +
        @"(?:\s+off)?(?:\s+in\s+the\s+family\s+room)?$",
        RegexOptions.CultureInvariant);

    private static readonly Regex HarmonyListPattern = new(
        @"\bwhat\s+can\s+(?:i|we)\s+(?:watch|listen\s+to|put\s+on)\b|" +
        @"\b(?:show|list)\s+(?:me\s+)?(?:the\s+)?(?:family\s+room\s+|harmony\s+)?activities\b|" +
        @"\bharmony\s+(?:menu|activities)\b|\bwhat\s+activities\b",
        RegexOptions.CultureInvariant);

    private static readonly Regex HarmonyFiller = new(
        @"^(?:(?:hey|hi|ok|okay)\s+)?(?:jibo\s+)?(?:please\s+)?|(?:\s+(?:please|now|jibo|for\s+me))+$",
        RegexOptions.CultureInvariant);

    private static readonly Regex HarmonyTargetNoise = new(
        @"^(?:the|my|a)\s+(?=\S)|\s+(?:activity|in\s+the\s+family\s+room|on\s+the\s+tv|downstairs|upstairs)$",
        RegexOptions.CultureInvariant);

    // Extra spoken names for common Harmony activities, matched by a word in the activity's name.
    private static readonly (string Keyword, string[] Names)[] HarmonyBuiltInNames =
    [
        ("rogers", ["rogers", "cable", "cable tv"]),
        ("bell", ["bell", "satellite", "bell tv"]),
        ("nvidia", ["nvidia", "shield", "nvidia shield"]),
        ("blu ray", ["blu ray", "bluray", "movie", "a movie", "dvd"]),
        ("jubox", ["jukebox", "juke box"]),
        ("jukebox", ["jukebox", "juke box"]),
        ("cd", ["cd", "cd player", "cds"]),
        ("tape", ["tape", "tapes", "cassette", "tape deck"]),
        ("sonos", ["sonos"]),
        ("apple tv", ["apple tv", "apple"])
    ];

    internal static string? HarmonySelectEntity()
    {
        var value = Environment.GetEnvironmentVariable("OPENJIBO_HA_HARMONY")?.Trim();
        return !string.IsNullOrEmpty(value) && value.StartsWith("select.", StringComparison.OrdinalIgnoreCase) && !value.Contains('/')
            ? value
            : null;
    }

    internal static bool IsHarmonyConfigured() => HarmonySelectEntity() is not null && HomeAssistantReadConfig() is not null;

    internal static string NormalizeHarmonyText(string text)
    {
        var normalized = text.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'').Replace('-', ' ');
        normalized = NonWord.Replace(normalized, " ");
        normalized = Spaces.Replace(normalized, " ").Trim();
        normalized = HarmonyFiller.Replace(normalized, string.Empty).Trim();
        return Spaces.Replace(normalized, " ");
    }

    /// <summary>Every name Jibo accepts for one activity: its own name, without "watch"/"listen to", built-ins and your aliases.</summary>
    internal static IReadOnlyCollection<string> HarmonyNamesFor(string option, IReadOnlyDictionary<string, string>? aliases)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var full = NormalizeHarmonyText(option);
        if (full.Length == 0) return names;
        names.Add(full);
        var core = Regex.Replace(full, @"^(?:watch|listen\s+to|play)\s+", string.Empty);
        names.Add(core);
        if (core.EndsWith(" tv", StringComparison.Ordinal) && core.Length > 4) names.Add(core[..^3]);
        if (core.EndsWith(" player", StringComparison.Ordinal)) names.Add(core[..^7]);
        foreach (var (keyword, extra) in HarmonyBuiltInNames)
            if (Regex.IsMatch(full, $@"\b{Regex.Escape(keyword)}\b"))
                foreach (var name in extra) names.Add(name);
        if (aliases is not null && aliases.TryGetValue(option, out var own))
            foreach (var alias in own.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (NormalizeHarmonyText(alias) is { Length: > 0 } a)
                {
                    names.Add(a);
                    names.Add(HarmonyTargetNoise.Replace(a, string.Empty).Trim()); // "the hockey" is heard as "hockey"
                }
        return names;
    }

    /// <summary>The activity a start command names, or null. Whole-name matches only, so "turn on the kitchen light" is left alone.</summary>
    internal static string? MatchHarmonyActivity(string lowered, IReadOnlyList<string> options, IReadOnlyDictionary<string, string>? aliases)
    {
        var match = HarmonyStartPattern.Match(NormalizeHarmonyText(lowered));
        if (!match.Success) return null;
        var target = match.Groups["name"].Value;
        for (var i = 0; i < 3; i++) target = HarmonyTargetNoise.Replace(target, string.Empty).Trim();
        if (target.Length == 0) return null;

        // An exact name wins over a built-in or alias that happens to be shared ("music" vs "Sonos").
        foreach (var option in options)
            if (!IsHarmonyPowerOff(option) && NormalizeHarmonyText(option) == target) return option;
        foreach (var option in options)
        {
            if (IsHarmonyPowerOff(option)) continue;
            var names = HarmonyNamesFor(option, aliases);
            if (names.Contains(target) || names.Contains(target + " tv") ||
                (target.EndsWith(" tv", StringComparison.Ordinal) && names.Contains(target[..^3])))
                return option;
        }

        return null;
    }

    internal static bool IsHarmonyOffRequest(string lowered) => HarmonyOffPattern.IsMatch(NormalizeHarmonyText(lowered));

    internal static bool IsHarmonyListRequest(string lowered) => HarmonyListPattern.IsMatch(NormalizeHarmonyText(lowered));

    private static bool IsHarmonyPowerOff(string option) =>
        option.Equals(HarmonyPowerOffOption, StringComparison.OrdinalIgnoreCase) || option.Equals("PowerOff", StringComparison.OrdinalIgnoreCase);

    /// <summary>"Watch rogers Tv" -> "Rogers TV"; "Listen to Music" -> "Music".</summary>
    internal static string SpokenHarmonyName(string option)
    {
        var core = Regex.Replace(option.Trim(), @"^(?:watch|listen\s+to)\s+", string.Empty, RegexOptions.IgnoreCase);
        var words = core.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w =>
            w.Equals("tv", StringComparison.OrdinalIgnoreCase) || w.Equals("cd", StringComparison.OrdinalIgnoreCase)
                ? w.ToUpperInvariant()
                : w.Length > 0 && char.IsLower(w[0]) ? char.ToUpperInvariant(w[0]) + w[1..] : w);
        return string.Join(' ', words);
    }

    private async Task<JiboInteractionDecision?> TryBuildHarmonyDecisionAsync(string lowered, CancellationToken cancellationToken)
    {
        if (!IsHarmonyConfigured()) return null;
        var isList = IsHarmonyListRequest(lowered);
        var isOff = !isList && IsHarmonyOffRequest(lowered);
        var isStart = !isList && !isOff && HarmonyStartPattern.IsMatch(NormalizeHarmonyText(lowered));
        if (!isList && !isOff && !isStart) return null;

        // "Turn off the TV" while Jibo TV plays on his face stops that, as before.
        if (isOff && TvServiceUrl() is { } tvUrl && await IsTvPlayingAsync(tvUrl, cancellationToken)) return null;

        var (options, current, room, fresh) = await LoadHarmonyAsync(logger, cancellationToken);
        var aliases = JiboSettings.Load().HarmonyAliases;

        if (isStart)
        {
            if (options.Count == 0) return null; // nothing to match against: leave it to the other routes
            var option = MatchHarmonyActivity(lowered, options, aliases);
            if (option is null) return null;
            var spoken = SpokenHarmonyName(option);
            if (string.Equals(current, option, StringComparison.OrdinalIgnoreCase))
                return HarmonyDecision($"{spoken} is already on.", $"{room}\n{spoken}");
            var ok = await SelectHarmonyOptionAsync(option, cancellationToken);
            logger?.LogInformation("Harmony: start \"{Activity}\" -> {Result}.", option, ok ? "ok" : "failed");
            return ok
                ? HarmonyDecision($"Starting {spoken}.", $"{room}\n{spoken}")
                : HarmonyDecision("Home Assistant didn't answer, so I couldn't start that.", $"{room}\nNot available");
        }

        if (isOff)
        {
            if (current is not null && IsHarmonyPowerOff(current))
                return HarmonyDecision($"The {room} is already off.", $"{room}\nOff");
            var ok = await SelectHarmonyOptionAsync(HarmonyPowerOffOption, cancellationToken);
            logger?.LogInformation("Harmony: power off -> {Result}.", ok ? "ok" : "failed");
            return ok
                ? HarmonyDecision($"Okay, turning off the {room}.", $"{room}\nOff")
                : HarmonyDecision("Home Assistant didn't answer, so I couldn't turn it off.", $"{room}\nNot available");
        }

        // "What can I watch?"
        var activities = options.Where(o => !IsHarmonyPowerOff(o)).ToList();
        if (activities.Count == 0)
            return HarmonyDecision("The Harmony hub isn't answering right now. Try again in a minute.", $"{room}\nHub not answering");
        var names = activities.Select(SpokenHarmonyName).ToList();
        var list = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + ", and " + names[^1];
        var shown = await ShowHarmonyGridAsync(activities, current, room, cancellationToken);
        var stale = fresh ? string.Empty : " The hub is slow to answer, so this list may be out of date.";
        return HarmonyDecision(
            $"In the {room} I can start {list}.{(shown ? " Tap one on my screen, or just tell me." : " Just tell me which one.")}{stale}",
            shown ? room : $"{room}\n" + string.Join("\n", names.Take(10)));
    }

    /// <summary>The activity list (live, cached 60 s; the last good list if the hub has lost it), the current one and the room name.</summary>
    private static async Task<(IReadOnlyList<string> Options, string? Current, string Room, bool Fresh)> LoadHarmonyAsync(ILogger? log, CancellationToken cancellationToken)
    {
        lock (HarmonyGate)
            if (DateTimeOffset.UtcNow - harmonyFetchedAt < HarmonyCacheFor && harmonyOptions.Count > 0)
                return (harmonyOptions, harmonyCurrent, harmonyRoom ?? "family room", true);

        var fresh = false;
        try
        {
            if (HomeAssistantReadConfig() is { } config && HarmonySelectEntity() is { } entity)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(HarmonyTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(HomeAssistantBase(config.BaseUri), "api/states/" + entity));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
                using var response = await HomeAssistantHttp.SendAsync(request, timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                    var root = doc.RootElement;
                    var state = root.TryGetProperty("state", out var s) ? s.GetString() : null;
                    var attributes = root.TryGetProperty("attributes", out var a) ? a : default;
                    var list = attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array
                        ? o.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList()
                        : [];
                    var friendly = attributes.ValueKind == JsonValueKind.Object && attributes.TryGetProperty("friendly_name", out var f) ? f.GetString() : null;
                    lock (HarmonyGate)
                    {
                        harmonyCurrent = state;
                        if (!string.IsNullOrWhiteSpace(friendly))
                            harmonyRoom = Regex.Replace(friendly!, @"\s+activities$", string.Empty, RegexOptions.IgnoreCase).Trim().ToLowerInvariant();
                        // A hub that lost its activities shows only "power_off": keep the last good list.
                        if (list.Any(x => !IsHarmonyPowerOff(x)))
                        {
                            harmonyOptions = list;
                            harmonyFetchedAt = DateTimeOffset.UtcNow;
                            fresh = true;
                        }
                    }
                }
                else log?.LogWarning("Harmony: Home Assistant answered {Status} for {Entity}.", (int)response.StatusCode, entity);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            log?.LogWarning("Harmony: Home Assistant not reachable ({Error}).", exception.GetType().Name);
        }

        lock (HarmonyGate) return (harmonyOptions, harmonyCurrent, harmonyRoom ?? "family room", fresh);
    }

    private static Uri HomeAssistantBase(Uri baseUri) =>
        baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");

    /// <summary>The one change Jibo makes in Home Assistant: select.select_option on the Harmony activity selector.</summary>
    private static async Task<bool> SelectHarmonyOptionAsync(string option, CancellationToken cancellationToken)
    {
        if (HomeAssistantReadConfig() is not { } config || HarmonySelectEntity() is not { } entity) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HarmonyTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(HomeAssistantBase(config.BaseUri), "api/services/select/select_option"))
            {
                Content = JsonContent.Create(new Dictionary<string, string> { ["entity_id"] = entity, ["option"] = option })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
            using var response = await HomeAssistantHttp.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return false;
            lock (HarmonyGate) harmonyCurrent = option;
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> ShowHarmonyGridAsync(IReadOnlyList<string> activities, string? current, string room, CancellationToken cancellationToken)
    {
        if (TvServiceUrl() is not { } tvUrl) return false;
        var token = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        foreach (var old in HarmonyTapTokens.Where(t => t.Value.Expires < now).Select(t => t.Key).ToList())
            HarmonyTapTokens.TryRemove(old, out _);
        HarmonyTapTokens[token] = (activities, now.AddMinutes(10));
        var currentIndex = current is null ? -1 : activities.ToList().FindIndex(a => a.Equals(current, StringComparison.OrdinalIgnoreCase));
        return await CallTvServiceAsync(tvUrl + "/activities",
            new
            {
                title = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(room),
                items = activities.Select(SpokenHarmonyName),
                current = currentIndex,
                token
            },
            cancellationToken);
    }

    /// <summary>
    /// A tap on an activity square (sent by the TV helper): <paramref name="pick"/> is the square's number or "off".
    /// Only activities that were on the screen for this token can be started.
    /// </summary>
    public static async Task<bool> HandleHarmonyTapAsync(string? token, string? pick, ILogger? log, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || !HarmonyTapTokens.TryGetValue(token, out var entry) || entry.Expires < DateTimeOffset.UtcNow)
            return false;
        string? option = pick == "off"
            ? HarmonyPowerOffOption
            : int.TryParse(pick, out var index) && index >= 0 && index < entry.Options.Count ? entry.Options[index] : null;
        if (option is null) return false;
        var ok = await SelectHarmonyOptionAsync(option, cancellationToken);
        log?.LogInformation("Harmony: tapped \"{Activity}\" -> {Result}.", option, ok ? "ok" : "failed");
        return ok;
    }

    /// <summary>For the settings page: hub, room, current activity and every activity with the names Jibo accepts.</summary>
    public static async Task<object> DescribeHarmonyAsync(CancellationToken cancellationToken)
    {
        if (!IsHarmonyConfigured())
            return new { configured = false, entity = HarmonySelectEntity() };
        var (options, current, room, fresh) = await LoadHarmonyAsync(null, cancellationToken);
        var aliases = JiboSettings.Load().HarmonyAliases;
        return new
        {
            configured = true,
            entity = HarmonySelectEntity(),
            room,
            current,
            fresh,
            activities = options.Where(o => !IsHarmonyPowerOff(o)).Select(o => new
            {
                option = o,
                spoken = SpokenHarmonyName(o),
                aliases = aliases.TryGetValue(o, out var a) ? a : string.Empty,
                heard = HarmonyNamesFor(o, null).OrderBy(n => n.Length).ToList()
            })
        };
    }

    private JiboInteractionDecision HarmonyDecision(string speech, string screen) =>
        BuildHouseReportResponse(speech, screen) with { IntentName = HarmonyIntent };
}
