r"""
Steps for the quests after Empyrea (Copyright (C) 2026 Niduus, AGPL like the rest of Imlight).

The game has no quest files for Karamelle, Lemuria, Novus, Wallaru and Ahmarra; the server's quests were rebuilt from
Wizard404, which recorded only the steps someone played: 285 of them stop after a step or two while the game's quest
arrow file (poi.dat) lists ten. And the game's zone files wait on steps by the game's names ("Goal 3", "Find Key"):
gates, NPC spawns and triggers of a step the server lacks, or whose game ID it does not carry, never fire.

For each such quest this:
  * adds the steps the arrows have and the quest lacks, in the arrows' order (story_scenes.new_step: fight, talk or go
    to), named the game's way, so zone triggers find them by name; existing steps keep their names (players' progress);
  * gives a step with no game ID the ID of the one arrow that matches it (same zone, same creature or NPC; or the one
    arrow of its zone), so the server's VanillaGoalNames finds it.

Usage: python rebuild_steps.py <Server folder> <questrefs.json> <out folder>
questrefs.json comes from tools\teleport-check ("questrefs"). Writes changed quests to <out>\QuestTemplates and a
report; never writes into the server.
"""
import glob
import json
import os
import sys

import make_scenes as M
import story_scenes as St

WORLDS = ("KM-", "LM-", "NV-", "WL-", "AH-")


def zone_of(g):
    return (g.get("m_destinationZone") or g.get("m_zoneTag") or "").lower()


def matches(g, arrow, kind_of):
    """Whether our step is the game's step this arrow points for: same zone, and the same creature or NPC when the
    arrow names one."""
    if zone_of(g) != arrow[1].lower():
        return False
    kind, display, object_name = kind_of.get(arrow[2], (None, "", ""))
    if kind == "Creature":
        return g.get("m_goalType") == "GOAL_TYPE_BOUNTY" and \
            ((g.get("m_tallyCounter") or {}).get("m_descriptor") or "").strip().lower() == display.lower()
    if kind == "Npc":
        return g.get("m_goalType") == "GOAL_TYPE_PERSONA" and \
            (g.get("m_personaName") or "").lower().startswith(object_name.lower())
    return g.get("m_goalType") not in ("GOAL_TYPE_BOUNTY", "GOAL_TYPE_PERSONA")


def same_kind(g, arrow, kind_of):
    """A fight for a creature's arrow, a talk for an NPC's, anything else for a spot's; in the arrow's zone."""
    kind = kind_of.get(arrow[2], (None,))[0]
    want = {"Creature": "GOAL_TYPE_BOUNTY", "Npc": "GOAL_TYPE_PERSONA"}.get(kind)
    t = g.get("m_goalType")
    return zone_of(g) == arrow[1].lower() and (t == want if want else t not in ("GOAL_TYPE_BOUNTY", "GOAL_TYPE_PERSONA"))


def game_ids(goals, arrows, kind_of):
    """Our step name -> the game's step ID, where it is certain: the step carries an ID one arrow has, or exactly one
    arrow matches the step and exactly one step matches that arrow."""
    hashes = {a[0] for a in arrows}
    out = {}
    for g in goals:
        h = St.code_hash(g["m_goalName"]) if g["m_goalName"] in St.GOAL_NAMES.values() else g.get("m_goalNameID")
        if h in hashes and sum(1 for x in goals if x.get("m_goalNameID") == h or x["m_goalName"] == St.GOAL_NAMES.get(h)) == 1:
            out[g["m_goalName"]] = h
    for a in arrows:
        if a[0] in out.values():
            continue
        steps = [g for g in goals if g["m_goalName"] not in out and matches(g, a, kind_of)]
        if len(steps) == 1 and sum(1 for b in arrows if b[0] not in out.values() and matches(steps[0], b, kind_of)) == 1:
            out[steps[0]["m_goalName"]] = a[0]
    # The rest in play order: a step is the next free arrow after the step before it that has its zone and its kind of
    # target (Wizard404 recorded the steps in the order they were played). Else the arrows would add it a second time.
    # It may pass over a free arrow only when no later step could be that arrow's (Gobbsmacked!'s "Gain Audience" took the
    # hoard's arrow past the fight's, which the next step is; the fight and the hoard search were left with none).
    at = -1
    for n, g in enumerate(goals):
        if g["m_goalName"] in out:
            at = max(at, next(i for i, a in enumerate(arrows) if a[0] == out[g["m_goalName"]]))
            continue
        later = [x for x in goals[n + 1:] if x["m_goalName"] not in out]
        # Nor past the arrow of a later step already known; the last step (the hand-in) is last whatever its number
        # (Gobbsmacked!'s talk with Rosina is "Goal 4", its hoard search, added later, "Goal 5").
        upto = min((i for i, a in enumerate(arrows) for x in goals[n + 1:-1] if out.get(x["m_goalName"]) == a[0]), default=len(arrows))
        for i, a in enumerate(arrows):
            if i >= upto:
                break
            if i <= at or a[0] in out.values():
                continue
            # By kind and room: a step's creature or NPC name can be missing (Gobbsmacked!'s fight names none).
            if same_kind(g, a, kind_of):
                out[g["m_goalName"]] = a[0]
                at = i
                break
            if any(same_kind(x, a, kind_of) for x in later):
                break
    # One step left between two known ones, with one free arrow between theirs: that arrow (KM-BLACK-MAIN-005's
    # "Defeat Jellyfish", whose creature our step names otherwise).
    place = {a[0]: i for i, a in enumerate(arrows)}
    for k in range(1, len(goals) - 1):
        prev, g, nxt = goals[k - 1]["m_goalName"], goals[k]["m_goalName"], goals[k + 1]["m_goalName"]
        if g in out or prev not in out or nxt not in out:
            continue
        free = [a for a in arrows[place[out[prev]] + 1:place[out[nxt]]] if a[0] not in out.values()]
        if len(free) == 1 and same_kind(goals[k], free[0], kind_of):
            out[g] = free[0][0]
    return out


