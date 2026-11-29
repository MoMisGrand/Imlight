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
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Tools;
using Imlight.CoreLib.Game.Ultimus;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.WizardData.Collections;

namespace Imlight.CoreLib.Game.BotShared;

/// <summary>
/// A dungeon's floors, the way a player plays them. Read from the area's own files, shared by Ultimus and the Quest Team:
/// each room's battle circle (stepping on it starts the room's fight), each gate or door that opens later and what opens it
/// (a creature beaten, a spot stepped on, a lever pulled once a puzzle is right), and each puzzle plate with the state it
/// flips. <see cref="Next"/> gives the next floor duty near the wizard: the room's battle circle first, then the creatures,
/// then the spots and the puzzle, never a skip. Big Ben: every room's circle brings out the floor's elite whose defeat opens
/// the door by the teleporter up, and the plate room (Ice, Skull, Moon and Bird down) unlocks the lever.
/// </summary>
internal static class BotFloors {

    /// <summary>A room's battle circle: the trigger that starts its fight and the spot to step on.</summary>
    internal sealed record Circle(string Trigger, string Volume, float X, float Y, float Z = float.NaN);

    /// <summary>A puzzle plate: stepping on <see cref="Volume"/> turns <see cref="Object"/> from one state to another.</summary>
    internal sealed record Toggle(string Object, string From, string To, string Volume, float X, float Y, float Z = float.NaN);

    /// <summary>How a gate opens.</summary>
    internal enum Opener { Beat, Step, Click, Other }

    /// <summary>
    /// A gate or door that opens later: its trigger, its spot, what opens it, the spot to step on or the thing to click,
    /// and the object states a puzzle needs first.
    /// </summary>
    internal sealed record Gate(string Object, string Trigger, float X, float Y, Opener By, string Volume, float VX, float VY,
        string Lever, float LX, float LY, List<(string Object, string State)> Needs, string Through = "", float TX = float.NaN, float TY = float.NaN,
        float Z = float.NaN, float VZ = float.NaN, float LZ = float.NaN) {

        /// <summary>
        /// The puzzle's pieces are clicked themselves, in the order of <see cref="Needs"/>, with no lever after (the Vault of
        /// Ice's obelisks and braziers); <see cref="LX"/>, <see cref="LY"/> is the middle of the pieces, often a wing away.
        /// </summary>
        internal bool Pieces { get; init; }

        /// <summary>Where each piece of a <see cref="Pieces"/> puzzle stands.</summary>
        internal Dictionary<string, (float X, float Y, float Z)> PieceSpots { get; init; } = [];

        /// <summary>What must be set before each piece can be (another piece or a lever in a given state), by piece.</summary>
        internal Dictionary<string, List<(string Object, string State)>> PieceFirst { get; init; } = [];

        /// <summary>
        /// The dungeon quest that must be done before its opener works at all (the trigger's ReqEncounterComplete), or "".
        /// Emperor's Retreat: "Activator Volume (2)" opens "Keymaster'sDoor" only once KT-SPH5-C02-003 (the Colossus in the
        /// fourth tower) is complete.
        /// </summary>
        internal string Encounter { get; init; } = "";

        /// <summary>
        /// A mark the wizard must carry for the opener to work, or empty (The Ironworks' "Factory Door" opens only with
        /// "BradyDefeated", the password won from Brady; without it the door stays shut however often he steps on it).
        /// </summary>
        internal string Entry { get; init; } = "";

        /// <summary>
        /// A puzzle walked through in order: each set of piece states in turn, as each check enables the next one (The
        /// Ironworks' Gate2: Symbol1 to Symbol4, the Bird, Moon, Tree and Bug plates stepped down one at a time). Empty for
        /// any other gate.
        /// </summary>
        internal List<List<(string Object, string State)>> Sequence { get; init; } = [];

        /// <summary>
        /// The pieces of a <see cref="Pieces"/> puzzle count only when clicked in the order of <see cref="Needs"/>: each
        /// check is enabled by the one before and fires when its piece turns (Katzenstein's Lab: Sun, Bird, Tree, then Bug
        /// open Gate02). A piece set too early is clicked back first, so the chain starts over.
        /// </summary>
        internal bool InOrder { get; init; }

        /// <summary>
        /// Every check of an <see cref="InOrder"/> chain, first to last (empty for any other gate). The later checks are
        /// switched off until the one before fires, so the puzzle is off only when all of them are (Gate02's "Trigger
        /// Puzzle01 part 4" starts off, and the bots skipped the whole puzzle for it, 2026-11-19 22:40).
        /// </summary>
        internal List<string> ChainTriggers { get; init; } = [];
    }

