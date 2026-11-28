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
using Akka.Actor;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Imlight.Common;
using Imlight.CoreLib.Game.BotShared;
using Imlight.CoreLib.Game.Tools;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.WizardData.Collections;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// Getting Ultimus far, the way a person would:
/// <list type="bullet">
/// <item>Push mode (playbook Push.On): the main story first. No side trips to shops except when he arrives in a new world
/// or after a lost fight; nothing is skipped or finished for him.</item>
/// <item>Step pre-check: before each step he checks his level against the quest's, and what went wrong at this step
/// before (step memory). Too far under the quest's level for a fight, he fights for XP first.</item>
/// <item>XP the human way: under-leveled for the next story quest, he fights creatures for it (the old XP command is
/// gone).</item>
/// <item>Fast travel a player has: before a trip to a trainer or a shop he marks his spot (Mark Location) and recalls
/// back after (Recall Location), paying the mana for it as a player does.</item>
/// <item>Overnight watchdog: no step done and no XP gained for Watchdog.Minutes, he says so loudly and uses the unstuck
/// moves a player has (back to the area start, then .stuck go). Never a skip.</item>
/// <item>Progress: logs/ultimus/progress.txt (and worlds.json) say where he is, how long each world took and how today
/// went, for Ahziael's Ultimus tab.</item>
/// <item>Solo tags: every lesson and mistake he writes says "solo" or "with players" (BotKnowledge.SetParty).</item>
/// </list>
/// </summary>
internal sealed partial class UltimusDirectorActor {

    // ---------------------------------------------------------------------
    // Each tick
    // ---------------------------------------------------------------------

    private void PushTick(UltimusMember.Status leader) {
        // The zone transfer book and the NPC location book (UltimusTransfers, UltimusNpcBook), read or built once, in the background.
        UltimusTransfers.BuildInBackground();
        UltimusNpcBook.BuildInBackground();
        // The Quest Atlas, made from both books once they are ready (UltimusAtlas).
        UltimusAtlas.BuildInBackground();

        // Who he plays with right now, on every lesson (solo data and team data never mix).
        var withPlayers = _target?.Key?.EndsWith("|join", StringComparison.Ordinal) == true
                          || DuelBots.UltimusWithPlayers(leader.GlobalId);
        BotKnowledge.SetParty(UltimusSeat.Current.Key, withPlayers ? "with players" : "solo");

        if (UltimusPlanner.HasCreatures(leader)) {
            _xpZone = leader.Zone;
        }

        // A new level: his training plan again (UltimusDirector.Life.cs).
        var level = leader.Wizard?.MagicSchoolBehavior?.Level ?? 0;
        if (level != _planLevel) {
            if (_planLevel > 0) {
                WriteTrainingPlan(leader, _storyWorld ?? (leader.Zone ?? "").Split('/')[0]);
            }

            _planLevel = level;
        }

        Watchdog(leader);
        WriteProgress(leader);
        // Story order, level milestones and the self-test after an update (UltimusDirector.Story.cs).
        ThinkStory(leader);
        LevelMilestone(leader);
        MaybeSelfTest(leader);
    }

    // ---------------------------------------------------------------------
    // XP the human way
    // ---------------------------------------------------------------------

    private string _xpZone;
    private int _planLevel;

    /// <summary>
    /// What he does when he truly needs more level (a story quest's level gate, or the same quest fight lost again and
    /// again). Never farming creatures for XP: a side quest of about his level given right here, as a player would, else
    /// nothing (he goes on with his story, preparing with gear and potions as usual) and, for a level gate, a pink note for
    /// Niduus.
    /// </summary>
    private UltimusPlanner.Target XpTarget(UltimusMember.Status leader, int level, string why, bool gate = false) {
        var have = leader.Wizard?.MagicSchoolBehavior?.Level ?? 1;
        if (SideQuestForXp(leader) is { } side) {
            Think($"I am level {have} and {why}. I never farm creatures for XP, so I take a side quest given right here instead.", "xp-side|" + level);
            _doing = $"a side quest for XP toward level {level} ({why})";

            return side;
        }

        if (gate) {
            Issue("team", null, $"{leader.Name} needs level {level} ({why}) and finds no side quest of his level here. He does not farm creatures for XP.",
                key: "xp-gate|" + leader.Zone, level: UltimusLink.ABNORMAL);
        }
        else {
            Think($"I am level {have} and {why}. I don't farm creatures for XP: I go on with my story and prepare with gear and potions.", "xp-no|" + level);
        }

        return null;
    }

