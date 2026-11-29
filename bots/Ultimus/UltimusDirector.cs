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
using System.Text.Json.Nodes;
using Akka.Actor;
using Imlight.Common;
using Imlight.CoreLib.Game.BotShared;
using Imlight.CoreLib.Game.Groups;
using Imlight.CoreLib.Game.Tools;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.WizardData.Collections;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// Ultimus, the Solo Quester. One Balance wizard named Ultimus who plays the Main Story alone from level 1, the way a
/// player does: it walks everywhere, talks to NPCs, fights, trains and shops. Unlike the Quest Team it welcomes players
/// into its battles and joins a player's battle when the creature its quest needs is in it; it never joins the Quest Team,
/// and the Quest Team keeps out of its way. What it does goes to its own log (logs/ultimus); a quest that can't be done,
/// Ultimus stuck, a fight lost again and again, or a quest taking too long is an issue Ahziael announces, with a debug
/// report (debug/issue-NNNN.txt) detailed enough to fix the quest from. Something odd it notices is logged in pink
/// (ABNORMAL), and what it learns from its mistakes goes to learned.jsonl. QT learns to play as a team, Ultimus learns to
/// play solo; both are the body of the bots to come.
/// </summary>
internal static class UltimusDirector {

    private static readonly System.Threading.Lock s_lock = new();

    // Each seat (Ultimus, and each TCO7 member) is its own Director: these are kept per seat (UltimusSeat).
    private static readonly SeatLocal<IActorRef> s_actorOf = new();
    private static readonly SeatLocal<DateTime> s_retryAtOf = new(() => DateTime.MinValue);

    private static IActorRef s_actor { get => s_actorOf.Value; set => s_actorOf.Value = value; }
    private static DateTime s_retryAt { get => s_retryAtOf.Value; set => s_retryAtOf.Value = value; }

    /// <summary>The seat's team plays (its mini server answers): started once.</summary>
    internal static void EnsureRunning() {
        var seat = UltimusSeat.Current;
        lock (s_lock) {
            if (s_actor is not null || DateTime.UtcNow < s_retryAt || QuestTeam.QuestTeamHost.System is not { } system || QuestTeam.QuestTeamHost.Server is null) {
                return;
            }

            s_actor = system.ActorOf(Props.Create(() => new UltimusDirectorActor(seat)), $"{seat.Key.ToLowerInvariant()}-{Guid.NewGuid():N}");
        }
    }

    /// <summary>The seat's team logs out (the switch is off or its mini server stopped).</summary>
    internal static void Stop(string why) {
        lock (s_lock) {
            if (s_actor is null) {
                return;
            }

            s_actor.Tell(new UltimusDirectorActor.Halt(why));
            s_actor = null;
        }
    }

    /// <summary>The team could not start (its wizards could not be made): tried again in a minute.</summary>
    internal static void Failed(IActorRef actor) {
        lock (s_lock) {
            if (s_actor is not null && s_actor.Equals(actor)) {
                s_actor = null;
                s_retryAt = DateTime.UtcNow.AddMinutes(1);
            }
        }

        actor.Tell(PoisonPill.Instance);
    }

    // ---- the seats' wizards, for the battles (CombatDuelComponent.Ultimus.cs) ----

    private static readonly SeatLocal<List<UltimusMember.Status>> s_membersOf = new(() => []);
    private static readonly SeatLocal<Dictionary<string, IActorRef>> s_actorsOf = new(() => []);

    internal static void Remember(IEnumerable<UltimusMember.Status> members) {
        var seat = UltimusSeat.Current;
        s_membersOf.Value = [.. members];
        foreach (var member in s_membersOf.Value) {
            seat.RememberCharacter(member.CharId);
            if (member.GlobalId != 0) {
                seat.RememberGlobal(member.GlobalId);
            }
        }
    }

    /// <summary>A seat's wizard is in the game under this object id (it changes at each login): battles find it by it.</summary>
    internal static void RememberGlobal(ulong globalId) => UltimusSeat.Current.RememberGlobal(globalId);

    internal static void Forget() {
        UltimusSeat.Current.ForgetGlobal();
        s_membersOf.Value = [];
    }

    /// <summary>
    /// The actor (pretend game) of a seat's wizard: by seat key (what <see cref="RoleOf"/> gives, "Ultimus", "Tulkar", ...),
    /// or by role within the seat the code works for now; null when it is not playing.
    /// </summary>
    internal static IActorRef ActorOf(string keyOrRole) {
        if (keyOrRole is null) {
            return null;
        }

        if (UltimusSeat.ByKey(keyOrRole) is { } seat) {
            return s_actorsOf.Of(seat).GetValueOrDefault(seat.Role);
        }

        return s_actorsOf.Value.GetValueOrDefault(keyOrRole);
    }

    internal static void RememberActors(Dictionary<string, IActorRef> actors) => s_actorsOf.Value = actors;

    /// <summary>Whether any seat (Ultimus or a TCO7 member) is playing now.</summary>
    internal static bool AnyPlaying => UltimusSeat.All.Any(s => s_actorsOf.Of(s).Count > 0);

    // Where each seat is busy: the creature it walks to or fights, in which area, until when.
    private static readonly SeatLocal<Busy> s_busyOf = new();

    private sealed record Busy(IActorRef Zone, float X, float Y, DateTime Until);

    /// <summary>The seat is going for a creature at (x, y), or fighting there (the Director says so each half second).</summary>
    internal static void SetBusy(IActorRef zone, float x, float y) => s_busyOf.Value = zone is null ? null : new Busy(zone, x, y, DateTime.UtcNow.AddSeconds(5));

