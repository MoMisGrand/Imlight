r"""
Rebuild the quests made from Wizard404 so every dialog line sits at the step the game's own quest files would put it,
using the game's English text tables (Root.wad Locale/en-US/WizQst*.lang).

Why: Wizard404 gives a quest's lines without saying which step each belongs to, so convert.py placed every line of the
NPC you talk to at the talk step: Crusher's lines in "Crusher? We Barely Know Her!" all played at the end, none on
entering her cave (2026-11-28). The text tables hold each quest's lines with their keys; the key numbers follow how the
quest was written, so they tell which part of the quest a line belongs to. How exactly is learned from the ~3,600 quests
the game ships in full (CSR.wad QuestData), where every line's place is known, and measured before anything changes.

  python rebuild.py learn     measure the placement methods on the game's own quests (prints the accuracy)
  python rebuild.py rebuild   rebuild the Wizard404 quests with the best method; writes out\QuestTemplates and
                              out\report.txt (never into the server; install by copying, like convert.py)

Fast: Root.wad and CSR.wad are read once each and cached in cache\ (a few seconds after the first run).
"""
import collections
import glob
import json
import os
import re
import struct
import sys
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
GAME = r"C:\ProgramData\KingsIsle Entertainment\Wizard101\Data\GameData"
SERVER = os.path.normpath(os.path.join(HERE, "..", "..", "..", "Server"))
CACHE = os.path.join(HERE, "cache")
OUT = os.path.join(HERE, "out")
KEY = re.compile(r"(WizQst[0-9A-F]+)_(\d+)")


# ---------------------------------------------------------------- reading the game's files (cached)

def wad_entries(path, wanted):
    with open(path, "rb") as f:
        if f.read(5) != b"KIWAD":
            return
        version, count = struct.unpack("<II", f.read(8))
        if version >= 2:
            f.read(1)
        entries = []
        for _ in range(count):
            off, size, zsize, comp, _crc, nlen = struct.unpack("<IIIBII", f.read(21))
            entries.append((f.read(nlen).rstrip(b"\0").decode("latin1"), off, size, zsize, comp))
        for name, off, size, zsize, comp in entries:
            if wanted(name):
                f.seek(off)
                data = f.read(zsize if comp else size)
                yield name, zlib.decompress(data) if comp else data


def lang_tables():
    """{table: {number: text}} for every English quest text table (cached)."""
    path = os.path.join(CACHE, "lang-en.json")
    if os.path.exists(path):
        with open(path, encoding="utf-8") as fh:
            return {t: {int(n): s for n, s in v.items()} for t, v in json.load(fh).items()}
    tables = {}
    for name, data in wad_entries(os.path.join(GAME, "Root.wad"),
                                  lambda n: n.startswith("Locale/en-US/WizQst") and n.endswith(".lang")):
        text = data.decode("utf-16-le", "replace").lstrip("\ufeff")
        lines = text.split("\r\n") if "\r\n" in text else text.split("\n")
        table = os.path.splitext(os.path.basename(name))[0]
        entries, i = {}, 1
        while i + 2 < len(lines) + 1:
            num = lines[i].strip() if i < len(lines) else ""
            if not num.isdigit():
                i += 1
                continue
            # number line, a format line ("ML:38" or empty), then the text
            entries[int(num)] = lines[i + 2] if i + 2 < len(lines) else ""
            i += 3
        tables[table] = entries
    os.makedirs(CACHE, exist_ok=True)
    with open(path, "w", encoding="utf-8") as fh:
        json.dump(tables, fh, ensure_ascii=False)
    return tables


def csr_quests():
    """{quest code: xml text} for the game's own quests (cached as one file)."""
    path = os.path.join(CACHE, "csr.json")
    if os.path.exists(path):
        with open(path, encoding="utf-8") as fh:
            return json.load(fh)
    quests = {}
    for name, data in wad_entries(os.path.join(GAME, "CSR.wad"), lambda n: n.startswith("QuestData/") and n.endswith(".xml")):
        quests[os.path.splitext(os.path.basename(name))[0]] = data.decode("utf-8", "replace")
    os.makedirs(CACHE, exist_ok=True)
    with open(path, "w", encoding="utf-8") as fh:
        json.dump(quests, fh, ensure_ascii=False)
    return quests


