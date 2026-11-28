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
using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Madlibs;
using Imlight.CoreLib.Game.Quests;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Game.Tools;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.QuestTeam;

/// <summary>
/// Where the Quest Team goes next and what it does there, from what a player can know: the quest book (each wizard's
/// quests and steps), the quest arrow's spots, the NPCs and creatures standing in the area, and the area's doors and
/// exits (the same reading the Quest Tracker's line uses, OverlayQuestRoute). Only reads.
/// </summary>
internal static class QuestTeamPlanner {

    internal const string TALK = "talk";
    internal const string OFFER = "offer";
    internal const string SPOT = "spot";
    internal const string FIGHT = "fight";
    internal const string USE = "use";
    internal const string EXIT = "exit";
    internal const string DOOR = "door";
    internal const string SPIRAL = "spiral";
    internal const string TRAIN = "train";
    internal const string SHOP = "shop";
    internal const string STONE = "stone";
    internal const string NONE = "none";

    /// <summary>
    /// Where to go and what to do there. <paramref name="Problem"/> is set when the step can't be done from what is in the
    /// game (no such NPC, no creature, no way there): the quest is broken there.
    /// </summary>
    internal sealed record Target(string Kind, float X, float Y, string What, string Quest = "", string Goal = "", ulong Template = 0,
                                  ulong GlobalId = 0, string To = "", string Problem = "", string Key = "", float Z = float.NaN) {

        /// <summary>The same target as another (so a wizard on its way there is not sent again).</summary>
        internal bool Same(Target other) => other is not null && other.Kind == Kind && other.Key == Key
                                            && MathF.Abs(other.X - X) < 60 && MathF.Abs(other.Y - Y) < 60;
    }

    // The main story's worlds, by their zone folder.
    private static readonly HashSet<string> s_storyWorlds = BotShared.MainWorlds.WithHub();

    // Quest codes of the side worlds (Grizzleheim, Wintertusk, Wysteria's academy, Aquila, Selenopolis). Darkmoor is a main
    // world.
    private static readonly HashSet<string> s_sideWorldCodes = new(StringComparer.OrdinalIgnoreCase) { "GH", "WT", "PA", "WY", "AQ", "SL" };

    // The story's worlds in the order they are played (Arcanum is a hub, not a step of the ladder).
    // Niduus's main worlds list (BotShared.MainWorlds, 2026-11-15); Ahmarra has no questing data yet and is left out.
    private static readonly string[] s_ladder = BotShared.MainWorlds.Questable;

    /// <summary>
    /// Whether the leader has played the last world of the story this server's data has: a story quest given there is
    /// done.
    /// </summary>
    internal static bool FinishedLastWorld(Wizard leader, out string world) {
        world = "";
        var mains = QuestService.QuestFinderGivers().Where(g => QuestStory.IsMain(g.Quest) && IsMainStoryWorld(g.Quest))
            .Select(g => (Quest: g.Quest, World: QuestGuide.GiverZone(g.Quest).Split('/')[0])).ToList();
        world = s_ladder.LastOrDefault(w => mains.Any(m => string.Equals(m.World, w, StringComparison.OrdinalIgnoreCase))) ?? "";
        var last = world;

        return last.Length > 0 && mains.Any(m => string.Equals(m.World, last, StringComparison.OrdinalIgnoreCase)
                                                 && leader.HasCompletedQuest(m.Quest.m_questName));
    }

    /// <summary>
    /// A street teleporter that brings the team much closer to a story quest's goal in this area, or null. <paramref
    /// name="avoid"/>: stones just used, never used straight back.
    /// </summary>
    internal static Target Shortcut(QuestTeamMember.Status leader, Target goal, ICollection<ulong> avoid) {
        if (goal is null || goal.Problem.Length > 0 || goal.Kind is STONE or SPIRAL or NONE || string.IsNullOrEmpty(goal.Quest)
            || QuestTemplateCollection.GetQuestByName(goal.Quest) is not { } quest || !QuestStory.IsMain(quest)) {
            return null;
        }

        var direct = Far(leader.X, leader.Y, goal.X, goal.Y);
        if (direct < 2500) {
            return null;
        }

        Target best = null;
        var bestWay = direct * 0.6f;
        foreach (var mark in MinimapIndex.In(leader.ZoneActor).Where(m => m.Kind == MinimapIndex.DOOR && m.Entity is not null)) {
            if (mark.Entity.GetComponentOfType<StreetTeleporterComponent>()?.PartnerSpot is not { } lands || avoid.Contains(mark.Object.m_globalID.Full)) {
                continue;
            }

            var way = Far(leader.X, leader.Y, mark.Object.m_location.X, mark.Object.m_location.Y) + Far(lands.X, lands.Y, goal.X, goal.Y);
            if (way < bestWay) {
                bestWay = way;
                best = new Target(STONE, mark.Object.m_location.X, mark.Object.m_location.Y, $"the street teleporter ({mark.Name}) toward {goal.What}",
                    goal.Quest, goal.Goal, mark.Template, mark.Object.m_globalID.Full, Key: "stone|" + mark.Object.m_globalID.Full);
            }
        }

        return best;
    }

