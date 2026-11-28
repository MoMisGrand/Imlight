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
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Game.BotPlayers;
using Imlight.CoreLib.Game.BotShared;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Zone.Components;

/// <summary>
/// Bot Players (Game/BotPlayers) in a battle. A bot stands on a players' circle as a wizard and counts as a player for everything (battle size included); its body answers
/// the battle's questions like a player's session would. A bot picks its card right after the real players before it (lower circles) on its side have picked theirs, and
/// picks again when any player on its side picks or changes their mind (BotTactics). A player can kick the bots out of their battle; after that no bot joins it again.
/// </summary>
internal sealed partial class DuelBots {

    // A player kicked a bot out of this battle: no bot joins it again.
    private bool _botsKicked;

    private static bool IsBot(CombatDuelSubCircle circle)
        => circle?.ParticipantObject is { } participant && BotIds.IsBotObject(participant.m_globalID.Full);

    /// <summary>
    /// Each round: how many enemies Ultimus, the Quest Team and Bot Players face in this fight (the most seen is kept), so
    /// their decks pack a hit on all enemies when their fights are often crowds (BotCards.CrowdShare).
    /// </summary>
    private void BotFightSizes() {
        if (D.IsPvPDuel) {
            return;
        }

        var circles = D.SubCircles.Where(c => c is { Occupied: true }).ToList();
        foreach (var me in circles.Where(c => c.ParticipantObject is not null && (IsBot(c) || UltimusRole(c) is not null || QuestTeamRole(c) is not null))) {
            BotCards.FightSeen(me.ParticipantObject.m_globalID.Full, D.Duel.m_duelID.Full, circles.Count(c => c.OccupiedTeam != me.OccupiedTeam));
        }
    }

    // Comes through BotDoor (DuelMessage).
    private void ReceiveBotJoinBattle(BotJoinBattle message) {
        string refusal = null;
        if (!D._isActive) {
            refusal = "the battle was over";
        }
        else if (D.IsPvPDuel) {
            refusal = "bots don't join PvP";
        }
        else if (_botsKicked) {
            refusal = "a player kicked a bot out of this battle";
        }
        else if (ScoutIn() is { } scout) {
            refusal = $"{scout} (a quest scout) is in it, and the scouts keep apart from other bots' fights";
        }

        if (refusal is null) {
            // Its deck made ready for these enemies before it sits down.
            BotCards.PrepareBot(message.BotObject.m_globalID.Full,
                BotCards.SituationOf(D.SubCircles.Where(c => c is { Occupied: true } && c.IsAiCreature)));
            D.AddParticipant(message.BotObject, message.BotActor);
            var circle = D.SubCircles.FirstOrDefault(c => c?.ParticipantObject?.m_globalID == message.BotObject.m_globalID);
            if (circle is null) {
                refusal = "no free circle";
            }
            else {
                // On its circle for every game in the area, as a real player who walked in.
                D.ZoneBroadcast(new GAME_5_PROTOCOL.MSG_SERVERTELEPORT {
                    LocationX = CombatDuelComponent.CompressTeleportCoordinate(circle.WorldPosition.X),
                    LocationY = CombatDuelComponent.CompressTeleportCoordinate(circle.WorldPosition.Y),
                    LocationZ = CombatDuelComponent.CompressTeleportCoordinate(circle.WorldPosition.Z),
                    Direction = (byte) System.Math.Round(circle.WorldRotation / (2 * System.Math.PI) * 250),
                    MobileID = message.BotObject.m_nMobileID,
                });
                Logger.Information("Duel {0} | Slot {1} | Bot {2} joined the battle.",
                    Logger.Args(D.Duel.m_duelID.Full, circle.SlotIndex, message.Name));
                message.BotActor.Tell(new BotSeated(circle.WorldPosition, circle.WorldRotation));
                ScheduleBotThink(TimeSpan.FromSeconds(1.5));

                return;
            }
        }

        Logger.Information("Duel {0} | Bot {1} did not join: {2}.", Logger.Args(D.Duel?.m_duelID.Full ?? D.SigilId, message.Name, refusal));
        message.BotActor.Tell(new BotNotSeated(refusal));
    }

    // Comes through BotDoor (DuelMessage).
    private void ReceiveBotKickFromBattle(BotKickFromBattle message) {
        if (!D._isActive) {
            return;
        }

        _botsKicked = true;
        var kicked = D.SubCircles.Where(c => c is { Occupied: true } && IsBot(c)
                                           && (message.BotGlobalId == 0 || c.ParticipantObject.m_globalID.Full == message.BotGlobalId)).ToList();
        foreach (var circle in kicked) {
            Logger.Information("Duel {0} | Slot {1} | {2} kicked bot {3} out of the battle; no bot joins it again.",
                Logger.Args(D.Duel.m_duelID.Full, circle.SlotIndex, message.By, circle.ParticipantObject.m_debugName));
            D.HandleFleeAction(circle, drainMana: false);
        }
    }