# ---------------------------------------------------------------- a quest's parts and their keys

SPEAKER = {}
STEPS = []


def split_by_speakers(lines, steps):
    """Step for each line: lines (sorted by key) are split into runs that follow the steps in order, each run going to a
    step; a line spoken by the NPC a talk step names counts for that step. lines: [speaker persona]; steps: [(kind,
    persona)]. Returns [step index] (dynamic programming, highest total evidence)."""
    n, m = len(lines), len(steps)
    if n == 0 or m == 0:
        return []
    NEG = -10 ** 9
    score = [[NEG] * m for _ in range(n)]
    back = [[0] * m for _ in range(n)]

    def fit(i, g):
        kind, persona = steps[g]
        sp = lines[i]
        if persona and sp == persona:
            return 3.0
        if kind == "PersonaGoalTemplate" and persona and sp and sp != persona:
            return -0.5
        return 0.0

    for g in range(m):
        score[0][g] = fit(0, g) - 0.01 * g
    for i in range(1, n):
        best, arg = NEG, 0
        for g in range(m):
            if score[i - 1][g] > best:
                best, arg = score[i - 1][g], g
            score[i][g] = best + fit(i, g)
            back[i][g] = arg
    g = max(range(m), key=lambda x: score[n - 1][x])
    out = [0] * n
    for i in range(n - 1, -1, -1):
        out[i] = g
        g = back[i][g]
    return out


def csr_parts(xml):
    """(parts, goal_anchors) of a game quest file: parts is [(where, key number)] for every dialog line, where 'where' is
    ('quest', tag) or ('goal', index); goal_anchors is {index: [key numbers of the goal's own texts]}. Only keys of the
    quest's main table count."""
    import xml.etree.ElementTree as ET
    try:
        root = ET.fromstring(xml)
    except ET.ParseError:
        return None, None, None
    # The quest itself sits inside <Objects>.
    if root.tag == "Objects" and root.find("Class") is not None:
        root = root.find("Class")

    counts = collections.Counter(m.group(1) for m in KEY.finditer(xml))
    if not counts:
        return None, None, None
    table = counts.most_common(1)[0][0]

    def keys_in(elem):
        out = []
        for node in elem.iter():
            for m in KEY.finditer(node.text or ""):
                if m.group(1) == table:
                    out.append(int(m.group(2)))
        return out

    # Who says each line (its NPCDialogEntry's persona), by key number.
    for entry in root.iter("Class"):
        if entry.get("Name") == "class NPCDialogEntry":
            persona = (entry.findtext("m_personaName") or "").strip()
            for m in KEY.finditer(entry.findtext("m_dialog") or ""):
                if m.group(1) == table:
                    SPEAKER[int(m.group(2))] = persona

    def dialogs_of(holder):
        """(tag, [key numbers]) for each dialog of the element's own m_dialogList."""
        found = []
        dl = holder.find("m_dialogList")
        if dl is None:
            return found
        for dialog in dl.iter("Class"):
            if dialog.get("Name") != "class ActorDialog":
                continue
            tag = (dialog.findtext("m_dialogTag") or "").strip()
            nums = []
            for entries in dialog.findall("m_dialogEntries"):
                nums += keys_in(entries)
            found.append((tag, nums))
        return found

    parts, anchors = [], collections.defaultdict(list)
    for tag, nums in dialogs_of(root):
        if tag not in ("Hyperlink", "QuestInfo"):
            parts += [(("quest", tag), n) for n in nums]
    goals_holder = root.find("m_goals")
    goals = [g for g in root.findall("m_goals/Class")] if goals_holder is not None else []
    if not goals:
        goals = [c for c in root.iter("Class") if (c.get("Name") or "").endswith("GoalTemplate")]
    STEPS.clear()
    for gi, goal in enumerate(goals):
        kind = (goal.get("Name") or "").replace("class ", "")
        STEPS.append((kind, (goal.findtext("m_personaName") or "").strip()))
        dialog_keys = set()
        for tag, nums in dialogs_of(goal):
            if tag == "Hyperlink":
                continue
            parts += [(("goal", gi), n) for n in nums]
            dialog_keys.update(nums)
        # A step's scene plays from its completion results (ResActorDialog), where the game's quests keep it.
        results = goal.find("m_completeResults")
        if results is not None:
            for res in results.iter("Class"):
                if res.get("Name") == "class ResActorDialog":
                    nums = keys_in(res)
                    parts += [(("goal", gi), n) for n in nums]
                    dialog_keys.update(nums)
        dl = goal.find("m_dialogList")
        for child in goal:
            if child is dl or child is results:
                continue
            anchors[gi] += [n for n in keys_in(child) if n not in dialog_keys]
    return table, parts, dict(anchors)


