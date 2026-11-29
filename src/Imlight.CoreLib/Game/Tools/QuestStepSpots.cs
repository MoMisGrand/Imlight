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
using System.Linq;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Madlibs;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Tools;

/// <summary>
/// Where a quest step happens, as exactly as the game's files say: the spot the game's quest arrow points at (poi.dat),
/// else where the NPC of a "talk to" step stands in its zone, else the step's zone. The Manager's step buttons (.tpstep)
/// teleport there.
/// </summary>
internal static class QuestStepSpots {

    internal sealed record Spot(string Zone, string Location, string How);

    /// <summary>A zone's placed objects (template ID and spot) and the text key of its name.</summary>
    internal sealed record ZoneInfo((ulong Template, Imcodec.Math.Vector3 Spot)[] Objects, string DisplayKey) {
        /// <summary>Templates the zone's spawners put on its paths (wisps in Krokotopia and later worlds come this way, not as
        /// placed objects). No spots: they move along the path.</summary>
        public ulong[] Spawned { get; init; } = [];
    }

    // Each zone's placed objects and name, read once.
    private static readonly ConcurrentDictionary<string, ZoneInfo> s_zones = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The spot of this step (1 is the quest's first step), or null when not even its zone is known.</summary>
    internal static Spot Find(QuestTemplate quest, int step) {
        var goals = quest?.m_goals ?? [];
        if (step < 1 || step > goals.Count || goals[step - 1] is not { } goal) {
            return null;
        }

        foreach (var (zone, spot) in Services.QuestArrowGoals.GetSpots(quest, goal)) {
            // A step that only asks to go to a zone has its arrow at the zone's origin (0,0,0), no place at all: the
            // Astral Plane of AR-PostEM-MAIN-001. Its zone's start is where to go.
            if (Services.QuestArrowGoals.IsAtOrigin(spot)) {
                continue;
            }

            if (TeleportZone(zone) is { Length: > 0 } known) {
                return new Spot(known, Location(spot), "where the game's quest arrow points");
            }
        }

        var stepZone = TeleportZone(goal is WaypointGoalTemplate { m_zoneTag.IsEmpty: false } waypoint
            ? (string) waypoint.m_zoneTag
            : (string) goal.m_destinationZone);

        if (goal is PersonaGoalTemplate persona && stepZone.Length > 0) {
            var npc = QuestMadlibs.SpeakerTemplateOf(persona.m_personaName, 0);
            var placed = ObjectsOf(stepZone).Where(o => o.Template == npc).Select(o => o.Spot).ToList();
            if (npc != 0 && placed.Count > 0) {
                return new Spot(stepZone, Location(placed[0]), "where that NPC stands");
            }
        }

        return stepZone.Length > 0 ? new Spot(stepZone, "Start", "the start of the step's zone") : null;
    }

    private static string TeleportZone(string zone)
        => string.IsNullOrWhiteSpace(zone) ? "" : AccessPassManager.GetContainedZoneName(zone.Trim()) ?? "";

    // A little to the side of the target, so you land next to an NPC or object rather than inside it.
    private static string Location(Imcodec.Math.Vector3 spot)
        => Util.GetCompactStringFromVector(new Imcodec.Math.Vector3(spot.X + 60, spot.Y, spot.Z + 10), new Imcodec.Math.Vector3(0, 0, 0));

    private static (ulong Template, Imcodec.Math.Vector3 Spot)[] ObjectsOf(string zone) => Zone(zone).Objects;

    // Each zone's spots of the things a "use" step clicks, by zone, quest and step.
    private static readonly ConcurrentDictionary<string, List<Imcodec.Math.Vector3>> s_usageSpots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Where the things this "use" step clicks stand in the zone (the four gems of "Get Some Bling" in the Hall of Champions),
    /// from the zone's placed objects the step names. The quest arrow points at one spot only, or none, for such a step.
    /// </summary>
    internal static List<Imcodec.Math.Vector3> UsageObjects(string zone, string questName, string goalName)
        => Usage(zone, questName, goalName, standIns: true);

    /// <summary>The spots of the step's own things only, never a stand-in (InteractQuestSelectComponent.StandInGoalsOf).</summary>
    internal static List<Imcodec.Math.Vector3> OwnUsageObjects(string zone, string questName, string goalName)
        => Usage(zone, questName, goalName, standIns: false);

    private static List<Imcodec.Math.Vector3> Usage(string zone, string questName, string goalName, bool standIns) {
        if (string.IsNullOrEmpty(zone) || string.IsNullOrEmpty(questName) || string.IsNullOrEmpty(goalName)) {
            return [];
        }

        return s_usageSpots.GetOrAdd($"{zone}|{questName}|{goalName}|{standIns}", _ => {
            try {
                var spots = new List<Imcodec.Math.Vector3>();
                foreach (var group in ObjectsOf(zone).GroupBy(o => o.Template)) {
                    if (CoreObjectFactory.GetCoreTemplate(group.Key) is not GameObjectTemplate template
                        || !Imlight.CoreLib.Game.Zone.Components.InteractQuestSelectComponent.UsageGoalsOf(template).Any(g =>
                            string.Equals(g.Quest, questName, StringComparison.OrdinalIgnoreCase)
                            && string.Equals((string) g.Goal?.m_goalName, goalName, StringComparison.Ordinal))) {
                        continue;
                    }

                    spots.AddRange(group.Select(o => o.Spot));
                }

                // Nothing of its own here: a thing that stands in for it, by the step's quest button picture (Sobaka's boat,
                // InteractQuestSelectComponent.StandInGoalsOf).
                if (standIns && spots.Count == 0
                    && Imlight.CoreLib.Game.Zone.Components.InteractQuestSelectComponent.PictureOf(questName, goalName) is { Length: > 0 } picture) {
                    foreach (var group in ObjectsOf(zone).GroupBy(o => o.Template)) {
                        if (CoreObjectFactory.GetCoreTemplate(group.Key) is GameObjectTemplate template
                            && string.Equals(Imlight.CoreLib.Game.Zone.Components.InteractQuestSelectComponent.PictureOf(template), picture, StringComparison.OrdinalIgnoreCase)) {
                            spots.AddRange(group.Select(o => o.Spot));
                        }
                    }
                }

                return spots;
            }
            catch (Exception) {
                return [];
            }
        });
    }

    /// <summary>Whether this zone's objects were read already (reading one is a file read the first time).</summary>
    internal static bool IsRead(string zone) => !string.IsNullOrEmpty(zone) && s_zones.ContainsKey(zone);

    /// <summary>A zone's placed objects and name key, read from its files once (empty when it can't be read).</summary>
    internal static ZoneInfo Zone(string zone) => s_zones.GetOrAdd(zone ?? "", name => {
        try {
            if (name.Length == 0 || !ResourceManager.TryLoadArchive(name, out var wad) || ResourceManager.OpenZoneData(wad)?.ToArray() is not { } data
                || !new BindSerializer().Deserialize<WizZoneData>(data, 1, out var zoneData)) {
                return new ZoneInfo([], "");
            }

            ulong[] spawned = [];
            try {
                if (wad.OpenFile("spawnData.xml")?.ToArray() is { } spawnBytes && new BindSerializer().Deserialize<SpawnManager>(spawnBytes, 1, out var spawnData)) {
                    spawned = [.. (spawnData?.m_spawners ?? []).Where(sp => sp is not null).SelectMany(sp => sp.m_spawnList ?? [])
                        .Where(i => i?.m_objectInfo is not null).Select(i => (ulong) i.m_objectInfo.m_templateID).Distinct()];
                }
            }
            catch (Exception ex) {
                Logger.Debug("Quest step spots: zone {0} spawn data could not be read: {1}", Logger.Args(name, ex.Message));
            }

            return new ZoneInfo(
                [.. (zoneData?.m_objectList ?? []).Where(o => o is not null).Select(o => ((ulong) o.m_templateID, o.m_location))],
                zoneData?.m_zoneDisplayName.ToString() ?? "") { Spawned = spawned };
        }
        catch (Exception ex) {
            Logger.Debug("Quest step spots: zone {0} could not be read: {1}", Logger.Args(name, ex.Message));

            return new ZoneInfo([], "");
        }
    });

}
