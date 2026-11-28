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

namespace Imlight.CoreLib.Game.QuestTeam;

/// <summary>
/// The Quest Team: four wizards, Ice, Life, Death and Storm, who play the World and Story quests together from level 1
/// and report which ones work. Always in that order: Ice leads and the others follow one behind the other, they go into
/// battles in that order, and they never split up unless an area takes one at a time. They walk everywhere, talk to NPCs,
/// fight, and train at their school trainers like players. What they do goes to the Quest Team's log; a quest that can't
/// be done, a team that is stuck, a fight lost again and again, or a quest taking much longer than expected is an issue
/// Ahziael announces, with the log of what happened.
/// </summary>
internal static class QuestTeamDirector {

    private static readonly System.Threading.Lock s_lock = new();
    private static IActorRef s_actor;
    private static DateTime s_retryAt = DateTime.MinValue;

    /// <summary>The team plays (its mini server answers): started once.</summary>
    internal static void EnsureRunning() {
        lock (s_lock) {
            if (s_actor is not null || DateTime.UtcNow < s_retryAt || QuestTeamHost.System is not { } system || QuestTeamHost.Server is null) {
                return;
            }

            s_actor = system.ActorOf(Props.Create(() => new QuestTeamDirectorActor()), $"quest-team-{Guid.NewGuid():N}");
        }
    }

    /// <summary>The team logs out (the switch is off or its mini server stopped).</summary>
    internal static void Stop(string why) {
        lock (s_lock) {
            if (s_actor is null) {
                return;
            }

            s_actor.Tell(new QuestTeamDirectorActor.Halt(why));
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

    // ---- the team's wizards, for the battles (CombatDuelComponent.QuestTeam.cs) ----

    private static volatile Dictionary<ulong, string> s_roles = [];
    private static volatile List<QuestTeamMember.Status> s_members = [];

    internal static void Remember(IEnumerable<QuestTeamMember.Status> members) {
        s_members = [.. members];
        s_roles = s_members.ToDictionary(m => m.GlobalId, m => m.Role);
    }

    internal static void Forget() {
        s_roles = [];
        s_members = [];
    }

    private static volatile Dictionary<string, IActorRef> s_actors = [];
    private static long s_mobsComingUntil;

    /// <summary>The actor (pretend game) of a Quest Team wizard by role, or null.</summary>
    internal static IActorRef ActorOf(string role) => role is null ? null : s_actors.GetValueOrDefault(role);

    internal static void RememberActors(Dictionary<string, IActorRef> actors) => s_actors = actors;

    /// <summary>Whether more of the creatures the team fights for are near its battle and may still walk in.</summary>
    internal static bool MobsComing => DateTime.UtcNow.Ticks < System.Threading.Interlocked.Read(ref s_mobsComingUntil);

    internal static void SetMobsComing(bool coming)
        => System.Threading.Interlocked.Exchange(ref s_mobsComingUntil, coming ? DateTime.UtcNow.AddSeconds(6).Ticks : 0);

    private static long s_formationBrokeAt;
    private static volatile string s_formationWhy = "";

    /// <summary>A battle saw the team's formation broken and the team fled (CombatDuelComponent.QuestTeam.cs).</summary>
    internal static void FormationBroke(string why) {
        s_formationWhy = why ?? "";
        System.Threading.Interlocked.Exchange(ref s_formationBrokeAt, DateTime.UtcNow.Ticks);
    }

    /// <summary>When the formation last broke (UTC), and why.</summary>
    internal static (DateTime At, string Why) LastFormationBreak
        => (new DateTime(System.Threading.Interlocked.Read(ref s_formationBrokeAt), DateTimeKind.Utc), s_formationWhy);

    /// <summary>The team's four wizards as they are now (for .questteam tp), empty while the team is not playing.</summary>
    internal static IReadOnlyList<QuestTeamMember.Status> Members => s_members;

    /// <param name="Stuck">The team's stuck line, while it is stuck.</param>
    /// <param name="ReadAhead">What reading the quest ahead warned of (QuestTeamDirector.ReadAhead.cs).</param>
    internal sealed record Spectated(string Quest, string Step, string Doing, string Stuck = "", string ReadAhead = "");

    private static volatile Spectated s_spectateNow = new("", "", "");

    /// <summary>The team's quest (its code), step and what it does now, for the Quest Team Spectator (read only).</summary>
    internal static Spectated SpectateNow {
        get => s_spectateNow;
        set => s_spectateNow = value;
    }

    /// <summary>The role (Ice, Life, Death, Storm) of a Quest Team wizard by its object id, or null for anyone else.</summary>
    internal static string RoleOf(ulong globalId) => s_roles.GetValueOrDefault(globalId);

}

internal sealed partial class QuestTeamDirectorActor : ReceiveActor, IWithTimers {

    internal sealed record Halt(string Why);

    private sealed record Tick;

    private sealed record Loaded(List<QuestTeamRoster.Member> Members);

    public ITimerScheduler Timers { get; set; }

    private const double TICK_SECONDS = 0.5;

    // How close a follower keeps to the wizard before it, and when it is too far for the leader to go on.
    private const float FOLLOW_GAP = 90;
    private const float FOLLOW_FAR = 650;

    private readonly List<QuestTeamMember.Status> _team = [];
    private readonly List<IActorRef> _actors = [];
    private bool _starting;

    // What each wizard was last sent to (so it is not sent again every tick).
    private readonly Dictionary<int, (QuestTeamPlanner.Target Target, DateTime At, float X, float Y)> _sent = [];

    // The leader's target and the clicks already made for it.
    private QuestTeamPlanner.Target _target;

    // A street teleporter the team gathers at, and until when (kept up while the leader waits there).
    private QuestTeamPlanner.Target _gather;
    private DateTime _gatherUntil = DateTime.MinValue;
    private DateTime _targetSince = DateTime.UtcNow;
    private readonly Dictionary<string, (int Times, DateTime Last)> _clicks = [];
    private DateTime _nextClick = DateTime.MinValue;

    // Where the leader left an area, for the ones behind.
    private readonly List<(string Zone, float X, float Y, QuestTeamPlanner.Target How, DateTime At)> _trail = [];
    private string _leaderZone = "";
    private float _leaderLastX, _leaderLastY;
    private QuestTeamPlanner.Target _leaderLastTarget;

    // Progress, for the log and the alerts.
    private string _signature = "";
    private DateTime _lastProgress = DateTime.UtcNow;
    private readonly Dictionary<string, QuestRun> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenGoals = [];
    private readonly Dictionary<string, int> _losses = [];
    private readonly Dictionary<string, DateTime> _reported = [];
    private readonly bool[] _wasInBattle = new bool[4];
    private string _currentQuest;
    private DateTime _nextStatus = DateTime.MinValue;
    private DateTime _nextGroupTry = DateTime.MinValue;
    private DateTime _apartSince = DateTime.MinValue;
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

        /// <summary>Time the team spent on another quest while holding this one: not counted against it (the same false
        /// "too slow" alarms Ultimus raised for a quest he had set aside).</summary>
        public double ParkedSeconds;

        internal double Seconds => Math.Max(0, (DateTime.UtcNow - Started).TotalSeconds - ParkedSeconds);
    }

    private DateTime _runsCheckedAt = DateTime.UtcNow;

    private string _lastQuestWorked;

    public QuestTeamDirectorActor() {
        Receive<Halt>(m => {
            Note("Team", $"logs out: {m.Why}.");
            foreach (var actor in _actors) {
                actor.Tell(new QuestTeamMember.Disconnect(m.Why));
            }

            QuestTeamDirector.Forget();
            WriteStatus("off", m.Why);
            Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(2), Self, PoisonPill.Instance, Self);
        });
        Receive<Loaded>(OnLoaded);
        Receive<TeamStuckIdea>(OnTeamStuckIdea);
        Receive<TeamAiPick>(OnTeamAiPick);
        Receive<TeamAiWorded>(OnTeamAiWorded);
        Receive<TeamTalkLine>(OnTeamTalkLine);
        Receive<Tick>(_ => {
            try {
                OnTick();
            }
            catch (Exception e) {
                Logger.Error("Quest Team: {0}", Logger.Args(e));
            }
        });
    }

    protected override void PreStart() {
        StartTeam(restart: false);
        base.PreStart();
    }

    private void StartTeam(bool restart) {
        if (_starting) {
            return;
        }

        _starting = true;
        _doing = restart ? "making four new wizards" : "logging in";
        var self = Self;
        _ = System.Threading.Tasks.Task.Run(() => {
            var members = restart ? QuestTeamRoster.Restart() : QuestTeamRoster.Load();
            self.Tell(new Loaded(members));
        });
    }

