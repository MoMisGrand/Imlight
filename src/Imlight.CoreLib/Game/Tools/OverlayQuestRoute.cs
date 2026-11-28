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
using Imlight.CoreLib.Game.Zone.Core;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Madlibs;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Tools;

/// <summary>
/// The way to the quest picked in the Quest Tracker, for the Minimap only. The minimap's op "map" says which quest is
/// picked; the map it gets back has "route": where the quest's steps are in this area (the game's own quest-arrow
/// spots, the NPC to talk to, the creatures to defeat), or, when the steps are in another area, the door or teleporter
/// here that leads that way. Only reads; nothing is changed.
/// </summary>
internal static class OverlayQuestRoute {

    private const int MAX_TARGETS = 8;

    // The faded lines drawn to the other steps (besides the nearest), and the cache key the way finder keeps them under.
    private const int TRAILS = 3;
    private const ulong TRAIL_ID = 0x7E00000000000000UL;

    // The walk's length on the floor (straight distance when no walk is known), kept a few seconds.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (float Length, DateTime At)> s_walkLengths = new();

    internal static float WalkLength(string zonePath, float fromX, float fromY, float toX, float toY) {
        var key = $"{zonePath}|{(int) (fromX / 150)}|{(int) (fromY / 150)}|{(int) (toX / 50)}|{(int) (toY / 50)}";
        if (s_walkLengths.TryGetValue(key, out var known) && DateTime.UtcNow - known.At < TimeSpan.FromSeconds(15)) {
            return known.Length;
        }

        if (s_walkLengths.Count > 600) {
            s_walkLengths.Clear();
        }

        float length;
        try {
            var (ax, ay) = (fromX, fromY);
            length = 0;
            foreach (var (px, py) in OverlayQuestPath.Walk(0, zonePath, fromX, fromY, toX, toY, body: true)) {
                length += Far(ax, ay, px, py);
                (ax, ay) = (px, py);
            }

            // A walk that stops short (walls in the way) counts the rest at three times its straight distance.
            length += Far(ax, ay, toX, toY) * 3;
        }
        catch (Exception) {
            length = Far(fromX, fromY, toX, toY);
        }

        s_walkLengths[key] = (length, DateTime.UtcNow);

        return length;
    }

