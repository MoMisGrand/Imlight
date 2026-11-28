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
using System.IO;
using System.Linq;
using System.Text.Json;
using Imlight.Common;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// What Ultimus did each time it was flagged ABNORMAL for being stuck, and what got it free. A flag is kept by its street
/// and its spot (and the step it was last on); a flag at the same or a nearby spot is the same flag. The next time, the fix
/// that worked there is tried first; when none has worked yet, a fix not tried there before; a fix is never tried twice at
/// one flag until every other one was. Kept in logs/ultimus/abnormal-fixes.json, so it is not lost when the server restarts
/// or updates.
/// </summary>
internal static class UltimusFixes {

    // The fixes, in the order they are tried when nothing is known yet: the cheapest first.
    internal const string ASIDE = "step aside";
    internal const string OTHER_WAY = "another way (a teleporter or a new route)";
    internal const string HOP = "hop to a clear spot by its goal (line of sight)";
    internal const string AWAY = "walk well away and come back another way";
    internal const string START = "press the Commons button and walk back from there";
    internal const string GO = "have Ahziael take it to the area of its step";
    // Every move fix was tried: he flags the spot for Niduus and starts the round again. He never has a step finished for
    // him.
    internal const string FLAG = "flag it for Niduus and try every fix again";

    // No hop and no being sent to his step's area; START is the Commons button a player presses.
    internal static readonly string[] Order = [ASIDE, OTHER_WAY, AWAY, START, FLAG];

    // A flag this near another one is the same flag, whatever step it was on.
    private const float ADJACENT = 600f;

    private const string FILE = "abnormal-fixes.json";
    private const int MOST = 500;

    internal sealed class Flag {
        public string Zone { get; set; } = "";
        public float X { get; set; }
        public float Y { get; set; }
        public string Step { get; set; } = "";
        public int Times { get; set; }
        public List<string> Tried { get; set; } = [];
        public string Worked { get; set; } = "";
        public DateTime Last { get; set; }
        // The kind of situation it was (BotLessons), and whether its last fix is still being tried.
        public string Situation { get; set; } = "";
        public bool Open { get; set; }
        // Why the fix now was picked, when a lesson from situations like it picked it (not kept).
        [System.Text.Json.Serialization.JsonIgnore] public string Lesson { get; set; } = "";
    }

    private static readonly object s_lock = new();
    // Kept per seat (Ultimus and each TCO7 member has its own; UltimusSeat).
    private static readonly SeatLocal<List<Flag>> s_flagsSeat = new();
    private static List<Flag> s_flags { get => s_flagsSeat.Value; set => s_flagsSeat.Value = value; }

