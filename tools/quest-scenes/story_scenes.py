r"""
Steps and scenes for the story quests rebuilt from Wizard404 (Copyright (C) 2026 Niduus, AGPL like the rest of Imlight).

Wizard404 recorded these quests by watching them played: its records list every line in the order it played, with
speaker, portrait and voice, but the scenes' lines carry the stage "ambient" and the converter left them out, and it saw
only some of each quest's steps. Two game files fill that in:
  * poi.dat (Root.wad), the quest arrows: every step of every quest that has an arrow, with its game name ("Goal 3", by
    the hash the step carries), zone, spot and target (a creature, an NPC, or a place);
  * the server's ID list (Server\id-lookup\ids.csv), which says whether a target is a creature or an NPC.

For each record with scene lines this:
  * rebuilds the steps (when the server has fewer than the arrows): the arrows' steps in their order; a step the server
    has keeps its own name and contents, a missing one is made from its arrow (a creature: defeat it, counted by name; an
    NPC: talk to it; anything else: go to its spot, which finishes there by QuestSpotGoals);
  * splits the scene lines into scenes where the speaking object changes, and puts them on the steps' ends in play order,
    between the steps the record's own talk and hand-in lines name; each line keeps Wizard404's speaker, portrait and voice;
  * leaves the camera to the game's dialog camera (the arrow spot is where the wizard goes, not where speakers stand);
  * gives voice paths the game's file prefix ("|Sound_Dialogue_DM|WorldData|"), the lines it adds and those the quest
    already had (Wizard404 records leave it out).

Usage: python story_scenes.py <Server folder> <wizard404 raw folder> <out folder> [--only <regex>]
Writes changed quest files to <out>\QuestTemplates and a report; never writes into the server.
"""
import csv
import glob
import io
import json
import os
import re
import struct
import sys
import time
import zlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_scenes as M  # noqa: E402

T = M.T
SOUND_FOLDERS = [M.GAME, r"D:\aur\data\V_r815378.Wizard_1_620_0_Live\Data\GameData"]


def code_hash(name):
    result, shift = 0, 0
    for ch in name.encode():
        c = ch - 32
        result ^= (c << shift) & 0xFFFFFFFF
        if shift > 24:
            result ^= c >> (32 - shift)
            if shift >= 27:
                shift -= 32
        shift += 5
    if result & 0x80000000:
        result = -((~result + 1) & 0xFFFFFFFF)
    return abs(result)


GOAL_NAMES = {code_hash(n): n for n in ["Goal"] + [f"Goal {i}" for i in range(1, 60)]}


def arrows():
    """Quest hash -> its arrow steps in file order: (step hash, zone, target template, x, y, z)."""
    data = next(d for n, d in M.wad_entries(os.path.join(M.GAME, "Root.wad"), lambda n: n == "poi.dat"))
    r = io.BytesIO(data)
    zones = []
    for _ in range(struct.unpack("<I", r.read(4))[0]):
        zones.append(r.read(struct.unpack("<I", r.read(4))[0]).decode("latin1"))
    out = {}
    for _ in range(struct.unpack("<I", r.read(4))[0]):
        key, = struct.unpack("<Q", r.read(8))
        r.read(1)
        z, = struct.unpack("<H", r.read(2))
        target, = struct.unpack("<Q", r.read(8))
        x, y, zz = struct.unpack("<fff", r.read(12))
        r.read(2)
        steps = out.setdefault(key & 0xFFFFFFFF, [])
        if all(s[0] != key >> 32 for s in steps):
            steps.append((key >> 32, zones[z] if z < len(zones) else "", target & 0xFFFFFFFF, x, y, zz))
    return out


def kinds(server):
    """Template ID -> (kind, name, object name) from the server's ID list."""
    out = {}
    with open(os.path.join(server, "id-lookup", "ids.csv"), encoding="utf-8", errors="ignore") as f:
        for row in csv.DictReader(f):
            if row.get("Kind") in ("Creature", "Npc") and row.get("Id", "").isdigit():
                out[int(row["Id"])] = (row["Kind"], row.get("Name", "").strip(),
                                       os.path.splitext(os.path.basename(row.get("Path", "")))[0])
    return out


