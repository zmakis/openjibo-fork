using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Turns Home Assistant's light entities into the list Jibo reads out:
/// <list type="bullet">
/// <item>A room group (a light group that is not house-wide) stands in for its members, so a member is never
/// listed next to its group. A house-wide group ("All lights": its members overlap two or more smaller
/// groups) is left out, since it would hide every other light.</item>
/// <item>Bulbs of one fixture ("Dinning cendelier b1", "b2", "Dinning cendlier b3") become one light
/// ("Dinning cendelier"), even when the bulb names differ by a typo.</item>
/// <item>Lights with the same friendly name (one light exposed by two integrations) are listed once.</item>
/// <item>Each light gets its Home Assistant area as its room, or a room whose name starts the light's name.</item>
/// <item>OPENJIBO_HA_NAME_ALIASES ("Dinning cendelier=Dining chandelier;Familly room=Family room") renames
/// lights and rooms for speech.</item>
/// </list>
/// </summary>
public sealed partial class JiboInteractionService
{
    private const int MaxSpokenLights = 10;

    internal readonly record struct HouseLight(string Name, string? Room, bool On);

    private static readonly Regex BulbSuffix = new(
        @"^(?<base>.+?)\s+(?:b|bulb)\s*\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    private sealed record LightEntity(string Id, string Name, string? State, string? Area, IReadOnlyList<string>? Members)
    {
        public bool IsAvailable => State is not ("unavailable" or "unknown" or null);
        public bool IsOn => string.Equals(State, "on", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>OPENJIBO_HA_NAME_ALIASES: "From=To;From=To", matched on the whole name, case-insensitively.</summary>
    internal static IReadOnlyDictionary<string, string> HomeAssistantNameAliases() =>
        ParseNameAliases(Environment.GetEnvironmentVariable("OPENJIBO_HA_NAME_ALIASES"));

    internal static IReadOnlyDictionary<string, string> ParseNameAliases(string? text)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = pair.IndexOf('=');
            if (split <= 0) continue;
            var from = CleanName(pair[..split]);
            var to = CleanName(pair[(split + 1)..]);
            if (from.Length > 0 && to.Length > 0) aliases[from] = to;
        }

        return aliases;
    }

    /// <summary>Template for POST /api/template: one "entity_id|area name" line per light.</summary>
    internal const string LightAreasTemplate =
        "{% for s in states.light %}{{ s.entity_id }}|{{ area_name(s.entity_id) or '' }}\n{% endfor %}";

    internal static IReadOnlyDictionary<string, string> ParseLightAreas(string templateOutput)
    {
        var areas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in templateOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = line.IndexOf('|');
            if (split <= 0) continue;
            var area = CleanName(line[(split + 1)..]);
            if (area.Length > 0 && !area.Equals("None", StringComparison.OrdinalIgnoreCase))
                areas[line[..split].Trim()] = area;
        }

        return areas;
    }

    private static string CleanName(string name) => Spaces.Replace(name, " ").Trim();

