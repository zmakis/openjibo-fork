using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Power warnings at the start of the house report:
/// <list type="bullet">
/// <item>The UPS (NUT sensors, default sensor.server_room_ups1_*): on battery, or charge below
/// OPENJIBO_HA_UPS_MIN_CHARGE (default 50), with the minutes of runtime left.</item>
/// <item>Any battery sensor (device_class battery, %) below OPENJIBO_HA_BATTERY_MIN (default 20), and battery
/// binary sensors reporting low. OPENJIBO_HA_BATTERY_IGNORE lists entity ids to leave out (e.g. a phone).</item>
/// </list>
/// </summary>
public sealed partial class JiboInteractionService
{
    internal const string DefaultUpsPrefix = "sensor.server_room_ups1";
    internal const string DefaultUpsName = "UPS 1";
    internal const double DefaultUpsMinCharge = 50;
    internal const double DefaultBatteryMin = 20;
    private const int MaxBatteriesSpoken = 4;
    private const int MaxBatteriesOnScreen = 3;

    internal readonly record struct HousePowerSettings(
        string UpsPrefix, string UpsName, double UpsMinCharge, double BatteryMin, IReadOnlyCollection<string> BatteryIgnore);

    /// <summary>One warning: what Jibo says and the line shown under the "House" title.</summary>
    internal readonly record struct HouseAlert(string Speech, string Screen);