    /// <summary>
    /// A quest fight he lost more than once, or a rival: a side quest of his level first (never farming). Null otherwise.
    /// </summary>
    // The level he wants before facing a rival again, by creature (set once, after its second win over him).
    private readonly Dictionary<uint, int> _rivalLevel = [];

    private UltimusPlanner.Target LevelFirst(UltimusMember.Status leader, UltimusPlanner.Target step) {
        // Never out of a dungeon for it.
        if (step is null || step.Kind != UltimusPlanner.FIGHT || string.IsNullOrEmpty(step.Quest) || leader.Wizard?.ZoneIsInstance == true
            || QuestTemplateCollection.GetQuestByName(step.Quest) is not { } quest || QuestLevelOf(quest) <= 0) {
            return null;
        }

        var have = leader.Wizard?.MagicSchoolBehavior?.Level ?? 1;
        // Only when his own reasoning after repeated losses picked it (UltimusDirector.Losses.cs; never farming).
        if (RemedyFor(step.Key) != "level") {
            return null;
        }

        var want = QuestLevelOf(quest);

        // A rival that beat him twice or more (UltimusFoes.Rivals): one level more than he had when he first met it like that.
        var rival = UltimusFoes.Of((uint) Math.Min(step.Template, uint.MaxValue));
        if (rival is { Lost: >= 2 }) {
            if (!_rivalLevel.TryGetValue(rival.Template, out var rivalWant)) {
                _rivalLevel[rival.Template] = rivalWant = have + 1;
            }

            if (rivalWant > want) {
                want = rivalWant;
                if (have < want) {
                    return XpTarget(leader, want, $"{rival.Name} is one of my rivals: it beat me {rival.Lost} times, so I come back a level stronger");
                }
            }
        }

        if (have >= want) {
            return null;
        }

        var why = $"I lost this fight more than once and the quest is level {QuestLevelOf(quest)}";

        return XpTarget(leader, want, why);
    }

    // ---------------------------------------------------------------------
    // Push mode: no side trips
    // ---------------------------------------------------------------------

    private string _shopWorld = "";
    private DateTime _shopWorldSince = DateTime.MinValue;

    private const string SHOP_WORLD_FILE = "shop-world.txt";

    // When he first came to this world, kept in a file: a restart is not a new world (audit A4: every restart opened
    // shopping time again, and he went shopping mid-quest).
    private static DateTime ShopWorldSince(string world) {
        var path = Path.Combine(UltimusWire.Folder, SHOP_WORLD_FILE);
        try {
            if (File.Exists(path) && File.ReadAllText(path).Split('|') is [var was, var ticks] && string.Equals(was.Trim(), world, StringComparison.OrdinalIgnoreCase)
                && long.TryParse(ticks.Trim(), out var at)) {
                return new DateTime(at, DateTimeKind.Utc);
            }

            File.WriteAllText(path, $"{world}|{DateTime.UtcNow.Ticks}");
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not use {0}: {1}", Logger.Args(SHOP_WORLD_FILE, e.Message));
        }

        return DateTime.UtcNow;
    }