def in_order(arrows):
    """The arrows in the game's step order: the file mostly has it, but not always (AH-BALE-MAIN-004 lists "Goal 10"
    first). Numbered steps are put in number order in the places numbered steps hold; steps named by words stay put."""
    number = {h: int(n[5:] or 0) for h, n in St.GOAL_NAMES.items()}
    slots = [i for i, a in enumerate(arrows) if a[0] in number]
    out = list(arrows)
    for i, a in zip(slots, sorted((arrows[i] for i in slots), key=lambda a: number[a[0]])):
        out[i] = a
    return out


def rebuild(quest, arrows, kind_of, names):
    """Returns (steps added, IDs given) and changes the quest; (None, reason) when it is left as it was."""
    goals = quest.get("m_goals") or []
    ids = game_ids(goals, arrows, kind_of)
    given = 0
    for g in goals:
        if g["m_goalName"] in ids and g.get("m_goalNameID") != ids[g["m_goalName"]]:
            g["m_goalNameID"] = ids[g["m_goalName"]]
            given += 1
    if len(arrows) <= len(goals):
        return 0, given
    by_hash = {h: g for g in goals for h in [ids.get(g["m_goalName"])] if h}
    new_goals, placed, added = [], set(), 0
    for i, a in enumerate(arrows):
        g = by_hash.get(a[0])
        if g is None:
            g = St.new_step(i, a, kind_of, a[1].split("/")[-1])
            g["m_goalName"] = names.get(a[0], g["m_goalName"])
            added += 1
        new_goals.append(g)
        placed.add(g["m_goalName"])
    # Steps the arrows lack (most often the hand-in talk) keep their place after the one before them.
    for i, g in enumerate(goals):
        if g["m_goalName"] not in placed:
            before = goals[i - 1]["m_goalName"] if i else None
            at = next((k + 1 for k, x in enumerate(new_goals) if x["m_goalName"] == before), len(new_goals) if i else 0)
            new_goals.insert(at, g)
    step_names = [g["m_goalName"] for g in new_goals]
    if len(set(step_names)) != len(step_names):
        return None, "step names clash"
    quest["m_goals"] = new_goals
    quest["m_goalLogic"] = St.chain(new_goals)
    quest["m_startGoals"] = [new_goals[0]["m_goalName"]]
    return added, given