    private static readonly Regex BatteryWords = new(
        @"\s*\b(battery\s+level|battery)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static HousePowerSettings HousePowerSettingsFromEnvironment()
    {
        var prefix = Environment.GetEnvironmentVariable("OPENJIBO_HA_UPS")?.Trim();
        var name = Environment.GetEnvironmentVariable("OPENJIBO_HA_UPS_NAME")?.Trim();
        var ignore = (Environment.GetEnvironmentVariable("OPENJIBO_HA_BATTERY_IGNORE") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new HousePowerSettings(
            string.IsNullOrEmpty(prefix) ? DefaultUpsPrefix : prefix,
            string.IsNullOrEmpty(name) ? DefaultUpsName : name,
            ReadLimit("OPENJIBO_HA_UPS_MIN_CHARGE", DefaultUpsMinCharge),
            ReadLimit("OPENJIBO_HA_BATTERY_MIN", DefaultBatteryMin),
            new HashSet<string>(ignore, StringComparer.OrdinalIgnoreCase));
    }

    private sealed record PowerEntity(string Id, string? State, string Name, string? DeviceClass, string? Unit);

    /// <summary>UPS warning first, then one low-battery warning for all low sensors. Unavailable sensors are skipped.</summary>
    internal static IReadOnlyList<HouseAlert> ReadPowerAlerts(
        string statesJson, HousePowerSettings settings, IReadOnlyDictionary<string, string>? aliases = null)
    {
        var entities = ReadPowerEntities(statesJson);
        var alerts = new List<HouseAlert>();

        var ups = UpsAlert(entities, settings);
        if (ups is { } upsAlert) alerts.Add(upsAlert);

        var upsCharge = settings.UpsPrefix + "_battery_charge";
        var low = new List<(string Name, double? Percent)>();
        foreach (var entity in entities.Values.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.Equals(entity.DeviceClass, "battery", StringComparison.OrdinalIgnoreCase) ||
                entity.Id.Equals(upsCharge, StringComparison.OrdinalIgnoreCase) ||
                entity.Id.StartsWith(settings.UpsPrefix + "_", StringComparison.OrdinalIgnoreCase) ||
                settings.BatteryIgnore.Contains(entity.Id))
                continue;

            var name = Alias(CleanName(BatteryWords.Replace(entity.Name, "")), aliases);
            if (name.Length == 0) name = entity.Id;
            if (entity.Id.StartsWith("sensor.", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entity.Unit, "%", StringComparison.Ordinal) &&
                double.TryParse(entity.State, NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) &&
                double.IsFinite(percent) && percent < settings.BatteryMin)
                low.Add((name, percent));
            else if (entity.Id.StartsWith("binary_sensor.", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(entity.State, "on", StringComparison.OrdinalIgnoreCase))
                low.Add((name, null));
        }

        if (low.Count > 0)
        {
            var spoken = low.Take(MaxBatteriesSpoken).Select(l => l.Percent is { } p ? $"{l.Name} {Percent(p)} percent" : $"{l.Name}").ToList();
            if (low.Count > MaxBatteriesSpoken) spoken.Add($"{low.Count - MaxBatteriesSpoken} more");
            var screenLines = low.Take(MaxBatteriesOnScreen).Select(l => l.Percent is { } p ? $"! Low battery: {l.Name} {Percent(p)}%" : $"! Low battery: {l.Name}").ToList();
            if (low.Count > MaxBatteriesOnScreen) screenLines.Add($"! +{low.Count - MaxBatteriesOnScreen} more low batteries");
            alerts.Add(new HouseAlert($"Low battery: {JoinLightNames(spoken)}.", string.Join("\n", screenLines)));
        }

        return alerts;
    }

    private static HouseAlert? UpsAlert(IReadOnlyDictionary<string, PowerEntity> entities, HousePowerSettings settings)
    {
        double? Number(string suffix) =>
            entities.TryGetValue(settings.UpsPrefix + suffix, out var e) &&
            double.TryParse(e.State, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)
                ? v
                : null;

        var flags = entities.TryGetValue(settings.UpsPrefix + "_status_data", out var status) && status.State is { } s &&
                    s is not ("unavailable" or "unknown")
            ? s.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            : [];
        var onBattery = flags.Contains("OB", StringComparer.OrdinalIgnoreCase);
        var lowBattery = flags.Contains("LB", StringComparer.OrdinalIgnoreCase);
        var charge = Number("_battery_charge");
        var runtime = Number("_battery_runtime");
        var chargeLow = charge is { } c && c < settings.UpsMinCharge;
        if (!onBattery && !lowBattery && !chargeLow) return null;

        var minutes = runtime is { } r && r >= 0 ? (int)Math.Round(r / 60, MidpointRounding.AwayFromZero) : (int?)null;
        var spokenParts = new List<string>();
        var screenParts = new List<string>();
        if (charge is { } pct)
        {
            spokenParts.Add($"{Percent(pct)} percent");
            screenParts.Add($"{Percent(pct)}%");
        }

        if (minutes is { } m)
        {
            spokenParts.Add(m == 1 ? "about 1 minute left" : $"about {m} minutes left");
            screenParts.Add($"{m} min");
        }

        var detail = spokenParts.Count > 0 ? ": " + string.Join(", ", spokenParts) : "";
        var screenDetail = screenParts.Count > 0 ? ": " + string.Join(", ", screenParts) : "";
        return onBattery || lowBattery
            ? new HouseAlert(
                $"Warning, {settings.UpsName} is on battery{(lowBattery ? " and the battery is low" : "")}{detail}.",
                $"! {settings.UpsName} on battery{screenDetail}")
            : new HouseAlert(
                $"Warning, {settings.UpsName} battery is low{detail}.",
                $"! {settings.UpsName} battery{screenDetail}");
    }

    private static string Percent(double value) =>
        Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);

    private static Dictionary<string, PowerEntity> ReadPowerEntities(string statesJson)
    {
        var entities = new Dictionary<string, PowerEntity>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(statesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return entities;

        foreach (var entity in document.RootElement.EnumerateArray())
        {
            if (entity.ValueKind != JsonValueKind.Object ||
                !entity.TryGetProperty("entity_id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                continue;
            var id = idElement.GetString()!;
            if (!id.StartsWith("sensor.", StringComparison.OrdinalIgnoreCase) &&
                !id.StartsWith("binary_sensor.", StringComparison.OrdinalIgnoreCase))
                continue;
            var state = entity.TryGetProperty("state", out var stateElement) && stateElement.ValueKind == JsonValueKind.String
                ? stateElement.GetString()
                : null;
            if (state is "unavailable" or "unknown") continue;

            string? name = null, deviceClass = null, unit = null;
            if (entity.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object)
            {
                if (attributes.TryGetProperty("friendly_name", out var f) && f.ValueKind == JsonValueKind.String) name = f.GetString();
                if (attributes.TryGetProperty("device_class", out var d) && d.ValueKind == JsonValueKind.String) deviceClass = d.GetString();
                if (attributes.TryGetProperty("unit_of_measurement", out var u) && u.ValueKind == JsonValueKind.String) unit = u.GetString();
            }

            entities[id] = new PowerEntity(id, state, CleanName(name ?? ""), deviceClass, unit);
        }

        return entities;
    }

    /// <summary>Alert sentences before the report (after any temperature warnings, which are prepended later).</summary>
    internal static string PrependAlertSpeech(IReadOnlyList<HouseAlert> alerts, string speech) =>
        alerts.Count == 0 ? speech : string.Join(" ", alerts.Select(a => a.Speech)) + " " + speech;

    /// <summary>Alert lines right under the "House" title.</summary>
    internal static string InsertAlertScreen(IReadOnlyList<HouseAlert> alerts, string screen)
    {
        if (alerts.Count == 0) return screen;
        var lines = string.Join("\n", alerts.Select(a => a.Screen));
        var split = screen.IndexOf('\n');
        return split < 0 ? screen + "\n" + lines : screen[..split] + "\n" + lines + screen[split..];
    }
}
