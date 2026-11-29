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
using System.IO;
using System.Linq;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Tools;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// Ultimus's map of the teleporters inside an area. A player knows that a pad on one side of Triton Avenue lands on the
/// Kraken isle and the pad there lands back on the street; Ultimus knows it two ways: from the area's own files (each
/// trigger that teleports to a spot in the same area, with the spot from the area's location list), and from what happened
/// to it (stood somewhere and was moved far within the same area in a moment). What it learned is kept in
/// logs/ultimus/pads.json, so it is not lost when the server restarts.
/// </summary>
internal static class UltimusPads {

    /// <param name="Click">
    /// The door or street teleporter stone to press there (its global id), 0 for a pad that is walked onto. A "To Teleporter
    /// Hub" stone or a "To Triton Avenue" door does nothing to a wizard who only stands by it: it has to be pressed, as a
    /// player presses X.
    /// </param>
    /// <param name="Reach">
    /// How far from (X, Y) the pad's trigger reaches, from the area's files (0 when not known): a wizard has to be further
    /// than this from it before walking in again fires it.
    /// </param>
    internal sealed record Pad(float X, float Y, float ToX, float ToY, string Name, bool Learned = false, ulong Click = 0, float Reach = 0);

    // A learned pad this near a pad of the area's files, landing this near the same spot, is that pad: where a bot stood
    // when it was moved, not where the pad is (TCO7, Triton Avenue 2026-11-16: a spot 500 beside the Tempest Nexus pad was
    // learned, and every bot walked to it and stood there, outside the pad's trigger, and never went to the Tempest Nexus).
    private const float SAME_PAD = 900f;
    private const float SAME_LANDING = 400f;

    // A learned "walk-on" pad near a door or stone and landing where that door lands is the door, pressed from a few steps
    // away (TCO7, Triton Avenue 2026-11-16: a spot 550 from the "To Triton Avenue" stone was learned as a pad onto the
    // stone's landing, and the TCO7 stood on it, stepping off and back, for an hour on the way to the Haunted Cave).
    private const float SAME_DOOR = 900f;

    private static bool SameAsDoor(string zonePath, Pad door, float x, float y, float toX, float toY)
        => Near(door.X, door.Y, x, y, SAME_DOOR) && Near(door.ToX, door.ToY, toX, toY, 800)
           && OverlayQuestPath.IslandOf(zonePath, door.X, door.Y) == OverlayQuestPath.IslandOf(zonePath, x, y);

    private static bool SameAsFiles(string zonePath, List<Pad> files, float x, float y, float toX, float toY)
        => files.Any(p => p.Click == 0 && Near(p.X, p.Y, x, y, Math.Max(SAME_PAD, p.Reach + 300)) && Near(p.ToX, p.ToY, toX, toY, SAME_LANDING)
                          && OverlayQuestPath.IslandOf(zonePath, p.X, p.Y) == OverlayQuestPath.IslandOf(zonePath, x, y));

    private const string PADS_FILE = "pads.json";

    private static readonly ConcurrentDictionary<string, List<Pad>> s_files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_lock = new();