    /// <summary>What the area's files say about its floors.</summary>
    internal sealed record Book(List<Circle> Circles, List<Gate> Gates, List<Toggle> Toggles, Dictionary<string, string> Starts) {
        internal static readonly Book Empty = new([], [], [], new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        internal bool IsEmpty => Circles.Count == 0 && Gates.Count == 0 && EventPuzzles.Count == 0 && SpawnPads.Count == 0;

        /// <summary>Every teleporter on (not one back or out), by its volume's name and spot.</summary>
        internal List<(string Name, float X, float Y)> Ahead { get; init; } = [];

        /// <summary>Every teleporter back or out (an "Exit" one: down to the floor before, or out of the area), by its volume's name and spot.</summary>
        internal List<(string Name, float X, float Y)> Back { get; init; } = [];

        /// <summary>
        /// Puzzles that open no door but post an event a quest step waits on, by that event (Temple of Storms: the third
        /// puzzle, Sun, Tree, Snake and Bug, posts "PuzzleComplete", which "Get Smart" waits on). Each is a <see cref="Gate.Pieces"/> gate.
        /// </summary>
        internal Dictionary<string, Gate> EventPuzzles { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Spots that bring someone out when stepped on (a volume whose trigger, with nothing it needs, spawns a spawner
        /// switched on). The Ironworks: "Activator Volume 0" by the first gate brings out the Baxter of "Purloin the Plans".
        /// </summary>
        internal List<(string Name, float X, float Y, float Z)> SpawnPads { get; init; } = [];
    }

    /// <summary>One floor duty: step on a spot, fight by a spot, or click the lever there.</summary>
    internal sealed record Duty(string Kind, float X, float Y, string What, string Key, string Why);

    internal const string STEP = "step";
    internal const string FIGHT = "fight";
    internal const string CLICK = "click";

    /// <summary>Another wizard in this copy is setting a puzzle of pieces: wait out of the way of them.</summary>
    internal const string WAIT = "wait";

    // Who sets each in-order puzzle in a copy ("copy|gate" -> wizard, until when). Pieces that turn when stepped on count in
    // the order they turn, so two wizards working the same chain undo each other: Katzenstein's Lab, 2026-11-21 13:00-13:30,
    // Kitharas Rock, Consumer, Hart, Lamia, Lumeria and AlchemiZist shared Lab copies and each stepped on Sun, Bird, Tree and
    // Bug in turn; the Bird plaque turned twice and back, "all set, but Gate02 stayed shut", Rock was stuck by it 102 times.
    private static readonly ConcurrentDictionary<string, (string Owner, DateTime Until)> s_chainClaims = new(StringComparer.Ordinal);
    private static readonly TimeSpan CHAIN_CLAIM = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Whether <paramref name="owner"/> may set the in-order puzzle that opens <paramref name="gate"/> in the copy
    /// <paramref name="copy"/>: yes when nobody else set it in the last 90 seconds (the claim is then his, refreshed on each ask).
    /// <paramref name="holder"/> is the wizard setting it otherwise.
    /// </summary>
    internal static bool ClaimChain(string copy, string gate, string owner, out string holder) {
        holder = owner;
        if (string.IsNullOrEmpty(copy) || string.IsNullOrEmpty(gate) || string.IsNullOrEmpty(owner)) {
            return true;
        }

        var key = copy + "|" + gate;
        var now = DateTime.UtcNow;
        var claim = s_chainClaims.AddOrUpdate(key, _ => (owner, now + CHAIN_CLAIM),
            (_, old) => old.Owner == owner || old.Until <= now ? (owner, now + CHAIN_CLAIM) : old);
        holder = claim.Owner;

        return claim.Owner == owner;
    }

    /// <summary>What a puzzle's claim is kept under: its pieces (two gates opened by the same pieces are one puzzle), else its gate.</summary>
    internal static string PuzzleKey(Gate gate) => gate?.PieceSpots is { Count: > 0 } spots
        ? string.Join("+", spots.Keys.Select(k => k.ToLowerInvariant()).OrderBy(k => k, StringComparer.Ordinal))
        : gate?.Object ?? "";

    /// <summary>A spot near (x, y) out of the reach of every piece of an in-order puzzle (stepping on one turns it), or null when (x, y) already is.</summary>
    internal static (float X, float Y)? OffPieces(Gate gate, float x, float y) {
        const float CLEAR = 260f;
        if (gate?.PieceSpots is not { Count: > 0 } spots || spots.Values.All(p => Far(x, y, p.X, p.Y) > CLEAR)) {
            return null;
        }

        var near = spots.Values.OrderBy(p => Far(x, y, p.X, p.Y)).First();
        var (dx, dy) = (x - near.X, y - near.Y);
        var len = MathF.Max(1, MathF.Sqrt((dx * dx) + (dy * dy)));
        if (len < 2) {
            (dx, dy, len) = (x - gate.LX, y - gate.LY, MathF.Max(1, Far(x, y, gate.LX, gate.LY)));
        }

        return (near.X + (dx / len * (CLEAR + 140)), near.Y + (dy / len * (CLEAR + 140)));
    }

    // How near a room's things count as "this room" (Big Ben rooms are 6000 across with the circle in the middle).
    internal const float ROOM = 3200f;

    // How far back from a door, toward the wizard, its own side is looked at (OurSide).
    private const float DOOR_SIDE = 400f;
    /// <summary>
    /// The pieces of a puzzle in an order where none is undone by a later one: a piece whose setting puts another needed
    /// piece into a wrong state goes first (Temple of Storms, 2026-11-19: Moon2, Moon1, Moon4, Moon3 in that order left
    /// Moon1 off again every time, and Cyndr pressed them for over an hour; Moon2 and Moon4 first, then Moon1 and Moon3, is
    /// right). Otherwise the order given is kept; on a loop of undoing, the first piece left goes next (pure, for the checks).
    /// </summary>
    internal static List<(string Object, string State)> UndoFirst(List<(string Object, string State)> order,
                                                                  Func<string, string, IEnumerable<(string Object, string State)>> sets) {
        var left = order.ToList();
        var undoes = order.DistinctBy(p => p.Object, StringComparer.OrdinalIgnoreCase).ToDictionary(p => p.Object, p => sets(p.Object, p.State)
            .Where(s => order.Any(o => string.Equals(o.Object, s.Object, StringComparison.OrdinalIgnoreCase) && !string.Equals(o.Object, p.Object, StringComparison.OrdinalIgnoreCase)
                                       && !string.Equals(o.State, s.State, StringComparison.OrdinalIgnoreCase)))
            .Select(s => s.Object).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Object, string State)>();
        while (left.Count > 0) {
            var next = left.FirstOrDefault(p => !left.Any(o => o.Object != p.Object && undoes[o.Object].Contains(p.Object)));
            if (next.Object is null) {
                next = left[0];
            }

            result.Add(next);
            left.Remove(next);
        }

        return result;
    }

    // How far a puzzle gate may be from the plates and lever that open it.
    private const float PUZZLE = 6500f;
    // Close enough to a spot to have stepped on it.
    internal const float ON_SPOT = 120f;
    // How near a door its teleporter on may be (Big Ben: the pad up stands 190 past each floor's door).
    private const float THROUGH = 900f;
    // How near the straight way to a spot a quest-locked door must be to stand in it.
    private const float LOCKED_DOOR = 500f;

    // A thing this much nearer a locked door than the wizard is (a share of his distance to it) is behind that door.
    private const float LOCKED_NEAR_SHARE = 0.25f;
    // Tries per spot or lever before it is left be.
    internal const int TRIES = 3;
    // Times a battle circle whose fight was lost is stepped on again, per visit to the area.
    internal const int RESTEPS = 2;

    private static readonly ConcurrentDictionary<string, Book> s_books = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The area's floor book (empty for an area without battle circles or gates).</summary>
    internal static Book BookOf(string zonePath) {
        if (string.IsNullOrEmpty(zonePath)) {
            return Book.Empty;
        }

        return s_books.GetOrAdd(zonePath, path => {
            try {
                if (!ResourceManager.TryLoadArchive(path, out var wad)) {
                    return Book.Empty;
                }

                return Build(UltimusPads.Read<WizZoneTriggers>(wad.OpenFile("triggers.xml")?.ToArray()),
                    UltimusPads.Read<WizZoneVolumes>(wad.OpenFile("volumes.xml")?.ToArray()),
                    UltimusPads.Read<WizZoneData>(ResourceManager.OpenZoneData(wad)?.ToArray()));
            }
            catch (Exception ex) {
                Logger.Debug("Bot floors: {0} could not be read: {1}", Logger.Args(path, ex.Message));
                return Book.Empty;
            }
        });
    }

    /// <summary>Reads the floors from an area's triggers, volumes and objects.</summary>
    internal static Book Build(WizZoneTriggers triggerFile, WizZoneVolumes volumeFile, WizZoneData zoneData) {
        var triggers = triggerFile?.m_triggers?.Where(t => t is not null).ToList() ?? [];
        var volumes = volumeFile?.m_volumes?.Where(v => v is not null).ToList() ?? [];

        Volume VolumeOf(string fire)
            => volumes.FirstOrDefault(v => v.m_enterEvents?.Any(e => (string) e == fire) == true || "Enter_" + (string) v.m_volumeName == fire);

        List<string> Fires(Trigger t) => [.. t.m_fireEvents?.Select(e => e.ToString()).Where(e => !string.IsNullOrEmpty(e)) ?? []];

        List<Result> Results(Trigger t) => [.. t.m_results?.m_results?.Where(r => r is not null) ?? []];

        List<Requirement> Needs(Trigger t) => [.. t.m_requirements?.m_requirements?.Where(r => r is not null) ?? []];

        var templates = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

        Trigger Named(string name) => triggers.FirstOrDefault(x => string.Equals((string) x.m_triggerName, name, StringComparison.OrdinalIgnoreCase));

        // The pieces a puzzle needs, in the order a player sets them: down the "ActivateFrom_" chain to the trigger that
        // fires when a piece changes ("Sun1.Idle_On.EnterState") or on the pieces' own events ("ToFire"), with the states it
        // needs. When other checks of the same pieces need some of them set first (the Vault's obelisks: Snake, then Moon,
        // then Bird, then Sun), that order is kept: a piece more checks need comes first.
        List<(string Object, string State)> PiecesPuzzle(Trigger start) {
            var t = start;
            for (var hop = 0; hop < 4 && t is not null; hop++) {
                var needs = Needs(t).OfType<ReqTriggerObjectState>().Where(n => !n.m_applyNOT && !string.IsNullOrEmpty(n.m_triggerObjName))
                    .Select(n => ((string) n.m_triggerObjName, (string) n.m_triggerObjState)).ToList();
                var fires = Fires(t);
                // Needs on a chain of other triggers (the Vault's "Master Lock": the three locks broken) are other gates.
                if (needs.Count > 0 && fires.Any(f => f.StartsWith("ActivateFrom_", StringComparison.OrdinalIgnoreCase))) {
                    return [];
                }

                if (needs.Count > 0 && fires.Count > 0) {
                    var final = needs;
                    var rank = final.ToDictionary(n => n.Item1, _ => 0, StringComparer.OrdinalIgnoreCase);
                    foreach (var other in triggers) {
                        var met = Needs(other).OfType<ReqTriggerObjectState>().Where(n => !n.m_applyNOT
                            && final.Any(f => string.Equals(f.Item1, (string) n.m_triggerObjName, StringComparison.OrdinalIgnoreCase)
                                              && string.Equals(f.Item2, (string) n.m_triggerObjState, StringComparison.OrdinalIgnoreCase))).ToList();
                        foreach (var n in met) {
                            rank[(string) n.m_triggerObjName]++;
                        }
                    }

                    // A piece that, once set, puts another piece back (Temple of Storms: Moon4 and Moon2 turn Moon1 and Moon3
                    // off) is set before that one, as a player learns after the first try.
                    return UndoFirst([.. final.OrderByDescending(n => rank[n.Item1])], (piece, state) => triggers
                        .Where(o => Fires(o).Any(f => string.Equals(f, $"{piece}.{state}.EnterState", StringComparison.OrdinalIgnoreCase)))
                        .SelectMany(o => Results(o).OfType<ResModifyTriggerObject>())
                        .Select(r => ((string) r.m_triggerObjName, (string) r.m_triggerObjState)));
                }

                t = fires.FirstOrDefault(f => f.StartsWith("ActivateFrom_", StringComparison.OrdinalIgnoreCase)) is { } up ? Named(up["ActivateFrom_".Length..]) : null;
            }

            return [];
        }

        // What a piece needs before it can be set (its own options' requirements): the Vault's Bug obelisk lights only with
        // Lever1 Off, the Skull one only with Lever1 On, so the lever is pulled between them, as a player finds.
        List<(string Object, string State)> PieceNeeds(string piece, string state) {
            try {
                if (!templates.TryGetValue(piece, out var id) || CoreObjectFactory.GetCoreTemplate(id) is not GameObjectTemplate template) {
                    return [];
                }

                return [.. template.m_behaviors?.OfType<InteractableBehaviorTemplate>().SelectMany(b => b.m_interactOptions ?? [])
                    .OfType<InteractStateOptionTemplate>()
                    .Where(o => string.Equals(o.m_enterState.ToString(), state, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(o => o.m_requirements?.m_requirements ?? []).OfType<ReqTriggerObjectState>()
                    .Where(r => !r.m_applyNOT && !string.IsNullOrEmpty(r.m_triggerObjName))
                    .Select(r => ((string) r.m_triggerObjName, (string) r.m_triggerObjState)) ?? []];
            }
            catch (Exception ex) {
                Logger.Debug("Bot floors: the piece {0} could not be read: {1}", Logger.Args(piece, ex.Message));
                return [];
            }
        }

        // The checks before this one, each enabling the next, with the piece states each needs, first to last (empty when the
        // trigger is enabled by nothing).
        List<List<(string Object, string State)>> SequenceOf(Trigger last) {
            var chain = new List<List<(string Object, string State)>>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var t = last; t is not null && seen.Add((string) t.m_triggerName ?? "") && chain.Count < 12;) {
                var needs = Needs(t).OfType<ReqTriggerObjectState>().Where(n => !n.m_applyNOT && !string.IsNullOrEmpty(n.m_triggerObjName))
                    .Select(n => ((string) n.m_triggerObjName, (string) n.m_triggerObjState)).ToList();
                if (needs.Count == 0) {
                    break;
                }

                chain.Insert(0, needs);
                var name = (string) t.m_triggerName ?? "";
                t = triggers.FirstOrDefault(p => Results(p).OfType<ResPostEvent>()
                    .Any(r => string.Equals((string) r.m_eventName, "Enable_" + name, StringComparison.OrdinalIgnoreCase)));
            }

            return chain;
        }

        // The pieces of a chain of checks that each fire when a piece turns ("DynaTrigger_MB_Plaque_Sun instance.On.EnterState")
        // and enable the next ("Enable_Trigger Puzzle01 part 2"), first to last, with the state each piece is turned to; empty
        // when the last check is enabled by nothing.
        List<(string Object, string State)> ClickChain(Trigger last, out List<string> checks) {
            var chain = new List<(string Object, string State)>();
            checks = [];
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var t = last; t is not null && seen.Add((string) t.m_triggerName ?? "") && chain.Count < 8;) {
                var turn = Fires(t).Select(f => f.Split('.')).FirstOrDefault(b => b.Length == 3 && b[2].Equals("EnterState", StringComparison.OrdinalIgnoreCase));
                if (turn is null) {
                    break;
                }

                chain.Insert(0, (turn[0], turn[1]));
                var name = (string) t.m_triggerName ?? "";
                checks.Insert(0, name);
                t = triggers.FirstOrDefault(p => Results(p).OfType<ResPostEvent>()
                    .Any(r => string.Equals((string) r.m_eventName, "Enable_" + name, StringComparison.OrdinalIgnoreCase)));
            }

            return chain;
        }

        // Start states: the trigger objects, then the area's object list.
        var starts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var spots = new Dictionary<string, (float X, float Y, float Z)>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in triggers) {
            if (t.m_triggerObjInfo is { } info && info.m_templateID != 0) {
                foreach (string name in new[] { (string) info.m_zoneTag, (string) info.m_triggerObjName }) {
                    if (!string.IsNullOrEmpty(name)) {
                        if (!string.IsNullOrEmpty(info.m_startState)) {
                            starts.TryAdd(name, info.m_startState);
                        }

                        spots.TryAdd(name, (info.m_location.X, info.m_location.Y, info.m_location.Z));
                    }
                }
            }
        }

        foreach (var o in zoneData?.m_objectList?.Where(o => o is not null) ?? []) {
            string tag = o.m_zoneTag;
            if (string.IsNullOrEmpty(tag)) {
                continue;
            }

            if (!string.IsNullOrEmpty(o.m_startState)) {
                starts.TryAdd(tag, o.m_startState);
            }

            spots.TryAdd(tag, (o.m_location.X, o.m_location.Y, o.m_location.Z));
            templates.TryAdd(tag, o.m_templateID.Full);
        }

        // Battle circles.
        var circles = new List<Circle>();
        foreach (var t in triggers.Where(t => Results(t).Any(r => r is ResInitiateCombat))) {
            foreach (var fire in Fires(t)) {
                if (VolumeOf(fire) is { } v) {
                    circles.Add(new Circle((string) t.m_triggerName ?? "", (string) v.m_volumeName ?? "", v.m_locationX, v.m_locationY, v.m_locationZ));
                }
            }
        }

        // Puzzle plates: a volume that flips an object it needs in a state to another state.
        var toggles = new List<Toggle>();
        foreach (var t in triggers) {
            var needs = Needs(t).OfType<ReqTriggerObjectState>().ToList();
            foreach (var set in Results(t).OfType<ResModifyTriggerObject>()) {
                string obj = set.m_triggerObjName;
                var from = needs.FirstOrDefault(n => string.Equals((string) n.m_triggerObjName, obj, StringComparison.OrdinalIgnoreCase));
                if (from is null || from.m_applyNOT || string.IsNullOrEmpty(obj)) {
                    continue;
                }

                foreach (var fire in Fires(t)) {
                    if (VolumeOf(fire) is { } v) {
                        toggles.Add(new Toggle(obj, from.m_triggerObjState, set.m_triggerObjState, (string) v.m_volumeName ?? "", v.m_locationX, v.m_locationY, v.m_locationZ));
                    }
                }
            }
        }

        // Gates and doors that open later, and what opens them.
        var gates = new List<Gate>();
        foreach (var t in triggers) {
            foreach (var set in Results(t).OfType<ResModifyTriggerObject>()) {
                string obj = set.m_triggerObjName;
                if (string.IsNullOrEmpty(obj) || !Opens(set.m_triggerObjState) || OverlayQuestPath.IsLiftState(set.m_triggerObjState)
) {
                    continue;
                }

                // Opened and shut again by the same trigger (The Ironworks' "Don Gato": the door's eye opens, then it is
                // Closed again two seconds later): only a peek, never a way through.
                var after = Results(t).SkipWhile(r => !ReferenceEquals(r, set)).Skip(1).OfType<ResModifyTriggerObject>();
                if (after.Any(r => string.Equals((string) r.m_triggerObjName, obj, StringComparison.OrdinalIgnoreCase) && !Opens(r.m_triggerObjState))) {
                    continue;
                }

                if (!spots.TryGetValue(obj, out var at)) {
                    continue;
                }

                var gate = new Gate(obj, (string) t.m_triggerName ?? "", at.X, at.Y, Opener.Other, "", float.NaN, float.NaN, "", float.NaN, float.NaN, [], Z: at.Z);
                foreach (var fire in Fires(t)) {
                    if (string.Equals(fire, "Monster_Killed", StringComparison.OrdinalIgnoreCase)) {
                        gate = gate with { By = Opener.Beat };
                        break;
                    }

                    if (VolumeOf(fire) is { } v) {
                        gate = gate with { By = Opener.Step, Volume = (string) v.m_volumeName ?? "", VX = v.m_locationX, VY = v.m_locationY, VZ = v.m_locationZ };
                        break;
                    }

                    // "Lever.Down.EnterState": the lever itself turned.
                    var bits = fire.Split('.');
                    // ... unless it is the last of a chain of such checks, each enabling the next: then every piece of the
                    // chain is clicked in turn (Katzenstein's Lab: Sun, Bird, Tree, then Bug open Gate02; Cyndr clicked the Bug
                    // alone and stood at the shut gate for half an hour, 2026-11-19).
                    if (bits.Length == 3 && bits[2].Equals("EnterState", StringComparison.OrdinalIgnoreCase) && ClickChain(t, out var chainTriggers) is { Count: >= 2 } chain
                        && chain.All(n => spots.ContainsKey(n.Object))) {
                        gate = gate with {
                            ChainTriggers = chainTriggers,
                            By = Opener.Click, LX = chain.Average(n => spots[n.Object].X), LY = chain.Average(n => spots[n.Object].Y),
                            LZ = chain.Average(n => spots[n.Object].Z), Needs = chain, Pieces = true, InOrder = true,
                            PieceSpots = chain.Select(n => n.Object).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(o => o, o => spots[o], StringComparer.OrdinalIgnoreCase),
                        };
                        break;
                    }

                    if (bits.Length == 3 && bits[2].Equals("EnterState", StringComparison.OrdinalIgnoreCase) && spots.TryGetValue(bits[0], out var lever)) {
                        gate = gate with { By = Opener.Click, Lever = bits[0], LX = lever.X, LY = lever.Y, LZ = lever.Z };
                        break;
                    }

                    // "ActivateFrom_X": another trigger X, fired by a click on a lever, enabled once its puzzle is right.
                    if (fire.StartsWith("ActivateFrom_", StringComparison.OrdinalIgnoreCase)
                        && triggers.FirstOrDefault(x => string.Equals((string) x.m_triggerName, fire["ActivateFrom_".Length..], StringComparison.OrdinalIgnoreCase)) is { } from) {
                        if (Fires(from).Select(VolumeOf).FirstOrDefault(v => v is not null) is { } step) {
                            gate = gate with { By = Opener.Step, Volume = (string) step.m_volumeName ?? "", VX = step.m_locationX, VY = step.m_locationY, VZ = step.m_locationZ };
                            break;
                        }

                        // A puzzle whose pieces are clicked themselves (the Vault of Ice: "Break BirdLock" fires from
                        // "BirdRoomVictory", which fires from "SunCheck" once the four obelisks are lit in order).
                        if (PiecesPuzzle(from) is { Count: > 0 } pieces && pieces.All(n => spots.ContainsKey(n.Object))) {
                            var (px, py, pz) = (pieces.Average(n => spots[n.Object].X), pieces.Average(n => spots[n.Object].Y), pieces.Average(n => spots[n.Object].Z));
                            var first = pieces.ToDictionary(n => n.Object, n => PieceNeeds(n.Object, n.State), StringComparer.OrdinalIgnoreCase);
                            var spotsOf = pieces.Select(n => n.Object).Concat(first.Values.SelectMany(l => l.Select(f => f.Object)))
                                .Where(spots.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToDictionary(o => o, o => spots[o], StringComparer.OrdinalIgnoreCase);
                            gate = gate with {
                                By = Opener.Click, LX = px, LY = py, LZ = pz, Needs = pieces, Pieces = true, PieceSpots = spotsOf, PieceFirst = first,
                            };
                            break;
                        }

                        // A chain of checks, each enabling the next ("Enable_Symbol2" from Symbol1, ...), each needing the plates in
                        // its own states: the plates are set to each step's states in turn (The Ironworks' Gate2 and Gate3).
                        if (SequenceOf(from) is { Count: >= 2 } sequence && sequence[^1].All(n => toggles.Any(g => string.Equals(g.Object, n.Object, StringComparison.OrdinalIgnoreCase)))) {
                            var plates = toggles.Where(g => sequence.SelectMany(st => st).Any(n => string.Equals(n.Object, g.Object, StringComparison.OrdinalIgnoreCase))).ToList();
                            gate = gate with {
                                By = Opener.Other, LX = plates.Average(g => g.X), LY = plates.Average(g => g.Y), LZ = plates.Average(g => float.IsNaN(g.Z) ? 0 : g.Z),
                                Needs = sequence[^1], Sequence = sequence,
                            };
                            break;
                        }

                        var enabler = triggers.FirstOrDefault(p => Results(p).OfType<ResPostEvent>()
                            .Any(r => string.Equals((string) r.m_eventName, "Enable_" + (string) from.m_triggerName, StringComparison.OrdinalIgnoreCase)));
                        var needs = enabler is null
                            ? []
                            : Needs(enabler).OfType<ReqTriggerObjectState>().Where(n => !n.m_applyNOT)
                                .Select(n => ((string) n.m_triggerObjName, (string) n.m_triggerObjState)).ToList();
                        var near = needs.Count > 0 && toggles.FirstOrDefault(g => needs.Any(n => n.Item1 == g.Object)) is { } plate ? (plate.X, plate.Y) : (at.X, at.Y);
                        var leverName = spots.Keys.Where(k => IsLever(k))
                            .OrderBy(k => Far(spots[k].X, spots[k].Y, near.Item1, near.Item2)).FirstOrDefault();
                        if (leverName is not null && Far(spots[leverName].X, spots[leverName].Y, at.X, at.Y) <= PUZZLE) {
                            gate = gate with {
                                By = Opener.Click, Lever = leverName,
                                LX = spots[leverName].X, LY = spots[leverName].Y, LZ = spots[leverName].Z, Needs = needs,
                            };
                        }

                        break;
                    }
                }

                // A quest that must be done first, on the trigger itself or on the one it fires from, or on any check of its
                // chain: Katzenstein's Lab's first plaque check needs "Weird Science" done, so plaques clicked before it were
                // left set with the gate shut, and the bots stood at Gate02 for an hour (the Calling of 7, 2026-11-20).
                var quest = Needs(t).Concat(triggers.Where(p => gate.ChainTriggers.Contains((string) p.m_triggerName ?? "", StringComparer.OrdinalIgnoreCase)).SelectMany(Needs))
                    .OfType<ReqEncounterComplete>().FirstOrDefault(r => !r.m_applyNOT && !string.IsNullOrEmpty(r.m_encounterName));
                if (quest is not null) {
                    gate = gate with { Encounter = quest.m_encounterName };
                }

                // A mark he must carry (not a quest's own): the opener does nothing without it.
                var mark = Needs(t).OfType<ReqHasEntry>().FirstOrDefault(r => !r.m_applyNOT && !r.m_isQuestRegistry && !string.IsNullOrEmpty(r.m_entryName));
                if (mark is not null) {
                    gate = gate with { Entry = mark.m_entryName };
                }

                gates.Add(gate);
            }
        }

        // The teleporter on just past each door (not one back or out): once the door is open, the way on is through it.
        var pads = new List<(string Name, float X, float Y)>();
        var backs = new List<(string Name, float X, float Y)>();
        foreach (var t in triggers.Where(t => Results(t).Any(r => r is ResTeleport))) {
            string name = (string) t.m_triggerName ?? "";
            if (name.Contains("Exit", StringComparison.OrdinalIgnoreCase) || name.Contains("Out", StringComparison.OrdinalIgnoreCase)
                || name.Contains("Back", StringComparison.OrdinalIgnoreCase) || name.Contains("Hub", StringComparison.OrdinalIgnoreCase)) {
                foreach (var fire in Fires(t)) {
                    if (VolumeOf(fire) is { } bv) {
                        backs.Add(((string) bv.m_volumeName ?? name, bv.m_locationX, bv.m_locationY));
                    }
                }

                continue;
            }

            foreach (var fire in Fires(t)) {
                if (VolumeOf(fire) is { } v) {
                    pads.Add(((string) v.m_volumeName ?? name, v.m_locationX, v.m_locationY));
                }
            }
        }

        for (var i = 0; i < gates.Count; i++) {
            var g = gates[i];
            var by = pads.Where(p => Far(p.X, p.Y, g.X, g.Y) <= THROUGH).OrderBy(p => Far(p.X, p.Y, g.X, g.Y)).ToList();
            if (by.Count > 0) {
                gates[i] = g with { Through = by[0].Name, TX = by[0].X, TY = by[0].Y };
            }
        }

        // Puzzles that post a quest's event instead of opening a door (Temple of Storms' "PuzzleVictory" posts "PuzzleComplete"
        // once "Victory2" fires from "BugTrigger", the last of the Sun, Tree, Snake and Bug pieces). Seven bots stood at the
        // "Get Smart" marker for two hours (2026-11-19), as only the two puzzles with doors were known.
        var eventPuzzles = new Dictionary<string, Gate>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in triggers.Where(t => Fires(t).Any(f => f.StartsWith("ActivateFrom_", StringComparison.OrdinalIgnoreCase)))) {
            foreach (var post in Results(t).OfType<ResPostEvent>()) {
                string evt = (string) post.m_eventName ?? "";
                if (evt.Length == 0 || evt.StartsWith("ActivateFrom_", StringComparison.OrdinalIgnoreCase) || evt.StartsWith("Enable_", StringComparison.OrdinalIgnoreCase)
                    || evt.StartsWith("Disable_", StringComparison.OrdinalIgnoreCase) || eventPuzzles.ContainsKey(evt)
                    || PiecesPuzzle(t) is not { Count: > 0 } pieces || !pieces.All(n => spots.ContainsKey(n.Object))) {
                    continue;
                }

                var (px, py, pz) = (pieces.Average(n => spots[n.Object].X), pieces.Average(n => spots[n.Object].Y), pieces.Average(n => spots[n.Object].Z));
                var first = pieces.ToDictionary(n => n.Object, n => PieceNeeds(n.Object, n.State), StringComparer.OrdinalIgnoreCase);
                var spotsOf = pieces.Select(n => n.Object).Concat(first.Values.SelectMany(l => l.Select(f => f.Object)))
                    .Where(spots.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(o => o, o => spots[o], StringComparer.OrdinalIgnoreCase);
                eventPuzzles[evt] = new Gate("event|" + evt, (string) t.m_triggerName ?? "", px, py, Opener.Click, "", 0, 0, "", px, py, pieces, Z: pz, LZ: pz) {
                    Pieces = true, PieceSpots = spotsOf, PieceFirst = first,
                };
            }
        }

        // Spots that bring someone out: stepping on them switches a spawner on, with nothing else needed (The Ironworks, 2026-11-19:
        // the Baxter of "Purloin the Plans" comes out once a wizard walks past the first gate; six bots that came back by
        // logging in beside his spot never passed it and stood there for two hours with nobody to talk to).
        var spawnPads = new List<(string Name, float X, float Y, float Z)>();
        foreach (var t in triggers.Where(t => Needs(t).Count == 0 && Results(t).OfType<ResSpawn>().Any(r => r.m_activate) && !Results(t).Any(r => r is ResInitiateCombat))) {
            foreach (var fire in Fires(t)) {
                if (VolumeOf(fire) is { } v) {
                    spawnPads.Add(((string) v.m_volumeName ?? "", v.m_locationX, v.m_locationY, v.m_locationZ));
                }
            }
        }

        return new Book(circles.DistinctBy(c => c.Trigger + "|" + c.Volume).ToList(), gates.DistinctBy(g => g.Object + "|" + g.Trigger).ToList(),
            toggles.DistinctBy(g => g.Object + "|" + g.From + "|" + g.Volume).ToList(), starts) {
            Ahead = pads, Back = backs, EventPuzzles = eventPuzzles, SpawnPads = spawnPads.DistinctBy(p => p.Name).ToList(),
        };
    }

    /// <summary>
    /// The next piece to set in a puzzle walked through in order, and the state it needs, or null when nothing is known to
    /// set: the step after the last one the pieces now match (back to the first after the last, as the door is still shut),
    /// one piece at a time (pure, for the checks).
    /// </summary>
    internal static (string Object, string State)? SequenceNext(List<List<(string Object, string State)>> sequence, Func<string, string> stateOf) {
        if (sequence is not { Count: > 0 }) {
            return null;
        }

        bool Matches(List<(string Object, string State)> step)
            => step.All(n => string.Equals(stateOf(n.Object) ?? "", n.State, StringComparison.OrdinalIgnoreCase));

        var at = -1;
        for (var i = sequence.Count - 1; i >= 0; i--) {
            if (Matches(sequence[i])) {
                at = i;
                break;
            }
        }

        var next = at < 0 || at == sequence.Count - 1 ? 0 : at + 1;
        foreach (var (obj, state) in sequence[next]) {
            if (!string.Equals(stateOf(obj) ?? "", state, StringComparison.OrdinalIgnoreCase)) {
                return (obj, state);
            }
        }

        return null;
    }

    // Spawn pads per wizard and area copy: when he first headed for one, and when he stood on it.
    private static readonly ConcurrentDictionary<string, (DateTime Since, DateTime On)> s_spawnPads = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The nearest spot here that brings someone out and that this wizard has not stepped on lately (15 minutes), or null.
    /// Standing on it counts as stepped; a spot not reached within 5 minutes of heading there is left for 15 minutes.
    /// </summary>
    internal static (string Name, float X, float Y, float Z)? NextSpawnPad(string zonePath, ulong who, float x, float y, DateTime? at = null) {
        var pads = BookOf(zonePath).SpawnPads;
        if (pads.Count == 0) {
            return null;
        }

        var now = at ?? DateTime.UtcNow;
        (string Name, float X, float Y, float Z)? best = null;
        var bestFar = float.MaxValue;
        foreach (var pad in pads) {
            var key = $"{zonePath}|{who}|{pad.Name}";
            var seen = s_spawnPads.GetOrAdd(key, _ => (DateTime.MinValue, DateTime.MinValue));
            var far = MathF.Sqrt((pad.X - x) * (pad.X - x) + (pad.Y - y) * (pad.Y - y));
            if (far <= ON_SPOT) {
                s_spawnPads[key] = (seen.Since, now);
                continue;
            }

            if (now - seen.On < TimeSpan.FromMinutes(15)) {
                continue;
            }

            if (seen.Since != DateTime.MinValue && now - seen.Since > TimeSpan.FromMinutes(5)) {
                if (now - seen.Since < TimeSpan.FromMinutes(20)) {
                    continue;
                }

                seen = (DateTime.MinValue, seen.On);
            }

            if (far < bestFar) {
                bestFar = far;
                best = pad;
            }
        }

        if (best is { } chosen) {
            var key = $"{zonePath}|{who}|{chosen.Name}";
            if (s_spawnPads.TryGetValue(key, out var seen) && seen.Since == DateTime.MinValue) {
                s_spawnPads[key] = (now, seen.On);
            }
        }

        return best;
    }

    // A thing a player pulls or presses.
    private static bool IsLever(string name)
        => name.Contains("Lever", StringComparison.OrdinalIgnoreCase) || name.Contains("Switch", StringComparison.OrdinalIgnoreCase)
           || name.Contains("Crank", StringComparison.OrdinalIgnoreCase) || name.Contains("Button", StringComparison.OrdinalIgnoreCase);

    // A gate or door that opens (Open, OpenIdle, Opening, Unlock ...).
    internal static bool Opens(string state)
        => !string.IsNullOrEmpty(state)
           && (state.Contains("Open", StringComparison.OrdinalIgnoreCase) || state.Contains("Unlock", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The nearest teleporter on from (x, y) on the same ground, not behind a door still shut (the floor's duty opens that
    /// one first), or null. With no way on the map to a step on a later floor, this is the way a player goes: the floor's
    /// own teleporter up.
    /// </summary>
    internal static (string Name, float X, float Y)? PadAhead(Book book, Live live, float x, float y) {
        if (book is null || book.Ahead.Count == 0) {
            return null;
        }

        string StateOf(string obj) => live?.StateOf?.Invoke(obj) is { Length: > 0 } st ? st : book.Starts.GetValueOrDefault(obj) ?? "";
        // Behind a shut door, or a door's pad he is already past (the room before's way up lands by this room's start).
        var skip = book.Gates.Where(g => g.Through.Length > 0
                                         && (!Opens(StateOf(g.Object)) || ((x - g.TX) * (g.TX - g.X)) + ((y - g.TY) * (g.TY - g.Y)) >= 0))
            .Select(g => g.Through).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pad in book.Ahead.Where(p => Far(x, y, p.X, p.Y) <= ROOM * 2 && !skip.Contains(p.Name)).OrderBy(p => Far(x, y, p.X, p.Y))) {
            if (live?.SameGround?.Invoke(pad.X, pad.Y) != false) {
                return pad;
            }

            // The pad past a door opened in this copy, the door on his side.
            if (book.Gates.FirstOrDefault(g => string.Equals(g.Through, pad.Name, StringComparison.OrdinalIgnoreCase)) is { } gate
                && Opens(StateOf(gate.Object)) && Far(x, y, gate.X, gate.Y) <= ROOM && OurSide(live, gate, x, y)) {
                return pad;
            }
        }

        return null;
    }

    /// <summary>The open door a teleporter on sits just past, or null. Our ground map has every door shut, so a walk to
    /// that teleporter ends at the door; a player walks straight through it.</summary>
    internal static Gate OpenDoorBefore(Book book, Live live, string padName) {
        if (book is null || string.IsNullOrEmpty(padName)) {
            return null;
        }

        string StateOf(string obj) => live?.StateOf?.Invoke(obj) is { Length: > 0 } st ? st : book.Starts.GetValueOrDefault(obj) ?? "";

        return book.Gates.FirstOrDefault(g => string.Equals(g.Through, padName, StringComparison.OrdinalIgnoreCase) && Opens(StateOf(g.Object)));
    }

    // How close a walk may pass a shut door's middle before it counts as going through it (Big Ben's doors fill a corridor
    // about 500 wide).
    private const float DOOR_REACH = 260f;

    // How near a walk's end must be to a puzzle piece to count as a walk to that piece.
    private const float PIECE_REACH = 200f;

    /// <summary>
    /// The walk cut short of the first door still shut that it goes through, or the walk as it is. Our ground map is drawn
    /// with every door open (no door is in the area's walls), so a walk on it goes straight through a shut one; a player's
    /// game stops him at the door. Big Ben, 2026-11-17 04:00: Ultimus walked from room 1 through the shut Door42 and Door4
    /// to room 3's elevator without a fight.
    /// </summary>
    internal static List<(float X, float Y)> CutAtShutDoor(Book book, Func<string, string> stateOf, float x, float y, float z,
        List<(float X, float Y)> points, out Gate door) {
        door = null;
        if (book is null || book.Gates.Count == 0 || points is not { Count: > 0 }) {
            return points;
        }

        string StateOf(string obj) => stateOf?.Invoke(obj) is { Length: > 0 } st ? st : book.Starts.GetValueOrDefault(obj) ?? "";
        // A walk to one of a gate's own puzzle pieces never ends at that gate: its pieces are on the near side, often right
        // by it (Katzenstein's Lab: the Bug plaque stands 400 from Gate02, and Tulkar, Garm and Kurrent were stopped at the
        // shut gate on every walk to the plaques that open it, 2026-11-19 23:26).
        var (ex, ey) = points[^1];
        var shut = book.Gates.Where(g => OnFloor(z, g.Z) && !Opens(StateOf(g.Object))
                                         && !g.PieceSpots.Values.Any(p => Far(ex, ey, p.X, p.Y) <= PIECE_REACH)).ToList();
        if (shut.Count == 0) {
            return points;
        }

        var (px, py) = (x, y);
        for (var i = 0; i < points.Count; i++) {
            var (qx, qy) = points[i];
            var (dx, dy) = (qx - px, qy - py);
            var len2 = (dx * dx) + (dy * dy);
            if (len2 >= 1) {
                foreach (var g in shut) {
                    var t = (((g.X - px) * dx) + ((g.Y - py) * dy)) / len2;
                    // Only a door the leg goes up to or past, and not one he stands at now walking away from it.
                    if (t <= 0 || Far(px, py, g.X, g.Y) <= DOOR_REACH * 0.5f) {
                        continue;
                    }

                    var ct = MathF.Min(t, 1f);
                    if (Far(px + (dx * ct), py + (dy * ct), g.X, g.Y) > DOOR_REACH || (t > 1 && Far(qx, qy, g.X, g.Y) > DOOR_REACH)) {
                        continue;
                    }

                    // Stop on his side of it.
                    var len = MathF.Sqrt(len2);
                    var stop = MathF.Max(0f, (t * len) - DOOR_REACH - 40f) / len;
                    var cut = points.Take(i).ToList();
                    cut.Add((px + (dx * stop), py + (dy * stop)));
                    door = g;

                    return cut;
                }
            }

            (px, py) = (qx, qy);
        }

        return points;
    }

    /// <summary>The open door a teleporter on at (x, y) sits just past, or null (see OpenDoorBefore).</summary>
    internal static Gate OpenDoorBeforeAt(Book book, Live live, float x, float y) {
        if (book is null) {
            return null;
        }

        string StateOf(string obj) => live?.StateOf?.Invoke(obj) is { Length: > 0 } st ? st : book.Starts.GetValueOrDefault(obj) ?? "";

        return book.Gates.Where(g => g.Through.Length > 0 && !float.IsNaN(g.TX) && Far(g.TX, g.TY, x, y) <= 300 && Opens(StateOf(g.Object)))
            .OrderBy(g => Far(g.TX, g.TY, x, y)).FirstOrDefault();
    }

    // The door is on his ground, or just this side of it is: our ground map is drawn with every door shut, so a door's own
    // spot (and the teleporter past it) can read as the next room's ground. Big Ben's fifteenth floor: Door31 opened after
    // Gear Spinner and Shrieker were beaten, but its spot read as the ground past it, so floor duty had nothing left and he
    // walked toward Meowiarty's spot far away for an hour.
    private static bool OurSide(Live live, Gate g, float x, float y) {
        if (live?.SameGround is null || live.SameGround(g.X, g.Y)) {
            return true;
        }

        var far = Far(x, y, g.X, g.Y);
        if (far <= 1) {
            return true;
        }

        var back = MathF.Min(DOOR_SIDE, far);
        return live.SameGround(g.X + ((x - g.X) / far * back), g.Y + ((y - g.Y) / far * back));
    }

    // How far under his floor a battle circle's volume may sit and still be his room's (Big Ben room 1: 730 under; Counterweight East's floors are 900 apart, so a floor below is never taken).
    private const float SUNK_CIRCLE = 800f;

    // How far up or down a thing may be and still be on the wizard's floor (Counterweight East's floors are 900 apart).
    internal const float FLOOR = 300f;

    /// <summary>Whether a thing at height <paramref name="oz"/> is on the floor of a wizard at height <paramref name="z"/> (unknown: yes).</summary>
    internal static bool OnFloor(float z, float oz) => float.IsNaN(z) || float.IsNaN(oz) || MathF.Abs(z - oz) <= FLOOR;

    internal static float Far(float x1, float y1, float x2, float y2) => MathF.Sqrt(((x1 - x2) * (x1 - x2)) + ((y1 - y2) * (y1 - y2)));

    /// <summary>What the bot sees of the zone right now: object states, trigger fires and creatures (null when unknown).</summary>
    internal sealed record Live(Func<string, string> StateOf, Func<string, int> FiresOf, Func<string, bool?> EnabledOf, Func<float, float, bool> FoesNear,
        Func<float, float, bool> SameGround = null) {

        /// <summary>Whether the wizard has done a dungeon quest (a gate's <see cref="Gate.Encounter"/>); null when unknown.</summary>
        internal Func<string, bool?> EncounterDone { get; init; }

        /// <summary>Whether the wizard carries a mark (a gate's <see cref="Gate.Entry"/>); null when unknown.</summary>
        internal Func<string, bool?> HasEntry { get; init; }

        /// <summary>The zone events his quest step waits on (its goal's generic events), for the area's event puzzles.</summary>
        internal IReadOnlyCollection<string> StepEvents { get; init; } = [];

        /// <summary>Where his quest step is in this area, or null when unknown: a far puzzle is only his when its lock lies toward it.</summary>
        internal (float X, float Y)? Step { get; init; }

        /// <summary>
        /// Whether a puzzle of pieces (by the gate it opens) is his to set in this copy, and who sets it if not; null when he
        /// is the only one here.
        /// </summary>
        internal Func<string, (bool Mine, string Holder)> ChainMine { get; init; }
    }

    /// <summary>The zone events a quest step waits on (the goal's generic events, "PuzzleComplete"), or none.</summary>
    internal static IReadOnlyCollection<string> StepEventsOf(string quest, string goal) {
        if (string.IsNullOrEmpty(quest) || string.IsNullOrEmpty(goal)) {
            return [];
        }

        try {
            return QuestTemplateCollection.GetQuestByName(quest)?.m_goals?
                       .FirstOrDefault(g => g is not null && string.Equals((string) g.m_goalName, goal, StringComparison.OrdinalIgnoreCase))?
                       .m_genericEvents?.Select(e => (string) e).Where(e => !string.IsNullOrEmpty(e)).ToList()
                   ?? [];
        }
        catch (Exception) {
            return [];
        }
    }

    /// <summary>
    /// The next floor duty for a wizard at (x, y), or null when the floor is done: the room's battle circle not yet
    /// started, then creatures by a fight-gate or a started circle, then a gate's spot to step on, then a puzzle's plates
    /// and its lever. <paramref name="tries"/> counts the steps and clicks already made, by key (kept by the bot per zone copy).
    /// </summary>
    /// <summary>Whether this wizard carries a mark, as the zone's ReqHasEntry reads it; null when unknown.</summary>
    internal static Func<string, bool?> HasEntryFor(Wizard wizard) => name => {
        if (wizard is null || string.IsNullOrEmpty(name)) {
            return null;
        }

        try {
            return wizard.HasRegistryValue(Imlight.CoreLib.WizardData.QuestCodeAliases.ResolveEntry(name) ?? name);
        }
        catch (Exception) {
            return null;
        }
    };

    /// <summary>Whether this wizard has done a dungeon quest, as the zone's ReqEncounterComplete reads it; null when unknown.</summary>
    internal static Func<string, bool?> EncounterDoneFor(Wizard wizard) => name => {
        if (wizard is null || string.IsNullOrEmpty(name)) {
            return null;
        }

        try {
            // A dungeon copy runs its quests afresh: when this copy handed the quest out again, the wizard holds it, and the
            // zone judges it by this copy (not done yet), whatever an earlier run left in the registry. AlchemiZist pulled the
            // Katzenstein's Lab plaques in order for a whole run while "If You Build It..." was open again in his copy, so
            // Gate02 never opened (2026-11-21 14:21-14:46).
            if (wizard.HasQuest(name)) {
                return false;
            }

            return wizard.HasCompletedQuest(name) || wizard.HasQuestRegistryValue(name, "Complete");
        }
        catch (Exception) {
            return null;
        }
    };

    // How far a point is from the segment (ax, ay)-(bx, by).
    private static float ToSegment(float px, float py, float ax, float ay, float bx, float by) {
        var (dx, dy) = (bx - ax, by - ay);
        var len = (dx * dx) + (dy * dy);
        var t = len <= 0 ? 0 : Math.Clamp((((px - ax) * dx) + ((py - ay) * dy)) / len, 0, 1);
        return Far(px, py, ax + (t * dx), ay + (t * dy));
    }

    /// <summary>
    /// The puzzle piece a duty key is about, without the state it shows now ("piece|Brazier3|Fire" -> "piece|Brazier3"). A piece
    /// that needs two pulls in a row changes state after the first, so its duty key changes too: a bot that kept the full key
    /// never knew it had pulled that piece and stood on it instead of stepping back for the second pull (Kitharas Moon and Libra
    /// at The Vault of Ice Brazier3, 2026-11-21). Other keys come back as they are.
    /// </summary>
    internal static string PieceOf(string key) {
        if (key is null || !key.StartsWith("piece|", StringComparison.Ordinal)) {
            return key;
        }

        var bar = key.IndexOf('|', 6);
        return bar < 0 ? key : key[..bar];
    }

    internal static Duty Next(Book book, Live live, float x, float y, IReadOnlyDictionary<string, int> tries, float z = float.NaN) {
        if (book is null || book.IsEmpty) {
            return null;
        }

        // Only this floor's things. The floors stand one over another, so a circle or lever right above or below is not this
        // room's.
        bool Here(float oz) => OnFloor(z, oz);

        // A battle circle's volume can sit well under the floor it is on (Big Ben's first room: "InitiateCombat-Room1" at
        // -935 under a floor at -203, so floor duty never stepped on it; 2026-11-17 04:57 he stood at the shut Door42 until a
        // stuck fix found the circle). One under him, on his ground, with no circle of his own floor in the room, is his.
        bool HereCircle(Circle c) => Here(c.Z)
            || (!float.IsNaN(z) && !float.IsNaN(c.Z) && c.Z < z && z - c.Z <= SUNK_CIRCLE && live?.SameGround?.Invoke(c.X, c.Y) != false
                && !book.Circles.Any(o => !ReferenceEquals(o, c) && Far(o.X, o.Y, c.X, c.Y) <= ROOM && Here(o.Z)));

        int Tried(string key) => tries?.GetValueOrDefault(key) ?? 0;
        string StateOf(string obj) => live?.StateOf?.Invoke(obj) is { Length: > 0 } s ? s : book.Starts.GetValueOrDefault(obj) ?? "";
        bool Closed(Gate g) => !Opens(StateOf(g.Object));
        bool Off(string trigger) => live?.EnabledOf?.Invoke(trigger) == false;
        // A gate whose opener waits on a dungeon quest not done yet: nothing here opens it now (Tulkar stood on Emperor's
        // Retreat's "Activator Volume (2)" for an hour, 2026-11-17, as "Keymaster'sDoor" opens only after the Colossus).
        bool Locked(Gate g) => (g.Encounter.Length > 0 && live?.EncounterDone?.Invoke(g.Encounter) == false)
                               || (g.Entry.Length > 0 && live?.HasEntry?.Invoke(g.Entry) == false);
        // A spot past such a locked, shut door: walking there ends at the door.
        // Past a locked door: the door lies on the straight way there, or (seen from far off, where the straight line says
        // little of the real way round) the thing stands much nearer that door than he does. The Calling of 7, 2026-11-18:
        // Emperor's Retreat's Snake obelisk stands 3,400 from the locked Keymaster's door and 20,000 from them; from one spot
        // the straight line missed the door by more than 500 and floor duty sent them there, from a step beside it not, and
        // they flipped between it and Shalek the Wise every second for two hours.
        bool PastLocked(float tx, float ty, Gate puzzle = null) => book.Gates.Any(g => Locked(g) && Closed(g) && !SamePieces(g, puzzle)
                                                                  && Far(x, y, g.X, g.Y) < Far(x, y, tx, ty)
                                                                  && (ToSegment(g.X, g.Y, x, y, tx, ty) <= LOCKED_DOOR
                                                                      || Far(g.X, g.Y, tx, ty) <= Far(x, y, tx, ty) * LOCKED_NEAR_SHARE));

        // 1. The room's battle circle, when it has not started its fight in this copy of the area.
        foreach (var circle in book.Circles.Where(c => Far(x, y, c.X, c.Y) <= ROOM && HereCircle(c)).OrderBy(c => Far(x, y, c.X, c.Y))) {
            var key = "circle|" + circle.Trigger;
            if (Off(circle.Trigger)) {
                continue;
            }

            if ((live?.FiresOf?.Invoke(circle.Trigger) ?? 0) > 0 || Tried(key) >= 1) {
                // Its fight was started before and lost (or left by Dungeon Recall): the room's creatures stand there again and
                // walking into them starts nothing; the circle does. Big Ben, 2026-11-20 21:39-21:44: Mythis lost to Filcher on
                // room 8, came back by Dungeon Recall, stood 20 seconds on each creature with no battle, then sat at the shut
                // Door16 ("Defeat 1 creatures", flagged for Niduus); Idunn the same on room 9 (Gearhead).
                var again = key + "|again";
                if (live?.FoesNear is not { } foesNear || foesNear(circle.X, circle.Y) || Tried(again) >= RESTEPS
                    || !book.Gates.Any(g => g.By == Opener.Beat && Closed(g) && Here(g.Z) && Far(circle.X, circle.Y, g.X, g.Y) <= ROOM)) {
                    continue;
                }

                return new Duty(STEP, circle.X, circle.Y, $"the room's battle circle \"{circle.Volume}\" again", again,
                    "its fight was not won, its creatures start nothing when walked into, and the way on opens only once it is won");
            }

            // The fight is only there to open the floor's door, and that door is open already: a player walks past the
            // circle. Big Ben's eighteenth floor: Door25 opens when the seventeenth floor's fight is won, and Niduus walked
            // straight through floor 18 with no fight (2026-11-17, his guided run).
            if (book.Gates.Any(g => g.By == Opener.Beat && g.Through.Length > 0 && !Closed(g) && Here(g.Z)
                                    && Far(circle.X, circle.Y, g.X, g.Y) <= ROOM && Before(g))) {
                continue;
            }

            return new Duty(STEP, circle.X, circle.Y, $"the room's battle circle \"{circle.Volume}\"", key,
                "each room's fight starts on its battle circle, and the way on opens once it is won");
        }

        var near = book.Gates.Where(g => Closed(g) && Far(x, y, g.X, g.Y) <= ROOM && Here(g.Z)).OrderBy(g => Far(x, y, g.X, g.Y)).ToList();

        // 2. Creatures by a closed door that opens on a fight, or by the room's circle once its fight started.
        foreach (var gate in near.Where(g => g.By == Opener.Beat)) {
            if (live?.FoesNear?.Invoke(gate.X, gate.Y) == true) {
                return new Duty(FIGHT, gate.X, gate.Y, $"the creatures by \"{gate.Object}\"", "beat|" + gate.Object,
                    $"\"{gate.Object}\" opens once the room's creatures are beaten");
            }
        }

        // Only a circle whose fight has started: before that its creatures are not out for a player.
        foreach (var circle in book.Circles.Where(c => Far(x, y, c.X, c.Y) <= ROOM && HereCircle(c) && (live?.FiresOf is null || live.FiresOf(c.Trigger) > 0))) {
            if (live?.FoesNear?.Invoke(circle.X, circle.Y) == true) {
                return new Duty(FIGHT, circle.X, circle.Y, $"the creatures of the room's battle circle \"{circle.Volume}\"", "room|" + circle.Trigger,
                    "the room's creatures are beaten before going on");
            }
        }

        // 3. A spot that opens a door here.
        foreach (var gate in near.Where(g => g.By == Opener.Step && !Off(g.Trigger) && Here(g.VZ) && !Locked(g))) {
            var key = "step|" + gate.Volume;
            if (Tried(key) < TRIES) {
                return new Duty(STEP, gate.VX, gate.VY, $"\"{gate.Volume}\", which opens \"{gate.Object}\"", key,
                    $"stepping on it opens \"{gate.Object}\"");
            }
        }

        // 4a. A puzzle walked through in order (The Ironworks' Gate2, 2026-11-19: four plates stepped down Bird, Moon, Tree,
        // Bug; the TCO7 stood at the shut gate for an hour as only the last check was known): the plate to step on next.
        foreach (var gate in book.Gates.Where(g => g.Sequence.Count > 0 && Closed(g) && !Off(g.Trigger) && !Locked(g)
                                                   && Far(x, y, g.LX, g.LY) <= PUZZLE && Here(g.LZ) && !PastLocked(g.LX, g.LY))
                     .OrderBy(g => Far(x, y, g.LX, g.LY))) {
            if (SequenceNext(gate.Sequence, StateOf) is not { } want) {
                continue;
            }

            var now = StateOf(want.Object);
            var plate = book.Toggles.FirstOrDefault(t => string.Equals(t.Object, want.Object, StringComparison.OrdinalIgnoreCase)
                                                         && string.Equals(t.From, now, StringComparison.OrdinalIgnoreCase));
            if (plate is null) {
                continue;
            }

            var key = $"seq|{want.Object}|{now}";
            if (Tried(key) < TRIES + 2) {
                return new Duty(STEP, plate.X, plate.Y, $"the puzzle plate \"{want.Object}\" (now {now}, next {want.State})", key,
                    $"\"{gate.Object}\" opens once the plates go through their states in order");
            }
        }

        // 4. A puzzle: the plates that are wrong, one at a time, then the lever.
        foreach (var gate in book.Gates.Where(g => g.By == Opener.Click && !g.Pieces && Closed(g) && !Off(g.Trigger) && !Locked(g)
                                                   && Far(x, y, g.LX, g.LY) <= PUZZLE && Here(g.LZ) && !PastLocked(g.LX, g.LY))
                     .OrderBy(g => Far(x, y, g.LX, g.LY))) {
            var wrong = gate.Needs.Where(n => !string.Equals(StateOf(n.Object), n.State, StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var (obj, state) in wrong) {
                var now = StateOf(obj);
                var plate = book.Toggles.FirstOrDefault(t => t.Object == obj && string.Equals(t.From, now, StringComparison.OrdinalIgnoreCase)
                                                             && string.Equals(t.To, state, StringComparison.OrdinalIgnoreCase))
                            ?? book.Toggles.FirstOrDefault(t => t.Object == obj && string.Equals(t.From, now, StringComparison.OrdinalIgnoreCase));
                if (plate is null) {
                    continue;
                }

                var key = $"plate|{obj}|{now}";
                if (Tried(key) < TRIES) {
                    return new Duty(STEP, plate.X, plate.Y, $"the puzzle plate \"{obj}\" (now {now}, needs {state})", key,
                        $"the lever that opens \"{gate.Object}\" works once {string.Join(", ", gate.Needs.Select(n => $"{n.Object} is {n.State}"))}");
                }
            }

            if (wrong.Count == 0 && Tried("lever|" + gate.Lever) < TRIES + 2) {
                return new Duty(CLICK, gate.LX, gate.LY, $"the lever \"{gate.Lever}\", which opens \"{gate.Object}\"", "lever|" + gate.Lever,
                    gate.Needs.Count > 0 ? "the puzzle is right, so the lever now opens the door" : $"pulling it opens \"{gate.Object}\"");
            }
        }

        // 4b. A puzzle whose pieces are clicked themselves, often in a wing far from the lock it opens. The Vault of Ice
        // (Krokotopia): three locks bar the Frost door to the Keeper of the Fang, and each opens from its own wing, where a
        // guardian's defeat brings out the pieces: four obelisks lit in order, two obelisks, three braziers set to Fire, Ice
        // and Storm. Tulkar, Ra, Kurrent and Mythis stood at the shut BirdLock for hours (2026-11-17), as nothing showed
        // what opens it. As a player: the wing's battle circle, its creatures, then each piece not yet right, in order.
        // And a puzzle that opens no door but posts the event his quest step waits on (the Temple of Storms' third puzzle
        // for "Get Smart"), until its pieces are all right.
        var stepPuzzles = (live?.StepEvents ?? []).Select(e => book.EventPuzzles.GetValueOrDefault(e)).Where(g => g is not null
                && g.Needs.Any(n => !string.Equals(StateOf(n.Object), n.State, StringComparison.OrdinalIgnoreCase))
                && !PastLocked(g.LX, g.LY, g) && !g.PieceSpots.Values.Any(p => PastLocked(p.X, p.Y, g)));
        // A far puzzle is his only when its lock stands toward his step. The Calling of 7, 2026-11-19 23:44-00:03: Cyndr, Idunn
        // and Kurrent, on "Weird Science" (Firegut and Clanker, in the lab's first wing), were sent every other second to
        // Katzenstein's Lab's Sun plaque by Gate02, 26,000 away on the far side, and stood still flipping between the two.
        bool TowardStep(Gate g) => live?.Step is not { } s || Far(x, y, g.LX, g.LY) <= PUZZLE
                                   || Far(g.X, g.Y, s.X, s.Y) < Far(x, y, s.X, s.Y);
        foreach (var gate in book.Gates.Where(g => g.Pieces && Closed(g) && !(g.ChainTriggers.Count > 0 ? g.ChainTriggers.All(Off) : Off(g.Trigger)) && Here(g.LZ) && !Locked(g)
                                                   && TowardStep(g)
                                                   && !PastLocked(g.LX, g.LY, g) && !g.PieceSpots.Values.Any(p => PastLocked(p.X, p.Y, g)))
                     .OrderBy(g => Far(x, y, g.LX, g.LY)).Concat(stepPuzzles)) {
            var wing = book.Circles.Where(c => Far(c.X, c.Y, gate.LX, gate.LY) <= ROOM).OrderBy(c => Far(c.X, c.Y, gate.LX, gate.LY)).FirstOrDefault();
            if (wing is not null && (live?.FiresOf?.Invoke(wing.Trigger) ?? 0) == 0 && Tried("circle|" + wing.Trigger) < 1 && !Off(wing.Trigger)) {
                return new Duty(STEP, wing.X, wing.Y, $"the battle circle \"{wing.Volume}\" by the puzzle that opens \"{gate.Object}\"", "circle|" + wing.Trigger,
                    "beating its guardian brings out the puzzle, and the puzzle opens a lock on the way on");
            }

            if (wing is not null && live?.FoesNear?.Invoke(wing.X, wing.Y) == true) {
                return new Duty(FIGHT, wing.X, wing.Y, $"the creatures by the puzzle that opens \"{gate.Object}\"", "room|" + wing.Trigger,
                    "the puzzle comes out once they are beaten");
            }

            // A puzzle another wizard in this copy is setting: he waits out of the way of its pieces, as players in one group
            // let one of them step the plates. Any puzzle of pieces, not only an in-order one: a piece turns each time it is
            // stepped on or pulled, so two wizards on it turn it back (Temple of Storms' moons, 2026-11-21 14:03-14:06:
            // Kitharas Libra, Hydra and Crimes stood 4 minutes on "Part2Moon2" in one copy).
            // Claimed by its pieces, not its gate: Gate02 and Gate02 (2) open from the same four plaques, and Kitharas Consumer
            // set them for "Gate02 (2)" while Rock and Andromeda set them for "Gate02" (2026-11-21 14:22).
            if (live?.ChainMine?.Invoke(PuzzleKey(gate)) is { Mine: false } other) {
                var (wx, wy) = OffPieces(gate, x, y) ?? (x, y);
                return new Duty(WAIT, wx, wy, $"out of the way while {other.Holder} sets the puzzle that opens \"{gate.Object}\"", "wait|" + gate.Object,
                    gate.InOrder
                        ? $"\"{gate.Object}\" opens only once {string.Join(", then ", gate.Needs.Select(n => n.Object))} are set in that order, and two wizards stepping them undo each other"
                        : $"each of its pieces turns every time a wizard steps on or pulls it, so two wizards on it undo each other");
            }

            // In-order pieces all set while the gate stays shut (set before the chain could count them, as before its quest
            // was done): the first is clicked back, so the game's own reset turns them all back and the chain starts over.
            if (gate.InOrder && gate.Needs.Count > 0 && gate.Needs.All(n => string.Equals(StateOf(n.Object), n.State, StringComparison.OrdinalIgnoreCase))
                && gate.PieceSpots.TryGetValue(gate.Needs[0].Object, out var firstAt)) {
                var restartKey = $"piece|{gate.Needs[0].Object}|{StateOf(gate.Needs[0].Object)}|restart";
                if (Tried(restartKey) < TRIES) {
                    return new Duty(CLICK, firstAt.X, firstAt.Y, $"the puzzle piece \"{gate.Needs[0].Object}\" back (all set, but \"{gate.Object}\" stayed shut)", restartKey,
                        $"\"{gate.Object}\" opens only once {string.Join(", then ", gate.Needs.Select(n => n.Object))} are set in that order while it can count them, so it starts over");
                }
            }

            // In-order pieces: one set ahead of an earlier one that isn't is clicked back first, so the chain starts over.
            if (gate.InOrder && gate.Needs.FindIndex(n => !string.Equals(StateOf(n.Object), n.State, StringComparison.OrdinalIgnoreCase)) is var open and >= 0
                && gate.Needs.Skip(open + 1).FirstOrDefault(n => string.Equals(StateOf(n.Object), n.State, StringComparison.OrdinalIgnoreCase)) is { Object: { } early }
                && gate.PieceSpots.TryGetValue(early, out var earlyAt)) {
                var backKey = $"piece|{early}|{StateOf(early)}|back";
                if (Tried(backKey) < TRIES + 2) {
                    return new Duty(CLICK, earlyAt.X, earlyAt.Y, $"the puzzle piece \"{early}\" back (set before its turn)", backKey,
                        $"\"{gate.Object}\" opens only once {string.Join(", then ", gate.Needs.Select(n => n.Object))} are set in that order, so it starts over");
                }
            }

            foreach (var (obj, state) in gate.Needs) {
                var now = StateOf(obj);
                if (string.Equals(now, state, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                // Something set first (the lever the obelisk waits on): that one is clicked first.
                if (gate.PieceFirst.GetValueOrDefault(obj)?.FirstOrDefault(f => !string.Equals(StateOf(f.Object), f.State, StringComparison.OrdinalIgnoreCase)) is { Object: { } pre } first
                    && gate.PieceSpots.TryGetValue(pre, out var preAt)) {
                    var was = StateOf(pre);
                    var preKey = $"piece|{pre}|{was}|for|{obj}";
                    if (Tried(preKey) < TRIES + 2) {
                        return new Duty(CLICK, preAt.X, preAt.Y, $"\"{pre}\" (now {(was.Length > 0 ? was : "unknown")}, needs {first.State} before \"{obj}\" can be set)", preKey,
                            $"\"{obj}\" only turns while {pre} is {first.State}, and \"{gate.Object}\" opens once {string.Join(", then ", gate.Needs.Select(n => $"{n.Object} is {n.State}"))}");
                    }

                    break;
                }

                var key = $"piece|{obj}|{now}";
                if (Tried(key) < TRIES + 2 && gate.PieceSpots.TryGetValue(obj, out var at)) {
                    return new Duty(CLICK, at.X, at.Y, $"the puzzle piece \"{obj}\" (now {(now.Length > 0 ? now : "unknown")}, needs {state})", key,
                        $"\"{gate.Object}\" opens once {string.Join(", then ", gate.Needs.Select(n => $"{n.Object} is {n.State}"))}");
                }

                // The order counts (the obelisks): never a later piece before this one.
                break;
            }
        }

        // 5. A door that opened in this copy of the area (it starts shut): through it to the teleporter on, as a player goes on
        // once the room is done. He beat Big Ben's sixth floor and its door opened, then walked back to the south wall
        // toward Meowiarty's spot for an hour, since the boss is on the same height (his log, 2026-11-16 03:14).
        foreach (var gate in book.Gates.Where(g => g.Through.Length > 0 && !Closed(g) && !Opens(book.Starts.GetValueOrDefault(g.Object) ?? "")
                                                   && Far(x, y, g.X, g.Y) <= ROOM && Here(g.Z) && Before(g) && OurSide(live, g, x, y))
                     .OrderBy(g => Far(x, y, g.X, g.Y))) {
            var key = "through|" + gate.Object;
            if (Tried(key) < TRIES) {
                return new Duty(STEP, gate.TX, gate.TY, $"the teleporter \"{gate.Through}\" past \"{gate.Object}\"", key,
                    $"\"{gate.Object}\" is open now, so the way on is through it");
            }
        }

        return null;

        // On the door's side of its teleporter, not already past it (the next room's landing is near the same door).
        bool Before(Gate g) => ((x - g.TX) * (g.TX - g.X)) + ((y - g.TY) * (g.TY - g.Y)) < 0;
    }

    /// <summary>
    /// Whether a locked gate is opened by the same puzzle pieces as the puzzle being worked: such a gate can never bar the way
    /// to those pieces, as they are set from its near side. Katzenstein's Lab (2026-11-21, after bots-v107): Gate02 and Gate02 (2)
    /// stand 145 apart and open from the same four plaques (the second time round, after Clanker); Gate02 (2), still locked by
    /// "Gate is Enough", counted as a locked door in front of the plaques whenever a Kitharas stood east of x 2030, so the plaque
    /// for Gate02 was dropped, and two steps west it came back: AlchemiZist, Consumer, Jackle and Lumeria turned between the
    /// plaque and "Defeat Clanker" every second for hours.
    /// </summary>
    internal static bool SamePieces(Gate gate, Gate puzzle) =>
        gate is not null && puzzle is not null && !ReferenceEquals(gate, puzzle) && gate.Pieces && puzzle.Pieces
        && gate.PieceSpots.Keys.Any(k => puzzle.PieceSpots.ContainsKey(k));

}
