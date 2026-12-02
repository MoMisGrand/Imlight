r"""
Scenes for the encounters rebuilt from Wizard404 (Copyright (C) 2026 Niduus, AGPL like the rest of Imlight).

The game plays an encounter's dialog as scenes when a step ends: the speaker's lines, each with a camera set at a world
spot and turned to the speaker (EM-NIMB-ENC-004 in Nimbus' Rear Courtyard). The encounters rebuilt from Wizard404
(Karamelle, Lemuria, Novus, ...) have the steps but neither the lines nor the scenes, though the lines are in the game's
text: each quest has a text file of its own, Locale/en-US/WizQst<id>.lang in Root.wad, holding its lines, its speakers'
names and its steps' texts ("Gobblers", "Deeper").

For each such encounter that a zone names as its own (zone-encounters.json) this:
  * finds its text file: the one whose short lines are its steps' texts and creatures' names, used by no other quest;
  * puts its unused lines, in order, on the ends of its steps before the last (one each, or shared out in order);
  * gives each line to the creature of the next fight (its name key and the fight step's portrait), or the last
    fight's when none follows;
  * a line at a fight's end is the creature just fought's, any other the creature of the fight ahead;
  * sets the camera on that fight's place: the combat circle by the stand-in placed for it (in the order the stand-ins
    are reached from the start), 650 back and 260 up, turned to it like the game's (yaw = atan2(dx, dy)), pitch 0.3;
  * voices each line from the game's dialogue sound files: an unused voice whose name holds the creature's name, one
    voice per fight; of its files, in their order, the ones whose length fits each line's.

Usage: python make_scenes.py <Server folder> <zone-encounters.json> <zone-standins.json> <out folder> [--only <regex>]
       [--records <Wizard404 raw folder>]   (its records' step text keys pick each quest's text file)
zone-encounters.json and zone-standins.json come from tools\teleport-check ("encounters", "standins").
Writes changed quest files to <out>\QuestTemplates and a report; never writes into the server.
"""
import copy
import time
import glob
import json
import math
import os
import re
import struct
import sys
import zlib

GAME = r"D:\Wizard101\Data\GameData"
T = "Imcodec.ObjectProperty.TypeCache.{0}, Imcodec.ObjectProperty"
# Back far enough to have the fight's creatures, which stand round its combat circle, in the shot.
CAMERA_DISTANCE, CAMERA_HEIGHT, CAMERA_PITCH = 650.0, 260.0, 0.3


def wad_entries(path, wanted):
    with open(path, "rb") as f:
        if f.read(5) != b"KIWAD":
            return
        v, c = struct.unpack("<II", f.read(8))
        if v >= 2:
            f.read(1)
        ents = []
        for _ in range(c):
            o, s, z, cmp, crc, nl = struct.unpack("<IIIBII", f.read(21))
            ents.append((f.read(nl).rstrip(b"\0").decode("latin1"), o, s, z, cmp))
        for n, o, s, z, cmp in ents:
            if wanted(n):
                f.seek(o)
                d = f.read(z if cmp else s)
                yield n, (zlib.decompress(d) if cmp else d)


def quest_texts():
    """WizQst<id> -> {line number: text}."""
    files = {}
    for n, d in wad_entries(os.path.join(GAME, "Root.wad"), lambda n: re.match(r"Locale/en-US/WizQst[0-9A-F]+\.lang$", n, re.I)):
        lines = d.decode("utf-16-le", errors="ignore").splitlines()
        out = {}
        for i, l in enumerate(lines):
            if re.fullmatch(r"\d{8}", l.strip()):
                out[l.strip()] = next((x.strip() for x in lines[i + 1:i + 4] if x.strip()), "")
        files[re.search(r"(WizQst[0-9A-F]+)", n, re.I).group(1)] = out
    return files


def game_quest_names():
    names = set()
    with open(os.path.join(GAME, "CSR.wad"), "rb") as f:
        f.read(5)
        v, c = struct.unpack("<II", f.read(8))
        if v >= 2:
            f.read(1)
        for _ in range(c):
            o, s, z, cmp, crc, nl = struct.unpack("<IIIBII", f.read(21))
            m = re.match(r"QuestData/.*/([^/]+)\.xml$", f.read(nl).rstrip(b"\0").decode("latin1"))
            if m:
                names.add(m.group(1))
    return names