    /// <summary>
    /// A flag at this spot for this step: written down (or counted again), and the fix to make now. <paramref name="skip"/>:
    /// fixes that can't be made here (going back to the start while standing on it). The flag is returned to say how
    /// many times it came up.
    /// </summary>
    internal static (string Fix, Flag Flag) Next(string zone, float x, float y, string step, ICollection<string> skip = null,
        BotShared.BotLessons.Situation situation = null, string prefer = null, string preferLine = null) {
        lock (s_lock) {
            var all = Flags();
            var flag = all.Where(f => string.Equals(f.Zone, zone, StringComparison.OrdinalIgnoreCase) && Far(f.X, f.Y, x, y) <= ADJACENT)
                .OrderByDescending(f => f.Step == (step ?? "")).ThenBy(f => Far(f.X, f.Y, x, y)).FirstOrDefault();
            if (flag is null) {
                all.Add(flag = new Flag { Zone = zone ?? "", X = x, Y = y, Step = step ?? "" });
                if (all.Count > MOST) {
                    all.Remove(all.OrderBy(f => f.Last).First());
                }
            }

            flag.Times++;
            flag.Last = DateTime.UtcNow;
            flag.Step = step ?? "";
            flag.Lesson = "";

            // Stuck again while its last fix was still being tried: that fix failed, here and for situations like it.
            if (flag.Open && flag.Tried.Count > 0 && flag.Tried[^1] != FLAG) {
                BotShared.BotLessons.Learn(BotShared.BotLessons.Situation.FromKey(flag.Situation) ?? situation, flag.Tried[^1], false, null);
            }

            flag.Open = true;
            if (situation is not null) {
                flag.Situation = situation.Key;
            }

            // What worked here before, once; then what was not tried yet; then, all tried, round again from the start.
            var allowed = Order.Where(f => skip is null || !skip.Contains(f)).ToList();
            string fix;
            if (flag.Worked.Length > 0 && allowed.Contains(flag.Worked) && flag.Tried.LastOrDefault() != flag.Worked) {
                fix = flag.Worked;
            }
            // Nothing worked at this spot yet, but the watchdog book knows what got a bot going by it (BotWatchdogBook).
            else if (flag.Worked.Length == 0 && prefer is { Length: > 0 } && prefer != FLAG && allowed.Contains(prefer) && !flag.Tried.Contains(prefer)) {
                fix = prefer;
                flag.Lesson = preferLine ?? "";
            }
            // Nothing worked here for him, but another bot got free at this very spot: its fix first. Mythis got out of a
            // Tower Archives dead end at (6883, -1015) by "another way" at 06:38 on 2026-11-22; Kitharas Shade, stuck at the
            // same spot at 09:49, found nothing written there, pressed the Commons button, and walked back into it, over and
            // over for 2.5 hours.
            else if (flag.Worked.Length == 0 && OtherSeatFix(zone, x, y, allowed, flag.Tried) is { } theirs) {
                fix = theirs.Fix;
                flag.Lesson = $"{theirs.Who} got free at this spot with \"{theirs.Fix}\"";
            }
            // Nothing known at this spot: what worked most in situations like it, anywhere (BotLessons).
            else if (flag.Worked.Length == 0 && BotShared.BotLessons.Best(situation, allowed.Where(f => f != FLAG).ToList(), flag.Tried, out var line) is { } learned) {
                fix = learned;
                flag.Lesson = line;
            }
            else if (allowed.FirstOrDefault(f => !flag.Tried.Contains(f)) is { } fresh) {
                fix = fresh;
            }
            else {
                flag.Tried.Clear();
                fix = allowed.FirstOrDefault(f => f != FLAG) ?? FLAG;
            }

            flag.Tried.Add(fix);
            Save();

            return (fix, flag);
        }
    }

    // Other seats' stuck books, read at most once a minute (seat key -> its flags with a fix that worked).
    private static readonly Dictionary<string, List<Flag>> s_others = new(StringComparer.Ordinal);
    private static DateTime s_othersRead = DateTime.MinValue;

    /// <summary>
    /// A fix that freed another bot (Ultimus, TCO7, Kitharas; not the scouts, whose moves are not a player's) within
    /// <see cref="ADJACENT"/> of this spot, that this bot may make and has not tried here yet: the one that worked for the
    /// most bots there. Null when none.
    /// </summary>
    private static (string Fix, string Who)? OtherSeatFix(string zone, float x, float y, List<string> allowed, List<string> tried) {
        var me = UltimusSeat.Current;
        if (DateTime.UtcNow - s_othersRead > TimeSpan.FromMinutes(1)) {
            s_othersRead = DateTime.UtcNow;
            s_others.Clear();
            foreach (var seat in UltimusSeat.All.Where(s => s != UltimusSeat.Zoom && s != UltimusSeat.Savitar && s != UltimusSeat.TrueForm)) {
                try {
                    var path = Path.Combine(seat.Folder, FILE);
                    if (File.Exists(path) && JsonSerializer.Deserialize<List<Flag>>(File.ReadAllText(path)) is { } read) {
                        s_others[seat.Key] = [.. read.Where(f => f is not null && !string.IsNullOrEmpty(f.Zone) && !string.IsNullOrEmpty(f.Worked))];
                    }
                }
                catch (Exception) {
                    // A book being written right now is read again next minute.
                }
            }
        }

        var found = s_others.Where(o => o.Key != me.Key)
            .SelectMany(o => o.Value.Select(f => (Seat: o.Key, Flag: f)))
            .Where(o => string.Equals(o.Flag.Zone, zone, StringComparison.OrdinalIgnoreCase) && Far(o.Flag.X, o.Flag.Y, x, y) <= ADJACENT
                        && o.Flag.Worked != FLAG && allowed.Contains(o.Flag.Worked) && !tried.Contains(o.Flag.Worked))
            .GroupBy(o => o.Flag.Worked)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Min(o => Far(o.Flag.X, o.Flag.Y, x, y)))
            .FirstOrDefault();