    /// <summary>The route of <paramref name="questName"/> for this wizard in zone actor <paramref name="zone"/>, or null when it isn't held.</summary>
    internal static JsonObject Build(Wizard wizard, IActorRef zone, string questName) {
        if (string.IsNullOrWhiteSpace(questName)) {
            return null;
        }

        var held = wizard.QuestBehavior?.CurrentQuestInstances?.FirstOrDefault(q => q is not null && string.Equals(q.QuestName, questName, StringComparison.OrdinalIgnoreCase));
        if (held is null || QuestTemplateCollection.GetQuestByName(held.QuestName) is not { } quest) {
            return null;
        }

        var here = wizard.Location;
        string zonePath = wizard.Zone ?? "";
        var live = MinimapIndex.In(zone);
        BotDoor.Side?.NoteDoors(zonePath, live);
        var targets = new List<(float X, float Y, string Name)>();
        var elsewhere = new List<string>();
        foreach (var progress in held.GoalProgress ?? []) {
            if (progress is null || !held.IsGoalActive(progress.GoalName)) {
                continue;
            }

            var goal = quest.m_goals?.FirstOrDefault(g => g is not null && (string) g.m_goalName == progress.GoalName);
            if (goal is null || goal.m_hideGoal) {
                continue;
            }

            var step = OverlayQuestTracker.GameStepText(goal, progress);
            var found = false;
            foreach (var (spotZone, spot) in QuestArrowGoals.GetSpots(quest, goal)) {
                if (OverlayQuestTracker.SameZone(spotZone, zonePath)) {
                    targets.Add((spot.X, spot.Y, step));
                    found = true;
                }
            }

            if (!found && goal is PersonaGoalTemplate persona) {
                var npc = QuestMadlibs.SpeakerTemplateOf(persona.m_personaName, 0);
                if (npc != 0 && live.FirstOrDefault(m => m.Template == npc) is { } standing) {
                    targets.Add((standing.Object.m_location.X, standing.Object.m_location.Y, step));
                    found = true;
                }
            }

            if (!found && goal is BountyGoalTemplate bounty) {
                var adjectives = (bounty.m_npcAdjectives ?? []).Select(a => (string) a).Where(a => !string.IsNullOrEmpty(a)).ToArray();
                if (adjectives.Length > 0) {
                    foreach (var mob in live.Where(m => m.Kind is MinimapIndex.MOB or MinimapIndex.BOSS
                                                        && (m.Adjectives.Any(a => adjectives.Contains(a, StringComparer.Ordinal)) || Quests.BountyStandIns.Counts(adjectives, m.Template)))
                                 .OrderBy(m => Far(here.X, here.Y, m.Object.m_location.X, m.Object.m_location.Y)).Take(3)) {
                        targets.Add((mob.Object.m_location.X, mob.Object.m_location.Y, step));
                        found = true;
                    }

                    // None up right now: the street area where they spawn.
                    if (!found && RouteMobs.SeekFor(zone, here.X, here.Y, adjectives) is { } area) {
                        var (ax, ay) = RouteMobs.Nearest(area, here.X, here.Y);
                        targets.Add((ax, ay, step));
                        found = true;
                    }
                }
            }

            var stepZone = OverlayQuestTracker.StepZone(goal);
            if (!found && stepZone.Length > 0 && !OverlayQuestTracker.SameZone(stepZone, zonePath)) {
                elsewhere.Add(stepZone);
            }
        }

        var route = new JsonObject {
            ["quest"] = held.QuestName,
            ["t"] = OverlayQuestTracker.English(quest.m_questTitle, held.QuestName),
            ["k"] = QuestStory.KindOf(quest),
        };

        // Nothing to do here: the way out toward the step's area, exit by exit (the tracker lists the areas; the minimap
        // draws the line to the exit here that starts it: a door, a walk-through zone exit, or the Spiral Door).
        if (targets.Count == 0 && elsewhere.Count > 0) {
            var exits = ExitsHere(zonePath, live, wizard);
            var spiralDoors = live.Where(m => m.Template == SPIRAL_DOOR).ToList();
            NoteDoor(zonePath, live);
            var hops = Way(zonePath, elsewhere[0], spiralDoors.Count > 0, exits.Select(e => e.To));
            route["to"] = ZoneNames.Shown(elsewhere[0]);
            if (hops.Count > 0) {
                var (next, world) = hops[0];
                if (world && spiralDoors.Count > 0) {
                    var door = spiralDoors.OrderBy(m => Far(here.X, here.Y, m.Object.m_location.X, m.Object.m_location.Y)).First();
                    targets.Add((door.Object.m_location.X, door.Object.m_location.Y, "Spiral Door"));
                }
                else {
                    var nextWorld = next.Split('/')[0];
                    var exit = exits.Where(e => OverlayQuestTracker.SameZone(next, e.To) || OverlayQuestTracker.SameZone(e.To, next))
                        .OrderBy(e => Far(here.X, here.Y, e.X, e.Y)).FirstOrDefault();
                    // No exit here goes there on record: one into that world, else the one toward the most places.
                    exit ??= exits.Where(e => string.Equals(e.To.Split('/')[0], nextWorld, StringComparison.OrdinalIgnoreCase)
                                              && !string.Equals(e.To.Split('/')[0], zonePath.Split('/')[0], StringComparison.OrdinalIgnoreCase))
                        .OrderBy(e => Far(here.X, here.Y, e.X, e.Y)).FirstOrDefault();
                    exit ??= exits.OrderByDescending(e => (s_arrivals ?? []).Contains(e.To) ? 1 : 0)
                        .ThenByDescending(e => Links().GetValueOrDefault(e.To)?.Count ?? 0)
                        .ThenBy(e => Far(here.X, here.Y, e.X, e.Y)).FirstOrDefault();
                    if (exit is not null) {
                        targets.Add((exit.X, exit.Y, "To " + ZoneNames.Shown(exit.To)));
                    }
                }
            }
        }

        // The nearest first by the real walk, not as the crow flies: of the nearest few in a line, the one with the shortest
        // walk on the floor.
        var distinct = targets.DistinctBy(t => ((int) (t.X / 50), (int) (t.Y / 50))).OrderBy(t => Far(here.X, here.Y, t.X, t.Y)).Take(MAX_TARGETS).ToList();
        var byWalk = distinct.Take(TRAILS + 2).OrderBy(t => WalkLength(zonePath, here.X, here.Y, t.X, t.Y)).Concat(distinct.Skip(TRAILS + 2)).ToList();
        var points = new JsonArray();
        foreach (var (x, y, name) in byWalk) {
            points.Add(new JsonObject { ["x"] = Round(x), ["y"] = Round(y), ["n"] = name.Length > 60 ? name[..60] : name });
        }

        route["points"] = points;

        // The line along the streets to the nearest one, the legal way (floor only, through the area's teleporters when the
        // step is cut off): a spot with a third number 1 is a teleporter, the line jumps from it to the next spot.
        if (points.Count > 0 && points[0] is JsonObject nearest) {
            var walk = new JsonArray();
            // Round the street's creature areas the step does not need (their walks by the step are left in).
            var (gx, gy) = ((int) nearest["x"], (int) nearest["y"]);
            // From the floor he stands on, to the exit's own floor (a deck over a hall is not the hall).
            foreach (var spot in OverlayQuestPath.Route(wizard.CharId, zonePath, here.X, here.Y, gx, gy, RouteMobs.Avoid(zone, gx, gy), here.Z, ExitZ(zonePath, gx, gy))) {
                walk.Add(spot.Pad ? new JsonArray(Round(spot.X), Round(spot.Y), 1) : new JsonArray(Round(spot.X), Round(spot.Y)));
            }

            route["path"] = walk;

            // The other steps' lines, drawn faded.
            var trails = new JsonArray();
            for (var i = 1; i < points.Count && i <= TRAILS; i++) {
                if (points[i] is not JsonObject other) {
                    continue;
                }

                var trail = new JsonArray();
                var (ox, oy) = ((int) other["x"], (int) other["y"]);
                foreach (var spot in OverlayQuestPath.Route(wizard.CharId ^ (TRAIL_ID + (ulong) i), zonePath, here.X, here.Y, ox, oy, fromZ: here.Z, toZ: ExitZ(zonePath, ox, oy))) {
                    trail.Add(spot.Pad ? new JsonArray(Round(spot.X), Round(spot.Y), 1) : new JsonArray(Round(spot.X), Round(spot.Y)));
                }

                trails.Add(trail);
            }

            if (trails.Count > 0) {
                route["trails"] = trails;
            }
        }

        return route;
    }