# Where each voice file sits in its wad, to measure how long it plays.
VOICE_PLACES = {}

_BITRATES = {3: [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320],
             2: [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160]}
_RATES = [44100, 48000, 32000]


def seconds(path, _cache={}):
    """How long a voice file plays (its MPEG frames added up), or None when it cannot be read."""
    if path in _cache:
        return _cache[path]
    place = VOICE_PLACES.get(path)
    total = None
    if place:
        wad, o, size, zsize, cmp = place
        with open(wad, "rb") as f:
            f.seek(o)
            d = f.read(zsize if cmp else size)
        d = zlib.decompress(d) if cmp else d
        i = 10 + ((d[6] & 0x7f) << 21 | (d[7] & 0x7f) << 14 | (d[8] & 0x7f) << 7 | (d[9] & 0x7f)) if d[:3] == b"ID3" else 0
        total = 0.0
        while i + 4 <= len(d):
            h = d[i:i + 4]
            if h[0] != 0xFF or (h[1] & 0xE0) != 0xE0:
                i += 1
                continue
            ver, br_i, sr_i, pad = (h[1] >> 3) & 3, h[2] >> 4, (h[2] >> 2) & 3, (h[2] >> 1) & 1
            if br_i in (0, 15) or sr_i == 3:
                i += 1
                continue
            rate = _RATES[sr_i] * (1 if ver == 3 else 0.5 if ver == 2 else 0.25)
            spf = 1152 if ver == 3 else 576
            size_f = int(spf / 8 * _BITRATES[3 if ver == 3 else 2][br_i] * 1000 / rate) + pad
            total += spf / rate
            i += max(size_f, 1)
        total = total or None
    _cache[path] = total
    return total


def spoken_seconds(text):
    """About how long a line takes to say."""
    return 0.8 + len(re.findall(r"[A-Za-z0-9']+", text)) / 2.6


def fit_voice(files, texts):
    """The voice's files for these lines, in the files' order, each line the file whose length fits it best: KingsIsle
    records more lines than a quest uses (the Hangriest Gobbler's 2.5 s "I will eat you" before its 7 s threat)."""
    if len(files) <= len(texts):
        return files[:len(texts)]
    lengths = [seconds(f) for f in files]
    if any(x is None for x in lengths):
        return files[:len(texts)]
    return [files[k] for k in align(lengths, [spoken_seconds(t) for t in texts])]


def align(lengths, want):
    """The files (by index, in order) whose lengths best fit the lines' lengths, one per line; line by line, as trying
    every set of files took forever for Greta's 274."""
    n, m = len(lengths), len(want)
    inf = float("inf")
    cost = [[inf] * (n + 1) for _ in range(m + 1)]  # cost[i][j]: first i lines on files before j
    cost[0] = [0.0] * (n + 1)
    for i in range(1, m + 1):
        for j in range(i, n + 1):
            cost[i][j] = min(cost[i][j - 1], cost[i - 1][j - 1] + abs(math.log(lengths[j - 1] / want[i - 1])))
    pick, j = [], n
    for i in range(m, 0, -1):
        while cost[i][j] == cost[i][j - 1]:
            j -= 1
        pick.append(j - 1)
        j -= 1
    return list(reversed(pick))


def stage(e, stand, toward):
    """Stage a line like the game's scenes: the speaker's stand-in shown for the line (m_npcStandInList), playing its talk
    animation ("delay|actor|animation|times", as in Nimbus' EM_StandIn_Gannon), and a close-up camera on it: 280 out
    towards <toward>, 160 up, turned to it, pitch 0.15."""
    tx, ty, tz = stand["X"], stand["Y"], stand["Z"]
    sx, sy = toward
    d = math.hypot(sx - tx, sy - ty) or 1.0
    if d < 1.0:
        sx, sy, d = tx - 1.0, ty - 1.0, math.hypot(1.0, 1.0)
    cx, cy = tx + (sx - tx) / d * 280, ty + (sy - ty) / d * 280
    e.update({"m_npcStandInList": [stand["Name"]], "m_dialogAnimationList": [f"0|{stand['Name']}|Gen_Dial_01|4"],
              "m_cameraName": "LOCATION", "m_cameraOffsetX": round(cx, 3), "m_cameraOffsetY": round(cy, 3),
              "m_cameraOffsetZ": round(tz + 160, 3), "m_yaw": round(math.atan2(tx - cx, ty - cy), 6), "m_pitch": 0.15,
              "m_roll": 0, "m_cameraHidePlayers": 1, "m_interpolationDuration": 2})
    return e


