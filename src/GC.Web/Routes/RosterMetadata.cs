using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace GC.Web;

internal static class RosterMetadata
{
    private static JsonObject Data(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "dist", file)))!.AsObject();

    private static readonly JsonObject English = Data("roster-metadata.en.json");
    private static readonly JsonObject Factions = Data("faction-names.en.json");

    private static string Text(JsonNode? value) => value?.GetValue<string>()?.Trim() ?? "";

    private static string Label(JsonNode? value, string fallback = "")
    {
        var text = Text(value);
        if (text.Length == 0) return fallback;
        if (!text.StartsWith('#')) return text;
        return English["labels"]?[text]?.GetValue<string>() ?? fallback;
    }

    private static string Side(JsonNode slot) => Text(slot["faction"]) is { Length: > 0 } key ? key : Text(slot["loadoutFaction"]);

    internal static (string Faction, string Group, string Callsign) SquadKey(JsonNode slot) =>
        (Side(slot), Text(slot["group"]), Text(slot["callsign"]));

    public static JsonArray Resolve(string json, string world, string factionJson, string colorJson, string? catalogJson = null)
    {
        var slots = JsonNode.Parse(json)!.AsArray();
        var factions = JsonNode.Parse(factionJson) as JsonObject;
        var colors = JsonNode.Parse(colorJson) as JsonObject;
        var squadIds = new Dictionary<(string, string, string), int>();
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i]!;
            var key = SquadKey(slot);
            squadIds.TryAdd(key,i);
            slot["squadId"] = squadIds[key];
        }
        var catalog = catalogJson is null ? null : JsonNode.Parse(catalogJson) as JsonArray;
        // Reservations address positions in the event snapshot. Refresh display data
        // only when the catalog still describes precisely those slots in that order.
        if (catalog?.Count == slots.Count && slots.Zip(catalog).All(pair =>
            Side(pair.First!) == Side(pair.Second!) &&
            Text(pair.First!["group"]) == Text(pair.Second!["group"]) &&
            Text(pair.First["prefab"]) == Text(pair.Second["prefab"]) &&
            JsonNode.DeepEquals(pair.First["index"],pair.Second["index"])))
        {
            foreach (var (slot, current) in slots.Zip(catalog))
                foreach (var key in new[] {"callsignIndices", "callsign", "groupDescription", "name", "roleDescription"})
                    if (current![key] is JsonNode value && value.ToString().Length > 0)
                        slot![key] = value.DeepClone();
        }
        foreach (var group in slots.OfType<JsonObject>().GroupBy(slot => (Faction: Side(slot), Group: Text(slot["group"]))))
        {
            var (faction, groupId) = group.Key;
            var fields = new[] {world.ToUpperInvariant(), faction, groupId}.Concat(group.Select(s => Text(s["prefab"])));
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', fields))));
            var info = English["groups"]?[hash];
            var authored = Text(factions?[faction]);
            var factionName = !string.IsNullOrEmpty(authored) && !authored.StartsWith('#') && authored != faction
                ? authored : Text(Factions[authored] ?? Factions[faction]);
            foreach (var slot in group)
            {
                if (slot["factionColor"] is null && (colors?[faction] ?? English["factionColors"]?[faction]) is JsonValue color)
                    slot["factionColor"] = color.DeepClone();
                slot["factionName"] = Label(slot["factionName"], factionName.Length > 0 ? factionName : "Unspecified faction");
                if (English["icons"]?[Text(slot["prefab"])] is JsonObject icon && Text(slot["iconResource"]).Length == 0)
                {
                    slot["iconName"] = Text(icon["iconName"]);
                    slot["iconResource"] = Text(icon["iconResource"]);
                }
                slot["name"] = Label(slot["name"], "Unspecified role");
                slot["roleDescription"] = Label(slot["roleDescription"]);
                slot["callsign"] = Label(slot["callsign"], Text(info?["callsign"]));
                if (slot["platoonName"] is null && info?["platoonName"] is JsonValue platoon)
                    slot["platoonName"] = platoon.DeepClone();
                if (slot["callsignIndices"] is null && info?["callsignIndices"] is JsonObject indices)
                    slot["callsignIndices"] = indices.DeepClone();
                if (slot["commandLevel"] is null && info?["commandLevel"] is JsonValue level)
                    slot["commandLevel"] = level.DeepClone();
                slot["groupDescription"] = Label(slot["groupDescription"], Text(info?["description"]));
            }
        }
        return slots;
    }
}
