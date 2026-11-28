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

    private static readonly Regex HouseReportPattern = new(
        @"\b(house|home)\s+(report|status|update)\b|" +
        @"\bhow('?s|\s+is)\s+(the\s+)?(house|home)\b|" +
        @"\b(which|what)\s+lights\s+(are\s+)?on\b|" +
        @"\bare\s+(any|the)\s+lights\s+(still\s+)?on\b|" +
        @"\blights?\s+report\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsHouseReportRequest(string lowered) =>
        !string.IsNullOrWhiteSpace(lowered) && HouseReportPattern.IsMatch(lowered);

    private static (Uri BaseUri, string Token)? HomeAssistantReadConfig()
    {
        var url = Environment.GetEnvironmentVariable("OPENJIBO_HA_URL")?.Trim().TrimEnd('/');
        var token = Environment.GetEnvironmentVariable("OPENJIBO_HA_TOKEN")?.Trim();
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token) ||
            url.Equals("off", StringComparison.OrdinalIgnoreCase)) return null;
        return Uri.TryCreate(url + "/", UriKind.Absolute, out var uri) ? (uri, token) : null;
    }

    private static bool IsHouseReportConfigured() => HomeAssistantReadConfig() is not null;

    private static readonly TimeSpan HouseReportTimeout = TimeSpan.FromSeconds(5);

    private async Task<JiboInteractionDecision> BuildHouseReportDecisionAsync(CancellationToken cancellationToken)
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
                (IReadOnlyList<string> On, int Total) lights;
                HouseTemperature temperature;
                try
                {
                    lights = ReadLights(json);
                    temperature = ReadTemperature(json);
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException)
                {
                    logger?.LogWarning("House report: could not read Home Assistant's response ({Error}).", exception.GetType().Name);
                    return BuildHouseReportResponse(
                        "I couldn't get the house report right now.",
                        "House\nHome Assistant\nbad response");
                }

                logger?.LogInformation("House report: {On} of {Total} lights on; inside {Inside}, target {Target}.",
                    lights.On.Count, lights.Total, temperature.Inside, temperature.Target);
                speech = AppendLine(BuildHouseReportSpeech(lights.On, lights.Total), BuildTemperatureSpeech(temperature), " ");
                screen = AppendLine(BuildHouseReportScreen(lights.On, lights.Total), BuildTemperatureScreen(temperature), "\n");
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
        var on = new List<string>();
        var total = 0;
        using var document = JsonDocument.Parse(statesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return (on, 0);

        foreach (var entity in document.RootElement.EnumerateArray())
        {
            var id = entity.TryGetProperty("entity_id", out var idElement) ? idElement.GetString() : null;
            if (id is null || !id.StartsWith("light.", StringComparison.OrdinalIgnoreCase)) continue;
            var state = entity.TryGetProperty("state", out var stateElement) ? stateElement.GetString() : null;
            if (state is "unavailable" or "unknown") continue;
            // Light groups would count their members twice.
            if (entity.TryGetProperty("attributes", out var attributes) &&
                attributes.TryGetProperty("entity_id", out var members) && members.ValueKind == JsonValueKind.Array)
                continue;

            total++;
            if (!string.Equals(state, "on", StringComparison.OrdinalIgnoreCase)) continue;
            var name = attributes.ValueKind == JsonValueKind.Object &&
                       attributes.TryGetProperty("friendly_name", out var friendly) &&
                       friendly.ValueKind == JsonValueKind.String
                ? friendly.GetString()
                : null;
            on.Add(string.IsNullOrWhiteSpace(name) ? id["light.".Length..].Replace('_', ' ') : name.Trim());
        }

        on.Sort(StringComparer.OrdinalIgnoreCase);
        return (on, total);
    }

    /// <summary>Inside temperature, thermostat target (single value or heat/cool range) and unit, from /api/states.</summary>
    internal readonly record struct HouseTemperature(double? Inside, double? Target, double? TargetLow, double? TargetHigh, string? Unit)
    {
        public bool IsEmpty => Inside is null && Target is null && TargetLow is null && TargetHigh is null;
    }

    /// <summary>
    /// The first climate.* entity (by entity id) that reports values gives the inside and target temperature.
    /// If no thermostat reports a current temperature, the inside temperature is the average of the
    /// sensor.* entities whose device_class is "temperature".
    /// </summary>
    internal static HouseTemperature ReadTemperature(string statesJson)
    {
        using var document = JsonDocument.Parse(statesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return default;

        var climates = new List<(string Id, double? Current, double? Target, double? Low, double? High)>();
        var sensors = new List<double>();
        string? sensorUnit = null;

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
        double? inside = climates.FirstOrDefault(c => c.Current is not null).Current;
        if (inside is null && sensors.Count > 0) inside = sensors.Average();
        var thermostat = climates.FirstOrDefault(c => c.Target is not null || c.Low is not null || c.High is not null);
        var target = thermostat.Target;
        var (targetLow, targetHigh) = target is null ? (thermostat.Low, thermostat.High) : (null, null);
        // A one-sided range is just a single target.
        if (targetLow is null ^ targetHigh is null)
        {
            target = targetLow ?? targetHigh;
            (targetLow, targetHigh) = (null, null);
        }

        return new HouseTemperature(inside, target, targetLow, targetHigh, sensorUnit);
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
