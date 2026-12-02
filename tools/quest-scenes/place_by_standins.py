r"""
Scene lines of the rebuilt quests go to the step where their stand-in stands (Copyright (C) 2026 Niduus, AGPL like the
rest of Imlight).

The scene tools shared a quest's scene lines over its steps by order alone, so a conversation could be cut in three: Hit
the Gym's talk with the guard at the Gym's second door (KM-GOBB-MAIN-004) ended after the fight inside the Gym, its
camera on the door's stand-in from inside the Gym. Each line names the stand-in it plays at (KM_StandIn_Rosina_02), and
the zone files say where each stand-in stands: a line plays at the end of the step whose quest arrow points nearest its
stand-in, in the stand-in's zone. A line with no stand-in (the guard's answer) belongs to the line before it.

A quest is changed only when every line with a stand-in finds its step and the lines stay in play order.

Usage: python place_by_standins.py <Server folder> <standins.json> <out folder>
standins.json: tools\teleport-check "standins" output (all-standins.json here). Writes changed quests to
<out>\QuestTemplates and a report; never writes into the server.
"""
import glob
import json
import math
import os
import sys

import make_scenes as M
import rebuild_steps as R
import story_scenes as St

DIALOG, WAIT = "ResActorDialog", "ResWait"


def standin_of(e):
    names = e.get("m_npcStandInList") or []
    if names:
        return names[0]
    persona = (e.get("m_personaName") or "").removesuffix("_Persona")
    return persona if "_standin_" in persona.lower() else None


def scene_results(goal):
    return [r for r in (goal.get("m_completeResults") or {}).get("m_results") or [] if DIALOG in r.get("$type", "")]


def place(quest, arrows, standins):
    """Returns how many lines moved (0: already right), or None when the quest is left as it was."""
    goals = quest.get("m_goals") or []
    spot = {}
    for i, g in enumerate(goals):
        a = next((a for a in arrows if a[0] == g.get("m_goalNameID")), None)
        if a:
            spot[i] = a
    lines = [(i, e) for i, g in enumerate(goals) for r in scene_results(g) for e in r["m_dialog"]["m_dialogEntries"]]
    if not lines:
        return 0
    zone_of = {i: (spot[i][1] if i in spot else g.get("m_destinationZone") or "") for i, g in enumerate(goals)}

    def stand_in(zone, name):
        return next((s for s in (standins.get(zone) or {}).get("StandIns") or [] if s["Name"].lower() == name.lower()), None)

    # Only what is certain: one talk at one stand-in plays in one room, so a line of it whose step is in another room goes
    # to the step the talk began on (Hit the Gym's guard talk at the Gym's second door went on inside the Gym); a talk
    # whose step's room has no such stand-in goes to the nearest step after the line before it whose room has one. Within
    # a room the lines stay where they are; a line with no stand-in goes with the line before it when that one moved.
    want, scene, prev, moved_prev = [], None, None, False
    for i, e in lines:
        name = standin_of(e)
        if name is None:
            w = prev if moved_prev else (None, i, zone_of[i], None)
            want.append(w)
            prev = w
            continue
        if scene and scene[0] == name.lower() and zone_of[i] != scene[2]:
            w = (None, scene[1], scene[2], stand_in(scene[2], name))
        elif stand_in(zone_of[i], name) and (prev is None or i >= prev[1]):
            w = (None, i, zone_of[i], stand_in(zone_of[i], name))
        else:
            after = prev[1] if prev else 0
            k = min((k for k in range(len(goals)) if k >= after and stand_in(zone_of[k], name)), key=lambda k: abs(k - i), default=None)
            if k is None:
                return None
            w = (None, k, zone_of[k], stand_in(zone_of[k], name))
        if not scene or scene[0] != name.lower():
            scene = (name.lower(), w[1], w[2])
        moved_prev = w[1] != i
        want.append(w)
        prev = w
    if any(want[j][1] > want[j + 1][1] for j in range(len(want) - 1)):
        return None
    # The last step's end is the quest's end: a line there plays when it is already over.
    if any(w[1] == len(goals) - 1 for w in want):
        return None
    moved = sum(1 for (i, _), w in zip(lines, want) if i != w[1])
    if not moved and all(e.get("m_cameraZoneName") == w[2] for (_, e), w in zip(lines, want)):
        return 0
    for g in goals:
        results = (g.get("m_completeResults") or {}).get("m_results") or []
        keep, k = [], 0
        while k < len(results):
            r = results[k]
            if WAIT in r.get("$type", "") and k + 1 < len(results) and DIALOG in results[k + 1].get("$type", ""):
                k += 1
                continue
            if DIALOG not in r.get("$type", ""):
                keep.append(r)
            k += 1
        if g.get("m_completeResults"):
            g["m_completeResults"]["m_results"] = keep
    by_step = {}
    for (_, e), (_, step, zone, stand) in zip(lines, want):
        e["m_cameraZoneName"] = zone
        if standin_of(e) and stand:
            start = next((s for s in (standins.get(zone) or {}).get("Spots") or [] if s["Name"] == "Start"), None) or {"X": 0.0, "Y": 0.0}
            M.stage(e, stand, (start["X"], start["Y"]))
        by_step.setdefault(step, []).append(e)
    for step, entries in by_step.items():
        goals[step].setdefault("m_completeResults", {"m_results": []}).setdefault("m_results", []).extend([
            {"$type": M.T.format(WAIT), "m_secondsToWait": 1},
            {"$type": M.T.format(DIALOG), "m_dialogPrefix": "", "m_activePersona": "", "m_registryEntry": "",
             "m_dialog": {"m_dialogTag": "Hyperlink", "m_dialogEntries": entries}}])
    return moved


