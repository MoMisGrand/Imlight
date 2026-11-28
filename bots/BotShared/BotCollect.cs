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

namespace Imlight.CoreLib.Game.BotShared;

/// <summary>
/// What a server-played wizard (the Quest Team, Ultimus) already used for a quest step it collects for, one by one: each
/// wizard remembers the objects it used and the spots it finished for each step, so it goes on to the next one and never
/// back.
/// </summary>
internal static class BotCollect {

    /// <summary>Two spots this close are the same one (the quest arrow's spot and the object by it).</summary>
    private const float SAME_SPOT = 150f;

    private sealed class Step {
        public readonly HashSet<ulong> Objects = [];
        public readonly List<(float X, float Y)> Spots = [];
    }

    private static readonly ConcurrentDictionary<string, Step> s_steps = new(StringComparer.OrdinalIgnoreCase);

    private static string Key(ulong charId, string quest, string goal) => $"{charId}|{quest}|{goal}";

    private static Step Of(ulong charId, string quest, string goal) => s_steps.GetOrAdd(Key(charId, quest, goal), _ => new Step());

    /// <summary>The wizard used <paramref name="objectId"/> at (x, y) for this step.</summary>
    internal static void Used(ulong charId, string quest, string goal, ulong objectId, float x, float y) {
        BotPuzzle.Clicked(charId, quest, goal, x, y);
        var step = Of(charId, quest, goal);
        lock (step) {
            step.Objects.Add(objectId);
            if (!step.Spots.Any(s => Far(s.X, s.Y, x, y) < SAME_SPOT)) {
                step.Spots.Add((x, y));
            }
        }
    }

    /// <summary>Nothing more for the wizard to use at (x, y) for this step: it goes on to the next spot.</summary>
    internal static void SpotDone(ulong charId, string quest, string goal, float x, float y) {
        var step = Of(charId, quest, goal);
        lock (step) {
            if (!step.Spots.Any(s => Far(s.X, s.Y, x, y) < SAME_SPOT)) {
                step.Spots.Add((x, y));
            }
        }
    }

    /// <summary>The spots of a step start over; the things already used stay used.</summary>
    internal static void ResetSpots(ulong charId, string quest, string goal) {
        if (!s_steps.TryGetValue(Key(charId, quest, goal), out var step)) {
            return;
        }

        lock (step) {
            step.Spots.Clear();
        }
    }

    /// <summary>Whether the wizard already used this object for this step.</summary>
    internal static bool HasUsed(ulong charId, string quest, string goal, ulong objectId) {
        if (!s_steps.TryGetValue(Key(charId, quest, goal), out var step)) {
            return false;
        }

        lock (step) {
            return step.Objects.Contains(objectId);
        }
    }

    /// <summary>Whether the wizard is done with the spot at (x, y) for this step.</summary>
    internal static bool HasDone(ulong charId, string quest, string goal, float x, float y) {
        if (!s_steps.TryGetValue(Key(charId, quest, goal), out var step)) {
            return false;
        }

        lock (step) {
            return step.Spots.Any(s => Far(s.X, s.Y, x, y) < SAME_SPOT);
        }
    }

    /// <summary>
    /// The quest arrow's spots for a step, best first: ones some wizard in <paramref name="holders"/> still has to do,
    /// nearest first, with spots that have creatures close by after the free ones (no battle in the way when it can be
    /// helped). When every spot is done by all, the nearest again (the step still wants more).
    /// </summary>
    internal static List<(float X, float Y)> Order(IReadOnlyList<(float X, float Y)> spots, IReadOnlyList<ulong> holders, string quest, string goal,
        float fromX, float fromY, IReadOnlyList<(float X, float Y)> creatures) {
        bool Guarded((float X, float Y) s) => creatures.Any(c => Far(c.X, c.Y, s.X, s.Y) < 450);
        var open = spots.Where(s => holders.Any(h => !HasDone(h, quest, goal, s.X, s.Y))).ToList();
        if (open.Count == 0 && spots.Count > 1) {
            // Every spot done and the step still wants more: a spot was written off by mistake (or before the things there
            // came back), so the spots start over; what was already used stays used (the Calling of 7, 2026-11-20, Katzenstein's
            // Lab's crates).
            foreach (var holder in holders) {
                ResetSpots(holder, quest, goal);
            }

            open = [.. spots];
        }

        var pool = open.Count > 0 ? open : spots.ToList();

        return [.. pool.OrderBy(s => Far(fromX, fromY, s.X, s.Y) + (Guarded(s) ? 3000 : 0))];
    }

    /// <summary>The spots a wizard is done with, per "quest|goal" (objects get new ids after a restart, spots do not).</summary>
    internal static Dictionary<string, List<float[]>> Spots(ulong charId) {
        var prefix = charId + "|";
        var result = new Dictionary<string, List<float[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, step) in s_steps.Where(s => s.Key.StartsWith(prefix, StringComparison.Ordinal))) {
            lock (step) {
                if (step.Spots.Count > 0) {
                    result[key[prefix.Length..]] = [.. step.Spots.Select(s => new[] { s.X, s.Y })];
                }
            }
        }

        return result;
    }

    /// <summary>Puts back the spots saved with <see cref="Spots"/>.</summary>
    internal static void RestoreSpots(ulong charId, IReadOnlyDictionary<string, List<float[]>> spots) {
        foreach (var (questGoal, list) in spots ?? new Dictionary<string, List<float[]>>()) {
            var cut = questGoal.IndexOf('|');
            if (cut <= 0) {
                continue;
            }

            foreach (var spot in list.Where(s => s is { Length: 2 })) {
                SpotDone(charId, questGoal[..cut], questGoal[(cut + 1)..], spot[0], spot[1]);
            }
        }
    }

    /// <summary>Forgets what a wizard used for one step, so it is tried again (its guards were beaten, BotUseGuards).</summary>
    internal static void ForgetStep(ulong charId, string quest, string goal) => s_steps.TryRemove(Key(charId, quest, goal), out _);

    /// <summary>Forgets a wizard's steps (a restart makes new wizards).</summary>
    internal static void Forget(ulong charId) {
        foreach (var key in s_steps.Keys.Where(k => k.StartsWith(charId + "|", StringComparison.Ordinal)).ToList()) {
            s_steps.TryRemove(key, out _);
        }
    }

    private static float Far(float x1, float y1, float x2, float y2) => MathF.Sqrt(((x2 - x1) * (x2 - x1)) + ((y2 - y1) * (y2 - y1)));

}