    // Same-area doors seen standing in each area (clickable "To Triton Avenue" pads): a door has no trigger volume, so
    // the files alone don't show it.
    private static readonly ConcurrentDictionary<string, List<Pad>> s_doors = new(StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, List<Pad>> s_learned;

    /// <summary>Every teleporter of the area that lands in the same area: the area's own and the ones Ultimus learned.</summary>
    internal static List<Pad> In(string zonePath) {
        if (string.IsNullOrEmpty(zonePath)) {
            return [];
        }

        var pads = new List<Pad>(s_files.GetOrAdd(zonePath, FromFiles));
        if (s_doors.TryGetValue(zonePath, out var doors)) {
            pads.AddRange(doors);
        }

        lock (s_lock) {
            if (Learned().TryGetValue(zonePath, out var learned)) {
                // One it learned by being moved by a door or stone it knows now is that door or stone (which is pressed).
                // One beside a pad of the files that lands at the same spot is that pad, at its real place and reach.
                var files = s_files.GetOrAdd(zonePath, FromFiles);
                pads.AddRange(learned.Where(l => (doors is null || !doors.Any(d => SameAsDoor(zonePath, d, l.X, l.Y, l.ToX, l.ToY)))
                                                 && !SameAsFiles(zonePath, files, l.X, l.Y, l.ToX, l.ToY)));
            }
        }

        return pads;
    }

    /// <summary>
    /// Ultimus was moved from one spot to another far away in the same area in a moment: a teleporter it stepped on.
    /// True when this is a new one (and it is remembered).
    /// </summary>
    internal static bool Learn(string zonePath, float fromX, float fromY, float toX, float toY) {
        if (string.IsNullOrEmpty(zonePath)) {
            return false;
        }

        // A move to the area's very middle (0, 0) is the server placing him, not a pad: Jade Palace, 2026-11-19, a spot he
        // lands on after a lost fight was learned as "a teleporter to (0, 0)", and he stood on it again and again for a day.
        if (MathF.Abs(toX) < 1 && MathF.Abs(toY) < 1) {
            return false;
        }

        // A teleporter the files already know (its pad near where it stood, its landing near where it came out).
        if (SameAsFiles(zonePath, s_files.GetOrAdd(zonePath, FromFiles), fromX, fromY, toX, toY)) {
            return false;
        }

        // A door or street teleporter stone it pressed.
        if (s_doors.TryGetValue(zonePath, out var doors) && doors.Any(p => SameAsDoor(zonePath, p, fromX, fromY, toX, toY))) {
            return false;
        }

        lock (s_lock) {
            var all = Learned();
            if (!all.TryGetValue(zonePath, out var pads)) {
                all[zonePath] = pads = [];
            }

            if (pads.Any(p => Near(p.X, p.Y, fromX, fromY, 250) && Near(p.ToX, p.ToY, toX, toY, 400))) {
                return false;
            }

            pads.Add(new Pad(fromX, fromY, toX, toY, "a teleporter it found", Learned: true));
            Save(all);
        }

        // The area book shows it from now on (logs/ultimus/maps/<area>-book.txt).
        UltimusAreaBook.Save(zonePath);

        return true;
    }

    /// <summary>
    /// The teleporter to walk to from (x, y) for a step at (toX, toY) that walls and water cut off: the first pad of the
    /// shortest chain of pads (at most MOST_PADS) from this island to the step's island. Null when the step is on the same
    /// island, when the ground is unknown, or when no chain of known pads leads there.
    /// </summary>
    // The longest chain of pads looked through. Four was too few: Big Ben's tower is twenty floors joined end to end by
    // teleporting floors, then one more into Meowiarty's room, and with the boss more than four pads away Ultimus found
    // no way and stood still.
    internal const int MOST_PADS = 40;

    internal static Pad Toward(string zonePath, float x, float y, float toX, float toY, ICollection<Pad> skip = null, float z = float.NaN) {
        var from = OverlayQuestPath.IslandOf(zonePath, x, y);
        var goal = OverlayQuestPath.IslandOf(zonePath, toX, toY);
        if (from >= 0 && goal >= 0 && from == goal) {
            return null;
        }

        return from < 0 || goal < 0 ? NavToward(zonePath, x, y, z, toX, toY, skip) : IslandToward(zonePath, from, goal, x, y, skip) ?? NavToward(zonePath, x, y, z, toX, toY, skip);
    }

    // A first pad at least this far off (straight) is worth a look for a door or stone that lands much nearer it.
    private const float SHORTCUT_FROM = 6000f;

    /// <summary>
    /// The pad to walk to for a step at (toX, toY): the first pad of the way there (<see cref="Toward"/>), else a faster one
    /// (<see cref="Faster"/>). When that first pad is itself a long walk off on this ground, a door or stone here that lands
    /// much nearer it goes first, as a player takes the stones (The Tower Archives, "Portal Combat", 2026-11-21/22: the way
    /// to the step starts at the walk-on pad (9177, -7685), 41,000 from the area's door; the "To The Tower Archives" stones
    /// by the door (-18758, -13255) and in the north (29029, 27396), (7387, 18847) land at (2078, -573), a short walk from it,
    /// but no bot pressed them on its own, so TCO7 Garm walked the halls toward the pad for three hours and never got there,
    /// while Ra only got there when a stuck fix happened to send it to a stone).
    /// </summary>
    internal static Pad Way(string zonePath, float x, float y, float toX, float toY, ICollection<Pad> skip = null, float z = float.NaN) {
        var pad = Toward(zonePath, x, y, toX, toY, skip, z);
        if (pad is null) {
            return Faster(zonePath, x, y, toX, toY, skip);
        }

        if (UltimusPlanner.Far(x, y, pad.X, pad.Y) < SHORTCUT_FROM) {
            return pad;
        }

        return Faster(zonePath, x, y, pad.X, pad.Y, skip) is { } shortcut && !Equals(shortcut, pad) ? shortcut : pad;
    }

    private static Pad IslandToward(string zonePath, int from, int goal, float x, float y, ICollection<Pad> skip) {
        var pads = In(zonePath).Where(p => skip is null || !skip.Contains(p))
            .Select(p => (Pad: p, On: OverlayQuestPath.IslandOf(zonePath, p.X, p.Y), Lands: OverlayQuestPath.IslandOf(zonePath, p.ToX, p.ToY)))
            .Where(p => p.On >= 0 && p.Lands >= 0 && p.On != p.Lands)
            .ToList();

        // Island by island, the first pad taken to reach each.
        var firstPad = new Dictionary<int, Pad> { [from] = null };
        var frontier = new List<int> { from };
        for (var depth = 0; depth < MOST_PADS && frontier.Count > 0; depth++) {
            var next = new List<int>();
            foreach (var island in frontier) {
                foreach (var pad in pads.Where(p => p.On == island)
                             .OrderBy(p => island == from ? UltimusPlanner.Far(x, y, p.Pad.X, p.Pad.Y) : 0)) {
                    if (firstPad.ContainsKey(pad.Lands)) {
                        continue;
                    }

                    firstPad[pad.Lands] = firstPad[island] ?? pad.Pad;
                    if (pad.Lands == goal) {
                        return firstPad[goal];
                    }

                    next.Add(pad.Lands);
                }
            }

            frontier = next;
        }

        return null;
    }

    // The game's own walk map (zone.nav) split into the parts a wizard can walk between, one array per map: a part's
    // number for each point (-1 for a point with no links).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Imlight.CoreLib.Game.Zone.Core.ZoneNav.NavGraph, int[]> s_navParts = new();
    private const float NAV_SNAP = 600f;
    private const float NAV_FLOOR = 300f;

    private static int[] NavParts(Imlight.CoreLib.Game.Zone.Core.ZoneNav.NavGraph graph) {
        var part = new int[graph.Nodes.Length];
        Array.Fill(part, -1);
        var count = 0;
        for (var i = 0; i < part.Length; i++) {
            if (part[i] >= 0 || graph.Next[i].Length == 0) {
                continue;
            }

            var stack = new Stack<int>();
            stack.Push(i);
            part[i] = count;
            while (stack.Count > 0) {
                foreach (var n in graph.Next[stack.Pop()]) {
                    if (part[n] < 0) {
                        part[n] = count;
                        stack.Push(n);
                    }
                }
            }

            count++;
        }

        return part;
    }

    /// <summary>
    /// Which part of the game's walk map (x, y) is on: the nearest linked point, on its own floor when its height is
    /// known. -1 when the area has no walk map or no point is near.
    /// </summary>
    private static int NavPart(string zonePath, float x, float y, float z = float.NaN) {
        try {
            if (Imlight.CoreLib.Game.Zone.Core.ZoneNav.Graph(zonePath) is not { } graph) {
                return -1;
            }

            var parts = s_navParts.GetValue(graph, NavParts);
            var (best, bestFar) = (-1, NAV_SNAP);
            for (var i = 0; i < graph.Nodes.Length; i++) {
                var n = graph.Nodes[i];
                if (parts[i] < 0 || !float.IsFinite(n.X) || (float.IsFinite(z) && float.IsFinite(n.Z) && MathF.Abs(n.Z - z) > NAV_FLOOR)) {
                    continue;
                }

                var far = UltimusPlanner.Far(x, y, n.X, n.Y);
                if (far < bestFar) {
                    (best, bestFar) = (i, far);
                }
            }

            return best < 0 ? -1 : parts[best];
        }
        catch (Exception) {
            return -1;
        }
    }

    /// <summary>
    /// The same chain of pads, by the game's own walk map instead of our ground map: where our map splits one walkable
    /// ground in two (a ramp it reads as a wall), the walk map still joins it, and its parts are only joined by teleporters.
    /// The Tower Archives (Dragonspyre, "Portal Combat", 2026-11-20): the ramp from the low floor up to the Blue Tower's
    /// teleporter was walls on our map, so no pad led to the Blue Crystal and Ultimus went in and out for an hour.
    /// </summary>
    private static Pad NavToward(string zonePath, float x, float y, float z, float toX, float toY, ICollection<Pad> skip) {
        var from = NavPart(zonePath, x, y, z);
        var goal = NavPart(zonePath, toX, toY);
        if (from < 0 || goal < 0 || from == goal) {
            return null;
        }

        var pads = In(zonePath).Where(p => skip is null || !skip.Contains(p))
            .Select(p => (Pad: p, On: NavPart(zonePath, p.X, p.Y), Lands: NavPart(zonePath, p.ToX, p.ToY)))
            .Where(p => p.On >= 0 && p.Lands >= 0 && p.On != p.Lands)
            .ToList();

        var firstPad = new Dictionary<int, Pad> { [from] = null };
        var frontier = new List<int> { from };
        for (var depth = 0; depth < MOST_PADS && frontier.Count > 0; depth++) {
            var next = new List<int>();
            foreach (var part in frontier) {
                foreach (var pad in pads.Where(p => p.On == part).OrderBy(p => part == from ? UltimusPlanner.Far(x, y, p.Pad.X, p.Pad.Y) : 0)) {
                    if (firstPad.ContainsKey(pad.Lands)) {
                        continue;
                    }

                    firstPad[pad.Lands] = firstPad[part] ?? pad.Pad;
                    if (pad.Lands == goal) {
                        return firstPad[goal];
                    }

                    next.Add(pad.Lands);
                }
            }

            frontier = next;
        }

        return null;
    }

    /// <summary>
    /// A faster way by teleporter: the step can be walked to, but a pad on this ground lands so much nearer it that the walk
    /// to the pad plus the walk from its landing is well under the walk there (under 60%, and the walk is long). Null when
    /// walking is as good. Learned pads count too, so a shortcut one bot found is every bot's.
    /// </summary>
    internal static Pad Faster(string zonePath, float x, float y, float toX, float toY, ICollection<Pad> skip = null) {
        try {
            var here = OverlayQuestPath.IslandOf(zonePath, x, y);
            var pads = In(zonePath).Where(p => (skip is null || !skip.Contains(p)) && (here < 0 || OverlayQuestPath.IslandOf(zonePath, p.X, p.Y) == here)
                                               && UltimusPlanner.Far(p.ToX, p.ToY, toX, toY) < UltimusPlanner.Far(x, y, toX, toY) * 0.6f).ToList();
            if (pads.Count == 0) {
                return null;
            }

            var walk = OverlayQuestRoute.WalkLength(zonePath, x, y, toX, toY);
            if (walk < 1500) {
                return null;
            }

            var best = pads.Select(p => (Pad: p, Cost: OverlayQuestRoute.WalkLength(zonePath, x, y, p.X, p.Y) + 300
                                                    + OverlayQuestRoute.WalkLength(zonePath, p.ToX, p.ToY, toX, toY)))
                .MinBy(p => p.Cost);

            return best.Cost < walk * 0.6f ? best.Pad : null;
        }
        catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// Another way when stuck (a player who can't get through tries the teleporter instead): a pad on this island whose
    /// landing is nearer the step than where it stands, the nearest first. Null when there is none.
    /// </summary>
    internal static Pad Another(string zonePath, float x, float y, float toX, float toY, ICollection<Pad> skip) {
        var here = OverlayQuestPath.IslandOf(zonePath, x, y);
        var now = UltimusPlanner.Far(x, y, toX, toY);

        return In(zonePath)
            .Where(p => !skip.Contains(p) && (here < 0 || OverlayQuestPath.IslandOf(zonePath, p.X, p.Y) == here)
                        && UltimusPlanner.Far(p.ToX, p.ToY, toX, toY) < now - 300)
            .OrderBy(p => UltimusPlanner.Far(x, y, p.X, p.Y))
            .FirstOrDefault();
    }

    /// <summary>The nearest teleporter within <paramref name="most"/> on the ground the spot is on (null when none).</summary>
    internal static Pad Nearest(string zonePath, float x, float y, ICollection<Pad> skip, float most) {
        var here = OverlayQuestPath.IslandOf(zonePath, x, y);

        return In(zonePath)
            .Where(p => !skip.Contains(p) && (here < 0 || OverlayQuestPath.IslandOf(zonePath, p.X, p.Y) == here)
                        && UltimusPlanner.Far(x, y, p.X, p.Y) <= most)
            .OrderBy(p => UltimusPlanner.Far(x, y, p.X, p.Y))
            .FirstOrDefault();
    }

    /// <summary>
    /// The door or stone to press when a wizard at (x, y) is by the first pad of the way to (toX, toY) and that pad has to
    /// be pressed (null when the way has no such pad here). The same for Ultimus and the Quest Team.
    /// </summary>
    internal static Pad PressHere(string zonePath, float x, float y, float toX, float toY, ICollection<Pad> skip = null, float reach = 160f)
        => Way(zonePath, x, y, toX, toY, skip) is { Click: not 0 } pad && Near(x, y, pad.X, pad.Y, reach) ? pad : null;

    private static bool Near(float ax, float ay, float bx, float by, float most) => UltimusPlanner.Far(ax, ay, bx, by) <= most;

    /// <summary>
    /// The doors standing in a loaded area that lead to another spot of the same area: kept as its teleporters.
    /// </summary>
    internal static void NoteDoors(string zonePath, IEnumerable<MinimapIndex.Mark> live) {
        if (string.IsNullOrEmpty(zonePath) || live is null) {
            return;
        }

        try {
            var pads = new List<Pad>();
            foreach (var door in live.Where(m => m.Kind == MinimapIndex.DOOR && string.Equals(m.To?.Trim(), zonePath, StringComparison.OrdinalIgnoreCase))) {
                if (Landing(zonePath, door.ToLoc) is { } to
                    && !Near(door.Object.m_location.X, door.Object.m_location.Y, to.X, to.Y, 200)) {
                    pads.Add(new Pad(door.Object.m_location.X, door.Object.m_location.Y, to.X, to.Y, door.Name, Click: door.Object.m_globalID.Full));
                }
            }

            // The street teleporter stones ("To Teleporter Hub" and the hub's stones): each sends the wizard to its
            // partner stone in the same area, once pressed.
            foreach (var stone in live.Where(m => m.Kind == MinimapIndex.DOOR && m.Entity is not null)) {
                if (stone.Entity.GetComponentOfType<StreetTeleporterComponent>()?.PartnerSpot is { } lands
                    && !Near(stone.Object.m_location.X, stone.Object.m_location.Y, lands.X, lands.Y, 200)) {
                    pads.Add(new Pad(stone.Object.m_location.X, stone.Object.m_location.Y, lands.X, lands.Y, stone.Name, Click: stone.Object.m_globalID.Full));
                }
            }

            if (pads.Count > 0 || s_doors.ContainsKey(zonePath)) {
                s_doors[zonePath] = pads;
            }
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: the doors of {0} could not be read: {1}", Logger.Args(zonePath, ex.Message));
        }
    }

    // A teleport's landing: "x,y,z,yaw" as SpiralDB records most of them, else a named spot of the area.
    private static (float X, float Y)? Landing(string zonePath, string loc) {
        if (Coordinates(loc) is { } xy) {
            return xy;
        }

        return string.IsNullOrWhiteSpace(loc) || !Spots(zonePath).TryGetValue(loc.Trim(), out var spot) ? null : spot;
    }

    private static (float X, float Y)? Coordinates(string loc) {
        var parts = (loc ?? "").Split(',');
        return parts.Length >= 3
               && float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x)
               && float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y)
            ? (x, y) : null;
    }

