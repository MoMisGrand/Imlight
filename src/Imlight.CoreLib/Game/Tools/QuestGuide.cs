/*
 * Imlight
 * Copyright (C) 2026 Niduus
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <http://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Madlibs;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Tools;

/// <summary>
/// The files behind the Quests tab of ImlightManager. quest-guide.txt in the ID lookup folder lists every quest in the
/// order it can be played, with the quests it needs and the zone of the NPC who gives it; quest-progress/&lt;wizard
/// id&gt;.txt says which quests each wizard has done and has now. Nothing is added to the game: both only read what the
/// server already has.
/// </summary>
internal static class QuestGuide {

    internal const string LIST_NAME = "quest-guide.txt";
    private const string PROGRESS_FOLDER = "quest-progress";
    private const string COMPLETE_SUFFIX = "_Complete";
    private const string AUTO_START_TAG = "ImlightAutoStart";

    // ---------------------------------------------------------------------
    // The quest list
    // ---------------------------------------------------------------------

    /// <summary>
    /// Writes the quest list. One quest per line, tab separated: code, title, level, "main" or "side", the codes of the
    /// quests it needs (comma separated), the giver's name, the giver's zone, and where that zone came from: "npc" (a
    /// step of some quest talks to the giver there), "step" (the giver's zone is not known, so its first step's zone) or
    /// "auto" (it starts by itself when the quest before it is done). Then, for the Quests tab's filters: how many steps
    /// it has, the kinds of its steps (defeat, collect, talk, go to...), the steps' words, the drop tables that reward
    /// it, its marks (repeatable, hidden, outdated, pet, crafting check) and its activity (Crafting, Fishing, Gardening,
    /// Pet, Spell or none).
    /// </summary>
    internal static void WriteList(string folder) {
        s_folder = folder;
        try {
            // Loads the zone list the teleport command uses, if nothing has yet.
            _ = AccessPassManager.Zones;
            // A quest turned off or skipped in the Manager's Quest Editor is left out: nobody gets it.
            var quests = QuestTemplateCollection.GetAllQuests()
                .Where(q => q is not null && !string.IsNullOrEmpty(q.m_questName) && !Quests.QuestOptions.IsOff(q.m_questName))
                .GroupBy(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            var byName = quests.ToDictionary(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase);
            var needs = quests.ToDictionary(q => (string) q.m_questName,
                q => NeededQuests(q.m_requirements).Where(byName.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);
            var personaZones = PersonaZones(quests);

            var text = new StringBuilder();
            foreach (var quest in PlayOrder(quests, needs)) {
                string name = quest.m_questName;
                var (giver, zone, from) = GiverOf(quest, personaZones);
                text.Append(Clean(name)).Append('\t')
                    .Append(Clean(TitleOf(quest))).Append('\t')
                    .Append(quest.m_questLevel.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(IsMain(name) ? "main" : "side").Append('\t')
                    .Append(string.Join(',', needs[name].Select(Clean))).Append('\t')
                    .Append(Clean(giver)).Append('\t')
                    .Append(Clean(zone)).Append('\t')
                    .Append(from).Append('\t')
                    .Append(Details(quest)).Append('\n');
            }

            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, LIST_NAME);
            var temp = path + ".tmp";
            File.WriteAllText(temp, text.ToString());
            File.Move(temp, path, overwrite: true);
            Logger.Information("Quest guide: {0} quests listed for the Manager's Quests tab.", Logger.Args(quests.Count));
            WriteXp(folder, quests);

            if (!s_detailsWritten) {
                s_detailsWritten = true;
                WriteDetails(folder, personaZones);
                WriteDialog(folder);
            }
        }
        catch (Exception ex) {
            Logger.Warning("Could not write the quest list for the Manager. {Exception}", Logger.Args(ex));
        }
    }

    // Its steps, rewards, marks and activity, tab separated (the columns after "from").
    private static string Details(QuestTemplate quest) {
        try {
            var goals = (quest.m_goals ?? []).Where(g => g is not null).ToList();
            var kinds = goals.Select(g => GoalKind(g.m_goalType)).Where(k => k.Length > 0).Distinct();
            var words = goals.Select(g => (string) g.m_goalTitle).Where(k => !string.IsNullOrEmpty(k))
                .Select(k => Locale.GetEnglishName(k) is { Length: > 0 } text ? text : "").Where(t => t.Length > 0);
            var rewards = (quest.m_endResults?.m_results ?? []).OfType<ResDropTable>().Select(r => (string) r.m_tableName)
                .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct();
            var marks = new List<string>();
            if (quest.m_questRepeat > 0) {
                marks.Add("repeatable");
            }

            if (quest.m_isHidden) {
                marks.Add("hidden");
            }

            if (quest.m_outdated) {
                marks.Add("outdated");
            }

            if (quest.m_playAsYourPetNPC || goals.Any(g => g.m_petOnlyQuest)) {
                marks.Add("pet");
            }

            if (quest.m_checkInventoryForCrafting) {
                marks.Add("crafting");
            }

            var activity = quest.m_activityType.ToString().Replace("ACTIVITY_", "", StringComparison.Ordinal);

            return string.Join('\t', goals.Count.ToString(CultureInfo.InvariantCulture), string.Join(',', kinds),
                Clean(string.Join(" | ", words)), string.Join(',', rewards.Select(Clean)), string.Join(',', marks),
                activity == "NotActivity" ? "" : activity);
        }
        catch (Exception) {
            return "";
        }
    }

    private static string GoalKind(GOAL_TYPE type) => type switch {
        GOAL_TYPE.GOAL_TYPE_BOUNTY => "Defeat",
        GOAL_TYPE.GOAL_TYPE_BOUNTYCOLLECT or GOAL_TYPE.GOAL_TYPE_COLLECTAFTERBOUNTY => "Defeat and collect",
        GOAL_TYPE.GOAL_TYPE_SCAVENGE or GOAL_TYPE.GOAL_TYPE_SCAVENGEFAKE => "Collect",
        GOAL_TYPE.GOAL_TYPE_PERSONA => "Talk to",
        GOAL_TYPE.GOAL_TYPE_WAYPOINT or GOAL_TYPE.GOAL_TYPE_ENCOUNTER_WAYPOINT_FOREACH => "Go to",
        GOAL_TYPE.GOAL_TYPE_ACHIEVERANK => "Reach a rank",
        GOAL_TYPE.GOAL_TYPE_USAGE => "Use",
        GOAL_TYPE.GOAL_TYPE_COMPLETEQUEST => "Finish a quest",
        GOAL_TYPE.GOAL_TYPE_SOCIARANK or GOAL_TYPE.GOAL_TYPE_SOCIACURRENCY or GOAL_TYPE.GOAL_TYPE_SOCIAMINIGAME
            or GOAL_TYPE.GOAL_TYPE_SOCIAGIVEITEM or GOAL_TYPE.GOAL_TYPE_SOCIAGETITEM => "Other",
        _ => "",
    };

    private static string s_folder;
    private static bool s_detailsWritten;

    // ---------------------------------------------------------------------
    // XP, for the Fast Forward tab
    // ---------------------------------------------------------------------

    internal const string XP_NAME = "quest-xp.txt";

    /// <summary>
    /// Writes quest-xp.txt for the Manager's Fast Forward tab: first "level", the XP each level needs (level 1 first),
    /// then each quest's code and the XP all its reward tables give (its steps' and its own, as the quests are now), so
    /// the tab can say which level a plan ends on, as the server will.
    /// </summary>
    private static void WriteXp(string folder, List<QuestTemplate> quests) {
        try {
            var text = new StringBuilder();
            var max = Math.Max(1, Shared.Character.MagicLevelsConfig.MaxLevel);
            text.Append("level");
            for (var level = 1; level <= max; level++) {
                text.Append('\t').Append(Shared.Character.MagicLevelsConfig.GetExperiencePointsAtLevel(level).ToString(CultureInfo.InvariantCulture));
            }

            text.Append('\n');
            foreach (var quest in quests) {
                var xp = XpOf(quest);
                if (xp > 0) {
                    text.Append(Clean(quest.m_questName)).Append('\t').Append(xp.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
            }

            var path = Path.Combine(folder, XP_NAME);
            File.WriteAllText(path + ".tmp", text.ToString());
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) {
            Logger.Warning("Could not write the quests' XP for the Manager. {Exception}", Logger.Args(ex));
        }
    }

    // The XP of every reward table a quest runs: when it starts, as its steps start and end, and when it is done.
    private static int XpOf(QuestTemplate quest) {
        var lists = new List<ResultList> { quest.m_startResults, quest.m_endResults };
        foreach (var goal in quest.m_goals ?? []) {
            if (goal is not null) {
                lists.Add(goal.m_activateResults);
                lists.Add(goal.m_completeResults);
            }
        }

        var xp = 0;
        foreach (var name in lists.SelectMany(l => l?.m_results ?? []).OfType<ResDropTable>().Select(r => (string) r.m_tableName)) {
            if (!string.IsNullOrEmpty(name) && DropTables.DropTableFiles.Get(name) is { } table) {
                xp += Math.Max(0, table.ExperienceAmount);
            }
        }

        return xp;
    }

    /// <summary>Writes the quest list again (after the Manager's Quest Editor changed quests), when it was written before.</summary>
    internal static void WriteListAgain() {
        if (s_folder is { } folder) {
            WriteList(folder);
        }
    }

    // ---------------------------------------------------------------------
    // Every quest's details, for the Quest Editor
    // ---------------------------------------------------------------------

    internal const string DETAILS_NAME = "quest-details.json";

    private sealed record GoalDetails(string Name, string Kind, string Text, int Count, ulong Npc, string NpcName, string Place);

    private sealed record RewardDetails(int Xp, int GoldMin, int GoldMax, int TrainingPoints, List<string> Items);

    private sealed record QuestDetails(string Code, string Title, int Level, bool Main, ulong Giver, string GiverName,
        bool StartsByItself, List<string> Needs, List<GoalDetails> Goals, RewardDetails Rewards);

    private sealed record NpcDetails(ulong Id, string Name, string Code, string Zone);

    private sealed record DetailsFile(List<QuestDetails> Quests, List<NpcDetails> Npcs);

    /// <summary>
    /// Writes quest-details.json beside the quest list: each game quest as its files have it (before any Quest Editor
    /// change), with its steps, rewards, giver and the quests it needs, and every NPC that gives a quest or that a step
    /// talks to. The Manager's Quest Editor shows these next to the changes.
    /// </summary>
    private static void WriteDetails(string folder, Dictionary<string, string> personaZones) {
        try {
            var npcs = new Dictionary<ulong, NpcDetails>();
            NpcDetails Npc(ulong id) {
                if (id == 0) {
                    return null;
                }

                if (npcs.TryGetValue(id, out var known)) {
                    return known;
                }

                if (CoreObjectFactory.GetCoreTemplate(id) is not GameObjectTemplate npc) {
                    return npcs[id] = null;
                }

                string objectName = npc.m_objectName;
                return npcs[id] = new NpcDetails(id, NameOf(npc), objectName ?? "",
                    personaZones.GetValueOrDefault(PersonaKey(objectName)) ?? "");
            }

            var quests = new List<QuestDetails>();
            foreach (var quest in WizardData.SpiralDB.OriginalQuestTemplates
                         .Where(q => q is not null && !string.IsNullOrEmpty(q.m_questName))
                         .GroupBy(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase)
                         .Select(g => g.First())) {
                var giver = Npc(QuestMadlibs.PrepSpeakerOf(quest));
                var goals = (quest.m_goals ?? []).Where(g => g is not null).Select(goal => {
                    var npc = goal is PersonaGoalTemplate persona ? Npc(QuestMadlibs.SpeakerTemplateOf(persona.m_personaName, 0)) : null;
                    var (kind, text) = DescribeGoal(goal, npc);
                    return new GoalDetails(goal.m_goalName, kind, text, GoalCount(goal), npc?.Id ?? 0, npc?.Name ?? "",
                        English(goal.m_locationName));
                }).ToList();

                quests.Add(new QuestDetails(quest.m_questName, TitleOf(quest), quest.m_questLevel, quest.m_mainline || IsMain(quest.m_questName),
                    giver?.Id ?? 0, giver?.Name ?? "", StartsByItself(quest),
                    [.. NeededQuests(quest.m_requirements).Distinct(StringComparer.OrdinalIgnoreCase)], goals, RewardsOf(quest)));
            }

            var file = new DetailsFile(quests, [.. npcs.Values.Where(n => n is not null).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)]);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, DETAILS_NAME);
            File.WriteAllText(path + ".tmp", System.Text.Json.JsonSerializer.Serialize(file));
            File.Move(path + ".tmp", path, overwrite: true);
            Logger.Information("Quest guide: {0} quests and {1} NPCs written for the Manager's Quest Editor.",
                Logger.Args(quests.Count, file.Npcs.Count));
        }
        catch (Exception ex) {
            Logger.Warning("Could not write the quest details for the Manager. {Exception}", Logger.Args(ex));
        }
    }

    // ---------------------------------------------------------------------
    // Every quest's lines and spells, for the Spell Quests tab
    // ---------------------------------------------------------------------

    internal const string DIALOG_NAME = "quest-dialog.json";

    // Step 0 is the quest itself (its offer and what the giver says while you have it); 1 is its first step.
    private sealed record LineDetails(int Step, string When, string Speaker, string Text);

    private sealed record SpellDetails(uint Id, string Name, string School);

    private sealed record QuestLines(string Code, List<SpellDetails> Spells, List<LineDetails> Lines);

    private sealed record DialogFile(List<QuestLines> Quests);

    /// <summary>
    /// Writes quest-dialog.json beside the quest details: for every quest, the spells it teaches and every line its NPCs
    /// say, step by step, in English.
    /// </summary>
    private static void WriteDialog(string folder) {
        try {
            var speakers = new Dictionary<(string, ulong), string>();
            string Speaker(NPCDialogEntry entry) {
                string persona = entry.m_personaName;
                var key = (persona ?? "", (ulong) entry.m_actorTemplateID);
                if (speakers.TryGetValue(key, out var known)) {
                    return known;
                }

                var name = "";
                var id = QuestMadlibs.SpeakerTemplateOf(persona, entry.m_actorTemplateID);
                if (id != 0 && CoreObjectFactory.GetCoreTemplate(id) is GameObjectTemplate npc) {
                    name = NameOf(npc);
                }

                return speakers[key] = name;
            }

            var quests = new List<QuestLines>();
            foreach (var quest in WizardData.SpiralDB.QuestTemplates
                         .Where(q => q is not null && !string.IsNullOrEmpty(q.m_questName))
                         .GroupBy(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase)
                         .Select(g => g.First())) {
                var lines = new List<LineDetails>();
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                void Add(int step, ActorDialogListBase list) {
                    foreach (var dialog in (list as ActorDialogList)?.m_dialogs ?? []) {
                        // A step's "Completion" lines can be its "Hyperlink" lines (WizardData/QuestTalkDialog): once is enough.
                        if (dialog?.m_dialogEntries is not { Count: > 0 } entries || !seen.Add(entries)) {
                            continue;
                        }

                        foreach (var entry in entries) {
                            var text = English(entry?.m_dialog);
                            if (text.Length == 0) {
                                continue;
                            }

                            var npcEntry = entry as NPCDialogEntry;
                            var speaker = npcEntry is null ? "" : Speaker(npcEntry);
                            if (speaker.Length == 0 && npcEntry is not null && !string.IsNullOrEmpty(npcEntry.m_nameOverride)) {
                                speaker = English(npcEntry.m_nameOverride);
                            }

                            lines.Add(new LineDetails(step, (string) dialog.m_dialogTag ?? "", speaker, text));
                        }
                    }
                }

                Add(0, quest.m_dialogList);
                var goals = quest.m_goals ?? [];
                for (var i = 0; i < goals.Count; i++) {
                    if (goals[i] is { } goal) {
                        Add(i + 1, goal.m_dialogList);
                    }
                }

                var spells = SpellsOf(quest);
                if (lines.Count > 0 || spells.Count > 0) {
                    quests.Add(new QuestLines(quest.m_questName, spells, lines));
                }
            }

            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, DIALOG_NAME);
            File.WriteAllText(path + ".tmp", System.Text.Json.JsonSerializer.Serialize(new DialogFile(quests)));
            File.Move(path + ".tmp", path, overwrite: true);
            Logger.Information("Quest guide: lines of {0} quests written for the Manager ({1} teach a spell).",
                Logger.Args(quests.Count, quests.Count(q => q.Spells.Count > 0)));
        }
        catch (Exception ex) {
            Logger.Warning("Could not write the quest lines for the Manager. {Exception}", Logger.Args(ex));
        }
    }

    // The spells a quest teaches when it is done, each with the school it is for (none: every wizard).
    private static List<SpellDetails> SpellsOf(QuestTemplate quest) {
        var spells = new List<SpellDetails>();
        foreach (var learn in (quest.m_endResults?.m_results ?? []).OfType<ResLearnSpell>()) {
            if (learn.m_templateID == 0) {
                continue;
            }

            var name = "";
            if (CoreObjectFactory.GetCoreTemplate(learn.m_templateID) is SpellTemplate spell) {
                string key = spell.m_displayName;
                name = string.IsNullOrEmpty(key) ? "" : Locale.GetEnglishName(key);
                if (string.IsNullOrEmpty(name)) {
                    name = spell.m_name;
                }
            }

            var school = learn.m_requirements?.m_requirements?.OfType<ReqSchoolOfFocus>().Select(r => (string) r.m_magicSchool)
                .FirstOrDefault() ?? "";
            spells.Add(new SpellDetails(learn.m_templateID, string.IsNullOrEmpty(name) ? $"Spell {learn.m_templateID}" : name, school));
        }

        return spells;
    }

    /// <summary>The English name of the person who gives this quest, or "" when the game names none.</summary>
    internal static string GiverName(QuestTemplate quest)
        => quest is not null && QuestMadlibs.GiverTemplateOf(quest) is var id and not 0 && CoreObjectFactory.GetCoreTemplate(id) is GameObjectTemplate npc
            ? NameOf(npc) : "";

    private static string NameOf(GameObjectTemplate npc) {
        string displayKey = npc.m_displayName;
        var name = string.IsNullOrEmpty(displayKey) ? "" : Locale.GetEnglishName(displayKey);

        return string.IsNullOrEmpty(name) ? (string) npc.m_objectName ?? "" : name;
    }

    // A lang key's English words, or the text itself when it is no key (our own quests are written in English).
    private static string English(string keyOrText) {
        if (string.IsNullOrEmpty(keyOrText)) {
            return "";
        }

        var english = keyOrText.Contains(' ') ? null : Locale.GetEnglishName(keyOrText);
        var text = string.IsNullOrEmpty(english) ? keyOrText : english;

        return text.Replace('|', ',').Trim();
    }

    /// <summary>A step in plain words ("Talk to Headmaster Ambrose", "Defeat 3 Rattlebones"), for the .questbook command.</summary>
    internal static string StepText(GoalTemplate goal) {
        if (goal is null) {
            return "";
        }

        try {
            NpcDetails npc = null;
            if (goal is PersonaGoalTemplate persona
                && CoreObjectFactory.GetCoreTemplate(QuestMadlibs.SpeakerTemplateOf(persona.m_personaName, 0)) is GameObjectTemplate template) {
                npc = new NpcDetails(0, NameOf(template), "", "");
            }

            return DescribeGoal(goal, npc).Text;
        }
        catch (Exception) {
            return (string) goal.m_goalName ?? "";
        }
    }

    /// <summary>A quest's English title, or its code when the game has none.</summary>
    internal static string QuestTitle(QuestTemplate quest) => quest is null ? "" : TitleOf(quest);

    // Quests whose needs include this one: what opens once it is done (cached, rebuilt when the Quest Editor changes quests).
    private static Dictionary<string, List<QuestTemplate>> s_opensNext;
    private static int s_opensNextVersion = -1;

    /// <summary>The quests that need this one, main story first (what comes next once it is done).</summary>
    internal static List<QuestTemplate> QuestsAfter(string questName) {
        try {
            var version = Quests.QuestOptions.Version;
            var map = s_opensNext;
            if (map is null || s_opensNextVersion != version) {
                map = new Dictionary<string, List<QuestTemplate>>(StringComparer.OrdinalIgnoreCase);
                foreach (var quest in QuestTemplateCollection.GetAllQuests()
                             .Where(q => q is not null && !string.IsNullOrEmpty(q.m_questName) && !Quests.QuestOptions.IsOff(q.m_questName))) {
                    foreach (var need in NeededQuests(quest.m_requirements).Distinct(StringComparer.OrdinalIgnoreCase)) {
                        if (!map.TryGetValue(need, out var list)) {
                            map[need] = list = [];
                        }

                        if (!list.Any(q => q.m_questName == quest.m_questName)) {
                            list.Add(quest);
                        }
                    }
                }

                (s_opensNext, s_opensNextVersion) = (map, version);
            }

            return map.TryGetValue(questName ?? "", out var after)
                ? [.. after.OrderByDescending(q => IsMain(q.m_questName))]
                : [];
        }
        catch (Exception) {
            return [];
        }
    }

    private static int GoalCount(GoalTemplate goal) => goal switch {
        BountyGoalTemplate { m_bountyTotal: > 0 } bounty => bounty.m_bountyTotal,
        ScavengeGoalTemplate { m_itemTotal: > 0 } scavenge => scavenge.m_itemTotal,
        _ => goal.m_tallyCounter?.m_count ?? 0,
    };

    private static (string Kind, string Text) DescribeGoal(GoalTemplate goal, NpcDetails npc) {
        var count = GoalCount(goal);
        var what = English(goal.m_tallyCounter?.m_descriptor);
        return goal switch {
            PersonaGoalTemplate persona => ("Talk", $"Talk to {(npc is null ? (string) persona.m_personaName : npc.Name)}"),
            BountyGoalTemplate => ("Defeat", $"Defeat {Math.Max(count, 1)} {(what.Length > 0 ? what : "creatures")}"),
            ScavengeGoalTemplate => ("Collect", $"Collect {Math.Max(count, 1)} {(what.Length > 0 ? what : "items")}"),
            WaypointGoalTemplate waypoint => ("Go", $"Go to {(English(goal.m_locationName) is { Length: > 0 } place ? place : (string) waypoint.m_zoneTag)}"),
            _ when goal.m_goalType == GOAL_TYPE.GOAL_TYPE_BOUNTYCOLLECT => ("Collect", $"Collect {Math.Max(count, 1)} {(what.Length > 0 ? what : "items")} from battles"),
            _ when goal.m_goalType == GOAL_TYPE.GOAL_TYPE_USAGE => ("Use", $"Use {(what.Length > 0 ? what : "an object")}{(count > 1 ? $" {count} times" : "")}"),
            _ => ("Other", English(goal.m_goalTitle) is { Length: > 0 } title ? title : goal.m_goalType.ToString()),
        };
    }

    private static RewardDetails RewardsOf(QuestTemplate quest) {
        int xp = 0, goldMin = 0, goldMax = 0, tp = 0;
        var items = new List<string>();
        foreach (var name in (quest.m_endResults?.m_results ?? []).OfType<ResDropTable>().Select(r => (string) r.m_tableName)) {
            if (string.IsNullOrEmpty(name) || DropTables.DropTableFiles.Get(name) is not { } table) {
                continue;
            }

            xp += table.ExperienceAmount;
            goldMin += table.MinGold;
            goldMax += table.MaxGold;
            tp += table.TrainingPoints;
            foreach (var item in table.Items ?? []) {
                if (ulong.TryParse(item.ItemId, out var id) && CoreObjectFactory.GetCoreTemplate(id) is GameObjectTemplate template) {
                    string key = template.m_displayName;
                    var itemName = string.IsNullOrEmpty(key) ? "" : Locale.GetEnglishName(key);
                    items.Add(string.IsNullOrEmpty(itemName) ? (string) template.m_objectName ?? item.ItemId : itemName);
                }
                else if (!string.IsNullOrEmpty(item.ItemName)) {
                    items.Add(item.ItemName);
                }
            }
        }

        return new RewardDetails(xp, goldMin, goldMax, tp, [.. items.Distinct()]);
    }

    private static string Clean(string text) => (text ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ').Trim();

    private static bool IsMain(string name) => name.Contains("MAIN", StringComparison.OrdinalIgnoreCase);

    private static string TitleOf(QuestTemplate quest) {
        // A game quest names a text key; a quest rebuilt from the game's files or a quest site may carry its title as words.
        var title = English(quest.m_questTitle);

        return string.IsNullOrEmpty(title) ? (string) quest.m_questName : title;
    }

    // The quests that must be done first: the "has this quest's entry" requirements that must be true, at any depth.
    internal static IEnumerable<string> NeededQuests(Requirement requirement) {
        switch (requirement) {
            case ReqHasEntry entry when !entry.m_applyNOT && entry.m_isQuestRegistry && !string.IsNullOrEmpty(entry.m_questName):
                yield return entry.m_questName;
                break;
            case RequirementList list when !list.m_applyNOT:
                // "Any one of these" lists are left out: none of them alone is needed.
                var inners = list.m_requirements ?? [];
                if (inners.Take(inners.Count - 1).Any(r => r?.m_operator == Operator.ROP_OR)) {
                    break;
                }

                foreach (var inner in inners) {
                    foreach (var found in NeededQuests(inner)) {
                        yield return found;
                    }
                }
                break;
        }
    }

    // Each quest after the ones it needs. A quest that a finished one opens comes right after it, so a story line keeps
    // together; picking every free quest by code put quests that need nothing written
    // down (Take a Walk on the Nightside, Dog Gone Doug) ahead of the start of their world's story.
    private static List<QuestTemplate> PlayOrder(List<QuestTemplate> quests, Dictionary<string, List<string>> needs) {
        var waiting = needs.ToDictionary(p => p.Key, p => p.Value.Count, StringComparer.OrdinalIgnoreCase);
        var unlocks = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, needed) in needs) {
            foreach (var earlier in needed) {
                if (!unlocks.TryGetValue(earlier, out var list)) {
                    unlocks[earlier] = list = [];
                }

                list.Add(name);
            }
        }

        var byName = quests.ToDictionary(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase);
        // Quests that need nothing start by world in story order, main story first, then by code: picking them by code
        // alone started Wizard City's list with quests a later world's story leads into (MooShu, Bad Blood).
        var ready = new SortedSet<string>(waiting.Where(p => p.Value == 0).Select(p => p.Key), Comparer<string>.Create((a, b) => {
            var byWorld = StoryWorldRank(a).CompareTo(StoryWorldRank(b));
            if (byWorld != 0) {
                return byWorld;
            }

            var byMain = IsMain(b).CompareTo(IsMain(a));

            return byMain != 0 ? byMain : StringComparer.OrdinalIgnoreCase.Compare(a, b);
        }));
        var order = new List<QuestTemplate>(quests.Count);
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Quests just opened, followed first: the last one pushed is taken next.
        var opened = new Stack<string>();
        while (opened.Count > 0 || ready.Count > 0) {
            string next;
            if (opened.Count > 0) {
                next = opened.Pop();
            }
            else {
                next = ready.Min;
                ready.Remove(next);
            }

            if (!placed.Add(next)) {
                continue;
            }

            order.Add(byName[next]);
            var nowFree = new List<string>();
            foreach (var later in unlocks.GetValueOrDefault(next) ?? []) {
                if (--waiting[later] == 0) {
                    nowFree.Add(later);
                }
            }

            // Side quests it opens come before the story goes on (they belong to the same place and level), then the
            // story; pushed in reverse, so the lowest code of each comes out first.
            foreach (var later in nowFree.OrderBy(n => IsMain(n)).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).Reverse()) {
                opened.Push(later);
            }
        }

        // Quests that need each other in a loop go last, by code.
        order.AddRange(quests.Where(q => !placed.Contains(q.m_questName)).OrderBy(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase));

        return order;
    }

    // The worlds in story order, by the start of their quest codes.
    private static readonly string[] s_storyWorlds =
        ["WC", "KT", "MB", "MS", "DS", "CL", "ZF", "AV", "AZ", "KR", "PL", "MR", "EM", "KM", "LM", "NV", "WR", "DM", "AH"];

    private static int StoryWorldRank(string code) {
        var dash = (code ?? "").IndexOf('-');
        var prefix = dash > 0 ? code[..dash] : code ?? "";
        var index = Array.FindIndex(s_storyWorlds, w => w.Equals(prefix, StringComparison.OrdinalIgnoreCase));

        return index < 0 ? s_storyWorlds.Length : index;
    }

    private static string PersonaKey(string name) {
        name = (name ?? "").Trim();
        if (name.EndsWith("_Persona", StringComparison.OrdinalIgnoreCase)) {
            name = name[..^"_Persona".Length];
        }

        // CL_STORM_NPC01 (Vassek Shadowspite's object) and CL-STORM-NPC01_Persona (his quests) are one person.
        return name.Replace('_', '-').ToLowerInvariant();
    }

    // Where each NPC stands, from the "talk to" steps of every quest: the zone named most often for them.
    private static Dictionary<string, string> PersonaZones(List<QuestTemplate> quests)
        => quests
            .SelectMany(q => q.m_goals ?? [])
            .OfType<PersonaGoalTemplate>()
            .Select(g => (Persona: PersonaKey(g.m_personaName), Zone: TeleportZone(g.m_destinationZone)))
            .Where(p => p.Persona.Length > 0 && p.Zone.Length > 0)
            .GroupBy(p => p.Persona)
            .ToDictionary(g => g.Key, g => g.GroupBy(p => p.Zone, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(z => z.Count()).ThenBy(z => z.Key, StringComparer.OrdinalIgnoreCase).First().Key);

    /// <summary>The zone as the teleport command takes it, or "" when the server can't teleport there.</summary>
    private static string TeleportZone(string zone) {
        zone = (zone ?? "").Trim();
        if (zone.Length == 0) {
            return "";
        }

        return AccessPassManager.GetContainedZoneName(zone) ?? "";
    }

    // Where each NPC stands (as PersonaZones), worked out once for each set of quest changes.
    private static Tuple<int, Dictionary<string, string>> s_personaZones = Tuple.Create(-1, new Dictionary<string, string>());
    private static readonly object s_personaZonesLock = new();

    /// <summary>
    /// The zone the giver of this quest stands in, as a "talk to" step of some quest names it, or "" when no step does.
    /// The spellbook's Quest Finder uses it to point at givers in other zones.
    /// </summary>
    internal static string GiverZone(QuestTemplate quest) {
        var npc = QuestMadlibs.GiverTemplateOf(quest);
        if (npc == 0 || CoreObjectFactory.GetCoreTemplate(npc) is not GameObjectTemplate template) {
            return "";
        }

        return KnownPersonaZones().TryGetValue(PersonaKey(template.m_objectName), out var zone) ? zone : "";
    }

    /// <summary>
    /// The zone an NPC (by persona or object name) stands in, as the "talk to" steps of every quest name it, or "".
    /// Ultimus finds the person of a "talk to" step that names no area this way, as a player knows where they stand.
    /// </summary>
    internal static string PersonaZone(string personaOrObjectName)
        => string.IsNullOrWhiteSpace(personaOrObjectName) ? ""
            : KnownPersonaZones().TryGetValue(PersonaKey(personaOrObjectName), out var zone) ? zone : "";

    private static Dictionary<string, string> KnownPersonaZones() {
        var known = s_personaZones;
        if (known.Item1 != Quests.QuestOptions.Version) {
            lock (s_personaZonesLock) {
                known = s_personaZones;
                var version = Quests.QuestOptions.Version;
                if (known.Item1 != version) {
                    _ = AccessPassManager.Zones;
                    known = Tuple.Create(version, PersonaZones([.. QuestTemplateCollection.GetAllQuests().Where(q => q is not null)]));
                    s_personaZones = known;
                }
            }
        }

        return known.Item2;
    }

    private static (string Giver, string Zone, string From) GiverOf(QuestTemplate quest, Dictionary<string, string> personaZones) {
        var templateId = QuestMadlibs.GiverTemplateOf(quest);
        var npc = templateId == 0 ? null : CoreObjectFactory.GetCoreTemplate(templateId) as GameObjectTemplate;

        var giver = "";
        if (npc is not null) {
            string displayKey = npc.m_displayName;
            giver = string.IsNullOrEmpty(displayKey) ? "" : Locale.GetEnglishName(displayKey);
            if (string.IsNullOrEmpty(giver)) {
                giver = npc.m_objectName;
            }

            if (personaZones.TryGetValue(PersonaKey(npc.m_objectName), out var zone)) {
                return (giver, zone, "npc");
            }
        }

        // No NPC is known to stand anywhere: where its first step happens.
        var firstGoal = quest.m_goals?.FirstOrDefault();
        var stepZone = TeleportZone(firstGoal is WaypointGoalTemplate waypoint && !string.IsNullOrEmpty(waypoint.m_zoneTag)
            ? waypoint.m_zoneTag
            : firstGoal?.m_destinationZone);
        var auto = StartsByItself(quest);

        return (giver, stepZone, auto && npc is null ? "auto" : "step");
    }

    // Our own quests tagged to start by themselves, and the game's quests the server hands out on arrival in a zone
    // (a "be in this zone" requirement: River Temple in Cliffside Palace), which no NPC offers either.
    private static bool StartsByItself(QuestTemplate quest)
        => quest.m_clientTags?.Any(t => (string) t == AUTO_START_TAG) == true
            || WizardData.Collections.DungeonQuestIndex.IsDungeonQuest(quest.m_questName);

    // ---------------------------------------------------------------------
    // Each wizard's quests
    // ---------------------------------------------------------------------

    private sealed record Progress(string Wizard, string Zone, bool OnThisPc, string[] Done, string[] Now, string[] Steps) {
        // Its level, XP and school, for the Manager's Fast Forward and Best Gear tabs.
        public int Level { get; init; }
        public int Xp { get; init; }
        public string School { get; init; } = "";
    }

    private static readonly ConcurrentDictionary<ulong, Progress> s_pending = new();
    private static Timer s_timer;

    /// <summary>
    /// Notes a wizard's quests for the Manager. Called on the wizard's own session when a zone loads and when a quest
    /// starts, ends or is removed; the file is written a moment later, off the game's thread.
    /// </summary>
    internal static void Update(Wizard wizard, bool onThisPc) {
        try {
            if (wizard?.QuestBehavior is not { } quests) {
                return;
            }

            var done = quests.Registry
                .Where(p => p.Value > 0 && p.Key.EndsWith(COMPLETE_SUFFIX, StringComparison.Ordinal))
                .Select(p => p.Key[..^COMPLETE_SUFFIX.Length])
                .ToArray();
            var current = quests.CurrentQuestInstances.Where(q => q is not null).ToList();
            var now = current.Select(q => q.QuestName).ToArray();
            // The steps each held quest is on, as "quest<tab>step name" (the Spell Quests tab shows where a wizard is).
            var steps = current.SelectMany(q => (q.GoalProgress ?? []).Where(g => g is not null && q.IsGoalActive(g.GoalName))
                .Select(g => $"{Clean(q.QuestName)}\t{Clean(g.GoalName)}")).ToArray();
            s_pending[wizard.CharId] = new Progress(wizard.PlayerNameBehavior?.GetWizardName() ?? "", wizard.Zone ?? "", onThisPc, done, now, steps) {
                Level = wizard.MagicSchoolBehavior?.Level ?? 0,
                Xp = wizard.MagicSchoolBehavior?.ExperiencePoints ?? 0,
                School = wizard.MagicSchoolBehavior?.MagicSchool.ToString() ?? "",
            };
            if (s_timer is null) {
                Interlocked.CompareExchange(ref s_timer, new Timer(_ => WritePending(), null, 1000, 1000), null);
            }
        }
        catch (Exception ex) {
            Logger.Debug("Could not note quest progress for the Manager: {0}", Logger.Args(ex.Message));
        }
    }

    private static void WritePending() {
        foreach (var charId in s_pending.Keys) {
            if (!s_pending.TryRemove(charId, out var progress)) {
                continue;
            }

            try {
                // Key and value per line: name, zone, pc (local or remote), updated, then a done line per finished quest and
                // a now line per quest held.
                var text = new StringBuilder()
                    .Append("name\t").Append(Clean(progress.Wizard)).Append('\n')
                    .Append("zone\t").Append(Clean(progress.Zone)).Append('\n')
                    .Append("pc\t").Append(progress.OnThisPc ? "local" : "remote").Append('\n')
                    .Append("updated\t").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n')
                    .Append("level\t").Append(progress.Level.ToString(CultureInfo.InvariantCulture)).Append('\n')
                    .Append("xp\t").Append(progress.Xp.ToString(CultureInfo.InvariantCulture)).Append('\n')
                    .Append("school\t").Append(Clean(progress.School)).Append('\n');
                foreach (var quest in progress.Done) {
                    text.Append("done\t").Append(Clean(quest)).Append('\n');
                }

                foreach (var quest in progress.Now) {
                    text.Append("now\t").Append(Clean(quest)).Append('\n');
                }

                foreach (var step in progress.Steps) {
                    text.Append("step\t").Append(step).Append('\n');
                }

                var folder = Path.Combine(Directory.GetCurrentDirectory(), PROGRESS_FOLDER);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, charId.ToString(CultureInfo.InvariantCulture) + ".txt");
                var temp = path + ".tmp";
                File.WriteAllText(temp, text.ToString());
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) {
                Logger.Debug("Could not write quest progress for the Manager: {0}", Logger.Args(ex.Message));
            }
        }
    }

}
