using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// "Hey Jibo, house report" / "which lights are on?": reads Home Assistant's states with a
/// long-lived token (OPENJIBO_HA_URL + OPENJIBO_HA_TOKEN in .env), then speaks the lights that
/// are on and shows them as text on Jibo's face. Read-only: it never changes anything in the house.
/// </summary>
public sealed partial class JiboInteractionService
{
    internal const string HouseReportIntent = "house_report";
    private const int MaxNamesOnScreen = 6;

    private static readonly HttpClient HomeAssistantHttp = new() { Timeout = TimeSpan.FromSeconds(6) };

    // Matched against NormalizeHouseReportText: lowercase, straight apostrophes, no punctuation or filler words.
    // "my/our/the" may come before house/home, and "things/everything/it ... going/looking/doing" may come
    // before "at home", but no other words: "how's the weather at home" stays weather.
    private const string HomeWord = @"((the|my|our)\s+)?(house|home)";

    private static readonly Regex HouseReportPattern = new(
        @"\b(house|home)\s+(report|status|update|summary|rundown|check)\b|" +
        @"\b(report|status|update|summary|rundown)\s+(on|of|for)\s+" + HomeWord + @"\b|" +
        @"\bhow('?s|\s+is|\s+are)\s+((things|everything|it|stuff)\s+)?((going|looking|doing)\s+)?((at|in|around)\s+)?" + HomeWord + @"\b|" +
        @"\bwhat('?s|\s+is)\s+(happening|going\s+on|new|up)\s+((at|in|around|with)\s+)" + HomeWord + @"\b|" +
        @"\b(anything|something)\s+(happening|going\s+on|new)\s+(at|in|around)\s+" + HomeWord + @"\b|" +
        @"\b(which|what)\s+lights\s+(are\s+)?on\b|" +
        @"\bare\s+(any|the)\s+lights\s+(still\s+)?on\b|" +
        @"\blights?\s+report\b|" +
        // Indoor temperature goes to the house report, not the weather.
        @"\b(temperature|temp|tempature)\s+(inside|indoors|in\s+the\s+(house|home))\b|" +
        @"\b(inside|indoor)\s+(temperature|temp|tempature)\b|" +
        @"\b(how|what)\b.*\b(inside|indoors)(\s+the\s+(house|home))?$|" +
        @"\b(how|what)\b.*\binside\s+the\s+(house|home)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex HouseReportFiller = new(
        @"\b(please|jibo|hey|hi|ok|okay|so|um|uh|now|right\s+now|today)\b", RegexOptions.CultureInvariant);

    private static readonly Regex NonWord = new(@"[^\p{L}\p{N}'\s]+", RegexOptions.CultureInvariant);