    private void OnLoaded(Loaded loaded) {
        _starting = false;
        // The NPC location book Ultimus reads, shared: built or read once, whichever bot starts first.
        Ultimus.UltimusNpcBook.BuildInBackground();
        if (loaded.Members is null) {
            Issue("team", null, "The Quest Team's wizards could not be made or loaded. The server log says why.");
            QuestTeamDirector.Failed(Self);

            return;
        }

        QuestTeamRoster.Remember(loaded.Members);
        _usernames = loaded.Members.Select(m => m.Username).Where(u => !string.IsNullOrEmpty(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _team.Clear();
        _actors.Clear();
        foreach (var member in loaded.Members) {
            var status = new QuestTeamMember.Status { Role = member.Role, CharId = member.CharId, AccountId = member.AccountId, Name = member.Name };
            _team.Add(status);
            var actor = Context.ActorOf(QuestTeamMember.Props(member, status), $"member-{member.Role.ToLowerInvariant()}");
            _actors.Add(actor);
        }

        QuestTeamDirector.Remember(_team);
        QuestTeamDirector.RememberActors(_team.Select((m, i) => (m.Role, Actor: _actors[i])).ToDictionary(x => x.Role, x => x.Actor));
        Note("Team", $"is {string.Join(", ", _team.Select(m => $"{m.Name} ({m.Role})"))}. They log in one after the other.");

        // They log in in their order, a moment apart.
        for (var i = 0; i < _actors.Count; i++) {
            Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(1 + (i * 3)), _actors[i], new QuestTeamMember.Connect(), Self);
        }

        _lastProgress = DateTime.UtcNow;
        Timers.StartPeriodicTimer("tick", new Tick(), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(TICK_SECONDS));
    }

    // ---------------------------------------------------------------------
    // Each half second
    // ---------------------------------------------------------------------

    private void OnTick() {
        if (_team.Count != 4) {
            return;
        }

        // Everything the team writes in the shared brain is team data, never solo.
        BotKnowledge.SetParty("Quest Team", $"team of {_team.Count}");

        // Ahziael's Restart: everyone logs out, four new wizards, in again.
        var restartFile = Path.Combine(QuestTeamWire.Folder, QuestTeamWire.RESTART_FILE);
        if (File.Exists(restartFile)) {
            try {
                File.Delete(restartFile);
            }
            catch (IOException) {
                return;
            }

            Note("Team", "Restart asked in Ahziael: the team logs out and four new level 1 wizards are made.");
            foreach (var actor in _actors) {
                actor.Tell(PoisonPill.Instance);
            }

            Timers.Cancel("tick");
            QuestTeamDirector.Forget();
            _runs.Clear();
            _seenGoals.Clear();
            _losses.Clear();
            _trail.Clear();
            _stuck.Clear();
            _target = null;
            _currentQuest = null;
            ForgetResume();
            StartTeam(restart: true);

            return;
        }

        TrackProgress();
        ReadAheadTick();
        RequestsTick();
        if (DateTime.UtcNow >= _nextStatus) {
            _nextStatus = DateTime.UtcNow.AddSeconds(4);
            WriteStatus("on", null);
        }

        if (_team.Any(m => m.State != "playing" || m.Wizard is null)) {
            _doing = "waiting for everyone to be in the game";

            return;
        }

        // Where they left off before a restart, once; then saved every 20 seconds (QuestTeamDirector.Resume.cs).
        ReadResume();
        SaveResume();

        KeepGrouped();
        UsePotions();
        AnswerPlayers();
        // What the team is doing, for ".questteam why" (UltimusNow).
        Ultimus.UltimusNow.Team = (_doing ?? "", _currentQuest ?? "");
        TeamTalk();

        // Paused in Ahziael: they stand where they are, logged in (a battle still plays out by itself).
        if (DateTime.UtcNow >= _nextPauseLook) {
            _nextPauseLook = DateTime.UtcNow.AddSeconds(2);
            // The watchdog's pause from before an update is lifted: the update may be the fix (BotShared.WatchdogPause).
            if (BotShared.WatchdogPause.ClearIfUpdated(QuestTeamWire.Folder, QuestTeamWire.PAUSE_FILE, WATCHDOG_STOP_FILE)) {
                Note("Team", "a new update is installed since the watchdog stopped the team, so the watchdog's pause is lifted and the team carries on.", QuestTeamLink.NOTABLE);
            }

            var paused = File.Exists(Path.Combine(QuestTeamWire.Folder, QuestTeamWire.PAUSE_FILE));
            _pausedByWatchdog = paused && BotShared.WatchdogPause.ByWatchdog(QuestTeamWire.Folder, QuestTeamWire.PAUSE_FILE);
            if (paused != _paused) {
                _paused = paused;
                _progressAt = DateTime.UtcNow;
                Note("Team", paused ? "is paused in Ahziael: they stand still." : "is resumed in Ahziael.");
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

        // The formation broke in a battle and they fled: they gather again before anything else.
        if (Regroup()) {
            return;
        }

        // A battle: the ones not in it join, in the team's order.
        if (HandleBattle()) {
            return;
        }

        // A short break after ten alarms on one step (QuestTeamDirector.Approach.cs).
        if (OnBreak()) {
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
                                      (_target is null ? "." : $", at \"{_target.What}\"."), key: "dialog|" + quest + "|" + _target?.Key, skipStep: false, level: QuestTeamLink.NOTABLE);
            }

            return;
        }

        _dialogSince = DateTime.MaxValue;

        // Nobody stands in one place for ever (QuestTeamDirector.Stuck.cs).
        LookForStuck();

        // Better gear on, and decks that miss new spells redone (QuestTeamDirector.Gear.cs).
        KeepGearAndDecks();

        // Members in another area than the leader catch up the way the leader went.
        var leader = _team[0];
        NoteLeaderZone(leader);
        RollDay();
        KeepSoloInstances();
        var behind = _team.Skip(1).Where(m => m.ZoneActor is null || !m.ZoneActor.Equals(leader.ZoneActor)).ToList();
        if (behind.Count > 0) {
            if (_apartSince == DateTime.MinValue) {
                _apartSince = DateTime.UtcNow;
            }

            foreach (var member in behind) {
                CatchUp(member);
            }

            // The leader waits for them, unless the area takes one at a time (they stay apart a long while). Each in its own
            // copy of the same area (a new wizard's Headmistress's house, a solo instance): they can't come to the leader, they
            // do the same there and follow, so the leader waits only a moment.
            var ownCopies = leader.Wizard?.ZoneIsInstance == true
                            && behind.All(m => OverlayQuestTracker.SameZone(m.Zone ?? "", leader.Zone ?? ""));
            if (DateTime.UtcNow - _apartSince < TimeSpan.FromSeconds(ownCopies ? 20 : 90)) {
                _doing = "waiting for the team to catch up";
                StopWalking(0);

                return;
            }
        }
        else {
            _apartSince = DateTime.MinValue;
        }

        // The ones in the leader's area follow in a line: Ice, Life, Death, Storm.
        var together = _team.Where(m => m.ZoneActor is not null && m.ZoneActor.Equals(leader.ZoneActor)).ToList();
        for (var i = 1; i < _team.Count; i++) {
            if (together.Contains(_team[i])) {
                Follow(i, together);
            }
        }

        // The leader waits while someone in its area has fallen behind, but not for ever: after LINE_WAIT it goes on and the
        // others follow it (its log, 2026-11-15: the whole team stood 13 minutes in The Commons while Death, sent to the
        // leader again and again, never closed the gap). A player would walk on and let the slow one catch up.
        if (together.Skip(1).Any(m => Far(m, _team[_team.IndexOf(m) - 1]) > FOLLOW_FAR)) {
            if (_lineWaitSince == DateTime.MinValue) {
                _lineWaitSince = DateTime.UtcNow;
            }

            if (DateTime.UtcNow - _lineWaitSince < LINE_WAIT) {
                _doing = "waiting for the line to close up";
                StopWalking(0);

                return;
            }

            if (!_lineWaitSaid) {
                _lineWaitSaid = true;
                Note(leader.Role, $"{leader.Name} waited {LINE_WAIT.TotalSeconds:0} seconds for the line to close up in {QuestTeamText.Zone(leader.Zone)}: goes on, the others follow.",
                    QuestTeamLink.ABNORMAL);
            }
        }
        else {
            _lineWaitSince = DateTime.MinValue;
            _lineWaitSaid = false;
        }

        Lead(together);
    }

    // ---------------------------------------------------------------------
    // The leader: what to do next
    // ---------------------------------------------------------------------

    // Waiting for the line to close up: since when, and whether "goes on" was said.
    private static readonly TimeSpan LINE_WAIT = TimeSpan.FromSeconds(90);
    private DateTime _lineWaitSince = DateTime.MinValue;
    private bool _lineWaitSaid;

    private DateTime _restingSince = DateTime.MaxValue;
    private DateTime _dialogSince = DateTime.MaxValue;
    private readonly Dictionary<ulong, DateTime> _stonesUsed = [];
    private readonly List<DateTime> _zoneChanges = [];

    // Never into a fight weak: before walking onto a creature, anyone low drinks a potion, and without one they rest a
    // while (up to a minute) as a player waits for health to come back.
    private ulong _standOnFoe;
    private DateTime _standOnFoeSince = DateTime.MaxValue;

    // On the creature and no battle after a while: a player walking into it starts one, so it can't be fought now (a
    // defeated one still shown where its battle was). Left alone for a while; the next look picks another
    // (BotShared.DudCreatures; QT log, 2026-11-15: Freya stood on the Skeletal Pirate of her 8:38 battle for two hours).
    private void NoBattleCheck(QuestTeamMember.Status leader, QuestTeamPlanner.Target target) {
        if (target.GlobalId == 0 || CombatDuelComponent.IsInBattle(leader.GlobalId) || QuestTeamPlanner.Far(leader.X, leader.Y, target.X, target.Y) > 60) {
            _standOnFoe = 0;
            return;
        }

        if (_standOnFoe != target.GlobalId) {
            _standOnFoe = target.GlobalId;
            _standOnFoeSince = DateTime.UtcNow;
            return;
        }

        if (DateTime.UtcNow - _standOnFoeSince < BotShared.DudCreatures.StandFor || BotShared.DudCreatures.IsDud(target.GlobalId)) {
            return;
        }

        BotShared.DudCreatures.Mark(target.GlobalId);
        _standOnFoe = 0;
        Note(leader.Role, $"{leader.Name} stood on {target.What} for {BotShared.DudCreatures.StandFor.TotalSeconds:0} seconds and no battle started; " +
                          $"leaves that creature alone for {BotShared.DudCreatures.LeaveFor.TotalMinutes:0} minutes and picks another.", QuestTeamLink.ABNORMAL);
    }

    private bool ReadyToFight(List<QuestTeamMember.Status> group) {
        var weak = group.Where(m => m.Wizard?.GameStats is { } stats
                                    && (stats.m_currentHitpoints < Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints) * 0.6
                                        || stats.m_currentMana < Math.Max(1, stats.m_baseMana + stats.m_bonusMana) * 0.15)).ToList();
        if (weak.Count == 0) {
            _restingSince = DateTime.MaxValue;

            return true;
        }

        foreach (var member in weak) {
            var i = _team.IndexOf(member);
            var key = "potion|" + i;
            if (member.Wizard.GameStats.m_potionCharge >= 1 && CanClick(key)) {
                Clicked(key);
                Note(member.Role, $"{member.Name} drinks a potion before the fight.");
                _actors[i].Tell(new QuestTeamMember.UsePotion());
            }
        }

        if (_restingSince == DateTime.MaxValue) {
            _restingSince = DateTime.UtcNow;
            Note("Team", $"rests before the fight ({string.Join(", ", weak.Select(m => m.Role))} low on health or mana).");
            Speak(_team.IndexOf(weak[0]), "wait", 0.5);
        }

        if (DateTime.UtcNow - _restingSince > TimeSpan.FromMinutes(1)) {
            return true;
        }

        _doing = "resting before the fight";
        _lastProgress = DateTime.UtcNow;
        // Never rest in the road among the creatures: off to a path away from them first.
        if (SafeSpot(group[0]) is { } safe) {
            WalkTo(0, safe);
        } else {
            StopWalking(0);
        }

        return false;
    }

    private const float SAFE_FROM_MOBS = 900f;

    /// <summary>
    /// Where the leader should stand while not fighting: null when it already stands on a path well away from the
    /// creatures; otherwise the closest walkable path point that is. A street with no walk grid gives null.
    /// </summary>
    private static QuestTeamPlanner.Target SafeSpot(QuestTeamMember.Status leader) {
        if (leader.ZoneActor is not { } zone || string.IsNullOrEmpty(leader.Zone)) {
            return null;
        }

        var mobs = MinimapIndex.In(zone).Where(m => m.Kind == MinimapIndex.MOB)
            .Select(m => (m.Object.m_location.X, m.Object.m_location.Y)).ToList();
        if (mobs.Count == 0) {
            return null;
        }

        float Nearest(float x, float y) => mobs.Min(m => QuestTeamPlanner.Far(x, y, m.X, m.Y));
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
            ? new QuestTeamPlanner.Target(QuestTeamPlanner.SPOT, spot.X, spot.Y, "a safe spot off the road, away from the creatures", Key: "safe")
            : null;
    }