    // ---------------------------------------------------------------- the bots' turn

    private sealed record BotThink(int Round, bool Deadline);

    private const string BOT_THINK_KEY = "BotThink";
    private const string BOT_DEADLINE_KEY = "BotDeadline";

    // How long the bots wait for slow players before they pick anyway: this much before the planning ends.
    private const double BOT_DEADLINE_BEFORE_END = 6;

    // The enemy each bot hit last (bot slot -> enemy slot): it stays on it.
    private readonly Dictionary<int, int> _botTargets = [];

    // What each bot picked this round (slot -> card and target), so the same pick is not sent twice.
    private readonly Dictionary<int, string> _botPicks = [];
    private readonly HashSet<(int Round, int Slot)> _botDiscarded = [];
    private int _botDeadlineRound = -1;

    private IEnumerable<CombatDuelSubCircle> BotCircles
        => D.SubCircles.Where(c => c is { Occupied: true, AddedToDuel: true, IsAlive: true } && IsBot(c));

    private void BotsPlanningBegins() {
        _botPicks.Clear();
        if (D.IsPvPDuel || !D._awaitingCombatMoves || !BotCircles.Any()) {
            return;
        }

        foreach (var bot in BotCircles) {
            // A bot's deck never runs out, like a creature's: it is shuffled back together when it gets low.
            if (bot.AvailableSpells < 8) {
                bot.Reshuffle();
            }

        }

        // A first look a moment in (when no real player is on their side, that is when they pick), and a last call before
        // the planning ends for a player who never picks.
        ScheduleBotThink(TimeSpan.FromSeconds(1.5 + Random.Shared.NextDouble() * 2));
        D.BotTimer(BOT_DEADLINE_KEY, new BotThink(D.Duel.m_roundNum, true),
            TimeSpan.FromSeconds(Math.Max(3, D.PlanningSeconds - BOT_DEADLINE_BEFORE_END)));
    }

    // A real player picked a card (or changed their mind): the bots on their side look again shortly.
    private void BotsNoticeMove(CombatDuelSubCircle caster) {
        if (caster is null || !caster.IsHumanPlayer || IsBot(caster) || D.IsPvPDuel || !D.PlanningMayEnd
            || !BotCircles.Any(b => b.OccupiedTeam == caster.OccupiedTeam)) {
            return;
        }

        ScheduleBotThink(TimeSpan.FromSeconds(0.5 + Random.Shared.NextDouble() * 0.6));
    }

    private void ScheduleBotThink(TimeSpan after) {
        if (D._isActive && D.Duel is not null) {
            D.BotTimer(BOT_THINK_KEY, new BotThink(D.Duel.m_roundNum, false), after);
        }
    }

    // Comes through BotDoor (DuelMessage).
    private void ReceiveBotThink(BotThink message) {
        if (!D._isActive || !D._awaitingCombatMoves || D.IsPvPDuel || D.Duel.m_roundNum != message.Round || !D.PlanningMayEnd) {
            return;
        }

        if (message.Deadline) {
            _botDeadlineRound = message.Round;
        }

        var circles = D.ActiveSubCircles.ToList();
        foreach (var bot in BotCircles.OrderBy(c => c.SlotIndex).ToList()) {
            // It waits for the real players before it on its side (lower circles), until the last call; players after it
            // it adapts to when they pick.
            var waiting = circles.Any(c => c.OccupiedTeam == bot.OccupiedTeam && c.SlotIndex < bot.SlotIndex && c.IsHumanPlayer
                                           && c.IsAlive && c.AddedToDuel && !IsBot(c) && D.CombatResolver.GetQueuedAction(c) is null);
            if (waiting && _botDeadlineRound != message.Round) {
                continue;
            }

            // The Power Orb turned toward the school pips its hand needs, as a player clicks it (BotPips).
            if (BotPips.Turn(bot) is not null) {
                D.SendCombatPips();
            }

            BotTactics.Choice choice;
            try {
                choice = BotTactics.Decide(bot, circles, D.CombatResolver, _botTargets.GetValueOrDefault(bot.SlotIndex, -1), IsBot);
            }
            catch (Exception e) {
                Logger.Warning("Duel {0} | Slot {1} | Bot could not decide: {2}", Logger.Args(D.Duel.m_duelID.Full, bot.SlotIndex, e.Message));
                choice = new(BotTactics.Move.Pass, 0, -1, "could not decide");
            }

            var pick = $"{choice.Move}:{choice.Card}:{choice.Target}";
            if (_botPicks.TryGetValue(bot.SlotIndex, out var before) && before == pick) {
                // The same pick: at the last call, a click that never landed is made again.
                if (message.Deadline && D.CombatResolver.GetQueuedAction(bot) is null) {
                    PlayBotClicks(bot, [ToBattleMove(choice)], choice, false, quick: true);
                }

                continue;
            }

            var changed = before is not null;
            _botPicks[bot.SlotIndex] = pick;
            if (choice.TargetSlotKept >= 0) {
                _botTargets[bot.SlotIndex] = choice.TargetSlotKept;
            }

            // As a person clicks: once a round the cards it won't play are discarded first, one click each, then the
            // pick, each after a person's moment (Game/BotShared/BotBattle).
            var moves = new List<BotBattle.Move>();
            if (_botDiscarded.Add((D.Duel.m_roundNum, bot.SlotIndex))) {
                var style = BotGear.StyleOf(RewrittenAI.SchoolOf(bot) ?? "");
                foreach (var index in BotCards.Discards(bot, circles, style)) {
                    if (!(choice.Move == BotTactics.Move.Cast && index == choice.Card)) {
                        moves.Add(BotBattle.Move.Discard(index, "won't play it"));
                    }
                }
            }

            moves.Add(ToBattleMove(choice));
            PlayBotClicks(bot, moves, choice, changed, quick: message.Deadline);
        }
    }