def self_check():
    h = [St.code_hash(n) for n in ("Goal", "Goal 1", "Goal 2", "Goal 3")]
    arrows = [(h[0], "Town", 0, -5082, -4126, 0), (h[1], "Town", 0, -5812, -3057, 0), (h[2], "Gym", 0, 101, -6812, 0),
              (h[3], "Lab", 0, 460, -389, 0)]
    standins = {"Town": {"StandIns": [{"Name": "R_StandIn_01", "X": -5375, "Y": -4125, "Z": 0},
                                      {"Name": "R_StandIn_02", "X": -5078, "Y": -3150, "Z": 0}]},
                "Gym": {"StandIns": [{"Name": "R_StandIn_02", "X": -493, "Y": -2860, "Z": 0}]}}
    line = lambda k, s=None: {"m_dialog": k, "m_npcStandInList": [s] if s else [], "m_personaName": ""}
    dlg = lambda *es: [{"$type": WAIT}, {"$type": DIALOG, "m_dialog": {"m_dialogEntries": list(es)}}]
    q = {"m_goals": [{"m_goalNameID": h[0], "m_completeResults": {"m_results": dlg(line("5", "R_StandIn_01"), line("6"))}},
                     {"m_goalNameID": h[1], "m_completeResults": {"m_results": dlg(line("7", "R_StandIn_02"), line("8"))}},
                     {"m_goalNameID": h[2], "m_completeResults": {"m_results": [{"$type": "ResOther"}] + dlg(line("9", "R_StandIn_02"), line("10"))}},
                     {"m_goalNameID": h[3]}]}
    assert place(q, arrows, standins) == 2
    said = [[e["m_dialog"] for r in scene_results(g) for e in r["m_dialog"]["m_dialogEntries"]] for g in q["m_goals"]]
    assert said == [["5", "6"], ["7", "8", "9", "10"], [], []], said
    assert q["m_goals"][2]["m_completeResults"]["m_results"] == [{"$type": "ResOther"}]
    # Lines before any stand-in stay; a later stand-in shared by two steps of one room takes the one after them.
    standins["Gym"]["StandIns"].append({"Name": "R_StandIn_09", "X": 101, "Y": -6000, "Z": 0})
    q = {"m_goals": [{"m_goalNameID": h[0]}, {"m_goalNameID": h[1]},
                     {"m_goalNameID": h[2], "m_completeResults": {"m_results": dlg(line("1"), line("2"))}},
                     {"m_goalNameID": h[3], "m_completeResults": {"m_results": dlg(line("3", "R_StandIn_09"))}}]}
    arrows.append((St.code_hash("Goal 4"), "Gym", 0, 101, -6100, 0))
    q["m_goals"].append({"m_goalNameID": St.code_hash("Goal 4")})
    q["m_goals"][3]["m_goalNameID"] = h[2]
    q["m_goals"][2]["m_goalNameID"] = h[1]
    place(q, arrows, standins)
    said = [[e["m_dialog"] for r in scene_results(g) for e in r["m_dialog"]["m_dialogEntries"]] for g in q["m_goals"]]
    assert said[2] == ["1", "2"] and said[3] == ["3"], said
    # One room: lines at one stand-in over a go-to step and a fight stay as they are.
    q = {"m_goals": [{"m_goalNameID": h[2], "m_completeResults": {"m_results": dlg(line("1", "R_StandIn_02"))}},
                     {"m_goalNameID": St.code_hash("Goal 4"), "m_completeResults": {"m_results": dlg(line("2", "R_StandIn_02"))}},
                     {"m_goalNameID": h[3]}]}
    assert place(q, arrows, standins) == 0


def main():
    self_check()
    server, stand_file, out = sys.argv[1:4]
    qdir = os.path.join(server, "spiraldb-extra", "QuestTemplates")
    standins = json.load(open(stand_file, encoding="utf-8"))
    arrow_of, in_game = St.arrows(), M.game_quest_names()
    os.makedirs(os.path.join(out, "QuestTemplates"), exist_ok=True)
    report, written, moved_total = [], 0, 0
    for path in sorted(glob.glob(os.path.join(qdir, "questtemplates_*.json"))):
        quest = json.load(open(path, encoding="utf-8-sig"))
        name = quest.get("m_questName") or ""
        if name in in_game:
            continue
        tid = name.split("-W404-")[1] if "-W404-" in name else None
        arrows = R.in_order(arrow_of.get(St.code_hash(name)) or (arrow_of.get(int(tid) & 0xFFFFFFFF) if tid else None) or [])
        if not arrows:
            continue
        moved = place(quest, arrows, standins)
        if moved is None:
            if any(standin_of(e) for g in quest.get("m_goals") or [] for r in scene_results(g) for e in r["m_dialog"]["m_dialogEntries"]):
                report.append(f"{name}: left as it was (a stand-in has no step, or the lines would leave play order)")
            continue
        if not moved:
            continue
        with open(os.path.join(out, "QuestTemplates", os.path.basename(path)), "w", encoding="utf-8") as f:
            json.dump(St.type_first(quest), f, indent=2, ensure_ascii=False)
        written += 1
        moved_total += moved
        report.append(f"{name}: {moved} lines moved to their stand-in's step")
    with open(os.path.join(out, "report.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(report) + "\n")
    print(f"{written} quests, {moved_total} lines moved; {out}\\report.txt")


if __name__ == "__main__":
    main()
