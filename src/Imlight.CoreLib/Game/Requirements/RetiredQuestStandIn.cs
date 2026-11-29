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
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.WizardData;

namespace Imlight.CoreLib.Game.Requirements;

/// <summary>
/// Zone triggers name the game's old quest codes, and the game later rebuilt many quests under new ones: General Akilles'
/// tower waits for "WC-ST03-C01-005", which is now Akilles' Deal (WC-CYCLOPS-MAIN-005). The server only has the new
/// quests, so the boss's taunt on walking up to him (and the students it brings out) never played. The same held for Lord
/// Nightshade, Prince Gobleian, Galvanost's and Firecat Alley's towers and Rattlebones. A trigger's quest the server does
/// not have stands for the quest of the same world that sends the wizard into this zone (a "go to" step here) and then
/// has them defeat something: met from that "go to" step until the defeat is done. It only stands in for what happens on
/// the way to the fight (taunts, onlookers coming out), never for what a defeat sets off: the Fire Globe Theater's
/// "Prince NPC Trigger" brought out the old quest's Alicane Swiftarrow (WC-ST05-NPC04) at the battle circle once the boss
/// was beaten, next to the new quest's own Alicane, and he stayed there after the new one left. The new quests bring out
/// their own people after a fight.
/// </summary>
internal static class RetiredQuestStandIn {

    private static readonly ConcurrentDictionary<(string Retired, string Zone, string Quest), byte> s_logged = new();

    /// <summary>True when the quest is unknown to the server and the wizard is on the defeat step of the quest leading here.</summary>
    public static bool IsMet(IRequirementContext context, string retiredQuest) {
        if (context is not IZoneStateContext { TriggerZonePath: { Length: > 0 } zonePath }
            || string.IsNullOrEmpty(retiredQuest)
            || SpiralDB.QuestExists(QuestCodeAliases.Resolve(retiredQuest))
            || context.GetWizard() is not { } wizard
            || SetOffByADefeat(context)) {
            return false;
        }

        var world = WorldOf(retiredQuest);
        if (world is null) {
            return false;
        }

        if (AdvancedMode.TryGetNormal(zonePath, out var normal)) {
            zonePath = normal;
        }

        foreach (var instance in wizard.QuestBehavior.CurrentQuestInstances) {
            if (!string.Equals(WorldOf(instance.QuestName), world, StringComparison.OrdinalIgnoreCase)
                || SpiralDB.GetQuestByName(instance.QuestName)?.m_goals?.ToList() is not { Count: > 0 } goals) {
                continue;
            }

            var arrival = goals.FindIndex(g => g?.m_goalType == GOAL_TYPE.GOAL_TYPE_WAYPOINT && SameZone((string) g.m_destinationZone, zonePath));
            if (arrival < 0) {
                continue;
            }

            // From the "go to" step (the volume can be posted as the wizard appears, before that step is marked done)
            // up to the last defeat step after it.
            var lastFight = goals.FindLastIndex(g => g?.m_goalType is GOAL_TYPE.GOAL_TYPE_BOUNTY or GOAL_TYPE.GOAL_TYPE_BOUNTYCOLLECT);
            if (lastFight <= arrival) {
                continue;
            }

            var fighting = goals.Skip(arrival).Take(lastFight - arrival + 1)
                .Any(g => g is not null
                          && instance.GoalProgress.FirstOrDefault(p => p.GoalName == (string) g.m_goalName) is { } progress
                          && progress.DoesPlayerHaveGoal() && !progress.IsGoalCompleted());
            if (!fighting) {
                continue;
            }

            if (s_logged.TryAdd((retiredQuest, zonePath, instance.QuestName), 0)) {
                Logger.Information("Zone {0}: a trigger asks for quest {1}, which the server does not have; {2} stands in for it.",
                    Logger.Args(zonePath, retiredQuest, instance.QuestName));
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// A trigger standing in for an old quest still brings out what the old quest brought out, but never says the old
    /// quest's lines: they are the boss's speech from before the game rebuilt the quest. The live game never plays them
    /// (its triggers wait for the old quest too), and the new quest gives the boss its own lines on the "go to" and
    /// defeat steps (QuestFixes). Bastilla Gravewynd greeted the wizard with the old "So, you are the one who has been
    /// undoing my work! The Fire Elves were to remain cursed until Wizard City was in ruins!".
    /// </summary>
    public static ResultList WithoutRetiredLines(ResultList results, RequirementList requirements) {
        if (results?.m_results is not { Count: > 0 } list
            || !list.Any(r => r is ResActorDialog)
            || !NamesRetiredQuest(requirements)) {
            return results;
        }

        return new ResultList { m_results = list.Where(r => r is not ResActorDialog).ToList() };
    }

    private static bool NamesRetiredQuest(RequirementList requirements)
        => requirements?.m_requirements is { } list
           && list.Any(r => r switch {
               ReqHasQuest q => !q.m_applyNOT && IsRetired(q.m_questName),
               ReqHasGoal g => !g.m_applyNOT && IsRetired(g.m_questName),
               RequirementList nested => !nested.m_applyNOT && NamesRetiredQuest(nested),
               _ => false,
           });

    private static bool IsRetired(string quest)
        => !string.IsNullOrEmpty(quest) && !SpiralDB.QuestExists(QuestCodeAliases.Resolve(quest));

    // A trigger fired by a monster's defeat (Monster_Killed carries the monster's adjectives) or one that asks for it.
    private static bool SetOffByADefeat(IRequirementContext context)
        => context is Contexts.ZoneRequirementContext { EventAdjectives: not null }
           || AsksForADefeat(context.GetFullRequirementList());

    private static bool AsksForADefeat(RequirementList requirements)
        => requirements?.m_requirements is { } list
           && list.Any(r => r is ReqMonsterKilled || r is RequirementList nested && AsksForADefeat(nested));

    // "WC" of "WC-ST03-C01-005": a stand-in only comes from the same world, so an event quest (HO-Halloween_2013-...)
    // never turns into a story quest of the zone.
    private static string WorldOf(string quest) {
        var dash = quest?.IndexOf('-') ?? -1;

        return dash > 0 ? quest[..dash] : null;
    }

    private static bool SameZone(string a, string b)
        => !string.IsNullOrEmpty(a)
           && string.Equals(a.Replace('\\', '/').Trim('/'), b.Replace('\\', '/').Trim('/'), StringComparison.OrdinalIgnoreCase);

}