    private void Lead(List<QuestTeamMember.Status> group) {
        var leader = group[0];
        var target = PickTarget(group);
        // A quest thing that did not work with its boss or creatures still standing: they are fought first (BotUseGuards).
        target = GuardFight(leader, target) ?? target;
        // Clearing the creatures round a spot where the team got stuck ten times (QuestTeamDirector.Approach.cs).
        target = ClearAroundFight(leader) ?? target;
        // In a dungeon: each floor's battle circle, fight, door spot and puzzle first, as Ultimus does (QuestTeamDirector.Rooms.cs).
        target = FloorDuty(leader, target) ?? target;
        if (target?.Kind == QuestTeamPlanner.FIGHT && !ReadyToFight(group)) {
            return;
        }

        if (target is null) {
            // Nothing to do this moment: off the road, not standing among the creatures.
            if (SafeSpot(leader) is { } safe) {
                WalkTo(0, safe);
            } else {
                StopWalking(0);
            }

            return;
        }

        if (!target.Same(_target)) {
            // A creature that walks about moves the target, but it is the same step: said once (it was said every second).
            var sameStep = _target is not null && _target.Kind == target.Kind && _target.Key == target.Key;
            _target = target;
            if (!sameStep) {
                _targetSince = DateTime.UtcNow;
                // Where they are and where it is, height and all.
                var targetZ = TargetZ(leader, target);
                var up = targetZ - leader.Z;
                Note("Team", $"next: {Describe(target)}. Where: {leader.Name} at ({leader.X:0}, {leader.Y:0}, {leader.Z:0}), step at ({target.X:0}, {target.Y:0}, " +
                             (float.IsNaN(targetZ) ? "height not known)" : $"{targetZ:0})") +
                             (float.IsNaN(up) || MathF.Abs(up) <= 150f ? "." : $": {MathF.Abs(up):0} {(up > 0 ? "above" : "below")}, the team takes the stairs or ramp {(up > 0 ? "up" : "down")}."));
                Speak(0, target.Kind == QuestTeamPlanner.FIGHT ? "fight" : "go", 0.3);
                // A fight is next: each deck made ready for it.
                if (target.Kind == QuestTeamPlanner.FIGHT) {
                    PrepareDecks(BotCards.SituationOf(target.Template));
                }
            }
        }

        if (target.Problem.Length > 0) {
            _doing = $"stuck: {target.What}: {target.Problem}";
            StopWalking(0);
            Issue("quest", target.Quest, $"{target.What}: {target.Problem}.", key: target.Key + "|problem");

            return;
        }

        _doing = Describe(target);
        var reach = target.Kind switch {
            QuestTeamPlanner.TALK or QuestTeamPlanner.OFFER or QuestTeamPlanner.TRAIN or QuestTeamPlanner.SHOP => 160f,
            QuestTeamPlanner.DOOR or QuestTeamPlanner.SPIRAL or QuestTeamPlanner.STONE => 140f,
            QuestTeamPlanner.FIGHT => 40f,
            // A thing to use: within 300 the step itself decides (it clicks what the game offers from there, walks closer
            // when nothing is offered, and fights what guards it). At 25 he never got there: the Frozen Forge stands in its
            // wall and he stopped 135 from its middle for hours.
            QuestTeamPlanner.USE => 300f,
            _ => 25f,
        };

        var distance = QuestTeamPlanner.Far(leader.X, leader.Y, target.X, target.Y);
        // The game already offers it (he is in its range): he is there, wherever its middle is. An NPC behind a counter, a
        // door or a thing set into a wall can't be walked onto (the Frozen Forge).
        if (distance > reach && distance <= 300 && target.GlobalId != 0 && leader.Options.ContainsKey(target.GlobalId)) {
            reach = distance;
        }

        // A thing to click with creatures walking about by it: the team waits out of reach for an opening (QuestTeamDirector.Grab.cs).
        if (distance > reach && WaitForOpening(leader, target, distance)) {
            return;
        }

        if (distance > reach) {
            WalkTo(0, target);

            return;
        }

        // There: the walk that got it here is written down as a proven way (RouteMemory).
        RouteMemory.Arrived(leader.CharId, leader.Zone, leader.X, leader.Y);

        // There: what is done here, one wizard at a time in the team's order.
        switch (target.Kind) {
            case QuestTeamPlanner.TALK:
                ClickEach(group, target, ["QuestPersonaGoalService", "QuestOfferService", "QuestUnderwayService"],
                    m => HoldsGoal(m, target.Quest, target.Goal));
                break;
            case QuestTeamPlanner.OFFER:
                ClickEach(group, target, ["QuestOfferService"], m => m.Wizard?.HasQuest(target.Quest) == false
                                                                     && m.Wizard?.HasCompletedQuest(target.Quest) == false);
                break;
            case QuestTeamPlanner.USE:
                UseHere(group, target);
                break;
            case QuestTeamPlanner.SPOT:
                // Each of them steps on the spot (an area a quest asks to walk into counts for whoever walks in).
                for (var i = 1; i < group.Count; i++) {
                    if (HoldsGoal(group[i], target.Quest, target.Goal) && QuestTeamPlanner.Far(group[i].X, group[i].Y, target.X, target.Y) > 25) {
                        WalkTo(_team.IndexOf(group[i]), target);
                    }
                }

                break;
            case QuestTeamPlanner.FIGHT:
                // Walking onto the creature starts the battle; nothing to click.
                WalkTo(0, target with { X = target.X + 1 });
                NoBattleCheck(leader, target);
                break;
            case QuestTeamPlanner.EXIT:
                IntoExit(leader, target);
                break;
            case QuestTeamPlanner.DOOR:
                ClickOnce(0, target, ["Interact"], "opens the door " + target.What);
                break;
            case QuestTeamPlanner.SPIRAL:
                if (CanClick(target.Key + "|0")) {
                    Clicked(target.Key + "|0");
                    Note(leader.Role, $"{leader.Name} uses the Spiral Door to {QuestTeamText.Zone(target.To)}.");
                    _actors[0].Tell(new QuestTeamMember.WorldTeleport(target.GlobalId, target.To));
                    _leaderLastTarget = target;
                }

                break;
            case QuestTeamPlanner.TRAIN:
                TrainHere(group, target);
                break;
            case QuestTeamPlanner.STONE:
                // All four at the stone, then each presses it, so they arrive together.
                if (group.Count < _team.Count || group.Any(m => QuestTeamPlanner.Far(m.X, m.Y, target.X, target.Y) > 260)) {
                    // The ones in the line walk up to the stone; behind the one ahead, the last stood too far and the
                    // team waited for ever by the Teleporter Hub sign.
                    _doing = "waiting at the street teleporter for the team";
                    _gather = target;
                    _gatherUntil = DateTime.UtcNow.AddSeconds(3);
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

                Note("Team", $"uses {target.What}: it brings them closer to the story quest.");
                for (var i = 0; i < _team.Count; i++) {
                    var option = _team[i].Options[target.GlobalId].FirstOrDefault(o => o.Service == "Interact");
                    Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromMilliseconds(300 + (i * 700)), _actors[i],
                        new QuestTeamMember.Interact(target.GlobalId, option.Service ?? "Interact", option.Index, target.What), Self);
                }

                _stonesUsed[target.GlobalId] = DateTime.UtcNow;
                if (target.Key.Contains("|obelisk|", StringComparison.Ordinal)) {
                    BotShared.BotObelisks.Pressed(target.GlobalId);
                }

                _nextClick = DateTime.UtcNow.AddSeconds(4);
                break;
            case QuestTeamPlanner.SHOP:
                ShopHere(group, target);
                break;
        }
    }