    // A bot's click, made later: dropped when the round moved on or the bot picked again since.
    private sealed record BotClick(int Round, int Slot, int Generation, BotBattle.Move Move);

    private readonly Dictionary<int, int> _botClickGeneration = [];

    private static BotBattle.Move ToBattleMove(BotTactics.Choice choice) => choice.Move switch {
        BotTactics.Move.Cast => BotBattle.Move.Cast(choice.Card, choice.Target, choice.Why),
        BotTactics.Move.Flee => BotBattle.Move.Flee(choice.Why),
        _ => BotBattle.Move.Pass(choice.Why),
    };

    private void PlayBotClicks(CombatDuelSubCircle bot, List<BotBattle.Move> moves, BotTactics.Choice choice, bool changed, bool quick) {
        PlayBotChoice(bot, choice, changed);
        var generation = _botClickGeneration.GetValueOrDefault(bot.SlotIndex) + 1;
        _botClickGeneration[bot.SlotIndex] = generation;
        var left = D.PlanningSeconds - (DateTime.UtcNow - D._planningStartedAt).TotalSeconds;
        // A change of mind is quicker than the first look: the hand is already read.
        var clicks = quick || changed ? BotBattle.Timed(moves, 0, Math.Min(left, 3)) : BotBattle.Timed(moves, bot.GetCurrentHand().m_spellList.Count, left);
        for (var i = 0; i < clicks.Count; i++) {
            D.BotTimer($"BotClick:{bot.SlotIndex}:{generation}:{i}",
                new BotClick(D.Duel.m_roundNum, bot.SlotIndex, generation, clicks[i].Move), TimeSpan.FromSeconds(Math.Max(0.1, clicks[i].AfterSeconds)));
        }
    }

    // Comes through BotDoor (DuelMessage).
    private void ReceiveBotClick(BotClick message) {
        if (!D._isActive || !D._awaitingCombatMoves || D.Duel is null || D.Duel.m_roundNum != message.Round || !D.PlanningMayEnd
            || _botClickGeneration.GetValueOrDefault(message.Slot) != message.Generation) {
            return;
        }

        var bot = BotCircles.FirstOrDefault(c => c.SlotIndex == message.Slot);
        if (bot?.ParticipantActor is not { } actor) {
            return;
        }

        // The same message the battle gets from a person's game; it also ends the planning once everyone has picked.
        D.ReceiveCombatMove(BotBattle.ToBattleMessage(message.Move, actor));
    }

    private void PlayBotChoice(CombatDuelSubCircle bot, BotTactics.Choice choice, bool changed) {
        var who = BotBodies.All.FirstOrDefault(o => o.GlobalId == bot.ParticipantObject.m_globalID.Full);
        var name = who?.Name ?? $"slot {bot.SlotIndex}";
        Logger.Information("Duel {0} | Round {1} | Slot {2} | Bot {3} {4}{5}.",
            Logger.Args(D.Duel.m_duelID.Full, D.Duel.m_roundNum, bot.SlotIndex, name, changed ? "changes its pick: " : "", choice.Why));
        if (who is not null) {
            BotLink.Note(who.Id, name, changed ? "changes its pick" : "round " + D.Duel.m_roundNum, choice.Why);
        }

    }

}