    /// <summary>Whether a quest belongs to a main story world (never Grizzleheim, Wintertusk, Wysteria, Aquila or Selenopolis, nor a
    /// main world without questing data yet, such as Ahmarra).</summary>
    internal static bool IsMainStoryWorld(QuestTemplate quest) {
        if (quest is null) {
            return false;
        }

        var name = (string) quest.m_questName ?? "";
        var dash = name.IndexOf('-');
        if (dash is > 0 and <= 5 && s_sideWorldCodes.Contains(name[..dash])) {
            return false;
        }

        if (name.Contains("Wintertusk", StringComparison.OrdinalIgnoreCase) || name.Contains("Grizzle", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Wysteria", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        // Where its giver stands and where its steps go: all in story worlds (a Wizard City giver can send them to Grizzleheim).
        var zones = (quest.m_goals ?? []).Where(g => g is not null).Select(g => (string) g.m_destinationZone)
            .Append(QuestGuide.GiverZone(quest));
        foreach (var zone in zones) {
            if (string.IsNullOrWhiteSpace(zone)) {
                continue;
            }

            var world = zone.Split('/')[0];
            if (!s_storyWorlds.Contains(world) || !BotShared.MainWorlds.QuestsIn(world)) {
                return false;
            }
        }

        return true;
    }

    /// <summary>The quest the team works on: a story quest first, then a quest the story needs, the one most of them hold.</summary>
    internal static string PickQuest(IReadOnlyList<QuestTeamMember.Status> team) {
        var held = new Dictionary<string, (int Count, int Rank, int Order)>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < team.Count; i++) {
            foreach (var quest in team[i].Wizard?.QuestBehavior?.CurrentQuestInstances?.ToList() ?? []) {
                if (quest is null || QuestTemplateCollection.GetQuestByName(quest.QuestName) is not { } template) {
                    continue;
                }

                if (!IsMainStoryWorld(template)) {
                    continue;
                }

                // Story first, then dungeon quests, then what the story needs first; other quests held are ignored.
                var rank = BotShared.BotStory.Rank(template);
                if (rank <= 0) {
                    continue;
                }

                held[quest.QuestName] = held.TryGetValue(quest.QuestName, out var known)
                    ? (known.Count + 1, rank, Math.Min(known.Order, i))
                    : (1, rank, i);
            }
        }

        // When they hold different quests, the one the others have already finished goes first: its holder is behind, and the
        // team brings it level before anyone goes further (its log, 2026-11-15: Freya went on to "Grim Tales" while the other
        // three were left on "Skeleton Crew", "Ghost Hunters" and "Unicorn Way", each picked after hers and never done).
        int Behind(string quest) => team.Count(m => m.Wizard?.HasCompletedQuest(quest) == true);

        // The one others finished comes before the one most of them hold: sorted after the count, a single wizard left on a quest
        // the other three had already handed in was never brought level (a player's report, 2026-11-19: Chaac stayed on
        // "Talk to Private Connelly" on Unicorn Way while the other three took the next quest; his log, 2026-11-15 07:07).
        return held.OrderByDescending(h => h.Value.Rank).ThenByDescending(h => Behind(h.Key) > 0).ThenByDescending(h => h.Value.Count)
            .ThenByDescending(h => Behind(h.Key)).ThenBy(h => h.Value.Order)
            .Select(h => h.Key).FirstOrDefault();
    }

    /// <summary>The next story quest (or quest the story needs) the team can get, and its giver (a story quest of this world first).</summary>
    internal static (QuestTemplate Quest, ulong Giver)? NextQuest(Wizard leader) {
        var world = (leader.Zone ?? "").Split('/')[0];
        var offered = QuestService.QuestFinderGivers()
            .Where(g => IsMainStoryWorld(g.Quest) && MapService.IsOfferedTo(g.Quest, leader))
            .ToList();
        var story = offered.Where(g => BotShared.BotStory.Plays(g.Quest))
            .OrderByDescending(g => BotShared.BotStory.Rank(g.Quest))
            .ThenByDescending(g => string.Equals(QuestGuide.GiverZone(g.Quest).Split('/')[0], world, StringComparison.OrdinalIgnoreCase))
            .Select(g => ((QuestTemplate, ulong)?) (g.Quest, g.Giver))
            .FirstOrDefault();

        // No story quest offered: a main quest of the furthest story world (as UltimusPlanner.NextQuest; Marleybone's
        // "Fetch Bones!" is only handed over as a follow-on offer the bot can miss).
        return story ?? offered.Where(g => QuestStory.IsMain(g.Quest) && !DungeonQuestIndex.IsDungeonQuest(g.Quest.m_questName)
                                           && !Imlight.CoreLib.Game.Quests.QuestOptions.IsOff(g.Quest.m_questName))
            .OrderByDescending(g => BotShared.MainWorlds.Number(QuestGuide.GiverZone(g.Quest).Split('/')[0]))
            .Select(g => ((QuestTemplate, ulong)?) (g.Quest, g.Giver))
            .FirstOrDefault();
    }

    /// <summary>
    /// The next story quest the leader could take if only they were a higher level, and the lowest level that opens it.
    /// Null when no story quest is waiting on a level alone.
    /// </summary>
    internal static (QuestTemplate Quest, int Level)? LevelBlocked(Wizard leader) {
        var have = leader.MagicSchoolBehavior?.Level ?? 1;
        var max = Imlight.CoreLib.Shared.Character.MagicLevelsConfig.MaxLevel;
        var world = (leader.Zone ?? "").Split('/')[0];
        foreach (var g in QuestService.QuestFinderGivers()
                     .Where(g => QuestStory.IsMain(g.Quest) && IsMainStoryWorld(g.Quest))
                     .OrderByDescending(g => QuestStory.KindOf(g.Quest) == QuestStory.STORY)
                     .ThenByDescending(g => string.Equals(QuestGuide.GiverZone(g.Quest).Split('/')[0], world, StringComparison.OrdinalIgnoreCase))) {
            var quest = g.Quest;
            if (quest.m_requirements is null || DungeonQuestIndex.IsDungeonQuest(quest.m_questName) || Imlight.CoreLib.Game.Quests.QuestOptions.IsOff(quest.m_questName)
                || leader.HasQuest(quest.m_questName) || leader.HasCompletedQuest(quest.m_questName)) {
                continue;
            }

            var context = new Imlight.CoreLib.Game.Requirements.Contexts.QuestRequirementContext(quest.m_requirements, null, null, leader, quest.m_questName);
            if (!QuestService.FastForwardMeets(quest.m_requirements, context, true, have)) {
                continue;
            }

            for (var level = have + 1; level <= max; level++) {
                if (QuestService.FastForwardMeets(quest.m_requirements, context, false, level)) {
                    return (quest, level);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// What the wizards in <paramref name="group"/> (all in the same area, the first leading) do next for
    /// <paramref name="questName"/>; null when none of them holds it.
    /// </summary>
    internal static Target ForQuest(IReadOnlyList<QuestTeamMember.Status> group, string questName) {
        if (QuestTemplateCollection.GetQuestByName(questName) is not { } quest) {
            return null;
        }

        // The step most of them are on (the one behind first, so nobody is left with a step undone).
        var goals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var member in group) {
            var held = member.Wizard?.QuestBehavior?.CurrentQuestInstances?.FirstOrDefault(q => q is not null
                && string.Equals(q.QuestName, questName, StringComparison.OrdinalIgnoreCase));
            foreach (var progress in held?.GoalProgress ?? []) {
                if (progress is not null && held.IsGoalActive(progress.GoalName)) {
                    goals[progress.GoalName] = goals.GetValueOrDefault(progress.GoalName) + 1;
                }
            }
        }

        if (goals.Count == 0) {
            return null;
        }

        var ordered = goals.OrderByDescending(g => g.Value)
            .Select(g => quest.m_goals?.FirstOrDefault(t => t is not null && (string) t.m_goalName == g.Key))
            .Where(g => g is not null)
            .OrderBy(g => g.m_hideGoal ? 1 : 0)
            .ToList();
        Target unresolved = null;
        foreach (var goal in ordered) {
            var target = ForGoal(group, quest, goal);
            if (target is not null && target.Problem.Length == 0) {
                return target;
            }

            unresolved ??= target;
        }

        return unresolved;
    }

    private static Target ForGoal(IReadOnlyList<QuestTeamMember.Status> group, QuestTemplate quest, GoalTemplate goal) {
        var leader = group[0];
        var zone = leader.Zone ?? "";
        var live = MinimapIndex.In(leader.ZoneActor);
        Ultimus.UltimusPads.NoteDoors(zone, live);
        var step = OverlayQuestTracker.StepTitle(goal);
        string questName = quest.m_questName;
        string goalName = goal.m_goalName;
        var key = questName + "|" + goalName;
        var stepZone = OverlayQuestTracker.StepZone(goal);
        var spots = QuestArrowGoals.GetSpots(quest, goal).Where(s => OverlayQuestTracker.SameZone(s.Zone, zone)).Select(s => s.Spot).ToList();
        // A "use" step clicks the things the step names where they stand, not only the arrow's one spot. Only in the area the step is
        // in: the quest's own area, else the one its arrow points into. The Frozen Forge of "Taking it to the Tuts" stands in Odji's
        // Chamber, where the arrow points; the Entrance Hall's braziers carry the same "use the forge" tag, and Ultimus clicked them
        // and then searched the Entrance Hall for 10 hours (his PC log, 2026-11-14).
        var arrowZones = QuestArrowGoals.GetSpots(quest, goal).Select(s => s.Zone).Where(z => !string.IsNullOrEmpty(z)).ToList();
        var usageHere = stepZone.Length > 0 ? OverlayQuestTracker.SameZone(stepZone, zone)
            : arrowZones.Count == 0 || arrowZones.Any(z => OverlayQuestTracker.SameZone(z, zone));
        if (goal.m_goalType == GOAL_TYPE.GOAL_TYPE_USAGE && usageHere
            && QuestStepSpots.UsageObjects(zone, questName, goalName) is { Count: > 0 } things) {
            spots = things;
        }

        // A "use" step that names no area, with its arrow in another area: that area is where the step is (the forge in Odji's
        // Chamber, after he had left it), so he goes back there as a player follows the arrow.
        if (goal.m_goalType == GOAL_TYPE.GOAL_TYPE_USAGE && stepZone.Length == 0 && spots.Count == 0 && arrowZones.Count > 0
            && !arrowZones.Any(z => OverlayQuestTracker.SameZone(z, zone))) {
            stepZone = arrowZones[0];
        }

        var nearest = spots.OrderBy(s => Far(leader.X, leader.Y, s.X, s.Y)).Select(s => ((float, float)?) (s.X, s.Y)).FirstOrDefault();

        switch (goal) {
            case PersonaGoalTemplate persona: {
                var npc = QuestMadlibs.SpeakerTemplateOf(persona.m_personaName, 0);
                var standing = live.Where(m => m.Template == npc && npc != 0)
                    .OrderBy(m => Far(leader.X, leader.Y, m.Object.m_location.X, m.Object.m_location.Y)).FirstOrDefault()
                    // The same person under another of the game's objects (an area's own copy of them): matched by name, as a
                    // player knows them by name (his log, 2026-11-14: Ms. Marphely of "Out of Control" never found in The Ironworks).
                    ?? BotShared.BotPeople.ByName(live, npc, leader.X, leader.Y, key, leader.Zone);
                if (standing is not null) {
                    return new Target(TALK, standing.Object.m_location.X, standing.Object.m_location.Y, step, questName, goalName, npc,
                        standing.Object.m_globalID.Full, Key: key);
                }

                // The Quest Atlas Ultimus builds from the game's files (Ultimus.UltimusAtlas): the zone files place this person in
                // one other story area only, so the team goes there at once. The same off switch as his (playbook Rules.Atlas).
                if (Ultimus.UltimusAtlas.Of(questName, goalName) is { RealZone.Length: > 0 } atlas && !OverlayQuestTracker.SameZone(atlas.RealZone, zone)
                    && !OverlayQuestTracker.SameZone(atlas.RealZone, stepZone) && Ultimus.UltimusRules.On(Ultimus.UltimusAtlas.RULE)) {
                    stepZone = atlas.RealZone;
                }

                // Not here and the step names no area: where this person stands, as Ultimus knows it (the NPC location book and
                // the other quests' steps). The same name here offered nothing for the step (another person of that name):
                // where the right one stands is looked up too, even with the quest's arrow in this area (his log, 2026-11-15:
                // two Baxters).
                var wrongCopy = BotShared.BotPeople.HadWrongCopy(key) && (stepZone.Length == 0 || OverlayQuestTracker.SameZone(stepZone, zone));
                if ((stepZone.Length == 0 && spots.Count == 0) || wrongCopy) {
                    var where = Ultimus.UltimusPlanner.NpcZone(persona.m_personaName, npc, zone, out var looking);
                    if (looking) {
                        return new Target(SPOT, leader.X, leader.Y, $"{step} (works out where they stand)", questName, goalName, Key: key + "|lookup");
                    }

                    if (where.Length > 0 && !OverlayQuestTracker.SameZone(where, zone)) {
                        stepZone = where;
                    }
                }

                // Looked for in the step's own area and not there, and the game's zone files place them in one other story
                // area only: that area is where the step is done, from wherever the wizard stands (his log, 2026-11-15:
                // "Out of Control" names The Ironworks, while Ms. Marphely stands only in Chelsea Court, and he rode between
                // The Ironworks and Digmoore Station for over half an hour). The tracker's area would pull him back otherwise.
                if (stepZone.Length > 0 && npc != 0 && BotShared.BotPeople.Absent(key, stepZone)
                    && Ultimus.UltimusNpcBook.Of(npc, zone) is { Count: > 0 } placed && !placed.Any(p => OverlayQuestTracker.SameZone(p.Zone, stepZone))
                    && placed.Select(p => p.Zone).Where(OverlayQuestRoute.OnStory).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: 1 } only) {
                    stepZone = only[0];
                }

                // In this area by the book but not in sight yet: walk to their spot, as a player who knows the story does.
                if (Ultimus.UltimusNpcBook.In(npc, zone) is { } booked && Far(leader.X, leader.Y, booked.X, booked.Y) > 150
                    && (stepZone.Length == 0 || OverlayQuestTracker.SameZone(stepZone, zone))) {
                    return new Target(SPOT, booked.X, booked.Y, step, questName, goalName, Key: key + "|book", Z: booked.Z);
                }

                break;
            }

            case BountyGoalTemplate bounty: {
                var adjectives = (bounty.m_npcAdjectives ?? []).Select(a => (string) a).Where(a => !string.IsNullOrEmpty(a)).ToArray();
                // The creatures every bot learned count for this step come too, and the ones that never counted go last
                // (the shared drop memory, Ultimus.UltimusDrops).
                var foe = live.Where(m => m.Kind is MinimapIndex.MOB or MinimapIndex.BOSS
                                         && (m.Adjectives.Any(a => adjectives.Contains(a, StringComparer.Ordinal))
                                             || Quests.BountyStandIns.Counts(adjectives, m.Template)
                                             || Ultimus.UltimusDrops.Score(questName, goalName, m.Template) > 0)
                                         && BotShared.DudCreatures.Fightable(m.Object.m_globalID.Full)
                                         // Not a creature Ultimus is fighting or heading for: the two stay out of each other's way.
                                         && !Ultimus.UltimusDirector.IsBusyNear(leader.ZoneActor, m.Object.m_location.X, m.Object.m_location.Y))
                    .OrderBy(m => Ultimus.UltimusDrops.Score(questName, goalName, m.Template) < 0 ? 1 : 0)
                    .ThenBy(m => Far(leader.X, leader.Y, m.Object.m_location.X, m.Object.m_location.Y)).FirstOrDefault();
                if (foe is not null) {
                    return new Target(FIGHT, foe.Object.m_location.X, foe.Object.m_location.Y, step, questName, goalName, foe.Template,
                        foe.Object.m_globalID.Full, Key: key);
                }

                var anyWanted = live.Any(m => m.Kind is MinimapIndex.MOB or MinimapIndex.BOSS
                                              && (m.Adjectives.Any(a => adjectives.Contains(a, StringComparer.Ordinal))
                                                  || Quests.BountyStandIns.Counts(adjectives, m.Template)));
                // A creature that comes once a puzzle is solved (the Great Wurm of "Cavern of the Wurm" comes once the Sand
                // Thumpers are used in the right order): the things the quest's people name are used in order, as a player
                // works it out from what they said (BotPuzzle).
                if (!anyWanted && (stepZone.Length == 0 || OverlayQuestTracker.SameZone(stepZone, zone))) {
                    var puzzleHolders = group.Where(m => m.Wizard?.QuestBehavior?.CurrentQuestInstances?.Any(q => q is not null
                            && string.Equals(q.QuestName, questName, StringComparison.OrdinalIgnoreCase) && q.IsGoalActive(goalName)) == true)
                        .Select(m => m.CharId).ToList();
                    if (BotShared.BotPuzzle.ForCreatureStep(zone, quest, goal, puzzleHolders, leader.X, leader.Y,
                            live.Where(m => m.Kind is MinimapIndex.MOB or MinimapIndex.BOSS or MinimapIndex.NPC or MinimapIndex.DOOR or MinimapIndex.SIGIL)
                                .Select(m => m.Template)) is { } thing) {
                        return new Target(USE, thing.X, thing.Y, $"{step} (works out the puzzle that brings them)", questName, goalName, Key: key + "|order");
                    }
                }

                // Not out yet, in a dungeon room whose own spawn files hold it: the room's battle circle brings it out, so
                // the team steps on it (BotShared/BotRoomFoes; the Tree of Life's Spirit World room, 2026-11-20).
                if (!anyWanted && stepZone.Length == 0 && leader.Wizard?.ZoneIsInstance == true && BotShared.BotRoomFoes.SpawnsIn(zone, adjectives)
                    && BotShared.BotRoomFoes.WaitingCircle(zone, leader.ZoneActor, leader.X, leader.Y) is { } circle) {
                    return new Target(SPOT, circle.X, circle.Y, $"{step} (onto the room's battle circle \"{circle.Volume}\", which brings them out)",
                        questName, goalName, Key: key + "|roomcircle");
                }

                // Not here, and a door of this dungeon leads to the room whose spawn files hold it (the Tree of Life's spirit
                // portal leads to Kagemoosha's Spirit World room): that room is where the step is (BotShared/BotRoomFoes).
                if (!anyWanted && stepZone.Length == 0 && leader.Wizard?.ZoneIsInstance == true
                    && BotShared.BotRoomFoes.RoomBehindDoor(live, zone, adjectives) is { Length: > 0 } room) {
                    stepZone = room;
                    break;
                }

                // None up right now: into the street area where they spawn, to meet the next one.
                if (Tools.RouteMobs.SeekFor(leader.ZoneActor, leader.X, leader.Y, adjectives) is { } area) {
                    var (ax, ay) = Tools.RouteMobs.Nearest(area, leader.X, leader.Y);
                    if (Far(leader.X, leader.Y, ax, ay) > 300) {
                        return new Target(SPOT, ax, ay, $"{step} (where they spawn)", questName, goalName, Key: key + "|spawns");
                    }
                }

                break;
            }

            // A "use" step written as a waypoint (Finding Out Why: open the fairy cages) is clicked, not walked
            // onto.
            case WaypointGoalTemplate when nearest is { } spot && goal.m_goalType != GOAL_TYPE.GOAL_TYPE_USAGE:
                return new Target(SPOT, spot.Item1, spot.Item2, step, questName, goalName, Key: key);
        }

        // A thing to use or pick up where the quest arrow points.
        var usage = goal.m_goalType == GOAL_TYPE.GOAL_TYPE_USAGE;
        if ((usage || goal is not (PersonaGoalTemplate or BountyGoalTemplate or WaypointGoalTemplate)) && nearest is not null) {
            // One after another: the next spot someone still has to do, the free ones before the ones creatures stand
            // by.
            var holders = group.Where(m => m.Wizard?.QuestBehavior?.CurrentQuestInstances?.Any(q => q is not null
                    && string.Equals(q.QuestName, questName, StringComparison.OrdinalIgnoreCase) && q.IsGoalActive(goalName)) == true)
                .Select(m => m.CharId).ToList();
            var creatures = live.Where(m => m.Kind is MinimapIndex.MOB or MinimapIndex.BOSS && !CombatDuelComponent.IsInBattle(m.Object.m_globalID.Full))
                .Select(m => (m.Object.m_location.X, m.Object.m_location.Y)).ToList();
            // A puzzle (the quest's people speak of an order or a combination): the things in the order worked out for it,
            // the next order when nothing happened (BotPuzzle).
            if (BotShared.BotPuzzle.Next(zone, quest, goal, spots.Select(p => (p.X, p.Y)).ToList(), holders, leader.X, leader.Y) is { } inOrder) {
                return new Target(USE, inOrder.X, inOrder.Y, $"{step} (in the right order)", questName, goalName, Key: key + "|order");
            }

            var next = BotShared.BotCollect.Order(spots.Select(p => (p.X, p.Y)).ToList(), holders, questName, goalName, leader.X, leader.Y, creatures)[0];
            return new Target(USE, next.X, next.Y, step, questName, goalName, Key: key);
        }

        // The step is somewhere else: the way there.
        if (stepZone.Length > 0 && !OverlayQuestTracker.SameZone(stepZone, zone)) {
            return Travel(leader, stepZone, step, key) ?? new Target(NONE, leader.X, leader.Y, step, questName, goalName,
                Problem: $"no way from {QuestTeamText.Zone(zone)} to {QuestTeamText.Zone(stepZone)} could be found", Key: key);
        }

        // The step's person is not here, and there is nowhere left to walk to: written down for the Issues tab (BotPeople).
        if (goal is PersonaGoalTemplate absent && (nearest is not { } near || Far(leader.X, leader.Y, near.Item1, near.Item2) <= 150)) {
            var who = QuestMadlibs.SpeakerTemplateOf(absent.m_personaName, 0);
            var name = Shared.Resources.CoreObjectFactory.GetCoreTemplate(who) is GameObjectTemplate person ? Tools.MinimapIndex.NameOf(person) : "";
            BotShared.BotPeople.NotThere(name.Length > 0 ? name : step, questName, step, zone, key,
                who == 0 ? "" : Ultimus.UltimusPlanner.NpcZone(absent.m_personaName, who, zone, out _));
        }

        // In the right area, but nothing to go to yet: the arrow's spot (the NPC or creatures may show up there).
        if (nearest is { } arrow) {
            var kind = goal is BountyGoalTemplate ? FIGHT : goal is PersonaGoalTemplate ? TALK : SPOT;
            if (Far(leader.X, leader.Y, arrow.Item1, arrow.Item2) > 150) {
                return new Target(SPOT, arrow.Item1, arrow.Item2, step, questName, goalName, Key: key + "|arrow");
            }

            return new Target(NONE, arrow.Item1, arrow.Item2, step, questName, goalName,
                Problem: kind switch {
                    TALK => "the person to talk to is not in the area",
                    FIGHT => "no creature for this step is in the area",
                    _ => "nothing happens at the quest arrow's spot",
                }, Key: key);
        }

        return new Target(NONE, leader.X, leader.Y, step, questName, goalName, Problem: goal switch {
            PersonaGoalTemplate => $"the person to talk to is not in {QuestTeamText.Zone(zone)} and the quest names no other area",
            BountyGoalTemplate => $"no creature for this step is in {QuestTeamText.Zone(zone)} and the quest names no other area",
            _ => $"the quest arrow has no spot for this step and the quest names no area",
        }, Key: key);
    }

    /// <summary>The way out of this area toward <paramref name="toZone"/>: a door, a walk-through exit, or the Spiral Door.</summary>
    internal static Target Travel(QuestTeamMember.Status leader, string toZone, string why, string key = "") {
        var zone = leader.Zone ?? "";
        var live = MinimapIndex.In(leader.ZoneActor);
        var exits = OverlayQuestRoute.ExitsHere(zone, live);
        var spiralDoors = live.Where(m => m.Template == OverlayQuestRoute.SPIRAL_DOOR).ToList();
        // The Quest Team quests the main story only: never through an event, a gauntlet or a side world (as Ultimus).
        exits = [.. exits.Where(e => OverlayQuestRoute.OnStory(e.To) || OverlayQuestTracker.SameZone(toZone, e.To) || OverlayQuestTracker.SameZone(e.To, toZone))];
        var hops = OverlayQuestRoute.Way(zone, toZone, spiralDoors.Count > 0, exits.Select(e => e.To), storyOnly: OverlayQuestRoute.OnStory(toZone));
        if (hops.Count == 0) {
            return null;
        }

        var (next, world) = hops[0];
        if (world && spiralDoors.Count > 0) {
            var door = spiralDoors.OrderBy(m => Far(leader.X, leader.Y, m.Object.m_location.X, m.Object.m_location.Y)).First();

            return new Target(SPIRAL, door.Object.m_location.X, door.Object.m_location.Y, $"Spiral Door to {QuestTeamText.Zone(next)} ({why})",
                GlobalId: door.Object.m_globalID.Full, To: next, Key: key + "|spiral");
        }

        var nextWorld = next.Split('/')[0];
        var exit = exits.Where(e => OverlayQuestTracker.SameZone(next, e.To) || OverlayQuestTracker.SameZone(e.To, next))
            .OrderBy(e => Far(leader.X, leader.Y, e.X, e.Y)).FirstOrDefault();
        exit ??= exits.Where(e => string.Equals(e.To.Split('/')[0], nextWorld, StringComparison.OrdinalIgnoreCase)
                                  && !string.Equals(e.To.Split('/')[0], zone.Split('/')[0], StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => Far(leader.X, leader.Y, e.X, e.Y)).FirstOrDefault();
        if (exit is null) {
            return null;
        }

        // The Tomb of Storms' way into the Well of Spirits opens once the three storm obelisks are lit: lit first, one by
        // one, as a player does (StormObelisks).
        // They stand in The Oasis (BotObelisks): lit there on the way to the Tomb of Storms, and a wizard already in the tomb
        // with some still to light goes back out to them (the tomb's own copies stand off its ground).
        if (BotShared.BotObelisks.ToLight(leader.Wizard)) {
            if (BotShared.BotObelisks.IsOasis(zone) && StormObelisks.IsCrypt(exit.To) && StormObelisks.IsInside(toZone)) {
                return ObeliskFirst(leader, live, why, key);
            }

            if (StormObelisks.IsCrypt(zone) && StormObelisks.IsInside(exit.To)
                && exits.Where(e => BotShared.BotObelisks.IsOasis(e.To)).OrderBy(e => Far(leader.X, leader.Y, e.X, e.Y)).FirstOrDefault() is { } back) {
                exit = back;
                why = $"the storm obelisks stand there and must be lit first; {why}";
            }
        }
        else if (StormObelisks.IsCrypt(zone) && StormObelisks.IsInside(exit.To) && StormObelisks.Shut(leader.Wizard)) {
            return ObeliskFirst(leader, live, why, key);
        }

        // A door (or sigil) is clicked; anything else is walked into.
        var door2 = live.Where(m => m.Kind is MinimapIndex.DOOR or MinimapIndex.SIGIL && string.Equals(m.To?.Trim(), exit.To, StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => Far(exit.X, exit.Y, m.Object.m_location.X, m.Object.m_location.Y)).FirstOrDefault();
        if (door2 is not null && Far(exit.X, exit.Y, door2.Object.m_location.X, door2.Object.m_location.Y) < 50) {
            return new Target(DOOR, exit.X, exit.Y, $"to {QuestTeamText.Zone(exit.To)} ({why})", GlobalId: door2.Object.m_globalID.Full, To: exit.To,
                Key: key + "|door|" + exit.To, Z: exit.Z);
        }

        return new Target(EXIT, exit.X, exit.Y, $"to {QuestTeamText.Zone(exit.To)} ({why})", To: exit.To, Key: key + "|exit|" + exit.To, Z: exit.Z);
    }

    /// <summary>The giver of a quest: here, or the way to its area.</summary>
    // The nearest storm obelisk the leader has not lit yet, to press on the way into the Well of Spirits.
    private static Target ObeliskFirst(QuestTeamMember.Status leader, IReadOnlyList<MinimapIndex.Mark> live, string why, string key) {
        if (!StormObelisks.MayLight(leader.Wizard)) {
            return new Target(NONE, leader.X, leader.Y, $"the storm obelisks of the Tomb of Storms ({why})",
                Problem: "the way into the Well of Spirits is sealed until the 3 storm obelisks are lit, and they only light after \"Back to Balance\"",
                Key: key + "|obelisks");
        }

        var interact = leader.Options.Where(kv => kv.Value.Any(o => o.Service == "Interact")).Select(kv => kv.Key).ToList();
        if (BotShared.BotObelisks.Next(leader.Wizard, leader.X, leader.Y, live, interact) is not { } obelisk) {
            return null;
        }

        var what = $"storm obelisk {obelisk.Number} in The Oasis ({obelisk.Left} of 3 still to light before the Tomb of Storms lets me into the Well of Spirits; {why})";

        if (obelisk.Mark is null && obelisk.Press != 0) {
            return new Target(STONE, leader.X, leader.Y, what, GlobalId: obelisk.Press, Key: key + "|obelisk|" + obelisk.Number);
        }

        return obelisk.Mark is not { } mark
            ? new Target(SPOT, obelisk.X, obelisk.Y, what, Key: key + "|obelisk|" + obelisk.Number, Z: obelisk.Z)
            : new Target(STONE, mark.Object.m_location.X, mark.Object.m_location.Y, what, GlobalId: mark.Object.m_globalID.Full,
                Key: key + "|obelisk|" + obelisk.Number, Z: mark.Object.m_location.Z);
    }

    internal static Target ForGiver(QuestTeamMember.Status leader, QuestTemplate quest, ulong giver) {
        var live = MinimapIndex.In(leader.ZoneActor);
        string questName = quest.m_questName;
        var what = $"get {QuestTeamText.Title(questName)}";
        var standing = live.Where(m => m.Template == giver)
            .OrderBy(m => Far(leader.X, leader.Y, m.Object.m_location.X, m.Object.m_location.Y)).FirstOrDefault();
        if (standing is not null) {
            return new Target(OFFER, standing.Object.m_location.X, standing.Object.m_location.Y, what, questName, Template: giver,
                GlobalId: standing.Object.m_globalID.Full, Key: "offer|" + questName);
        }

        var zone = QuestGuide.GiverZone(quest);
        if (zone.Length > 0 && !OverlayQuestTracker.SameZone(zone, leader.Zone)) {
            return Travel(leader, zone, what, "offer|" + questName)
                   ?? new Target(NONE, leader.X, leader.Y, what, questName, Problem: $"no way to {QuestTeamText.Zone(zone)}, where its giver is", Key: "offer|" + questName);
        }

        // The giver should be here: its spot from the area's file.
        var placed = QuestStepSpots.Zone(leader.Zone).Objects.FirstOrDefault(o => o.Template == giver);
        if (placed.Template == giver && Far(leader.X, leader.Y, placed.Spot.X, placed.Spot.Y) > 150) {
            return new Target(SPOT, placed.Spot.X, placed.Spot.Y, what, questName, Key: "offer|" + questName + "|spot");
        }

        return new Target(NONE, leader.X, leader.Y, what, questName, Problem: "the NPC who gives it is not in the area", Key: "offer|" + questName);
    }

    internal static float Far(float x1, float y1, float x2, float y2) => MathF.Sqrt(((x2 - x1) * (x2 - x1)) + ((y2 - y1) * (y2 - y1)));

}