    /// <summary>Whether a shopping trip is allowed now (always, with push mode off).</summary>
    private bool ShopAllowed(UltimusMember.Status leader) {
        if (UltimusPlaybook.Value("Push.On") < 0.5) {
            return true;
        }

        var world = (leader.Zone ?? "").Split('/')[0];
        if (!string.Equals(world, _shopWorld, StringComparison.OrdinalIgnoreCase)) {
            _shopWorld = world;
            _shopWorldSince = ShopWorldSince(world);
        }

        // New in this world (its shops have the next gear), or a lost fight in the last hour (he needs to be stronger).
        return DateTime.UtcNow - _shopWorldSince < TimeSpan.FromMinutes(UltimusPlaybook.Value("Push.ShopMinutes"))
               || UltimusMood.LostRecently || DateTime.UtcNow < _gearPushUntil;
    }

    // ---------------------------------------------------------------------
    // Mark and Recall around trips
    // ---------------------------------------------------------------------

    private string _markedZone;
    // What the trip marked for is ("to Jade Palace (the Bazaar, for treasure cards)"), and the trips given up a moment after
    // they began, by purpose.
    private string _markedTrip = "";
    private readonly List<(string Purpose, DateTime At)> _quickReturns = [];
    private DateTime _markedAt = DateTime.MinValue;

    /// <summary>
    /// A trip away from the quest (a trainer or a shop in another area) starts: he marks his spot first, as a player
    /// does before running to Ravenwood. Mark Location costs mana; with too little he walks back instead.
    /// </summary>
    private void MarkBeforeTrip(UltimusMember.Status leader, UltimusPlanner.Target trip) {
        if (trip is null || _markedZone is not null || trip.Kind is not (UltimusPlanner.EXIT or UltimusPlanner.DOOR or UltimusPlanner.SPIRAL)
            || leader.Wizard?.ZoneIsInstance == true || (leader.Wizard?.GameStats?.m_currentMana ?? 0) < 10) {
            return;
        }

        _markedZone = leader.Zone;
        _markLeft = false;
        _markedAt = DateTime.UtcNow;
        _markedTrip = trip.What;
        _actors[0].Tell(new UltimusMember.MarkSpot());
        Note("Ultimus", $"marks his spot in {UltimusText.Zone(leader.Zone)} before the trip ({trip.What}), to recall back after.");
        Announce(SAY_TRIP, $"Off {UltimusText.Short(trip.What, 70)} for a bit, back soon!");
        Think("I mark my spot before I go: when I am done, Recall brings me back here, like any player does.", "mark");
    }

    // He has been out of the marked area since marking it (the trip begun).
    private bool _markLeft;

