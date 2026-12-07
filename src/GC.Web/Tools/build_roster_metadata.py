"""Build slot display metadata from published companion catalogues, world layers and English game resources.

The bundled index uses gc-reforger-missions dev at cd573c07 and gc-reforger-units dev at 639d381e.
Pass their Git checkouts and pinned revisions via --missions/--revision and --units/--units-revision.
--english accepts the exported Language/localization.en_us.conf; --callsigns accepts the installed
game Configs/Callsigns/*.conf files. Output is dist/roster-metadata.en.json. Game resources are
build inputs only. A group lookup includes its world, faction, authored ID and ordered loadouts.
"""
import argparse
import hashlib
import json
import re
import subprocess
from collections import defaultdict
from pathlib import Path

class Tree:
    def __init__(self, repo, revision):
        git = ["git", "-C", repo]
        listing = subprocess.check_output(git + ["ls-tree", "-rz", revision])
        self.paths = {}
        for line in listing.split(b"\0"):
            if line:
                info, name = line.split(b"\t", 1)
                self.paths[name.decode().lower()] = info.split()[-1]
        self.git = subprocess.Popen(git + ["cat-file", "--batch"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        self.cache = {}

    def prefab(self, resource):
        path = resource_path(resource).lower()
        if path in self.paths:
            return self.read(path)
        # Reforger follows resource GUIDs when a prefab moves but its references retain the old path.
        if not hasattr(self, "prefabs_by_guid"):
            self.prefabs_by_guid = {}
            for meta in self.paths:
                if meta.endswith(".et.meta"):
                    match = re.search(r'^ *Name "\{([0-9a-fA-F]+)\}', self.read(meta), re.M)
                    if match:
                        self.prefabs_by_guid[match[1].lower()] = meta[:-5]
        guid = resource.partition("}")[0].lstrip("{").lower()
        return self.read(self.prefabs_by_guid.get(guid, ""))

    def read(self, path):
        key = path.lower()
        if key not in self.paths:
            return ""
        if key not in self.cache:
            self.git.stdin.write(self.paths[key] + b"\n")
            self.git.stdin.flush()
            size = int(self.git.stdout.readline().split()[-1])
            self.cache[key] = self.git.stdout.read(size).decode("utf-8-sig", "replace")
            self.git.stdout.read(1)
        return self.cache[key]

def field(text, key):
    m = re.search(r'^ *' + re.escape(key) + r' "([^"\n]*)"', text, re.M)
    return m[1] if m else ""

def blocks(text, pattern):
    # Braces in resource GUIDs and quoted text are not block boundaries.
    for m in re.finditer(r'^( *)' + pattern + r' *\{ *$', text, re.M):
        end = re.search(r'^' + m[1] + r'\} *$', text[m.end():], re.M)
        if end:
            yield m, text[m.end():m.end()+end.start()]

def resource_path(resource):
    return resource.partition("}")[2]

def prefab_icon(prefab, units, missions):
    parent = prefab
    visited = set()
    symbol = image = ""
    while parent and parent not in visited and not (image and symbol):
        visited.add(parent)
        source = units.prefab(parent) or missions.prefab(parent)
        for _, info in blocks(source, r'm_UIInfo SCR_EditableEntityUIInfo "[^"]+"(?: : "[^"]+")?'):
            symbol = symbol or field(info,"IconSetName")
            image = image or field(info,"Icon")
        ancestor = re.search(r'^[^\n]+ : "([^"]+)"',source)
        parent = ancestor[1] if ancestor else ""
    return {"iconName":symbol,"iconResource":image} if image else None

def platoon_name(data):
    platoon = field(data, "m_iGC_CallsignPlatoon")
    company = field(data, "m_iGC_CallsignCompany")
    if not platoon.isdecimal(): return ""
    prefix = f"Company {int(company)+1} · " if company.isdecimal() else ""
    return f"{prefix}Platoon {int(platoon)+1}"

def faction_colors(units, files):
    # Resource patches can override individual fields while inheriting the base color.
    configs = defaultdict(list)
    for file in files:
        configs[file.name.lower()].append(file.read_text(encoding="utf-8-sig"))
    for path in units.paths:
        if path.startswith("configs/factions/") and path.endswith(".conf"):
            configs[Path(path).name].append(units.read(path))

    def resolve(name, visited):
        if name in visited or name not in configs:
            return "", None
        key, color = "", None
        for source in configs[name]:
            parent = re.match(r'^SCR_Faction : "([^"]+)"', source)
            if parent:
                base_key, base_color = resolve(Path(resource_path(parent[1])).name.lower(), visited | {name})
                key = key or base_key
                if color is None: color = base_color
            key = field(source, "FactionKey") or key
            match = re.search(r'^ FactionColor ([.0-9 ]+)$', source, re.M)
            if match:
                red, green, blue, alpha = (round(float(n)*255) for n in match[1].split())
                color = (alpha << 24) | (red << 16) | (green << 8) | blue
        return key, color

    result = {}
    for name in configs:
        key, color = resolve(name, set())
        # Only register a faction whose key is declared by this resource.
        if color is not None and any(field(s,"FactionKey")==key and key for s in configs[name]):
            result[key] = color
    return result

def build(args):
    missions, units = Tree(args.missions, args.revision), Tree(args.units, args.units_revision)
    tables = {}
    for file in args.english:
        ids, texts = file.read_text(encoding="utf-8-sig").split("\n Texts {")
        strings = lambda s: re.findall(r'^  "(.*)"$', s, re.M)
        tables.update(zip(strings(ids), strings(texts), strict=True))
    translate = lambda s: tables.get(s[1:], "") if s.startswith("#") else s
    labels = {f"#{k}": v for k,v in tables.items() if k.startswith("AR-Role_")}
    base = {p.name.lower(): p.read_text(encoding="utf-8-sig") for p in args.callsigns}
    factions = {}
    for path in units.paths:
        if not path.startswith("configs/factions/") or not path.endswith(".conf"):
            continue
        data = units.read(path)
        key = field(data, "FactionKey") or {"rhs_rf_msv":"RHS_AFRF","rhs_us_usmc":"RHS_USAF"}.get(Path(path).stem)
        if not key: continue
        match = re.search(r'^ m_CallsignInfo [^\n]*', data, re.M)
        if not match: continue
        inherited = re.search(r'\}Configs/Callsigns/([^"]+)',match[0],re.I)
        name = inherited[1].lower() if inherited else ""
        layers = [base.get(name,""), units.read("Configs/Callsigns/"+name), data[match.start():]]
        values = {part:{} for part in ("Company","Platoon","Squad")}
        fmt = ""
        for layer in layers:
            fmt = field(layer,"m_sCallsignGroupFormat") or fmt
            for part, entries in values.items():
                for _, body in blocks(layer, "m_a"+part+"Names"):
                    for m, item in blocks(body, r'SCR_CallsignInfo "([^"]+)"'):
                        entries[m[2]] = field(item,"m_sCallsign") or entries.get(m[2],"")
        factions[key] = (fmt, [list(entries.values()) for entries in values.values()])

    published = {}
    icons = {}
    for path in missions.paths:
        if not path.endswith(".catalog"): continue
        catalog = missions.read(path)
        world = field(catalog,"m_sWorld")
        if not world: continue
        slots = defaultdict(list)
        slot_metadata = {}
        for _, slot in blocks(catalog,r'GC_MissionMetadataSlot "[^"]+"'):
            for prop in ("m_sName","m_sRoleDescription","m_sCallsign","m_sGroupDescription"):
                token = field(slot,prop)
                if token.startswith("#") and translate(token): labels[token] = translate(token)
            prefab = field(slot,"m_sPrefab")
            if prefab not in icons:
                icons[prefab] = prefab_icon(prefab, units, missions)
            identity = (field(slot,"m_sFaction") or field(slot,"m_sLoadoutFaction"),field(slot,"m_sGroup"))
            slots[identity].append(field(slot,"m_sPrefab"))
            slot_metadata.setdefault(identity, slot)
        if not slots: continue
        prefix = resource_path(world).lower().removesuffix(".ent")+"_layers/"
        groups = []
        for layer in sorted(p for p in missions.paths if p.startswith(prefix) and p.endswith(".layer")):
            for m, body in blocks(missions.read(layer),r'(\$grp )?SCR_AIGroup(?: ([\w.-]+))? : "([^"]+)"'):
                members = [(n[2] or "",b) for n,b in blocks(body,r'(?:([\w.-]+) )?')] if m[2] else [(m[3] or "",body)]
                for entity, data in members:
                    slots_match = re.search(r'm_aUnitPrefabSlots \{(.*?)^ *\}',data,re.M|re.S)
                    prefabs = re.findall(r'"(\{[A-Fa-f0-9]+\}[^"]+)"',slots_match[1]) if slots_match else []
                    groups.append((entity, data, prefabs, resource_path(m[4]),layer))
        # Named groups match by authored ID. Anonymous groups also need a matching loadout sequence.
        used = set()
        matched = set()
        for (faction, group), prefabs in slots.items():
            candidates = [(i,g) for i,g in enumerate(groups) if i not in used and
                          ((g[0] == group and (not g[2] or g[2]==prefabs)) or
                           (not g[0] and re.fullmatch(r'Group \d+',group) and g[2]==prefabs))]
            if not candidates: continue
            if len(candidates)>1:
                remaining = [key for key, loadout in slots.items() if key not in matched and
                             re.fullmatch(r'Group \d+',key[1]) and loadout==prefabs]
                if candidates[0][1][0] or len(candidates)!=len(remaining) or len({g[4] for _,g in candidates})!=1:
                    continue
            i, (_, data, _, prefab, _) = candidates[0]
            matched.add((faction,group))
            used.add(i)
            description = field(data,"m_sGC_Description")
            parent = prefab
            seen = set()
            while parent and parent not in seen and not description:
                seen.add(parent)
                source = units.read(parent) or missions.read(parent)
                description = field(source,"m_sGC_Description")
                ui = re.search(r'm_UIInfo SCR_EditableGroupUIInfo[^\n]*\{(.*?)^ *\}',source,re.M|re.S)
                if not description and ui: description = field(ui[1],"Name")
                ancestor = re.search(r'^[^\n]+ : "([^"]+)"',source)
                parent = resource_path(ancestor[1]) if ancestor else ""
            metadata = slot_metadata[(faction,group)]
            callsign = field(metadata,"m_sCallsign") or field(data,"m_sGC_ManualCallsign")
            if not callsign and faction in factions:
                fmt, arrays = factions[faction]
                nums = [field(data,"m_iGC_Callsign"+p) for p in ("Company","Platoon","Squad")]
                if all(n.isdecimal() and int(n)<len(a) for n,a in zip(nums,arrays)):
                    parts = [translate(a[int(n)]) for a,n in zip(arrays,nums)]
                    if all(parts):
                        callsign = translate(fmt)
                        for j,value in enumerate(parts,1): callsign = callsign.replace("%"+str(j),value)
            detail = {k:v for k,v in (("callsign",translate(callsign)),("description",translate(description))) if v}
            group_prefab = Path(prefab).name.lower()
            if any(marker in group_prefab for marker in ("chq", "coyhq")):
                detail["commandLevel"] = "company"
            elif any(marker in group_prefab for marker in ("phq", "plhq", "plt_hq")):
                detail["commandLevel"] = "platoon"
            platoon = platoon_name(data)
            if platoon: detail["platoonName"] = platoon
            key = "\n".join([world.upper().split("}")[0].lstrip("{"),faction,group,*prefabs])
            fingerprint = hashlib.sha256(key.encode()).hexdigest()
            indices = {}
            for axis in ("Company","Platoon","Squad"):
                value = field(metadata,"m_sCallsign"+axis+"Index") or field(data,"m_iGC_Callsign"+axis)
                if value.isdecimal(): indices[axis.lower()] = int(value)
            if indices: detail["callsignIndices"] = indices
            if detail: published[fingerprint] = detail
    args.output.write_text(json.dumps({"labels":labels,"factionColors":faction_colors(units,args.faction_configs),"groups":published,"icons":{k:v for k,v in icons.items() if v}},ensure_ascii=False,indent=1)+"\n",encoding="utf-8")
    print(len(published),"matched groups;",len(labels),"English labels")
    for tree in (missions,units):
        tree.git.stdin.close()
        tree.git.wait()

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    for arg in ("missions","units","revision","units-revision"): parser.add_argument("--"+arg,required=True)
    for arg in ("english","callsigns","faction-configs"): parser.add_argument("--"+arg,type=Path,nargs="+",required=True)
    parser.add_argument("--output",type=Path,required=True)
    build(parser.parse_args())