    /// <summary>
    /// Whether Ultimus (or a TCO7 member) is going for, or fighting, a creature near (x, y) in this area: the Quest Team
    /// picks another creature.
    /// </summary>
    public static bool IsBusyNear(IActorRef zone, float x, float y, float range = 700) {
        if (zone is null) {
            return false;
        }

        foreach (var seat in UltimusSeat.All) {
            if (s_busyOf.Of(seat) is { } busy && busy.Until >= DateTime.UtcNow && zone.Equals(busy.Zone)
                && UltimusPlanner.Far(x, y, busy.X, busy.Y) < range) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Another seat (not the one working now) is going for, or fighting, a creature near (x, y) here.</summary>
    internal static bool OtherSeatBusyNear(IActorRef zone, float x, float y, float range = 500) {
        if (zone is null) {
            return false;
        }

        var me = UltimusSeat.Current;
        foreach (var seat in UltimusSeat.All.Where(s => s != me)) {
            if (s_busyOf.Of(seat) is { } busy && busy.Until >= DateTime.UtcNow && zone.Equals(busy.Zone)
                && UltimusPlanner.Far(x, y, busy.X, busy.Y) < range) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a wizard (by object id) is played by Ultimus's brain (Ultimus or a TCO7 member).</summary>
    public static bool IsUltimus(ulong globalId) => UltimusSeat.OfGlobal(globalId) is not null;

    /// <summary>The seat's wizards as they are now (for .ultimus tp), empty while it is not playing.</summary>
    internal static IReadOnlyList<UltimusMember.Status> Members => s_membersOf.Value;

    /// <summary>The wizards of a given seat as they are now.</summary>
    internal static IReadOnlyList<UltimusMember.Status> MembersOf(UltimusSeat seat) => s_membersOf.Of(seat);

    /// <summary>
    /// The seat key ("Ultimus", "Tulkar", ...) of a wizard played by Ultimus's brain, by its object id, or null for anyone
    /// else. <see cref="ActorOf"/> takes it.
    /// </summary>
    internal static string RoleOf(ulong globalId) => UltimusSeat.OfGlobal(globalId)?.Key;

}

internal sealed partial class UltimusDirectorActor : ReceiveActor, IWithTimers {

    internal sealed record Halt(string Why);

    private sealed record Tick;

    private sealed record Loaded(List<UltimusRoster.Member> Members);

    public ITimerScheduler Timers { get; set; }

    private const double TICK_SECONDS = 0.5;
    // A rival whose fights ran this long on average: he ran out of good cards (more hits), not health.
    private const double LONG_FIGHT_SECONDS = 240;

    private readonly List<UltimusMember.Status> _team = [];
    private readonly List<IActorRef> _actors = [];
    private bool _starting;

    // What each wizard was last sent to (so it is not sent again every tick).
    private readonly Dictionary<int, (UltimusPlanner.Target Target, DateTime At, float X, float Y)> _sent = [];

    // The leader's target and the clicks already made for it.
    private UltimusPlanner.Target _target;
    private DateTime _targetSince = DateTime.UtcNow;
    // The step spot he stands by with nothing offered, and since when (UseHere: an empty spot is left for the next one).
    private (string Key, float X, float Y, DateTime Since) _emptySpot = ("", 0, 0, DateTime.MaxValue);
    private readonly Dictionary<string, (int Times, DateTime Last)> _clicks = [];
    private DateTime _nextClick = DateTime.MinValue;

    private string _leaderZone = "";
    private float _leaderLastX, _leaderLastY;
    private UltimusPlanner.Target _leaderLastTarget;

    // Progress, for the log and the alerts.
    private string _signature = "";
    private DateTime _lastProgress = DateTime.UtcNow;
    private readonly Dictionary<string, QuestRun> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenGoals = [];
    private readonly Dictionary<string, int> _losses = [];
    private readonly Dictionary<string, DateTime> _reported = [];
    private readonly bool[] _wasInBattle = new bool[UltimusRoster.Roles.Length];
    private string _currentQuest;
    private DateTime _nextStatus = DateTime.MinValue;
    private DateTime _nextTraining = DateTime.MinValue;
    private string _doing = "starting";

    private sealed class QuestRun {
        public string Quest = "";
        public string Title = "";
        public string World = "";
        public DateTime Started = DateTime.UtcNow;
        public double Expected;
        public bool SlowTold;
        public bool LimitTold;

        /// <summary>Picked up partway (steps already done when it was first seen: a restart or a resume). Its time is not
        /// the whole quest's, so it is not written down as one (Ultimus's "Finding Out Why in 28 seconds" after a restart
        /// was really about 36 minutes, and the TCO7 were measured against it, 2026-11-16).</summary>
        public bool Partway;

        /// <summary>Time spent fighting for XP to catch up with the quest's level (coach review 2026-11-14: "Payback" was flagged
        /// slow while he levelled from 12 toward 14 for it): not counted against the quest.</summary>
        public double GrindSeconds;

        /// <summary>Time he spent on another quest while holding this one: not counted against this quest either.</summary>
        public double ParkedSeconds;
        public bool BudgetTold;

        internal double Seconds => Math.Max(0, (DateTime.UtcNow - Started).TotalSeconds - GrindSeconds - ParkedSeconds);
    }

    private DateTime _runsCheckedAt = DateTime.UtcNow;

    private string _lastQuestWorked;

    // The seat this Director plays (Ultimus or a TCO7 member): every message is handled as that seat (UltimusSeat.Current),
    // so its files, settings and memories are its own.
    private readonly UltimusSeat _seat;

    protected override bool AroundReceive(Receive receive, object message) {
        using (UltimusSeat.Use(_seat)) {
            return base.AroundReceive(receive, message);
        }
    }

    public override void AroundPreStart() {
        using (UltimusSeat.Use(_seat)) {
            base.AroundPreStart();
        }
    }

    public override void AroundPostStop() {
        using (UltimusSeat.Use(_seat)) {
            base.AroundPostStop();
        }
    }

    public UltimusDirectorActor(UltimusSeat seat = null) {
        _seat = seat ?? UltimusSeat.Ultimus;
        Receive<Halt>(m => {
            Note("Ultimus", $"logs out: {m.Why}.");
            foreach (var actor in _actors) {
                actor.Tell(new UltimusMember.Disconnect(m.Why));
            }

            try {
                MaybeReview(stopping: true);
                // The session's end report (UltimusDirector.Sense.cs).
                WriteSession(_team.Count > 0 ? _team[0] : null, final: true);
            }
            catch (Exception e) {
                Logger.Debug("Ultimus: the review at stopping failed: {0}", Logger.Args(e.Message));
            }

            UltimusDirector.Forget();
            WriteStatus("off", m.Why);
            Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(2), Self, PoisonPill.Instance, Self);
        });
        Receive<Loaded>(OnLoaded);
        Receive<AiWorded>(OnAiWorded);
        Receive<OrderUnderstood>(OnOrderUnderstood);
        Receive<StuckIdea>(OnStuckIdea);
        Receive<Tco7Later>(OnTco7Later);
        Receive<TrueFormRelog>(_ => OnTrueFormRelog());
        Receive<Tick>(_ => {
            try {
                OnTick();
            }
            catch (Exception e) {
                Logger.Error("Ultimus: {0}", Logger.Args(e));
            }
        });
    }

    protected override void PreStart() {
        // His self-tuning limits written once, so they can be opened and set before his first daily review.
        _ = Limits();
        // The real game's trainers, vendors and recipes, read in the background for "how do I train / get" answers.
        UltimusLookup.Warm();
        StartTeam(restart: false);
        base.PreStart();
    }

    private void StartTeam(bool restart) {
        if (_starting) {
            return;
        }

        _starting = true;
        _doing = restart ? "making a new Ultimus" : "logging in";
        var self = Self;
        _ = System.Threading.Tasks.Task.Run(() => {
            var members = restart ? UltimusRoster.Restart() : UltimusRoster.Load();
            // True Form (TrueFormMaker): top level Myth, the best gear and his title, made ready before he logs in; his
            // spells start being read now, for his first fight.
            if (members is not null && UltimusSeat.Current.IsTrueForm) {
                _ = TrueFormPool.Ready;
                foreach (var member in members) {
                    TrueFormMaker.Prepare(member.CharId);
                }
            }

            // Zoom (ZoomMaker): made as True Form is, top level, the best gear and every spell, before he logs in.
            if (members is not null && UltimusSeat.Current.IsScout) {
                _ = TrueFormPool.Ready;
                foreach (var member in members) {
                    ZoomMaker.Prepare(member.CharId);
                    // Savitar starts where Ultimus is in the story (once; SavitarStart).
                    if (UltimusSeat.Current.IsSavitar) {
                        SavitarStart.FromUltimus(member.CharId);
                    }
                }
            }

            self.Tell(new Loaded(members));
        });
    }

    private void OnLoaded(Loaded loaded) {
        _starting = false;
        if (loaded.Members is null) {
            Issue("team", null, "Ultimus could not be made or loaded. The server log says why.");
            UltimusDirector.Failed(Self);

            return;
        }

        UltimusRoster.Remember(loaded.Members);
        _usernames = loaded.Members.Select(m => m.Username).Where(u => !string.IsNullOrEmpty(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _team.Clear();
        _actors.Clear();
        foreach (var member in loaded.Members) {
            var status = new UltimusMember.Status { Role = member.Role, CharId = member.CharId, AccountId = member.AccountId, Name = member.Name };
            _team.Add(status);
            var actor = Context.ActorOf(UltimusMember.Props(member, status), $"member-{member.Role.ToLowerInvariant()}");
            _actors.Add(actor);
        }

        UltimusDirector.Remember(_team);
        UltimusDirector.RememberActors(_team.Select((m, i) => (m.Role, Actor: _actors[i])).ToDictionary(x => x.Role, x => x.Actor));
        Note("Ultimus", $"logs in: {string.Join(", ", _team.Select(m => $"{m.Name} ({m.Role})"))}.");

        // They log in in their order, a moment apart.
        for (var i = 0; i < _actors.Count; i++) {
            Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(1 + (i * 3)), _actors[i], new UltimusMember.Connect(), Self);
        }

        _lastProgress = DateTime.UtcNow;
        Timers.StartPeriodicTimer("tick", new Tick(), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(TICK_SECONDS));
    }

    // ---------------------------------------------------------------------
    // Each half second
    // ---------------------------------------------------------------------

    private void OnTick() {
        if (_team.Count != UltimusRoster.Roles.Length) {
            return;
        }

        // Ahziael's Restart: everyone logs out, four new wizards, in again.
        var restartFile = Path.Combine(UltimusWire.Folder, UltimusWire.RESTART_FILE);
        if (File.Exists(restartFile)) {
            try {
                File.Delete(restartFile);
            }
            catch (IOException) {
                return;
            }

            Note("Ultimus", "Restart asked in Ahziael: Ultimus logs out and a new level 1 Ultimus is made.");
            foreach (var actor in _actors) {
                actor.Tell(PoisonPill.Instance);
            }

            Timers.Cancel("tick");
            UltimusDirector.Forget();
            _runs.Clear();
            _seenGoals.Clear();
            _losses.Clear();
            _stuck.Clear();
            _target = null;
            _currentQuest = null;
            ForgetWorlds();
            ForgetResume();
            _resumeRead = false;
            StartTeam(restart: true);

            return;
        }

        TrackProgress();
        if (DateTime.UtcNow >= _nextStatus) {
            _nextStatus = DateTime.UtcNow.AddSeconds(4);
            WriteStatus("on", null);
        }

        if (_team.Any(m => m.State != "playing" || m.Wizard is null)) {
            _doing = "waiting to be in the game";

            return;
        }

        // True Form never quests: he waits at his spot and helps whoever calls him (UltimusDirector.TrueForm.cs).
        if (_seat.IsTrueForm) {
            TrueFormTick();
            return;
        }

        // What he was in the middle of before a restart, then saved as he goes (UltimusDirector.Resume.cs).
        ReadResume();
        SaveResume();
        ReadAheadTick();
        // The whole-spiral readiness check (UltimusReadiness.cs).
        ReadinessTick();
        FixedTick();
        UsePotions();
        NoticeOddities();
        AnswerPlayers();
        // What he is doing, for ".ultimus why" (UltimusNow).
        UltimusNow.Note(_doing, _lastReasoning, _currentQuest);
        // The TCO7's talk with each other, their team-ups and their link to Ultimus (UltimusDirector.Tco7.cs).
        Tco7Tick(_team[0]);
        // What the TCO7 share and what got them stuck, documented for Ultimus every 10 minutes (UltimusCouncil.cs).
        UltimusCouncil.Tick();
        // Ahziael's "Pause and explain", answered even while paused (UltimusDirector.Story.cs).
        MaybeExplain(_team[0]);
        // Ahziael's "Back to story", and the guardrails' watch (UltimusDirector.Guard.cs).
        MaybeBackToStory();
        GuardTick(_team[0]);
        // Dungeon sense and his session's goals (UltimusDirector.Sense.cs).
        DungeonTick(_team[0]);
        SessionTick(_team[0]);

        // Paused in Ahziael: they stand where they are, logged in (a battle still plays out by itself).
        if (DateTime.UtcNow >= _nextPauseLook) {
            _nextPauseLook = DateTime.UtcNow.AddSeconds(2);
            // The watchdog's pause from before an update is lifted: the update may be the fix (BotShared.WatchdogPause).
            if (BotShared.WatchdogPause.ClearIfUpdated(UltimusWire.Folder, UltimusWire.PAUSE_FILE, WATCHDOG_STOP_FILE)) {
                Note("Ultimus", "a new update is installed since the watchdog stopped him, so the watchdog's pause is lifted and he carries on.", UltimusLink.NOTABLE);
            }

            var paused = File.Exists(Path.Combine(UltimusWire.Folder, UltimusWire.PAUSE_FILE));
            _pausedByWatchdog = paused && BotShared.WatchdogPause.ByWatchdog(UltimusWire.Folder, UltimusWire.PAUSE_FILE);
            if (paused != _paused) {
                _paused = paused;
                Note("Ultimus", paused ? "is paused in Ahziael: it stands still." : "is resumed in Ahziael.");
            }
        }

        if (_paused) {
            _doing = _pausedByWatchdog
                ? "stopped by the watchdog (nothing done for a long time): press Resume in Ahziael"
                : "paused (Ahziael's Pause button)";
            _lastProgress = DateTime.UtcNow;
            for (var i = 0; i < _team.Count; i++) {
                StopWalking(i);
            }

            return;
        }

        // A battle: it plays it out (CombatDuelComponent.Ultimus.cs picks its cards).
        if (HandleBattle()) {
            return;
        }

        // A cutscene: watched to the end (UltimusDirector.Sense.cs).
        if (WatchingCutscene()) {
            return;
        }

        // Anyone reading a dialog: the team waits for them.
        if (_team.Any(m => m.Talking || DateTime.UtcNow - m.LastDialog < TimeSpan.FromSeconds(1))) {
            _doing = "reading a dialog";
            if (_dialogSince == DateTime.MaxValue) {
                _dialogSince = DateTime.UtcNow;
            }

            // Dialogs read to the end: a minute of dialog after dialog with no end is a dialog that never finishes.
            if (DateTime.UtcNow - _dialogSince > TimeSpan.FromSeconds(60)) {
                var stuck = _team.Where(m => m.Talking || DateTime.UtcNow - m.LastDialog < TimeSpan.FromSeconds(1)).Select(m => m.Role).ToList();
                var quest = _currentQuest ?? _target?.Quest;
                Issue("quest", quest, $"A dialog never finishes for {string.Join(", ", stuck)}: it has gone on for over a minute, one dialog after another" +
                                      (_target is null ? "." : $", at \"{_target.What}\"."), key: "dialog|" + quest + "|" + _target?.Key, broken: false, level: UltimusLink.NOTABLE);
            }

            return;
        }

        _dialogSince = DateTime.MaxValue;

        // On a dungeon or tower sigil, counting down: he stands still on it until it takes him in, with whoever stepped on
        // with him. Nothing else is planned, walked or unstuck meanwhile, as a player waits on the pad.
        if (Services.ZoneService.IsCountingDown(_team[0].GlobalId)) {
            if (_doing != "on the sigil, waiting for the countdown") {
                Think("I am on the sigil and its countdown runs: I stay on it, with anyone who joined me, until it takes us in.", "sigil-wait");
            }

            _doing = "on the sigil, waiting for the countdown";
            _lastProgress = DateTime.UtcNow;
            return;
        }

        // Zoom, the quest scout: teleports to his step, and writes up and pushes past a broken one (UltimusDirector.Zoom.cs).
        if (_seat.IsScout && ZoomTick(_team[0])) {
            return;
        }

        // Never stands in one place for ever (UltimusDirector.Stuck.cs).
        LookForStuck();

        // His mood, and once a day what he learned (UltimusDirector.Plans.cs).
        ThinkMood();
        MaybeReview();
        MaybeUndoTuning();

        // Better gear on, and decks that miss new spells redone (UltimusDirector.Gear.cs).
        KeepGearAndDecks();

        var leader = _team[0];
        NoteLeaderZone(leader);
        // Solo tag, the watchdog and his progress file (UltimusDirector.Push.cs).
        PushTick(leader);
        // On the walkable ground, where he loses time, the nightly coach folder (UltimusDirector.Bounds.cs).
        BoundsTick(leader);
        WasteTick(leader);
        // What his time went on, by cause (UltimusDirector.Causes.cs).
        CauseTick(leader);
        MaybeAutoCoach();
        RollDay();
        MaybeWeeklyReport();
        Lead([leader]);
    }

    // ---------------------------------------------------------------------
    // The leader: what to do next
    // ---------------------------------------------------------------------

    private DateTime _dialogSince = DateTime.MaxValue;
    private readonly Dictionary<ulong, DateTime> _stonesUsed = [];
    private readonly List<(DateTime At, string Zone)> _zoneChanges = [];

    // Alone, it needs more in the tank than a team member before a fight: its playbook's Quest.ReadyHealth and ReadyMana.

    private const float SAFE_FROM_MOBS = 900f;

    /// <summary>
    /// Where the leader should stand while not fighting: null when it already stands on a path well away from the
    /// creatures; otherwise the closest walkable path point that is. A street with no walk grid gives null.
    /// </summary>
    private static UltimusPlanner.Target SafeSpot(UltimusMember.Status leader) {
        if (leader.ZoneActor is not { } zone || string.IsNullOrEmpty(leader.Zone)) {
            return null;
        }

        var mobs = MinimapIndex.In(zone).Where(m => m.Kind == MinimapIndex.MOB)
            .Select(m => (m.Object.m_location.X, m.Object.m_location.Y)).ToList();
        if (mobs.Count == 0) {
            return null;
        }

        float Nearest(float x, float y) => mobs.Min(m => UltimusPlanner.Far(x, y, m.X, m.Y));
        var here = new System.Numerics.Vector3(leader.X, leader.Y, leader.Z);
        if (Nearest(leader.X, leader.Y) >= SAFE_FROM_MOBS && Imlight.CoreLib.Game.BotPlayers.BotGround.GoodSpot(leader.Zone, here)) {
            return null;
        }

        var best = Imlight.CoreLib.Game.Zone.Core.ZoneNav.Points(leader.Zone)
            .Where(p => MathF.Abs(p.Z - leader.Z) < 400 && System.Numerics.Vector3.Distance(p, here) < 3000
                        && Nearest(p.X, p.Y) >= SAFE_FROM_MOBS && Imlight.CoreLib.Game.BotPlayers.BotGround.GoodSpot(leader.Zone, p))
            .OrderBy(p => System.Numerics.Vector3.Distance(p, here))
            .Select(p => (System.Numerics.Vector3?) p)
            .FirstOrDefault();

        return best is { } spot
            ? new UltimusPlanner.Target(UltimusPlanner.SPOT, spot.X, spot.Y, "a safe spot off the road, away from the creatures", Key: "safe")
            : null;
    }

    private DateTime _healingAt = DateTime.MinValue;
    private string _buttonFromZone;

    // A Recall or Commons press sent in the last 12 seconds that has not moved him yet.
    private bool ButtonMovePending(UltimusMember.Status leader) {
        var sent = _recallSentAt > _hubPressedAt ? _recallSentAt : _hubPressedAt;
        if (DateTime.UtcNow - sent > TimeSpan.FromSeconds(12)) {
            _buttonFromZone = null;
            return false;
        }

        _buttonFromZone ??= leader.Zone;
        if (!string.Equals(_buttonFromZone, leader.Zone, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        _doing = sent == _recallSentAt ? "recalling to his marked spot" : "using the Commons button";

        return true;
    }

    private void Lead(List<UltimusMember.Status> group) {
        // A short break on a stuck step: sitting down, nothing else for 2 minutes (UltimusDirector.Break.cs).
        if (OnBreak(group[0])) {
            return;
        }

        var leader = group[0];
        // A step just done: a moment, as a player takes (UltimusDirector.Life.cs).
        if (Pausing()) {
            StopWalking(0);
            return;
        }

        // The daily play limit (UltimusDirector.Safety.cs).
        if (RestingForTheDay(leader)) {
            return;
        }

        // One intention at a time (approved 2026-11-14): a Recall or a Commons button press just sent is let finish (the
        // loading and the landing) before anything new is planned or walked; it was cancelled by new walks before.
        if (ButtonMovePending(leader)) {
            StopWalking(0);
            return;
        }

        // Put out of a dungeon copy that still waits for him: back in by Dungeon Recall (UltimusDirector.Comeback.cs).
        if (!WaitingForHelper(leader) && DungeonComeback(leader)) {
            StopWalking(0);
            return;
        }

        // Every new move checked against his mission, with its "because" (UltimusDirector.Guard.cs).
        var target = MissionCheck(leader, PickTarget(group));
        // In a group he goes along with his group mate: their pace, their battles. His own floor duties, stuck fights and
        // set-aside work wait.
        var withGroup = target?.Key?.StartsWith(PARTY_KEY, StringComparison.Ordinal) == true;
        // The wisps a fight just left come before the floor's next duty: they are gone in seconds (UltimusDirector.Smart.cs).
        var afterFightWisp = target?.Key is { } wispKey
                             && (wispKey.StartsWith(WISP_CENTER_KEY, StringComparison.Ordinal) || (wispKey.StartsWith("wisp|", StringComparison.Ordinal)
                                                                                                  && _wispSweep is not null));
        // The way a group mate leads him through a dungeon is kept, to retrace alone later (UltimusDirector.Guided.cs).
        RecordGuided(leader, target);
        if (!withGroup && !afterFightWisp) {
            // A quest thing that did not work with its boss or creatures still standing: they are fought first (BotUseGuards).
            target = GuardFight(leader, target) ?? target;
            // Ten stuck alarms at one spot: the creatures around it first (UltimusDirector.Approach.cs).
            target = ClearAroundFight(leader) ?? target;
            // A step set aside with no other step open: a fight here or a short rest, not the same moves (UltimusDirector.Aside.cs).
            target = AsideWork(leader, target) ?? target;
            // In a dungeon: each floor's battle circle, fight, door spot and puzzle first (UltimusDirector.Rooms.cs).
            target = FloorDuty(leader, target) ?? target;
        }
        // In a group: following the leader or his own decision, where both are, written down closely (UltimusDirector.GroupLog.cs).
        GroupLog(leader, target);
        // Healing first, above all before a fight (UltimusDirector.Health.cs).
        if (HealFirst(group, target)) {
            _healingAt = DateTime.UtcNow;
            return;
        }

        // A fight lost again and again, the "patience" remedy: a few minutes by it first (UltimusDirector.Losses.cs).
        if (WaitingForHelp(leader, target)) {
            if (SafeSpot(leader) is { } calm) {
                WalkTo(0, calm);
            } else {
                StopWalking(0);
            }

            return;
        }

        // Nothing to do for a minute: he sits down (UltimusDirector.Emotes.cs).
        Idle(target is null || target.Kind == UltimusPlanner.WAIT || target.Key?.StartsWith(PARTY_KEY + "with|", StringComparison.Ordinal) == true);

        if (target is null) {
            // Nothing to do this moment: off the road, not standing among the creatures.
            if (SafeSpot(leader) is { } safe) {
                WalkTo(0, safe);
            } else {
                StopWalking(0);
            }

            return;
        }

        // The loop guard: the same area or move again and again with no story progress (UltimusDirector.Safety.cs).
        var newMove = !target.Same(_target) && !(_target is not null && _target.Kind == target.Kind && _target.Key == target.Key);
        if (LoopWatch(leader, target, newMove)) {
            StopWalking(0);
            return;
        }

        if (!target.Same(_target)) {
            // A creature that walks about moves the target, but it is the same step: said once (it was said every second).
            var sameStep = _target is not null && _target.Kind == target.Kind && _target.Key == target.Key;
            _target = target;
            if (!sameStep) {
                _targetSince = DateTime.UtcNow;
                // Where he is and where it is, height and all, and which way between floors (UltimusDirector.Floors.cs).
                Note("Ultimus", $"next: {Describe(target)}. Where: {FloorWords(leader, target)}.");
                ThinkFloor(leader, target);
                // His goals, how much he trusts this plan and what he expects (UltimusDirector.Plans.cs).
                var (confidence, reasons) = Confidence(leader, target);
                ThinkGoals(leader, target, confidence);
                ThinkConfidence(leader, target, confidence, reasons);
                RiskBudget(target, confidence);
                Predict(leader, target);
                // His level and what went wrong here before (UltimusDirector.Push.cs).
                PreCheck(leader, target);
                // A fight is next: each deck made ready for it.
                if (target.Kind == UltimusPlanner.FIGHT) {
                    // Its deck read first, as a player who knows the creature (UltimusScout): shields for what it hits with.
                    UltimusScout.Expect(target.Template);
                    Note("Ultimus", $"knows what it is about to fight: {UltimusScout.OfCreature(target.Template).Describe()}.");
                    // What the game's own data says about it (UltimusGameData, read only).
                    if (UltimusGameData.Creature(target.Template) is { Length: > 0 } data) {
                        Note("Ultimus", $"looks it up in the game's data: {data}.");
                    }
                    ThinkAboutFight(target);
                    ThinkAboutRival(target);
                    // A rival (it beat him twice or more, in a quarter of their fights or more; by its exact template): more
                    // shields and heals.
                    var situation = UltimusScout.SituationOf(target.Template);
                    if (UltimusFoes.Of((uint) Math.Min(target.Template, uint.MaxValue)) is { Lost: >= 2 } rival && rival.Lost * 4 >= rival.Fought) {
                        // Fights that ran over four minutes on average: he ran out of good cards, not health.
                        situation = situation with { Rival = true, LongFights = rival.Fought > 0 && rival.Seconds / rival.Fought >= LONG_FIGHT_SECONDS };
                    }

                    PrepareDecks(situation);
                    // A creature with cheats: its playbook read and his gear for it (UltimusDirector.BossPrep.cs).
                    BossPrep(target);
                }
            }
        }

        if (target.Problem.Length > 0) {
            // A person does not give up on a step at once: it looks about the area first, and only a step that stays unworkable for
            // a while is written up (flagged, never skipped).
            if (!_problemSince.TryGetValue(target.Key, out var since)) {
                _problemSince[target.Key] = since = DateTime.UtcNow;
                Note("Ultimus", $"can't see how to do \"{target.What}\" yet ({target.Problem}): looks around the area before giving up.");
            }

            if (DateTime.UtcNow - since < s_problemPatience) {
                _doing = $"looking around for: {target.What}";
                _lastProgress = DateTime.UtcNow;
                LookAround(leader, target);

                return;
            }

            _doing = $"stuck: {target.What}: {target.Problem}";
            StopWalking(0);
            Issue("quest", target.Quest, $"{target.What}: {target.Problem}.", key: target.Key + "|problem");
            // No way out of this area on record (UltimusDirector.NoWayOut.cs): the Commons button, as a player does.
            NoWayOut(leader, target);

            return;
        }

        _problemSince.Remove(target.Key);

        _doing = Describe(target);
        if (target.Kind == UltimusPlanner.WAIT) {
            if (SafeSpot(leader) is { } aside) {
                WalkTo(0, aside);
            } else {
                StopWalking(0);
            }

            return;
        }

        if (target.Kind == UltimusPlanner.FIGHT) {
            UltimusDirector.SetBusy(leader.ZoneActor, target.X, target.Y);
        }

        var reach = target.Kind switch {
            UltimusPlanner.TALK or UltimusPlanner.OFFER or UltimusPlanner.TRAIN or UltimusPlanner.SHOP => 160f,
            UltimusPlanner.DOOR or UltimusPlanner.SPIRAL or UltimusPlanner.STONE => 140f,
            UltimusPlanner.FIGHT => 40f,
            // A thing to use: within 300 the step itself decides (it clicks what the game offers from there, walks closer
            // when nothing is offered, and fights what guards it). At 25 he never got there: the Frozen Forge stands in its
            // wall and he stopped 135 from its middle for hours.
            UltimusPlanner.USE => 300f,
            _ => 25f,
        };

        var distance = UltimusPlanner.Far(leader.X, leader.Y, target.X, target.Y);
        // The game already offers it (he is in its range): he is there, wherever its middle is. An NPC behind a counter, a
        // door or a thing set into a wall can't be walked onto (the Frozen Forge).
        if (distance > reach && distance <= 300 && target.GlobalId != 0 && leader.Options.ContainsKey(target.GlobalId)) {
            reach = distance;
        }

        // A thing to click with creatures walking about by it: he waits out of reach for an opening (UltimusDirector.Grab.cs).
        if (distance > reach && WaitForOpening(leader, target, distance)) {
            return;
        }

        // A walk-through exit he can't get onto (its point is in a wall) with a door the game offers him right by it: he
        // clicks the door, as a player presses X at a shop front (his log, 2026-11-15: Jack Russell Jewelers).
        if (target.Kind == UltimusPlanner.EXIT && distance > reach && distance <= 300 && UltimusRules.Mode(UltimusRules.OFFERED_DOOR) != UltimusRules.OFF
            && OfferedDoorNear(leader, target) is { } offered) {
            if (UltimusRules.Watching(UltimusRules.OFFERED_DOOR)) {
                UltimusRules.WouldHave(UltimusRules.OFFERED_DOOR, $"opened the door the game offers by the way into {UltimusText.Zone(target.To)}.", target.Key);
                WalkTo(0, target);
                return;
            }

            Think($"I can't walk onto the way into {UltimusText.Zone(target.To)}, but the game offers me the door right by it, so I open it.",
                "offered-door|" + target.Key);
            ClickOnce(0, offered, ["Interact"], "opens the door " + target.What);

            return;
        }

        if (distance > reach) {
            WalkTo(0, target);

            return;
        }

        // There: the walk that got it here is written down as a proven way (RouteMemory).
        if (RouteMemory.Arrived(leader.CharId, leader.Zone, leader.X, leader.Y)) {
            var (legs, stuck) = RouteMemory.Count();
            Note("Ultimus", $"{leader.Name} remembers the walk to \"{target.What}\" in {UltimusText.Zone(leader.Zone)} as a way that works " +
                            $"({legs} known ways, {stuck} stuck spots to walk round).");
        }

        // There: what is done here, one wizard at a time in the team's order.
        switch (target.Kind) {
            case UltimusPlanner.TALK:
                ClickEach(group, target, ["QuestPersonaGoalService", "QuestOfferService", "QuestUnderwayService"],
                    m => HoldsGoal(m, target.Quest, target.Goal));
                break;
            case UltimusPlanner.OFFER:
                ClickEach(group, target, ["QuestOfferService"], m => m.Wizard?.HasQuest(target.Quest) == false
                                                                     && m.Wizard?.HasCompletedQuest(target.Quest) == false);
                break;
            case UltimusPlanner.USE:
                UseHere(group, target);
                break;
            case UltimusPlanner.SPOT:
                // Each of them steps on the spot (an area a quest asks to walk into counts for whoever walks in).
                for (var i = 1; i < group.Count; i++) {
                    if (HoldsGoal(group[i], target.Quest, target.Goal) && UltimusPlanner.Far(group[i].X, group[i].Y, target.X, target.Y) > 25) {
                        WalkTo(_team.IndexOf(group[i]), target);
                    }
                }

                break;
            case UltimusPlanner.FIGHT:
                // Walking onto the creature starts the battle; nothing to click.
                WalkTo(0, target with { X = target.X + 1 });
                break;
            case UltimusPlanner.EXIT:
                IntoExit(leader, target);
                break;
            case UltimusPlanner.DOOR:
                if (leader.Options.ContainsKey(target.GlobalId)) {
                    _doorWait = null;
                    ClickOnce(0, target, ["Interact"], "opens the door " + target.What);
                }
                else {
                    DoorWithoutOptions(leader, target);
                }

                break;
            case UltimusPlanner.SPIRAL:
                if (CanClick(target.Key + "|0")) {
                    Clicked(target.Key + "|0");
                    Note(leader.Role, $"{leader.Name} uses the Spiral Door to {UltimusText.Zone(target.To)}.");
                    _actors[0].Tell(new UltimusMember.WorldTeleport(target.GlobalId, target.To));
                    _leaderLastTarget = target;
                }

                break;
            case UltimusPlanner.TRAIN:
                TrainHere(group, target);
                break;
            case UltimusPlanner.STONE:
                // All four at the stone, then each presses it, so they arrive together.
                if (group.Count < _team.Count || group.Any(m => UltimusPlanner.Far(m.X, m.Y, target.X, target.Y) > 260)) {
                    _doing = "waiting at the street teleporter for the team";
                    StopWalking(0);
                    break;
                }

                if (!_team.All(m => m.Options.ContainsKey(target.GlobalId))) {
                    for (var i = 0; i < _team.Count; i++) {
                        if (!_team[i].Options.ContainsKey(target.GlobalId)) {
                            WalkTo(i, target with { X = target.X - 20 });
                        }
                    }

                    break;
                }

                Note("Ultimus", $"uses {target.What}: it brings it closer to the story quest.");
                for (var i = 0; i < _team.Count; i++) {
                    var option = _team[i].Options[target.GlobalId].FirstOrDefault(o => o.Service == "Interact");
                    Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromMilliseconds(300 + (i * 700)), _actors[i],
                        new UltimusMember.Interact(target.GlobalId, option.Service ?? "Interact", option.Index, target.What), Self);
                }

                _stonesUsed[target.GlobalId] = DateTime.UtcNow;
                if (target.Key.Contains("|obelisk|", StringComparison.Ordinal)) {
                    BotShared.BotObelisks.Pressed(target.GlobalId);
                }

                _nextClick = DateTime.UtcNow.AddSeconds(2.5);
                break;
            case UltimusPlanner.SHOP:
                ShopHere(group, target);
                break;
        }
    }

    private UltimusPlanner.Target PickTarget(List<UltimusMember.Status> group) => WatchTripBounce(group[0], Steady(group, PickLadder(group)));

    // The ladder of rules, in order; the rule that won is kept in _pickSource for the flip-flop breaker (UltimusDirector.Commit.cs).
    private UltimusPlanner.Target PickLadder(List<UltimusMember.Status> group) {
        _pickSource = "";
        var leader = group[0];

        // In a group with a real player (party mode): he goes along with them first (UltimusDirector.Party.cs).
        if (PartyTarget(leader) is { } party) {
            return Source("party", party);
        }

        // A player near him asked for help in a fight, or to be walked through a quest: that first, his story waits
        // (UltimusDirector.Helper.cs, UltimusDirector.Teach.cs).
        if (HelperTarget(leader) is { } helping) {
            return Source("helper", helping);
        }

        if (TeachTarget(leader) is { } teaching) {
            return Source("teach", teaching);
        }

        // Off the main story (an event, a gauntlet, a house, a side world his step does not name): leaving it comes
        // first. Then a wrong area the way went to: back out the same way (UltimusDirector.Bounds.cs).
        if (LeaveOffStory(leader) is { } leave) {
            return Source("leave-off-story", leave);
        }

        if (BackOut(leader) is { } backOut) {
            return Source("back-out", backOut);
        }

        // The wisps a won fight left, picked up (UltimusDirector.Smart.cs).
        if (WispAfterFight(leader) is { } wisp) {
            return Source("wisp-after-fight", wisp);
        }

        // Training: when someone has spells waiting and the team is in Wizard City (or two spells wait), a trip to Ravenwood.
        // He marks his spot first, and recalls back after (UltimusDirector.Push.cs).
        // Side trips each have a time budget, and close for a while after one runs over it or an off-track alarm
        // (UltimusDirector.Guard.cs).
        // His planned spell just opened up (pinned in Ahziael or not): he goes now, even while side trips wait (once for it).
        // Inside a school house with a teacher of a waiting lesson: he trains there and then (a school house is a private
        // copy, which closes side trips like a dungeon; his log, 2026-11-21 13:56 and 14:22: he walked into the Life school
        // for Imp, side trips were closed in there, so the story walked him straight out again, twice, and the trip bounce
        // set training aside for an hour).
        // Zoom never trains: his spellbook is given (ZoomSpells).
        if (!_seat.IsScout && (SideTripsOpen || PlannedTrainingReady(group) || InTrainerRoom(group)) && SideTrip(TrainingTarget(group), "training") is { } training) {
            MarkBeforeTrip(leader, training);
            return Source("training", training);
        }

        // Shopping: better gear one of them can pay for, at a shop in this world (in push mode, only when it is worth it).
        if (SideTripsOpen && ShopAllowed(leader) && SideTrip(NotMidStep(ShoppingTarget(group)), "shopping") is { } shopping) {
            MarkBeforeTrip(leader, shopping);
            return Source("shopping", shopping);
        }

        // Little room in the backpack: he sells what he won't wear at a shop here (UltimusDirector.Life.cs).
        // The Bazaar pays far more than a shop: there first when it is on and he is in Wizard City anyway (UltimusDirector.Life.cs).
        if (SideTripsOpen && SideTrip(NotMidStep(BazaarSellTarget(group)), "selling") is { } bazaarSelling) {
            return Source("bazaar-selling", bazaarSelling);
        }

        if (SideTripsOpen && SideTrip(SellTarget(group), "selling") is { } selling) {
            return Source("selling", selling);
        }

        // A clear upgrade at the Bazaar he can pay for past his reserve (in push mode, only when shopping is allowed).
        if (SideTripsOpen && ShopAllowed(leader) && SideTrip(NotMidStep(BazaarTarget(group)), "bazaar") is { } bazaar) {
            MarkBeforeTrip(leader, bazaar);
            return Source("bazaar", bazaar);
        }

        // His treasure card plan for the hard fights ahead, bought at the Bazaar when three or more are missing (UltimusDirector.CardPlan.cs).
        if (SideTripsOpen && ShopAllowed(leader) && SideTrip(NotMidStep(BazaarCardsTarget(group)), "treasure cards") is { } bazaarCards) {
            MarkBeforeTrip(leader, bazaarCards);
            return Source("bazaar-cards", bazaarCards);
        }

        // A few treasure cards for tough fights from a treasure card vendor in this area (UltimusDirector.Cards.cs).
        if (SideTripsOpen && ShopAllowed(leader) && SideTrip(NotMidStep(TreasureCardTarget(group)), "treasure cards") is { } cards) {
            MarkBeforeTrip(leader, cards);
            return Source("treasure-cards", cards);
        }

        NoSideTrip();

        RecallAfterTrip(leader);

        _currentQuest = UltimusPlanner.PickQuest(_team);
        NoteWorld(_currentQuest);
        // The TCO7 council's word on this quest, kept in mind from the start (UltimusCouncil.cs).
        if (_currentQuest is not null && !_councilHeard.Contains(_currentQuest) && UltimusCouncil.FactsFor(_currentQuest) is { Count: > 0 } council) {
            _councilHeard.Add(_currentQuest);
            Think($"Heads-up on {UltimusText.Title(_currentQuest)}: {string.Join(" ", council.Take(3))}", "council|" + _currentQuest);
        }
        if (_currentQuest is not null) {
            var target = UltimusPlanner.ForQuest(group, _currentQuest);
            // A step he can't place: the area or person the quest's own words name, followed until he gets there
            // (UltimusDirector.Sense.cs).
            if (FollowHint(leader, target) is { } following) {
                return Source("hint-follow", following);
            }

            if (HintFromText(leader, target) is { } hint) {
                return Source("hint-from-text", hint);
            }

            if (target is not null) {
                foreach (var old in _stonesUsed.Where(s => DateTime.UtcNow - s.Value > TimeSpan.FromSeconds(90)).Select(s => s.Key).ToList()) {
                    _stonesUsed.Remove(old);
                }

                // In a dungeon, the dungeon's own quest first: it opens the way to the story's step (UltimusDirector.Smart.cs).
                if (DungeonQuestFirst(group, target) is { } dungeonStep) {
                    return Source("dungeon-first", TopUpBeforeFight(leader, dungeonStep) ?? dungeonStep);
                }

                // Anywhere: a way that opens with a quest he holds, that quest first (BotGates).
                if (GateQuestFirst(group, target) is { } gateStep) {
                    return Source("gate-first", TopUpBeforeFight(leader, gateStep) ?? gateStep);
                }

                // A quest fight lost again and again: a side quest of his level first (never farming creatures for XP).
                if (LevelFirst(leader, target) is { } xp) {
                    return Source("level-first", xp);
                }

                // Another quest's step right by him first, and a wisp before a fight (UltimusDirector.Smart.cs).
                if (WhileHere(group, target) is { } here) {
                    return Source("while-here", TopUpBeforeFight(leader, here) ?? here);
                }

                if (TopUpBeforeFight(leader, target) is { } topUp) {
                    return Source("top-up", topUp);
                }

                return Source("story", UltimusPlanner.Shortcut(leader, target, _stonesUsed.Keys) ?? target);
            }
        }

        // Nobody here has a story quest: the next one, from whoever gives it.
        if (UltimusPlanner.NextQuest(leader.Wizard) is var (quest, giver)) {
            return Source("next-quest", UltimusPlanner.ForGiver(leader, quest, giver));
        }

        // Under-leveled for the next story quest: he fights creatures for the XP, as a player does. UltimusDirector.Push.cs.
        if (_currentQuest is null && UltimusPlanner.LevelBlocked(leader.Wizard) is var (blocked, level)) {
            return Source("level-gate", XpTarget(leader, level, $"'{UltimusText.Title((string) blocked.m_questName)}' needs level {level}", gate: true));
        }

        // The whole story played, to the last world the data has: they stop (paused, so Ahziael's Resume or Restart decides).
        if (_currentQuest is null && UltimusPlanner.FinishedLastWorld(leader.Wizard, out var lastWorld)) {
            Note("Ultimus", $"MAIN STORY COMPLETE: the last world, {lastWorld}, is done ({DateTime.Now.ToString("dddd d MMMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture)}). " +
                         "The team stops here.", UltimusLink.COMMAND);
            UltimusLink.Send(new UltimusRequest { Op = "quest", Event = "story done", Quest = "", Title = "Main Story", Text = $"finished with {lastWorld}; the team stopped" });
            try {
                File.WriteAllText(Path.Combine(UltimusWire.Folder, UltimusWire.PAUSE_FILE), "Main Story complete");
            }
            catch (IOException) {
                // Paused next look anyway: the note says it.
            }

            _paused = true;
            _doing = "finished the Main Story; stopped";
            Milestone("story", $"Ultimus finished the whole Main Story, to {lastWorld}.");

            return null;
        }

        // No quest offered at all: a dungeon the story needs that was left undone ("It's Alive!" before "Fetch Bones!").
        if (_currentQuest is null && BotShared.BotStory.SkippedDungeon(leader.Wizard) is var (dungeon, missed)
            && UltimusPlanner.Travel(leader, dungeon, $"back into {World.ZoneNames.Shown(dungeon)} for \"{QuestGuide.QuestTitle(missed)}\", which the story needs and I skipped", "skipped-dungeon") is { } trip) {
            return Source("skipped-dungeon", trip);
        }

        if (_currentQuest is null) {
            _doing = "no World or Story quest is left to get";
            Issue("team", null, "There is no World or Story quest left for the team to get. If they have not reached the last world, " +
                                "the next quest's giver or its requirements are the problem.", key: "nothing-left|" + leader.Zone);
        }

        return null;
    }

    private string _storyWorld;

    // A new world's story begun: the last one is done, bookmarked in the quest log with the date and time.
    private void NoteWorld(string quest) {
        if (string.IsNullOrEmpty(quest) || QuestTemplateCollection.GetQuestByName(quest) is not { } template || !QuestStory.IsMain(template)) {
            return;
        }

        var world = QuestStory.WorldOf(template);
        if (string.IsNullOrEmpty(world) || string.Equals(world, _storyWorld, StringComparison.OrdinalIgnoreCase)) {
            return;
        }

        if (_storyWorld is not null) {
            var at = DateTime.Now.ToString("dddd d MMMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            Note("Ultimus", $"WORLD COMPLETE: {_storyWorld} on {at}; on to {world}.");
            Milestone("world", $"Ultimus finished {_storyWorld}'s story on {at} at level {_team[0].Wizard?.MagicSchoolBehavior?.Level ?? 0}; on to {world}.");
            UltimusJournal.Write(UltimusJournal.WORLD, $"Finished the story of {WorldName(_storyWorld)} at level {_team[0].Wizard?.MagicSchoolBehavior?.Level ?? 0}.",
                WorldName(_storyWorld), "", WorldName(_storyWorld), 1);
            Count("worlds completed");
            Announce(SAY_MOMENT, $"I just finished the story of {WorldName(_storyWorld)}! On to {WorldName(world)}!", urgent: true);
            UltimusLink.Send(new UltimusRequest { Op = "quest", Event = "world done", Quest = _storyWorld, Title = $"World {_storyWorld}",
                Text = $"story finished on {at}; the team goes on to {world} (levels {string.Join(", ", _team.Select(m => $"{m.Role} {m.Wizard?.MagicSchoolBehavior?.Level ?? 0}"))})" });
        }

        UltimusJournal.Write(UltimusJournal.WORLD, $"Started {WorldName(world)}'s story at level {_team[0].Wizard?.MagicSchoolBehavior?.Level ?? 0}.",
            WorldName(world), "", WorldName(world));
        Snapshot(world);
        WorldStarted(world, _team[0].Wizard?.MagicSchoolBehavior?.Level ?? 0);
        NewWorldGearCheck(_team[0], world);
        ReadAhead(world);
        _storyWorld = world;
    }

    private List<string> _usernames = [];

    // A copy of the team's accounts and wizards before each new world, saved as Account Transfer files in the Ultimus
    // folder's Snapshots, so a broken world can be undone by loading one in Ahziael's Account Transfer tab.
    private void Snapshot(string world) {
        var names = _usernames.ToList();
        var folder = Path.Combine(UltimusWire.Folder, "Snapshots");
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm", System.Globalization.CultureInfo.InvariantCulture);
        _ = System.Threading.Tasks.Task.Run(async () => {
            try {
                Directory.CreateDirectory(folder);
                foreach (var username in names) {
                    var file = await global::Imlight.RemoteAdmin.AccountTransfer.ExportAsync(Tools.RemoteAdmin.RemoteAdminServer.PlayerDatabaseHttp(), username, "Ultimus", null);
                    var path = Path.Combine(folder, $"{stamp} before {world} - {username}{(global::Imlight.RemoteAdmin.AccountTransfer.EXTENSION)}");
                    await File.WriteAllBytesAsync(path, global::Imlight.RemoteAdmin.AccountTransfer.ToBytes(file));
                    Note("Ultimus", $"SNAPSHOT before {world}: saved {Path.GetFileName(path)}.", UltimusLink.COMMAND);
                }
            }
            catch (Exception ex) {
                Note("Ultimus", $"could not save the snapshot before {world}: {ex.Message}", UltimusLink.NOTABLE);
            }
        });
    }

    // The training trip goes to another world (Krokotopia's Balance school from Dragonspyre): it gets twice the side-trip time.
    private bool _trainingFar;

    private uint _plannedReadyId;
    private DateTime _plannedCheckAt = DateTime.MinValue;
    private DateTime _plannedBypassUntil = DateTime.MinValue;
    private readonly HashSet<uint> _plannedBypassUsed = [];

    /// <summary>
    /// The next spell of his training plan (pinned in Ahziael, or the one his fights chose) can be learned now: he says so and
    /// goes. Side trips closed after one ran long don't hold it back, once for each spell (never out of a dungeon or while
    /// healing).
    /// </summary>
    private bool PlannedTrainingReady(List<UltimusMember.Status> group) {
        var me = group.Count > 0 ? group[0] : null;
        if (me?.Wizard is null || me.Wizard.ZoneIsInstance || DateTime.UtcNow - _healingAt < TimeSpan.FromSeconds(5)) {
            return false;
        }

        if (DateTime.UtcNow >= _plannedCheckAt) {
            _plannedCheckAt = DateTime.UtcNow.AddSeconds(30);
            var next = BotTrainingPlan.NextId(me.Wizard, me.CharId);
            var lesson = next == 0 ? null : UltimusTraining.Learnable(me).FirstOrDefault(x => x.SpellId == next);
            var ready = lesson?.SpellId ?? 0u;
            if (ready != 0 && ready != _plannedReadyId) {
                _nextTraining = DateTime.MinValue;
                Note("Ultimus", $"TRAINING: his planned spell {lesson.Spell} can be learned now: goes to train it right away.", UltimusLink.NOTABLE);
                Think($"The spell I've been working toward, {lesson.Spell}, just opened up for me. I'm going to train it right away.", "planned-open|" + ready);
            }

            _plannedReadyId = ready;
        }

        if (_plannedReadyId == 0) {
            return false;
        }

        if (SideTripsOpen) {
            return true;
        }

        if (_plannedBypassUsed.Add(_plannedReadyId)) {
            _plannedBypassUntil = DateTime.UtcNow.AddMinutes(10);
            Note("Ultimus", "TRAINING: side trips are on hold, but his planned spell goes first (once).");
        }

        return DateTime.UtcNow < _plannedBypassUntil;
    }

    /// <summary>
    /// He stands in a private copy that is not a dungeon (a school house) where the teacher of a lesson waiting for one of
    /// the team stands: training there is not a trip out of anything, so it goes ahead even while side trips are closed.
    /// </summary>
    private bool InTrainerRoom(List<UltimusMember.Status> group) {
        var me = group.Count > 0 ? group[0] : null;
        if (me?.Wizard?.ZoneIsInstance != true || string.IsNullOrEmpty(me.Zone) || OverlayQuestRoute.IsDungeon(me.Zone)
            || DateTime.UtcNow - _healingAt < TimeSpan.FromSeconds(5)) {
            return false;
        }

        // Looked up again every 10 seconds at most (the trainers' lists are long).
        if (_trainerRoomLook is { } look && look.Zone == me.Zone && DateTime.UtcNow < look.Until) {
            return look.Yes;
        }

        var yes = group.Any(m => UltimusTraining.Learnable(m).Any(x => OverlayQuestTracker.SameZone(x.Zone, me.Zone)));
        _trainerRoomLook = (me.Zone, yes, DateTime.UtcNow.AddSeconds(10));

        return yes;
    }

    private (string Zone, bool Yes, DateTime Until)? _trainerRoomLook;

    private UltimusPlanner.Target TrainingTarget(List<UltimusMember.Status> group) {
        SayTrainingPlan(group[0]);
        if (DateTime.UtcNow < _nextTraining) {
            return _target?.Kind == UltimusPlanner.TRAIN ? _target : null;
        }

        var lessons = group.Select(m => (Member: m, Lessons: UltimusTraining.Learnable(m))).Where(x => x.Lessons.Count > 0).ToList();
        if (lessons.Count == 0) {
            _nextTraining = DateTime.UtcNow.AddSeconds(30);

            return null;
        }

        var leader = group[0];

        // Never out of a dungeon for it: the trip waits until they are out. A school house is a private copy too, but it is
        // where the teachers stand, not a dungeon: inside one he trains.
        if (group.Any(m => m.Wizard?.ZoneIsInstance == true && !TrainerRoom(m.Zone))) {
            return null;
        }

        bool TrainerRoom(string zone) => !string.IsNullOrEmpty(zone) && !OverlayQuestRoute.IsDungeon(zone)
            && lessons.Any(l => l.Lessons.Any(x => OverlayQuestTracker.SameZone(x.Zone, zone)));

        // A trainer right here: trained on the way. Otherwise a trip to Ravenwood when in Wizard City or when three wait.
        var here = lessons.SelectMany(l => l.Lessons.Where(x => OverlayQuestTracker.SameZone(x.Zone, leader.Zone)).Select(x => (l.Member, Lesson: x))).FirstOrDefault();
        var inWizardCity = (leader.Zone ?? "").StartsWith("WizardCity/", StringComparison.OrdinalIgnoreCase);
        // A spell of his training plan (what his fights showed he needs) is worth the trip on its own.
        var planned = lessons.Any(l => l.Lessons.Any(x => x.SpellId == BotTrainingPlan.NextId(l.Member.Wizard, l.Member.CharId)));
        if (here.Lesson is null && !inWizardCity && !planned && lessons.Sum(l => l.Lessons.Count) < 3) {
            _nextTraining = DateTime.UtcNow.AddSeconds(30);

            return null;
        }

        // No trainer here: to the area of the lessons waiting (a school house, Krokotopia's Balance school), not always
        // Ravenwood's square, where most teachers don't stand.
        if (here.Lesson is null) {
            var tripZone = UltimusTraining.TripZone(lessons.SelectMany(l => l.Lessons).Select(x => x.Zone), leader.Zone);
            _trainingFar = !string.Equals(tripZone.Split('/')[0], (leader.Zone ?? "").Split('/')[0], StringComparison.OrdinalIgnoreCase);
            if (!OverlayQuestTracker.SameZone(tripZone, leader.Zone)) {
                return UltimusPlanner.Travel(leader, tripZone, "training");
            }
        }

        // The first lesson in the team's order here; its trainer's spot.
        var (member, lesson) = here.Lesson is not null ? here
            : lessons.SelectMany(l => l.Lessons.Where(x => OverlayQuestTracker.SameZone(x.Zone, leader.Zone)).Select(x => (l.Member, Lesson: x))).FirstOrDefault();
        if (lesson is null) {
            _nextTraining = DateTime.UtcNow.AddSeconds(30);

            return null;
        }

        var live = MinimapIndex.In(leader.ZoneActor);
        var trainer = live.FirstOrDefault(m => m.Template == lesson.TrainerTemplate);
        var (x, y) = trainer is null ? (lesson.X, lesson.Y) : (trainer.Object.m_location.X, trainer.Object.m_location.Y);

        return new UltimusPlanner.Target(UltimusPlanner.TRAIN, x, y, $"{member.Name} trains {lesson.Spell}", Template: lesson.TrainerTemplate,
            GlobalId: trainer?.Object.m_globalID.Full ?? 0, Key: $"train|{member.Role}|{lesson.SpellId}");
    }

    // ---------------------------------------------------------------------
    // Clicking things
    // ---------------------------------------------------------------------

    private bool CanClick(string key) {
        if (DateTime.UtcNow < _nextClick) {
            return false;
        }

        return !_clicks.TryGetValue(key, out var done) || DateTime.UtcNow - done.Last > CLICK_AGAIN;
    }

    // Quick hands: a click a second at most, the same thing clicked again after 12 seconds when it did nothing.
    private static readonly TimeSpan CLICK_AGAIN = TimeSpan.FromSeconds(12);

    // When each member last pressed a teleporter, and how long every teleporter sleeps after one (1.5 s delay + 5 s cool
    // down by default, and a little more).
    private readonly Dictionary<int, DateTime> _padPressedAt = [];
    private static readonly TimeSpan PAD_REST = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan s_resendWalk = TimeSpan.FromSeconds(8);

    private void Clicked(string key) {
        _nextClick = DateTime.UtcNow.AddSeconds(1);
        _clicks[key] = (_clicks.TryGetValue(key, out var done) ? done.Times + 1 : 1, DateTime.UtcNow);
    }

    private int TimesClicked(string key) => _clicks.TryGetValue(key, out var done) ? done.Times : 0;

    // Each wizard who needs to, in the team's order, clicks the NPC's option once it is in range of it.
    private void ClickEach(List<UltimusMember.Status> group, UltimusPlanner.Target target, string[] services,
                           Func<UltimusMember.Status, bool> needs) {
        foreach (var member in group) {
            if (!needs(member)) {
                continue;
            }

            var index = _team.IndexOf(member);
            var key = $"{target.Key}|{index}";
            if (UltimusPlanner.Far(member.X, member.Y, target.X, target.Y) > 200 && !member.Options.ContainsKey(target.GlobalId)) {
                WalkTo(index, target with { X = target.X - 40 });

                return;
            }

            if (!member.Options.TryGetValue(target.GlobalId, out var options)) {
                // Not sent its options yet: a step closer.
                if (UltimusPlanner.Far(member.X, member.Y, target.X, target.Y) > 80) {
                    WalkTo(index, target with { X = target.X - 30 });
                }
                else if (WrongPerson(member, target)) {
                    return;
                }
                else if (TimesClicked(key) == 0 && DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(90)) {
                    Issue("quest", target.Quest, $"{target.What}: {member.Name} stands next to the NPC, but it offers nothing to click.",
                        key: key + "|nooptions");
                }

                return;
            }

            var matching = services.SelectMany(s => options.Where(o => string.Equals(o.Service, s, StringComparison.OrdinalIgnoreCase))).ToList();
            // A same-name copy that offers only its own quest chat (offer or underway), never the step's talk, is someone else
            // of that name too (his log, 2026-11-15: the roof's Watson offered "underway" talk 9 times while "Weird Science"
            // wanted the Watson of Katzenstein's Lab). BotPeople.OfferedNothing only ever marks a copy, never the step's own person.
            if (target.Kind == UltimusPlanner.TALK && !matching.Any(o => string.Equals(o.Service, "QuestPersonaGoalService", StringComparison.OrdinalIgnoreCase))
                && WrongPerson(member, target)) {
                return;
            }

            var option = BotOptions.Pick(matching, target.Quest, TimesClicked(key), target.Goal, member.CharId);
            if (option.Service is null) {
                if (WrongPerson(member, target)) {
                    return;
                }

                if (DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(40)) {
                    Issue("quest", target.Quest, $"{target.What}: the NPC only offers {string.Join(", ", options.Select(o => o.Service))} to {member.Name}, " +
                                                 "not the quest.", key: key + "|wrongoptions");
                }

                continue;
            }

            if (!CanClick(key)) {
                if (TimesClicked(key) >= 3) {
                    Issue("quest", target.Quest, $"{target.What}: {member.Name} talked to the NPC {TimesClicked(key)} times and the step did not finish.",
                        key: key + "|nofinish");
                }

                return;
            }

            Clicked(key);
            Note(member.Role, $"{member.Name} talks to them ({option.Service}).");
            _actors[index].Tell(new UltimusMember.Interact(target.GlobalId, option.Service, option.Index, target.What));
            // Talking can take the leader somewhere (Merle Ambrose sends a new wizard on to Unicorn Way): the others, left
            // behind, then talk to the same NPC to follow.
            if (index == 0) {
                _leaderLastTarget = target;
            }

            return;
        }
    }

    // A same-name person who offers nothing for the step is not the one it means (BotPeople.OfferedNothing): he says so and
    // looks for the right one (his log, 2026-11-15: two Baxters in The Ironworks, and he waited by the wrong one).
    private bool WrongPerson(UltimusMember.Status member, UltimusPlanner.Target target) {
        if (target.Kind != UltimusPlanner.TALK || !BotShared.BotPeople.OfferedNothing(member.ZoneActor, target.Key, target.Template, target.GlobalId, _team.IndexOf(member))) {
            return false;
        }

        Note("Ultimus", $"{target.What}: the person here has the same name but offers nothing for this step: not the one it means; looks for the right one.",
            UltimusLink.NOTABLE);
        Think($"The one I'm standing next to has the right name but has nothing for \"{target.What}\", so it must be someone else of that name. " +
              "I look for where the right one stands.", "wrongperson|" + target.Key);
        _target = null;
        return true;
    }

    private void ClickOnce(int index, UltimusPlanner.Target target, string[] services, string what) {
        var member = _team[index];
        var key = $"{target.Key}|{index}";
        if (!CanClick(key)) {
            return;
        }

        if (!member.Options.TryGetValue(target.GlobalId, out var options)) {
            WalkTo(index, target with { X = target.X - 20 });

            return;
        }

        var option = BotOptions.Pick([.. services.SelectMany(s => options.Where(o => string.Equals(o.Service, s, StringComparison.OrdinalIgnoreCase)))],
            target.Quest, TimesClicked(key), target.Goal, member.CharId);
        if (option.Service is null) {
            option = options.FirstOrDefault();
        }

        Clicked(key);
        Note(member.Role, $"{member.Name} {what}.");
        _actors[index].Tell(new UltimusMember.Interact(target.GlobalId, option.Service ?? "Interact", option.Index, what));
        if (index == 0) {
            _leaderLastTarget = target;
        }
    }

    // A thing to use where the quest arrow points: each wizard who needs it clicks what offers "Interact" near the spot.
    private void UseHere(List<UltimusMember.Status> group, UltimusPlanner.Target target) {
        foreach (var member in group.Where(m => HoldsGoal(m, target.Quest, target.Goal))) {
            var index = _team.IndexOf(member);
            // Only what it hasn't used for the step yet; a spot with nothing left is done, and it goes on to the next.
            var everything = member.Options.Where(o => o.Value.Any(s => s.Service == "Interact")).Select(o => o.Key).ToList();
            var usable = everything.Where(id => !BotCollect.HasUsed(member.CharId, target.Quest, target.Goal, id)).ToList();
            // Searching the area for more to pick up (his PC log, 2026-11-14, "Get Some Bling": he picked up the one at the
            // quest arrow's spot and then stood there for 12 minutes, caught by Hall Servants again and again): what he
            // passes on the way that he hasn't used for the step is used, as a player picks up what they find.
            var searching = _collectSearch.TryGetValue(target.Key, out var searchSince);
            // Searching ends after 10 minutes: the step is planned again from the start (the arrow, the step's area), not
            // searched for 10 hours (his PC log, 2026-11-14: the Entrance Hall, "Taking it to the Tuts"). 6 minutes, not
            // 10.
            if (searching && DateTime.UtcNow - searchSince > TimeSpan.FromMinutes(6)) {
                _collectSearch.Remove(target.Key);
                UltimusPlanner.SetAside(target.Key, TimeSpan.FromMinutes(2));
                Think($"I looked around for 6 minutes and found nothing more for {target.What}. I stop searching and work the step out " +
                      "again from the start: where its arrow points and which area it is in.", "search-end|" + target.Key);

                return;
            }

            if (searching && usable.Count == 0) {
                if (DateTime.UtcNow - searchSince > TimeSpan.FromMinutes(3)) {
                    NoteUseDud(index, member, target);
                    Issue("quest", target.Quest, $"{target.What}: {member.Name} used what was at the quest arrow's spot and looked around the area " +
                                                 "for 3 minutes without finding more to use.", key: target.Key + "|nothingtouse");
                }

                _doing = $"looking around the area for more: {target.What}";
                LookAround(member, target);

                return;
            }

            // A thing the game already offers him here is clicked from where he stands: the Frozen Forge in Odji's Chamber
            // stands in its own wall, so he never got within 120 of its middle and stood 134 away for minutes, offered it
            // the whole time (his PC log, 2026-11-14). A player clicks what lights up.
            var far = UltimusPlanner.Far(member.X, member.Y, target.X, target.Y);
            // By it for 10 seconds and the game offers nothing to click: with creatures by it, they are fought first and it is
            // tried again.
            if (index == 0 && far <= 300 && _useNear.Key != target.Key) {
                _useNear = (target.Key, DateTime.UtcNow);
            }

            // Nothing offered at this spot for 20 seconds, standing right by it: the spot is written off for now and he goes
            // on to the step's next spot, as a player walks from one gem to the next (17 of the Kitharas Family stood at
            // one empty spot of the Hall of Champions for "Get Some Bling" for 7 hours on 2026-11-20, 0 of 4 gemstones,
            // while the hall has 23 gem spots). When every spot is written off, they all start over (BotCollect.Order).
            // Before the creatures-by-it check: they chased the Hall Servants by the empty spot and came back to it, again and
            // again (bots-v82). Only for a step with several spots: a single thing (the Frozen Forge) still has its guards fought.
            if (everything.Count == 0 && far <= 120 && index == 0
                && (_emptySpot.Key != target.Key || UltimusPlanner.Far(_emptySpot.X, _emptySpot.Y, target.X, target.Y) > 1)) {
                _emptySpot = (target.Key, target.X, target.Y, DateTime.UtcNow);
            }

            if (everything.Count == 0 && far <= 120 && index == 0 && !target.Key.EndsWith("|order", StringComparison.Ordinal) && DateTime.UtcNow - _emptySpot.Since > TimeSpan.FromSeconds(20)
                && QuestStepSpots.UsageObjects(member.Zone ?? "", target.Quest, target.Goal) is { Count: > 1 }
                && !BotCollect.HasDone(member.CharId, target.Quest, target.Goal, target.X, target.Y)) {
                // For the whole group: the planner sends them to a spot any of them still has open.
                foreach (var holder in group) {
                    BotCollect.SpotDone(holder.CharId, target.Quest, target.Goal, target.X, target.Y);
                }

                Note(member.Role, $"{member.Name} finds nothing to use at this spot for {target.What}: on to the next spot.");
                Think($"There is nothing to use here for \"{target.What}\" right now. It can be at another of the step's spots, " +
                      "so I go on to the next one, as a player would.", "emptyspot|" + target.Key);
                _target = null;

                return;
            }

            if (everything.Count == 0 && index == 0 && far <= 300 && DateTime.UtcNow - _useNear.Since > TimeSpan.FromSeconds(10)
                && UseNeedsFight(member, target, "the game offers nothing to click there yet")) {
                return;
            }

            // A puzzle's things are used one by one, in order: only the one walked up to (the newest offered), from close by,
            // never the one beside it (BotPuzzle).
            if (target.Key.EndsWith("|order", StringComparison.Ordinal)) {
                if (far > 160 || (far > 90 && usable.Count == 0)) {
                    WalkTo(index, target);

                    return;
                }

                usable = [.. usable.OrderByDescending(id => member.OptionsAt.TryGetValue(id, out var at) ? at : DateTime.MinValue).Take(1)];
            }

            if (!searching && far > 120 && (usable.Count == 0 || far > 300)) {
                WalkTo(index, target);

                return;
            }

            if (usable.Count == 0 && everything.Count > 0) {
                // He clicked it and nothing happened: a few seconds for the step to finish, then, with creatures by it, they
                // are fought first and it is tried again.
                var lastUse = everything.Select(id => _clicks.TryGetValue($"{target.Key}|{index}|{id}", out var c) ? c.Last : DateTime.MinValue).Max();
                if (DateTime.UtcNow - lastUse < TimeSpan.FromSeconds(6)) {
                    return;
                }

                if (index == 0 && UseNeedsFight(member, target, "used it and nothing happened")) {
                    return;
                }

                BotCollect.SpotDone(member.CharId, target.Quest, target.Goal, target.X, target.Y);
                Note(member.Role, $"{member.Name} already used what is here for {target.What}: on to the next one.");

                return;
            }

            if (usable.Count == 0) {
                // Nothing offered at all at the step's own spot: noted at once for the fresh-copy check (ResetCopy waits 20
                // minutes with no real progress before acting on it). The 45-second wait below never ran out at Katz Lab's
                // crates: a stuck fix moved him off the spot every 30 seconds.
                // Not when he used it himself just now: that is the step going on, not a used-up copy (Cyndr took Katz Lab's
                // first crate at 11:07 on 2026-11-20 and stood by its empty spot; it must not read as "all used up").
                if (everything.Count == 0 && !BotCollect.HasDone(member.CharId, target.Quest, target.Goal, target.X, target.Y)) {
                    NoteUseDud(index, member, target);
                }

                // Nothing left at this spot: when he already picked something up for the step, he looks around for more;
                // otherwise, after a while, the spot is written up (flagged, never skipped).
                if (BotCollect.HasDone(member.CharId, target.Quest, target.Goal, target.X, target.Y)
                    && DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(15)) {
                    _collectSearch[target.Key] = DateTime.UtcNow;
                    Note(member.Role, $"{member.Name} picked up what was at the quest arrow's spot for {target.What}: looks around the area for more.");
                    Think("I used what was here, but the step wants more. I look around the area for more to pick up, as a player would.",
                        "search|" + target.Key);

                    return;
                }

                // A step with several spots goes on to the next one first (the empty-spot check above, 20 seconds at the spot):
                // Mythis flagged "You're Fired!" broken at a burnt Scout Tower, moved on 20 seconds later and finished it in 2
                // minutes (2026-11-21 3:38 AM). Only a spot with nowhere else to go is written up.
                var otherSpots = !target.Key.EndsWith("|order", StringComparison.Ordinal)
                                 && QuestStepSpots.UsageObjects(member.Zone ?? "", target.Quest, target.Goal) is { Count: > 1 }
                                 && !BotCollect.HasDone(member.CharId, target.Quest, target.Goal, target.X, target.Y);
                if (!otherSpots && DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(45)) {
                    NoteUseDud(index, member, target);
                    Issue("quest", target.Quest, $"{target.What}: at the quest arrow's spot there is nothing {member.Name} can use.",
                        key: target.Key + "|nothingtouse");
                }

                return;
            }

            foreach (var id in usable) {
                var key = $"{target.Key}|{index}|{id}";
                if (!CanClick(key)) {
                    continue;
                }

                var option = member.Options[id].First(s => s.Service == "Interact");
                Clicked(key);
                // Where he stands is where the thing he uses is (it is offered only in reach), not the arrow's spot: a crate
                // passed on the way to the arrow marked the arrow's own crate as used, so Katzenstein's Lab's "Collect Crates"
                // stopped at 1 of 3 (the Calling of 7, 2026-11-20: Cyndr and Kurrent, 25 minutes).
                BotCollect.Used(member.CharId, target.Quest, target.Goal, id, member.X, member.Y);
                Note(member.Role, $"{member.Name} uses something for {target.What}.");
                _actors[index].Tell(new UltimusMember.Interact(id, option.Service, option.Index, target.What));

                return;
            }

            if (DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(90)) {
                Issue("quest", target.Quest, $"{target.What}: {member.Name} used what is there and the step did not finish.", key: target.Key + "|usednothing");
            }

            return;
        }
    }

    // The use step he came within reach of, and since when (UseHere: 10 seconds by it with nothing offered).
    private (string Key, DateTime Since) _useNear = ("", DateTime.MaxValue);

    // Steps he is searching the area for more to pick up, and since when (UseHere).
    private readonly Dictionary<string, DateTime> _collectSearch = [];

    private void TrainHere(List<UltimusMember.Status> group, UltimusPlanner.Target target) {
        var parts = target.Key.Split('|');
        var member = _team.FirstOrDefault(m => m.Role == parts[1]);
        if (member is null || !uint.TryParse(parts[2], out var spellId)) {
            return;
        }

        var index = _team.IndexOf(member);
        if (UltimusPlanner.Far(member.X, member.Y, target.X, target.Y) > 200 && !member.Options.ContainsKey(target.GlobalId)) {
            WalkTo(index, target with { X = target.X - 40 });

            return;
        }

        var key = $"{target.Key}|{index}";
        if (!CanClick(key)) {
            if (TimesClicked(key) >= 2) {
                // Could not learn it here; the next lessons first, back to it later.
                _nextTraining = DateTime.UtcNow.AddMinutes(10);
            }

            return;
        }

        var spot = UltimusTraining.IndexAt(member, target.GlobalId, spellId);
        if (spot < 0) {
            Note(member.Role, $"{member.Name} can't find {UltimusText.SpellName(spellId)} in this trainer's list.");
            _nextTraining = DateTime.UtcNow.AddMinutes(10);

            return;
        }

        Clicked(key);
        if (member.Options.TryGetValue(target.GlobalId, out var options) && options.FirstOrDefault(o => o.Service == "WizTrainingService") is { Service: not null } open) {
            _actors[index].Tell(new UltimusMember.Interact(target.GlobalId, open.Service, open.Index, "training"));
            HoldRecall(6);
        }

        Note(member.Role, $"{member.Name} trains {UltimusText.SpellName(spellId)}.");
        Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(1.5), _actors[index],
            new UltimusMember.Train(target.GlobalId, spot, UltimusText.SpellName(spellId)), Self);
        _nextTraining = DateTime.UtcNow.AddSeconds(3);
    }

    private static bool HoldsGoal(UltimusMember.Status member, string questName, string goalName) {
        var held = member.Wizard?.QuestBehavior?.CurrentQuestInstances?.FirstOrDefault(q => q is not null
            && string.Equals(q.QuestName, questName, StringComparison.OrdinalIgnoreCase));

        return held is not null && (string.IsNullOrEmpty(goalName) || held.IsGoalActive(goalName));
    }

    // ---------------------------------------------------------------------
    // Walking in a line
    // ---------------------------------------------------------------------

    // The map round a spot where the way finder found no way, drawn in characters (logs/ultimus/no-way-maps), so the cause
    // can be seen without the game's files (a wall, the black, a floor too high or low).
    // Areas laid out this run (logs/ultimus/maps), once each.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> s_laidOut = new(StringComparer.OrdinalIgnoreCase);

    // The area he walks in, laid out ahead of time from the game's own walk map: its floors and the stairs and ramps
    // between them. The way finder walks by the same map; the file is for reading what he knows.
    internal static void SaveZoneLayout(string zone) {
        UltimusMapCheck.Start();
        if (string.IsNullOrEmpty(zone) || !s_laidOut.TryAdd(zone, 0)) {
            return;
        }

        try {
            var layout = Imlight.CoreLib.Game.Zone.Core.ZoneNav.Layout(zone);
            if (layout.Length == 0) {
                return;
            }

            if (OverlayQuestPath.Carved(zone) is { } carved && carved.Walls + carved.Black > 0) {
                layout = $"Our rough map had {carved.Walls} wall and {carved.Black} black squares here where the game's walk map has a walk "
                         + $"(narrow ledges, bridges, ring walks, doorways); they are walked as floor.{Environment.NewLine}{layout}";
            }

            var folder = System.IO.Path.Combine(UltimusWire.SharedFolder, "maps");
            System.IO.Directory.CreateDirectory(folder);
            var name = new string(zone.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, $"{name}.txt"), layout);
            UltimusAreaBook.Save(zone);
        }
        catch (Exception) {
            // Only a help for reading what he knows.
        }
    }

    private static void SaveNoWayMap(UltimusMember.Status member, float toX, float toY, string what) {
        try {
            var map = OverlayQuestPath.MapAround(member.Zone, member.X, member.Y, member.Z, toX, toY);
            if (map.Length == 0) {
                return;
            }

            var folder = System.IO.Path.Combine(UltimusWire.SharedFolder, "no-way-maps");
            System.IO.Directory.CreateDirectory(folder);
            var name = new string((member.Zone ?? "area").Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
            System.IO.File.WriteAllText(System.IO.Path.Combine(folder, $"{name}_{(int) member.X}_{(int) member.Y}.txt"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} no way to \"{what}\"{Environment.NewLine}{map}");
        }
        catch (Exception) {
            // Only a help for reading the log.
        }
    }

    private void WalkTo(int index, UltimusPlanner.Target target) {
        if (Unsticking(index)) {
            return;
        }

        var member = _team[index];
        SaveZoneLayout(member.Zone);

        // Creatures it is not here to fight, watched all the way, as a player watches them walk about: one walking up
        // close has it step back out of its reach, and one near the way has the way planned again round it. Short of
        // the level his story needs: creatures on the way are XP, not walked round (UltimusDirector.Smart.cs).
        var seek = index == 0 && target.Kind != UltimusPlanner.FIGHT && SeekFights(member);
        var avoid = seek ? null : CreaturesToAvoid(member, target);
        var near = avoid?.Select(c => (c.X, c.Y, Far: UltimusPlanner.Far(member.X, member.Y, c.X, c.Y))).OrderBy(c => c.Far).FirstOrDefault();
        var replanSoon = near is { Far: < MOB_WATCH } && DateTime.UtcNow - _sent.GetValueOrDefault(index).At > TimeSpan.FromSeconds(2);
        if (near is { Far: < MOB_TOO_CLOSE and > 1 } close && DateTime.UtcNow - _sent.GetValueOrDefault(index).At > TimeSpan.FromSeconds(1)) {
            var away = (X: member.X + ((member.X - close.X) / close.Far * MOB_STEP_BACK), Y: member.Y + ((member.Y - close.Y) / close.Far * MOB_STEP_BACK));
            var back = OverlayQuestPath.Walk(member.CharId, member.Zone, member.X, member.Y, away.X, away.Y, body: true, avoid: avoid);
            _sent[index] = (null, DateTime.UtcNow, member.X, member.Y);
            _actors[index].Tell(new UltimusMember.WalkTo(back, "steps back from a creature it does not need to fight"));
            if (_mobDodgeSaid.AddSeconds(30) < DateTime.UtcNow) {
                _mobDodgeSaid = DateTime.UtcNow;
                Note("Ultimus", $"{member.Name} steps back from a creature {close.Far:0} away that its step does not need it to fight.");
            }

            return;
        }

        if (!replanSoon && _sent.TryGetValue(index, out var last) && last.Target is not null && last.Target.Same(target) && member.Walking
            && DateTime.UtcNow - last.At < s_resendWalk) {
            return;
        }

        // Round the creatures it does not need to fight, not into a battle, and by the area's teleporters when walls or
        // water cut the step off (UltimusDirector.Routes.cs).
        var (toX, toY, what) = WayTo(member, target);
        // Stopped short of a dungeon teleporter: straight in, deep into its elevator (UltimusDirector.DeepPad.cs).
        var deepPad = index == 0 ? DeepIntoPad(member, toX, toY) : null;
        if (deepPad is { } deepSpot) {
            (toX, toY) = (deepSpot.X, deepSpot.Y);
            what = $"deep into the teleporter \"{deepSpot.Pad}\", toward {target.What}";
        }
        // By a door or street teleporter stone of the way: pressed, as a player presses X (standing by it does nothing).
        if (PadToPress(member) is { } press && UltimusPlanner.Far(member.X, member.Y, press.X, press.Y) <= PRESS_REACH
            && member.Options.ContainsKey(press.Click)) {
            // The last teleporter pressed puts every teleporter to sleep for its delay and cool down (ZoneService, [World]
            // TeleporterDelaySeconds + TeleporterCooldownSeconds): one pressed sooner does nothing and is not pressed again
            // for 12 seconds. He waits it out first. Idunn, 2026-11-17 05:56-06:00: Triton Avenue's "To Lower Triton" put
            // her by the next teleporter, she pressed it 1.5 seconds after landing, the server ignored it, and she stood
            // there until a stuck fix sent her to the Commons; 39 times on the way to the Haunted Cave.
            if (_padPressedAt.TryGetValue(index, out var pressedAt) && DateTime.UtcNow - pressedAt < PAD_REST) {
                return;
            }

            _padPressedAt[index] = DateTime.UtcNow;
            ClickOnce(index, new UltimusPlanner.Target(UltimusPlanner.STONE, press.X, press.Y, press.Name, GlobalId: press.Click, Key: "pad|" + press.Click),
                ["Interact"], $"presses {press.Name}, the teleporter toward \"{target.What}\"");

            return;
        }

        // The street's creature areas too, walked or not right now (MobSpawnAreas), except the step's own creatures.
        var walkAvoid = seek ? null : RouteMobs.Avoid(member.ZoneActor, toX, toY, target.Template == 0 ? null : [target.Template], avoid);
        // On the way to an exit, round the area's other walk-in exits (never into the wrong one by mistake).
        if (!string.IsNullOrEmpty(target.To) && target.Kind != UltimusPlanner.SPIRAL) {
            walkAvoid = RouteMobs.OtherExits(member.ZoneActor, member.Zone, target.To, member.X, member.Y, toX, toY, walkAvoid);
        }
        // From the floor he stands on to the step's own floor, by the stairs or ramps between (UltimusDirector.Floors.cs).
        var toZ = UltimusPlanner.Far(toX, toY, target.X, target.Y) < 60 ? TargetZ(member, target) : float.NaN;
        // A walk he already knows works from about here (RouteMemory) is taken first, before a way by sight or the
        // map's. A known walk is flat: not for a step on another floor (it may end under or over it, not on its floor).
        var known = !(MathF.Abs(toZ - member.Z) > OTHER_FLOOR) && RouteMemory.Knows(member.Zone, member.X, member.Y, toX, toY);
        if (known && index == 0) {
            Think($"I have walked to \"{what}\" from about here before and it worked: I take that same way again.", "proven|" + what);
        }

        // The shortcut by sight keeps off the street's creature paths as well as the creatures standing there now: a
        // straight line across a patrol is no shortcut.
        var sightAvoid = seek ? null : (walkAvoid ?? []).Concat(avoid ?? []).ToList();
        var points = (known || MathF.Abs(toZ - member.Z) > OTHER_FLOOR ? null : SightWalk(member, toX, toY, what, sightAvoid))
                     ?? OverlayQuestPath.Walk(member.CharId, member.Zone, member.X, member.Y, toX, toY, body: true, avoid: walkAvoid, fromZ: member.Z, toZ: toZ);
        if (deepPad is not null) {
            points = [(member.X, member.Y), (toX, toY)];
        }
        // The step on a piece of our ground map cut apart from his (a drop and a ramp the map does not join): the game's own
        // walk map's way round, walked as planned (UltimusDirector.NavAcross.cs; the Tower Archives' "ToWizT" teleporter).
        float[] navHeights = null;
        if (deepPad is null && !known && NavAcross(member.Zone, member.X, member.Y, member.Z, toX, toY, toZ) is { } across) {
            points = across.Points;
            navHeights = across.Heights;
            if (index == 0) {
                Think($"My map shows \"{what}\" cut off from where I stand, but the game's own paths go round to it. I follow them.", "navacross|" + what);
            }
        }
        // A walk that goes nowhere while the step is far: said once per step, with the spots, so the log shows where the
        // map gives no way. No way: the walk goes nowhere, or the step is on ground walls or water cut off and no known
        // teleporter leads there (the walk then only reaches the edge nearest it: Big Ben's sixth floor, where he stood
        // at the floor's south wall under Meowiarty for an hour).
        var noWay = UltimusPlanner.Far(member.X, member.Y, toX, toY) > 300
                    && (points.Count == 0 || UltimusPlanner.Far(member.X, member.Y, points[^1].X, points[^1].Y) < 60
                        || (navHeights is null && _viaPad is null && OverlayQuestPath.Apart(member.Zone, member.X, member.Y, toX, toY)));
        // No way, but a teleporter on his ground whose landing nobody knows yet: he walks into it to see where it goes, as a
        // player tries the next door (Big Ben's floors past the fifth). Once it has moved him it is learned, and the way
        // finder chains it with the rest. The teleporter on just past a floor door that is open now: the map still has the
        // door shut, so it shows no way through, but a player walks straight through the open door onto it.
        if (noWay && (target.Key ?? "").StartsWith("floor|through|", StringComparison.Ordinal)
            && UltimusPlanner.Far(member.X, member.Y, toX, toY) <= 1500) {
            points = [(member.X, member.Y), (toX, toY)];
            noWay = false;
            Think($"\"{what}\" is just past a door that is open now. The map still has the door shut, so I walk straight through it.",
                "through-door|" + target.Key);
        }

        // The same for any walk to a teleporter just past a door open now: following a group mate up to "Level20 to Boss"
        // he stopped at the open Door21 and never went into Meowiarty's room.
        if (noWay && InDungeon(member) && UltimusPlanner.Far(member.X, member.Y, toX, toY) <= 2500
            && BotFloors.OpenDoorBeforeAt(BotFloors.BookOf(member.Zone), FloorLive(member), toX, toY) is { } openDoor) {
            points = [(member.X, member.Y), (openDoor.X, openDoor.Y), (toX, toY)];
            noWay = false;
            Think($"\"{what}\" is just past \"{openDoor.Object}\", which is open now. The map still has the door shut, so I walk " +
                  "straight through it.", "through-open|" + openDoor.Object);
        }

        // No way, but a player guided him through this dungeon before: the way they went (UltimusDirector.Guided.cs).
        if (noWay && index == 0 && GuidedWalk(member, toX, toY, toZ, what) is { } guided) {
            points = guided;
            noWay = false;
        }

        if (noWay && index == 0 && FloorPadAhead(member, target, what)) {
            return;
        }

        if (noWay && TryUntried(index, member, target, what)) {
            return;
        }

        if (noWay
            && _noWaySaid.Add($"{member.Zone}|{(int) (toX / 200)}|{(int) (toY / 200)}")) {
            Note("Ultimus", $"{member.Name} finds no way on the map from ({member.X:0}, {member.Y:0}) to \"{what}\" at ({toX:0}, {toY:0}) in {UltimusText.Zone(member.Zone)}.",
                UltimusLink.ABNORMAL);
            SaveNoWayMap(member, toX, toY, what);
        }

        // A creature he does not need walking across the way just ahead, and no way round it: he waits a few seconds for
        // it to walk on, as a player times a pass between patrols, instead of walking into its battle.
        if (!seek && index == 0 && WaitForGap(member, target, points, avoid)) {
            return;
        }

        _sent[index] = (target, DateTime.UtcNow, member.X, member.Y);
        // A walk on the game's own walk map (stairs between floors) is walked as planned: no shortcuts or wobble off its links.
        var heights = navHeights is not null && navHeights.Length == points.Count ? navHeights : OverlayQuestPath.GameWalkHeights(points);
        _actors[index].Tell(new UltimusMember.WalkTo(heights is not null ? StopShort(points, target) : Wobble(Smooth(member.Zone, StopShort(points, target))), what,
            heights is not null, heights));
        if (index == 0) {
            _leaderLastTarget = target;
        }
    }

    // Teleporters with no known landing he has walked into (by area and name), tried again only after a while.
    private readonly Dictionary<string, DateTime> _untriedTried = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan s_untriedAgain = TimeSpan.FromMinutes(10);

    private (string Zone, UltimusPads.Untried Pad, DateTime At)? _untriedNow;

    private bool TryUntried(int index, UltimusMember.Status member, UltimusPlanner.Target target, string what) {
        // The one he is walking to stays his pick for a while (not a new one each look), then the next is tried.
        var pad = _untriedNow is { } now && now.Zone == member.Zone && DateTime.UtcNow - now.At < s_untriedWalk
                  && UltimusPads.StillUntried(member.Zone, now.Pad, member.X, member.Y) ? now.Pad : null;
        if (pad is null) {
            var skip = _untriedTried.Where(t => t.Key.StartsWith(member.Zone + "|", StringComparison.OrdinalIgnoreCase)
                                                && DateTime.UtcNow - t.Value < s_untriedAgain)
                .Select(t => t.Key[(member.Zone.Length + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (UltimusPads.NextUntried(member.Zone, member.X, member.Y, skip) is not { } next) {
                return false;
            }

            pad = next;
            _untriedNow = (member.Zone, pad, DateTime.UtcNow);
            _untriedTried[member.Zone + "|" + pad.Name] = DateTime.UtcNow;
            Note("Ultimus", $"{member.Name} finds no way on the map to \"{what}\" in {UltimusText.Zone(member.Zone)}: tries the teleporter " +
                            $"\"{pad.Name}\" at ({pad.X:0}, {pad.Y:0}), whose landing is not known yet, to see where it goes.");
            Think($"There is no way I know to \"{what}\", but there is a teleporter here I have not used yet. I walk into it to see where it takes me.",
                "untried|" + pad.Name);
        }

        // On another floor: by the known teleporters that lead there first.
        var (wx, wy) = (pad.X, pad.Y);
        if (UltimusPads.Toward(member.Zone, member.X, member.Y, pad.X, pad.Y, PadsLeft()) is { } via) {
            (wx, wy) = (via.X, via.Y);
            if (via.Click != 0) {
                _otherWayPad = (via, member.Zone, DateTime.UtcNow);
            }
        }

        var points = OverlayQuestPath.Walk(member.CharId, member.Zone, member.X, member.Y, wx, wy, body: true);
        _sent[index] = (target, DateTime.UtcNow, member.X, member.Y);
        _actors[index].Tell(new UltimusMember.WalkTo(points, $"tries an unknown teleporter toward {what}"));

        return true;
    }

    private static readonly TimeSpan s_untriedWalk = TimeSpan.FromSeconds(90);

    // A creature this near the way has the way planned again; this near Ultimus, it steps back (a creature starts a
    // battle within about 175).
    // How long a step that can't be worked out is looked into before it is written up (flagged, never skipped).
    private static readonly TimeSpan s_problemPatience = TimeSpan.FromMinutes(2);
    private readonly Dictionary<string, DateTime> _problemSince = new(StringComparer.Ordinal);
    private (float X, float Y, DateTime At)? _lookingAt;

    // Walks about the area, from one landmark to another (the step's person or creature may turn up, or a "go to"
    // spot may count on the way), as a player looks round a room for what the quest book means.
    private void LookAround(UltimusMember.Status leader, UltimusPlanner.Target target) {
        if (_lookingAt is { } at && DateTime.UtcNow - at.At < TimeSpan.FromSeconds(20)
                                 && UltimusPlanner.Far(leader.X, leader.Y, at.X, at.Y) > 60) {
            return;
        }

        var marks = MinimapIndex.In(leader.ZoneActor).Where(m => m.Kind is not (MinimapIndex.MOB or MinimapIndex.BOSS))
            .Select(m => (m.Object.m_location.X, m.Object.m_location.Y))
            .Where(m => UltimusPlanner.Far(leader.X, leader.Y, m.X, m.Y) is > 300 and < 4000).ToList();
        if (marks.Count == 0) {
            StopWalking(0);
            return;
        }

        var (x, y) = marks[Random.Shared.Next(marks.Count)];
        _lookingAt = (x, y, DateTime.UtcNow);
        WalkTo(0, new UltimusPlanner.Target(UltimusPlanner.SPOT, x, y, "looking around for " + target.What, target.Quest, target.Goal,
            Key: target.Key + "|look"));
    }

    private const float MOB_WATCH = 450f;
    // A creature starts a battle within about 175; 240 left too little room for a patrol walking his way (2026-11-21).
    private const float MOB_TOO_CLOSE = 300f;
    private const float MOB_STEP_BACK = 260f;
    private DateTime _mobDodgeSaid = DateTime.MinValue;

    private void StopWalking(int index) {
        if (_team[index].Walking && !Unsticking(index)) {
            _actors[index].Tell(new UltimusMember.StopWalking());
            _sent.Remove(index);
        }
    }

    // The leader changed areas: where it left from and how, for the ones behind.
    private void NoteLeaderZone(UltimusMember.Status leader) {
        if (_leaderZone.Length > 0 && !string.Equals(_leaderZone, leader.Zone, StringComparison.OrdinalIgnoreCase)) {
            Note("Ultimus", $"{leader.Name} is now in {UltimusText.Zone(leader.Zone)}.");
            CountBackAndForth(leader);
            // A Recall or a Commons button press of his own is a player move, never a wrong landing (audit A6: a Recall back to
            // his mark was taken as a wrong area and he walked out again).
            var buttonMove = DateTime.UtcNow - _recallSentAt < TimeSpan.FromSeconds(30) || DateTime.UtcNow - _hubPressedAt < TimeSpan.FromSeconds(30);
            // A guess made for an earlier goal is stale once he changed goal (his log, 2026-11-15: guessed "to Scotland Yard",
            // then set off on a potion trip through Wolfminster Abbey, took that as a wrong door and backed out of his own
            // trip). A stale guess is dropped: no lesson, no backing out.
            if (_prediction is { Kind: "travel" } guess && _target is { } now && now.Key != guess.Key) {
                _prediction = null;
            }

            var meant = !buttonMove && _prediction is { Kind: "travel" } travel ? travel.Zone : null;
            CheckArrival(leader);
            // The landing the zone transfer book says, and backing out of a wrong area (UltimusDirector.Bounds.cs). Never for
            // Zoom: his teleports are no doors, and nothing of them goes into the book.
            if (!_seat.IsScout) {
                CheckLanding(_leaderZone, _leaderLastX, _leaderLastY, leader, meant);
            }

            // Going in and out of areas again and again is a way that loops: an issue (flagged for Niduus, never skipped).
            // Only coming back into the same area again and again counts: a quick trip through many areas (The Commons,
            // Ravenwood, the World Tree, the Spiral Door's landing and The Oasis) is no loop.
            _zoneChanges.Add((DateTime.UtcNow, leader.Zone ?? ""));
            _zoneArrivedAt = DateTime.UtcNow;
            _zoneChanges.RemoveAll(t => DateTime.UtcNow - t.At > TimeSpan.FromSeconds(90));
            var again = _zoneChanges.Count(z => string.Equals(z.Zone, leader.Zone, StringComparison.OrdinalIgnoreCase));
            if (_zoneChanges.Count >= 8 && again >= 4) {
                _zoneChanges.Clear();
                var what = _target?.What ?? "the next step";
                Issue("quest", _target?.Quest ?? _currentQuest, $"The way to \"{what}\" goes round in a loop: {leader.Name} went in and out of " +
                                                               $"{UltimusText.Zone(leader.Zone)} 8 times in 90 seconds without reaching it.",
                    key: "loop|" + (_target?.Key ?? leader.Zone));
                StopWalking(0);
            }
        }

        _leaderZone = leader.Zone ?? "";
        _leaderLastX = leader.X;
        _leaderLastY = leader.Y;
    }

    // ---------------------------------------------------------------------
    // Battles
    // ---------------------------------------------------------------------

    private DateTime _battleSince = DateTime.MaxValue;
    private int _battlesWithPlayers;
    private bool _battleCompany;
    private int _companyCount;
    private List<(ulong CharId, string Name)> _battlePlayers = [];
    // The step he was on when the battle began. A long fight can end after the off-track alarm or a zone change has
    // already dropped his target (his log, 2026-11-21 5:53 AM: three Zarathax losses each counted "1 time(s) at this
    // step", the second as "this step"), so the loss is counted against the fight he went in for.
    private UltimusPlanner.Target _battleTarget;

    /// <summary>The key a loss counts under: quest and goal when known (they stay the same between tries), else the step's key.</summary>
    internal static string LossKey(UltimusPlanner.Target fought) =>
        fought is null ? null
        : !string.IsNullOrEmpty(fought.Quest) && !string.IsNullOrEmpty(fought.Goal) ? fought.Quest + "|" + fought.Goal
        : fought.Key;

    private bool HandleBattle() {
        var me = _team[0];
        var now = CombatDuelComponent.IsInBattle(me.GlobalId);
        if (_wasInBattle[0] && !now) {
            BattleOver(0);
        }

        if (!_wasInBattle[0] && now) {
            _battleSince = DateTime.UtcNow;
            _battleTarget = _target;
            NoteFightKit(me);
            FightStarted(me);
            var others = DuelBots.UltimusBattleCompany(me.GlobalId);
            _battleCompany = others.Count > 0;
            _battlePlayers = DuelBots.UltimusBattlePlayers(me.GlobalId);
            _companyCount = others.Count;
            if (others.Count > 0) {
                _battlesWithPlayers++;
                Note("Ultimus", $"is in a battle with {string.Join(", ", others)}; it welcomes them and plays with them.");
                // It says hello in Menu Chat: "I'll help" when it walked into theirs, a welcome when they walked into its.
                Speak(_target?.Key?.EndsWith("|join", StringComparison.Ordinal) == true ? "join" : "welcome", 0.6);
            }
        }

        _wasInBattle[0] = now;
        if (!now) {
            _battleSince = DateTime.MaxValue;

            return false;
        }

        // A player walked into its battle after it began: a welcome in Menu Chat.
        var company = DuelBots.UltimusBattleCompany(me.GlobalId).Count;
        if (company > _companyCount && _companyCount >= 0 && _battleSince < DateTime.UtcNow.AddSeconds(-3)) {
            _battleCompany = true;
            Note("Ultimus", "a player joined its battle; it welcomes them.");
            Speak("welcome", 0.7);
        }

        _companyCount = company;
        if (company > 0) {
            _battlePlayers = DuelBots.UltimusBattlePlayers(me.GlobalId);
        }

        _doing = "in a battle";
        _lastProgress = DateTime.UtcNow;
        // A fight for his story step is the step itself, not time lost: a 15-minute boss fight must not set off the
        // off-track alarm or the step's time budget the moment it ends (Zarathax, 2026-11-21 5:53 AM).
        if ((_battleTarget ?? _target) is { Kind: UltimusPlanner.FIGHT }) {
            StoryProgress(real: false);
            if (_targetSince != DateTime.MinValue) {
                _targetSince = DateTime.UtcNow;
            }
        }

        UltimusDirector.SetBusy(me.ZoneActor, me.X, me.Y);
        // How the fight goes for him, for what he trains next (BotTrainingPlan).
        if (me.Wizard?.GameStats is { } watched) {
            BotTrainingPlan.Watch(me.CharId, watched.m_currentHitpoints, Math.Max(1, watched.m_baseHitpoints + watched.m_bonusHitpoints));
        }

        // A battle that goes on and on is odd for one wizard at its level (pink, once per battle).
        if (DateTime.UtcNow - _battleSince > TimeSpan.FromMinutes(10)) {
            _battleSince = DateTime.MaxValue - TimeSpan.FromDays(1);
            UltimusLink.Abnormal($"has been in the same battle for over 10 minutes{(_target is null ? "" : $" (for \"{_target.What}\")")}; a solo player's battle at this level is usually a few minutes.");
        }

        return true;
    }

    private bool _paused;
    // The pause is the watchdog's own stop (paused.txt starts "Watchdog:"), not Ahziael's Pause button.
    private bool _pausedByWatchdog;

    // Battles won for each fighting step (quest|goal), and how many is odd for one step.
    private readonly Dictionary<string, int> _fightsFor = [];
    private const int DROP_FIGHTS_ODD = 12;
    private DateTime _nextPauseLook = DateTime.MinValue;
    private void BattleOver(int index) {
        var member = _team[index];
        var stats = member.Wizard?.GameStats;
        if (stats is null) {
            return;
        }

        var lost = CombatDuelComponent.TakeLostBattle(member.GlobalId) || stats.m_currentHitpoints <= 1;
        if (index == 0) {
            FightEnded(member, !lost);
            BotTrainingPlan.Watch(member.CharId, stats.m_currentHitpoints, Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints));
            BotTrainingPlan.Ended(member.CharId, !lost, _battleSince < DateTime.UtcNow ? (DateTime.UtcNow - _battleSince).TotalMinutes : 0);
        }

        if (!lost || index != 0) {
            if (index == 0) {
                Note("Ultimus", "won the battle.");
                HelpCallWon();
                NoteFightSpot(member);
                if (_battleCompany) {
                    Speak("won", 0.5);
                }

                // Who he fought with is remembered ("We've fought 3 battles together now").
                foreach (var (charId, name) in _battlePlayers) {
                    BotSocial.FoughtWith(UltimusRoster.NAME, charId, name);
                }

                Count("battles won");
                // A won fight for a step or while levelling for the story is story progress (the guardrails' off-track alarm).
                if (_target?.Kind == UltimusPlanner.FIGHT) {
                    StoryProgress();
                }

                // Fights won for each step, to see how many kills a drop or a count takes.
                if (_target is { Kind: UltimusPlanner.FIGHT } fought) {
                    _fightsFor[fought.Key] = _fightsFor.GetValueOrDefault(fought.Key) + 1;
                }
            }

            return;
        }

        var lostTo = _battleTarget ?? _target;
        var key = LossKey(lostTo) ?? member.Zone;
        _losses[key] = _losses.GetValueOrDefault(key) + 1;
        Note("Ultimus", $"lost the battle ({_losses[key]} time(s) at this step).", UltimusLink.MINOR);
        // Fallen in a dungeon copy: Dungeon Recall takes him back to it (UltimusDirector.Comeback.cs).
        // The loss can come in after the game has already put him out (his log, 2026-11-16 16:35: the recall was given at
        // :19, he was in Marleybone's hub at :20 and the loss came at :24, so nothing was noted and he walked in at floor
        // one again): the dungeon is then the one his fresh Dungeon Recall holds.
        // A creature that has beaten him before (this loss counts) is gone back to at his tough-foe health, not the usual 60%.
        _fellToRival = lostTo is { Kind: UltimusPlanner.FIGHT, Template: not 0 } rivalFight
                       && UltimusFoes.Of((uint) Math.Min(rivalFight.Template, uint.MaxValue)) is { Lost: >= 1 }
                       || UltimusFoes.RivalNamedIn(lostTo?.What) is not null;
        if (member.Wizard?.ZoneIsInstance == true) {
            _fellIn = (member.Zone ?? "", DateTime.UtcNow);
        }
        else if (World.DungeonRecall.TryGet(member.CharId, out var recall) && !string.IsNullOrEmpty(recall.Zone)) {
            _fellIn = (recall.Zone, DateTime.UtcNow);
        }

        // Learning from it.
        var level = member.Wizard?.MagicSchoolBehavior?.Level ?? 0;
        UltimusLink.Learned("lost-fight", lostTo?.Quest ?? "", lostTo?.Goal ?? "", member.Zone ?? "",
            $"Lost the fight for \"{lostTo?.What ?? "this step"}\" alone at level {level} ({_losses[key]} time(s)).",
            _losses[key] == 1
                ? "Goes in at full health and mana with a deck made for these creatures, and fights fewer at once."
                : "Waits for a player to join or asks for help through an issue; the step may need a group.");
        Count("battles lost");
        // Two or more: he reasons out the best remedy himself (UltimusDirector.Losses.cs).
        PlanAfterLoss(member, key, _losses[key]);
        if (_losses[key] >= UltimusWire.LossesBeforeIssue) {
            // A fight he keeps losing is too hard for him now, not broken: he flags it and keeps going at it as a player would
            // (rested, careful), never skipping it.
            Issue("quest", lostTo?.Quest, $"The team lost the fight for \"{lostTo?.What ?? "this step"}\" {_losses[key]} times. He rests and tries again; nothing is skipped.",
                key: key + "|losses" + (_losses[key] > UltimusWire.LossesBeforeIssue ? "|again" : ""), broken: false,
                level: _losses[key] > UltimusWire.LossesBeforeIssue ? UltimusLink.CRITICAL : null);
        }
    }

    private void UsePotions() {
        for (var i = 0; i < _team.Count; i++) {
            var stats = _team[i].Wizard?.GameStats;
            if (stats is null || CombatDuelComponent.IsInBattle(_team[i].GlobalId)) {
                continue;
            }

            var most = Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints);
            var key = "potion|" + i;
            // Potions are kept for right before the boss. Away from a boss only under a quarter of his health, and in a
            // dungeon the last one stays for its boss unless he is nearly down: on Big Ben's floors he drank them at 25-35%
            // health, so he met Meowiarty with none, six times (his log, 2026-11-17).
            var below = stats.m_currentHitpoints / (double) most;
            var keepLast = InDungeon(_team[i]) && stats.m_potionCharge < 2 && below >= POTION_LAST_BELOW;
            if (below < POTION_ONLY_BELOW && !keepLast && stats.m_potionCharge >= 1 && CanClick(key)) {
                Clicked(key);
                Note(_team[i].Role, $"{_team[i].Name} drinks a potion ({stats.m_currentHitpoints} of {most} health).");
                _actors[i].Tell(new UltimusMember.UsePotion());
            }
        }
    }

    // ---------------------------------------------------------------------
    // Progress, the log and the alerts
    // ---------------------------------------------------------------------

    private void TrackProgress() {
        var parts = new List<string>();
        foreach (var member in _team) {
            var wizard = member.Wizard;
            if (wizard?.QuestBehavior is null) {
                continue;
            }

            parts.Add($"{member.Role}:{member.Zone}:{wizard.MagicSchoolBehavior?.Level}");
            BotPuzzle.Settle(member.CharId, wizard);
            foreach (var quest in wizard.QuestBehavior.CurrentQuestInstances?.ToList() ?? []) {
                if (quest is null) {
                    continue;
                }

                var active = (quest.GoalProgress ?? []).Where(g => g is not null && quest.IsGoalActive(g.GoalName)).Select(g => g.GoalName).ToList();
                parts.Add($"{quest.QuestName}={string.Join(',', active)}");
                StartRun(quest.QuestName, (quest.GoalProgress ?? []).Any(g => g is not null && quest.IsGoalCompleted(g.GoalName)));
                foreach (var done in (quest.GoalProgress ?? []).Where(g => g is not null && quest.IsGoalCompleted(g.GoalName))) {
                    BotPuzzle.StepDone(member.CharId, quest.QuestName, done.GoalName);
                    if (_fightsFor.Remove(quest.QuestName + "|" + done.GoalName, out var fights) && _seenGoals.Add("fights|" + quest.QuestName + "|" + done.GoalName)) {
                        UltimusLink.Send(new UltimusRequest { Op = "quest", Event = "step", Quest = quest.QuestName, Title = UltimusText.Title(quest.QuestName),
                            Text = $"\"{done.GoalName}\" took {fights} battle(s) won" });
                        if (fights > DROP_FIGHTS_ODD) {
                            Issue("quest", quest.QuestName, $"The step \"{done.GoalName}\" took {fights} battles won to finish, far more than a player expects. " +
                                                            "The drop chance or the creatures that count for it may be wrong.", key: "drops|" + quest.QuestName + "|" + done.GoalName, broken: false, level: UltimusLink.MINOR);
                        }
                    }

                    if (_seenGoals.Add(quest.QuestName + "|" + done.GoalName)) {
                        StoryProgress();
                        PauseAfterStep();
                        UltimusLink.Send(new UltimusRequest { Op = "quest", Event = "step", Quest = quest.QuestName, Title = UltimusText.Title(quest.QuestName),
                            Text = $"{member.Name} finished a step" });
                    }
                }
            }
        }

        // Levelling up for a quest (XP fights, and healing between them) is not the quest being slow.
        // What the puzzles gave them to say (a wrong order tried again, an order or answer that worked).
        foreach (var news in BotPuzzle.TakeNews(_team.Select(m => m.CharId))) {
            Think(news.Text, news.Key);
        }

        var sinceCheck = Math.Min(30, (DateTime.UtcNow - _runsCheckedAt).TotalSeconds);
        _runsCheckedAt = DateTime.UtcNow;
        var grinding = (_target ?? _leaderLastTarget)?.What?.StartsWith("a fight for XP", StringComparison.Ordinal) == true;
        // The quest he is working on right now (empty while selling, healing and the like: that time counts for every quest).
        var workingOn = (_target ?? _leaderLastTarget)?.Quest;
        // A move that names no quest (a way to another area, a hint trip, a door) belongs to the quest worked on last, not to
        // every quest held: a dungeon quest left behind in an earlier world was written up as "much longer than expected"
        // while he quested in the next world (his log, 2026-11-14: "Test of Strength" in Krokotopia, while in Marleybone).
        if (!string.IsNullOrEmpty(workingOn)) {
            _lastQuestWorked = workingOn;
        }
        else if (!string.IsNullOrEmpty(_currentQuest) || !string.IsNullOrEmpty(_lastQuestWorked)) {
            workingOn = string.IsNullOrEmpty(_lastQuestWorked) ? _currentQuest : _lastQuestWorked;
        }

        // A quest none of them holds any more, that one of them finished: done.
        foreach (var run in _runs.Values.ToList()) {
            if (grinding) {
                run.GrindSeconds += sinceCheck;
            }
            else if (!string.IsNullOrEmpty(workingOn) && !string.Equals(workingOn, run.Quest, StringComparison.Ordinal)) {
                run.ParkedSeconds += sinceCheck;
            }

            var holder = _team.Any(m => m.Wizard?.HasQuest(run.Quest) == true);
            var finished = _team.Any(m => m.Wizard?.HasCompletedQuest(run.Quest) == true);
            if (!holder && finished) {
                var seconds = Math.Max(0, (DateTime.UtcNow - run.Started).TotalSeconds - run.ParkedSeconds);
                Note("Ultimus", $"FINISHED {run.Title} in {Minutes(seconds)}.");
                UltimusJournal.Write(UltimusJournal.QUEST, seconds > 30 * 60 ? $"Finished {run.Title}, but it took me {Minutes(seconds)}." : $"Finished {run.Title} in {Minutes(seconds)}.",
                    WorldOf(_team[0].Zone), UltimusText.Zone(_team[0].Zone), run.Title, seconds > 30 * 60 ? -1 : 1);
                StoryProgress();
                Count("quests finished");
                UltimusLink.Send(new UltimusRequest { Op = "quest", Event = "done", Quest = run.Quest, Title = run.Title, World = run.World, Seconds = seconds,
                    Text = run.Partway ? PARTWAY : "" });
                _runs.Remove(run.Quest);
            }
            else if (!run.LimitTold && UltimusWire.QuestMinutes > 0 && run.Seconds / 60 > UltimusWire.QuestMinutes) {
                run.LimitTold = true;
                Issue("slow", run.Quest, $"{run.Title} went past the time limit of {UltimusWire.QuestMinutes} minutes ([Ultimus] QuestMinutes): " +
                                         $"{Minutes(run.Seconds)} so far (not counting levelling up for it).", key: run.Quest + "|limit");
            }
            else if (!run.BudgetTold && run.Seconds > Math.Max(30 * 60, run.Expected * UltimusPlaybook.Value("Guard.QuestFactor"))) {
                // The quest's time budget (the guardrails): plan again, another way.
                run.BudgetTold = true;
                Note("Ultimus", $"TIME BUDGET: {run.Title} went over its budget ({Minutes(run.Seconds)}, about {Minutes(run.Expected)} expected); plans again.",
                    UltimusLink.ABNORMAL);
                Think($"{run.Title} ran over its time budget ({UltimusPlaybook.Cite("Guard.QuestFactor")} its expected time, at least 30 minutes). " +
                      "I plan it again from where I stand, and try its steps another way.", "budget-quest|" + run.Quest);
                Ban((_target ?? _leaderLastTarget)?.Key, TimeSpan.FromMinutes(10));
                Replan();
            }
            else if (!run.SlowTold && run.Expected > 0 && run.Seconds > run.Expected * UltimusWire.SlowFactor) {
                run.SlowTold = true;
                Issue("slow", run.Quest, $"{run.Title} is taking much longer than expected: {Minutes(run.Seconds)} so far (not counting levelling up for it), " +
                                          $"about {Minutes(run.Expected)} expected. Now: {_doing}.", key: "slow|" + run.Quest);
            }
        }

        var signature = string.Join(';', parts);
        if (signature != _signature) {
            _signature = signature;
            _lastProgress = DateTime.UtcNow;
        }

        // Resting on purpose from a step set aside (at most 5 minutes, UltimusDirector.Aside.cs) is not being stuck: the
        // no-progress timer pressed the Commons button on him mid-rest in the far north-east of the Tower Archives
        // (2026-11-21 3:40 AM) and the walk back put him at the area's start, far from the Tower 11 platform again.
        if (_asideWaiting) {
            _lastProgress = DateTime.UtcNow;
        }

        // Nothing has changed for a long while: stuck. A quarter sooner than the setting says, and it does something about
        // it: a fresh look at the way (another way when there is one), and the second time running, back to where the area
        // starts.
        var idle = TimeSpan.FromMinutes(UltimusWire.StuckMinutes * UltimusDirectorActor.SOONER);
        if (DateTime.UtcNow - _lastProgress > idle) {
            _lastProgress = DateTime.UtcNow;
            var minutes = Math.Round(idle.TotalMinutes, 1);
            var kind = _target?.Problem.Length > 0 || _target?.Kind is UltimusPlanner.TALK or UltimusPlanner.USE ? "quest" : "team";
            Issue(kind, _target?.Quest ?? _currentQuest, $"No progress for {minutes} minutes. The team is {_doing}.",
                key: "stuck|" + (_target?.Key ?? _doing));
            RestartIdle(minutes);
        }
        else if (_idleRestarts > 0 && DateTime.UtcNow - _lastProgress < TimeSpan.FromSeconds(30) && _lastProgress > _idleRestartAt) {
            _idleRestarts = 0;
        }
    }

    private readonly HashSet<string> _noWaySaid = [];
    // At a door that offers nothing to click: a doorway is walked through, as a player walks in; still nothing, the door is
    // pressed straight away, as a player presses X; and it is written up when nothing works.
    private (string Key, DateTime Since, float FromX, float FromY)? _doorWait;

    // A door the game offers him (an Interact option) within 250 of an exit's point, standing within 300 of it: that door.
    private static UltimusPlanner.Target OfferedDoorNear(UltimusMember.Status leader, UltimusPlanner.Target exit) {
        var live = MinimapIndex.In(leader.ZoneActor);
        foreach (var (globalId, options) in leader.Options) {
            if (options is null || !options.Any(o => o.Service == "Interact")) {
                continue;
            }

            var mark = live.FirstOrDefault(m => m.Object.m_globalID.Full == globalId);
            // Only a door or a sigil: never a person or a quest thing.
            if (mark is null || mark.Kind is not (MinimapIndex.DOOR or MinimapIndex.SIGIL)) {
                continue;
            }

            if (!string.IsNullOrEmpty(mark.To) && !string.IsNullOrEmpty(exit.To) && !string.Equals(mark.To.Trim(), exit.To, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            var (x, y) = (mark.Object.m_location.X, mark.Object.m_location.Y);
            if (UltimusPlanner.Far(x, y, exit.X, exit.Y) <= 250) {
                return new UltimusPlanner.Target(UltimusPlanner.DOOR, x, y, exit.What, GlobalId: globalId, To: exit.To, Key: exit.Key, Z: mark.Object.m_location.Z);
            }
        }

        return null;
    }

    private void DoorWithoutOptions(UltimusMember.Status leader, UltimusPlanner.Target target) {
        if (_doorWait is not { } wait || wait.Key != target.Key) {
            _doorWait = wait = (target.Key, DateTime.UtcNow, leader.X, leader.Y);
        }

        var waited = DateTime.UtcNow - wait.Since;
        if (waited < TimeSpan.FromSeconds(2)) {
            WalkTo(0, target with { X = target.X - 20 });

            return;
        }

        // Through the doorway: on past the door's middle, the way it came.
        var (dx, dy) = (target.X - wait.FromX, target.Y - wait.FromY);
        var length = MathF.Max(1, MathF.Sqrt((dx * dx) + (dy * dy)));
        var past = (X: target.X + (dx / length * 220), Y: target.Y + (dy / length * 220));
        if (CanClick(target.Key + "|through")) {
            Clicked(target.Key + "|through");
            Note("Ultimus", $"{leader.Name}: the door {target.What} offers nothing to click, so it walks on through the doorway.");
            var points = OverlayQuestPath.Walk(leader.CharId, leader.Zone, leader.X, leader.Y, past.X, past.Y, body: true);
            points.Add(past);
            _actors[0].Tell(new UltimusMember.WalkTo(points, "walks through the doorway " + target.What));
            _sent[0] = (target, DateTime.UtcNow, leader.X, leader.Y);

            return;
        }

        if (waited > TimeSpan.FromSeconds(8) && CanClick(target.Key + "|press")) {
            Clicked(target.Key + "|press");
            Note("Ultimus", $"{leader.Name} presses the door {target.What} straight away (it offered nothing to click).", UltimusLink.ABNORMAL);
            _actors[0].Tell(new UltimusMember.Interact(target.GlobalId, "Interact", 0, "opens the door " + target.What));
            _leaderLastTarget = target;
        }

        if (waited > TimeSpan.FromSeconds(45)) {
            Issue("quest", target.Quest, $"{target.What}: {leader.Name} stands at the door, walked through the doorway and pressed it, and it does not take it anywhere.",
                key: target.Key + "|door-dead", broken: false, level: UltimusLink.ABNORMAL);
        }
    }

    // At a walk-through exit that does not take it on: standing inside it already (arrived there, so the game never saw
    // it walk in), it steps back out and walks in again, as a player does. Walking in at the one point never took it on
    // in v0.10.851, so now it wanders the exit's whole area as a player feeling for the trigger does: each try walks out
    // and in again through another part of the exit (the middle, then rings further out, from all sides). When every part
    // was walked and the game still never took it on, Ahziael takes it through to the area the exit leads to, written up
    // pink (ABNORMAL), in his thoughts and in the mistakes book.
    private (string Key, DateTime Since)? _exitWait;
    private string _exitKey = "";
    private int _exitTries;
    private DateTime _exitFirst = DateTime.MinValue;
    private bool _exitStartedInside;
    // Where he stood on each try at the exit now, written down when a whole round fails (exit-tries.txt).
    private readonly List<string> _exitStood = [];

    // Where each try goes in, round the exit's middle: (how far out, which way round), from all sides.
    private static readonly (float Out, float Angle)[] s_exitSweep = [
        (0, 0), (60, 0), (60, 180), (60, 90), (60, 270), (120, 45), (120, 225), (120, 135), (120, 315), (200, 0), (200, 180),
        (200, 90), (200, 270),
    ];

    // Exits whose trigger never took him on after the whole sweep, kept in a file (approved 2026-11-14, "remember known
    // failures across restarts": the Oasis exit to Altar of Kings refused him 44 times over several runs). The next time
    // he tries it once the normal way and is then taken through at once, instead of the whole sweep again.
    private const string STUBBORN_EXITS_FILE = "stubborn-exits.txt";
    private static HashSet<string> s_stubbornExits;

    private static string ExitId(string zone, string to) => $"{zone}>{to}";

    private static HashSet<string> StubbornExits() {
        if (s_stubbornExits is not null) {
            return s_stubbornExits;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try {
            // Written for one version of the server only: an update may have fixed the exit, so after an update the list
            // starts over and he tries each again.
            var path = Path.Combine(UltimusWire.SharedFolder, STUBBORN_EXITS_FILE);
            var lines = File.Exists(path) ? File.ReadAllLines(path) : [];
            var version = "version " + ServerStamp();
            if (lines.Length == 0 || lines[0] != version) {
                File.WriteAllLines(path, [version]);
                lines = [];
            }

            foreach (var line in lines.Skip(1)) {
                if (line.Split(' ')[0] is { Length: > 0 } id) {
                    set.Add(id);
                }
            }
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not read {0}: {1}", Logger.Args(STUBBORN_EXITS_FILE, e.Message));
        }

        return s_stubbornExits = set;
    }

    // A whole round at an exit failed: where he stood on each try, the exit's reach, and where it should take him, so the exit
    // can be fixed from this one file. The newest round first; the file keeps the last 40 rounds.
    private void WriteExitTries(UltimusMember.Status leader, UltimusPlanner.Target target, int tries, double seconds) {
        try {
            var reach = OverlayQuestRoute.ExitReach(leader.Zone, target.X, target.Y);
            var round = new List<string> {
                $"{DateTime.Now:yyyy-MM-dd HH:mm} {UltimusText.Zone(leader.Zone)} exit {target.What} at ({target.X:0}, {target.Y:0}), reach {reach:0}, " +
                $"to {target.To}: {tries} tries in {seconds:0} s, never taken on",
            };
            round.AddRange(_exitStood.Select(l => "  " + l));
            round.Add("");
            var path = Path.Combine(UltimusWire.SharedFolder, "exit-tries.txt");
            var old = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
            var rounds = 0;
            var keep = old.TakeWhile(l => !(l.Length > 0 && !l.StartsWith(' ') && ++rounds > 39)).ToList();
            File.WriteAllLines(path, [.. round, .. keep]);
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not write exit-tries.txt: {0}", Logger.Args(e.Message));
        }

        _exitStood.Clear();
    }

    // This server build: its version and when its file was written.
    private static string ServerStamp() {
        try {
            var dll = typeof(UltimusDirectorActor).Assembly.Location;

            return $"{typeof(UltimusDirectorActor).Assembly.GetName().Version} {File.GetLastWriteTimeUtc(dll):o}";
        }
        catch (Exception) {
            return "unknown";
        }
    }

    private static void RememberStubbornExit(string zone, string to, float x, float y) {
        if (string.IsNullOrEmpty(zone) || string.IsNullOrEmpty(to) || !StubbornExits().Add(ExitId(zone, to))) {
            return;
        }

        try {
            File.AppendAllLines(Path.Combine(UltimusWire.SharedFolder, STUBBORN_EXITS_FILE), [$"{ExitId(zone, to)} at ({x:0}, {y:0}) {DateTime.Now:yyyy-MM-dd HH:mm}"]);
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not write {0}: {1}", Logger.Args(STUBBORN_EXITS_FILE, e.Message));
        }
    }

    // Tries before Ahziael takes it through, and the longest it works an exit on its own.
    private const int EXIT_TRIES = 8;
    private static readonly TimeSpan EXIT_MOST = TimeSpan.FromSeconds(100);

    /// <summary>Whether it is working a walk-through exit now (standing still there is part of it, not being stuck).</summary>
    private bool WorkingExit => _exitWait is { } wait && DateTime.UtcNow - wait.Since < TimeSpan.FromSeconds(30);

    // When he last came into an area: an exit round begun before it is over (he went through, or away, and came back).
    private DateTime _zoneArrivedAt = DateTime.MinValue;

    private void IntoExit(UltimusMember.Status leader, UltimusPlanner.Target target) {
        // The same exit again after he went through it (or left the area) is a new round: the old round's clock made it
        // "1 try in 404 s, never taken on" at once (his log, 2026-11-15: Regent's Square into Scotland Yard, which had just worked).
        if (_exitKey != target.Key || _exitFirst < _zoneArrivedAt) {
            _exitKey = target.Key;
            _exitTries = 0;
            _exitFirst = DateTime.UtcNow;
            _exitStood.Clear();
            _exitStartedInside = UltimusPlanner.Far(leader.X, leader.Y, target.X, target.Y)
                                 < OverlayQuestRoute.ExitReach(leader.Zone, target.X, target.Y) - 40f;
        }

        // Not there yet: too far, or right over or under it on another floor.
        var exitZ = TargetZ(leader, target);
        if (UltimusPlanner.Far(leader.X, leader.Y, target.X, target.Y) > 260 || OtherFloor(leader, target)) {
            _exitWait = null;
            ThinkFloor(leader, target);
            WalkTo(0, target with { X = target.X + 5, Y = target.Y + 5, Z = exitZ });

            return;
        }

        if (_exitWait is not { } wait || wait.Key != target.Key) {
            _exitWait = wait = (target.Key, DateTime.UtcNow);
        }

        // Already standing inside the exit's area (a wide one, or where he landed): waiting there never takes him on, so he
        // walks out and in at once instead of first standing in its middle.
        if (!_exitStartedInside && _exitTries == 0 && DateTime.UtcNow - wait.Since < TimeSpan.FromSeconds(6)) {
            WalkTo(0, target with { X = target.X + 5, Y = target.Y + 5 });

            return;
        }

        if (!CanClick(target.Key + "|sweep")) {
            return;
        }

        Clicked(target.Key + "|sweep");
        _exitWait = (target.Key, DateTime.UtcNow);
        _sent[0] = (target, DateTime.UtcNow, leader.X, leader.Y);
        _leaderLastTarget = target;

        var known = !string.IsNullOrEmpty(target.To) && StubbornExits().Contains(ExitId(leader.Zone, target.To));
        if (known && _exitTries == 0) {
            Think($"This exit {target.What} did not take me on before (I wrote it down). I still find my own way through: I try every part " +
                  "of it again, from other sides.", "known-exit|" + target.Key);
        }

        if (_exitTries >= EXIT_TRIES || DateTime.UtcNow - _exitFirst > EXIT_MOST) {
            ExitNotTaking(leader, target);

            return;
        }

        // The part of the exit this try walks in through, entered from the far side of the middle.
        // Each new round starts on other parts of the exit than the last (he adapts instead of repeating the same walk).
        var (far, angle) = s_exitSweep[(_exitTries + (_exitRounds * 3)) % s_exitSweep.Length];
        var turn = angle * MathF.PI / 180f;
        var spot = (X: target.X + (MathF.Cos(turn) * far), Y: target.Y + (MathF.Sin(turn) * far));
        // Only on the exit's own floor: a part of it over a deck's edge or under a balcony is the middle instead.
        if (!OverlayQuestPath.FloorNear(leader.Zone, spot.X, spot.Y, exitZ)) {
            spot = (target.X, target.Y);
        }

        var from = turn + MathF.PI + ((Random.Shared.NextSingle() - 0.5f) * 0.8f);

        // Out far enough to really leave the exit: the game only takes him on when he walks in from outside. A big exit
        // (Entrance Hall's to Grand Arena reaches 382 from its middle) held him inside on every try when he only stepped
        // 300 back, so the step back now clears its whole reach, on floor he can stand on (another side when that one is
        // wall).
        var reach = OverlayQuestRoute.ExitReach(leader.Zone, target.X, target.Y);
        var back = MathF.Max(300f, far + reach + 120f);
        var outside = (X: spot.X + (MathF.Cos(from) * back), Y: spot.Y + (MathF.Sin(from) * back));
        bool Fits(float x, float y) => OverlayQuestPath.OnFloor(leader.Zone, x, y) && OverlayQuestPath.FloorNear(leader.Zone, x, y, exitZ);
        for (var side = 1; side < 8 && reach > 0 && !Fits(outside.X, outside.Y); side++) {
            var other = from + (side * MathF.PI / 4f);
            var tryOut = (X: spot.X + (MathF.Cos(other) * back), Y: spot.Y + (MathF.Sin(other) * back));
            if (Fits(tryOut.X, tryOut.Y)
                && UltimusPlanner.Far(tryOut.X, tryOut.Y, target.X, target.Y) > reach + 40f) {
                (from, outside) = (other, tryOut);
            }
        }

        _exitTries++;
        _exitStood.Add($"try {_exitTries}: stood at ({leader.X:0}, {leader.Y:0}, height {leader.Z:0}), " +
                       $"{UltimusPlanner.Far(leader.X, leader.Y, target.X, target.Y):0} from the middle (its floor at height {exitZ:0}); walks out to ({outside.X:0}, {outside.Y:0}) " +
                       $"{(OverlayQuestPath.OnFloor(leader.Zone, outside.X, outside.Y) ? "on floor" : "off the floor")} and in at ({spot.X:0}, {spot.Y:0})");

        var points = OverlayQuestPath.Walk(leader.CharId, leader.Zone, leader.X, leader.Y, outside.X, outside.Y, body: true, fromZ: leader.Z, toZ: exitZ);
        if (points.Count == 0) {
            points.Add(outside);
        }

        // Through the spot and a little past it, so the game sees it cross the trigger, not stop on its edge.
        points.Add(spot);
        points.Add((spot.X - (MathF.Cos(from) * 60), spot.Y - (MathF.Sin(from) * 60)));
        Note("Ultimus", $"{leader.Name} is at the exit {target.What} and it does not take it on: try {_exitTries} of {EXIT_TRIES}, " +
                        $"walks out and in again through another part of it ({far:0} from its middle).", UltimusLink.NOTABLE);
        if (_exitTries == 1) {
            Think($"I stand at the exit {target.What}, but the game does not take me on. I walk out and in again through every part " +
                  "of it, the middle first and then further out, from all sides. Nobody carries me through: I keep searching for my own way.",
                "exit|" + target.Key);
        }

        _actors[0].Tell(new UltimusMember.WalkTo(points, "walks out of the exit and in again through another part of it"));
    }

    // Every part of the exit was walked and the game never took him on. He is never carried through. The exit is reported
    // (once) and written in the mistakes book, and he walks well away and comes back at it another way, then sweeps it
    // again.
    private int _exitRounds;

    private void ExitNotTaking(UltimusMember.Status leader, UltimusPlanner.Target target) {
        _exitRounds++;
        var tries = _exitTries;
        var seconds = (DateTime.UtcNow - _exitFirst).TotalSeconds;
        _exitTries = 0;
        _exitFirst = DateTime.UtcNow;
        _exitWait = null;
        if (string.IsNullOrEmpty(target.To)) {
            return;
        }

        var where = $"{UltimusText.Zone(leader.Zone)} at ({target.X:0}, {target.Y:0})";
        Note("Ultimus", $"{leader.Name} walked through every part of the exit {target.What} in {where} ({tries} tries, {seconds:0} seconds) " +
                        "and the game never took it on: it walks away, comes back another way and searches again (nobody moves it).", UltimusLink.ABNORMAL);
        var thought = $"I walked through every part of the exit {target.What} ({tries} tries) and the game never took me on. Nobody carries " +
                      "me through: I walk well away, come back at it from another way and search again. It's written in the mistakes book " +
                      "and reported so the exit can be looked at.";
        Think(thought, "through|" + target.Key);
        Announce(SAY_STUCK, $"I can't get through this way to {UltimusText.Zone(target.To)}. Anyone know the way?");
        if (StubbornExits().Contains(ExitId(leader.Zone, target.To)) is false) {
            BotMistakes.Record(UltimusSeat.Current.Key, BotMistakes.STUCK, leader.Zone, target.X, target.Y, target.Quest,
                $"The walk-through exit {target.What} never took it on, though it walked through every part of it.", thought,
                "The exit's trigger in the zone file needs a look; Ultimus keeps searching on his own meanwhile.",
                "walked through every part of the exit");
            Issue("quest", target.Quest, $"The exit {target.What} in {where} never takes Ultimus on, though he walked through every part of it " +
                                         $"({tries} tries). He keeps searching for his own way; nobody moves him.",
                key: "exit-stubborn|" + ExitId(leader.Zone, target.To), level: UltimusLink.NOTABLE);
        }

        WriteExitTries(leader, target, tries, seconds);
        RememberStubbornExit(leader.Zone, target.To, target.X, target.Y);
        OverlayQuestPath.Forget(leader.CharId);
        Aside(0, leader, 600f, 1600f, "walks well away from the exit and comes back at it another way");
    }

    private int _idleRestarts;
    private DateTime _idleRestartAt = DateTime.MinValue;

    // No progress for a long while: the way is looked at fresh (the old walks forgotten) and the next fix for the spot is made.
    private void RestartIdle(double minutes) {
        if (_team.Count == 0) {
            return;
        }

        var leader = _team[0];
        _idleRestarts++;
        _idleRestartAt = DateTime.UtcNow;
        _sent.Clear();
        _clicks.Clear();
        _target = null;
        foreach (var member in _team) {
            OverlayQuestPath.Forget(member.CharId);
        }

        if (leader.Wizard is null || CombatDuelComponent.IsInBattle(leader.GlobalId)) {
            return;
        }

        // The same flags and fixes as standing still (UltimusFixes): a spot where no progress was made gets the next fix not
        // tried there yet, never the same one again.
        Unstick(0, $"made no progress for {minutes} minutes");
    }

    // A finished quest's note when it was picked up partway: its time is kept out of the quest-time book.
    internal const string PARTWAY = "picked up partway, so this time is not the whole quest's";

    private void StartRun(string questName, bool partway = false) {
        if (_runs.ContainsKey(questName) || QuestTemplateCollection.GetQuestByName(questName) is not { } quest) {
            return;
        }

        var kind = QuestStory.KindOf(quest);
        if (kind == QuestStory.SIDE) {
            return;
        }

        var run = new QuestRun { Quest = questName, Title = UltimusText.Title(questName), World = QuestStory.WorldOf(quest), Partway = partway };
        _runs[questName] = run;
        var steps = quest.m_goals?.Count(g => g is not null) ?? 1;
        var fights = quest.m_goals?.Count(g => g is Imcodec.ObjectProperty.TypeCache.BountyGoalTemplate) ?? 0;
        Note("Ultimus", $"STARTED {run.Title} ({kind}, {steps} steps).");
        var self = Self;
        _ = System.Threading.Tasks.Task.Run(() => {
            var answer = UltimusLink.Ask(new UltimusRequest { Op = "quest", Event = "start", Quest = questName, Title = run.Title, World = run.World,
                Steps = steps, Fights = fights }, quiet: true);
            if (answer?.Ok == true) {
                run.Expected = answer.Expected;
            }
        });
    }

    private void Issue(string kind, string quest, string text, string key = null, bool broken = true, string level = null) {
        // A way or exit target carries no quest of its own: the issue is the quest Ultimus is on, so the debug report names it (a loop in and out of an area named no quest and never ended, 2026-11-13).
        if (kind == "quest" && string.IsNullOrEmpty(quest)) {
            quest = _currentQuest;
        }

        key ??= kind + "|" + quest + "|" + text;
        if (_reported.ContainsKey(key)) {
            return;
        }

        _reported[key] = DateTime.UtcNow;
        Count("issues raised");
        var template = string.IsNullOrEmpty(quest) ? null : QuestTemplateCollection.GetQuestByName(quest);

        // A broken step is flagged, never skipped. He keeps trying it as a player would, with unstuck moves only, until
        // Niduus fixes it; the debug report says what to fix.
        level ??= kind switch { "slow" => UltimusLink.MINOR, "team" => UltimusLink.CRITICAL, _ => UltimusLink.NOTABLE };
        var flagged = kind == "quest" && broken && !string.IsNullOrEmpty(quest);
        Note("Ultimus", $"ISSUE{(string.IsNullOrEmpty(quest) ? "" : $" in {UltimusText.Title(quest)}")}: {text}", flagged ? UltimusLink.CRITICAL : level);
        if (flagged) {
            text += " The step looks broken: he keeps trying it as a player would and skips nothing, so it needs a fix.";
            Note("Ultimus", $"BROKEN STEP in {UltimusText.Title(quest)}: flagged for Niduus. I keep trying it the way a player would; I never skip it.", UltimusLink.CRITICAL);
            UltimusJournal.Write(UltimusJournal.STUCK, $"Got stuck on a step of {UltimusText.Title(quest)} that would not work: {UltimusText.Short(text, 90)}",
                _team.Count > 0 ? WorldOf(_team[0].Zone) : "", _team.Count > 0 ? UltimusText.Zone(_team[0].Zone) : "", UltimusText.Title(quest), -1);
            Count("broken steps flagged");
            UltimusLink.Send(new UltimusRequest { Op = "quest", Event = "broken", Quest = quest, Title = UltimusText.Title(quest), Text = "a broken step, flagged; not skipped" });
        }

        // What most likely breaks it: checked against the quest data, the wizard and the live server, and put first in the
        // issue and its debug report. Kept for good at this step, even when it happened once: read first the next time
        // (UltimusDirector.Push.cs).
        if (kind == "quest") {
            RememberStep(quest, _target?.Quest == quest ? _target.Goal : "", text);
        }

        // The report is built in a guard: a fault in it never stops what he was doing (an unstick round broke off at the
        // "flag it" step on a tester's log, 2026-11-13, and the next round started with an empty list of tries).
        try {
            Report(kind, quest, text, template);
        }
        catch (Exception e) {
            Logger.Warning("Ultimus: the issue report could not be finished ({0}): {1}", Logger.Args(text, e));
        }
    }

    private void Report(string kind, string quest, string text, Imcodec.ObjectProperty.TypeCache.QuestTemplate template) {
        // A quest that is only slow, while he is in a battle or busy with another quest, is not blocked: the quest checks
        // then guessed "the wizard lacks something the quest requires" with High confidence for a quest he simply had not
        // got to yet. Say plainly what he is doing instead of guessing a cause.
        var me = _team.Count > 0 ? _team[0] : null;
        var fighting = me is not null && CombatDuelComponent.IsInBattle(me.GlobalId);
        var elsewhere = !string.IsNullOrEmpty(_target?.Quest) && !string.Equals(_target.Quest, quest, StringComparison.OrdinalIgnoreCase);
        var busy = kind == "slow" && (fighting || elsewhere);
        var diagnosis = busy ? null : Diagnose(quest);
        var facts = DebugFacts(quest, template) ?? [];
        if (busy) {
            var why = fighting ? "He is in a battle right now" : $"He is working on another quest right now ({UltimusText.Title(_target.Quest)})";
            text += $" {why}, so this quest is only slow, not blocked.";
            facts.Insert(0, $"Likely cause: none found; {why.ToLowerInvariant()}, so the quest is waiting, not broken.");
        }
        // "Every check passed" says only that his own play is the problem: he checks his own play too, names what he finds,
        // and breaks a flip-flop it shows (it said "every check passed" 75 times on 2026-11-15 while he looped).
        if (diagnosis is { Category: "bot" } && me is not null && OwnPlayCheck(me) is { Length: > 0 } own) {
            diagnosis.LikelyCause += " My own play check: " + own;
        }

        if (diagnosis is not null) {
            text += " " + diagnosis.Summary;
            facts.Insert(0, $"Likely cause ({diagnosis.Confidence} confidence, {diagnosis.Category}): {diagnosis.LikelyCause}");
            facts.Insert(1, $"Can the step be done: {diagnosis.Completable}");
            facts.AddRange(diagnosis.Checks.Select(c => "Check " + c));
            // Once per quest and cause (his log, 2026-11-16: the same "every check passed" 5 times in 10 minutes at one spot);
            // again only when the cause changes or an hour went by. The issue below still carries it each time.
            var said = $"{diagnosis.Category}|{UltimusText.Short(diagnosis.LikelyCause, 80)}";
            if (!_diagnosisSaid.TryGetValue(quest ?? "", out var last) || last.Cause != said || DateTime.UtcNow - last.At > TimeSpan.FromHours(1)) {
                _diagnosisSaid[quest ?? ""] = (said, DateTime.UtcNow);
                Note("Ultimus", $"DIAGNOSIS: {diagnosis.LikelyCause} ({diagnosis.Confidence} confidence)",
                    diagnosis.Confidence == "High" ? UltimusLink.ABNORMAL : UltimusLink.NOTABLE);
            }
        }

        UltimusLink.Issue(kind, quest ?? "", string.IsNullOrEmpty(quest) ? "" : UltimusText.Title(quest),
            template is null ? "" : QuestStory.WorldOf(template), text, Expected(kind, _target), Seen(quest),
            _target?.Goal ?? "", facts);
    }

    // The quests whose TCO7 council heads-up he has already taken in (once a quest per run).
    private readonly HashSet<string> _councilHeard = new(StringComparer.OrdinalIgnoreCase);

    // The diagnosis last written per quest: its cause and when.
    private readonly Dictionary<string, (string Cause, DateTime At)> _diagnosisSaid = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Runs the shared quest diagnosis (BotShared.BotQuestDiagnosis) for Ultimus on <paramref name="quest"/>; null when it can't.</summary>
    private BotShared.BotQuestDiagnosis.Result Diagnose(string quest) {
        try {
            var me = _team.Count > 0 ? _team[0] : null;
            if (me is null) {
                return null;
            }

            var goal = _target is not null && (string.Equals(_target.Quest, quest, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(_target.Quest))
                ? _target.Goal : null;

            return BotShared.BotQuestDiagnosis.Run(me.Wizard, me.Zone, me.ZoneActor, me.X, me.Y, quest, goal, me.Options, me.LastServerText,
                me.Wizard is null ? 0 : me.GlobalId);
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: the diagnosis could not run: {0}", Logger.Args(e.Message));

            return null;
        }
    }

    /// <summary>
    /// The facts a quest is debugged from, one "Name: value" each: the quest's and step's codes and data file, what the
    /// step asks, where the quest arrow points, what Ultimus was going for, and what the server last said to it.
    /// </summary>
    private List<string> DebugFacts(string quest, Imcodec.ObjectProperty.TypeCache.QuestTemplate template) {
        var facts = new List<string>();
        try {
            var me = _team.Count > 0 ? _team[0] : null;
            var wizard = me?.Wizard;
            if (template is not null) {
                facts.Add($"Quest code: {quest}");
                facts.Add($"Quest kind: {QuestStory.KindOf(template)} (world {QuestStory.WorldOf(template)})");
                facts.Add($"Quest data file: data/spiraldb/QuestTemplates/questtemplates_{quest}.json");
                facts.Add($"Quest giver area: {QuestGuide.GiverZone(template)}");
                var held = wizard?.QuestBehavior?.CurrentQuestInstances?.FirstOrDefault(q => q is not null
                    && string.Equals(q.QuestName, quest, StringComparison.OrdinalIgnoreCase));
                foreach (var goal in (template.m_goals ?? []).Where(g => g is not null)) {
                    string name = goal.m_goalName;
                    var state = held is null ? (wizard?.HasCompletedQuest(quest) == true ? "quest done" : "quest not held")
                        : held.IsGoalCompleted(name) ? "done" : held.IsGoalActive(name) ? "ACTIVE" : "not open yet";
                    var spots = Imlight.CoreLib.Game.Services.QuestArrowGoals.GetSpots(template, goal).Take(3).Select(s => $"{s.Zone} ({s.Spot.X:0}, {s.Spot.Y:0})").ToList();
                    facts.Add($"Step {name}: {goal.GetType().Name.Replace("Template", "")}, \"{OverlayQuestTracker.StepTitle(goal)}\", {state}, " +
                              $"area {(string.IsNullOrEmpty((string) goal.m_destinationZone) ? "(none named)" : (string) goal.m_destinationZone)}, " +
                              $"arrow {(spots.Count == 0 ? "(no spot)" : string.Join("; ", spots))}{GoalDetail(goal)}");
                }
            }

            if (_target is { } target) {
                facts.Add($"Going for: {target.Kind} \"{target.What}\" at ({target.X:0}, {target.Y:0}), template {target.Template}, object {target.GlobalId}" +
                          $"{(string.IsNullOrEmpty(target.To) ? "" : $", to {target.To}")}, key {target.Key}" +
                          $"{(target.Template == 0 ? "" : $" ({TemplateName(target.Template)})")}");
                if (target.Problem.Length > 0) {
                    facts.Add($"Planner says: {target.Problem}");
                }

                facts.Add($"On this step for: {Minutes((DateTime.UtcNow - _targetSince).TotalSeconds)}");
            }

            if (me is not null) {
                facts.Add($"Ultimus: level {wizard?.MagicSchoolBehavior?.Level ?? 0}, {me.Zone} at ({me.X:0}, {me.Y:0}, {me.Z:0}), {(wizard?.ZoneIsInstance == true ? "in an instance" : "in the open world")}, state {me.State}");
                facts.Add($"NPCs and objects it can click here: {(me.Options.IsEmpty ? "none" : string.Join("; ", me.Options.Take(6).Select(o => $"{o.Key}: {string.Join(", ", o.Value.Select(v => v.Service))}")))}");
                if (me.LastServerText.Length > 0) {
                    facts.Add($"Server last said: {UltimusText.Short(me.LastServerText, 200)}");
                }

                if (me.LastDialog > DateTime.MinValue) {
                    facts.Add($"Last dialog: {(DateTime.UtcNow - me.LastDialog).TotalSeconds:0} seconds ago");
                }

                facts.Add($"Clicks on this step: {string.Join(", ", _clicks.Where(c => _target is not null && c.Key.StartsWith(_target.Key, StringComparison.Ordinal)).Select(c => $"{c.Key} x{c.Value.Times}").DefaultIfEmpty("none"))}");
            }
        }
        catch (Exception e) {
            facts.Add($"(could not read everything: {e.Message})");
        }

        return facts;

        static string GoalDetail(Imcodec.ObjectProperty.TypeCache.GoalTemplate goal) => goal switch {
            Imcodec.ObjectProperty.TypeCache.PersonaGoalTemplate persona => $", talk to {(string) persona.m_personaName}",
            Imcodec.ObjectProperty.TypeCache.BountyGoalTemplate bounty => $", defeat {string.Join("/", (bounty.m_npcAdjectives ?? []).Select(a => (string) a))}",
            _ => "",
        };
    }

    private static string TemplateName(ulong template) {
        try {
            return Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate((uint) template) is Imcodec.ObjectProperty.TypeCache.WizGameObjectTemplate found ? (string) found.m_objectName ?? "" : "";
        }
        catch (Exception) {
            return "";
        }
    }

    /// <summary>What a player would do and see at the step Ultimus is on, in plain words, for an issue.</summary>
    private static string Expected(string kind, UltimusPlanner.Target target) {
        if (kind == "slow") {
            return "A player finishes this quest in about the time it took before (the expected time above).";
        }

        if (target is null) {
            return kind == "team"
                ? "A player always has a story quest to follow: the quest arrow points to the next step, and a quest giver offers the next quest."
                : "A player can do every step of the quest from what is in the game.";
        }

        var step = $"\"{target.What}\"";
        return target.Kind switch {
            UltimusPlanner.TALK => $"A player walks to the NPC the quest arrow points at for {step}, clicks it, reads the dialog, and the step is done.",
            UltimusPlanner.OFFER => $"A player walks to the quest giver, clicks it and is offered the quest {UltimusText.Title(target.Quest)}.",
            UltimusPlanner.FIGHT => $"A player walks into the creature for {step}; a battle starts, and winning it counts for the step. " +
                                      "A player alone at the level the quest asks for wins it within a few tries.",
            UltimusPlanner.USE => $"A player walks to the quest arrow's spot for {step}, clicks the object there, and the step is done.",
            UltimusPlanner.SPOT => $"A player walks to the place the quest arrow points at for {step}, and the step is done on arrival.",
            UltimusPlanner.EXIT or UltimusPlanner.DOOR or UltimusPlanner.SPIRAL =>
                $"A player can walk from where they stand to {UltimusText.Zone(target.To)} through this way for {step}.",
            UltimusPlanner.TRAIN => "A player walks to the trainer, opens the training window and learns the spell with training points.",
            UltimusPlanner.SHOP => "A player walks to the shop, opens it and buys the item with gold.",
            _ => $"A player can do {step} from what is in the game.",
        };
    }

    /// <summary>Where each wizard was and what it held for the quest when the issue came up.</summary>
    private List<string> Seen(string quest) {
        var lines = new List<string>();
        foreach (var member in _team) {
            var held = string.IsNullOrEmpty(quest) ? null : member.Wizard?.QuestBehavior?.CurrentQuestInstances?
                .FirstOrDefault(q => q is not null && string.Equals(q.QuestName, quest, StringComparison.OrdinalIgnoreCase));
            var goals = held?.GoalProgress?.Where(g => g is not null && held.IsGoalActive(g.GoalName)).Select(g => (string) g.GoalName).ToList() ?? [];
            lines.Add($"{member.Role} {member.Name}: level {member.Wizard?.MagicSchoolBehavior?.Level ?? 0}, {member.State}, " +
                      $"{UltimusText.Zone(member.Zone)} at ({member.X:0}, {member.Y:0}){(CombatDuelComponent.IsInBattle(member.GlobalId) ? ", in a battle" : "")}" +
                      (string.IsNullOrEmpty(quest) ? "" : held is null ? ", does not hold the quest" : $", on step {(goals.Count == 0 ? "(none active)" : string.Join(", ", goals))}"));
        }

        return lines;
    }

    // The overlay Quest Tracker's list for a wizard (read only); null when it can't be read just now.
    internal static JsonObject BotQuestTrackerFor(WizardData.Models.Player.Wizard wizard, string pick) {
        if (wizard is null) {
            return null;
        }

        try {
            var list = OverlayQuestTracker.Build(wizard, null, pick ?? "");
            // Each quest's world by its full name, for the quest boxes on Ahziael's pages.
            foreach (var row in (list["quests"] as JsonArray ?? []).OfType<JsonObject>()) {
                row["wn"] = WorldName((string) row["w"] ?? "");
            }

            return list;
        }
        catch (Exception ex) {
            Logger.Debug("Ultimus: quest tracker for the status could not be read: {0}", Logger.Args(ex.Message));

            return null;
        }
    }

    private void WriteStatus(string state, string why) {
        try {
            var members = new JsonArray();
            foreach (var member in _team) {
                var wizard = member.Wizard;
                var stats = wizard?.GameStats;
                members.Add(new JsonObject {
                    ["role"] = member.Role,
                    ["name"] = member.Name,
                    ["state"] = member.State,
                    ["level"] = wizard?.MagicSchoolBehavior?.Level ?? 0,
                    ["zone"] = UltimusText.Zone(member.Zone),
                    ["health"] = stats is null ? "" : $"{stats.m_currentHitpoints}/{stats.m_baseHitpoints + stats.m_bonusHitpoints}",
                    ["gold"] = stats?.m_currentGold ?? 0,
                    ["training"] = wizard?.MagicSchoolBehavior?.TrainingPoints ?? 0,
                    ["battle"] = CombatDuelComponent.IsInBattle(member.GlobalId),
                    ["quests"] = wizard?.QuestBehavior?.CurrentQuestInstances?.Count ?? 0,
                    // What Ahziael's Ultimus page shows under each wizard: its quests, gear, deck and trained spells.
                    ["questList"] = new JsonArray([.. (wizard?.QuestBehavior?.CurrentQuestInstances?.ToList() ?? [])
                        .Where(q => q is not null).Select(q => (JsonNode) UltimusText.Title(q.QuestName))]),
                    ["gear"] = new JsonArray([.. BotShared.BotGear.Describe(wizard).Select(g => (JsonNode) g)]),
                    ["deck"] = wizard?.SpellbookBehavior?.SpellList is { } deck
                        ? BotShared.BotCards.Describe(deck.Where(d => d is not null).Select(d => ((uint) d.m_templateID, (int) d.m_quantity)))
                        : "",
                    ["deckFor"] = _deckFor.GetValueOrDefault(member.Role) ?? "",
                    // The quest it plays now and the step it is on, for Ahziael's sheet.
                    ["questNow"] = _currentQuest is null ? "" : UltimusText.Title(_currentQuest),
                    ["stepNow"] = _target is null ? "" : Describe(_target),
                    ["spells"] = new JsonArray([.. (wizard?.SpellbookBehavior?.LearnedSpellTemplateIds?.ToList() ?? [])
                        .Select(id => UltimusText.SpellName(id)).Where(n => !string.IsNullOrEmpty(n)).Distinct().Order().Select(n => (JsonNode) n)]),
                    // His training plan from his own fights, for his Training plan card in Ahziael.
                    // For the card's points bar and its Pin button.
                    ["charId"] = member.CharId.ToString(),
                    ["trainingGoal"] = wizard is null ? "" : BotShared.BotTrainingPlan.For(wizard, member.CharId)?.Goal ?? "",
                    ["trainingNeeds"] = wizard is null ? 0 : BotShared.BotTrainingPlan.For(wizard, member.CharId)?.Points ?? 0,
                    ["trainingPlan"] = wizard is null ? "" : BotShared.BotTrainingPlan.Card(BotShared.BotTrainingPlan.For(wizard, member.CharId),
                        wizard.MagicSchoolBehavior?.TrainingPoints ?? 0),
                });
                // Stats, deck cards and school, the same sheet as the Quest Team's.
                BotShared.BotSheet.Fill((JsonObject) members[^1], wizard, member.Role);
                // Every quest he holds, as the overlay's Quest Tracker lists them, for the Quest Tracker box on Ahziael's
                // Ultimus page.
                ((JsonObject) members[^1])["questTracker"] = BotQuestTrackerFor(wizard, _currentQuest);
                // His quest tracker in detail: world, area, steps with counts, why, next, parked and needs help (Tracker.cs).
                if (member == _team[0]) {
                    var detail = TrackerDetail(member);
                    ((JsonObject) members[^1])["tracker"] = detail;
                    UltimusSpectate.NoteDetail(detail);
                }
            }

            var run = _currentQuest is null ? null : _runs.GetValueOrDefault(_currentQuest);
            var status = new JsonObject {
                ["state"] = state,
                ["why"] = why ?? "",
                ["doing"] = _team.Count > 0 && _team[0].Wizard is not null && CombatDuelComponent.IsInBattle(_team[0].GlobalId) ? "in a battle" : _doing,
                ["quest"] = _currentQuest is null ? "" : UltimusText.Title(_currentQuest),
                ["questCode"] = _currentQuest ?? "",
                ["questFor"] = run is null ? 0 : (int) (DateTime.UtcNow - run.Started).TotalSeconds,
                ["questExpected"] = run is null ? 0 : (int) run.Expected,
                ["lastProgress"] = _lastProgress.ToString("o"),
                ["at"] = DateTime.UtcNow.ToString("o"),
                ["today"] = Summary(),
                ["members"] = members,
                // Where he is in his world's story, and a time to the next world at his pace.
                ["progress"] = _team.Count > 0 ? BotShared.BotProgress.Json(BotShared.BotProgress.ULTIMUS, _team[0].Wizard, _currentQuest ?? _target?.Quest, note: true) : null,
            };
            // True Form's own lines for his page in Ahziael.
            if (_seat.IsTrueForm) {
                var home = TrueForm.Home;
                status["trueForm"] = new JsonObject {
                    ["with"] = TrueForm.With ?? "",
                    ["mode"] = $"{TrueForm.Words(TrueForm.Now)}, as a {TrueForm.School} wizard{(TrueForm.Special ? " in " + TrueForm.SetupWords(TrueForm.Kind).Replace("my ", "his ") : "")}",
                    ["school"] = TrueForm.School.ToString(),
                    ["asked"] = TrueForm.Asked,
                    ["spellLevel"] = TrueForm.SpellLevel(),
                    ["devSpells"] = TrueForm.DevSpellsNow,
                    ["home"] = $"{UltimusText.Zone(home.Zone)} ({home.X:0}, {home.Y:0})",
                    ["requested"] = new JsonArray([.. TrueForm.Requested.Select(id => (JsonNode) (TrueFormPool.Of(id)?.Shown ?? id.ToString()))]),
                };
            }

            UltimusLink.Send(new UltimusRequest { Op = "status", Json = status.ToJsonString() });
            // The overlay's Ultimus Spectator draws this quest's way on Ultimus's own minimap (read only).
            // Always what is true this moment (approved 2026-11-14, "an always-accurate Spectator status line"): the quest's
            // real step from his quest book, and what he is doing now (a battle, a heal, a Recall), not the last plan.
            var leaderNow = _team.Count > 0 ? _team[0] : null;
            var stepNow = leaderNow?.Wizard is null ? "" : SocialSelf(leaderNow).Step ?? "";
            var doingNow = leaderNow?.Wizard is not null && CombatDuelComponent.IsInBattle(leaderNow.GlobalId) ? "in a battle" : _doing;
            UltimusSpectate.NoteStatus(_currentQuest ?? _target?.Quest, stepNow.Length > 0 ? stepNow : _target is null ? "" : Describe(_target), doingNow,
                _leaderZone, _target?.X, _target?.Y);
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not write the status: {0}", Logger.Args(e.Message));
        }
    }

    // Everything Ultimus does is said as "Ultimus: ..." (a line that starts with its name again drops it).
    private static void Note(string who, string text, string level = null)
        => UltimusLink.Note(UltimusRoster.NAME, text.StartsWith(UltimusRoster.NAME + " ", StringComparison.Ordinal) ? text[(UltimusRoster.NAME.Length + 1)..] : text, level);

    // ---------------------------------------------------------------------
    // Oddities it notices (pink in Ahziael)
    // ---------------------------------------------------------------------

    private int _lastLevel = -1;
    private DateTime _fightWalkSince = DateTime.MaxValue;
    private string _fightWalkKey = "";
    private DateTime _nextOddLook = DateTime.MinValue;
    private readonly HashSet<string> _oddTold = [];

    // Things that are not a broken step but not what a player would expect either; each told once.
    private void NoticeOddities() {
        if (DateTime.UtcNow < _nextOddLook || _team.Count == 0) {
            return;
        }

        _nextOddLook = DateTime.UtcNow.AddSeconds(2);
        var me = _team[0];
        var level = me.Wizard?.MagicSchoolBehavior?.Level ?? 0;

        // More than one level at once: one battle or quest gives a player one level at most.
        if (_lastLevel > 0 && level > _lastLevel + 1) {
            Odd($"level|{level}", $"went from level {_lastLevel} to {level} at once; one battle or quest gives a player one level at most.");
        }

        _lastLevel = level;

        // Standing on the creature it walked into for a while and no battle started.
        if (_target is { Kind: UltimusPlanner.FIGHT } fight && !CombatDuelComponent.IsInBattle(me.GlobalId)
            && UltimusPlanner.Far(me.X, me.Y, fight.X, fight.Y) < 60) {
            if (_fightWalkKey != fight.Key) {
                _fightWalkKey = fight.Key;
                _fightWalkSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - _fightWalkSince > TimeSpan.FromSeconds(20)) {
                Odd($"nobattle|{fight.Key}|{fight.GlobalId}", $"stood on the creature for \"{fight.What}\" ({TemplateName(fight.Template)}) for 20 seconds and no battle started; a player walking into it starts one.");
                // Left alone for a while, so the next look picks another (BotShared.DudCreatures).
                if (!BotShared.DudCreatures.IsDud(fight.GlobalId) && !DudStep(fight)) {
                    BotShared.DudCreatures.Mark(fight.GlobalId);
                    // The step itself too: a step that points at a spot with no live creature (GlobalId 0) or picks a
                    // different copy of it each look would otherwise never count as left alone (UltimusDirector.Smart.cs).
                    if (!string.IsNullOrEmpty(fight.Quest)) {
                        _dudSteps[StepKey(fight)] = DateTime.UtcNow + BotShared.DudCreatures.LeaveFor;
                    }
                    // His own step's creature in a dungeon copy that starts no battle: that copy can't give the step.
                    if (!string.IsNullOrEmpty(fight.Quest) && me.Wizard?.ZoneIsInstance == true && !fight.Key.StartsWith("floor|", StringComparison.Ordinal)) {
                        _dudStepAt = (me.Zone ?? "", DateTime.UtcNow, StepKey(fight));
                    }
                    // A floor's fight on the step's own creature counts for that step too: Idunn (2026-11-20, Counterweight
                    // West) lost to Bellows twice, came back by Dungeon Recall, and Bellows, reached as the room's circle
                    // fight, never fought again; the step then read "no creature here" and she rested beside it 40 minutes.
                    else if (me.Wizard?.ZoneIsInstance == true && fight.Key.StartsWith("floor|", StringComparison.Ordinal)
                             && MinimapIndex.In(me.ZoneActor).FirstOrDefault(m => m.Object?.m_globalID.Full == fight.GlobalId) is { } mark
                             && UltimusPlanner.QuestFoeStep(me.Wizard, mark) is { } stepOf) {
                        _dudStepAt = (me.Zone ?? "", DateTime.UtcNow, stepOf);
                    }
                    Think($"I stood on this {TemplateName(fight.Template)} for 20 seconds and no battle started, so it can't be fought right now. " +
                          $"I leave it alone for {BotShared.DudCreatures.LeaveFor.TotalMinutes:0} minutes and pick another.", "dud|" + fight.GlobalId);
                }
            }
        }
        else {
            _fightWalkKey = "";
        }

        // Health or mana over its most. Not just after a swap: taking off a piece with health lowers the most before the
        // game trims the health (v0.10.852: flagged pink right after he put on the Adept ring).
        if (DateTime.UtcNow - _gearChangedAt > TimeSpan.FromMinutes(1) && me.Wizard?.GameStats is { } stats && stats.m_currentHitpoints > (stats.m_baseHitpoints + stats.m_bonusHitpoints) * 1.05 + 1) {
            Odd($"hp|{level}", $"has {stats.m_currentHitpoints} health, more than its most ({stats.m_baseHitpoints + stats.m_bonusHitpoints}).");
        }
    }

    private void Odd(string key, string text) {
        if (_oddTold.Add(key)) {
            UltimusLink.Abnormal(text);
            Count("oddities noticed");
        }
    }

    // The day's tally, for Ahziael's Ultimus page and a summary at the end of each day.
    private readonly Dictionary<string, long> _today = new(StringComparer.Ordinal);
    private DateTime _todayDate = DateTime.Now.Date;

    private void Count(string what, long amount = 1) {
        _today[what] = _today.GetValueOrDefault(what) + amount;
        SessionCount(what, amount);
    }

    private string Summary() {
        var levels = string.Join(", ", _team.Select(m => $"{m.Role} {m.Wizard?.MagicSchoolBehavior?.Level ?? 0}"));
        var counts = _today.Count == 0 ? "nothing yet" : string.Join(", ", _today.Select(c => $"{c.Value:N0} {c.Key}"));

        return $"{counts}. Levels: {levels}.";
    }

    private void RollDay() {
        if (DateTime.Now.Date == _todayDate) {
            return;
        }

        var day = _todayDate.ToString("dddd d MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var summary = Summary();
        Note("Ultimus", $"DAILY SUMMARY for {day}: {summary}");
        UltimusLink.Send(new UltimusRequest { Op = "quest", Event = "daily summary", Quest = "", Title = $"Day {day}", Text = summary });
        _today.Clear();
        _todayDate = DateTime.Now.Date;
    }

    private static string Describe(UltimusPlanner.Target target) => target.Kind switch {
        UltimusPlanner.TALK => $"{target.What} ({UltimusText.Title(target.Quest)})",
        UltimusPlanner.OFFER => target.What,
        UltimusPlanner.FIGHT => $"{target.What} ({UltimusText.Title(target.Quest)})",
        UltimusPlanner.SPOT or UltimusPlanner.USE => $"{target.What} ({UltimusText.Title(target.Quest)})",
        _ => target.What,
    };

    private static float Far(UltimusMember.Status a, UltimusMember.Status b) => UltimusPlanner.Far(a.X, a.Y, b.X, b.Y);

    private static string Minutes(double seconds) => seconds < 90 ? $"{seconds:0} s" : $"{seconds / 60:0} min";

}