# Placement methods: given a goal-level line's key number and each goal's anchor key numbers, the goal it belongs to.
def by_anchor_below(num, anchors):
    best, best_num = None, -1
    for g, nums in anchors.items():
        for a in nums:
            if best_num < a <= num:
                best, best_num = g, a
    return best


def by_anchor_nearest(num, anchors):
    best, dist = None, None
    for g, nums in anchors.items():
        for a in nums:
            d = abs(a - num)
            if dist is None or d < dist:
                best, dist = g, d
    return best


def by_anchor_above(num, anchors):
    best, best_num = None, 10 ** 9
    for g, nums in anchors.items():
        for a in nums:
            if num <= a < best_num:
                best, best_num = g, a
    return best


METHODS = {"anchor below": by_anchor_below, "anchor nearest": by_anchor_nearest, "anchor above": by_anchor_above}


def learn():
    quests = csr_quests()
    right, total = collections.Counter(), 0
    for code, xml in quests.items():
        SPEAKER.clear()
        table, parts, anchors = csr_parts(xml)
        if not parts:
            continue
        # The speaker method: the quest's step lines in key order, split into runs over the steps.
        step_lines = sorted((num, where[1]) for where, num in parts if where[0] == "goal")
        if step_lines and STEPS:
            guess = split_by_speakers([SPEAKER.get(num, "") for num, _ in step_lines], list(STEPS))
            right["speakers in key order"] += sum(1 for (num, g), p in zip(step_lines, guess) if g == p)
        if not anchors:
            total += len(step_lines)
            continue
        for (where, num) in parts:
            if where[0] != "goal":
                continue
            total += 1
            for name, method in METHODS.items():
                if method(num, anchors) == where[1]:
                    right[name] += 1
    print(f"{total} step lines in {len(quests)} game quests")
    for name in list(METHODS) + ["speakers in key order"]:
        print(f"  {name:22} {right[name] / max(total, 1):6.1%}")
    return max(METHODS, key=lambda n: right[n]), right, total


# ---------------------------------------------------------------- rebuilding a Wizard404 quest

def norm(s):
    s = re.sub(r"#-?\d+:[^#]*#-?\d+:\{[^}]*\}|#-?\d+:\$?\w+\$?#?", " ", s or "")
    return re.sub(r"[^a-z0-9]", "", s.lower())