    private QuestTeamPlanner.Target PickTarget(List<QuestTeamMember.Status> group) {
        var leader = group[0];

        // Training: when someone has spells waiting and the team is in Wizard City (or two spells wait), a trip to Ravenwood.
        if (TrainingTarget(group) is { } training) {
            return training;
        }

        // Shopping: better gear one of them can pay for, at a shop in this world.
        if (ShoppingTarget(group) is { } shopping) {
            return shopping;
        }

        _currentQuest = QuestTeamPlanner.PickQuest(_team);
        CheckInStep(_currentQuest);
        NoteWorld(_currentQuest);
        if (_currentQuest is not null) {
            var target = QuestTeamPlanner.ForQuest(group, _currentQuest);
            if (target is not null) {
                foreach (var old in _stonesUsed.Where(s => DateTime.UtcNow - s.Value > TimeSpan.FromSeconds(90)).Select(s => s.Key).ToList()) {
                    _stonesUsed.Remove(old);
                }

                // In a dungeon, the dungeon's own quest first: it opens the dungeon's doors and teleporters on the way to the
                // story's step.
                if (DungeonQuestFirst(group, target) is { } dungeonStep) {
                    return dungeonStep;
                }

                // Anywhere: a way that opens with a quest the team holds, that quest first (BotGates, as Ultimus).
                if (GateQuestFirst(group, target) is { } gateStep) {
                    return gateStep;
                }

                return QuestTeamPlanner.Shortcut(leader, target, _stonesUsed.Keys) ?? target;
            }
        }

        // Nobody here has a story quest: the next one, from whoever gives it.
        if (QuestTeamPlanner.NextQuest(leader.Wizard) is var (quest, giver)) {
            return QuestTeamPlanner.ForGiver(leader, quest, giver);
        }

        // Under-leveled for the next story quest: XP up to the level it needs, logged (no farming).
        if (_currentQuest is null && QuestTeamPlanner.LevelBlocked(leader.Wizard) is var (blocked, level)) {
            CatchUpXp(blocked, level);

            return null;
        }

        // The whole story played, to the last world the data has: they stop (paused, so Ahziael's Resume or Restart decides).
        if (_currentQuest is null && QuestTeamPlanner.FinishedLastWorld(leader.Wizard, out var lastWorld)) {
            Note("Team", $"MAIN STORY COMPLETE: the last world, {lastWorld}, is done ({DateTime.Now.ToString("dddd d MMMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture)}). " +
                         "The team stops here.", QuestTeamLink.COMMAND);
            QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "story done", Quest = "", Title = "Main Story", Text = $"finished with {lastWorld}; the team stopped" });
            try {
                File.WriteAllText(Path.Combine(QuestTeamWire.Folder, QuestTeamWire.PAUSE_FILE), "Main Story complete");
            }
            catch (IOException) {
                // Paused next look anyway: the note says it.
            }

            _paused = true;
            _doing = "finished the Main Story; stopped";

            return null;
        }

        // No quest offered at all: a dungeon the story needs that was left undone ("It's Alive!" before "Fetch Bones!").
        if (_currentQuest is null && BotShared.BotStory.SkippedDungeon(leader.Wizard) is var (dungeon, missed)
            && QuestTeamPlanner.Travel(leader, dungeon, $"back into {World.ZoneNames.Shown(dungeon)} for \"{QuestGuide.QuestTitle(missed)}\", which the story needs and I skipped", "skipped-dungeon") is { } trip) {
            return trip;
        }

        if (_currentQuest is null) {
            _doing = "no World or Story quest is left to get";
            Issue("team", null, "There is no World or Story quest left for the team to get. If they have not reached the last world, " +
                                "the next quest's giver or its requirements are the problem.", key: "nothing-left|" + leader.Zone);
        }

        return null;
    }

    // Every member below the goal gets just the XP to reach it.
    private void CatchUpXp(Imcodec.ObjectProperty.TypeCache.QuestTemplate quest, int level) {
        var need = Imlight.CoreLib.Shared.Character.MagicLevelsConfig.GetExperiencePointsAtLevel(level);
        var title = QuestTeamText.Title((string) quest.m_questName);
        for (var i = 0; i < _team.Count && i < _actors.Count; i++) {
            var wizard = _team[i].Wizard;
            if (wizard?.MagicSchoolBehavior is not { } school || school.Level >= level) {
                continue;
            }

            var xp = Math.Max(1, need - school.ExperiencePoints);
            _actors[i].Tell(new QuestTeamMember.GainXp(xp));
            Count("XP given to catch up", xp);
            Note(_team[i].Role, $"is level {school.Level}, under the level {level} that '{title}' needs: gains {xp:N0} XP to reach level {level}.", QuestTeamLink.COMMAND);
            QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "xp", Quest = quest.m_questName, Title = title,
                Text = $"{_team[i].Role} was level {school.Level}; given {xp:N0} XP to reach level {level} for this quest" });
        }

        _doing = $"catching up to level {level} for '{title}'";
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
            Note("Team", $"WORLD COMPLETE: {_storyWorld} on {at}; on to {world}.");
            Count("worlds completed");
            QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "world done", Quest = _storyWorld, Title = $"World {_storyWorld}",
                Text = $"story finished on {at}; the team goes on to {world} (levels {string.Join(", ", _team.Select(m => $"{m.Role} {m.Wizard?.MagicSchoolBehavior?.Level ?? 0}"))})" });
        }

        Snapshot(world);
        _storyWorld = world;
        // Read ahead in the new world (QuestTeamDirector.ReadAhead.cs).
        ReadAhead(world);
    }

    private List<string> _usernames = [];

    // A copy of the team's accounts and wizards before each new world, saved as Account Transfer files in the Quest
    // Team folder's Snapshots, so a broken world can be undone by loading one in Ahziael's Account Transfer tab.
    private void Snapshot(string world) {
        var names = _usernames.ToList();
        var folder = Path.Combine(QuestTeamWire.Folder, "Snapshots");
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm", System.Globalization.CultureInfo.InvariantCulture);
        _ = System.Threading.Tasks.Task.Run(async () => {
            try {
                Directory.CreateDirectory(folder);
                foreach (var username in names) {
                    var file = await global::Imlight.RemoteAdmin.AccountTransfer.ExportAsync(Tools.RemoteAdmin.RemoteAdminServer.PlayerDatabaseHttp(), username, "Quest Team", null);
                    var path = Path.Combine(folder, $"{stamp} before {world} - {username}{(global::Imlight.RemoteAdmin.AccountTransfer.EXTENSION)}");
                    await File.WriteAllBytesAsync(path, global::Imlight.RemoteAdmin.AccountTransfer.ToBytes(file));
                    Note("Team", $"SNAPSHOT before {world}: saved {Path.GetFileName(path)}.", QuestTeamLink.COMMAND);
                }
            }
            catch (Exception ex) {
                Note("Team", $"could not save the snapshot before {world}: {ex.Message}", QuestTeamLink.NOTABLE);
            }
        });
    }

    private string _apartQuestKey = "";
    private DateTime _apartQuestSince = DateTime.MaxValue;

    // All four are on the same quest and the same step at all times. A short gap is normal (one talks before the next); a
    // long one is an issue naming the wizard that is off.
    private void CheckInStep(string quest) {
        if (string.IsNullOrEmpty(quest)) {
            _apartQuestKey = "";
            _apartQuestSince = DateTime.MaxValue;

            return;
        }

        var where = _team.Select(m => {
            var held = m.Wizard?.QuestBehavior?.CurrentQuestInstances?.FirstOrDefault(q => q is not null
                && string.Equals(q.QuestName, quest, StringComparison.OrdinalIgnoreCase));
            if (held is null) {
                return (Member: m, Step: m.Wizard?.HasCompletedQuest(quest) == true ? "finished it (ahead)" : "does not have it");
            }

            // The step in plain words ("Talk to Lady Oriel"), not the game's goal code.
            var template = QuestTemplateCollection.GetQuestByName(quest);
            var goals = held.GoalProgress?.Where(g => g is not null && held.IsGoalActive(g.GoalName)).Select(g => (string) g.GoalName).OrderBy(g => g)
                .Select(g => template?.m_goals?.FirstOrDefault(t => t is not null && (string) t.m_goalName == g) is { } gt
                    ? $"\"{OverlayQuestTracker.StepTitle(gt)}\"" : g).ToList() ?? [];

            return (Member: m, Step: goals.Count == 0 ? "no step open" : string.Join(", ", goals));
        }).ToList();
        // The leader's step is the one the others are brought level with, when it holds the quest: three left behind in their
        // own copies are the ones off, not the leader who went on.
        var leaderStep = where.FirstOrDefault(w => w.Member == _team[0]).Step;
        var common = leaderStep is not null && leaderStep != "does not have it" && leaderStep != "finished it (ahead)"
            ? leaderStep
            : where.GroupBy(w => w.Step).OrderByDescending(g => g.Count()).First().Key;
        var off = where.Where(w => w.Step != common).ToList();
        var key = quest + "|" + string.Join(";", off.Select(o => o.Member.Role + "=" + o.Step));
        if (off.Count == 0) {
            _apartQuestKey = "";
            _apartQuestSince = DateTime.MaxValue;

            return;
        }

        if (key != _apartQuestKey) {
            _apartQuestKey = key;
            _apartQuestSince = DateTime.UtcNow;

            return;
        }

        if (DateTime.UtcNow - _apartQuestSince < TimeSpan.FromMinutes(2)) {
            return;
        }

        foreach (var (member, step) in off) {
            Issue("quest", quest, $"{member.Name} ({member.Role}) is not on the same step of {QuestTeamText.Title(quest)} as the others: " +
                                  $"it {Said(step)}, while {(common == leaderStep ? _team[0].Name : "the others")} {Said(common)}. " +
                                  "The step that would bring it level did not work for it.",
                key: $"apart|{quest}|{member.Role}|{step}", skipStep: false);
        }
    }

    // "does not have it", "finished it (ahead)" and "no step open" read as they are; a step reads "is on ...".
    private static string Said(string step) => step is "does not have it" or "finished it (ahead)" ? step
        : step == "no step open" ? "has no step open" : "is on " + step;

    private QuestTeamPlanner.Target TrainingTarget(List<QuestTeamMember.Status> group) {
        if (DateTime.UtcNow < _nextTraining) {
            return _target?.Kind == QuestTeamPlanner.TRAIN ? _target : null;
        }

        QuestTeamTraining.Team(group);
        SayTrainingPlans(group);
        var lessons = group.Select(m => (Member: m, Lessons: QuestTeamTraining.Learnable(m))).Where(x => x.Lessons.Count > 0).ToList();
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
        // A spell of someone's training plan (what their own fights showed they need) is worth the trip on its own.
        var planned = lessons.Any(l => l.Lessons.Any(x => x.SpellId == QuestTeamTraining.PlannedId(l.Member)));
        if (here.Lesson is null && !inWizardCity && !planned && lessons.Sum(l => l.Lessons.Count) < 3) {
            _nextTraining = DateTime.UtcNow.AddSeconds(30);

            return null;
        }

        // No trainer here: to the area of the lessons waiting (a school house), not always Ravenwood's square.
        if (here.Lesson is null) {
            var tripZone = Ultimus.UltimusTraining.TripZone(lessons.SelectMany(l => l.Lessons).Select(x => x.Zone), leader.Zone);
            if (!OverlayQuestTracker.SameZone(tripZone, leader.Zone)) {
                return QuestTeamPlanner.Travel(leader, tripZone, "training");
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

        return new QuestTeamPlanner.Target(QuestTeamPlanner.TRAIN, x, y, $"{member.Name} trains {lesson.Spell}", Template: lesson.TrainerTemplate,
            GlobalId: trainer?.Object.m_globalID.Full ?? 0, Key: $"train|{member.Role}|{lesson.SpellId}");
    }

    // ---------------------------------------------------------------------
    // Clicking things
    // ---------------------------------------------------------------------

    private bool CanClick(string key) {
        if (DateTime.UtcNow < _nextClick) {
            return false;
        }

        return !_clicks.TryGetValue(key, out var done) || DateTime.UtcNow - done.Last > TimeSpan.FromSeconds(20);
    }

    private void Clicked(string key) {
        _nextClick = DateTime.UtcNow.AddSeconds(2);
        _clicks[key] = (_clicks.TryGetValue(key, out var done) ? done.Times + 1 : 1, DateTime.UtcNow);
    }

    private int TimesClicked(string key) => _clicks.TryGetValue(key, out var done) ? done.Times : 0;

    // Where a teammate stood when the NPC offered it something (per step), and how many ways in each wizard has tried.
    private readonly Dictionary<string, (float X, float Y)> _optionsSpot = [];
    private readonly Dictionary<string, int> _approachTries = [];
    private static readonly (float X, float Y)[] s_approachSides = [(0, -40), (40, 0), (0, 40), (0, 0)];

    /// <summary>
    /// Where a wizard walks to be offered the NPC's options: first the usual spot beside it; when its walk ended there and
    /// the NPC still offered nothing (its way in stops short: a player's report, 2026-11-19, Chaac never got close enough to
    /// Private Connelly while the other three did), the spot a teammate stood on when it was offered them, then each other
    /// side of the NPC in turn, then the NPC's own spot.
    /// </summary>
    private QuestTeamPlanner.Target Approach(QuestTeamMember.Status member, int index, QuestTeamPlanner.Target t, float offset) {
        var key = $"{t.Key}|{index}";
        if (!member.Walking && _sent.TryGetValue(index, out var last) && last.Target?.Key == t.Key && DateTime.UtcNow - last.At > TimeSpan.FromSeconds(4)) {
            _approachTries[key] = _approachTries.GetValueOrDefault(key) + 1;
            if (_approachTries[key] is 1 or 3 or 5) {
                Note(member.Role, $"{member.Name}'s walk to {t.What} ends short of being offered anything: tries another way in.");
            }
        }

        var tries = _approachTries.GetValueOrDefault(key);
        if (tries == 0) {
            return t with { X = t.X - offset };
        }

        if (tries == 1 && _optionsSpot.TryGetValue(t.Key, out var spot)) {
            return t with { X = spot.X, Y = spot.Y };
        }

        var (dx, dy) = s_approachSides[(tries - 1) % s_approachSides.Length];
        return t with { X = t.X + dx, Y = t.Y + dy };
    }

    // Each wizard who needs to, in the team's order, clicks the NPC's option once it is in range of it.
    private void ClickEach(List<QuestTeamMember.Status> group, QuestTeamPlanner.Target target, string[] services,
                           Func<QuestTeamMember.Status, bool> needs) {
        foreach (var member in group) {
            // Its own copy of the area (an instance): the same NPC there, with its own id (InOwnCopy).
            var t = InOwnCopy(member, target);
            if (member.Options.ContainsKey(t.GlobalId)) {
                _optionsSpot[t.Key] = (member.X, member.Y);
            }

            if (!needs(member)) {
                continue;
            }

            var index = _team.IndexOf(member);
            var key = $"{t.Key}|{index}";
            if (QuestTeamPlanner.Far(member.X, member.Y, t.X, t.Y) > 200 && !member.Options.ContainsKey(t.GlobalId)) {
                WalkTo(index, Approach(member, index, t, 40));

                return;
            }

            if (!member.Options.TryGetValue(t.GlobalId, out var options)) {
                // Not sent its options yet: a step closer.
                if (QuestTeamPlanner.Far(member.X, member.Y, t.X, t.Y) > 80) {
                    WalkTo(index, Approach(member, index, t, 30));
                }
                else if (t.Kind == QuestTeamPlanner.TALK && BotShared.BotPeople.OfferedNothing(member.ZoneActor, t.Key, t.Template, t.GlobalId, index)) {
                    Note(member.Role, $"{t.What}: the person here has the same name but offers nothing for this step: looks for the right one.");
                    return;
                }
                else if (TimesClicked(key) == 0 && DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(30)) {
                    Issue("quest", t.Quest, $"{t.What}: {member.Name} stands next to the NPC, but it offers nothing to click.",
                        key: key + "|nooptions", about: member);
                }

                return;
            }

            // A same-name copy offering only its own quest chat, never the step's talk, is someone else of that name (as Ultimus).
            if (t.Kind == QuestTeamPlanner.TALK && !options.Any(o => string.Equals(o.Service, "QuestPersonaGoalService", StringComparison.OrdinalIgnoreCase))
                && BotShared.BotPeople.OfferedNothing(member.ZoneActor, t.Key, t.Template, t.GlobalId, index)) {
                Note(member.Role, $"{t.What}: the person here has the same name but has nothing for this step: looks for the right one.");
                return;
            }

            var option = BotOptions.Pick([.. services.SelectMany(s => options.Where(o => string.Equals(o.Service, s, StringComparison.OrdinalIgnoreCase)))],
                t.Quest, TimesClicked(key), t.Goal, member.CharId);
            if (option.Service is null) {
                if (t.Kind == QuestTeamPlanner.TALK && BotShared.BotPeople.OfferedNothing(member.ZoneActor, t.Key, t.Template, t.GlobalId, index)) {
                    Note(member.Role, $"{t.What}: the person here has the same name but offers nothing for this step: looks for the right one.");
                    return;
                }

                if (DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(40)) {
                    Issue("quest", t.Quest, $"{t.What}: the NPC only offers {string.Join(", ", options.Select(o => o.Service))} to {member.Name}, " +
                                                 "not the quest.", key: key + "|wrongoptions", about: member);
                }

                continue;
            }

            if (!CanClick(key)) {
                if (TimesClicked(key) >= 3) {
                    Issue("quest", t.Quest, $"{t.What}: {member.Name} talked to the NPC {TimesClicked(key)} times and the step did not finish.",
                        key: key + "|nofinish", about: member);
                }

                return;
            }

            Clicked(key);
            Note(member.Role, $"{member.Name} talks to them ({option.Service}).");
            _actors[index].Tell(new QuestTeamMember.Interact(t.GlobalId, option.Service, option.Index, t.What));
            // Talking can take the leader somewhere (Merle Ambrose sends a new wizard on to Unicorn Way): the others, left
            // behind, then talk to the same NPC to follow.
            if (index == 0) {
                _leaderLastTarget = target;
            }

            return;
        }
    }

    private void ClickOnce(int index, QuestTeamPlanner.Target target, string[] services, string what) {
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
        _actors[index].Tell(new QuestTeamMember.Interact(target.GlobalId, option.Service ?? "Interact", option.Index, what));
        if (index == 0) {
            _leaderLastTarget = target;
        }
    }

    // A thing to use where the quest arrow points: each wizard who needs it clicks what offers "Interact" near the spot.
    private void UseHere(List<QuestTeamMember.Status> group, QuestTeamPlanner.Target target) {
        foreach (var member in group.Where(m => HoldsGoal(m, target.Quest, target.Goal))) {
            var index = _team.IndexOf(member);
            // Only what this wizard hasn't used for the step yet; a spot with nothing left is done for it, and the team
            // goes on to the next.
            var everything = member.Options.Where(o => o.Value.Any(s => s.Service == "Interact")).Select(o => o.Key).ToList();
            var usable = everything.Where(id => !BotCollect.HasUsed(member.CharId, target.Quest, target.Goal, id)).ToList();
            var far = QuestTeamPlanner.Far(member.X, member.Y, target.X, target.Y);
            if (index == 0 && far <= 300 && _useNear.Key != target.Key) {
                _useNear = (target.Key, DateTime.UtcNow);
            }

            // By it for 10 seconds and the game offers nothing to click: with creatures by it, they are fought first and it is
            // tried again.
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

            if (far > 120 && (usable.Count == 0 || far > 300)) {
                WalkTo(index, target);

                return;
            }

            if (usable.Count == 0 && everything.Count > 0) {
                // Clicked and nothing happened: a few seconds for the step to finish, then the creatures by it first.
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
                if (DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(45)) {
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
                _actors[index].Tell(new QuestTeamMember.Interact(id, option.Service, option.Index, target.What));

                return;
            }

            if (DateTime.UtcNow - _targetSince > TimeSpan.FromSeconds(90)) {
                Issue("quest", target.Quest, $"{target.What}: {member.Name} used what is there and the step did not finish.", key: target.Key + "|usednothing");
            }

            return;
        }
    }

    private void TrainHere(List<QuestTeamMember.Status> group, QuestTeamPlanner.Target target) {
        var parts = target.Key.Split('|');
        var member = _team.FirstOrDefault(m => m.Role == parts[1]);
        if (member is null || !uint.TryParse(parts[2], out var spellId)) {
            return;
        }

        var index = _team.IndexOf(member);
        if (QuestTeamPlanner.Far(member.X, member.Y, target.X, target.Y) > 200 && !member.Options.ContainsKey(target.GlobalId)) {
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

        var spot = QuestTeamTraining.IndexAt(member, target.GlobalId, spellId);
        if (spot < 0) {
            Note(member.Role, $"{member.Name} can't find {QuestTeamText.SpellName(spellId)} in this trainer's list.");
            _nextTraining = DateTime.UtcNow.AddMinutes(10);

            return;
        }

        Clicked(key);
        if (member.Options.TryGetValue(target.GlobalId, out var options) && options.FirstOrDefault(o => o.Service == "WizTrainingService") is { Service: not null } open) {
            _actors[index].Tell(new QuestTeamMember.Interact(target.GlobalId, open.Service, open.Index, "training"));
        }

        Note(member.Role, $"{member.Name} trains {QuestTeamText.SpellName(spellId)}.");
        Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(1.5), _actors[index],
            new QuestTeamMember.Train(target.GlobalId, spot, QuestTeamText.SpellName(spellId)), Self);
        _nextTraining = DateTime.UtcNow.AddSeconds(3);
    }

    private static bool HoldsGoal(QuestTeamMember.Status member, string questName, string goalName) {
        var held = member.Wizard?.QuestBehavior?.CurrentQuestInstances?.FirstOrDefault(q => q is not null
            && string.Equals(q.QuestName, questName, StringComparison.OrdinalIgnoreCase));

        return held is not null && (string.IsNullOrEmpty(goalName) || held.IsGoalActive(goalName));
    }

    // ---------------------------------------------------------------------
    // Walking in a line
    // ---------------------------------------------------------------------

    private void WalkTo(int index, QuestTeamPlanner.Target target) {
        if (Unsticking(index)) {
            return;
        }

        var member = _team[index];
        // By a door or street teleporter stone of the legal way: pressed, as a player presses X.
        if (target.Kind is not (QuestTeamPlanner.DOOR or QuestTeamPlanner.STONE or QuestTeamPlanner.SPIRAL)
            && Ultimus.UltimusPads.PressHere(member.Zone, member.X, member.Y, target.X, target.Y) is { } press
            && member.Options.ContainsKey(press.Click)) {
            ClickOnce(index, new QuestTeamPlanner.Target(QuestTeamPlanner.STONE, press.X, press.Y, press.Name, GlobalId: press.Click, Key: "pad|" + press.Click),
                ["Interact"], $"presses {press.Name}, the teleporter toward \"{target.What}\"");

            return;
        }

        if (_sent.TryGetValue(index, out var last) && last.Target is not null && last.Target.Same(target) && member.Walking
            && DateTime.UtcNow - last.At < TimeSpan.FromSeconds(15)) {
            return;
        }

        // Collecting quest objects: round the creatures, not into a battle. And round every street creature area the step
        // does not need, walked or not right now (MobSpawnAreas).
        var avoid = RouteMobs.Avoid(member.ZoneActor, target.X, target.Y, target.Template == 0 ? null : [target.Template],
            target.Kind == QuestTeamPlanner.USE ? Creatures(member) : null);
        // On the way to an exit, round the area's other walk-in exits (never into the wrong one by mistake).
        if (!string.IsNullOrEmpty(target.To)) {
            avoid = RouteMobs.OtherExits(member.ZoneActor, member.Zone, target.To, member.X, member.Y, target.X, target.Y, avoid);
        }

        // The legal way: a step cut off by walls, water or a ledge is reached through the area's teleporter. From the floor they
        // stand on to the step's own floor, by the stairs or ramps between.
        var points = OverlayQuestPath.WalkLegal(member.CharId, member.Zone, member.X, member.Y, target.X, target.Y, avoid, member.Z, TargetZ(member, target));
        _sent[index] = (target, DateTime.UtcNow, member.X, member.Y);
        _actors[index].Tell(new QuestTeamMember.WalkTo(points, target.What));
        if (index == 0) {
            _leaderLastTarget = target;
        }
    }

    // The creatures out on this wizard's street (not the ones already in a battle).
    private static List<(float X, float Y)> Creatures(QuestTeamMember.Status member)
        => MinimapIndex.In(member.ZoneActor).Where(m => m.Kind is MinimapIndex.MOB or MinimapIndex.BOSS && !CombatDuelComponent.IsInBattle(m.Object.m_globalID.Full))
            .Select(m => (m.Object.m_location.X, m.Object.m_location.Y)).ToList();

    private void StopWalking(int index) {
        if (_team[index].Walking && !Unsticking(index)) {
            _actors[index].Tell(new QuestTeamMember.StopWalking());
            _sent.Remove(index);
        }
    }

    // Each follows the one before it, a short gap behind.
    private void Follow(int index, List<QuestTeamMember.Status> together) {
        if (Unsticking(index)) {
            return;
        }

        var member = _team[index];

        // Gathering at a street teleporter: each walks up to it, not just behind the one ahead.
        if (_gather is not null && DateTime.UtcNow < _gatherUntil) {
            if (QuestTeamPlanner.Far(member.X, member.Y, _gather.X, _gather.Y) > 200) {
                WalkTo(index, _gather with { X = _gather.X - (30 * index) });
            }
            else {
                StopWalking(index);
            }

            return;
        }

        var ahead = _team[index - 1];
        if (!together.Contains(ahead)) {
            ahead = together[0];
        }

        var gap = Far(member, ahead);
        if (gap < FOLLOW_GAP * 1.6f) {
            if (gap < FOLLOW_GAP * 0.8f) {
                StopWalking(index);
            }

            return;
        }

        // A point behind the one ahead, on the line between them.
        var (dx, dy) = (member.X - ahead.X, member.Y - ahead.Y);
        var (x, y) = (ahead.X + (dx / gap * FOLLOW_GAP), ahead.Y + (dy / gap * FOLLOW_GAP));
        var follow = new QuestTeamPlanner.Target("follow", x, y, $"follows {ahead.Name}", Key: "follow");
        if (_sent.TryGetValue(index, out var last) && member.Walking && QuestTeamPlanner.Far(last.Target.X, last.Target.Y, x, y) < 80
            && DateTime.UtcNow - last.At < TimeSpan.FromSeconds(6)) {
            return;
        }

        var points = OverlayQuestPath.Walk(member.CharId, member.Zone, member.X, member.Y, x, y, body: true);
        _sent[index] = (follow, DateTime.UtcNow, member.X, member.Y);
        _actors[index].Tell(new QuestTeamMember.WalkTo(points, follow.What));
    }

    // A walk-through exit only takes a wizard who walks in from outside it. Standing inside one (landed there, or a wide one
    // like Entrance Hall's to the Grand Arena, which reaches 382 from its middle), the leader walks out past its edge on
    // floor it can stand on and back in, from another side each time, as Ultimus does.
    private string _exitKey = "";
    private DateTime _exitSince = DateTime.MinValue;
    private int _exitTries;
    private DateTime _exitFirst = DateTime.MinValue;
    private readonly List<string> _exitStood = [];

    // The same file as Ultimus's (exit-tries.txt, in the Quest Team's folder): the newest round first, the last 40 kept.
    private void WriteExitTries(QuestTeamMember.Status leader, QuestTeamPlanner.Target target, float reach) {
        try {
            var round = new List<string> {
                $"{DateTime.Now:yyyy-MM-dd HH:mm} {QuestTeamText.Zone(leader.Zone)} exit {target.What} at ({target.X:0}, {target.Y:0}), reach {reach:0}, " +
                $"to {target.To}: {_exitStood.Count} tries in {(DateTime.UtcNow - _exitFirst).TotalSeconds:0} s, never taken on",
            };
            round.AddRange(_exitStood.Select(l => "  " + l));
            round.Add("");
            var path = Path.Combine(QuestTeamWire.Folder, "exit-tries.txt");
            var old = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
            var rounds = 0;
            var keep = old.TakeWhile(l => !(l.Length > 0 && !l.StartsWith(' ') && ++rounds > 39)).ToList();
            File.WriteAllLines(path, [.. round, .. keep]);
            Note(leader.Role, $"{leader.Name} walked through the exit {target.What} {_exitStood.Count} times and it never took them on: " +
                              "each try is written in exit-tries.txt.");
        }
        catch (Exception e) {
            Logger.Debug("Quest Team: could not write exit-tries.txt: {0}", Logger.Args(e.Message));
        }

        _exitStood.Clear();
    }

    // The height of the step: its own (an exit, a door), else the thing standing there (an NPC, an object, a creature),
    // else the floor under the spot nearest their own height; NaN when not known.
    private static float TargetZ(QuestTeamMember.Status member, QuestTeamPlanner.Target target) {
        if (!float.IsNaN(target.Z)) {
            return target.Z;
        }

        try {
            if (target.GlobalId != 0 && MinimapIndex.In(member.ZoneActor).FirstOrDefault(m => m.Object.m_globalID.Full == target.GlobalId) is { } mark) {
                return mark.Object.m_location.Z;
            }

            if (target.Kind == QuestTeamPlanner.EXIT && OverlayQuestRoute.ExitZ(member.Zone, target.X, target.Y) is var exitZ && !float.IsNaN(exitZ)) {
                return exitZ;
            }
        }
        catch (Exception) {
            // The floor under the spot below.
        }

        return OverlayQuestPath.FloorAt(member.Zone, target.X, target.Y, member.Z);
    }

    // The parts of an exit walked in through, try by try (the same sweep as Ultimus's).
    private static readonly (float Out, float Angle)[] s_exitSweep = [
        (0, 0), (60, 0), (60, 180), (60, 90), (60, 270), (120, 45), (120, 225), (120, 135), (120, 315), (200, 0), (200, 180),
        (200, 90), (200, 270),
    ];

    // When the leader last came into an area: an exit round begun before it is over (the same exit again is a new round).
    private DateTime _zoneArrivedAt = DateTime.MinValue;

    private void IntoExit(QuestTeamMember.Status leader, QuestTeamPlanner.Target target) {
        if (_exitKey != target.Key || _exitFirst < _zoneArrivedAt) {
            (_exitKey, _exitSince, _exitTries) = (target.Key, DateTime.UtcNow, 0);
            _exitStood.Clear();
            _exitFirst = DateTime.UtcNow;
        }

        var reach = OverlayQuestRoute.ExitReach(leader.Zone, target.X, target.Y);
        var near = QuestTeamPlanner.Far(leader.X, leader.Y, target.X, target.Y);
        // Not there yet, or there only a moment: on into the exit, a step past its middle. Right over or under it on
        // another floor is not there.
        var exitZ = TargetZ(leader, target);
        if (MathF.Abs(exitZ - leader.Z) > 150f) {
            WalkTo(0, target with { X = target.X + 5, Y = target.Y + 5, Z = exitZ });

            return;
        }

        if (near > Math.Max(260f, reach) || DateTime.UtcNow - _exitSince < TimeSpan.FromSeconds(_exitTries == 0 ? 6 : 12)) {
            if (_exitTries == 0) {
                WalkTo(0, target with { X = target.X + 5, Y = target.Y + 5 });
            }

            return;
        }

        // A whole round (8 tries) and the exit never took them: each try written down for fixing the exit, then round again.
        if (_exitTries >= 8) {
            WriteExitTries(leader, target, reach);
            _exitTries = 0;
            _exitFirst = DateTime.UtcNow;
        }

        _exitSince = DateTime.UtcNow;
        _exitTries++;
        var turn = (_exitTries * 1.7f) + (Random.Shared.NextSingle() * 0.4f);
        var back = Math.Max(300f, reach + 150f);
        var outside = (X: target.X + (MathF.Cos(turn) * back), Y: target.Y + (MathF.Sin(turn) * back));
        for (var side = 1; side < 8 && !(OverlayQuestPath.OnFloor(leader.Zone, outside.X, outside.Y) && OverlayQuestPath.FloorNear(leader.Zone, outside.X, outside.Y, exitZ)); side++) {
            var other = turn + (side * MathF.PI / 4f);
            outside = (target.X + (MathF.Cos(other) * back), target.Y + (MathF.Sin(other) * back));
        }

        var points = OverlayQuestPath.Walk(leader.CharId, leader.Zone, leader.X, leader.Y, outside.X, outside.Y, body: true, fromZ: leader.Z, toZ: exitZ);
        if (points.Count == 0) {
            points.Add(outside);
        }

        // In through another part of it each try, as Ultimus sweeps an exit (the middle first, then further out, from all
        // sides), on the exit's own floor; through the spot and a little past it, so the game sees the team cross it.
        var (far, angle) = s_exitSweep[(_exitTries - 1) % s_exitSweep.Length];
        var spot = (X: target.X + (MathF.Cos(angle * MathF.PI / 180f) * far), Y: target.Y + (MathF.Sin(angle * MathF.PI / 180f) * far));
        if (!OverlayQuestPath.OnFloor(leader.Zone, spot.X, spot.Y) || !OverlayQuestPath.FloorNear(leader.Zone, spot.X, spot.Y, exitZ)) {
            spot = (target.X + 5, target.Y + 5);
        }

        points.Add(spot);
        var (inX, inY) = (spot.X - outside.X, spot.Y - outside.Y);
        var inLen = MathF.Max(1, MathF.Sqrt((inX * inX) + (inY * inY)));
        points.Add((spot.X + (inX / inLen * 60), spot.Y + (inY / inLen * 60)));
        _exitStood.Add($"try {_exitTries}: stood at ({leader.X:0}, {leader.Y:0}, height {leader.Z:0}), {near:0} from the middle (its floor at height {exitZ:0}); walks out to " +
                       $"({outside.X:0}, {outside.Y:0}) {(OverlayQuestPath.OnFloor(leader.Zone, outside.X, outside.Y) ? "on floor" : "off the floor")} and in at ({spot.X:0}, {spot.Y:0}), {far:0} from the middle");
        Note(leader.Role, $"{leader.Name} is at the exit {target.What} and it does not take it on: walks out past its edge and in again (try {_exitTries}).");
        _sent[0] = (target, DateTime.UtcNow, leader.X, leader.Y);
        _actors[0].Tell(new QuestTeamMember.WalkTo(points, "walks out of the exit and in again"));
    }

    // The leader changed areas: where it left from and how, for the ones behind.
    private void NoteLeaderZone(QuestTeamMember.Status leader) {
        if (_leaderZone.Length > 0 && !string.Equals(_leaderZone, leader.Zone, StringComparison.OrdinalIgnoreCase)) {
            _trail.Add((_leaderZone, _leaderLastX, _leaderLastY, _leaderLastTarget, DateTime.UtcNow));
            if (_trail.Count > 20) {
                _trail.RemoveAt(0);
            }

            Note("Team", $"{leader.Name} is now in {QuestTeamText.Zone(leader.Zone)}; the others follow.");
            _zoneArrivedAt = DateTime.UtcNow;

            // Going in and out of areas again and again is a way that loops: an issue, and the step is skipped, as a player
            // would be stuck there.
            _zoneChanges.Add(DateTime.UtcNow);
            _zoneChanges.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromSeconds(90));
            if (_zoneChanges.Count >= 8) {
                _zoneChanges.Clear();
                var what = _target?.What ?? "the next step";
                Issue("quest", _target?.Quest ?? _currentQuest, $"The way to \"{what}\" goes round in a loop: {leader.Name} went in and out of " +
                                                               $"{QuestTeamText.Zone(leader.Zone)} 8 times in 90 seconds without reaching it.",
                    key: "loop|" + (_target?.Key ?? leader.Zone));
                StopWalking(0);
            }
        }

        _leaderZone = leader.Zone ?? "";
        _leaderLastX = leader.X;
        _leaderLastY = leader.Y;
    }

    // A wizard in another area than the leader goes where the leader left that area, and the same way.
    /// <summary>
    /// The same thing in this member's own copy of the area: the one with the same template (an NPC), else the one standing
    /// nearest the same spot (a door, a Spiral Door), when the target's id is not in its copy. As it is when it is there or
    /// nothing like it is.
    /// </summary>
    private static QuestTeamPlanner.Target InOwnCopy(QuestTeamMember.Status member, QuestTeamPlanner.Target target) {
        if (target is null || target.GlobalId == 0 || member.ZoneActor is null) {
            return target;
        }

        try {
            var live = MinimapIndex.In(member.ZoneActor);
            if (live.Any(m => m.Object.m_globalID.Full == target.GlobalId)) {
                return target;
            }

            var same = (target.Template != 0 ? live.Where(m => m.Template == target.Template) : live.Where(m => m.Template != 0))
                .Select(m => (Mark: m, Far: QuestTeamPlanner.Far(target.X, target.Y, m.Object.m_location.X, m.Object.m_location.Y)))
                .Where(m => target.Template != 0 || m.Far <= 150)
                .OrderBy(m => m.Far).Select(m => m.Mark).FirstOrDefault();

            return same is null ? target : target with {
                GlobalId = same.Object.m_globalID.Full, X = same.Object.m_location.X, Y = same.Object.m_location.Y, Z = same.Object.m_location.Z,
            };
        }
        catch (Exception) {
            return target;
        }
    }

    private void CatchUp(QuestTeamMember.Status member) {
        var index = _team.IndexOf(member);
        if (member.State != "playing") {
            return;
        }

        var step = _trail.LastOrDefault(t => string.Equals(t.Zone, member.Zone, StringComparison.OrdinalIgnoreCase));
        // Its own copy of the area (an instance: each new wizard has its own Headmistress's house): the NPC, door or Spiral
        // Door the leader used there is another one here, with another id.
        if (step.Zone is not null && step.How is not null) {
            step.How = InOwnCopy(member, step.How);
        }

        // The leader left this area by talking to someone (the NPC sent it on): this one talks to the same NPC, the same way.
        if (step.Zone is not null && step.How is { Kind: QuestTeamPlanner.OFFER or QuestTeamPlanner.TALK } said
            && !(said.Kind == QuestTeamPlanner.OFFER && member.Wizard?.HasQuest(said.Quest) == true)
            && TimesClicked($"{said.Key}|{index}") < 3) {
            var services = said.Kind == QuestTeamPlanner.OFFER
                ? new[] { "QuestOfferService" }
                : ["QuestPersonaGoalService", "QuestOfferService", "QuestUnderwayService"];
            ClickEach([member], said, services, _ => true);

            return;
        }

        QuestTeamPlanner.Target how;
        if (step.Zone is not null && step.How is { } way && way.Kind is QuestTeamPlanner.DOOR or QuestTeamPlanner.SPIRAL or QuestTeamPlanner.EXIT) {
            how = way;
        }
        else if (step.Zone is not null && QuestTeamPlanner.Far(member.X, member.Y, step.X, step.Y) > 40) {
            how = new QuestTeamPlanner.Target(QuestTeamPlanner.EXIT, step.X, step.Y, $"where {_team[0].Name} left", Key: "trail|" + member.Zone);
        }
        else if (step.Zone is not null) {
            // Already where the leader left and nothing took it on: the way to the leader's area instead.
            how = QuestTeamPlanner.Travel(member, _team[0].Zone, $"to {_team[0].Name}");
        }
        else {
            how = QuestTeamPlanner.Travel(member, _team[0].Zone, $"to {_team[0].Name}");
        }

        if (how is null) {
            return;
        }

        var reach = how.Kind is QuestTeamPlanner.DOOR or QuestTeamPlanner.SPIRAL ? 140f : 25f;
        if (QuestTeamPlanner.Far(member.X, member.Y, how.X, how.Y) > reach) {
            WalkTo(index, how);

            return;
        }

        switch (how.Kind) {
            case QuestTeamPlanner.DOOR:
                ClickOnce(index, how, ["Interact"], "follows through the door");
                break;
            case QuestTeamPlanner.SPIRAL:
                if (CanClick(how.Key + "|" + index)) {
                    Clicked(how.Key + "|" + index);
                    Note(member.Role, $"{member.Name} follows through the Spiral Door.");
                    _actors[index].Tell(new QuestTeamMember.WorldTeleport(how.GlobalId, how.To));
                }

                break;
            default:
                WalkTo(index, how with { X = how.X + 5, Y = how.Y + 5 });
                break;
        }
    }

    // ---------------------------------------------------------------------
    // Battles
    // ---------------------------------------------------------------------

    private DateTime _battleSince = DateTime.MaxValue;
    private const int BATTLE_ODD_MINUTES = 10;
    private bool _battleOddSaid;

    private bool HandleBattle() {
        var fighting = _team.Where(m => CombatDuelComponent.IsInBattle(m.GlobalId)).ToList();
        for (var i = 0; i < _team.Count; i++) {
            var now = CombatDuelComponent.IsInBattle(_team[i].GlobalId);
            if (_wasInBattle[i] && !now) {
                BattleOver(i);
            }

            _wasInBattle[i] = now;
        }

        if (fighting.Count == 0) {
            _battleSince = DateTime.MaxValue;
            _battleOddSaid = false;

            return false;
        }

        if (_battleSince == DateTime.MaxValue) {
            _battleSince = DateTime.UtcNow;
            // The step's count before the fight, for the shared drop memory (Ultimus.UltimusDrops).
            _dropBefore = _target is { Kind: QuestTeamPlanner.FIGHT, Template: > 0 } t && !string.IsNullOrEmpty(t.Quest) && _team.Count > 0
                ? (t.Quest, t.Goal, t.Template, t.What, Ultimus.UltimusDrops.StepCount(_team[0].Wizard, t.Quest, t.Goal))
                : null;
        } else if (DateTime.UtcNow - _battleSince > TimeSpan.FromMinutes(BATTLE_ODD_MINUTES) && !_battleOddSaid) {
            _battleOddSaid = true;
            Note("Team", $"this battle has gone on for over {BATTLE_ODD_MINUTES} minutes{(_target is { Kind: QuestTeamPlanner.FIGHT } t ? $" (fighting for \"{t.What}\")" : "")}; " +
                         "far longer than a fight here should take.", QuestTeamLink.ABNORMAL);
        }

        _doing = $"in a battle ({fighting.Count} of 4 in it)";
        // How the fight goes for each of them, for what each trains next (BotTrainingPlan).
        foreach (var inFight in fighting) {
            if (inFight.Wizard?.GameStats is { } watched) {
                BotTrainingPlan.Watch(inFight.CharId, watched.m_currentHitpoints, Math.Max(1, watched.m_baseHitpoints + watched.m_bonusHitpoints));
            }
        }

        // More of what they came for near the battle, not in it yet (on the battle's circles a creature stands close).
        var near = MinimapIndex.In(fighting[0].ZoneActor).Count(m => m.Kind == MinimapIndex.MOB
            && (_target is not { Kind: QuestTeamPlanner.FIGHT } || _target.Template == 0 || m.Template == _target.Template)
            && QuestTeamPlanner.Far(fighting[0].X, fighting[0].Y, m.Object.m_location.X, m.Object.m_location.Y) is > 320 and < 800);
        QuestTeamDirector.SetMobsComing(near > 0);
        _lastProgress = DateTime.UtcNow;

        // The next one in the team's order who isn't in walks onto the battle (only one at a time, so they join in order).
        var battle = fighting[0];
        foreach (var member in _team) {
            if (CombatDuelComponent.IsInBattle(member.GlobalId)) {
                continue;
            }

            if (member.ZoneActor is null || !member.ZoneActor.Equals(battle.ZoneActor)) {
                continue;
            }

            var index = _team.IndexOf(member);
            WalkTo(index, new QuestTeamPlanner.Target("battle", battle.X, battle.Y, "joins the battle", Key: "battle"));

            break;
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
    private DateTime _regroupSeen = DateTime.MinValue;
    private DateTime _regroupUntil = DateTime.MinValue;
    private DateTime _nextRecall = DateTime.MinValue;

    // After a broken formation (CombatDuelComponent.QuestTeam.cs): nobody stays in a battle, they gather by Ice, and a
    // dungeon left by fleeing is entered again with Dungeon Recall, Ice first, before they go back to their quest's fight.
    private bool Regroup() {
        var (at, why) = QuestTeamDirector.LastFormationBreak;
        if (at > _regroupSeen) {
            _regroupSeen = at;
            _regroupUntil = DateTime.UtcNow.AddSeconds(12);
            _target = null;
            Note("Team", $"regroups ({why}); they go back to their fight together, in their order.", QuestTeamLink.MINOR);
        }

        if (DateTime.UtcNow >= _regroupUntil) {
            return false;
        }

        _doing = "regrouping to keep the formation";
        _lastProgress = DateTime.UtcNow;

        // Still in the battle: they leave it (as a player clicks Flee).
        foreach (var member in _team.Where(m => CombatDuelComponent.IsInBattle(m.GlobalId))) {
            _actors[_team.IndexOf(member)].Tell(new QuestTeamMember.Flee());
        }

        // Thrown out of a dungeon by fleeing: Dungeon Recall, Ice first and the rest after it.
        if (DateTime.UtcNow >= _nextRecall) {
            for (var i = 0; i < _team.Count; i++) {
                if (_team[i].Wizard?.ZoneIsInstance != true && World.DungeonRecall.TryGet(_team[i].CharId, out _)) {
                    Note(_team[i].Role, $"{_team[i].Name} uses Dungeon Recall.");
                    _actors[i].Tell(new QuestTeamMember.UseDungeonRecall());
                    _nextRecall = DateTime.UtcNow.AddSeconds(4);
                    _regroupUntil = DateTime.UtcNow.AddSeconds(12);

                    return true;
                }
            }
        }

        // The rest gather by Ice.
        var ice = _team[0];
        for (var i = 1; i < _team.Count; i++) {
            if (_team[i].ZoneActor is not null && _team[i].ZoneActor.Equals(ice.ZoneActor) && Far(_team[i], ice) > 120) {
                WalkTo(i, new QuestTeamPlanner.Target("regroup", ice.X - (40 * i), ice.Y, "regroups by Ice", Key: "regroup"));
            }
        }

        return true;
    }

    // The step and its count when the battle started, for the shared drop memory.
    private (string Quest, string Goal, ulong Template, string Name, int Count)? _dropBefore;

    private void BattleOver(int index) {
        var member = _team[index];
        var stats = member.Wizard?.GameStats;
        if (stats is null) {
            return;
        }

        var lost = stats.m_currentHitpoints <= 1;
        BotTrainingPlan.Watch(member.CharId, stats.m_currentHitpoints, Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints));
        BotTrainingPlan.Ended(member.CharId, !lost, _battleSince < DateTime.UtcNow ? (DateTime.UtcNow - _battleSince).TotalMinutes : 0);
        if (!lost || index != 0) {
            if (index == 0) {
                Note("Team", "won the battle.");
                // Ultimus Core: the team's own mood (BotShared.BotMood), and its lessons tagged as team data.
                BotMood.Of(QuestTeamTactics.MOOD).Saw(BotMood.WON);
                Speak(_voiceRandom.Next(_team.Count), "won", 0.35);
                Count("battles won");
                // Fights won for each step, to see how many kills a drop or a count takes.
                if (_target is { Kind: QuestTeamPlanner.FIGHT } fought) {
                    _fightsFor[fought.Key] = _fightsFor.GetValueOrDefault(fought.Key) + 1;
                }

                if (_dropBefore is { } before) {
                    _dropBefore = null;
                    var counted = Ultimus.UltimusDrops.StepCount(member.Wizard, before.Quest, before.Goal) > before.Count;
                    Ultimus.UltimusDrops.Fought(before.Quest, before.Goal, before.Template, before.Name, member.Zone, counted);
                }
            }

            return;
        }

        var key = _target?.Key ?? member.Zone;
        _losses[key] = _losses.GetValueOrDefault(key) + 1;
        Note("Team", $"lost the battle ({_losses[key]} time(s) at this step).", QuestTeamLink.MINOR);
        BotMood.Of(QuestTeamTactics.MOOD).Saw(BotMood.LOST);
        Count("battles lost");
        if (_losses[key] >= QuestTeamWire.LossesBeforeIssue) {
            Issue("quest", _target?.Quest, $"The team lost the fight for \"{_target?.What ?? "this step"}\" {_losses[key]} times.", key: key + "|losses" + (_losses[key] > QuestTeamWire.LossesBeforeIssue ? "|skip" : ""),
                skipStep: _losses[key] > QuestTeamWire.LossesBeforeIssue);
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
            if (stats.m_currentHitpoints < most * 0.4 && stats.m_potionCharge >= 1 && CanClick(key)) {
                Clicked(key);
                Note(_team[i].Role, $"{_team[i].Name} drinks a potion ({stats.m_currentHitpoints} of {most} health).");
                _actors[i].Tell(new QuestTeamMember.UsePotion());
            }
        }
    }

    // The four of them in one group, so dungeons and their quests are shared (Ice invites the others).
    private void KeepGrouped() {
        if (DateTime.UtcNow < _nextGroupTry) {
            return;
        }

        _nextGroupTry = DateTime.UtcNow.AddSeconds(20);
        var leader = _team[0];
        foreach (var member in _team.Skip(1)) {
            if (!GroupRegistry.AreGrouped(leader.CharId, member.CharId)) {
                _actors[0].Tell(new QuestTeamMember.Invite(member.CharId, member.GlobalId));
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
                StartRun(quest.QuestName);
                foreach (var done in (quest.GoalProgress ?? []).Where(g => g is not null && quest.IsGoalCompleted(g.GoalName))) {
                    BotPuzzle.StepDone(member.CharId, quest.QuestName, done.GoalName);
                    if (_fightsFor.Remove(quest.QuestName + "|" + done.GoalName, out var fights) && _seenGoals.Add("fights|" + quest.QuestName + "|" + done.GoalName)) {
                        QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "step", Quest = quest.QuestName, Title = QuestTeamText.Title(quest.QuestName),
                            Text = $"\"{done.GoalName}\" took {fights} battle(s) won" });
                        if (fights > DROP_FIGHTS_ODD) {
                            Issue("quest", quest.QuestName, $"The step \"{done.GoalName}\" took {fights} battles won to finish, far more than a player expects. " +
                                                            "The drop chance or the creatures that count for it may be wrong.", key: "drops|" + quest.QuestName + "|" + done.GoalName, skipStep: false, level: QuestTeamLink.ABNORMAL);
                        }
                    }

                    if (_seenGoals.Add(quest.QuestName + "|" + done.GoalName)) {
                        QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "step", Quest = quest.QuestName, Title = QuestTeamText.Title(quest.QuestName),
                            Text = $"{member.Name} finished a step" });
                    }
                }
            }
        }

        // Time on another quest is not counted against a quest the team holds but has set aside.
        // What the puzzles gave them to say (a wrong order tried again, an order or answer that worked).
        foreach (var news in BotPuzzle.TakeNews(_team.Select(m => m.CharId))) {
            Note("Team", news.Text);
        }

        var sinceCheck = Math.Min(30, (DateTime.UtcNow - _runsCheckedAt).TotalSeconds);
        _runsCheckedAt = DateTime.UtcNow;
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
            if (!string.IsNullOrEmpty(workingOn) && !string.Equals(workingOn, run.Quest, StringComparison.Ordinal)) {
                run.ParkedSeconds += sinceCheck;
            }

            var holder = _team.Any(m => m.Wizard?.HasQuest(run.Quest) == true);
            var finished = _team.Any(m => m.Wizard?.HasCompletedQuest(run.Quest) == true);
            if (!holder && finished) {
                var seconds = run.Seconds;
                Note("Team", $"FINISHED {run.Title} in {Minutes(seconds)}.");
                Count("quests finished");
                QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "done", Quest = run.Quest, Title = run.Title, World = run.World, Seconds = seconds });
                _runs.Remove(run.Quest);
            }
            else if (!run.LimitTold && QuestTeamWire.QuestMinutes > 0 && run.Seconds / 60 > QuestTeamWire.QuestMinutes) {
                run.LimitTold = true;
                Issue("slow", run.Quest, $"{run.Title} went past the time limit of {QuestTeamWire.QuestMinutes} minutes ([QuestTeam] QuestMinutes): " +
                                         $"{Minutes(run.Seconds)} so far.", key: run.Quest + "|limit");
            }
            else if (!run.SlowTold && run.Expected > 0 && run.Seconds > run.Expected * QuestTeamWire.SlowFactor) {
                run.SlowTold = true;
                Issue("slow", run.Quest, $"{run.Title} is taking much longer than expected: {Minutes(run.Seconds)} so far, " +
                                          $"about {Minutes(run.Expected)} expected. Now: {_doing}.", key: "slow|" + run.Quest);
            }
        }

        var signature = string.Join(';', parts);
        if (signature != _signature) {
            _signature = signature;
            _lastProgress = DateTime.UtcNow;
        }

        // Two hours with nothing done: the team pauses itself (QuestTeamDirector.Approach.cs).
        TeamWatchdog(signature);

        // Nothing has changed for a long while: stuck.
        if (DateTime.UtcNow - _lastProgress > TimeSpan.FromMinutes(QuestTeamWire.StuckMinutes)) {
            _lastProgress = DateTime.UtcNow;
            var kind = _target?.Problem.Length > 0 || _target?.Kind is QuestTeamPlanner.TALK or QuestTeamPlanner.USE ? "quest" : "team";
            Issue(kind, _target?.Quest ?? _currentQuest, $"No progress for {QuestTeamWire.StuckMinutes} minutes. The team is {_doing}.",
                key: "stuck|" + (_target?.Key ?? _doing));
        }
    }

    private void StartRun(string questName) {
        if (_runs.ContainsKey(questName) || QuestTemplateCollection.GetQuestByName(questName) is not { } quest) {
            return;
        }

        var kind = QuestStory.KindOf(quest);
        if (kind == QuestStory.SIDE) {
            return;
        }

        var run = new QuestRun { Quest = questName, Title = QuestTeamText.Title(questName), World = QuestStory.WorldOf(quest) };
        _runs[questName] = run;
        var steps = quest.m_goals?.Count(g => g is not null) ?? 1;
        var fights = quest.m_goals?.Count(g => g is Imcodec.ObjectProperty.TypeCache.BountyGoalTemplate) ?? 0;
        Note("Team", $"STARTED {run.Title} ({kind}, {steps} steps).");
        var self = Self;
        _ = System.Threading.Tasks.Task.Run(() => {
            var answer = QuestTeamLink.Ask(new TeamRequest { Op = "quest", Event = "start", Quest = questName, Title = run.Title, World = run.World,
                Steps = steps, Fights = fights }, quiet: true);
            if (answer?.Ok == true) {
                run.Expected = answer.Expected;
            }
        });
    }

    /// <param name="about">The one wizard the issue is about (it alone is checked and has the step finished), when it is one.</param>
    private void Issue(string kind, string quest, string text, string key = null, bool skipStep = true, string level = null,
                       QuestTeamMember.Status about = null) {
        // A quest issue from a target that carries no quest (a way out of an area): the quest the team is on, so the step
        // can still be skipped (found by the Ultimus thread: a door loop never moved on).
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

        // A broken step is not a dead end: after the tries that raised this issue, Ahziael finishes the step for each of them
        // and the run goes on.
        level ??= kind switch { "slow" => QuestTeamLink.MINOR, "team" => QuestTeamLink.CRITICAL, _ => QuestTeamLink.NOTABLE };
        // An issue about one wizard that does not hold the quest (it never got it, or it is in another copy of the area):
        // nothing to finish for it, and the others' steps are left alone.
        var skipping = kind == "quest" && skipStep && !string.IsNullOrEmpty(quest) && (about is null || about.Wizard?.HasQuest(quest) == true);
        Note("Team", $"ISSUE{(string.IsNullOrEmpty(quest) ? "" : $" in {QuestTeamText.Title(quest)}")}: {text}", skipping ? QuestTeamLink.CRITICAL : level);
        // Diagnosed before any step is finished for them: after, the quest reads as done and the diagnosis blamed a stale
        // quest list (Niduus's Ahziael popup, 2026-11-15).
        var diagnosis = Diagnose(quest, about);
        if (skipping) {
            for (var i = 0; i < _team.Count; i++) {
                if (_team[i].Wizard?.HasQuest(quest) == true && (about is null || _team[i] == about)) {
                    _actors[i].Tell(new QuestTeamMember.SkipStep(quest));
                }
            }

            text += " Ahziael finished the step for them so the run goes on (the step is marked broken).";
            Note("Team", $"STEP SKIPPED (broken) in {QuestTeamText.Title(quest)}: Ahziael finishes the step for them so the story goes on.", QuestTeamLink.COMMAND);
            Count("broken steps skipped");
            QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "skipped", Quest = quest, Title = QuestTeamText.Title(quest), Text = "a broken step, finished by Ahziael" });
        }

        // Why the step can't be done, checked against the quest data, the wizard and the live server (the shared diagnosis
        // Ultimus uses too): its verdict goes in the issue's words, its checks with what each wizard saw.
        var seen = Seen(quest);
        if (diagnosis is not null) {
            text += " " + diagnosis.Summary;
            seen.Insert(0, $"Likely cause ({diagnosis.Confidence} confidence, {diagnosis.Category}): {diagnosis.LikelyCause}");
            seen.Insert(1, $"Can the step be done: {diagnosis.Completable}");
            seen.AddRange(diagnosis.Checks.Select(c => "Check " + c));
            Note("Team", $"DIAGNOSIS: {diagnosis.LikelyCause} ({diagnosis.Confidence} confidence)",
                diagnosis.Confidence == "High" ? QuestTeamLink.ABNORMAL : QuestTeamLink.NOTABLE);
        }

        // What players told Ultimus about this quest while he was stuck on it.
        foreach (var tip in Ultimus.UltimusTips.For(quest)) {
            seen.Add("Player tip (told to Ultimus): " + tip);
        }

        QuestTeamLink.Issue(kind, quest ?? "", string.IsNullOrEmpty(quest) ? "" : QuestTeamText.Title(quest),
            template is null ? "" : QuestStory.WorldOf(template), text, Expected(kind, _target), seen, skipping ? QuestTeamLink.CRITICAL : level);
    }

    /// <summary>The shared quest diagnosis (BotShared.BotQuestDiagnosis) for the one leading, on <paramref name="quest"/>; null when it can't.</summary>
    private BotQuestDiagnosis.Result Diagnose(string quest, QuestTeamMember.Status about = null) {
        if (string.IsNullOrEmpty(quest)) {
            return null;
        }

        try {
            // The leader, or the first one who holds the quest when the leader doesn't.
            // The one the issue is about, else the leader, or the first one who holds the quest when the leader doesn't.
            var me = about ?? _team.FirstOrDefault(m => m.Wizard?.HasQuest(quest) == true) ?? (_team.Count > 0 ? _team[0] : null);
            if (me?.Wizard is null) {
                return null;
            }

            var goal = _target is not null && string.Equals(_target.Quest, quest, StringComparison.OrdinalIgnoreCase) ? _target.Goal : null;

            return BotQuestDiagnosis.Run(me.Wizard, me.Zone, me.ZoneActor, me.X, me.Y, quest, goal, me.Options, me.LastServerText, me.GlobalId);
        }
        catch (Exception e) {
            Logger.Debug("Quest Team: the diagnosis could not run: {0}", Logger.Args(e.Message));

            return null;
        }
    }

    /// <summary>What a player would do and see at the step the team is on, in plain words, for an issue.</summary>
    private static string Expected(string kind, QuestTeamPlanner.Target target) {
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
            QuestTeamPlanner.TALK => $"A player walks to the NPC the quest arrow points at for {step}, clicks it, reads the dialog, and the step is done.",
            QuestTeamPlanner.OFFER => $"A player walks to the quest giver, clicks it and is offered the quest {QuestTeamText.Title(target.Quest)}.",
            QuestTeamPlanner.FIGHT => $"A player walks into the creature for {step}; a battle starts, and winning it counts for the step. " +
                                      "Several players together win it within a few tries.",
            QuestTeamPlanner.USE => $"A player walks to the quest arrow's spot for {step}, clicks the object there, and the step is done.",
            QuestTeamPlanner.SPOT => $"A player walks to the place the quest arrow points at for {step}, and the step is done on arrival.",
            QuestTeamPlanner.EXIT or QuestTeamPlanner.DOOR or QuestTeamPlanner.SPIRAL =>
                $"A player can walk from where they stand to {QuestTeamText.Zone(target.To)} through this way for {step}.",
            QuestTeamPlanner.TRAIN => "A player walks to the trainer, opens the training window and learns the spell with training points.",
            QuestTeamPlanner.SHOP => "A player walks to the shop, opens it and buys the item with gold.",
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
                      $"{QuestTeamText.Zone(member.Zone)} at ({member.X:0}, {member.Y:0}){(CombatDuelComponent.IsInBattle(member.GlobalId) ? ", in a battle" : "")}" +
                      (string.IsNullOrEmpty(quest) ? "" : held is null ? ", does not hold the quest" : $", on step {(goals.Count == 0 ? "(none active)" : string.Join(", ", goals))}"));
        }

        return lines;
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
                    ["zone"] = QuestTeamText.Zone(member.Zone),
                    ["health"] = stats is null ? "" : $"{stats.m_currentHitpoints}/{stats.m_baseHitpoints + stats.m_bonusHitpoints}",
                    ["gold"] = stats?.m_currentGold ?? 0,
                    ["training"] = wizard?.MagicSchoolBehavior?.TrainingPoints ?? 0,
                    ["battle"] = CombatDuelComponent.IsInBattle(member.GlobalId),
                    ["quests"] = wizard?.QuestBehavior?.CurrentQuestInstances?.Count ?? 0,
                    // What Ahziael's Quest Team page shows under each wizard: its quests, gear, deck and trained spells.
                    ["questList"] = new JsonArray([.. (wizard?.QuestBehavior?.CurrentQuestInstances?.ToList() ?? [])
                        .Where(q => q is not null).Select(q => (JsonNode) QuestTeamText.Title(q.QuestName))]),
                    ["gear"] = new JsonArray([.. BotShared.BotGear.Describe(wizard).Select(g => (JsonNode) g)]),
                    ["deck"] = wizard?.SpellbookBehavior?.SpellList is { } deck
                        ? BotShared.BotCards.Describe(deck.Where(d => d is not null).Select(d => ((uint) d.m_templateID, (int) d.m_quantity)))
                        : "",
                    ["deckFor"] = _deckFor.GetValueOrDefault(member.Role) ?? "",
                    ["spells"] = new JsonArray([.. (wizard?.SpellbookBehavior?.LearnedSpellTemplateIds?.ToList() ?? [])
                        .Select(id => QuestTeamText.SpellName(id)).Where(n => !string.IsNullOrEmpty(n)).Distinct().Order().Select(n => (JsonNode) n)]),
                    // The quest the team plays now, when this wizard holds it, and the step it is on.
                    ["questNow"] = _currentQuest is not null && wizard?.QuestBehavior?.CurrentQuestInstances?.Any(q => q?.QuestName == _currentQuest) == true
                        ? QuestTeamText.Title(_currentQuest) : "",
                    ["stepNow"] = _target?.What ?? "",
                    // Its training plan from its own fights, for its Training plan card in Ahziael.
                    // For the card's points bar and its Pin button.
                    ["charId"] = member.CharId.ToString(),
                    ["trainingGoal"] = wizard is null ? "" : QuestTeamTraining.Plan(member)?.Goal ?? "",
                    ["trainingNeeds"] = wizard is null ? 0 : QuestTeamTraining.Plan(member)?.Points ?? 0,
                    ["trainingPlan"] = wizard is null ? "" : BotShared.BotTrainingPlan.Card(QuestTeamTraining.Plan(member),
                        wizard.MagicSchoolBehavior?.TrainingPoints ?? 0),
                });
                BotShared.BotSheet.Fill((JsonObject) members[^1], wizard, member.Role);
                // Every quest it holds, as the overlay's Quest Tracker lists them, for the Quest Tracker box on Ahziael's
                // Quest Team page.
                ((JsonObject) members[^1])["questTracker"] = Ultimus.UltimusDirectorActor.BotQuestTrackerFor(wizard, _currentQuest);
            }

            // For the Quest Team Spectator (OverlayLinks): the team's quest, step and what it does now.
            QuestTeamDirector.SpectateNow = new QuestTeamDirector.Spectated(_currentQuest ?? "", _target?.What ?? "", _doing ?? "", StuckLine(),
                ReadAheadLine());
            var run = _currentQuest is null ? null : _runs.GetValueOrDefault(_currentQuest);
            var status = new JsonObject {
                ["state"] = state,
                ["why"] = why ?? "",
                ["doing"] = _doing,
                ["quest"] = _currentQuest is null ? "" : QuestTeamText.Title(_currentQuest),
                ["questCode"] = _currentQuest ?? "",
                ["questFor"] = run is null ? 0 : (int) (DateTime.UtcNow - run.Started).TotalSeconds,
                ["questExpected"] = run is null ? 0 : (int) run.Expected,
                ["lastProgress"] = _lastProgress.ToString("o"),
                ["at"] = DateTime.UtcNow.ToString("o"),
                ["today"] = Summary(),
                ["members"] = members,
                // The team's stuck line and read-ahead warning, for the quest box on Ahziael's Quest Team page.
                ["stuck"] = StuckLine() ?? "",
                ["readAhead"] = ReadAheadLine() ?? "",
                // Where the team is in its world's story, and a time to the next world at its pace.
                ["progress"] = _team.Count > 0 ? BotShared.BotProgress.Json(BotShared.BotProgress.TEAM, _team[0].Wizard, _currentQuest ?? _target?.Quest, note: true) : null,
            };
            QuestTeamLink.Send(new TeamRequest { Op = "status", Json = status.ToJsonString() });
        }
        catch (Exception e) {
            Logger.Debug("Quest Team: could not write the status: {0}", Logger.Args(e.Message));
        }
    }

    private static void Note(string who, string text, string level = null) => QuestTeamLink.Note(who, text, level);

    // The day's tally, for Ahziael's Quest Team page and a summary at the end of each day.
    private readonly Dictionary<string, long> _today = new(StringComparer.Ordinal);
    private DateTime _todayDate = DateTime.Now.Date;

    private void Count(string what, long amount = 1) => _today[what] = _today.GetValueOrDefault(what) + amount;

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
        Note("Team", $"DAILY SUMMARY for {day}: {summary}");
        QuestTeamLink.Send(new TeamRequest { Op = "quest", Event = "daily summary", Quest = "", Title = $"Day {day}", Text = summary });
        _today.Clear();
        _todayDate = DateTime.Now.Date;
    }

    private static string Describe(QuestTeamPlanner.Target target) => target.Kind switch {
        QuestTeamPlanner.TALK => $"{target.What} ({QuestTeamText.Title(target.Quest)})",
        QuestTeamPlanner.OFFER => target.What,
        QuestTeamPlanner.FIGHT => $"{target.What} ({QuestTeamText.Title(target.Quest)})",
        QuestTeamPlanner.SPOT or QuestTeamPlanner.USE => $"{target.What} ({QuestTeamText.Title(target.Quest)})",
        _ => target.What,
    };

    private static float Far(QuestTeamMember.Status a, QuestTeamMember.Status b) => QuestTeamPlanner.Far(a.X, a.Y, b.X, b.Y);

    private static string Minutes(double seconds) => seconds < 90 ? $"{seconds:0} s" : $"{seconds / 60:0} min";


    // The dungeon's own quest (granted on the way in) that the team holds, when its step can be done here; null otherwise.
    // The dungeon's own quest being done first, kept while in the dungeon (any of its rooms).
    private string _dungeonFirstQuest;

    private QuestTeamPlanner.Target DungeonQuestFirst(List<QuestTeamMember.Status> group, QuestTeamPlanner.Target main) {
        var leader = group[0];
        if (leader.Wizard is not { ZoneIsInstance: true } wizard || string.IsNullOrEmpty(leader.Zone)) {
            _dungeonFirstQuest = null;
            return null;
        }

        var own = DungeonQuestIndex.GetQuestsForZones([leader.Zone]).Select(q => (string) q.m_questName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The dungeon quest already being done goes on in the dungeon's next rooms too: its next step may be in a room
        // whose own quests don't list it (his log, 2026-11-15: "Gate Crashers" sent him from The Ironworks into Nail's
        // Hideout, where the story step pulled him back to The Ironworks, 47 times back and forth).
        if (_dungeonFirstQuest is { Length: > 0 } going) {
            own.Add(going);
        }
        var held = wizard.QuestBehavior?.CurrentQuestInstances?.Where(q => q is not null && own.Contains(q.QuestName)
            && !string.Equals(q.QuestName, main?.Quest ?? _currentQuest, StringComparison.OrdinalIgnoreCase)).Select(q => q.QuestName).ToList() ?? [];
        foreach (var name in held) {
            var step = QuestTeamPlanner.ForQuest(group, name);
            if (step is null || step.Problem.Length > 0 || step.Kind is QuestTeamPlanner.NONE) {
                continue;
            }

            if (_dungeonFirstSaid.Add(step.Key)) {
                Note("Team", $"is in a dungeon: does its own quest \"{name}\" first ({step.What}), as it opens the way to {main?.What ?? "the story step"}.");
            }

            _dungeonFirstQuest = name;
            return step;
        }

        return null;
    }

    private readonly HashSet<string> _dungeonFirstSaid = [];

    // A way that opens with a quest the team holds (the game's door needs, BotGates): that quest's step first. Null otherwise.
    private QuestTeamPlanner.Target GateQuestFirst(List<QuestTeamMember.Status> group, QuestTeamPlanner.Target main) {
        var leader = group[0];
        var mainTo = main?.Kind is QuestTeamPlanner.EXIT or QuestTeamPlanner.DOOR or QuestTeamPlanner.SPIRAL ? main.To : "";
        if (BotGates.OpensTheWay(leader.Wizard, leader.Zone, main?.Quest ?? _currentQuest, mainTo, out var why) is not { } opener) {
            return null;
        }

        var step = QuestTeamPlanner.ForQuest(group, opener);
        if (step is null || step.Problem.Length > 0 || step.Kind is QuestTeamPlanner.NONE) {
            return null;
        }

        if (_dungeonFirstSaid.Add("gate|" + step.Key)) {
            Note("Team", $"\"{QuestTeamText.Title(opener)}\" opens the way on ({why}): does \"{step.What}\" first, then {main?.What ?? "the story step"}.");
        }

        return step;
    }

    private readonly Dictionary<ulong, string> _planTold = [];
    private DateTime _planLook = DateTime.MinValue;

    // What each one's own fights say it should spend training points on (BotTrainingPlan), said once when it changes.
    private void SayTrainingPlans(List<QuestTeamMember.Status> group) {
        if (DateTime.UtcNow < _planLook) {
            return;
        }

        _planLook = DateTime.UtcNow.AddMinutes(1);
        foreach (var member in group.Where(m => m.Wizard is not null)) {
            var plan = QuestTeamTraining.Plan(member);
            var told = _planTold.GetValueOrDefault(member.CharId) ?? "";
            if (BotTrainingPlan.Changed(member.CharId, plan, ref told)) {
                Note(member.Role, $"{member.Name}'s training points: {plan.Why}");
            }

            _planTold[member.CharId] = told;
        }
    }
}