def voices():
    """Voice speaker ("HangryCaveGobbler1") -> its files in order, as dialog lines name them
    ("|Sound_Dialogue_003|WorldData|Sound/Dialogue/HangryCaveGobbler1_003_01.mp3")."""
    out = {}
    for wad in sorted(glob.glob(os.path.join(GAME, "Sound_Dialogue*-WorldData.wad"))):
        prefix = "|" + os.path.basename(wad)[:-len("-WorldData.wad")] + "|WorldData|"
        with open(wad, "rb") as f:
            f.read(5)
            v, c = struct.unpack("<II", f.read(8))
            if v >= 2:
                f.read(1)
            for _ in range(c):
                o, s, z, cmp, crc, nl = struct.unpack("<IIIBII", f.read(21))
                n = f.read(nl).rstrip(b"\0").decode("latin1")
                m = re.match(r"Sound/Dialogue/(.+?)_[^_/]+_(\d+)\.mp3$", n)
                if m:
                    out.setdefault(m.group(1), []).append((int(m.group(2)), prefix + n))
                    VOICE_PLACES[prefix + n] = (wad, o, s, z, cmp)
    return {k: [p for _, p in sorted(v)] for k, v in out.items()}


def name_texts():
    """Name keys (WizardMobs_00003665, NPCs_..., WizardNPC_00000891) -> text, from the game's name files."""
    out = {}
    for n, d in wad_entries(os.path.join(GAME, "Root.wad"), lambda n: n in ("Locale/en-US/WizardMobs.lang", "Locale/en-US/NPCs.lang", "Locale/en-US/WizardNPC.lang")):
        prefix = n.split("/")[-1][:-5]
        lines = d.decode("utf-16-le", errors="ignore").splitlines()
        for i, l in enumerate(lines):
            if re.fullmatch(r"\d+", l.strip()):
                out[f"{prefix}_{l.strip()}"] = next((x.strip() for x in lines[i + 1:i + 4] if x.strip()), "")
    return out


def is_name(text):
    """A speaker's name or a step's text, not a spoken line."""
    return len(text) <= 40 and not re.search(r"[.!?,]", text)


def entry(template, key, name_key, picture, zone, target, source):
    e = copy.deepcopy(template)
    # A speaker given as an NPC ("KM-SWEET-NPC04_Persona") is that NPC, with its own name and face.
    persona = name_key if (name_key or "").endswith("_Persona") else ""
    e.update({"m_personaName": persona, "m_nameOverride": "" if persona else name_key or "", "m_picture": picture or "",
              "m_dialog": key, "m_soundFile": "", "m_musicFile": "",
              "m_dialogEvent": "", "m_action": "", "m_actorTemplateID": 0, "m_cameraZoneName": zone,
              # The copied line's own stand-in and animations (Rear Courtyard's Helena) would show its actor instead.
              "m_npcStandInList": [], "m_dialogAnimationList": [], "m_dialogTurningList": [], "m_idleAnimation": "",
              "m_secondaryCameraName": "", "m_standInPlayerTag": "", "m_walkAwayNpcTemplateID": 0})
    if target is None:
        e.update({"m_cameraName": "", "m_cameraOffsetX": 0, "m_cameraOffsetY": 0, "m_cameraOffsetZ": 0, "m_pitch": 0, "m_yaw": 0})
        return e
    tx, ty, tz = target
    sx, sy = source
    d = math.hypot(sx - tx, sy - ty) or 1.0
    cx, cy = tx + (sx - tx) / d * CAMERA_DISTANCE, ty + (sy - ty) / d * CAMERA_DISTANCE
    e.update({"m_cameraName": "LOCATION", "m_cameraOffsetX": round(cx, 3), "m_cameraOffsetY": round(cy, 3),
              "m_cameraOffsetZ": round(tz + CAMERA_HEIGHT, 3), "m_yaw": round(math.atan2(tx - cx, ty - cy), 6),
              "m_pitch": CAMERA_PITCH, "m_roll": 0, "m_cameraHidePlayers": 1, "m_interpolationDuration": 2})
    return e


