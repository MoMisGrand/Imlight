r"""
Each line of a rebuilt quest gets its own voice file, from the game's list of the quest's voices (Copyright (C) 2026 Niduus,
AGPL like the rest of Imlight).

Root.wad's PatchDepends.txt lists, for each quest, the voice files its lines play: "::<quest code hash>=<voice file>"
(KM-GOBB-ENC-001 -> Rosina_003_52 to _58). The scene tools guessed voices by name and length, so lines played another
quest's files or their neighbour's (One Snotty Gym's first line had Rosina_003_16, and each line after it the file of the
line before). For each quest the game has no file of its own for (rebuilt from Wizard404) and that has such a list:
a speaker's lines, in the quest text's order, get that speaker's listed files, in number order, when there are as many
of each.

Usage: python fix_voices.py <Server folder> <out folder>
Writes changed quests to <out>\QuestTemplates and a report; never writes into the server.
"""
import glob
import json
import os
import re
import sys

import make_scenes as M
import story_scenes as St

VOICE = re.compile(r"Sound/Dialogue/(.+?)_[^_/]+_(\d+)\.mp3$")


def voice_lists():
    """Quest code hash -> {speaker: [voice files in number order]}."""
    data = next(d for n, d in M.wad_entries(os.path.join(M.GAME, "Root.wad"), lambda n: n == "PatchDepends.txt"))
    out = {}
    for line in data.decode("latin1").splitlines():
        m = re.match(r"::(\d+)=(.*)$", line.strip())
        v = VOICE.search(m.group(2)) if m else None
        if v:
            out.setdefault(int(m.group(1)), {}).setdefault(v.group(1), []).append((int(v.group(2)), m.group(2)))
    return {h: {s: [p for _, p in sorted(f)] for s, f in sp.items()} for h, sp in out.items()}


def list_for(quest, lists):
    """The quest's voices: the game files them under the quest before it (to have them ready when it is offered), an
    encounter (no quest before it) under its own code. Checked on the game's own quests: 1,737 of 2,257 exactly."""
    name = quest.get("m_questName") or ""
    before = {x for x in re.findall(r'"m_questName":\s*"([^"]+)"', json.dumps(quest.get("m_requirements"))) if x and x != name}
    pool = {}
    for h in [St.code_hash(p) for p in before] or [St.code_hash(name)]:
        for speaker, files in lists.get(h, {}).items():
            pool.setdefault(speaker, [])
            pool[speaker] += [f for f in files if f not in pool[speaker]]
    return {s: sorted(f, key=lambda p: int(VOICE.search(p).group(2))) for s, f in pool.items()}


def entries(quest):
    """Every spoken line of the quest that plays a voice file."""
    def walk(o):
        if isinstance(o, dict):
            if o.get("m_dialog") and isinstance(o.get("m_soundFile"), str) and VOICE.search(o["m_soundFile"]):
                yield o
            for v in o.values():
                yield from walk(v)
        elif isinstance(o, list):
            for v in o:
                yield from walk(v)
    return list(walk(quest))


def key_order(e):
    a, _, i = e["m_dialog"].rpartition("_")
    return a, int(i) if i.isdigit() else 0


def recorded():
    """Text key -> the voice file Wizard404 saw it play with (exact; key order is right for only 87% of lines)."""
    out = {}
    for path in glob.glob(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "wizard404-quests", "raw", "*.json")):
        try:
            pd = json.load(open(path, encoding="utf-8"))["data"]["quest"]["parsed_data"]
        except Exception:
            continue
        for x in pd.get("dialog_list") or []:
            if x.get("dialog_key") and VOICE.search(x.get("sound_file") or ""):
                out[x["dialog_key"]] = x["sound_file"].split("/")[-1]
    return out


def fix(quest, lists, known=None):
    """Returns how many lines got another file. A line Wizard404 recorded keeps its file; the others get, in text key
    order, the speaker's listed files no recorded line plays."""
    known = known or {}
    changed = 0
    by_speaker = {}
    for e in entries(quest):
        by_speaker.setdefault(VOICE.search(e["m_soundFile"]).group(1), []).append(e)
    for speaker, lines in by_speaker.items():
        files = lists.get(speaker)
        # The same line can sit in two places (a step's talk and a scene): one file per distinct line.
        keys = sorted({e["m_dialog"] for e in lines}, key=lambda k: key_order({"m_dialog": k}))
        file_of = {k: next((f for f in files or [] if f.endswith("/" + known[k])), None) for k in keys if k in known}
        file_of = {k: f for k, f in file_of.items() if f}
        rest = [k for k in keys if k not in known]
        free = [f for f in files or [] if f not in file_of.values()]
        if rest and len(free) == len(rest):
            file_of.update(zip(rest, free))
        if not file_of:
            continue
        for e in lines:
            if e["m_dialog"] in file_of and e["m_soundFile"] != file_of[e["m_dialog"]]:
                e["m_soundFile"] = file_of[e["m_dialog"]]
                changed += 1
    return changed


def self_check():
    p = "|Sound_Dialogue_003|WorldData|Sound/Dialogue/"
    q = {"m_goals": [{"r": [{"m_dialog": "WizQst1_00000008", "m_soundFile": p + "Rosina_003_16.mp3"},
                            {"m_dialog": "WizQst1_00000010", "m_soundFile": p + "Rosina_003_52.mp3"}]}]}
    lists = {"Rosina": [p + "Rosina_003_52.mp3", p + "Rosina_003_53.mp3"]}
    assert fix(q, lists) == 2 and [e["m_soundFile"][-6:] for e in entries(q)] == ["52.mp3", "53.mp3"]
    assert fix(q, {"Rosina": [p + "Rosina_003_52.mp3"]}) == 0  # counts differ: left alone
    # A recorded line keeps its file even out of key order; the other line gets the file left.
    q = {"r": [{"m_dialog": "WizQst1_00000001", "m_soundFile": p + "Rosina_003_52.mp3"},
               {"m_dialog": "WizQst1_00000002", "m_soundFile": p + "Rosina_003_52.mp3"}]}
    assert fix(q, lists, {"WizQst1_00000001": "Rosina_003_53.mp3"}) == 1
    assert [e["m_soundFile"][-6:] for e in entries(q)] == ["53.mp3", "52.mp3"]


def main():
    self_check()
    server, out = sys.argv[1:3]
    qdir = os.path.join(server, "spiraldb-extra", "QuestTemplates")
    lists, in_game, known = voice_lists(), M.game_quest_names(), recorded()
    os.makedirs(os.path.join(out, "QuestTemplates"), exist_ok=True)
    report, written, lines = [], 0, 0
    for path in sorted(glob.glob(os.path.join(qdir, "questtemplates_*.json"))):
        quest = json.load(open(path, encoding="utf-8-sig"))
        name = quest.get("m_questName") or ""
        if name in in_game and "--game" not in sys.argv:
            continue
        n = fix(quest, list_for(quest, lists), known)
        if not n:
            continue
        with open(os.path.join(out, "QuestTemplates", os.path.basename(path)), "w", encoding="utf-8") as f:
            json.dump(St.type_first(quest), f, indent=2, ensure_ascii=False)
        written += 1
        lines += n
        report.append(f"{name}: {n} lines")
    with open(os.path.join(out, "report.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(report) + "\n")
    print(f"{written} quests, {lines} lines given their own voice file; {out}\\report.txt")


if __name__ == "__main__":
    main()