        return found is null ? null : (found.Key, UltimusSeat.ByKey(found.First().Seat)?.Name ?? found.First().Seat);
    }

    /// <summary>
    /// Whether every move fix he can make here was already tried at this spot and none is known to work there: his own moves
    /// are used up, so it is a roadblock his AI may think about (BotDataFirst). Nothing is written.
    /// </summary>
    internal static bool UsedUp(string zone, float x, float y, ICollection<string> skip = null) {
        lock (s_lock) {
            var flag = Flags().Where(f => string.Equals(f.Zone, zone, StringComparison.OrdinalIgnoreCase) && Far(f.X, f.Y, x, y) <= ADJACENT)
                .OrderBy(f => Far(f.X, f.Y, x, y)).FirstOrDefault();
            if (flag is null || flag.Worked.Length > 0) {
                return false;
            }

            var moves = Order.Where(f => f != FLAG && (skip is null || !skip.Contains(f))).ToList();
            return flag.Tried.Contains(FLAG) || moves.All(flag.Tried.Contains);
        }
    }

    /// <summary>It got free after <paramref name="flag"/>'s last fix: that fix is what works there.</summary>
    internal static void Worked(Flag flag) {
        // Flagging moves nothing, so it is never what freed him.
        if (flag is null || flag.Tried.Count == 0 || flag.Tried[^1] == FLAG) {
            return;
        }

        lock (s_lock) {
            flag.Worked = flag.Tried[^1];
            flag.Open = false;
            Save();
        }

        // And for the kind of situation it was, so it is tried first in places like it in every world.
        BotShared.BotLessons.Learn(BotShared.BotLessons.Situation.FromKey(flag.Situation), flag.Worked, true,
            Imlight.CoreLib.Game.World.ZoneNames.Shown(flag.Zone));
    }

    /// <summary>How many flags are known and how many have a fix that worked (for the log).</summary>
    internal static (int Flags, int Fixed) Count() {
        lock (s_lock) {
            return (Flags().Count, Flags().Count(f => f.Worked.Length > 0));
        }
    }

    private static List<Flag> Flags() {
        if (s_flags is not null) {
            return s_flags;
        }

        s_flags = [];
        try {
            var path = Path.Combine(UltimusWire.Folder, FILE);
            if (File.Exists(path) && JsonSerializer.Deserialize<List<Flag>>(File.ReadAllText(path)) is { } read) {
                s_flags = [.. read.Where(f => f is not null).Select(f => {
                    f.Tried ??= [];
                    f.Worked ??= "";
                    f.Step ??= "";
                    f.Zone ??= "";
                    f.Situation ??= "";
                    return f;
                })];
            }
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: {0} could not be read: {1}", Logger.Args(FILE, ex.Message));
        }

        // The fixes Ultimus proved, shipped with Imlight (spiraldb-extra/Routes/proven-fixes.json): a new Ultimus knows them
        // from the start, as long as his own book has nothing at that spot.
        try {
            var shipped = Path.Combine(WizardData.SpiralDB.ExtraPath, "Routes", "proven-fixes.json");
            if (File.Exists(shipped) && JsonSerializer.Deserialize<List<Flag>>(File.ReadAllText(shipped)) is { } known) {
                foreach (var f in known.Where(f => f is not null && !string.IsNullOrEmpty(f.Zone) && Order.Contains(f.Worked))) {
                    if (!s_flags.Any(o => string.Equals(o.Zone, f.Zone, StringComparison.OrdinalIgnoreCase) && Far(o.X, o.Y, f.X, f.Y) <= ADJACENT)) {
                        s_flags.Add(new Flag { Zone = f.Zone, X = f.X, Y = f.Y, Step = "", Worked = f.Worked, Last = f.Last });
                    }
                }
            }
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: the shipped proven fixes could not be read: {0}", Logger.Args(ex.Message));
        }

        return s_flags;
    }

    private static void Save() {
        try {
            Directory.CreateDirectory(UltimusWire.Folder);
            var path = Path.Combine(UltimusWire.Folder, FILE);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(Flags(), new JsonSerializerOptions { WriteIndented = true }));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: {0} could not be written: {1}", Logger.Args(FILE, ex.Message));
        }
    }

    private static float Far(float ax, float ay, float bx, float by) => MathF.Sqrt(((ax - bx) * (ax - bx)) + ((ay - by) * (ay - by)));

}