    private static readonly ConcurrentDictionary<string, Dictionary<string, (float X, float Y)>> s_spots = new(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, (float X, float Y)> Spots(string zonePath) => s_spots.GetOrAdd(zonePath, zone => {
        try {
            if (!ResourceManager.TryLoadArchive(zone, out var wad)) {
                return [];
            }

            return (Read<WizZoneData>(ResourceManager.OpenZoneData(wad)?.ToArray())?.m_locationList ?? [])
                .Where(l => l is not null && !l.m_locName.IsEmpty)
                .GroupBy(l => l.m_locName.ToString(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (g.First().m_location.X, g.First().m_location.Y), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception) {
            return [];
        }
    });

    // ---- Teleporters whose landing nobody knows yet. ----

    /// <summary>A teleporter volume of the area whose landing no file or bot knows: walking into it shows where it goes.</summary>
    internal sealed record Untried(float X, float Y, string Name);

    private static readonly ConcurrentDictionary<string, List<Untried>> s_untried = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The nearest teleporter whose landing is not known yet, not one in <paramref name="skip"/>: on the ground (x, y) stands on,
    /// else on a ground the known teleporters reach from there (fewest teleporters first). The game's own copy of an area often
    /// leaves a teleporter's landing out (Big Ben's twenty teleporting floors: only the first five were known, so at the sixth
    /// floor Ultimus found no way on to Meowiarty and stood still). A player walks into it to see where it goes, and so does he;
    /// once it has moved him it is learned (<see cref="Learn"/>) and the way finder uses it. Ones named as a way out of the area
    /// or back (Exit, Hub, Out) come last, so he tries the way on first.
    /// </summary>
    internal static Untried NextUntried(string zonePath, float x, float y, ICollection<string> skip) {
        try {
            var here = OverlayQuestPath.IslandOf(zonePath, x, y);
            var known = In(zonePath);
            var untried = s_untried.GetOrAdd(zonePath, UntriedFromFiles)
                .Where(u => skip is null || !skip.Contains(u.Name))
                .Where(u => !known.Any(p => Near(p.X, p.Y, u.X, u.Y, UNTRIED_KNOWN)))
                .Select(u => (U: u, On: OverlayQuestPath.IslandOf(zonePath, u.X, u.Y)))
                .ToList();
            if (here < 0) {
                return untried.Select(u => u.U).OrderBy(u => BackWay(u.Name) ? 1 : 0).ThenBy(u => UltimusPlanner.Far(x, y, u.X, u.Y)).FirstOrDefault();
            }

            // The grounds known pads reach from here, fewest pads first (Big Ben: the floor's own teleporter up was learned,
            // so its next untried one is on the floor above, one pad away), each with where he lands on it.
            var hops = Reach(zonePath, x, y);

            return untried.Where(u => hops.ContainsKey(u.On))
                .OrderBy(u => BackWay(u.U.Name) ? 1 : 0)
                .ThenBy(u => hops[u.On].Hops)
                .ThenBy(u => UltimusPlanner.Far(hops[u.On].X, hops[u.On].Y, u.U.X, u.U.Y))
                .Select(u => u.U)
                .FirstOrDefault();
        }
        catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// The grounds (islands) the known teleporters reach from (x, y), each with how many teleporters it takes and where he
    /// lands on it (the ground he stands on: 0, at (x, y)). Empty when the area's ground is unknown.
    /// </summary>
    internal static Dictionary<int, (int Hops, float X, float Y)> Reach(string zonePath, float x, float y) {
        var here = OverlayQuestPath.IslandOf(zonePath, x, y);
        var hops = new Dictionary<int, (int Hops, float X, float Y)>();
        if (here < 0) {
            return hops;
        }

        hops[here] = (0, x, y);
        var pads = In(zonePath).Select(p => (Pad: p, On: OverlayQuestPath.IslandOf(zonePath, p.X, p.Y), Lands: OverlayQuestPath.IslandOf(zonePath, p.ToX, p.ToY)))
            .Where(p => p.On >= 0 && p.Lands >= 0 && p.On != p.Lands).ToList();
        var frontier = new List<int> { here };
        for (var depth = 1; depth <= MOST_PADS && frontier.Count > 0; depth++) {
            var next = new List<int>();
            foreach (var pad in pads.Where(p => frontier.Contains(p.On) && !hops.ContainsKey(p.Lands))) {
                if (hops.TryAdd(pad.Lands, (depth, pad.Pad.ToX, pad.Pad.ToY))) {
                    next.Add(pad.Lands);
                }
            }

            frontier = next;
        }

        return hops;
    }

    /// <summary>The teleporters of the area whose landing is not known yet (from the area's files, less the known ones).</summary>
    internal static List<Untried> UntriedIn(string zonePath) {
        try {
            var known = In(zonePath);
            return [.. s_untried.GetOrAdd(zonePath, UntriedFromFiles).Where(u => !known.Any(p => Near(p.X, p.Y, u.X, u.Y, UNTRIED_KNOWN)))];
        }
        catch (Exception) {
            return [];
        }
    }

    /// <summary>True while the teleporter is still unknown (not once it has moved him).</summary>
    internal static bool StillUntried(string zonePath, Untried pad, float x, float y) {
        try {
            return !In(zonePath).Any(p => Near(p.X, p.Y, pad.X, pad.Y, UNTRIED_KNOWN));
        }
        catch (Exception) {
            return false;
        }
    }

    // A known pad this near a volume is that volume (a wizard is moved where it stands inside the volume, not its middle).
    private const float UNTRIED_KNOWN = 700f;

    private static bool BackWay(string name)
        => name.Contains("Exit", StringComparison.OrdinalIgnoreCase) || name.Contains("Hub", StringComparison.OrdinalIgnoreCase)
           || name.Contains("Out", StringComparison.OrdinalIgnoreCase) || name.Contains("Back", StringComparison.OrdinalIgnoreCase);

    // Teleport triggers whose landing the files leave blank (no zone, no spot), and nothing recorded for them: their volumes.
    private static List<Untried> UntriedFromFiles(string zonePath) {
        var found = new List<Untried>();
        try {
            if (!ResourceManager.TryLoadArchive(zonePath, out var wad)) {
                return found;
            }

            var volumes = Read<WizZoneVolumes>(wad.OpenFile("volumes.xml")?.ToArray())?.m_volumes?.Where(v => v is not null).ToList() ?? [];
            var triggers = Read<WizZoneTriggers>(wad.OpenFile("triggers.xml")?.ToArray())?.m_triggers?.Where(t => t is not null).ToList() ?? [];
            var recorded = ZoneDataCollection.GetZoneData(zonePath)?.Teleports ?? [];
            foreach (var trigger in triggers) {
                string name = trigger.m_triggerName;
                if (trigger.m_fireEvents is null || recorded.Any(t => t?.TriggerName == name)
                    || trigger.m_results?.m_results?.OfType<ResTeleport>().FirstOrDefault() is not { } teleport
                    || !string.IsNullOrWhiteSpace(teleport.m_destinationZone) || !string.IsNullOrWhiteSpace(teleport.m_destinationLoc)) {
                    continue;
                }

                foreach (var fire in trigger.m_fireEvents.Select(e => e.ToString()).Where(e => !string.IsNullOrEmpty(e))) {
                    foreach (var volume in volumes.Where(v => v.m_enterEvents?.Any(e => (string) e == fire) == true
                                                              || "Enter_" + (string) v.m_volumeName == fire)) {
                        found.Add(new Untried(volume.m_locationX, volume.m_locationY, name ?? (string) volume.m_volumeName ?? "a teleporter"));
                    }
                }
            }
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: the untried teleporters of {0} could not be read: {1}", Logger.Args(zonePath, ex.Message));
        }

        return [.. found.DistinctBy(u => ((int) (u.X / 100), (int) (u.Y / 100)))];
    }

    // ---- The area's files: a trigger that teleports within the area, its volume, and the named spot it lands on. ----

    private static List<Pad> FromFiles(string zonePath) {
        var pads = new List<Pad>();
        try {
            if (!ResourceManager.TryLoadArchive(zonePath, out var wad)) {
                return pads;
            }

            var zoneData = Read<WizZoneData>(ResourceManager.OpenZoneData(wad)?.ToArray());
            var spots = (zoneData?.m_locationList ?? []).Where(l => l is not null && !l.m_locName.IsEmpty)
                .GroupBy(l => l.m_locName.ToString(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var volumes = Read<WizZoneVolumes>(wad.OpenFile("volumes.xml")?.ToArray())?.m_volumes?.Where(v => v is not null).ToList() ?? [];
            var triggers = Read<WizZoneTriggers>(wad.OpenFile("triggers.xml")?.ToArray())?.m_triggers?.Where(t => t is not null).ToList() ?? [];
            var recorded = ZoneDataCollection.GetZoneData(zonePath)?.Teleports ?? [];
            foreach (var trigger in triggers) {
                string name = trigger.m_triggerName;
                var teleport = recorded.FirstOrDefault(t => t?.TriggerName == name)?.Teleport
                               ?? trigger.m_results?.m_results?.OfType<ResTeleport>().FirstOrDefault();
                if (teleport is null || trigger.m_fireEvents is null) {
                    continue;
                }

                string zone = teleport.m_destinationZone;
                string loc = teleport.m_destinationLoc;
                if (string.IsNullOrWhiteSpace(loc) || !(string.IsNullOrWhiteSpace(zone) || string.Equals(zone.Trim(), zonePath, StringComparison.OrdinalIgnoreCase))) {
                    continue;
                }

                // The landing: a named spot of the area, or "x,y,z,yaw" (how SpiralDB records Triton Avenue's pads).
                (float X, float Y) landing;
                if (spots.TryGetValue(loc.Trim(), out var named)) {
                    landing = (named.m_location.X, named.m_location.Y);
                }
                else if (Coordinates(loc) is { } xy) {
                    landing = xy;
                }
                else {
                    continue;
                }

                foreach (var fire in trigger.m_fireEvents.Select(e => e.ToString()).Where(e => !string.IsNullOrEmpty(e))) {
                    foreach (var volume in volumes.Where(v => v.m_enterEvents?.Any(e => (string) e == fire) == true
                                                              || "Enter_" + (string) v.m_volumeName == fire)) {
                        if (!Near(volume.m_locationX, volume.m_locationY, landing.X, landing.Y, 200)) {
                            // A round trigger reaches its radius; a box one, to its corners.
                            var reach = volume.m_radius > 0 ? volume.m_radius
                                : MathF.Sqrt((volume.m_length * volume.m_length) + (volume.m_width * volume.m_width)) / 2;
                            pads.Add(new Pad(volume.m_locationX, volume.m_locationY, landing.X, landing.Y, name, Reach: reach));
                        }
                    }
                }
            }
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: the teleporters of {0} could not be read: {1}", Logger.Args(zonePath, ex.Message));
        }

        return [.. pads.DistinctBy(p => ((int) (p.X / 100), (int) (p.Y / 100), (int) (p.ToX / 100), (int) (p.ToY / 100)))];
    }

    internal static T Read<T>(byte[] data) where T : PropertyClass {
        if (data is null) {
            return null;
        }

        return new BindSerializer().Deserialize<T>(data, 1, out var result) ? result : null;
    }

    // ---- What Ultimus learned, kept between server starts. ----

    private static Dictionary<string, List<Pad>> Learned() {
        if (s_learned is not null) {
            return s_learned;
        }

        s_learned = new Dictionary<string, List<Pad>>(StringComparer.OrdinalIgnoreCase);
        try {
            var path = Path.Combine(UltimusWire.SharedFolder, PADS_FILE);
            if (File.Exists(path) && UltimusWire.Read<Dictionary<string, List<Pad>>>(File.ReadAllText(path)) is { } read) {
                foreach (var (zone, pads) in read) {
                    s_learned[zone] = [.. pads.Where(p => p is not null).Select(p => p with { Learned = true })];
                }
            }
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: {0} could not be read: {1}", Logger.Args(PADS_FILE, ex.Message));
        }

        return s_learned;
    }

    /// <summary>
    /// A learned teleporter that did not take him anywhere when walked into again and again: forgotten, so it is not
    /// picked as the way again (it was a spot the server moved him from, not a pad). True when one was forgotten.
    /// </summary>
    internal static bool Unlearn(string zonePath, Pad pad) {
        if (string.IsNullOrEmpty(zonePath) || pad is not { Learned: true }) {
            return false;
        }

        lock (s_lock) {
            var all = Learned();
            if (!all.TryGetValue(zonePath, out var pads)
                || pads.RemoveAll(p => Near(p.X, p.Y, pad.X, pad.Y, 250) && Near(p.ToX, p.ToY, pad.ToX, pad.ToY, 400)) == 0) {
                return false;
            }

            Save(all);
        }

        UltimusAreaBook.Save(zonePath);

        return true;
    }

    private static void Save(Dictionary<string, List<Pad>> all) {
        try {
            Directory.CreateDirectory(UltimusWire.SharedFolder);
            File.WriteAllText(Path.Combine(UltimusWire.SharedFolder, PADS_FILE), UltimusWire.Write(all));
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: {0} could not be written: {1}", Logger.Args(PADS_FILE, ex.Message));
        }
    }

}