WALL = re.compile("blocker|collision|barrier", re.I)


def add_ways(goals, fights, places, ways, zone):
    """Each fight but the last opens the way on to the next, as the game's encounters do in their steps' results: the
    gate (a fence, door, bridge) nearest the line between this fight's circle and the next goes to its "Open" state,
    and the wall by it (a blocker or collision within 600) goes. Returns how many gates were opened."""
    def dist_to_segment(p, a, b):
        ax, ay, bx, by = a["X"], a["Y"], b["X"], b["Y"]
        dx, dy = bx - ax, by - ay
        t = max(0.0, min(1.0, ((p["X"] - ax) * dx + (p["Y"] - ay) * dy) / ((dx * dx + dy * dy) or 1.0)))
        return math.hypot(p["X"] - (ax + t * dx), p["Y"] - (ay + t * dy)), t

    gates = [w for w in ways if not WALL.search(w["Name"])]
    walls = [w for w in ways if WALL.search(w["Name"])]
    if json.dumps(goals).count('"m_dynaModState": "Open"'):
        return 0  # opened already (an earlier run)
    opened = 0
    for k, step in enumerate(fights[:-1]):
        if k + 1 >= len(places):
            break
        a, b = places[k], places[k + 1]
        between = [(d, g) for g in gates for d, t in [dist_to_segment(g, a, b)] if 0.05 < t < 0.95 and d < 800]
        if not between:
            continue
        gate = min(between, key=lambda x: x[0])[1]
        near = [w for w in walls if math.hypot(w["X"] - gate["X"], w["Y"] - gate["Y"]) <= 600]
        results = goals[step].setdefault("m_completeResults", {"m_results": []}).setdefault("m_results", [])
        mod = lambda tag, state, remove: {"$type": T.format("ResAddDynaMod"), "m_dynaModClientTag": tag, "m_dynaModRemove": remove,
                                          "m_useQuestAsOriginator": False, "m_dynaModState": state, "m_zoneName": zone,
                                          "m_bShowsObject": False, "m_persist": True, "m_requirements": None}
        results.append(mod(gate["Name"], "Open", False))
        results.extend(mod(w["Name"], "", True) for w in near)
        opened += 1
    return opened


def code_hash(name):
    """KingsIsle's string ID of a quest code: the template ID of a quest Wizard404 knows by it."""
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


def self_check():
    assert code_hash("KM-SWEET-ENC-001") == 933916414
    room = [{"X": 0, "Y": -1155}, {"X": 0, "Y": 1679}, {"X": 0, "Y": 4885}]
    ways = [{"Name": "KM-SlidingFence instance-1", "X": 0, "Y": 313}, {"Name": "KM-SlidingFenceBlocker instance1", "X": 43, "Y": 888},
            {"Name": "KM-SlidingFence instance-2", "X": 0, "Y": 3365}, {"Name": "KM-SlidingFenceBlocker instance2", "X": 12, "Y": 3930}]
    g = [{"m_completeResults": {"m_results": []}} for _ in range(6)]
    assert add_ways(g, [1, 3, 5], room, ways, "z") == 2
    assert [r["m_dynaModClientTag"] for r in g[1]["m_completeResults"]["m_results"]] == ["KM-SlidingFence instance-1", "KM-SlidingFenceBlocker instance1"]
    """The rules the scenes rest on, checked on the cases they were taken from."""
    assert is_name("Hangriest Gobbler") and is_name("Deeper") and not is_name("Mmmm, marshmallow.")
    # The game's close-up of Helena in Rear Courtyard: camera at (-4297, -4229) turned 2.24 to her stand-in.
    e = entry({}, "k", "n", "", "z", (-2428.0, -5605.0, 0.0), (-4297.0, -4229.0))
    assert abs(e["m_yaw"] - 2.24) < 0.05, e["m_yaw"]
    assert align([2.5, 7.0, 9.4], [7.0]) == [1] and align([5.2, 3.0], [4.5, 2.0]) == [0, 1]
    assert spoken_seconds("Mmmm, marshmallow.") < spoken_seconds("Puny human, Gobbler hangriest there is. Give me meat and stuff and candy and bones. Or GOBBLER SMASH!")