def sound_prefixes(qdir):
    """Voice folder ("Sound/Dialogue/DM_1.590") -> the game file prefix it lives under."""
    out = {}
    for fn in os.listdir(qdir):
        for m in re.finditer(r'"m_soundFile":\s*"(\|[^|]+\|WorldData\|)(Sound/Dialogue/[^"]*)/[^/"]+"',
                             open(os.path.join(qdir, fn), encoding="utf-8-sig").read()):
            out.setdefault(m.group(2), m.group(1))
    for folder in SOUND_FOLDERS:
        for wad in glob.glob(os.path.join(folder, "Sound_Dialogue*-WorldData.wad")):
            prefix = "|" + os.path.basename(wad)[:-len("-WorldData.wad")] + "|WorldData|"
            with open(wad, "rb") as f:
                f.read(5)
                v, c = struct.unpack("<II", f.read(8))
                if v >= 2:
                    f.read(1)
                for _ in range(c):
                    o, s, z, cmp, crc, nl = struct.unpack("<IIIBII", f.read(21))
                    n = f.read(nl).rstrip(b"\0").decode("latin1")
                    out.setdefault(n.rsplit("/", 1)[0], prefix)
    return out


def with_prefix(path, prefixes):
    if not path or path.startswith("|"):
        return path or ""
    prefix = prefixes.get(path.rsplit("/", 1)[0])
    return prefix + path if prefix else path


def new_step(index, arrow, kind_of, zone_name):
    """A step made from its arrow: defeat a creature, talk to an NPC, or go to the spot."""
    step_hash, zone, target, x, y, z = arrow
    name = GOAL_NAMES.get(step_hash, f"Step {step_hash}")  # a step the game names otherwise keeps its hash
    kind, display, object_name = kind_of.get(target, (None, "", ""))
    base = {"m_goalNameID": step_hash, "m_goalUnderway": None, "m_hyperlink": None, "m_completeText": None,
            "m_completeResults": {"m_results": []}, "m_goalRequirements": None, "m_displayImage1": "", "m_displayImage2": "",
            "m_clientTags": [], "m_genericEvents": [], "m_autoQualify": False, "m_autoComplete": False,
            "m_dialogList": None, "m_noQuestHelper": False, "m_destinationZone": zone, "m_locationName": zone_name,
            "m_goalName": name}
    if kind == "Creature":
        return dict(base, **{"$type": T.format("BountyGoalTemplate"), "m_goalTitle": "WizardQuestGoals_Kill",
                             "m_goalType": "GOAL_TYPE_BOUNTY", "m_bountyTotal": 1, "m_bountyType": "BT_MOB_KILL",
                             "m_npcAdjectives": [],
                             "m_tallyCounter": {"m_percentChance": 1.0, "m_descriptor": display, "m_descriptor2": "",
                                                "m_count": 1, "m_tallyResults": {"m_results": []}}})
    if kind == "Npc" and object_name:
        return dict(base, **{"$type": T.format("PersonaGoalTemplate"), "m_goalTitle": "WizardQuestGoals_TalkNPC",
                             "m_goalType": "GOAL_TYPE_PERSONA", "m_personaName": object_name + "_Persona", "m_usePatron": False,
                             "m_tallyCounter": {"m_percentChance": 1.0, "m_descriptor": display, "m_descriptor2": "",
                                                "m_count": 0, "m_tallyResults": {"m_results": []}}})
    return dict(base, **{"$type": T.format("WaypointGoalTemplate"), "m_goalTitle": "WizardQuestGoals_Explore",
                         "m_goalType": "GOAL_TYPE_WAYPOINT", "m_zoneEntry": True, "m_zoneTag": zone, "m_proximityTag": "",
                         "m_zoneExit": False,
                         "m_tallyCounter": {"m_percentChance": 1.0, "m_descriptor": zone_name, "m_descriptor2": "",
                                            "m_count": 0, "m_tallyResults": {"m_results": []}}})


