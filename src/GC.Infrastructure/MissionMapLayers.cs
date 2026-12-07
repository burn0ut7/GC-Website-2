using System.Globalization;
using System.Text.Json.Nodes;

namespace GC.Infrastructure;

// Extract top-level instances of the known lobby prefabs. Custom inherited
// prefabs and runtime-only markers require a resolved game snapshot.
internal static class MissionMapLayers
{
    internal static bool Candidate(string path) => path.EndsWith(".layer", StringComparison.OrdinalIgnoreCase);

    static double[] Vector(MissionConfig node, string name) =>
        (node.Find(name)?.Values.Skip(1) ?? []).Select(s =>
            double.TryParse(s, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : double.NaN).ToArray();

    static double Number(MissionConfig node, string name, double fallback) =>
        Vector(node,name) is [var v] && double.IsFinite(v) ? v : fallback;

    static uint Color(MissionConfig node, string name, uint fallback)
    {
        var rgba = Vector(node,name);
        if (rgba.Length != 4 || rgba.Any(v => !(v >= 0 && v <= 1))) return fallback;
        uint Channel(int i) => (uint)Math.Round(rgba[i]*255);
        return Channel(3)<<24 | Channel(0)<<16 | Channel(1)<<8 | Channel(2);
    }

    internal static void Append(JsonArray output, string text)
    {
        if (!text.Contains("924D4B5FA0B24B22",StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("8F470B543A20D944",StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("8F470B543A20D963",StringComparison.OrdinalIgnoreCase)) return;
        foreach (var entry in MissionConfig.Read("Layer {\n"+text+"\n}").Entries)
        {
            if (entry.Body is not {} entity || entry.Values.LastOrDefault() is not {} prefab) continue;
            var pos=Vector(entity,"coords");
            if (pos.Length!=3 || pos.Any(v=>!double.IsFinite(v))) continue;
            var angles=Vector(entity,"angles");
            var heading=Number(entity,"angleY",angles.Length==3 ? angles[1] : 0);
            var components=entity.Object("components");
            if (prefab.StartsWith("{924D4B5FA0B24B22}",StringComparison.OrdinalIgnoreCase))
            {
                var c=components?.Object("GC_BriefingMarkerComponent") ?? new MissionConfig();
                var factions=c.Array("m_aFactionKeys");
                if ((factions.Length==0 && c.Text("m_bRestrictToListedFactions")=="1") ||
                    c.Text("m_eShowAtGameModeState") is not ("" or "0" or "PREGAME") ||
                    c.Text("m_bInvertGameModeState")=="1" || c.Array("m_aHiddenPhases").Length>0) continue;
                Add("marker",factions,new { position=pos, label=c.Text("m_sDescription"),
                    iconName=c.Find("m_sQuadName")==null ? "circle-2" : c.Text("m_sQuadName"),
                    iconResource=c.Find("m_sImageSetOrImage")==null ? "UI/Textures/Icons/icons_mapMarkersUI.imageset" : c.Text("m_sImageSetOrImage"),
                    size=Number(c,"m_fSize",48), minSize=Number(c,"m_fMinSize",0),
                    rotation=heading, worldScale=c.Text("m_bWorldScale")=="1",color=Color(c,"m_Color",0xffffffff) },entry.Values.Length>=4 && entry.Values[^2]==":" ? entry.Values[^3] : "", Color(c,"m_TextColor",0xff000000),c.Text("m_bAlignTextWithMarkerRotation")=="1");
            }
            else if ((prefab.StartsWith("{8F470B543A20D944}",StringComparison.OrdinalIgnoreCase) ||
                prefab.StartsWith("{8F470B543A20D963}",StringComparison.OrdinalIgnoreCase)) &&
                components?.Object("GC_MapShapeComponent") is {} shape && shape.Text("m_bEnabled")!="0" &&
                entity.Object("Points") is {} vertices)
            {
                var points=new List<double>();
                var yaw=heading*Math.PI/180;
                foreach(var point in vertices.Entries)
                {
                    if(point.Body is null || Vector(point.Body,"Position") is not [var x,_,var z] ||
                        !double.IsFinite(x)||!double.IsFinite(z)) {points.Clear();break;}
                    points.Add(pos[0]+x*Math.Cos(yaw)+z*Math.Sin(yaw));
                    points.Add(pos[2]+z*Math.Cos(yaw)-x*Math.Sin(yaw));
                }
                var audience=shape.Array("m_aFactionKeys");
                var ownerAudience=entity.Array("m_aFactionKeys");
                if(ownerAudience.Length>0)
                {
                    audience=audience.Length==0 ? ownerAudience : audience.Intersect(ownerAudience).ToArray();
                    if(audience.Length==0) continue;
                }
                if(points.Count>=4) Add("shape",audience,new {points,closed=entity.Text("IsClosed")!="0",
                    source="mission",width=Number(shape,"m_fLineWidth",3),worldWidth=shape.Text("m_bWorldLineWidth")=="1",
                    lineColor=Color(shape,"m_LineColor",0xff3380ff),fillColor=shape.Text("m_bFillEnabled")=="0"?0:Color(shape,"m_FillColor",0x333380ff),
                    inverted=shape.Text("m_bInvertFill")=="1"});
            }
        }
        void Add(string kind,string[] factions,object item,string? sourceName=null,uint? textColor=null,bool? alignText=null) =>
            output.Add(System.Text.Json.JsonSerializer.SerializeToNode(new {kind,factions,item,sourceName,textColor,alignText}));
    }
}