def main():
    self_check()
    server, enc_file, stand_file, out = sys.argv[1:5]
    only = re.compile(sys.argv[sys.argv.index("--only") + 1]) if "--only" in sys.argv else None
    # --records <Wizard404 raw folder>: a record names its steps' texts by key, which says which text file is the quest's.
    file_of = {}
    if "--records" in sys.argv:
        for path in glob.glob(os.path.join(sys.argv[sys.argv.index("--records") + 1], "*.json")):
            try:
                pd = json.load(open(path, encoding="utf-8"))["data"]["quest"]["parsed_data"]
            except Exception:
                continue
            keys = [g.get("tally_text_key") for g in pd.get("goals") or [] if (g.get("tally_text_key") or "").upper().startswith("WIZQST")]
            if keys:
                tid, code = str(pd.get("template_id")), pd.get("object_name") or ""
                # A record fetched by its code's hash carries the display name where the code goes ("Pow-Pow-Power Room"),
                # so it is also known by that hash.
                for name in (code, f"{code.split('-')[0]}-W404-{tid}", "#" + tid):
                    file_of[name] = keys[0].rsplit("_", 1)[0]
    qdir = os.path.join(server, "spiraldb-extra", "QuestTemplates")
    zone_encounters = json.load(open(enc_file, encoding="utf-8"))
    standins = json.load(open(stand_file, encoding="utf-8"))
    started = time.time()

    def log(text):
        print(f"[{time.time() - started:6.1f}s] {text}", flush=True)

    log("Reading the game's quest text files (Root.wad)...")
    texts = quest_texts()
    log(f"  {len(texts)} quest text files")
    log("Reading the game's quest list (CSR.wad)...")
    in_game = game_quest_names()
    log(f"  {len(in_game)} game quests")
    log("Reading the voice files (Sound_Dialogue wads)...")
    all_voices = voices()
    log(f"  {len(all_voices)} voices")
    mob_names = name_texts()
    log(f"Reading the server's quests ({qdir})...")

    used, used_sounds = {}, set()
    for fn in os.listdir(qdir):
        t = open(os.path.join(qdir, fn), encoding="utf-8-sig").read()
        for k, i in re.findall(r"(WizQst[0-9A-Fa-f]+)_(\d{8})", t):
            used.setdefault(k.upper(), set()).add(i)
        used_sounds.update(re.findall(r'"m_soundFile":\s*"([^"]+)"', t))

    # A game dialog line to copy the scene settings from.
    sample = json.load(open(os.path.join(qdir, "questtemplates_EM-NIMB-ENC-004.json"), encoding="utf-8-sig"))
    template = next(e for g in sample["m_goals"] for r in (g.get("m_completeResults") or {}).get("m_results") or []
                    if "ResActorDialog" in r.get("$type", "") for e in r["m_dialog"]["m_dialogEntries"])

    # Each step text -> the free text files that have it, built once. A file is taken when another quest speaks its
    # lines; its step texts are shared (a Wizard404 copy of the same encounter shows them).
    files_by_short = {}
    for key, lines in texts.items():
        if any(not is_name(lines.get(i, "")) for i in used.get(key.upper(), ())):
            continue
        for t in {t for t in lines.values() if is_name(t)}:
            files_by_short.setdefault(t, []).append(key)

    os.makedirs(os.path.join(out, "QuestTemplates"), exist_ok=True)
    report = []
    total = sum(len(v) for v in zone_encounters.values())
    log(f"Building scenes for up to {total} encounters...")
    done = 0
    nonlocal_written = [0]
    for zone, names in sorted(zone_encounters.items()):
        for name in names:
            done += 1
            if done % 10 == 0 or done == total:
                log(f"  {done}/{total} looked at, {nonlocal_written[0]} written")
            if only and not only.search(name):
                continue
            path = os.path.join(qdir, f"questtemplates_{name}.json")
            if name in in_game or not os.path.exists(path):
                continue
            quest = json.load(open(path, encoding="utf-8-sig"))
            goals = quest.get("m_goals") or []
            if len(goals) < 2:
                continue
            has_scenes = any("ResActorDialog" in json.dumps(g.get("m_completeResults")) for g in goals)

            fights = [i for i, g in enumerate(goals) if g.get("m_goalType") == "GOAL_TYPE_BOUNTY"]
            zone_data = standins.get(zone) or {}
            start = next((s for s in zone_data.get("Spots") or [] if s["Name"] == "Start"), None)
            origin = (start["X"], start["Y"]) if start else (0.0, 0.0)
            stands = sorted(zone_data.get("StandIns") or [], key=lambda s: math.hypot(s["X"] - origin[0], s["Y"] - origin[1]))
            circles = zone_data.get("Circles") or []
            # Each fight's place: the combat circle by the stand-in placed for it (the server does not show the editor's
            # stand-ins; the creatures stand round the circle), else the circles in the order reached from the start.
            if stands and circles:
                places = [min(circles, key=lambda c: math.hypot(c["X"] - s["X"], c["Y"] - s["Y"])) for s in stands]
            else:
                places = sorted(circles or stands, key=lambda c: math.hypot(c["X"] - origin[0], c["Y"] - origin[1]))

            opened = add_ways(goals, fights, places, zone_data.get("Ways") or [], zone)
            if opened:
                log(f"  {name}: {opened} gates opened by its fights")

            def write_quest(note):
                nonlocal_written[0] += 1
                with open(os.path.join(out, "QuestTemplates", f"questtemplates_{name}.json"), "w", encoding="utf-8") as f:
                    json.dump(quest, f, indent=2, ensure_ascii=False)
                report.append(f"{name}: {note}" + (f", {opened} gates opened by its fights" if opened else ""))

            if has_scenes:
                if opened:
                    write_quest("scenes already there")
                continue

            wanted = {(g.get("m_tallyCounter") or {}).get("m_descriptor", "").strip() for g in goals} - {""}
            scores = {}
            for text in wanted:
                for key in files_by_short.get(text, ()):
                    scores[key] = scores.get(key, 0) + 1
            best, score = max(sorted(scores.items()), key=lambda kv: kv[1], default=(None, 0))
            known = file_of.get(name) or file_of.get("#" + str(code_hash(name)))
            if known:
                best = next((k for k in texts if k.upper() == known.upper()), best)
                score = len(wanted) or 1
            if best is None or score < min(2, len(wanted)):
                if opened:
                    write_quest("no text file of its own found")
                else:
                    report.append(f"{name}: no text file of its own found (step texts {sorted(wanted)})")
                continue

            lines = texts[best]
            spoken = [(k, t) for k, t in sorted(lines.items()) if t and not is_name(t)]
            if not spoken:
                if opened:
                    write_quest(f"{best} has no spoken lines")
                else:
                    report.append(f"{name}: {best} has no spoken lines")
                continue
            names_by_text = {t: f"{best}_{k}" for k, t in lines.items() if is_name(t)}

            def speaker(i):
                # The end of a fight: the creature just fought speaks; otherwise the creature of the fight ahead.
                nxt = i if i in fights else next((f for f in fights if f > i), fights[-1] if fights else None)
                if nxt is None:
                    return None, None, None
                tally = goals[nxt].get("m_tallyCounter") or {}
                key = tally.get("m_descriptor2") or names_by_text.get((tally.get("m_descriptor") or "").strip())
                # The fight step's own picture is the creature's portrait; with no NPC behind a line the game shows
                # some other face.
                return key, fights.index(nxt), goals[nxt].get("m_displayImage1") or ""


            # shortcut: lines are shared over step ends by order alone (no game data says which step plays which), so an
            # encounter with many lines per fight can misplace some; replace with the game's own quest file when one turns up.
            slots = list(range(len(goals) - 1))
            per = [[] for _ in slots]
            for n, line in enumerate(spoken):
                per[min(n * len(slots) // len(spoken), len(slots) - 1)].append(line)

            # Voices: for each fight's creature, an unused voice whose name holds the creature's name, one per fight in
            # order (HangryCaveGobbler1, HangryCaveGobbler2), the one with as many files as the creature has lines first;
            # its files go to its lines in order.
            lines_of = {}
            for i, chunk in zip(slots, per):
                if chunk:
                    lines_of.setdefault(speaker(i)[1], []).extend(k for k, _ in chunk)
            voice_of, taken = {}, set()
            for fight_no in sorted(f for f in lines_of if f is not None):
                key = speaker(fights[fight_no])[0]
                words = re.findall(r"[a-z0-9]+", (mob_names.get(key) or lines.get((key or "").split("_")[-1], "")).lower())
                if not words:
                    continue
                free = {v: [p for p in files if p not in used_sounds] for v, files in all_voices.items()
                        if v not in taken and all(w in v.lower() for w in words)}
                free = {v: f for v, f in free.items() if f}
                if not free:
                    continue
                want = len(lines_of[fight_no])
                # The voice whose name is closest to the creature's (CinnamonTroll over GobblertonCinnamonTroll).
                extra = lambda v: len(re.sub(r'[^a-z]', '', v.lower())) - len(''.join(words))
                pick = sorted(free, key=lambda v: (len(free[v]) != want, extra(v), v))[0]
                taken.add(pick)
                voice_of[fight_no] = dict(zip(lines_of[fight_no], fit_voice(free[pick], [lines[k] for k in lines_of[fight_no]])))
                used_sounds.update(voice_of[fight_no].values())

            def staged(e, fight_no):
                # The fight's own stand-in (the order the stand-ins are reached in), seen from the way in.
                if stands and fight_no is not None:
                    st = stands[min(fight_no, len(stands) - 1)]
                    prev = stands[fight_no - 1] if 0 < fight_no <= len(stands) - 1 else None
                    stage(e, st, (prev["X"], prev["Y"]) if prev else origin)
                return e

            placed = 0
            for i, chunk in zip(slots, per):
                if not chunk:
                    continue
                name_key, fight_no, picture = speaker(i)
                target = source = None
                if places and fight_no is not None:
                    s = places[min(fight_no, len(places) - 1)]
                    prev = places[fight_no - 1] if 0 < fight_no <= len(places) - 1 else None
                    target = (s["X"], s["Y"], s["Z"])
                    source = (prev["X"], prev["Y"]) if prev else origin
                dialog = {"$type": T.format("ResActorDialog"), "m_dialogPrefix": "", "m_activePersona": "", "m_registryEntry": "",
                          "m_dialog": {"m_dialogTag": "Hyperlink",
                                       "m_dialogEntries": [dict(staged(entry(template, f"{best}_{k}", name_key, picture, zone, target, source), fight_no),
                                                                m_soundFile=voice_of.get(fight_no, {}).get(k, "")) for k, _ in chunk]}}
                results = goals[i].setdefault("m_completeResults", {"m_results": []})
                results.setdefault("m_results", []).extend([{"$type": T.format("ResWait"), "m_secondsToWait": 1}, dialog])
                placed += len(chunk)

            with open(os.path.join(out, "QuestTemplates", f"questtemplates_{name}.json"), "w", encoding="utf-8") as f:
                json.dump(quest, f, indent=2, ensure_ascii=False)
            voiced = sum(len(v) for v in voice_of.values())
            nonlocal_written[0] += 1
            log(f"  {name}: {placed} lines, {voiced} voiced")
            report.append(f"{name}: {placed} lines of {best} on {sum(1 for c in per if c)} step ends, "
                          f"{opened} gates opened by its fights, "
                          f"{'scenes at ' + str(len(places)) + ' fight places' if places else 'no fight places (dialog only)'}, "
                          f"{voiced} voiced ({', '.join(sorted(os.path.basename(p) for v in voice_of.values() for p in v.values()))})")

    with open(os.path.join(out, "report.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(report) + "\n")
    log(f"Done: {nonlocal_written[0]} encounters written to {os.path.join(out, 'QuestTemplates')}; details in {os.path.join(out, 'report.txt')}")


if __name__ == "__main__":
    main()