    // ---- The areas to go through: every area's doors and exits (SpiralDB's zone data), and the Spiral Door between
    // worlds (it stands where each world's travellers arrive), searched breadth first ----

    /// <summary>The Spiral Door's object (it takes you to any world's arrival area).</summary>
    internal const ulong SPIRAL_DOOR = 84113;

    private static Dictionary<string, HashSet<string>> s_links;
    private static HashSet<string> s_arrivals;
    private static readonly System.Threading.Lock s_lock = new();

    /// <summary>
    /// The areas after <paramref name="from"/> on the way to <paramref name="to"/>, the last being the step's area; World
    /// is true for a trip through the Spiral Door. <paramref name="exitsHere"/> are the areas this area's exits lead to
    /// (doors and walk-through exits, read from the zone itself). When the whole way isn't on record it still starts the
    /// right way: toward the step's world's arrival area, else toward this world's Spiral Door, then on from there.
    /// </summary>
    internal static List<(string Zone, bool World)> Way(string from, string to, bool spiralDoorHere, IEnumerable<string> exitsHere = null,
        bool storyOnly = false) {
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to)) {
            return [];
        }

        Links();
        var arrivals = s_arrivals ?? [];
        var extra = (exitsHere ?? []).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).ToList();
        var fromWorld = from.Split('/')[0];
        var toWorld = to.Split('/')[0];
        var otherWorld = !string.Equals(fromWorld, toWorld, StringComparison.OrdinalIgnoreCase);
        var toArrival = arrivals.FirstOrDefault(a => string.Equals(a.Split('/')[0], toWorld, StringComparison.OrdinalIgnoreCase));
        // Where the Spiral Door really sets a traveller down in that world (Wizard City's is The World Tree, not The Commons).
        toArrival = toArrival is null ? null : Landing(toArrival);
        var homeDoors = DoorZones().Where(a => string.Equals(a.Split('/')[0], fromWorld, StringComparison.OrdinalIgnoreCase)).ToList();
        // A server-played wizard on the story (Ultimus, the Quest Team) goes only through the story's worlds: never through
        // a side world (Aquila's Garden of Hesperides on the way to the Bazaar) or an event.
        var mode = storyOnly ? STORY : 0;

        // First never through an instance (a dungeon, a tower, a gauntlet's rooms) on the way; only when there is no
        // other way (the step is deep in a dungeon, past its first rooms) through instances too. Never through an event
        // or a gauntlet.
        foreach (var instances in new[] { false, true }) {
            // The whole way; else to the step's world's arrival area, then the step; else to this world's Spiral Door,
            // then through it to the step's world, then the step.
            if (Walk(from, to, spiralDoorHere, extra, instances, mode) is { } whole) {
                return whole;
            }

            if (otherWorld && toArrival is not null && Walk(from, toArrival, spiralDoorHere, extra, instances, mode) is { } toWorldFirst) {
                toWorldFirst.Add((to, false));

                return toWorldFirst;
            }

            if (otherWorld && toArrival is not null && !spiralDoorHere
                && homeDoors.Select(door => Walk(from, door, false, extra, instances, mode)).Where(w => w is { Count: > 0 }).MinBy(w => w.Count) is { } toDoor) {
                toDoor.Add((toArrival, true));
                toDoor.Add((to, false));

                return toDoor;
            }
        }

        // Nothing on record: through the Spiral Door to the step's world first, when it is another world, then the step.
        var hopsGuess = new List<(string, bool)>();
        if (otherWorld && toArrival is not null) {
            hopsGuess.Add((toArrival, true));
        }

        if (hopsGuess.Count == 0 || !OverlayQuestTracker.SameZone(to, hopsGuess[^1].Item1)) {
            hopsGuess.Add((to, false));
        }

        return hopsGuess;
    }

    // The areas from `from` to `goal` (excluded `from`), one step at a time toward the fewest areas left; null when no
    // way is on record.
    private const int STORY = 1;

    private static List<(string Zone, bool World)> Walk(string from, string goal, bool spiralDoorHere, List<string> extra, bool instances, int mode = 0) {
        if (OverlayQuestTracker.SameZone(goal, from)) {
            return [];
        }

        // 2: a gauntlet's own rooms are a way to its other rooms (SameGauntlet). Its own cache key, so ways worked out
        // before that rule are not reused after a live patch.
        var left = AreasLeft(goal, instances, mode | 2);
        var arrivals = s_arrivals ?? [];
        var hops = new List<(string, bool)>();
        var at = from;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { from };
        for (var guard = 0; guard < 60; guard++) {
            var first = hops.Count == 0;
            (string Zone, bool World, int Left) best = (null, false, int.MaxValue);
            void Consider(string next, bool world) {
                if (seen.Contains(next)) {
                    return;
                }

                // A house is never on the way (its door opens only for its owner, who has Home anyway), unless it is the
                // step's own area or an exit here the wizard may use (one into a house it owns).
                if (IsHouse(next) && !OverlayQuestTracker.SameZone(goal, next) && !(first && extra.Contains(next, StringComparer.OrdinalIgnoreCase))) {
                    return;
                }

                // No short cut through an event, a gauntlet or (first) an instance: only when it is the step's own area.
                if (!OverlayQuestTracker.SameZone(goal, next) && ((SideTrip(next, instances) && !(instances && SameGauntlet(next, goal)))
                                                                   || ((mode & STORY) != 0 && !OnStory(next)))) {
                    return;
                }

                var count = OverlayQuestTracker.SameZone(goal, next) ? 0 : left.GetValueOrDefault(next, int.MaxValue);
                if (count < best.Left) {
                    best = (next, world, count);
                }
            }

            foreach (var next in Links().GetValueOrDefault(at) ?? []) {
                Consider(next, false);
            }

            if (first) {
                foreach (var next in extra) {
                    Consider(next, false);
                }
            }

            // The Spiral Door goes to the other worlds only (its own world is not on its list), and sets a traveller down
            // where that world's door really stands.
            if (IsDoorZone(at) || (first && spiralDoorHere)) {
                foreach (var next in arrivals.Where(a => !SameWorld(a, at)).Select(Landing).Distinct(StringComparer.OrdinalIgnoreCase)) {
                    Consider(next, true);
                }
            }

            if (best.Zone is null) {
                return null;
            }

            hops.Add((best.Zone, best.World));
            if (best.Left == 0) {
                return hops;
            }

            seen.Add(best.Zone);
            at = best.Zone;
        }

        return null;
    }

    // --- Where the Spiral Door stands: each world's arrival area unless seen otherwise, Wizard City's Spiral Chamber,
    // and every area it has been seen in ----

    private static readonly string[] s_knownDoorZones = ["WizardCity/WC_Ravenwood_Teleporter"];

    // --- Where the Spiral Door sets a traveller down in each world: the world list's arrival area unless seen otherwise
    // (Wizard City's is The World Tree). Each trip through the door that lands somewhere else in the right world is noted,
    // so the way is planned from where it really goes ----

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_landings =
        new(StringComparer.OrdinalIgnoreCase) { ["WizardCity"] = "WizardCity/WC_Ravenwood_Teleporter" };

    /// <summary>Whether two areas are in the same world.</summary>
    internal static bool SameWorld(string a, string b)
        => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)
           && string.Equals(a.Trim().Split('/')[0], b.Trim().Split('/')[0], StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the Spiral Door to <paramref name="arrival"/>'s world really sets a traveller down.</summary>
    internal static string Landing(string arrival)
        => string.IsNullOrWhiteSpace(arrival) ? arrival
            : s_landings.TryGetValue(arrival.Trim().Split('/')[0], out var landing) ? landing : arrival.Trim();

    private static HashSet<string> Landings() {
        Links();
        return new HashSet<string>((s_arrivals ?? []).Select(Landing), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A trip through the Spiral Door from <paramref name="fromZone"/> landed in <paramref name="landedIn"/>: when that is
    /// another world, it is where that world's door sets travellers down (noted for every way planned from now on).
    /// Returns true when it is the world that was meant (<paramref name="meant"/>): the trip went right.
    /// </summary>
    internal static bool NoteSpiralLanding(string fromZone, string landedIn, string meant) {
        if (string.IsNullOrWhiteSpace(landedIn) || SameWorld(fromZone, landedIn) || IsHouse(landedIn) || EventArea(landedIn)) {
            return false;
        }

        var world = landedIn.Trim().Split('/')[0];
        var before = s_landings.TryGetValue(world, out var was) ? was : null;
        if (!string.Equals(before, landedIn.Trim(), StringComparison.OrdinalIgnoreCase)) {
            s_landings[world] = landedIn.Trim();
            s_left.Clear();
        }

        return SameWorld(meant, landedIn);
    }
    private static readonly string[] s_knownNoDoorZones = ["WizardCity/WC_Hub"];
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_doorSeen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a loaded area shows: whether the Spiral Door stands in it (only noted for an area with things in it).</summary>
    internal static void NoteDoor(string zonePath, List<MinimapIndex.Mark> live) {
        if (string.IsNullOrEmpty(zonePath) || live is null || live.Count == 0) {
            return;
        }

        var has = live.Any(m => m.Template == SPIRAL_DOOR);
        if (!s_doorSeen.TryGetValue(zonePath, out var before) || before != has) {
            s_doorSeen[zonePath] = has;
            s_left.Clear();
        }
    }

    // Areas that are a place of their own, never a way through: events (the Portal of Peril's gauntlets, holidays),
    // gauntlets, the Pet Derby, heroic dungeons, the Deckathalon. The game's world list (WorldHubZones.xml) names some
    // of them as a world's arrival area (MonthlyEvents/ME_Sinbad's gauntlet, Raids, Heroic_Dungeons, Battlegrounds, the
    // housing gauntlets): they are still never a way through and never a Spiral Door's area.
    private static readonly string[] s_sideTripStarts = ["MonthlyEvents/", "Holiday", "PetDerby", "Heroic_Dungeons", "Housing_Gauntlet", "Deckathalon",
        "Raids/", "Battlegrounds/"];

    /// <summary>
    /// The worlds of the main story (and Arcanum, its hub): a server-played wizard on the story goes through these only.
    /// </summary>
    internal static readonly HashSet<string> StoryWorlds = BotShared.MainWorlds.WithHub();

    /// <summary>Whether an area is in a main-story world and not an event, a gauntlet or a house.</summary>
    internal static bool OnStory(string zone) {
        if (string.IsNullOrWhiteSpace(zone)) {
            return false;
        }

        var z = zone.Trim();

        return StoryWorlds.Contains(z.Split('/')[0]) && !IsHouse(z) && !EventArea(z);
    }

    /// <summary>An event, a gauntlet, a raid, the Pet Derby: an area of its own, never on the way.</summary>
    internal static bool EventArea(string zone)
        => !string.IsNullOrWhiteSpace(zone) && s_sideTripStarts.Any(start => zone.TrimStart().StartsWith(start, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether an area is a side trip, never a way to somewhere else: an event, a gauntlet, and (unless
    /// <paramref name="instances"/>) any instance (a dungeon, a tower; "D" in the zone list). The arrival areas and the
    /// Spiral Chamber never are.
    /// </summary>
    internal static bool SideTrip(string zone, bool instances) {
        if (EventArea(zone)) {
            return true;
        }

        if (string.IsNullOrWhiteSpace(zone) || (s_arrivals ?? []).Contains(zone) || s_knownDoorZones.Contains(zone, StringComparer.OrdinalIgnoreCase)
            || s_landings.Values.Contains(zone, StringComparer.OrdinalIgnoreCase)) {
            return false;
        }

        if (s_sideTripStarts.Any(start => zone.StartsWith(start, StringComparison.OrdinalIgnoreCase))
            || zone.Contains("Gauntlet", StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        return !instances && InstanceZones().Contains(zone);
    }

    /// <summary>
    /// Whether two areas are rooms of the same gauntlet (a tower whose rooms are areas of their own, one teleporter to the
    /// next). A gauntlet is never a way to anywhere else, but its own rooms are the way to its last room: "The Art of War"
    /// asks for something in room 7 of Halina Warhawk's Tower (DS_Plaza_Gauntlet_7Room_Sub/DS_Plaza_Gauntlet_7Room_7),
    /// and Ultimus found "no way from Plaza of Conquests to Plaza of Conquests" (2026-11-21). Dragonspyre has 18 such towers.
    /// </summary>
    internal static bool SameGauntlet(string zone, string goal) {
        var a = GauntletOf(zone);

        return a.Length > 0 && string.Equals(a, GauntletOf(goal), StringComparison.OrdinalIgnoreCase);
    }

    // The gauntlet an area belongs to: its path up to the folder named for the gauntlet ("..._Gauntlet_7Room", with its
    // rooms' "_Sub" folder counted as the same), else "" (not a gauntlet, or an event's).
    private static string GauntletOf(string zone) {
        if (string.IsNullOrWhiteSpace(zone) || EventArea(zone)) {
            return "";
        }

        var parts = zone.Trim().Split('/');
        for (var i = 0; i < parts.Length; i++) {
            if (parts[i].Contains("Gauntlet", StringComparison.OrdinalIgnoreCase)) {
                var name = parts[i].EndsWith("_Sub", StringComparison.OrdinalIgnoreCase) ? parts[i][..^4] : parts[i];

                return string.Join('/', parts[..i].Append(name));
            }
        }

        return "";
    }

    private static HashSet<string> s_instanceZones;
    private static int s_instanceZonesFrom = -1;

    /// <summary>Whether an area is a dungeon (the zone list marks it as an instance).</summary>
    internal static bool IsDungeon(string zone) => !string.IsNullOrEmpty(zone) && InstanceZones().Contains(zone);

    // The zones the zone list marks as instances (read again when it changes).
    private static HashSet<string> InstanceZones() {
        var all = ZoneNames.All;
        lock (s_lock) {
            if (s_instanceZones is null || s_instanceZonesFrom != all.Count) {
                s_instanceZones = new HashSet<string>(all.Where(z => z.Type == "D").Select(z => z.Code), StringComparer.OrdinalIgnoreCase);
                s_instanceZonesFrom = all.Count;
            }

            return s_instanceZones;
        }
    }

    // A house's world gate is its owner's own (never counted as a Spiral Door anyone may use).
    private static bool IsDoorZone(string zone)
        => !IsHouse(zone) && !SideTrip(zone, true) && s_doorSeen.TryGetValue(zone, out var seen) ? seen
            : s_knownDoorZones.Contains(zone, StringComparer.OrdinalIgnoreCase)
              || ((s_arrivals ?? []).Contains(zone) && !s_knownNoDoorZones.Contains(zone, StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<string> DoorZones()
        => (s_arrivals ?? []).Concat(s_knownDoorZones).Concat(s_doorSeen.Where(p => p.Value).Select(p => p.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(IsDoorZone);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string Goal, bool Instances, int Mode), Dictionary<string, int>> s_left = new();

    // How many areas are left from each area to `goal` (searched backwards from it over the exits on record and the
    // Spiral Door between arrival areas).
    private static Dictionary<string, int> AreasLeft(string goal, bool instances, int mode = 0) => s_left.GetOrAdd((goal.ToLowerInvariant(), instances, mode), key => {
        var g = goal;
        var back = Backward();
        var landings = Landings();
        var left = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var waiting = new Queue<string>();
        foreach (var start in new[] { g, AccessPassManager.GetContainedZoneName(g) }.Where(z => !string.IsNullOrEmpty(z))) {
            if (left.TryAdd(start, 0)) {
                waiting.Enqueue(start);
            }
        }

        while (waiting.Count > 0 && left.Count < 20000) {
            var zone = waiting.Dequeue();
            var count = left[zone] + 1;
            // No way through a house (the step's own area aside): only its owner can go in.
            if ((IsHouse(zone) || (SideTrip(zone, instances) && !(instances && SameGauntlet(zone, g))) || ((mode & STORY) != 0 && !OnStory(zone)))
                && left[zone] > 0) {
                continue;
            }

            foreach (var before in back.GetValueOrDefault(zone) ?? []) {
                if (left.TryAdd(before, count)) {
                    waiting.Enqueue(before);
                }
            }

            // The Spiral Door brings you here from any area it stands in, in another world.
            if (landings.Contains(zone)) {
                foreach (var before in DoorZones().Where(d => !SameWorld(d, zone))) {
                    if (left.TryAdd(before, count)) {
                        waiting.Enqueue(before);
                    }
                }
            }
        }

        return left;
    });

    private static Dictionary<string, HashSet<string>> s_backward;

    private static Dictionary<string, HashSet<string>> Backward() {
        lock (s_lock) {
            if (s_backward is not null) {
                return s_backward;
            }
        }

        var back = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (zone, nexts) in Links()) {
            foreach (var next in nexts) {
                if (!back.TryGetValue(next, out var set)) {
                    back[next] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                set.Add(zone);
            }
        }

        lock (s_lock) {
            return s_backward ??= back;
        }
    }

    // ---- This area's exits: its doors (live) and its walk-through exits (the zone's own volumes and triggers, with
    // the destinations SpiralDB recorded for them, as the server's zones use them) ----

    /// <summary>
    /// An exit: where it is, where it goes, and for a walk-through exit how far its trigger reaches (0 for a door). Z is the
    /// height of the floor it is walked into on (NaN when not known), so a wizard on a deck above it knows to go down.
    /// </summary>
    internal sealed record Exit(float X, float Y, string To, float Reach = 0, float Z = float.NaN);

    /// <summary>
    /// How far the walk-through exit at (x, y) reaches from its middle (its trigger's radius, or half its longest side), or 0
    /// when none is there. A wizard must be farther out than this to walk into it again: the game only takes a wizard on
    /// when it walks in from outside.
    /// </summary>
    internal static float ExitReach(string zonePath, float x, float y) {
        if (string.IsNullOrEmpty(zonePath)) {
            return 0;
        }

        return s_walkExits.GetOrAdd(zonePath, WalkExits)
            .Where(e => MathF.Abs(e.X - x) < 80 && MathF.Abs(e.Y - y) < 80)
            .Select(e => e.Reach).DefaultIfEmpty(0).Max();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<Exit>> s_walkExits = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The exits in this area and where they go: the doors standing here and the walk-through exits.</summary>
    /// <remarks>
    /// A door into a house (an Olde Town apartment, a house with its own world gate) counts only for the wizard who owns that
    /// house: with no
    /// <paramref name="wizard"/> (the bots), never.
    /// </remarks>
    internal static List<Exit> ExitsHere(string zonePath, List<MinimapIndex.Mark> live, Wizard wizard = null) {
        var exits = new List<Exit>();
        foreach (var door in live.Where(m => m.Kind is MinimapIndex.DOOR or MinimapIndex.SIGIL && !string.IsNullOrEmpty(m.To))) {
            exits.Add(new Exit(door.Object.m_location.X, door.Object.m_location.Y, door.To.Trim(), Z: door.Object.m_location.Z));
        }

        if (!string.IsNullOrEmpty(zonePath)) {
            exits.AddRange(s_walkExits.GetOrAdd(zonePath, WalkExits));
        }

        return [.. exits.Where(e => !string.Equals(e.To, zonePath, StringComparison.OrdinalIgnoreCase)
                                    && (!IsHouse(e.To) || OwnsHouse(wizard, e.To)))];
    }

    /// <summary>Whether the area is in a house (a player's own place: an apartment, a castle, guild grounds).</summary>
    internal static bool IsHouse(string zonePath) => zonePath?.TrimStart().StartsWith("Housing_", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether the wizard owns the house the area is in (its house folder is the one of a house it holds).</summary>
    internal static bool OwnsHouse(Wizard wizard, string zonePath) {
        try {
            var folder = zonePath.Trim().Split('/')[0];

            return wizard?.HouseLots?.Any(h => h.Value != 0 && Housing.HouseTemplates.TryGet(h.Key, out var house)
                && string.Equals((house.LotZone ?? "").Split('/')[0], folder, StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch (Exception) {
            return false;
        }
    }

    private static List<Exit> WalkExits(string zonePath) {
        var exits = new List<Exit>();
        try {
            if (!ResourceManager.TryLoadArchive(zonePath, out var wad)) {
                return exits;
            }

            var volumes = Read<WizZoneVolumes>(wad.OpenFile("volumes.xml")?.ToArray())?.m_volumes?.Where(v => v is not null).ToList() ?? [];
            var triggers = Read<WizZoneTriggers>(wad.OpenFile("triggers.xml")?.ToArray())?.m_triggers?.Where(t => t is not null).ToList() ?? [];
            var recorded = ZoneDataCollection.GetZoneData(zonePath)?.Teleports ?? [];
            foreach (var trigger in triggers) {
                string name = trigger.m_triggerName;
                // A spiraldb-extra/ZoneObjects exit wins over the capture (the Dragonspyre Academy's Fire School doorway).
                string to = ZoneObjects.ExitZoneFor(zonePath, name)
                            ?? recorded.FirstOrDefault(t => t?.TriggerName == name)?.Teleport?.m_destinationZone;
                if (string.IsNullOrWhiteSpace(to)) {
                    to = trigger.m_results?.m_results?.OfType<ResTeleport>().Select(r => (string) r.m_destinationZone).FirstOrDefault(z => !string.IsNullOrWhiteSpace(z));
                }

                // The same doorway's second way while a wizard is on a quest step (a ZoneObjects exit with WhileOnQuest):
                // Unicorn Way's Arena door into the Archmastery tutorial arena. Only a wizard whose step is in that zone
                // plans a way there, and the door takes him there on that step.
                var onQuest = ZoneObjects.QuestExitZoneFor(zonePath, name);
                if (trigger.m_fireEvents is null || (string.IsNullOrWhiteSpace(to) && string.IsNullOrWhiteSpace(onQuest))) {
                    continue;
                }

                foreach (var fire in trigger.m_fireEvents.Select(e => e.ToString()).Where(e => !string.IsNullOrEmpty(e))) {
                    foreach (var volume in volumes.Where(v => v.m_enterEvents?.Any(e => (string) e == fire) == true
                                                              || "Enter_" + (string) v.m_volumeName == fire)) {
                        var reach = volume.m_radius > 0 ? volume.m_radius : MathF.Max(volume.m_length, volume.m_width) / 2;
                        foreach (var way in new[] { to, onQuest }.Where(w => !string.IsNullOrWhiteSpace(w))) {
                            exits.Add(OnItsFloor(zonePath, new Exit(volume.m_locationX, volume.m_locationY, way.Trim(), reach, volume.m_locationZ)));
                        }
                    }
                }
            }

            // A walk-in trip the ZoneObjects files add (EventTeleports on a volume's enter event).
            foreach (var trip in ZoneObjects.EventTeleportsFor(zonePath)) {
                foreach (var volume in volumes.Where(v => v.m_enterEvents?.Any(e => (string) e == trip.Event) == true
                                                          || "Enter_" + (string) v.m_volumeName == trip.Event)) {
                    var reach = volume.m_radius > 0 ? volume.m_radius : MathF.Max(volume.m_length, volume.m_width) / 2;
                    exits.Add(OnItsFloor(zonePath, new Exit(volume.m_locationX, volume.m_locationY, trip.Zone.Trim(), reach, volume.m_locationZ)));
                }
            }
        }
        catch (Exception ex) {
            Logger.Debug("Quest tracker: the exits of {0} could not be read: {1}", Logger.Args(zonePath, ex.Message));
        }

        return [.. exits.DistinctBy(e => ((int) (e.X / 100), (int) (e.Y / 100), e.To.ToLowerInvariant()))];
    }

    // A walk-through exit whose middle is not on a floor (under a deck, over a hall): moved to the floor spot inside it that is
    // nearest its middle, on the floor it is really walked into on. Its reach is then how far the trigger still reaches round
    // that spot, at that floor.
    private static Exit OnItsFloor(string zonePath, Exit exit) {
        if (float.IsNaN(exit.Z) || OverlayQuestPath.EntrySpot(zonePath, exit.X, exit.Y, exit.Z, exit.Reach) is not { } spot) {
            var floor = OverlayQuestPath.FloorAt(zonePath, exit.X, exit.Y, exit.Z);

            return float.IsNaN(exit.Z) ? exit : exit with { Z = float.IsNaN(floor) ? exit.Z : floor };
        }

        var level = MathF.Sqrt(MathF.Max(0, (exit.Reach * exit.Reach) - ((spot.Z - exit.Z) * (spot.Z - exit.Z))));
        var off = MathF.Sqrt(((spot.X - exit.X) * (spot.X - exit.X)) + ((spot.Y - exit.Y) * (spot.Y - exit.Y)));
        Logger.Debug("Quest tracker: the exit of {0} to {1} at ({2:0}, {3:0}, {4:0}) is walked into on the floor at ({5:0}, {6:0}, {7:0}).",
            Logger.Args(zonePath, exit.To, exit.X, exit.Y, exit.Z, spot.X, spot.Y, spot.Z));

        return exit with { X = spot.X, Y = spot.Y, Z = spot.Z, Reach = MathF.Max(60f, level - off) };
    }

    /// <summary>The height of the floor the exit at (x, y) is walked into on, or NaN when not known.</summary>
    internal static float ExitZ(string zonePath, float x, float y) {
        if (string.IsNullOrEmpty(zonePath)) {
            return float.NaN;
        }

        return s_walkExits.GetOrAdd(zonePath, WalkExits)
            .Where(e => MathF.Abs(e.X - x) < 80 && MathF.Abs(e.Y - y) < 80)
            .Select(e => e.Z).DefaultIfEmpty(float.NaN).First();
    }

    private static T Read<T>(byte[] data) where T : Imcodec.ObjectProperty.PropertyClass {
        if (data is null) {
            return null;
        }

        return new Imcodec.ObjectProperty.BindSerializer().Deserialize<T>(data, 1, out var result) ? result : null;
    }

    /// <summary>The way in words, for the Quest Tracker ("Ravenwood, Spiral Door to Grizzleheim, Savarstaad Pass").</summary>
    internal static JsonArray WayWords(string from, string to, bool spiralDoorHere, IEnumerable<string> exitsHere = null) {
        var words = new JsonArray();
        foreach (var (zone, world) in Way(from, to, spiralDoorHere, exitsHere).Take(12)) {
            var shown = ZoneNames.Shown(zone);
            words.Add(world ? $"Spiral Door to {WorldName(zone)}" + (string.Equals(shown, WorldName(zone), StringComparison.OrdinalIgnoreCase) ? "" : $" ({shown})") : shown);
        }

        return words;
    }

    private static string WorldName(string zone) => OverlayQuestTracker.WorldName(zone);

    // Whether the map holds the zone object files' exits (a map built before they were read gets them on its next use).
    private static bool s_exitLinksIn;

    private static Dictionary<string, HashSet<string>> Links() {
        lock (s_lock) {
            if (s_links is not null) {
                if (!s_exitLinksIn) {
                    // A fresh copy with the exits added, so a way being worked out right now keeps reading the old one.
                    var copy = s_links.ToDictionary(p => p.Key, p => new HashSet<string>(p.Value, StringComparer.OrdinalIgnoreCase),
                        StringComparer.OrdinalIgnoreCase);
                    AddExitLinks(copy);
                    s_links = copy;
                    s_exitLinksIn = true;
                    s_backward = null;
                    s_left.Clear();
                }

                return s_links;
            }
        }

        var links = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        try {
            foreach (var zone in SpiralDB.GetAllZoneData()) {
                if (string.IsNullOrEmpty(zone?.ZoneName)) {
                    continue;
                }

                foreach (var teleport in zone.Teleports ?? []) {
                    string to = teleport?.Teleport?.m_destinationZone;
                    if (string.IsNullOrWhiteSpace(to) || string.Equals(to, zone.ZoneName, StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    if (!links.TryGetValue(zone.ZoneName, out var set)) {
                        links[zone.ZoneName] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    }

                    set.Add(to.Trim());
                }
            }
        }
        catch (Exception ex) {
            Logger.Warning("Quest tracker: the areas' doors could not be read: {0}", Logger.Args(ex.Message));
        }

        AddExitLinks(links);

        var arrivals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try {
            foreach (var hub in WorldHubZones.All()) {
                // A house's or an event's "arrival" (the world list names them) has no Spiral Door anyone may use.
                string arrival = hub?.m_universeTPZone;
                if (!string.IsNullOrWhiteSpace(arrival) && !IsHouse(arrival) && !EventArea(arrival)) {
                    arrivals.Add(arrival.Trim());
                }
            }
        }
        catch (Exception ex) {
            Logger.Warning("Quest tracker: the worlds' arrival areas could not be read: {0}", Logger.Args(ex.Message));
        }

        lock (s_lock) {
            s_arrivals ??= arrivals;
            if (s_links is null) {
                s_links = links;
                s_exitLinksIn = true;
            }

            return s_links;
        }
    }

    // The ways the zone object files open (an exit into an area no zone record leads to, like the Archmastery arena).
    private static void AddExitLinks(Dictionary<string, HashSet<string>> links) {
        try {
            foreach (var (from, to) in ZoneObjects.ExitLinks()) {
                if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                if (!links.TryGetValue(from, out var set)) {
                    links[from] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                set.Add(to);
            }
        }
        catch (Exception ex) {
            Logger.Warning("Quest tracker: the zone object files' exits could not be read: {0}", Logger.Args(ex.Message));
        }
    }

    private static float Far(float x1, float y1, float x2, float y2) => MathF.Sqrt(((x2 - x1) * (x2 - x1)) + ((y2 - y1) * (y2 - y1)));

    private static int Round(float value) => float.IsFinite(value) ? (int) MathF.Round(value) : 0;

}
