r"""
Fill in what our quests are missing from Wizard101 Central quest pages you saved yourself (central\*.html, saved from
your browser with Ctrl+S). Like convert.py, it never writes into the server: it writes finished copies to out\central\
and a report, and only fills what our quest does not have already.

Filled in (when ours has none):
  * the previous quest ("Prequest"), as the quest's requirement, and "Leads to" for the next quest;
  * dialog: the offer (Prep), underway and closing lines, and a step's lines when the page groups them under that step;
  * gold and experience, as a reward table, when the quest has no reward table at all.
Compared and listed in the report (not changed): steps, giver, hand-in NPC.

Usage (from this folder):
  python central.py [--server <ImlightManager\Server folder>]
Output: out\central\QuestTemplates\*.json, out\central\DropTables\*.json, out\central\report.txt
Install by copying out\central\QuestTemplates and DropTables into Server\spiraldb-extra (like convert.py's output).
"""
import argparse
import glob
import html
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import convert  # noqa: E402  (beside this file)
CENTRAL = os.path.join(HERE, "central")
OUT = os.path.join(HERE, "out", "central")
T = convert.T


def norm(s):
    return re.sub(r"[^a-z0-9]", "", (s or "").lower())


# ---------------------------------------------------------------- reading a saved page

def page_text(raw):
    """The article's text, one line per block, with '## ' before headings and ' | ' between table cells."""
    m = re.search(r'<div[^>]+(id="mw-content-text"|class="mw-parser-output")', raw)
    body = raw[m.start():] if m else raw
    end = re.search(r'(?i)Retrieved from "https?://', body)
    body = body[:end.start()] if end else body
    body = re.sub(r"(?is)<(script|style).*?</\1>", "", body)
    body = re.sub(r"(?i)<br\s*/?>|</(p|div|li|tr|h\d|dd|dt)>", "\n", body)
    body = re.sub(r"(?i)<(h\d)[^>]*>", "\n## ", body)
    body = re.sub(r"(?i)<(b|strong)>", "**", body)
    body = re.sub(r"(?i)</(b|strong)>", "**", body)
    body = re.sub(r"(?i)</t[dh]>", " | ", body)
    text = html.unescape(re.sub(r"<[^>]+>", "", body))
    lines = [re.sub(r"\s+", " ", x).strip(" |") for x in text.split("\n")]
    return [x for x in lines if x]


def title_of(raw, path):
    m = re.search(r"<title>(.*?)</title>", raw, re.S)
    t = html.unescape(m.group(1)) if m else os.path.basename(path)
    t = re.sub(r"\s*Quest Guide.*$|\s*-\s*Wizard101 Wiki.*$|\s*\|.*$", "", t)
    return t.replace("Quest:", "").strip()


LABELS = {"prequest": "prequest", "given by": "giver", "giver location": "giver_location", "goals": "goals",
          "hand in": "hand_in", "reward": "reward", "rewards": "reward", "leads to": "leads_to"}


def parse_page(path):
    raw = open(path, encoding="utf-8", errors="replace").read()
    lines = page_text(raw)
    page = {"file": os.path.basename(path), "title": title_of(raw, path), "prequest": [], "giver": "",
            "giver_location": "", "goals": [], "hand_in": "", "leads_to": [], "gold": 0, "xp": 0, "dialog": []}

    # The info box: "Label:" followed by its values until the next label or heading.
    current = None
    reward_numbers = []
    in_dialog = False
    section = None
    for line in lines:
        # The page footer ends the article.
        if line.startswith("Retrieved from") or line.startswith("Categories:"):
            break
        if line.startswith("## "):
            head = line[3:].strip()
            in_dialog = "dialogue" in head.lower() or "dialog" in head.lower()
            section = None if "dialog" in head.lower() else head
            if in_dialog:
                current = None
            continue
        if in_dialog:
            if line.startswith("This page is for recording") or line.startswith("This includes NPC") \
                    or line.startswith("Documentation on how") or line.startswith("Hints, guides") \
                    or line.startswith("Search for content"):
                continue
            # A bold line on its own names the part of the quest the lines below belong to.
            bold = re.fullmatch(r"\*\*(.+?)\*\*:?", line)
            if bold:
                section = bold.group(1).strip()
                continue
            line = line.replace("**", "")
            spoke = re.match(r"^([^:|]{2,40}?)\s*[:|]\s*(.+)$", line)
            if spoke:
                page["dialog"].append({"section": section or "", "speaker": spoke.group(1).strip(), "text": spoke.group(2).strip()})
            continue

        line = line.replace("**", "").strip()
        if not line:
            continue
        label = re.match(r"^([A-Za-z ]+):\s*(.*)$", line)
        if label and label.group(1).strip().lower() in LABELS:
            current = LABELS[label.group(1).strip().lower()]
            rest = label.group(2).strip()
            if rest:
                line = rest
            else:
                continue
        if current is None:
            continue
        if line.startswith("This is a") or line.startswith("[") or line == "Leads to":
            continue
        if current == "reward":
            num = re.fullmatch(r"[\d,]+", line)
            if num:
                reward_numbers.append(int(line.replace(",", "")))
            continue
        if current in ("prequest", "goals", "leads_to"):
            # A step broken over two lines ("Defeat Albino Lashers" / "and Collect the Amulet of Remotashi") is one step.
            if current == "goals" and page[current] and re.match(r"(?i)^(and|or|then|to|in|at|from)\b", line):
                page[current][-1] += " " + line
            elif line.lower() != "none":
                page[current].append(line)
        elif not page[current]:
            page[current] = line

    # The info box shows gold first, then experience (the larger number) for quest rewards.
    if reward_numbers:
        page["gold"] = reward_numbers[0] if len(reward_numbers) > 1 else 0
        page["xp"] = max(reward_numbers)
    return page