def rebuild(method_name):
    tables = lang_tables()
    method = METHODS[method_name]
    index = collections.defaultdict(list)
    for table, entries in tables.items():
        for num, text in entries.items():
            k = norm(text)
            if len(k) >= 6:
                index[k].append((table, num))

    os.makedirs(os.path.join(OUT, "QuestTemplates"), exist_ok=True)
    report, changed, seen = [], 0, 0
    for path in sorted(glob.glob(os.path.join(SERVER, "spiraldb-extra", "QuestTemplates", "*.json"))):
        with open(path, encoding="utf-8-sig") as fh:
            q = json.load(fh)
        text = json.dumps(q)
        if KEY.search(text):
            continue  # a quest from the game's own files: already right
        seen += 1
        # Every dialog line with where it is now.
        lines = []
        for d in ((q.get("m_dialogList") or {}).get("m_dialogs") or []):
            for e in d.get("m_dialogEntries") or []:
                lines.append((("quest", d.get("m_dialogTag")), e))
        for gi, g in enumerate(q.get("m_goals") or []):
            for d in ((g.get("m_dialogList") or {}).get("m_dialogs") or []):
                for e in d.get("m_dialogEntries") or []:
                    lines.append((("goal", gi), e))
        if not lines:
            continue
        # The quest's table: the one most of its lines are in.
        votes = collections.Counter(t for _, e in lines for t, _ in index.get(norm(e.get("m_dialog")), []))
        if not votes:
            report.append(f"{q.get('m_questName')}: no line found in the game's text")
            continue
        table = votes.most_common(1)[0][0]
        entries = tables[table]
        key_of = {}
        for where, e in lines:
            hits = [n for t, n in index.get(norm(e.get("m_dialog")), []) if t == table]
            if hits:
                key_of[id(e)] = min(hits)
        # Each goal's own texts in the table: its title, counter and place words.
        anchors = collections.defaultdict(list)
        for gi, g in enumerate(q.get("m_goals") or []):
            for field in ("m_goalTitle", "m_locationName", "m_goalUnderway", "m_completeText"):
                v = g.get(field)
                for t, n in index.get(norm(v if isinstance(v, str) else ""), []):
                    if t == table:
                        anchors[gi].append(n)
            tc = (g.get("m_tallyCounter") or {}).get("m_descriptor")
            for t, n in index.get(norm(tc if isinstance(tc, str) else ""), []):
                if t == table:
                    anchors[gi].append(n)
        moves = []
        if anchors:
            for where, e in lines:
                num = key_of.get(id(e))
                if num is None or where[0] != "goal":
                    continue
                target = method(num, anchors)
                if target is not None and target != where[1]:
                    moves.append((e, where[1], target))
        matched = len(key_of)
        note = f"{q.get('m_questName')} ({table}): {matched}/{len(lines)} lines matched to keys"
        if moves:
            # Move each line to its step, keeping the key order within a step.
            for e, src, dst in moves:
                gs = q["m_goals"]
                for d in (gs[src].get("m_dialogList") or {}).get("m_dialogs") or []:
                    if e in (d.get("m_dialogEntries") or []):
                        d["m_dialogEntries"].remove(e)
                dl = gs[dst].get("m_dialogList") or {"$type": "Imcodec.ObjectProperty.TypeCache.ActorDialogList, Imcodec.ObjectProperty", "m_dialogs": []}
                comp = next((d for d in dl["m_dialogs"] if d.get("m_dialogTag") == "Completion"), None)
                if comp is None:
                    comp = {"m_dialogTag": "Completion", "m_dialogEntries": []}
                    dl["m_dialogs"].append(comp)
                comp["m_dialogEntries"].append(e)
                comp["m_dialogEntries"].sort(key=lambda x: key_of.get(id(x), 10 ** 9))
                gs[dst]["m_dialogList"] = dl
            for g in q["m_goals"]:
                for d in (g.get("m_dialogList") or {}).get("m_dialogs") or []:
                    d["m_dialogEntries"] = d.get("m_dialogEntries") or []
                if g.get("m_dialogList"):
                    g["m_dialogList"]["m_dialogs"] = [d for d in g["m_dialogList"]["m_dialogs"] if d["m_dialogEntries"]]
            note += "; moved " + "; ".join(f"'{(e.get('m_dialog') or '')[:40]}' step {s + 1} -> {d + 1}" for e, s, d in moves)
            changed += 1
            with open(os.path.join(OUT, "QuestTemplates", os.path.basename(path)), "w", encoding="utf-8") as fh:
                json.dump(q, fh, ensure_ascii=False, indent=2)
        elif not anchors:
            note += "; no step text found in the table, lines left where they are"
        report.append(note)

    with open(os.path.join(OUT, "report.txt"), "w", encoding="utf-8") as fh:
        fh.write(f"method: {method_name}\n{seen} Wizard404 quests looked at, {changed} rebuilt.\n\n" + "\n".join(report) + "\n")
    print(f"{seen} Wizard404 quests looked at, {changed} rebuilt. Details: {os.path.join(OUT, 'report.txt')}")


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "learn"
    if mode == "learn":
        learn()
    elif mode == "rebuild":
        best, right, total = learn()
        print(f"using: {best}")
        rebuild(best)
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main()
