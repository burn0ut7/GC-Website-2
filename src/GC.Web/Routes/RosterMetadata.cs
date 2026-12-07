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

    public static JsonArray Resolve(string json, string world, string factionJson, string colorJson)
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
                var callsign = Label(slot["callsign"], Text(info?["callsign"]));
                if (info?["previousCallsign"] is JsonValue previous && callsign == Text(previous))
                    callsign = Text(info["callsign"]);
                slot["callsign"] = callsign;
                if (slot["squadOrder"] is null && info?["squadOrder"] is JsonValue order)
                    slot["squadOrder"] = order.DeepClone();
                if (slot["platoonName"] is null && info?["platoonName"] is JsonValue platoon)
                    slot["platoonName"] = platoon.DeepClone();
                if (slot["commandLevel"] is null && info?["commandLevel"] is JsonValue level)
                    slot["commandLevel"] = level.DeepClone();
                slot["groupDescription"] = Label(slot["groupDescription"], Text(info?["description"]));
            }
        }
        return slots;
    }
}