def chain(goals):
    """One step after another, the last ending the quest."""
    names = [g["m_goalName"] for g in goals]
    return [{"m_goalsAND": [n], "m_goalsOR": [], "m_goalsToAdd": [names[i + 1]] if i + 1 < len(names) else [],
             "m_completeQuest": i + 1 == len(names), "m_requiredORCount": 1} for i, n in enumerate(names)]


def scenes_of(dialog_list, step_of_gid):
    """The record's scene lines as scenes, each with the step index it must come after (-1: the start)."""
    scenes, after, current, last_mobile, last_number = [], -1, None, None, 0
    for line in dialog_list:
        stage = line.get("stage")
        if stage != "ambient":
            if stage == "completion" and line.get("goal_gid") in step_of_gid:
                after = max(after, step_of_gid[line["goal_gid"]])
            current = None
            continue
        if not (line.get("persona_key") or line.get("persona_id") or line.get("persona") or line.get("sound_file")):
            continue  # an object's own prompt ("Show to Commander Ahk'To?"): no speaker, no voice
        # A new scene where the speaking object changes (or starts or stops being recorded), or where the line numbers
        # jump: the lines of one scene are written one after another.
        mobile = line.get("mobile_id")
        number = int(line.get("dialog_key", "_0").rsplit("_", 1)[-1] or 0)
        if current is None or mobile != last_mobile or abs(number - last_number) > 3:
            current = {"after": after, "lines": []}
            scenes.append(current)
        current["lines"].append(line)
        last_mobile, last_number = mobile, number
    return scenes


def type_first(node):
    """The server reads an object's "$type" only as its first property."""
    if isinstance(node, dict):
        return {k: type_first(node[k]) for k in sorted(node, key=lambda k: k != "$type")}
    if isinstance(node, list):
        return [type_first(x) for x in node]
    return node


def frame_standins(quest, standins, names):
    """A scene line whose speaker is one of its zone's stand-ins (the Ice Cream Parlor's KM_StandIn_Samantha_01) is staged
    like the game's scenes (make_scenes.stage): the stand-in shown and talking for the line, a close-up camera on it from
    the zone's start side. Returns how many lines were staged."""
    framed = 0
    for g in quest.get("m_goals") or []:
        for r in (g.get("m_completeResults") or {}).get("m_results") or []:
            if "ResActorDialog" not in r.get("$type", ""):
                continue
            for e in r["m_dialog"]["m_dialogEntries"]:
                zone = standins.get(e.get("m_cameraZoneName") or "") or {}
                persona = (e.get("m_personaName") or "").removesuffix("_Persona")
                said = names.get(e.get("m_nameOverride") or "", e.get("m_nameOverride") or "")
                words = [w for w in re.findall(r"[A-Za-z]{4,}", said)]
                stand = next((x for x in zone.get("StandIns") or []
                              if persona and x["Name"].lower().startswith(persona.lower())
                              or words and words[0].lower() in x["Name"].lower()), None)
                if stand is None:
                    continue
                start = next((x for x in zone.get("Spots") or [] if x["Name"] == "Start"), None) or {"X": 0.0, "Y": 0.0}
                M.stage(e, stand, (start["X"], start["Y"]))
                framed += 1
    return framed