    /// <summary>The trip is over: back to the marked spot.</summary>
    private void RecallAfterTrip(UltimusMember.Status leader) {
        if (_markedZone is null) {
            return;
        }

        // Still where he marked it, the trip not begun: nothing to recall to yet. Clearing the mark there made him mark it
        // again the next second, and again (his log, 2026-11-15: "marks his spot and goes to Wizard City's potion shop"
        // twice a second). Back there after leaving: the trip is over.
        if (OverlayQuestTracker.SameZone(_markedZone, leader.Zone)) {
            if (_markLeft || DateTime.UtcNow - _markedAt > TimeSpan.FromMinutes(10)) {
                _markedZone = null;
                _markLeft = false;
                _recallTries = 0;
            }

            return;
        }

        _markLeft = true;
        if (DateTime.UtcNow - _markedAt > TimeSpan.FromHours(1)) {
            _markedZone = null;
            _markLeft = false;
            _recallTries = 0;
            return;
        }

        if (leader.Wizard?.ZoneIsInstance == true || CombatDuelComponent.IsInBattle(leader.GlobalId) || OnFarPotionTrip(leader)) {
            return;
        }

        // Not while the trip's last buy or sale is still going on, nor in a talk.
        if (DateTime.UtcNow < _recallHoldUntil || leader.Talking || DateTime.UtcNow - leader.LastDialog < TimeSpan.FromSeconds(2)) {
            return;
        }

        // Not while a potion run is still on its way to the shop: the Commons button took him toward the potion shop, and a
        // recall the moment he landed sent him straight back without a potion, over and over (TCO7 Kurrent, 2026-11-16:
        // Triton Avenue to The Commons and back 8 times in 90 seconds before Galvanost Tower).
        if (DateTime.UtcNow < _potionRunUntil && leader.Wizard?.GameStats is { } potionStats && potionStats.m_potionCharge < potionStats.m_potionMax) {
            return;
        }

        // A recall sent a moment ago: wait for it to take him there (the zone change), then try once more.
        if (DateTime.UtcNow - _recallSentAt < TimeSpan.FromSeconds(15)) {
            return;
        }

        if (_recallTries >= 2) {
            Note("Ultimus", $"ABNORMAL: Recall did not bring him back to {UltimusText.Zone(_markedZone)} after {_recallTries} tries: he walks back instead.",
                UltimusLink.ABNORMAL);
            BotMistakes.Record(UltimusSeat.Current.Key, BotMistakes.STUCK, leader.Zone, leader.X, leader.Y, "recall to " + _markedZone,
                $"Recall to the spot marked in {UltimusText.Zone(_markedZone)} did not take him there ({_recallTries} tries).",
                "Mark before a trip, recall after it.", "Recall only after the trip's buy or sale is done; walk back if it fails.");
            _markedZone = null;
            _recallTries = 0;
            return;
        }

        // A trip given up a moment after it began: the next area on the way had no way on (or a leg of it was set aside),
        // so he recalls straight back, and back home the trip looks worth taking again. Twice like that in 15 minutes and
        // the trip's purpose is set aside for an hour (his log, 2026-11-19 10:00: Hametsu Village to Jade Palace and back
        // every 7 seconds on "the Bazaar, for treasure cards", after a stuck in Jade Palace set its next leg aside).
        if (_recallTries == 0 && DateTime.UtcNow - _markedAt < TimeSpan.FromMinutes(2) && TripPurpose(_markedTrip) is { Length: > 0 } quick) {
            _quickReturns.RemoveAll(r => DateTime.UtcNow - r.At > TimeSpan.FromMinutes(15));
            _quickReturns.Add((quick, DateTime.UtcNow));
            if (_quickReturns.Count(r => r.Purpose == quick) >= 2) {
                _tripsOutOfReach[quick] = DateTime.UtcNow.AddHours(1);
                _quickReturns.RemoveAll(r => r.Purpose == quick);
                Note("Ultimus", $"ABNORMAL: the trip \"{_markedTrip}\" ended a moment after it began twice: the way on is not there, so he sets it aside for an hour.",
                    UltimusLink.ABNORMAL);
                Think($"I started \"{_markedTrip}\" twice and came straight back both times: the way on from the next area isn't there for me now. " +
                      "I set that trip aside for an hour instead of going back and forth.", "trip-quick|" + quick);
            }
        }

        _recallTries++;
        _recallSentAt = DateTime.UtcNow;
        _buttonFromZone = leader.Zone;
        Note("Ultimus", $"recalls to the spot he marked in {UltimusText.Zone(_markedZone)}" + (_recallTries > 1 ? $" (try {_recallTries})." : "."));
        if (_recallTries == 1) {
            Count("recalls to a marked spot");
        }

        _actors[0].Tell(new UltimusMember.RecallSpot());
    }

    // The trip's last buy or sale: no recall before it is done.
    private DateTime _recallHoldUntil = DateTime.MinValue;
    private DateTime _recallSentAt = DateTime.MinValue;
    private int _recallTries;

    /// <summary>A buy or sale on a trip was just sent: Recall waits this long for it to be done.</summary>
    private void HoldRecall(double seconds) {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        if (until > _recallHoldUntil) {
            _recallHoldUntil = until;
        }
    }

    // ---------------------------------------------------------------------
    // Step pre-check and step memory
    // ---------------------------------------------------------------------