def self_check():
    kind_of = {7: ("Creature", "Mock Triton", "x"), 8: ("Npc", "Duck", "LM-NPC01")}
    a = [(St.code_hash("Goal"), "Z", 1700, 0, 0, 0), (St.code_hash("Goal 1"), "Z", 7, 0, 0, 0),
         (St.code_hash("Find Key"), "Z", 1700, 1, 1, 0), (St.code_hash("Goal 3"), "Z", 8, 0, 0, 0)]
    q = {"m_goals": [{"m_goalName": "1_Go", "m_goalType": "GOAL_TYPE_WAYPOINT", "m_destinationZone": "Z", "m_goalNameID": 0},
                     {"m_goalName": "2_Kill", "m_goalType": "GOAL_TYPE_BOUNTY", "m_destinationZone": "Z", "m_goalNameID": 0,
                      "m_tallyCounter": {"m_descriptor": "Mock Triton"}}]}
    # Two go-to arrows in the zone: the go-to step is the one before the fight, in play order; nothing added twice.
    added, given = rebuild(q, a, kind_of, {St.code_hash("Find Key"): "Find Key"})
    assert given == 2 and q["m_goals"][0]["m_goalNameID"] == St.code_hash("Goal"), q
    assert [g["m_goalName"] for g in q["m_goals"]] == ["1_Go", "2_Kill", "Find Key", "Goal 3"], [g["m_goalName"] for g in q["m_goals"]]
    assert added == 2 and q["m_goalLogic"][-1]["m_completeQuest"]
    g10, g2 = (St.code_hash("Goal 10"), "Z", 0, 0, 0, 0), (St.code_hash("Goal 2"), "Z", 0, 0, 0, 0)
    word = (St.code_hash("Find Key"), "Z", 0, 0, 0, 0)
    assert in_order([g10, word, g2]) == [g2, word, g10]
    # A fight whose creature our step names otherwise, between two known steps: the one arrow between theirs.
    j = [{"m_goalName": "1", "m_goalType": "GOAL_TYPE_PERSONA", "m_destinationZone": "Z", "m_personaName": "LM-NPC01_Persona"},
         {"m_goalName": "2", "m_goalType": "GOAL_TYPE_BOUNTY", "m_destinationZone": "Z", "m_tallyCounter": {"m_descriptor": "Jelly"}},
         {"m_goalName": "3", "m_goalType": "GOAL_TYPE_BOUNTY", "m_destinationZone": "Z", "m_tallyCounter": {"m_descriptor": "Mock Triton"}}]
    arr = [(1, "Z", 8, 0, 0, 0), (2, "Z", 99, 0, 0, 0), (3, "Z", 7, 0, 0, 0)]
    assert game_ids(j, arr, kind_of | {99: ("Creature", "Jellyfish", "y")}) == {"1": 1, "2": 2, "3": 3}
    # Gobbsmacked!: the door use has no arrow; it must not take the hoard's past the fight's, which the next step is.
    k = {7: ("Creature", "Oogie", "x"), 8: ("Npc", "King", "KM-King"), 9: ("Npc", "Rosina", "KM-Ros")}
    arr = [(1, "T", 0, 0, 0, 0), (3, "Z", 7, 0, 0, 0), (4, "Z", 8, 0, 0, 0), (5, "L", 9, 0, 0, 0), (6, "Z", 0, 0, 0, 0)]
    gs = [{"m_goalName": "go", "m_goalType": "GOAL_TYPE_WAYPOINT", "m_destinationZone": "T"},
          {"m_goalName": "door", "m_goalType": "GOAL_TYPE_USAGE", "m_destinationZone": "Z"},
          {"m_goalName": "fight", "m_goalType": "GOAL_TYPE_BOUNTY", "m_destinationZone": "Z", "m_tallyCounter": {"m_descriptor": ""}},
          {"m_goalName": "hoard", "m_goalType": "GOAL_TYPE_WAYPOINT", "m_destinationZone": "Z"},
          {"m_goalName": "ros", "m_goalType": "GOAL_TYPE_PERSONA", "m_destinationZone": "L", "m_personaName": "KM-Ros_Persona"}]
    assert game_ids(gs, arr, k) == {"go": 1, "fight": 3, "hoard": 6, "ros": 5}, game_ids(gs, arr, k)
    # One go-to arrow, one go-to step: certain.
    q2 = {"m_goals": [{"m_goalName": "1_Go", "m_goalType": "GOAL_TYPE_WAYPOINT", "m_destinationZone": "Z", "m_goalNameID": 0}]}
    assert game_ids(q2["m_goals"], a[:1], kind_of) == {"1_Go": St.code_hash("Goal")}


def main():
    self_check()
    server, refs_file, out = sys.argv[1:4]
    qdir = os.path.join(server, "spiraldb-extra", "QuestTemplates")
    arrow_of, kind_of = St.arrows(), St.kinds(server)
    # The game's own step names the zone files use ("Find Key"), by their hash, to name added steps.
    names = {St.code_hash(r["Goal"]): r["Goal"] for r in json.load(open(refs_file, encoding="utf-8"))
             if r["Kind"] == "goal" and r["Goal"]}
    names.update(St.GOAL_NAMES)
    os.makedirs(os.path.join(out, "QuestTemplates"), exist_ok=True)
    report, written, total_added, total_given = [], 0, 0, 0
    for path in sorted(glob.glob(os.path.join(qdir, "questtemplates_*.json"))):
        quest = json.load(open(path, encoding="utf-8-sig"))
        name = quest.get("m_questName") or ""
        if not name.upper().startswith(WORLDS):
            continue
        tid = name.split("-W404-")[1] if "-W404-" in name else None
        arrows = in_order(arrow_of.get(St.code_hash(name)) or (arrow_of.get(int(tid) & 0xFFFFFFFF) if tid else None) or [])
        if not arrows:
            report.append(f"{name}: no arrows")
            continue
        added, given = rebuild(quest, arrows, kind_of, names)
        if added is None:
            report.append(f"{name}: {given}; left as it was")
            continue
        if not added and not given:
            continue
        with open(os.path.join(out, "QuestTemplates", os.path.basename(path)), "w", encoding="utf-8") as f:
            json.dump(St.type_first(quest), f, indent=2, ensure_ascii=False)
        written += 1
        total_added += added
        total_given += given
        report.append(f"{name}: {added} steps added, {given} game IDs given ({len(quest['m_goals'])} steps)")
    with open(os.path.join(out, "report.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(report) + "\n")
    print(f"{written} quests written, {total_added} steps added, {total_given} game IDs given; {out}\\report.txt")


if __name__ == "__main__":
    main()