def self_check():
    q = {"m_goals": [{"m_completeResults": {"m_results": [{"$type": "ResActorDialog", "m_dialog": {"m_dialogEntries": [
        {"m_personaName": "KM_StandIn_Samantha_01_Persona", "m_nameOverride": "", "m_cameraZoneName": "z"}]}}]}}]}
    z = {"z": {"StandIns": [{"Name": "KM_StandIn_Samantha_01", "X": 403.0, "Y": 240.0, "Z": -2.0}], "Spots": [{"Name": "Start", "X": 403.0, "Y": -760.0}]}}
    assert frame_standins(q, z, {}) == 1
    e = q["m_goals"][0]["m_completeResults"]["m_results"][0]["m_dialog"]["m_dialogEntries"][0]
    assert (e["m_cameraOffsetX"], e["m_cameraOffsetY"]) == (403.0, -40.0) and abs(e["m_yaw"]) < 1e-6, e
    assert e["m_npcStandInList"] == ["KM_StandIn_Samantha_01"] and e["m_dialogAnimationList"] == ["0|KM_StandIn_Samantha_01|Gen_Dial_01|4"]
    assert list(type_first({"a": 1, "$type": "t", "b": [{"c": 2, "$type": "u"}]})) == ["$type", "a", "b"]
    assert GOAL_NAMES[2559431] == "Goal" and GOAL_NAMES[572984775] == "Goal 1"
    line = lambda k, m=None, p="a": {"stage": "ambient", "persona_key": p, "mobile_id": m, "dialog_key": f"WizQst1_{k:08d}"}
    s = scenes_of([{"stage": "quest_info"}, line(1), line(2), line(3, 7), line(4, 7), line(21, 7),
                   {"stage": "ambient", "mobile_id": 3}, {"stage": "completion", "goal_gid": 9}, line(22, p=None) | {"persona": "b"}], {9: 2})
    assert [(x["after"], len(x["lines"])) for x in s] == [(-1, 2), (-1, 2), (-1, 1), (2, 1)], s
    assert [c["m_completeQuest"] for c in chain([{"m_goalName": "a"}, {"m_goalName": "b"}])] == [False, True]