    internal static string NormalizeHouseReportText(string text)
    {
        var normalized = text.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'');
        normalized = NonWord.Replace(normalized, " ");
        normalized = HouseReportFiller.Replace(normalized, " ");
        return Spaces.Replace(normalized, " ").Trim();
    }

    // "How's the temperature" with no place or day: the inside temperature, not the weather.
    private static readonly Regex InsideTemperaturePattern = new(
        @"^how('?s|\s+is)\s+the\s+(temperature|temp|tempature)(\s+(here|in\s+here|at\s+home|in\s+the\s+(house|home)))?$",
        RegexOptions.CultureInvariant);

    private static readonly Regex InsideTemperatureFiller = new(
        @"\b(please|jibo|hey|hi|ok|okay)\b", RegexOptions.CultureInvariant);

    internal static bool IsInsideTemperatureRequest(string lowered)
    {
        if (string.IsNullOrWhiteSpace(lowered)) return false;
        var normalized = NonWord.Replace(lowered.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\''), " ");
        normalized = Spaces.Replace(InsideTemperatureFiller.Replace(normalized, " "), " ").Trim();
        return InsideTemperaturePattern.IsMatch(normalized);
    }

    internal static bool IsHouseReportRequest(string lowered) =>
        !string.IsNullOrWhiteSpace(lowered) && HouseReportPattern.IsMatch(NormalizeHouseReportText(lowered));

    private static (Uri BaseUri, string Token)? HomeAssistantReadConfig()
    {
        var url = Environment.GetEnvironmentVariable("OPENJIBO_HA_URL")?.Trim().TrimEnd('/');
        var token = Environment.GetEnvironmentVariable("OPENJIBO_HA_TOKEN")?.Trim();
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token) ||
            url.Equals("off", StringComparison.OrdinalIgnoreCase)) return null;
        return Uri.TryCreate(url + "/", UriKind.Absolute, out var uri) ? (uri, token) : null;
    }

    /// <summary>OPENJIBO_HA_INSIDE_SENSORS: comma-separated entity ids to average for the inside temperature.</summary>
    internal static IReadOnlyList<string> HomeAssistantInsideSensors() =>
        (Environment.GetEnvironmentVariable("OPENJIBO_HA_INSIDE_SENSORS") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsHouseReportConfigured() => HomeAssistantReadConfig() is not null;

    private static readonly TimeSpan HouseReportTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The house report, or with <paramref name="temperatureOnly"/> just the inside temperature
    /// ("how's the temperature"): same Home Assistant read, no lights or warnings.
    /// </summary>
    private async Task<JiboInteractionDecision> BuildHouseReportDecisionAsync(
        CancellationToken cancellationToken, bool temperatureOnly = false)
    {
        if (HomeAssistantReadConfig() is not { } config)
        {
            logger?.LogWarning("House report: Home Assistant is not configured (OPENJIBO_HA_URL / OPENJIBO_HA_TOKEN).");
            return BuildHouseReportResponse(
                "I can't give a house report because Home Assistant isn't set up.",
                "House\nHome Assistant\nnot set up");
        }

        string speech;
        string screen;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HouseReportTimeout);

            var baseUri = config.BaseUri.AbsoluteUri.EndsWith('/')
                ? config.BaseUri
                : new Uri(config.BaseUri.AbsoluteUri + "/");
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, "api/states"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
            using var response = await HomeAssistantHttp.SendAsync(request, timeout.Token);

            var status = (int)response.StatusCode;
            if (status is 401 or 403)
            {
                logger?.LogWarning("House report: Home Assistant refused access ({Status}).", status);
                speech = "I couldn't get the house report. Home Assistant didn't let me in.";
                screen = "House\nHome Assistant\naccess denied";
            }
            else if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("House report: Home Assistant answered {Status}.", status);
                speech = "I couldn't get the house report right now.";
                screen = "House\nHome Assistant\nunavailable";
            }
            else
            {
                var json = await response.Content.ReadAsStringAsync(timeout.Token);
                var areas = temperatureOnly ? null : await ReadLightAreasAsync(baseUri, config.Token, timeout.Token);
                IReadOnlyList<HouseLight> lights;
                HouseTemperature temperature;
                IReadOnlyList<HouseWarning> warnings;
                IReadOnlyList<HouseAlert> alerts;
                try
                {
                    lights = ReadLightItems(json, areas, HomeAssistantNameAliases());
                    temperature = ReadTemperature(json, HomeAssistantInsideSensors());
                    warnings = ReadHouseWarnings(json, HouseWarningLimits());
                    alerts = ReadPowerAlerts(json, HousePowerSettingsFromEnvironment(), HomeAssistantNameAliases());
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException)
                {
                    logger?.LogWarning("House report: could not read Home Assistant's response ({Error}).", exception.GetType().Name);
                    return BuildHouseReportResponse(
                        "I couldn't get the house report right now.",
                        "House\nHome Assistant\nbad response");
                }

                logger?.LogInformation("House report: {On} of {Total} lights on; inside {Inside}, target {Target}.",
                    lights.Count(l => l.On), lights.Count, temperature.Inside, temperature.Target);
                foreach (var warning in warnings)
                    logger?.LogWarning("House report: {Name} is {Value} (limit {Limit}).", warning.Name, warning.Value, warning.Limit);
                foreach (var alert in alerts)
                    logger?.LogWarning("House report: {Alert}", alert.Speech);
                if (temperatureOnly)
                {
                    speech = temperature.IsEmpty
                        ? "I can't see an inside temperature in Home Assistant."
                        : BuildTemperatureSpeech(temperature);
                    screen = temperature.IsEmpty ? "Inside\nNo temperature" : "Inside\n" + BuildTemperatureScreen(temperature);
                }
                else
                {
                    speech = AppendLine(BuildLightsSpeech(lights), BuildTemperatureSpeech(temperature), " ");
                    // Order: temperature warnings, then UPS, then low batteries, then the report.
                    speech = PrependWarningSpeech(warnings, PrependAlertSpeech(alerts, speech));
                    screen = AppendLine(BuildLightsScreen(lights), BuildTemperatureScreen(temperature), "\n");
                    screen = InsertWarningScreen(warnings, InsertAlertScreen(alerts, screen));
                }
            }
        }
        catch (Exception exception) when (
            exception is HttpRequestException or OperationCanceledException &&
            !cancellationToken.IsCancellationRequested)
        {
            // Network failure or our 5-second timeout (TaskCanceledException is an OperationCanceledException).
            logger?.LogWarning("House report: could not reach Home Assistant ({Error}).", exception.GetType().Name);
            speech = "I couldn't reach Home Assistant just now. Try again in a moment.";
            screen = "House\nHome Assistant\nnot reachable";
        }

        return BuildHouseReportResponse(speech, screen);
    }

    private static JiboInteractionDecision BuildHouseReportResponse(string speech, string screen)
    {
        var decision = ChitchatStateMachine.BuildKnowledgeSearchResponseDecision(speech);
        var payload = decision.SkillPayload is null
            ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(decision.SkillPayload, StringComparer.OrdinalIgnoreCase);
        payload[ScreenTextPayloadKey] = screen;
        return decision with { IntentName = HouseReportIntent, SkillPayload = payload };
    }

    /// <summary>Lights that are on (friendly names) and how many lights there are, from /api/states.</summary>
    internal static (IReadOnlyList<string> On, int Total) ReadLights(string statesJson)
    {
        var lights = ReadLightItems(statesJson);
        return (lights.Where(l => l.On).Select(l => l.Name).ToList(), lights.Count);
    }

    /// <summary>
    /// Each light's Home Assistant area, from the read-only template API. Rooms are optional: on any
    /// failure the report just lists the lights without rooms.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>?> ReadLightAreasAsync(
        Uri baseUri, string token, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "api/template"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new Dictionary<string, string> { ["template"] = LightAreasTemplate }),
                System.Text.Encoding.UTF8, "application/json");
            using var response = await HomeAssistantHttp.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogInformation("House report: no light rooms (template API answered {Status}).", (int)response.StatusCode);
                return null;
            }

            return ParseLightAreas(await response.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (Exception exception) when (
            exception is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger?.LogInformation("House report: no light rooms ({Error}).", exception.GetType().Name);
            return null;
        }
    }

    /// <summary>Inside temperature, thermostat target (single value or heat/cool range) and unit, from /api/states.</summary>
    internal readonly record struct HouseTemperature(double? Inside, double? Target, double? TargetLow, double? TargetHigh, string? Unit)
    {
        public bool IsEmpty => Inside is null && Target is null && TargetLow is null && TargetHigh is null;
    }

    /// <summary>
    /// The first climate.* entity (by entity id) that reports values gives the target temperature.
    /// Inside temperature: when <paramref name="insideSensors"/> lists entity ids (OPENJIBO_HA_INSIDE_SENSORS),
    /// it is the average of just those, falling back to the thermostat's reading if none of them reports a
    /// number. Otherwise it is the thermostat's current_temperature, or else the average of every sensor.*
    /// entity whose device_class is "temperature".
    /// </summary>
    internal static HouseTemperature ReadTemperature(string statesJson, IReadOnlyCollection<string>? insideSensors = null)
    {
        var chosen = insideSensors is { Count: > 0 }
            ? new HashSet<string>(insideSensors, StringComparer.OrdinalIgnoreCase)
            : null;
        using var document = JsonDocument.Parse(statesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return default;

        var climates = new List<(string Id, double? Current, double? Target, double? Low, double? High)>();
        var sensors = new List<double>();
        string? sensorUnit = null;
        var chosenReadings = new List<double>();
        string? chosenUnit = null;

        foreach (var entity in document.RootElement.EnumerateArray())
        {
            if (entity.ValueKind != JsonValueKind.Object) continue;
            var id = entity.TryGetProperty("entity_id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
            if (id is null) continue;
            var state = entity.TryGetProperty("state", out var stateElement) && stateElement.ValueKind == JsonValueKind.String
                ? stateElement.GetString()
                : null;
            if (state is "unavailable" or "unknown") continue;
            if (!entity.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object)
                continue;

            if (chosen is not null && chosen.Contains(id))
            {
                if (double.TryParse(state, NumberStyles.Float, CultureInfo.InvariantCulture, out var chosenReading) &&
                    double.IsFinite(chosenReading))
                {
                    chosenReadings.Add(chosenReading);
                    if (chosenUnit is null &&
                        attributes.TryGetProperty("unit_of_measurement", out var chosenUnitElement) &&
                        chosenUnitElement.ValueKind == JsonValueKind.String)
                        chosenUnit = chosenUnitElement.GetString();
                }

                if (!id.StartsWith("climate.", StringComparison.OrdinalIgnoreCase)) continue;
            }

            if (id.StartsWith("climate.", StringComparison.OrdinalIgnoreCase))
            {
                var current = ReadNumber(attributes, "current_temperature");
                var setPoint = ReadNumber(attributes, "temperature");
                var low = ReadNumber(attributes, "target_temp_low");
                var high = ReadNumber(attributes, "target_temp_high");
                if (current is not null || setPoint is not null || low is not null || high is not null)
                    climates.Add((id, current, setPoint, low, high));
            }
            else if (id.StartsWith("sensor.", StringComparison.OrdinalIgnoreCase) &&
                     attributes.TryGetProperty("device_class", out var deviceClass) &&
                     deviceClass.ValueKind == JsonValueKind.String &&
                     string.Equals(deviceClass.GetString(), "temperature", StringComparison.OrdinalIgnoreCase) &&
                     double.TryParse(state, NumberStyles.Float, CultureInfo.InvariantCulture, out var reading) &&
                     double.IsFinite(reading))
            {
                sensors.Add(reading);
                if (sensorUnit is null &&
                    attributes.TryGetProperty("unit_of_measurement", out var unit) && unit.ValueKind == JsonValueKind.String)
                    sensorUnit = unit.GetString();
            }
        }

        climates.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
        double? inside;
        string? unitOut;
        if (chosen is not null)
        {
            // Only the listed sensors: never mix in the rest (garage, server room, freezer...).
            inside = chosenReadings.Count > 0 ? chosenReadings.Average() : climates.FirstOrDefault(c => c.Current is not null).Current;
            unitOut = chosenReadings.Count > 0 ? chosenUnit : null;
        }
        else
        {
            inside = climates.FirstOrDefault(c => c.Current is not null).Current;
            if (inside is null && sensors.Count > 0) inside = sensors.Average();
            unitOut = sensorUnit;
        }
        var thermostat = climates.FirstOrDefault(c => c.Target is not null || c.Low is not null || c.High is not null);
        var target = thermostat.Target;
        var (targetLow, targetHigh) = target is null ? (thermostat.Low, thermostat.High) : (null, null);
        // A one-sided range is just a single target.
        if (targetLow is null ^ targetHigh is null)
        {
            target = targetLow ?? targetHigh;
            (targetLow, targetHigh) = (null, null);
        }

        return new HouseTemperature(inside, target, targetLow, targetHigh, unitOut);
    }

    private static double? ReadNumber(JsonElement attributes, string name) =>
        attributes.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : null;

    private static string Degrees(double value) =>
        Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);

    private static string ScreenDegrees(double value, string? unit) =>
        Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.#", CultureInfo.InvariantCulture) +
        (string.IsNullOrWhiteSpace(unit) ? "°" : unit.Trim());

    /// <summary>"It's 21 degrees inside, the thermostat is set to 22." Empty when there is no temperature data.</summary>
    internal static string BuildTemperatureSpeech(HouseTemperature temperature)
    {
        string? setting = temperature.Target is { } target
            ? $"the thermostat is set to {Degrees(target)}"
            : temperature is { TargetLow: { } low, TargetHigh: { } high }
                ? $"the thermostat is set between {Degrees(low)} and {Degrees(high)}"
                : null;

        if (temperature.Inside is { } inside)
            return setting is null ? $"It's {Degrees(inside)} degrees inside." : $"It's {Degrees(inside)} degrees inside, {setting}.";
        return setting is null ? "" : $"The {setting["the ".Length..]}.";
    }

    /// <summary>"Inside: 21°C" / "Thermostat: 22°C" lines, or empty when there is no temperature data.</summary>
    internal static string BuildTemperatureScreen(HouseTemperature temperature)
    {
        var lines = new List<string>();
        if (temperature.Inside is { } inside) lines.Add($"Inside: {ScreenDegrees(inside, temperature.Unit)}");
        if (temperature.Target is { } target)
            lines.Add($"Thermostat: {ScreenDegrees(target, temperature.Unit)}");
        else if (temperature is { TargetLow: { } low, TargetHigh: { } high })
            lines.Add($"Thermostat: {ScreenDegrees(low, temperature.Unit)}–{ScreenDegrees(high, temperature.Unit)}");
        return string.Join("\n", lines);
    }

    internal const string ServerRoomSensor = "sensor.server_room_temperature";
    internal const string GarageFreezerSensor = "sensor.garaz_garaz_freezer_temperature";
    internal const double DefaultServerRoomMax = 30;
    internal const double DefaultFreezerMax = -10;

    /// <summary>A watched temperature sensor, the name Jibo says for it, and the highest temperature that is still fine.</summary>
    internal readonly record struct HouseWarningLimit(string EntityId, string Name, double Max);

    internal readonly record struct HouseWarning(string Name, double Value, double Limit, string? Unit);

    /// <summary>Server room (OPENJIBO_HA_SERVER_ROOM_MAX, default 30) and garage freezer (OPENJIBO_HA_FREEZER_MAX, default -10).</summary>
    internal static IReadOnlyList<HouseWarningLimit> HouseWarningLimits() =>
    [
        new(ServerRoomSensor, "the server room", ReadLimit("OPENJIBO_HA_SERVER_ROOM_MAX", DefaultServerRoomMax)),
        new(GarageFreezerSensor, "the garage freezer", ReadLimit("OPENJIBO_HA_FREEZER_MAX", DefaultFreezerMax)),
    ];

    private static double ReadLimit(string variable, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(variable)?.Trim(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : fallback;

    /// <summary>The watched sensors that are above their limit, in the order of <paramref name="limits"/>. Unavailable sensors are skipped.</summary>
    internal static IReadOnlyList<HouseWarning> ReadHouseWarnings(string statesJson, IReadOnlyList<HouseWarningLimit> limits)
    {
        var warnings = new List<HouseWarning>();
        using var document = JsonDocument.Parse(statesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return warnings;

        var readings = new Dictionary<string, (double Value, string? Unit)>(StringComparer.OrdinalIgnoreCase);
        foreach (var entity in document.RootElement.EnumerateArray())
        {
            if (entity.ValueKind != JsonValueKind.Object ||
                !entity.TryGetProperty("entity_id", out var idElement) || idElement.ValueKind != JsonValueKind.String ||
                !entity.TryGetProperty("state", out var stateElement) || stateElement.ValueKind != JsonValueKind.String ||
                !double.TryParse(stateElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value))
                continue;
            var unit = entity.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object &&
                       attributes.TryGetProperty("unit_of_measurement", out var unitElement) && unitElement.ValueKind == JsonValueKind.String
                ? unitElement.GetString()
                : null;
            readings[idElement.GetString()!] = (value, unit);
        }

        foreach (var limit in limits)
        {
            if (readings.TryGetValue(limit.EntityId, out var reading) && reading.Value > limit.Max)
                warnings.Add(new HouseWarning(limit.Name, reading.Value, limit.Max, reading.Unit));
        }

        return warnings;
    }

    private static string SpokenDegrees(double value)
    {
        var rounded = Math.Round(value, 1, MidpointRounding.AwayFromZero);
        var text = Math.Abs(rounded).ToString("0.#", CultureInfo.InvariantCulture);
        return rounded < 0 ? "minus " + text : text;
    }

    /// <summary>"Warning, the server room is 31.2 degrees." sentences before the report.</summary>
    internal static string PrependWarningSpeech(IReadOnlyList<HouseWarning> warnings, string speech)
    {
        if (warnings.Count == 0) return speech;
        var sentences = warnings.Select(w => $"Warning, {w.Name} is {SpokenDegrees(w.Value)} degrees.");
        return string.Join(" ", sentences) + " " + speech;
    }

    /// <summary>"! Server room: 31.2°C" lines right under the "House" title.</summary>
    internal static string InsertWarningScreen(IReadOnlyList<HouseWarning> warnings, string screen)
    {
        if (warnings.Count == 0) return screen;
        var lines = warnings.Select(w =>
        {
            var name = w.Name.StartsWith("the ", StringComparison.Ordinal) ? w.Name["the ".Length..] : w.Name;
            return $"! {char.ToUpperInvariant(name[0])}{name[1..]}: {ScreenDegrees(w.Value, w.Unit)}";
        });
        var split = screen.IndexOf('\n');
        return split < 0
            ? screen + "\n" + string.Join("\n", lines)
            : screen[..split] + "\n" + string.Join("\n", lines) + screen[split..];
    }

    private static string AppendLine(string text, string extra, string separator) =>
        string.IsNullOrEmpty(extra) ? text : text + separator + extra;

    internal static string BuildHouseReportSpeech(IReadOnlyList<string> on, int total)
    {
        if (total == 0) return "I can't see any lights in Home Assistant.";
        if (on.Count == 0) return $"All {total} lights in the house are off.";
        if (on.Count == 1) return $"Only one light is on: {on[0]}. The other {total - 1} are off.";
        var names = on.Count <= MaxNamesOnScreen
            ? string.Join(", ", on.Take(on.Count - 1)) + " and " + on[^1]
            : string.Join(", ", on.Take(MaxNamesOnScreen)) + $" and {on.Count - MaxNamesOnScreen} more";
        return $"{on.Count} of {total} lights are on: {names}.";
    }

    internal static string BuildHouseReportScreen(IReadOnlyList<string> on, int total)
    {
        var lines = new List<string> { "House", $"Lights on: {on.Count} / {total}" };
        lines.AddRange(on.Take(MaxNamesOnScreen));
        if (on.Count > MaxNamesOnScreen) lines.Add($"+{on.Count - MaxNamesOnScreen} more");
        return string.Join("\n", lines);
    }
}