    // Brand words that add nothing when spoken ("Kitchen Brilliant Fridge Light" -> "Kitchen Fridge Light").
    private static readonly Regex BrandWords = new(@"\bBrilliant\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RepeatedWord = new(@"\b(\w+)(\s+\1\b)+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string CleanLightName(string name)
    {
        // Dropping the brand can leave "Kitchen Kitchen Table": say the repeated word once.
        var cleaned = CleanName(RepeatedWord.Replace(BrandWords.Replace(name, " "), "$1"));
        return cleaned.Length > 0 ? cleaned : CleanName(name);
    }

    /// <summary>True when the light's name only repeats its room ("Foyer" in Foyer, "Dining lights" in Dining).</summary>
    private static bool NameIsRoom(string name, string? room) =>
        room is not null &&
        (name.Equals(room, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(room + " lights", StringComparison.OrdinalIgnoreCase));

    /// <summary>"Foyer" or "Dining lights" when the room's only light repeats the room name, else "Kitchen: a and b".</summary>
    private static string DescribeRoom(string room, IReadOnlyList<string> names, string separator) =>
        names.Count == 1 && NameIsRoom(names[0], room == "Other" ? null : room)
            ? names[0]
            : $"{room}: {(separator == "and" ? JoinLightNames(names) : string.Join(separator, names))}";

    private static string Alias(string name, IReadOnlyDictionary<string, string>? aliases) =>
        aliases is not null && aliases.TryGetValue(name, out var renamed) ? renamed : name;

    /// <summary>The lights to report, sorted by room then name. Unavailable lights are left out.</summary>
    internal static IReadOnlyList<HouseLight> ReadLightItems(
        string statesJson,
        IReadOnlyDictionary<string, string>? areas = null,
        IReadOnlyDictionary<string, string>? aliases = null)
    {
        var entities = ReadLightEntities(statesJson, areas);
        var byId = entities.ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
        var groups = entities.Where(e => e.Members is not null).ToList();

        // House-wide groups overlap several smaller groups; room groups do not.
        var roomGroups = groups.Where(g => groups.Count(other =>
                !ReferenceEquals(other, g) &&
                other.Members!.Count < g.Members!.Count &&
                other.Members.Intersect(g.Members, StringComparer.OrdinalIgnoreCase).Any()) < 2)
            .ToList();

        var memberIds = new HashSet<string>(roomGroups.SelectMany(g => g.Members!), StringComparer.OrdinalIgnoreCase);
        // The same light exposed by another integration has the same name but a different entity id.
        var memberNames = new HashSet<string>(
            memberIds.Where(byId.ContainsKey).Select(id => byId[id].Name), StringComparer.OrdinalIgnoreCase);

        var knownRooms = entities.Select(e => e.Area).OfType<string>()
            .Select(a => Alias(a, aliases)).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(a => a.Length).ToList();

        var candidates = new List<(string Name, string? Room, bool On, bool IsGroup)>();
        foreach (var group in roomGroups.Where(g => g.IsAvailable))
        {
            var room = group.Area ?? group.Members!
                .Select(id => byId.TryGetValue(id, out var member) ? member.Area : null).OfType<string>()
                .GroupBy(a => a, StringComparer.OrdinalIgnoreCase).OrderByDescending(a => a.Count())
                .Select(a => a.Key).FirstOrDefault();
            candidates.Add((group.Name, room, group.IsOn, true));
        }

        foreach (var light in entities.Where(e => e.Members is null && e.IsAvailable &&
                                                  !memberIds.Contains(e.Id) && !memberNames.Contains(e.Name)))
            candidates.Add((light.Name, light.Area, light.IsOn, false));

        // Bulbs of one fixture: "<base> b1" etc., with bases that differ by a typo merged together.
        var bases = candidates
            .Select(c => BulbSuffix.Match(c.Name))
            .Where(m => m.Success)
            .Select(m => CleanName(m.Groups["base"].Value))
            .ToList();
        var fixtureName = ClusterFixtureNames(bases);

        var merged = new Dictionary<string, (string Name, string? Room, bool On, bool IsGroup)>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            var name = candidate.Name;
            var match = BulbSuffix.Match(name);
            if (match.Success) name = fixtureName[CleanName(match.Groups["base"].Value)];
            name = Alias(name, aliases);
            var room = candidate.Room is null ? null : Alias(candidate.Room, aliases);

            if (merged.TryGetValue(name, out var existing))
                merged[name] = (existing.Name, existing.Room ?? room, existing.On || candidate.On, existing.IsGroup || candidate.IsGroup);
            else
                merged[name] = (name, room, candidate.On, candidate.IsGroup);
        }

        var result = new List<HouseLight>();
        foreach (var item in merged.Values)
        {
            var room = item.Room ?? knownRooms.FirstOrDefault(r =>
                item.Name.StartsWith(r, StringComparison.OrdinalIgnoreCase) &&
                (item.Name.Length == r.Length || item.Name[r.Length] == ' '));
            // A room group named after its room ("Dining") reads better as "Dining lights".
            var name = item.IsGroup && room is not null && item.Name.Equals(room, StringComparison.OrdinalIgnoreCase)
                ? item.Name + " lights"
                : item.Name;
            result.Add(new HouseLight(name, room, item.On));
        }

        return result
            .OrderBy(l => l.Room is null)
            .ThenBy(l => l.Room, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<LightEntity> ReadLightEntities(string statesJson, IReadOnlyDictionary<string, string>? areas)
    {
        var entities = new List<LightEntity>();
        using var document = JsonDocument.Parse(statesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return entities;

        foreach (var entity in document.RootElement.EnumerateArray())
        {
            if (entity.ValueKind != JsonValueKind.Object ||
                !entity.TryGetProperty("entity_id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                continue;
            var id = idElement.GetString()!;
            if (!id.StartsWith("light.", StringComparison.OrdinalIgnoreCase)) continue;

            var state = entity.TryGetProperty("state", out var stateElement) && stateElement.ValueKind == JsonValueKind.String
                ? stateElement.GetString()
                : null;
            string? name = null;
            List<string>? members = null;
            if (entity.TryGetProperty("attributes", out var attributes) && attributes.ValueKind == JsonValueKind.Object)
            {
                if (attributes.TryGetProperty("friendly_name", out var friendly) && friendly.ValueKind == JsonValueKind.String)
                    name = CleanLightName(friendly.GetString() ?? "");
                if (attributes.TryGetProperty("entity_id", out var memberElement) && memberElement.ValueKind == JsonValueKind.Array)
                    members = memberElement.EnumerateArray()
                        .Where(m => m.ValueKind == JsonValueKind.String)
                        .Select(m => m.GetString()!)
                        .ToList();
            }

            if (string.IsNullOrEmpty(name)) name = CleanName(id["light.".Length..].Replace('_', ' '));
            var area = areas is not null && areas.TryGetValue(id, out var areaName) ? areaName : null;
            entities.Add(new LightEntity(id, name, state, area, members));
        }

        return entities;
    }

    /// <summary>Maps each fixture base name to one shared name: bases within two typos of each other are one fixture.</summary>
    private static Dictionary<string, string> ClusterFixtureNames(IReadOnlyList<string> bases)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var clusters = new List<List<string>>();
        foreach (var name in bases)
        {
            var cluster = clusters.FirstOrDefault(c => c.Any(other =>
                Math.Min(other.Length, name.Length) >= 5 &&
                EditDistance(other.ToLowerInvariant(), name.ToLowerInvariant()) <= 2));
            if (cluster is null) clusters.Add([name]);
            else cluster.Add(name);
        }

        foreach (var cluster in clusters)
        {
            // The most common spelling wins; ties go to the alphabetically first.
            var chosen = cluster
                .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .First().First();
            foreach (var name in cluster) names[name] = chosen;
        }

        return names;
    }

    private static int EditDistance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    private static string JoinLightNames(IReadOnlyList<string> names) =>
        names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];

    private static List<(string Room, List<string> Names)> LightsOnByRoom(IReadOnlyList<HouseLight> lights) =>
        lights.Where(l => l.On)
            .GroupBy(l => l.Room ?? "", StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key.Length == 0)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key.Length == 0 ? "Other" : g.Key, g.Select(l => l.Name).ToList()))
            .ToList();

    /// <summary>"4 of 30 lights are on. Dining: Dining chandelier. Kitchen: Fridge light and Kitchen table."</summary>
    internal static string BuildLightsSpeech(IReadOnlyList<HouseLight> lights)
    {
        var on = lights.Where(l => l.On).ToList();
        if (on.All(l => l.Room is null))
            return BuildHouseReportSpeech(on.Select(l => l.Name).ToList(), lights.Count);

        var total = lights.Count;
        if (on.Count == 1)
            return NameIsRoom(on[0].Name, on[0].Room)
                ? $"Only one light is on: {on[0].Name}. The other {total - 1} are off."
                : $"Only one light is on: {on[0].Name}, in {on[0].Room}. The other {total - 1} are off.";

        var rooms = LightsOnByRoom(lights);
        if (on.Count > MaxSpokenLights)
        {
            var named = rooms.Where(r => r.Room != "Other").Select(r => r.Room).ToList();
            var where = rooms.Any(r => r.Room == "Other") ? named.Append("other rooms").ToList() : named;
            return $"{on.Count} of {total} lights are on, in {JoinLightNames(where)}.";
        }

        return $"{on.Count} of {total} lights are on. " +
               string.Join(" ", rooms.Select(r => DescribeRoom(r.Room, r.Names, "and") + "."));
    }

    /// <summary>"Lights on: 4 / 30" then one "Room: a, b" line per room.</summary>
    internal static string BuildLightsScreen(IReadOnlyList<HouseLight> lights)
    {
        var on = lights.Where(l => l.On).ToList();
        if (on.All(l => l.Room is null))
            return BuildHouseReportScreen(on.Select(l => l.Name).ToList(), lights.Count);

        var lines = new List<string> { "House", $"Lights on: {on.Count} / {lights.Count}" };
        var rooms = LightsOnByRoom(lights);
        lines.AddRange(rooms.Take(MaxNamesOnScreen).Select(r => DescribeRoom(r.Room, r.Names, ", ")));
        if (rooms.Count > MaxNamesOnScreen) lines.Add($"+{rooms.Count - MaxNamesOnScreen} more rooms");
        return string.Join("\n", lines);
    }
}