# ---------------------------------------------------------------- filling a quest

def dialog_tag(section, goal_titles):
    """(where, tag or goal index) for a dialog part's heading, or None when it cannot be placed for sure."""
    s = section.lower()
    if not s:
        return None
    if any(w in s for w in ("accept", "offer", "prep", "start", "begin")):
        return "quest", "Prep"
    if any(w in s for w in ("underway", "incomplete", "in progress", "reminder")):
        return "quest", "Underway"
    for i, t in enumerate(goal_titles):
        if t and (norm(t) == norm(section) or norm(t) in norm(section)):
            return "goal", i
    if any(w in s for w in ("complete", "hand in", "turn in", "reward", "finish")):
        return "quest", "Complete"
    return None


def entry(line):
    d = {"persona": line["speaker"], "dialog": line["text"]}
    return convert.dialog_entry(d)


def tags_of(dialog_list):
    return {d.get("m_dialogTag"): d for d in ((dialog_list or {}).get("m_dialogs") or [])}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--server", default=convert.DEFAULT_SERVER)
    a = ap.parse_args()

    pages = [parse_page(p) for p in sorted(glob.glob(os.path.join(CENTRAL, "*.htm*")))]
    if not pages:
        sys.exit(f"No saved pages in {CENTRAL}. Save quest pages there with Ctrl+S (Webpage, HTML only).")

    quests, files = {}, {}
    for f in glob.glob(os.path.join(a.server, "spiraldb-*", "QuestTemplates", "*.json")):
        try:
            with open(f, encoding="utf-8-sig") as fh:
                q = json.load(fh)
        except (OSError, json.JSONDecodeError):
            continue
        if q.get("m_questName"):
            quests[q["m_questName"]] = q
            files[q["m_questName"]] = f
    by_title = {}
    for code, q in quests.items():
        by_title.setdefault(norm(q.get("m_questTitle")), []).append(code)

    convert.NPCS = convert.Npcs(a.server, set())
    os.makedirs(os.path.join(OUT, "QuestTemplates"), exist_ok=True)
    os.makedirs(os.path.join(OUT, "DropTables"), exist_ok=True)

    import difflib

    def code_for(title):
        hits = by_title.get(norm(title)) or []
        if len(hits) == 1:
            return hits[0]
        if hits:
            return None
        # Spelled a little differently ("'Til" here, "'Till" in ours): the one title that is nearly the same.
        close = difflib.get_close_matches(norm(title), list(by_title), n=2, cutoff=0.9)
        if len(close) == 1 and len(by_title[close[0]]) == 1:
            return by_title[close[0]][0]
        return None

    report, changed = [], {}
    for page in pages:
        code = code_for(page["title"])
        notes = []
        if code is None:
            report.append(f"{page['file']}: no single quest of ours is called '{page['title']}'")
            continue
        q = changed.get(code) or json.loads(json.dumps(quests[code]))
        convert.QUEST_CODE = code
        filled = []

        # The previous quest.
        if not ((q.get("m_requirements") or {}).get("m_requirements")):
            previous = [c for c in (code_for(t) for t in page["prequest"]) if c]
            if previous:
                op = "ROP_OR" if len(previous) > 1 else "ROP_AND"
                q["m_requirements"] = {"m_requirements": [{"$type": T.format("ReqHasEntry"), "m_entryName": "Complete",
                                                           "m_displayName": None, "m_isQuestRegistry": True, "m_questName": c,
                                                           "m_applyNOT": False, "m_operator": op} for c in previous],
                                       "m_applyNOT": False, "m_operator": "ROP_AND"}
                filled.append(f"previous quest {', '.join(previous)}")
            elif page["prequest"]:
                notes.append(f"previous quest '{', '.join(page['prequest'])}' is not one of ours")

        # The next quest: it needs this one, when it has no requirement of its own.
        for t in page["leads_to"]:
            nxt = code_for(t)
            if nxt and not ((quests[nxt].get("m_requirements") or {}).get("m_requirements")):
                n = changed.get(nxt) or json.loads(json.dumps(quests[nxt]))
                if not ((n.get("m_requirements") or {}).get("m_requirements")):
                    n["m_requirements"] = {"m_requirements": [{"$type": T.format("ReqHasEntry"), "m_entryName": "Complete",
                                                               "m_displayName": None, "m_isQuestRegistry": True,
                                                               "m_questName": code, "m_applyNOT": False, "m_operator": "ROP_AND"}],
                                           "m_applyNOT": False, "m_operator": "ROP_AND"}
                    changed[nxt] = n
                    report.append(f"{nxt}: previous quest {code} (from '{page['title']}' leads to)")

        # Dialog.
        goal_titles = [g.get("m_goalTitle") or "" for g in q.get("m_goals") or []]
        quest_tags = tags_of(q.get("m_dialogList"))
        unplaced = 0
        added = {}
        for line in page["dialog"]:
            where = dialog_tag(line["section"], goal_titles)
            if where is None:
                unplaced += 1
                continue
            added.setdefault(where, []).append(line)
        for (kind, key), lines in added.items():
            if kind == "quest":
                if (quest_tags.get(key) or {}).get("m_dialogEntries"):
                    continue
                q.setdefault("m_dialogList", None)
                if not q["m_dialogList"]:
                    q["m_dialogList"] = {"$type": T.format("ActorDialogList"), "m_dialogs": []}
                q["m_dialogList"]["m_dialogs"] = [d for d in q["m_dialogList"].get("m_dialogs") or [] if d.get("m_dialogTag") != key]
                q["m_dialogList"]["m_dialogs"].append({"m_dialogTag": key, "m_dialogEntries": [entry(x) for x in lines]})
                filled.append(f"{len(lines)} {key} dialog lines")
            else:
                goal = q["m_goals"][key]
                have = tags_of(goal.get("m_dialogList"))
                if (have.get("Completion") or {}).get("m_dialogEntries"):
                    continue
                goal["m_dialogList"] = {"$type": T.format("ActorDialogList"),
                                        "m_dialogs": [d for d in (goal.get("m_dialogList") or {}).get("m_dialogs") or []
                                                      if d.get("m_dialogTag") != "Completion"]
                                        + [{"m_dialogTag": "Completion", "m_dialogEntries": [entry(x) for x in lines]}]}
                filled.append(f"{len(lines)} dialog lines for step {key + 1}")
        if unplaced:
            notes.append(f"{unplaced} dialog lines not placed (the page does not say which part of the quest they belong to)")
        if not page["dialog"]:
            notes.append("the page has no dialog")

        # Rewards: only when the quest has no reward table at all.
        table = os.path.join(a.server, "spiraldb-extra", "DropTables", f"droptables_{code.lower()}.json")
        if not os.path.exists(table) and (page["gold"] or page["xp"]):
            parsed = {"end_results": [{"result_type": "ResAddGold", "gold": page["gold"]},
                                      {"result_type": "ResAddMagicXP", "experience": page["xp"]}]}
            world = (files[code].split(os.sep + "QuestTemplates")[0], code.split("-")[0])[1]
            with open(os.path.join(OUT, "DropTables", f"droptables_{code.lower()}.json"), "w", encoding="utf-8") as fh:
                json.dump(convert.drop_table(code, q.get("m_questTitle"), world, parsed), fh, ensure_ascii=False, indent=2)
            ends = (q.get("m_endResults") or {}).get("m_results") or []
            if not any((r or {}).get("m_tableName") == code for r in ends):
                q["m_endResults"] = {"m_results": ends + [{"$type": T.format("ResDropTable"), "m_tableName": code}]}
            filled.append(f"reward {page['gold']} gold, {page['xp']} experience")

        # Compared only.
        ours = len(q.get("m_goals") or [])
        if page["goals"] and len(page["goals"]) != ours:
            notes.append(f"steps: the page lists {len(page['goals'])} ({'; '.join(page['goals'])}), ours has {ours}")
        if page["giver"] and not (quest_tags.get("Prep") or {}).get("m_dialogEntries") and "ImlightAutoStart" not in (q.get("m_clientTags") or []):
            notes.append(f"giver on the page: {page['giver']} ({page['giver_location']}); ours has no offer dialog")

        if filled:
            changed[code] = q
        report.append(f"{code} ({page['title']}): " + ("filled: " + "; ".join(filled) if filled else "nothing to fill"))
        report += [f"    {n}" for n in notes]

    for code, q in changed.items():
        with open(os.path.join(OUT, "QuestTemplates", f"questtemplates_{code}.json"), "w", encoding="utf-8") as fh:
            json.dump(q, fh, ensure_ascii=False, indent=2)
    with open(os.path.join(OUT, "report.txt"), "w", encoding="utf-8") as fh:
        fh.write(f"{len(pages)} saved pages, {len(changed)} quests filled in.\n\n" + "\n".join(report) + "\n")
    print(f"{len(pages)} saved pages, {len(changed)} quests filled in. Details: {os.path.join(OUT, 'report.txt')}")


if __name__ == "__main__":
    main()