def main():
    self_check()
    server, raw, out = sys.argv[1:4]
    only = re.compile(sys.argv[sys.argv.index("--only") + 1]) if "--only" in sys.argv else None
    qdir = os.path.join(server, "spiraldb-extra", "QuestTemplates")
    started = time.time()

    def log(text):
        print(f"[{time.time() - started:6.1f}s] {text}", flush=True)

    log("Reading the quest arrows (poi.dat)...")
    arrow_of = arrows()
    log(f"  {len(arrow_of)} quests with arrows")
    kind_of = kinds(server)
    log(f"  {len(kind_of)} creatures and NPCs")
    log("Reading the voice folders...")
    prefixes = sound_prefixes(qdir)
    log(f"  {len(prefixes)} voice folders")
    sample = json.load(open(os.path.join(qdir, "questtemplates_EM-NIMB-ENC-004.json"), encoding="utf-8-sig"))
    template = next(e for g in sample["m_goals"] for r in (g.get("m_completeResults") or {}).get("m_results") or []
                    if "ResActorDialog" in r.get("$type", "") for e in r["m_dialog"]["m_dialogEntries"])

    # A record fetched by its code's hash carries the display name where the code goes: known by that hash.
    by_hash = {code_hash(fn[15:-5]): fn[15:-5] for fn in os.listdir(qdir) if fn.startswith("questtemplates_")}
    # Stand-ins of the zones the scenes play in (tools	eleport-check "standins" on story-zones.json), when there.
    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "story-standins.json")
    scene_standins = json.load(open(path, encoding="utf-8")) if os.path.exists(path) else {}
    records = sorted(glob.glob(os.path.join(raw, "*.json")))
    os.makedirs(os.path.join(out, "QuestTemplates"), exist_ok=True)
    report, written = [], 0
    for n, path in enumerate(records, 1):
        if n % 25 == 0:
            log(f"  {n}/{len(records)} records, {written} written")
        try:
            pd = json.load(open(path, encoding="utf-8"))["data"]["quest"]["parsed_data"]
        except Exception:
            continue
        dialog = pd.get("dialog_list") or []
        if not any(x.get("stage") == "ambient" for x in dialog):
            continue
        tid, code = str(pd.get("template_id")), pd.get("object_name") or ""
        name = next((c for c in (f"{code.split('-')[0]}-W404-{tid}", code, by_hash.get(int(tid) if tid.isdigit() else -1))
                     if c and os.path.exists(os.path.join(qdir, f"questtemplates_{c}.json"))), None)
        if name is None or (only and not only.search(name)):
            continue
        quest = json.load(open(os.path.join(qdir, f"questtemplates_{name}.json"), encoding="utf-8-sig"))
        goals = quest.get("m_goals") or []
        if any("ResActorDialog" in json.dumps(g.get("m_completeResults")) for g in goals):
            continue
        # A scene line convert.py put into a step's talk (all of the hand-in speaker's lines went to the hand-in) is taken
        # out and placed as a scene; the quest's offer and reminder lines stay.
        scene_keys = {x.get("dialog_key") for x in dialog if x.get("stage") == "ambient"}
        for g in goals:
            for d in (g.get("m_dialogList") or {}).get("m_dialogs") or []:
                d["m_dialogEntries"] = [e for e in d.get("m_dialogEntries") or [] if e.get("m_dialog") not in scene_keys]
            if g.get("m_dialogList"):
                g["m_dialogList"]["m_dialogs"] = [d for d in g["m_dialogList"]["m_dialogs"] if d["m_dialogEntries"]]
                if not g["m_dialogList"]["m_dialogs"]:
                    g["m_dialogList"] = None
        used = set(re.findall(r"WizQst[0-9A-Fa-f]+_\d{8}", json.dumps(quest)))
        # A record read from the game's files (not watched being played) lists lines by key, not in play order: no anchor
        # holds and each line is a scene of its own, shared over the steps in key order.
        watched = pd.get("quest_source") == "observed"

        # The record's steps in the server's order give our steps their game hashes.
        raw_goals = pd.get("goals") or []
        # A step already named the game's way ("Goal 4") is that step.
        hash_of = {g["m_goalName"]: (code_hash(g["m_goalName"]) if g["m_goalName"] in GOAL_NAMES.values() else 0)
                   or (raw_goals[i].get("goal_name_id") if i < len(raw_goals) else 0) or g.get("m_goalNameID") or 0
                   for i, g in enumerate(goals)}
        steps = arrow_of.get(int(pd.get("quest_name_id") or 0)) or arrow_of.get(code_hash(code)) or arrow_of.get(int(tid) & 0xFFFFFFFF, [])
        rebuilt = 0
        if len(steps) > len(goals):
            by_hash = {h: g for g, h in ((g, hash_of[g["m_goalName"]]) for g in goals) if h}
            new_goals, placed = [], set()
            for i, step in enumerate(steps):
                g = by_hash.get(step[0])
                if g is None:
                    g = new_step(i, step, kind_of, step[1].split("/")[-1])
                    rebuilt += 1
                new_goals.append(g)
                placed.add(g["m_goalName"])
            # Steps the arrows lack (most often the hand-in talk) keep their place after the one before them.
            for i, g in enumerate(goals):
                if g["m_goalName"] not in placed:
                    before = goals[i - 1]["m_goalName"] if i else None
                    at = next((k + 1 for k, x in enumerate(new_goals) if x["m_goalName"] == before), len(new_goals) if i else 0)
                    new_goals.insert(at, g)
            names = [g["m_goalName"] for g in new_goals]
            if len(set(names)) != len(names):
                report.append(f"{name}: step names clash after the rebuild; left as it was")
                continue
            goals = quest["m_goals"] = new_goals
            quest["m_goalLogic"] = chain(goals)
            quest["m_startGoals"] = [goals[0]["m_goalName"]]

        spot_of = {}
        for i, g in enumerate(goals):
            h = hash_of.get(g["m_goalName"]) or g.get("m_goalNameID")
            arrow = next((s for s in steps if s[0] == h), None)
            # Steps with no game ID line up with the arrows by place when there are as many of each.
            if arrow is None and len(steps) == len(goals):
                arrow = steps[i]
            if arrow:
                spot_of[g["m_goalName"]] = arrow
        step_of_gid = {}
        for i, rg in enumerate(raw_goals):
            gid = rg.get("goal_id")
            h = rg.get("goal_name_id")
            k = next((j for j, g in enumerate(goals) if (hash_of.get(g["m_goalName"]) or g.get("m_goalNameID")) == h), None)
            if gid and k is not None:
                step_of_gid[gid] = k

        if watched:
            scenes = scenes_of(dialog, step_of_gid)
        else:
            lines = sorted((x for x in dialog if x.get("stage") == "ambient"), key=lambda x: x.get("dialog_key") or "")
            scenes = [{"after": -1, "lines": [x]} for x in lines
                      if x.get("persona_key") or x.get("persona_id") or x.get("persona") or x.get("sound_file")]
        scenes = [s for s in scenes if any(l.get("dialog_key") not in used for l in s["lines"])]
        if not scenes or len(goals) < 2:
            report.append(f"{name}: no scene to place ({len(goals)} steps)")
            continue

        # shortcut: between two steps the record names, scenes are shared over the step ends by play order alone (the
        # record has no step for them); a capture of the quest played with step events would settle it.
        last_end = len(goals) - 2
        groups = {}
        for s in scenes:
            groups.setdefault(s["after"], []).append(s)
        anchors = sorted(groups)
        lines_placed = 0
        for a_i, after in enumerate(anchors):
            first = min(max(after, 0), last_end)
            nxt = anchors[a_i + 1] if a_i + 1 < len(anchors) else last_end + 1
            last = max(first, min(nxt - 1, last_end))
            group = groups[after]
            for j, scene in enumerate(group):
                step = first + j * (last - first + 1) // len(group)
                g = goals[step]
                arrow = spot_of.get(g["m_goalName"])
                prev = spot_of.get(goals[step - 1]["m_goalName"]) if step else None
                target = (arrow[3], arrow[4], arrow[5]) if arrow else None
                source = (prev[3], prev[4]) if prev and arrow and prev[1] == arrow[1] and (prev[3], prev[4]) != (arrow[3], arrow[4]) \
                    else ((arrow[3] - 1.0, arrow[4] - 1.0) if arrow else None)
                entries = []
                for line in scene["lines"]:
                    if line.get("dialog_key") in used:
                        continue
                    # The speaker's name key, else its name as Wizard404 shows it (as convert.py does).
                    # No camera of our own: the arrow spot is where the wizard goes, not where the speakers stand, so it
                    # framed the wrong place; the game's dialog camera turns to the speaking NPC.
                    e = M.entry(template, line["dialog_key"], line.get("persona_id") or line.get("persona_key") or line.get("persona") or "",
                                line.get("picture") or "", arrow[1] if arrow else "", None, None)
                    e["m_soundFile"] = with_prefix(line.get("sound_file"), prefixes)
                    entries.append(e)
                if not entries:
                    continue
                g.setdefault("m_completeResults", {"m_results": []}).setdefault("m_results", []).extend([
                    {"$type": T.format("ResWait"), "m_secondsToWait": 1},
                    {"$type": T.format("ResActorDialog"), "m_dialogPrefix": "", "m_activePersona": "", "m_registryEntry": "",
                     "m_dialog": {"m_dialogTag": "Hyperlink", "m_dialogEntries": entries}}])
                lines_placed += len(entries)

        if scene_standins:
            frame_standins(quest, scene_standins, M.name_texts())

        # The quest's own lines get the voice prefix too.
        text = json.dumps(quest, ensure_ascii=False)
        fixed = re.sub(r'("m_soundFile": ")(Sound/Dialogue/[^"]+)"', lambda m: m.group(1) + with_prefix(m.group(2), prefixes) + '"', text)
        quest = json.loads(fixed)

        with open(os.path.join(out, "QuestTemplates", f"questtemplates_{name}.json"), "w", encoding="utf-8") as f:
            json.dump(type_first(quest), f, indent=2, ensure_ascii=False)
        written += 1
        report.append(f"{name} ({code}): {len(scenes)} scenes, {lines_placed} lines on {len(goals)} steps"
                      f"{f', {rebuilt} steps rebuilt from the arrows' if rebuilt else ''}")
        log(f"  {name}: {len(scenes)} scenes, {lines_placed} lines{f', {rebuilt} steps rebuilt' if rebuilt else ''}")

    with open(os.path.join(out, "report.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(report) + "\n")
    log(f"Done: {written} quests written to {os.path.join(out, 'QuestTemplates')}; details in {os.path.join(out, 'report.txt')}")


if __name__ == "__main__":
    main()
