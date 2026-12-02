r"""
Speakers for the generated encounter scenes (Copyright (C) 2026 Niduus, AGPL like the rest of Imlight).

make_scenes.py gave each encounter line to the creature of the fight ahead. The game's own encounters are mostly NPC
speech (84% of their lines name an NPC; 4% a creature), and the scenes' stand-ins show who is really talking: Pipeline
Cave's four KM_Standin_Greta stand-ins, while the lines named the Marshfellow. For each generated line this:
  * keeps a line whose speaker is already the stand-in shown with it (the Gobbler Job's Gobblers);
  * otherwise, with a stand-in shown, makes the speaker the real NPC of the stand-in's name in the same world when there
    is exactly one (the game names Arcanum's Ione, AR-ARC-NPC25_Persona, while showing AR_StandIn_Ione_NearTree), else
    the stand-in's own persona; the portrait comes from the NPC, and the voice from that speaker's unused files numbered
    near the ones the same area's quests use, matched by length (make_scenes.fit_voice), or none;
  * with no stand-in in the room, leaves the line without a name, portrait or voice: nothing says who speaks.

Usage: python respeak.py <Server folder> <quest-name list file> [--also <QuestTemplates folder>]
The list holds the generated encounters' quest file names (questtemplates_<code>.json), one a line. Files are changed in
place, in the server's QuestTemplates and in --also (the repo's copy) when given; back them up first.
"""
import csv
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import make_scenes as M  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))


def norm(s):
    return re.sub(r"[^a-z0-9]", "", (s or "").lower())


def area_of(quest_name):
    """The quest's area: its code's first two parts (KM-GUM-ENC-002 -> KM-GUM)."""
    return "-".join(quest_name.split("-")[:2])


def voice_window(numbers, used):
    """The unused file numbers a speaker may use here: near the ones the area's quests use."""
    if not used:
        return []
    lo, hi = min(used) - 3, max(used) + 12
    return [n for n in numbers if lo <= n <= hi and n not in used]


def self_check():
    assert area_of("KM-GUM-ENC-002") == "KM-GUM"
    assert voice_window([15, 16, 17, 18, 21, 22, 40], {17, 18}) == [15, 16, 21, 22]
    assert voice_window([1, 2], set()) == []


def main():
    self_check()
    server, listing = sys.argv[1], sys.argv[2]
    folders = [os.path.join(server, "spiraldb-extra", "QuestTemplates")]
    if "--also" in sys.argv:
        folders.append(sys.argv[sys.argv.index("--also") + 1])
    names = [l.strip() for l in open(listing, encoding="utf-8") if l.strip()]

    standins = json.load(open(os.path.join(HERE, "all-standins.json"), encoding="utf-8"))
    templates = json.load(open(os.path.join(HERE, "standin-templates.json"), encoding="utf-8"))
    tag_template = {s["Name"]: s["Template"] for z in standins.values() for s in z.get("StandIns") or []}
    texts = M.name_texts()
    quest_texts = {k.upper(): v for k, v in M.quest_texts().items()}

    def text_of(key):
        if not key:
            return ""
        if key in texts:
            return texts[key]
        if key.upper().startswith("WIZQST") and "_" in key:
            f, i = key.rsplit("_", 1)
            return quest_texts.get(f.upper(), {}).get(i, key)
        return key

    # The real NPCs by world and name: Server\id-lookup\ids.csv, NPCs that are not stand-ins.
    npcs = {}
    with open(os.path.join(server, "id-lookup", "ids.csv"), encoding="utf-8", errors="ignore") as f:
        for row in csv.DictReader(f):
            obj = os.path.splitext(os.path.basename(row.get("Path") or ""))[0]
            if row.get("Kind") != "Npc" or not obj or "standin" in obj.lower():
                continue
            npcs.setdefault((obj.split("-")[0].split("_")[0].upper(), norm(row.get("Name"))), set()).add(obj)

    all_voices = M.voices()
    numbered = {}
    for v, files in all_voices.items():
        for p in files:
            m = re.search(r"_(\d+)\.mp3$", p)
            if m:
                numbered.setdefault(v, []).append((int(m.group(1)), p))
    used_by = {}  # voice file -> quests using it
    for fn in os.listdir(folders[0]):
        for p in re.findall(r'"m_soundFile":\s*"([^"]+)"', open(os.path.join(folders[0], fn), encoding="utf-8-sig").read()):
            used_by.setdefault(p, set()).add(fn[15:-5])

    counts = {"kept": 0, "speaker set": 0, "voiced": 0, "unknown speaker": 0}
    for name in names:
        code = name[15:-5]
        for folder in folders:
            path = os.path.join(folder, name)
            if not os.path.exists(path):
                continue
            quest = json.load(open(path, encoding="utf-8-sig"))
            lines = [e for g in quest.get("m_goals") or [] for r in (g.get("m_completeResults") or {}).get("m_results") or []
                     if "ResActorDialog" in r.get("$type", "") for e in r["m_dialog"]["m_dialogEntries"]]
            by_speaker = {}
            for e in lines:
                tags = e.get("m_npcStandInList") or []
                if not tags:
                    e.update({"m_personaName": "", "m_nameOverride": "", "m_picture": "", "m_soundFile": ""})
                    counts["unknown speaker"] += folder == folders[0]
                    continue
                tpl = templates.get(str(tag_template.get(tags[0], "")), {})
                shown = text_of(tpl.get("Display")) or tpl.get("Object", "")
                said = text_of(e.get("m_nameOverride")) or text_of((e.get("m_personaName") or "").removesuffix("_Persona"))
                if norm(said) and norm(said) == norm(shown):
                    counts["kept"] += folder == folders[0]
                    continue
                world = code.split("-")[0].upper()
                real = npcs.get((world, norm(shown)), set())
                persona = (next(iter(real)) if len(real) == 1 else tpl.get("Object") or tags[0].removesuffix(" instance")) + "_Persona"
                e.update({"m_personaName": persona, "m_nameOverride": "", "m_picture": "", "m_soundFile": ""})
                counts["speaker set"] += folder == folders[0]
                by_speaker.setdefault(shown, []).append(e)

            # Voices: the speaker's files near those the area's quests use, in line order, by length.
            for shown, entries in by_speaker.items():
                words = re.findall(r"[a-z0-9]+", shown.lower())
                candidates = [v for v in numbered if words and norm(v) == "".join(words)] or \
                             [v for v in numbered if words and all(w in v.lower() for w in words)]
                for v in candidates:
                    files = dict(numbered[v])
                    used = {n for n, p in files.items() if any(area_of(q) == area_of(code) for q in used_by.get(p, ()))}
                    window = [files[n] for n in voice_window(sorted(files), used) if not used_by.get(files[n])]
                    if not window:
                        continue
                    said_texts = [text_of(e["m_dialog"]) for e in entries]
                    for e, p in zip(entries, M.fit_voice(window, said_texts)):
                        e["m_soundFile"] = p
                        used_by.setdefault(p, set()).add(code)
                        counts["voiced"] += folder == folders[0]
                    break

            with open(path, "w", encoding="utf-8") as f:
                json.dump(quest, f, indent=2, ensure_ascii=False)
    print(counts)


if __name__ == "__main__":
    main()