    private const string STEP_MEMORY_FILE = "step-memory.json";
    private static readonly object s_stepMemoryLock = new();
    private static Dictionary<string, List<string>> s_stepMemory;

    private static string StepKey(string quest, string goal) => (quest ?? "") + "|" + (goal ?? "");

    /// <summary>
    /// Something that went wrong at a step, kept for good (logs/ultimus/step-memory.json), even when it happened once: the
    /// next time he (or a new Ultimus) comes to that step, he reads it first.
    /// </summary>
    private static void RememberStep(string quest, string goal, string text) {
        if (string.IsNullOrEmpty(quest) || string.IsNullOrWhiteSpace(text)) {
            return;
        }

        lock (s_stepMemoryLock) {
            var memory = StepMemory();
            var key = StepKey(quest, goal);
            if (!memory.TryGetValue(key, out var notes)) {
                memory[key] = notes = [];
            }

            var line = $"{DateTime.Now:yyyy-MM-dd} ({BotKnowledge.PartyOf(UltimusSeat.Current.Key)}): {text}";
            if (notes.Any(n => n.EndsWith(text, StringComparison.Ordinal))) {
                return;
            }

            notes.Add(line);
            if (notes.Count > 8) {
                notes.RemoveAt(0);
            }

            try {
                File.WriteAllText(Path.Combine(UltimusWire.SharedFolder, STEP_MEMORY_FILE), JsonSerializer.Serialize(memory, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception e) {
                Logger.Debug("Ultimus: could not write {0}: {1}", Logger.Args(STEP_MEMORY_FILE, e.Message));
            }
        }
    }

    private static List<string> RecallStep(string quest, string goal) {
        lock (s_stepMemoryLock) {
            return StepMemory().TryGetValue(StepKey(quest, goal), out var notes) ? [.. notes] : [];
        }
    }

    private static Dictionary<string, List<string>> StepMemory() {
        if (s_stepMemory is not null) {
            return s_stepMemory;
        }

        try {
            var path = Path.Combine(UltimusWire.SharedFolder, STEP_MEMORY_FILE);
            s_stepMemory = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not read {0}: {1}", Logger.Args(STEP_MEMORY_FILE, e.Message));
        }

        return s_stepMemory ??= [];
    }

    /// <summary>Before a new step: his level against the quest's, and what went wrong here before.</summary>
    private void PreCheck(UltimusMember.Status leader, UltimusPlanner.Target target) {
        if (string.IsNullOrEmpty(target.Quest)) {
            return;
        }

        var checks = new List<string>();
        if (QuestTemplateCollection.GetQuestByName(target.Quest) is { } quest && QuestLevelOf(quest) is > 0 and var questLevel) {
            var have = leader.Wizard?.MagicSchoolBehavior?.Level ?? 1;
            checks.Add(have >= questLevel
                ? $"my level {have} is fine for this level {questLevel} quest"
                : $"I am level {have}, the quest is level {questLevel}" + (target.Kind == UltimusPlanner.FIGHT ? ", so I watch my health closely" : ""));
        }

        var stats = leader.Wizard?.GameStats;
        if (stats is not null) {
            var most = Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints);
            checks.Add($"health {stats.m_currentHitpoints * 100 / most}%");
        }

        var before = RecallStep(target.Quest, target.Goal);
        if (before.Count > 0) {
            checks.Add($"last time here: {before[^1]}");
            Count("step memories read");
        }

        Think($"Before \"{target.What}\" I check: {string.Join("; ", checks)}.", "precheck|" + target.Key);
    }

    // ---------------------------------------------------------------------
    // Overnight watchdog
    // ---------------------------------------------------------------------

    private string _progressMark = "";
    private DateTime _progressAt = DateTime.UtcNow;
    private int _watchdogStage;
    // The watchdog's own last move (an UltimusFixes name), for the watchdog book when he gets going again.
    private string _watchdogMove = "";

    private void Watchdog(UltimusMember.Status leader) {
        var school = leader.Wizard?.MagicSchoolBehavior;
        var mark = $"{_seenGoals.Count}|{school?.Level}|{school?.ExperiencePoints}|{_runs.Count}";
        if (mark != _progressMark) {
            _progressMark = mark;
            _progressAt = DateTime.UtcNow;
            if (_watchdogStage > 0) {
                Note("Ultimus", "WATCHDOG: moving forward again.", UltimusLink.NOTABLE);
                // What got him going goes in the watchdog book, for every bot stuck by that spot later (BotWatchdogBook).
                var freedBy = _watchdogMove.Length > 0 ? _watchdogMove
                    : _openFlag.TryGetValue(0, out var open) ? open.Flag.Tried.LastOrDefault() ?? "" : "";
                BotShared.BotWatchdogBook.Freed(_seat.Name, freedBy);
            }

            _watchdogStage = 0;
            _watchdogMove = "";
            return;
        }

        if (_paused || CombatDuelComponent.IsInBattle(leader.GlobalId)) {
            _progressAt = DateTime.UtcNow - TimeSpan.FromSeconds(Math.Min((DateTime.UtcNow - _progressAt).TotalSeconds, 60));
            return;
        }

        var limit = TimeSpan.FromMinutes(Math.Max(5, UltimusPlaybook.Value("Watchdog.Minutes")));
        var idle = DateTime.UtcNow - _progressAt;
        var stage = (int) (idle.TotalMinutes / limit.TotalMinutes);
        var where = $"{UltimusText.Zone(leader.Zone)}, while {_doing}";

        // Two hours with nothing: he stops, so he does not spend the night going round the same spot, and Ahziael shows a red
        // note with what he was doing until Niduus resumes him.
        var pauseAfter = UltimusPlaybook.Value("Watchdog.PauseMinutes");
        if (pauseAfter > 0 && idle.TotalMinutes >= pauseAfter) {
            WatchdogStop(leader, idle, where);

            return;
        }

        if (stage <= _watchdogStage) {
            return;
        }

        _watchdogStage = stage;
        // Every alarm goes in the watchdog book all the bots read (BotWatchdogBook).
        BotShared.BotWatchdogBook.Note(_seat.Name, leader.Zone, leader.X, leader.Y, _currentQuest, _target?.What ?? _doing,
            BotShared.BotWatchdogBook.ALARM, idle.TotalMinutes);
        Issue("team", _currentQuest, $"WATCHDOG: no step done and no XP gained for {idle.TotalMinutes:0} minutes ({where}).",
            key: $"watchdog|{_progressMark}|{stage}", level: UltimusLink.CRITICAL);
        Count("watchdog alarms");
        if (stage >= 2) {
            Milestone("stuck", $"Ultimus is badly stuck: no step done and no XP gained for {idle.TotalMinutes:0} minutes in {where}.");
        }

        // Only the unstuck moves a player has (the Commons button, walking a new way); never a skip and never being moved.
        switch (stage) {
            case 1 when InDungeon(leader) && _team.Count > 0:
                // Inside a dungeon the Commons button throws the dungeon away: he walks well away inside it instead.
                Think("I have not moved my quest forward in a long time. I am in a dungeon, so I don't press the Commons button: " +
                      "I walk well away and search for a new way to my step in here.", "watchdog");
                OverlayQuestPath.Forget(_team[0].CharId);
                Aside(0, _team[0], 900f, 2500f, "searches the dungeon for a new way to his step");
                _watchdogMove = UltimusFixes.AWAY;
                break;
            case 1:
                Think("I have not moved my quest forward in a long time. I press the Commons button and find my way again from there.", "watchdog");
                _actors[0].Tell(new UltimusMember.Recall());
                _watchdogMove = UltimusFixes.START;
                break;
            case 2 when _team.Count > 0:
                Think("Still nothing. I forget the ways I tried, walk well away and search for a new way to my step.", "watchdog");
                OverlayQuestPath.Forget(_team[0].CharId);
                Aside(0, _team[0], 900f, 2500f, "searches for a new way to his step");
                _watchdogMove = UltimusFixes.AWAY;
                break;
            default:
                Think("Still nothing, and every unstuck move is used. I keep trying and wait for Niduus to look.", "watchdog");
                break;
        }
    }

    internal const string WATCHDOG_STOP_FILE = "watchdog-stop.txt";

    /// <summary>
    /// No step and no XP for Watchdog.PauseMinutes: he is paused (paused.txt, which Ahziael's Pause button also uses) and
    /// watchdog-stop.txt says where and what he was doing, for Ahziael's red note.
    /// </summary>
    private void WatchdogStop(UltimusMember.Status leader, TimeSpan idle, string where) {
        BotShared.BotWatchdogBook.Note(_seat.Name, leader.Zone, leader.X, leader.Y, _currentQuest, _target?.What ?? _doing,
            BotShared.BotWatchdogBook.STOP, idle.TotalMinutes);
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Stopped at {DateTime.Now:yyyy-MM-dd HH:mm}: no step done and no XP gained for {idle.TotalMinutes:0} minutes.");
        text.AppendLine(CultureInfo.InvariantCulture, $"Where: {where} at ({leader.X:0}, {leader.Y:0}).");
        text.AppendLine(CultureInfo.InvariantCulture, $"Quest: {(string.IsNullOrEmpty(_currentQuest) ? "none" : UltimusText.Title(_currentQuest))}");
        if (_target is { } target) {
            text.AppendLine(CultureInfo.InvariantCulture, $"Step: {target.What} ({target.Goal}) at ({target.X:0}, {target.Y:0}).");
        }

        if (!string.IsNullOrEmpty(_lastReasoning)) {
            text.AppendLine(CultureInfo.InvariantCulture, $"Last thought: {_lastReasoning}");
        }

        try {
            Directory.CreateDirectory(UltimusWire.Folder);
            File.WriteAllText(Path.Combine(UltimusWire.Folder, WATCHDOG_STOP_FILE), text.ToString());
            File.WriteAllText(Path.Combine(UltimusWire.Folder, UltimusWire.PAUSE_FILE), BotShared.WatchdogPause.Text(text.ToString().Split('\n')[0]));
        }
        catch (IOException e) {
            Logger.Warning("Ultimus: could not write the watchdog stop: {0}", Logger.Args(e.Message));
        }

        StuckStop($"{where} at ({leader.X:0}, {leader.Y:0})" + (_target is { } step ? $", on \"{UltimusText.Short(step.What, 70)}\"" : "") + ".");
        _paused = true;
        _pausedByWatchdog = true;
        _doing = "stopped by the watchdog (nothing done for a long time)";
        _watchdogStage = 0;
        _progressAt = DateTime.UtcNow;
        Note("Ultimus", $"WATCHDOG STOP: no step done and no XP gained for {idle.TotalMinutes:0} minutes ({where}). He is paused until " +
                        "Niduus resumes him in Ahziael.", UltimusLink.CRITICAL);
        Think("I have gone round for hours without moving my quest forward. I stop here and wait for Niduus to look.", "watchdog-stop");
        Milestone("stuck", $"Ultimus stopped himself: no step done and no XP gained for {idle.TotalMinutes:0} minutes in {where}.");
        for (var i = 0; i < _team.Count; i++) {
            StopWalking(i);
        }
    }

    // ---------------------------------------------------------------------
    // Progress (Ahziael's Ultimus tab)
    // ---------------------------------------------------------------------

    private const string PROGRESS_FILE = "progress.txt";
    private const string WORLDS_FILE = "worlds.json";
    private DateTime _nextProgress = DateTime.MinValue;

    internal sealed class WorldTime {
        public string World { get; set; } = "";
        public DateTime Started { get; set; }
        public DateTime? Finished { get; set; }
        public int LevelIn { get; set; }
        public int LevelOut { get; set; }
    }

    private List<WorldTime> _worlds;

    private List<WorldTime> Worlds() {
        if (_worlds is not null) {
            return _worlds;
        }

        try {
            var path = Path.Combine(UltimusWire.Folder, WORLDS_FILE);
            _worlds = File.Exists(path) ? JsonSerializer.Deserialize<List<WorldTime>>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not read {0}: {1}", Logger.Args(WORLDS_FILE, e.Message));
        }

        return _worlds ??= [];
    }

    /// <summary>A new story world begun (UltimusDirector.NoteWorld): the last one's time written down.</summary>
    private void WorldStarted(string world, int level) {
        var worlds = Worlds();
        if (worlds.LastOrDefault() is { Finished: null } last && !string.Equals(last.World, world, StringComparison.OrdinalIgnoreCase)) {
            last.Finished = DateTime.UtcNow;
            last.LevelOut = level;
        }

        if (worlds.LastOrDefault()?.World is not { } now || !string.Equals(now, world, StringComparison.OrdinalIgnoreCase)) {
            worlds.Add(new WorldTime { World = world, Started = DateTime.UtcNow, LevelIn = level });
        }

        try {
            File.WriteAllText(Path.Combine(UltimusWire.Folder, WORLDS_FILE), JsonSerializer.Serialize(worlds, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not write {0}: {1}", Logger.Args(WORLDS_FILE, e.Message));
        }
    }

    /// <summary>A new Ultimus (Ahziael's Restart): his world times start over.</summary>
    private void ForgetWorlds() {
        _worlds = [];
        try {
            File.Delete(Path.Combine(UltimusWire.Folder, WORLDS_FILE));
        }
        catch (IOException) {
            // Written again with the first world.
        }
    }

    private void WriteProgress(UltimusMember.Status leader) {
        if (DateTime.UtcNow < _nextProgress) {
            return;
        }

        _nextProgress = DateTime.UtcNow.AddSeconds(30);
        var school = leader.Wizard?.MagicSchoolBehavior;
        var text = new StringBuilder();
        text.AppendLine($"{_seat.Name.ToUpperInvariant()} PROGRESS ({DateTime.Now:dddd d MMMM yyyy, HH:mm})");
        text.AppendLine($"Level {school?.Level ?? 0}, in {UltimusText.Zone(leader.Zone)}; story world: {_storyWorld ?? "not started"}.");
        text.AppendLine($"Story: {StoryPlace(leader)}.");
        text.AppendLine($"Quest: {(_currentQuest is null ? "none" : UltimusText.Title(_currentQuest))}. Now: {_doing}.");
        text.AppendLine($"Mood: {UltimusMood.Now} ({UltimusMood.Why()}). Plays: {BotKnowledge.PartyOf(UltimusSeat.Current.Key)}.");
        text.AppendLine($"Last step done or XP gained: {Minutes((DateTime.UtcNow - _progressAt).TotalSeconds)} ago.");
        text.AppendLine($"Push mode: {(UltimusPlaybook.Value("Push.On") >= 0.5 ? "on (main story first, no side trips)" : "off")}.");
        text.AppendLine();
        text.AppendLine("WORLDS");
        foreach (var world in Worlds()) {
            var took = (world.Finished ?? DateTime.UtcNow) - world.Started;
            text.AppendLine($"  {world.World}: {(world.Finished is null ? "playing for" : "took")} {took.TotalHours:0.0} h, " +
                            $"level {world.LevelIn}{(world.Finished is null ? "" : $" to {world.LevelOut}")}");
        }

        text.AppendLine();
        text.AppendLine($"TODAY: {Summary()}");
        try {
            File.WriteAllText(Path.Combine(UltimusWire.Folder, PROGRESS_FILE), text.ToString());
        }
        catch (Exception e) {
            Logger.Debug("Ultimus: could not write {0}: {1}", Logger.Args(PROGRESS_FILE, e.Message));
        }
    }

}
