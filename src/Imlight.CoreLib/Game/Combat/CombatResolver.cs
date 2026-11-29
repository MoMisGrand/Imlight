/*
 * Imlight
 * Copyright (C) 2025 Revive101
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
 *
 * ========================================================================
 * COMBAT ACTION RESOLUTION SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Serves as the entry point for resolving all combat actions, coordinating
 * the sequence of spells cast during a round and implementing the core
 * mathematical resolution of combat effects.
 * 
 * USAGE EXAMPLE:
 * var resolver = new CombatResolver(duel, subCircles);
 * resolver.Reset();
 * resolver.AddCombatMove(CombatMoveType.Attack, caster, target, spell);
 * float cinematicTime = resolver.ApplyQueuedCombatActions(out combatActionListObj);
 * 
 * NOTE:
 * This system works in conjunction with several specialized combat classes:
 * 
 * - CombatDuelComponent:    Orchestrates the overall duel, manages participants and phases
 * - CombatResolver:         Processes and resolves combat actions during the execution phase
 * - CombatDuelSubCircle:    Handles individual participant state and position
 * - CombatActionResolver:   Processes queued actions and resolves target selection
 * - CombatEffectApplicator: Applies spell effects with proper modifications
 * - CombatCharms:           Manages offensive modifiers that affect outgoing damage/healing
 * - CombatWards:            Handles defensive modifiers that affect incoming damage
 * - CombatDeck:             Controls spell deck management, drawing and discarding
 * - CombatEffectStack:      Tracks random/variable effect selection using bit-packing
 * 
 * The resolver determines hit/fizzle mechanics, processes spell accuracy,
 * manages the execution order, and coordinates timing of animations.
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/14/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imlight.CoreLib.Game.Spells;
using Imlight.Common;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Cryptography;

namespace Imlight.CoreLib.Game.Combat;

public class QueuedCombatAction {
    
    public CombatDuelSubCircle SpellCaster;
    public CombatDuelSubCircle SelectedTarget;
    // The enemies a wizard clicked for a pick-your-enemies card (kMultiTargetEnemy), or null for anyone else.
    public List<CombatDuelSubCircle> PickedTargets;
    // The picks were chosen for a "select your targets" spell (by a monster's AI or a cheat's Pick, MultiPicks.cs), so a
    // spell on several teammates (kMultiTargetFriendly) goes on the picked ones too, not on the whole team.
    public bool PicksChosen;
    // The card the game is told was cast when it is not the card played (a divide card cast as its pick-your-enemies
    // card, DivideCards). The card played stays in Spell, so it leaves the hand as usual.
    public uint ShownTemplateId;
    public Spell Spell;
    public SpellTemplate SpellTemplate;
    // A boss cheat with an Interrupt step went off before it: the spell fizzles (CombatResolver.BossCheats.cs).
    public bool Interrupted;
    // Confusion sent the spell to a random target (CombatResolver.MindEffects.cs); the game is told so.
    public bool Confused;
    // A cheat's FreeCast with OnTarget: the spell's effects on its caster (kSelf) go on SelectedTarget instead.
    public bool SelfOnTarget;
    
}

/// <summary>
/// Processes and resolves combat actions during the execution phase of a duel round.
/// </summary>
/// <remarks>
/// Responsible for determining the order of combat actions, handling fizzles, and coordinating 
/// the effects of spells on targets. Manages the flow of a combat turn by processing queued 
/// actions and calculating cinematic timing for visual feedback.
/// </remarks>
public partial class CombatResolver(Duel duel, CombatDuelSubCircle[] actorSubCircles) {
    
    private const int SPELL_FIZZLE_TIME = 4;

    // [Battle] ManaOnFizzle: a fizzled spell still costs its mana.
    // [Battle] FullPipConserve: a power pip only half used on a spell always comes back as a normal pip.
    private static bool s_fullPipConserve => ConfigurationManager.GetValue("Battle.FullPipConserve", false);

    private static bool s_manaOnFizzle => ConfigurationManager.GetValue("Battle.ManaOnFizzle", false);
    // How long the round waits for each animation. [Battle] FastAnimationTiming (on by default) uses the times measured
    // in Niduus's game log of 2026-10-22; off, the round waits the old, longer times (if the new ones ever cut a spell short).
    // Measured over 37 rounds: a pass is over in about 0.35 s, 0.5 s with the turn change (the next caster starts while it
    // still plays; 1 s each was waited), and a defeat takes 1 to 1.7 s. The casting animation itself takes 3.75 s, but
    // its 5 s also covers the moments between turns the estimate does not count, so it stays.
    internal static bool FastAnimationTiming => ConfigurationManager.GetValue("Battle.FastAnimationTiming", true);
    // Each can be changed on the app's Game Rules > Animations tab (AnimationTimes.cs), with no restart.
    private static float SPELL_PASS_TIME => AnimationTimes.General(AnimationTimes.PASS, FastAnimationTiming ? 0.5f : 1.0f);
    private static float SPELL_CAST_TIME => AnimationTimes.General(AnimationTimes.CASTING, 5.0f);
    // The most the round waits for a .c1s/.c2s/.cfs/.cls spell, whose casting animation the game skips.
    private static float SkipCastSeconds => Math.Max(0.5f, Imlight.Common.ConfigurationManager.GetValue("Battle.SkipCastSeconds", 2f));
    private static float HANGING_EFFECT_CONSUME_TIME => AnimationTimes.General(AnimationTimes.CHARM, 1.0f);
    private static float OVER_TIME_ACTIVATION_TIME => AnimationTimes.General(AnimationTimes.OVER_TIME, 2.0f);
    private static float DEATH_ANIMATION_TIME => AnimationTimes.General(AnimationTimes.DEFEAT, FastAnimationTiming ? 1.5f : 2.0f);

    private readonly Duel _duel = duel;

    private readonly CombatDuelSubCircle[] _subCircles = actorSubCircles;
    private CombatDuelSubCircle[] ActiveSubCircles => [.. _subCircles.Where(x => x.Occupied)];
    private List<QueuedCombatAction> _queuedCombatActions;

    // Daybreaker and Nightbringer: the spell is paid for (pips, card, fizzle check) when played, then casts on
    // the caster's next turn, at its start (Daybreaker) or its end (Nightbringer), even if they are stunned.
    // Free is a spell from .daybreaker or .nightbringer: no card was played, and its target is picked when it casts.
    // Target is the command's me / p1-p4 (circles of the caster's side) / e1-e4 (the other side's) / all, or null to
    // pick one.
    // When is 'f' for .cf (first in the round, before anyone acts) or 'l' for .cl (last, after everyone), else 'n':
    // around the caster's own card.
    // Announcement is a .ca line chained into the queue (`.c1 Fire Cat, ca 1`): it casts nothing and shows before the
    // queue's next spell.
    private sealed record DelayedCast(QueuedCombatAction Action, bool AtStart, int Round, bool Free = false, string Target = null,
                                      bool SkipCast = false, char When = 'n', string Announcement = null, bool OnTarget = false,
                                      bool Cheat = false, string Tag = null, bool Pet = false);
    private readonly List<DelayedCast> _delayedCasts = [];

    /// <summary>
    /// The team that plans and acts now. When set, the other team queues no moves and is not made to pass. When
    /// <c>null</c>, every team acts in the same round.
    /// </summary>
    internal CombatTeam? ActingTeam { get; set; }

    public void Reset() =>
        _queuedCombatActions = [];

    /// <summary>
    /// This round's spells by name, with the seconds each was given (the last cast of a name counts). The duel reads the
    /// game's log to see when the round's last spell started, and gives it this long (GameLogWatch.cs).
    /// </summary>
    internal Dictionary<string, float> SpellSeconds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Applies queued combat actions to the duel, processing each action in order.
    /// </summary>
    /// <param name="combatActionListObj">The object that will hold the list of combat actions.</param>
    /// <returns>The total cinematic time for the actions applied.</returns>
    public float ApplyQueuedCombatActions(out CombatActionListObj combatActionListObj) {
        Logger.Debug("Duel {0} | Applying combat actions..", 
            Logger.Args(_duel.m_duelID.Full, _duel.m_roundNum));

        combatActionListObj = new CombatActionListObj { m_actionList = [] };
        SpellSeconds.Clear();

        // Some subcircles may not have queued actions. Ensure they do by adding a pass action.
        AddCasterPassActionIfNeeded();
        SortQueuedActions();

        StartHealthBeats();
        var cinematicTime = ProcessQueuedActions(combatActionListObj);
        var announced = ShowAnnouncements(combatActionListObj);
        cinematicTime += announced;
        TimeHealthBeats(announced, instant: cinematicTime <= 0 || _subCircles[0]._duelActor.CheatInstantCinematics);
        ApplyCastLooks(combatActionListObj);

        return cinematicTime;
    }

    /// <summary>
    /// A wizard's health globe (the orb at the bottom left) at a moment of the round's animations. The game only moves
    /// the globe on a health message, so it showed the health from the start of the round until the next round's
    /// combat health. The duel sends each one as MSG_UPDATEHEALTH when its step of the round has played.
    /// </summary>
    internal readonly record struct HealthBeat(float Seconds, CombatDuelSubCircle Circle, int Health);

    /// <summary>This round's health globe changes, in the order they play.</summary>
    internal readonly List<HealthBeat> HealthBeats = [];

    // The health each wizard's globe was last given this round.
    private readonly Dictionary<CombatDuelSubCircle, int> _beatHealth = [];

    // Wizards whose globe shows their real health. A PvP duel only changes its copy (IsSandboxed).
    private IEnumerable<CombatDuelSubCircle> GlobeCircles()
        => _subCircles.Where(c => c is { Occupied: true, AddedToDuel: true, _wizard: not null, FightsWithCopy: false }
            && c.ParticipantGameStats is not null);

    private void StartHealthBeats() {
        HealthBeats.Clear();
        _beatHealth.Clear();
        foreach (var circle in GlobeCircles()) {
            _beatHealth[circle] = circle.ParticipantGameStats.m_currentHitpoints;
        }
    }

    /// <summary>
    /// Notes the health of every wizard whose health changed in the step that just ended; their globe gets it once
    /// <paramref name="seconds"/> of the round have played (the end of that step's animation).
    /// </summary>
    private void NoteHealthBeat(float seconds) {
        foreach (var circle in GlobeCircles()) {
            var health = Math.Max(0, circle.ParticipantGameStats.m_currentHitpoints);
            if (_beatHealth.TryGetValue(circle, out var was) && was == health) {
                continue;
            }

            _beatHealth[circle] = health;
            HealthBeats.Add(new HealthBeat(seconds, circle, health));
        }
    }

    // The .ca lines play before the first spell, so every change comes that much later. With no cinematics they all
    // go at once, and only each wizard's last health.
    private void TimeHealthBeats(float announced, bool instant) {
        if (instant) {
            var last = HealthBeats.GroupBy(b => b.Circle).Select(g => g.Last() with { Seconds = 0 }).ToList();
            HealthBeats.Clear();
            HealthBeats.AddRange(last);

            return;
        }

        for (var i = 0; i < HealthBeats.Count; i++) {
            HealthBeats[i] = HealthBeats[i] with { Seconds = HealthBeats[i].Seconds + announced };
        }
    }

    /// <summary>
    /// Cast none: a wizard's spell actions (not their pet's) skip the casting animation. (A school's animation can't
    /// be shown: the game draws the casting sign from its own copy of the spell)
    /// </summary>
    private void ApplyCastLooks(CombatActionListObj combatActionList) {
        foreach (var action in combatActionList.m_actionList) {
            if (action.m_spell is null || action.m_petCast || action.m_petCasted) {
                continue;
            }

            var caster = _subCircles.FirstOrDefault(c => c is not null && c.SlotIndex == action.m_spellCaster);
            if (caster is null || !caster.IsHumanPlayer || caster.ParticipantObject is null
                || !CastLook.TryGet(caster.ParticipantObject.m_globalID.Full, out var school)) {
                continue;
            }

            if (school == 0) {
                action.m_showCast = false;
            }
        }
    }

    // Ca: lines shown like a boss's cheat, in the "Gained Power Pip" spot, as the round plays.
    private readonly List<(string Text, int Slot)> _announcements = [];

    /// <param name="text">The locale key to show.</param>
    /// <param name="slot">The circle of the player who typed it; the text shows over them.</param>
    internal void AddAnnouncement(string text, int slot) => _announcements.Add((text, slot));

    /// <summary>
    /// Shows the waiting.ca lines before the round's first spell. The game plays an action carrying a message
    /// (CombatAction.m_stringKeyMessage, the text boss cheats show) as an announcement and does not cast its spell,
    /// so each line goes on its own copy of that action.
    /// </summary>
    /// <returns>The seconds the lines add to the round.</returns>
    private float ShowAnnouncements(CombatActionListObj combatActionList) {
        var index = combatActionList.m_actionList.FindIndex(a => a.m_spell is not null);
        if (index < 0 || _announcements.Count == 0) {
            return 0;
        }

        // The text shows over the action's caster, so each copy is cast by whoever typed.ca; it showed over the
        // enemy whose spell came first. Their own spell is the copy when they have one.
        var spellAction = combatActionList.m_actionList[index];
        var lines = _announcements.Select(a => (combatActionList.m_actionList
                .FirstOrDefault(x => x.m_spell is not null && x.m_spellCaster == a.Slot) ?? spellAction) with {
            m_spellCaster = a.Slot,
            m_stringKeyMessage = a.Text,
            m_showCast = false,
        }).ToList();
        combatActionList.m_actionList.InsertRange(index, lines);
        Logger.Information("Duel {0} | Round {1} | .ca shows {2} before slot {3}'s spell.",
            Logger.Args(_duel.m_duelID.Full, _duel.m_roundNum, string.Join(", ", _announcements.Select(a => $"\"{a.Text}\" over slot {a.Slot}")),
                spellAction.m_spellCaster));
        var seconds = lines.Count * ANNOUNCEMENT_SECONDS;
        _announcements.Clear();

        return seconds;
    }

    /// <summary>
    /// Puts .ca lines at <paramref name="index"/>, each on its own copy of a spell action, cast by the player who
    /// typed them so the text shows over them.
    /// </summary>
    /// <returns>The seconds the lines add to the round.</returns>
    private float InsertAnnouncements(CombatActionListObj combatActionList, int index, CombatAction source, List<string> texts, int slot) {
        combatActionList.m_actionList.InsertRange(index, texts.Select(text => source with {
            m_spellCaster = slot,
            m_stringKeyMessage = text,
            m_showCast = false,
        }));
        Logger.Information("Duel {0} | Round {1} | queued .ca shows {2} over slot {3}.",
            Logger.Args(_duel.m_duelID.Full, _duel.m_roundNum, string.Join(", ", texts.Select(t => $"\"{t}\"")), slot));

        return texts.Count * ANNOUNCEMENT_SECONDS;
    }

    // How much an announcement adds to the round. The game shows it over the boss while the spell next to it plays:
    // in Niduus's log of 2026-10-22 the spell after one started straight away (Mega Taunt and its line were over in
    // 2.0 s, which waited 4 s; Minotaur Death Sun and Polymorph - Dragon NA started 0.1 s after the turn before them).
    // [Battle] FastAnimationTiming off keeps the old 2 s.
    private static float ANNOUNCEMENT_SECONDS => AnimationTimes.General(AnimationTimes.ANNOUNCEMENT, FastAnimationTiming ? 0.5f : 2.0f);

    /// <summary>
    /// The waits that are not one spell's animation, as the app's Animations tab lists them: the tab's name, the time
    /// with [Battle] FastAnimationTiming on and off, and what it is for.
    /// </summary>
    internal static List<AnimationTimes.Normal> GeneralTimes() => [
        new(AnimationTimes.CASTING, 5.0f, 5.0f, "A spell's casting animation, when its animation has no Casting stage of its own. It also covers the moment between turns."),
        new(AnimationTimes.PASS, 0.5f, 1.0f, "A pass, a fizzle, or a spell not worth casting."),
        new(AnimationTimes.DEFEAT, 1.5f, 2.0f, "A wizard or creature defeated by a damage over time at the start of its turn (one defeated by a spell is in that spell's own time)."),
        new(AnimationTimes.ANNOUNCEMENT, 0.5f, 2.0f, "Each line a boss says, or an announcement over the battle."),
        new(AnimationTimes.CHARM, 1.0f, 1.0f, "Each charm, ward, trap or shield used up, or taken off, by a spell."),
        new(AnimationTimes.OVER_TIME, 2.0f, 2.0f, "Each damage over time, heal over time or delayed bomb going off at the start of a turn."),
    ];

    /// <summary>
    /// Adds a combat move to the queue for processing.
    /// </summary>
    /// <param name="type">The type of combat move (e.g., Attack, ChangeMind).</param>
    /// <param name="caster">The caster of the spell.</param>
    /// <param name="target">The target of the spell.</param>
    /// <param name="spell">The spell being cast.</param>
    public void AddCombatMove(CombatMoveType type,
                              CombatDuelSubCircle caster,
                              CombatDuelSubCircle target,
                              Spell spell,
                              List<CombatDuelSubCircle> picked = null) {
        if (!IsActing(caster)) {
            Logger.Debug("Duel {0} | Slot {1} | Move dropped, the other team is acting.",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex));

            return;
        }

        // If this spell is already queued by the same caster, remove all of their queued actions.
        _queuedCombatActions.RemoveAll(x => x.SpellCaster == caster);

        if (type == CombatMoveType.ChangeMind) {
            // We can immediately return here. Anytime a caster doesn't have a queued action, they will pass their turn.
            return;
        }

        // Get the spell template.
        SpellTemplate spellTemplate = null;
        uint shownAs = 0;
        if (spell is not null) {
            spellTemplate = (SpellTemplate) CoreObjectFactory.GetCoreTemplate(spell.m_templateID);

            if (spellTemplate is null) {
                Logger.Error("Duel {0} | Slot {1} | Spell template {2} not found",
                    Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, spell.m_templateID));
                return;
            }

            // A Blood Moon card casts as itself (its own numbers and effects) while the game shows the card it looks like.
            if (CustomCards.TemplateFor(spell) is { } custom) {
                spellTemplate = custom;
            }

            // An enchanted card casts with the enchantment's changes.
            if (spell.m_enchantment != 0 && CoreObjectFactory.GetCoreTemplate(spell.m_enchantment) is SpellTemplate enchantment) {
                spellTemplate = CombatEnchantments.Apply(spellTemplate, enchantment, out _);
            }

            // A legacy divide card casts as its pick-your-enemies version, for the server and the game alike.
            if (caster.IsHumanPlayer && DivideCards.PickVersion(spell.m_templateID) is var (pickId, pickTemplate)) {
                Logger.Information("Duel {0} | Slot {1} | Divide card {2} ({3}) casts as {4} ({5}).",
                    Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, spell.m_templateID, (string) spellTemplate.m_name, pickId,
                        (string) pickTemplate.m_name));
                spellTemplate = pickTemplate;
                shownAs = pickId;
            }
        }

        target = KeepCreatureAttackOnEnemies(caster, target, spellTemplate);

        var queuedAction = new QueuedCombatAction {
            SpellCaster = caster,
            Spell = type == CombatMoveType.Attack ? spell : null,
            SpellTemplate = spellTemplate,
            SelectedTarget = target,
            PickedTargets = picked,
            PicksChosen = picked is not null && !caster.IsHumanPlayer,
            ShownTemplateId = shownAs,
        };
        _queuedCombatActions.Add(queuedAction);

        LogQueuedCombatAction(type, caster, target, spell, picked);
    }

    /// <summary>
    /// Checks if all participants have enqueued actions.
    /// </summary>
    /// <returns>True if all participants have enqueued actions, false otherwise.</returns>
    public bool HaveAllParticipantsEnqueuedActions() {
        // Every circle that still has to move must have a move of its own. Counting is not enough: a move
        // from a circle that is not expected (a dead player's client still passes) would stand in for
        // someone else's and end the round early, as if they had passed too.
        return _subCircles
            .Where(circle => circle.AddedToDuel && circle.IsAlive && IsActing(circle))
            .All(circle => _queuedCombatActions.Any(action => action.SpellCaster == circle));
    }

    /// <summary>The move a given caster has queued this round, or null if none. Used to re-broadcast a
    /// summoned minion's AI-chosen move at planning-phase start so the client telegraphs it.</summary>
    public QueuedCombatAction GetQueuedAction(CombatDuelSubCircle caster)
        => _queuedCombatActions.FirstOrDefault(a => a.SpellCaster == caster);

    /// <summary>Forgets the move a circle queued this round (a minion dismissed in planning).</summary>
    internal void DropQueuedAction(CombatDuelSubCircle caster)
        => _queuedCombatActions.RemoveAll(action => action.SpellCaster == caster);

    private bool IsActing(CombatDuelSubCircle circle)
        => ActingTeam is null || circle.OccupiedTeam == ActingTeam;

    private void AddCasterPassActionIfNeeded() {
        var castersWithoutActions = ActiveSubCircles
            .Where(subCircle => subCircle.AddedToDuel && subCircle.IsAlive && IsActing(subCircle))
            .Except(_queuedCombatActions.Select(action => action.SpellCaster))
            .ToList();

        foreach (var subCircle in castersWithoutActions) {
            var queuedAction = new QueuedCombatAction {
                SpellCaster = subCircle,
                SelectedTarget = null,
                Spell = null
            };
            _queuedCombatActions.Add(queuedAction);
        }
    }

    private void SortQueuedActions() => _queuedCombatActions.Sort((a, b) => {
        var aSlot = a.SpellCaster.SlotIndex;
        var bSlot = b.SpellCaster.SlotIndex;

        var aTeam = (int) a.SpellCaster.OccupiedTeam;
        var bTeam = (int) b.SpellCaster.OccupiedTeam;

        // Check if both actions belong to the same team
        if (aTeam == bTeam) {
            // Within the same team, sort by slot index (ascending)
            return aSlot.CompareTo(bSlot);
        }
        else {
            // Teams are different, prioritize team who acts first
            if (aTeam == _duel.m_firstTeamToAct) {
                return -1; // Team a acts first
            }
            else if (bTeam == _duel.m_firstTeamToAct) {
                return 1; // Team b acts first
            }
            else {
                return 0; // This should not happen.
            }
        }
    });

    private float ProcessQueuedActions(CombatActionListObj combatActionList) {
        var cinematicTime = 0.0f;
        var instantCinematics = _subCircles[0]._duelActor.CheatInstantCinematics;

        _petCastsThisRound.Clear();
        PetCastCards.Clear();
        // A form taken last round right after an afterlife, shown now (CombatResolver.Afterlife.cs).
        cinematicTime += ReplayPolymorphs(combatActionList, cinematicTime);
        // Boss cheats for the start of the round (BossCheats.cs).
        var firstTeam = _duel.m_firstTeamToAct;
        cinematicTime += BossCheatsAtRoundStart(combatActionList, cinematicTime);
        NoteHealthBeat(cinematicTime);
        // Cf: the queue casts before anyone's turn, then the round goes on. It goes after the round's starting cheats.
        cinematicTime += CastEveryonesDelayed('f', combatActionList, cinematicTime);
        // A boss those casts defeated comes back if an afterlife waits on it, and its defeat and health cheats answer.
        ProcessAfterlives();
        try {
            cinematicTime += BossDefeatCheats(null, [], combatActionList, cinematicTime);
            cinematicTime += BossHealthCheats(combatActionList, cinematicTime);
        }
        catch (Exception e) {
            Logger.Error("Duel {0} | Boss cheats after the first casts failed: {1}", Logger.Args(_duel.m_duelID.Full, e));
        }
        // A raid's sigil spells cast on its battles (CombatResolver.Raids.cs).
        cinematicTime += RaidSigilSpells(combatActionList, cinematicTime);
        // A turn order cheat at the start of the round (When the battle starts: we go first) counts this round, as no
        // one has moved yet.
        if (_duel.m_firstTeamToAct != firstTeam) {
            SortQueuedActions();
        }

        ProcessAfterlives();
        NoteHealthBeat(cinematicTime);
        foreach (var action in _queuedCombatActions) {
            cinematicTime += WithPetMayCasts(() => CastDelayed(action.SpellCaster, atStart: true, combatActionList, cinematicTime),
                combatActionList, cinematicTime);
            NoteHealthBeat(cinematicTime);
            // A spell on a whole side whose picked wizard or creature is gone goes on someone still standing there.
            RetargetGroupSpell(action);
            // A shield, blade or heal for one teammate never lands on the other side.
            KeepFriendlySpellOnOwnSide(action);
            // A boss cheat that interrupts goes off before the spell it answers.
            cinematicTime += BossCheatsBefore(action, combatActionList, cinematicTime);
            NoteHealthBeat(cinematicTime);
            // A beguiled caster fights for the other side, and a confused one may hit anyone (CombatResolver.MindEffects.cs).
            AimMindAffected(action);
            // What everyone has on before the move, for cheats that answer an effect being taken off.
            NoteEffectsBeforeMove();
            var before = combatActionList.m_actionList.Count;
            // A creature's move in a battle a server-run wizard is in: learned for the bots' shared brain (BotKnowledge).
            var bots = BotDoor.Side;
            var watched = bots?.BeforeMove(action, ActiveSubCircles);
            cinematicTime += WithPetMayCasts(() => ProcessQueuedAction(action, combatActionList, cinematicTime),
                combatActionList, cinematicTime);
            bots?.AfterMove(action, watched, _duel.m_duelID.Full, _duel.m_roundNum);
            // An Extract spell on that move takes Animus (CombatResolver.Monstrology.cs), before any afterlife brings a monster back.
            NoteExtractions(action, before, combatActionList);
            // A participant defeated by that move comes back if an afterlife waits on them (CombatResolver.Afterlife.cs).
            ProcessAfterlives();
            NoteHealthBeat(cinematicTime);
            // A boss answers the move that was just made (a player's cast or pass, or its health falling).
            cinematicTime += BossCheatsAfter(action.SpellCaster, before, combatActionList, cinematicTime);
            NoteHealthBeat(cinematicTime);
            cinematicTime += WithPetMayCasts(() => CastDelayed(action.SpellCaster, atStart: false, combatActionList, cinematicTime),
                combatActionList, cinematicTime);
            NoteHealthBeat(cinematicTime);
            // A beguile or confusion counts down a round on the participant's own turn.
            CountDownMindEffects(action.SpellCaster);
        }
        // Any Intercept share a cast left waiting lands now (CombatEffectApplicator.FlushIntercepts).
        CombatEffectApplicator.FlushIntercepts();
        // Spied counts down at the end of every round.
        CountDownSpied();
        // Shadow pacts are fed or not, creatures step in and backlash strikes (CombatResolver.ShadowMagic.cs); their
        // casts go in the round's last queue below.
        cinematicTime += TickShadowPacts();
        // Boss cheats for the end of the round, after everyone's move.
        cinematicTime += BossCheatsAtRoundEnd(combatActionList, cinematicTime);
        NoteHealthBeat(cinematicTime);
        // .cl (was .c1 l / .c2 l): the queue casts after everyone's turn, then the round ends.
        cinematicTime += CastEveryonesDelayed('l', combatActionList, cinematicTime);
        // Malistaire went invisible: a participant defeated by a round-end cheat or a last (.cl) cast was never given
        // its afterlife, so the round's end took him out of the battle (MSG_COMBATDEATH and MSG_COMBATREMOVE) while
        // the game, which works out the afterlife itself, still had him standing there.
        ProcessAfterlives();
        NoteHealthBeat(cinematicTime);

        return instantCinematics ? 0 : cinematicTime;
    }

    // Casts every caster's f (first) or l (last) queue, c1 before c2 for each caster.
    private float CastEveryonesDelayed(char when, CombatActionListObj combatActionList, float cinematicTimeSoFar) {
        var cinematicTime = 0.0f;
        var casters = _delayedCasts.Where(d => d.When == when && d.Round < _duel.m_roundNum)
            .Select(d => d.Action.SpellCaster).Distinct().ToList();
        foreach (var caster in casters) {
            foreach (var atStart in new[] { true, false }) {
                cinematicTime += WithPetMayCasts(
                    () => CastDelayed(caster, atStart, combatActionList, cinematicTimeSoFar + cinematicTime, when),
                    combatActionList, cinematicTimeSoFar + cinematicTime);
            }
        }

        return cinematicTime;
    }

    // How many May Casts each owner's pet has done this round ([PetCasting] MaxPerRound).
    private readonly Dictionary<CombatDuelSubCircle, int> _petCastsThisRound = [];

    /// <summary>
    /// This round's pet May Cast cards per owner. The game casts only cards it finds in the caster's hand (it skipped
    /// every other way: "does not spell in hand"), so the duel sends the owner a hand holding them before the round's
    /// actions.
    /// </summary>
    internal readonly Dictionary<CombatDuelSubCircle, List<Spell>> PetCastCards = [];

    /// <summary>
    /// Runs one step of the round, then lets pets May Cast for what happened in it: a spell cast by a teammate (or
    /// the owner), a teammate taking damage, or a teammate being healed, pet casts included ([PetCasting] Chain).
    /// </summary>
    private float WithPetMayCasts(Func<float> step, CombatActionListObj combatActionList, float cinematicTimeSoFar) {
        if (!PetMayCasts.Enabled || PetMayCasts.MaxPerRound == 0) {
            return step();
        }

        var health = HealthNow();
        var before = combatActionList.m_actionList.Count;
        var cinematicTime = step();

        try {
            // A May Cast can set off more May Casts, the pet's own or another pet's, up to
            // [PetCasting] MaxChain links; MaxPerRound still caps each pet.
            for (var link = 0; link <= PetMayCasts.MaxChain; link++) {
                // The pet casts about to be added are the next link's step.
                var nextHealth = HealthNow();
                var nextBefore = combatActionList.m_actionList.Count;
                var time = PetMayCast(health, before, combatActionList, cinematicTimeSoFar + cinematicTime);
                if (time <= 0) {
                    break;
                }

                cinematicTime += time;
                if (!PetMayCasts.Chain) {
                    break;
                }

                health = nextHealth;
                before = nextBefore;
            }
        }
        catch (Exception e) {
            Logger.Error("Duel {0} | Pet May Cast failed: {1}", Logger.Args(_duel.m_duelID.Full, e));
        }

        return cinematicTime;
    }

    private bool BattleDecided() {
        var standing = _subCircles.Where(c => c.Occupied && c.AddedToDuel && c.IsAlive).Select(c => c.OccupiedTeam).Distinct();

        return standing.Count() < 2;
    }

    private Dictionary<CombatDuelSubCircle, int> HealthNow()
        => _subCircles.Where(c => c.Occupied && c.AddedToDuel && c.ParticipantGameStats is not null)
            .ToDictionary(c => c, c => c.ParticipantGameStats.m_currentHitpoints);

    private float PetMayCast(Dictionary<CombatDuelSubCircle, int> health, int before, CombatActionListObj combatActionList,
                             float cinematicTimeSoFar) {
        var cast = new HashSet<CombatTeam>();
        var damaged = new HashSet<CombatTeam>();
        var healed = new HashSet<CombatTeam>();
        var passed = new HashSet<CombatTeam>();
        for (var i = before; i < combatActionList.m_actionList.Count; i++) {
            var done = combatActionList.m_actionList[i];
            // Passing counts too.
            if (done.m_spell is null
                    && _subCircles.FirstOrDefault(c => c.Occupied && c.SlotIndex == done.m_spellCaster) is { } passer) {
                passed.Add(passer.OccupiedTeam);
            }

            if (done.m_spell is not null && done.m_spellHits == (char) 1 && (PetMayCasts.Chain || !done.m_petCast)
                    && _subCircles.FirstOrDefault(c => c.Occupied && c.SlotIndex == done.m_spellCaster) is { } caster) {
                cast.Add(caster.OccupiedTeam);

                // A damage or heal spell landing on a teammate counts even when the server's health did not move:
                // gear can take all of a hit's damage here while the game still shows it.
                var effects = (CoreObjectFactory.GetCoreTemplate(done.m_spell.m_templateID) as SpellTemplate)?.m_effects ?? [];
                var damages = effects.Any(e => e is not null && s_damageEffects.Contains(e.m_effectType));
                var heals = effects.Any(e => e is not null && s_healEffects.Contains(e.m_effectType));
                foreach (var slot in done.m_targetSubcircleList ?? []) {
                    if (_subCircles.FirstOrDefault(c => c.Occupied && c.SlotIndex == slot) is not { } hit) {
                        continue;
                    }

                    if (damages) {
                        damaged.Add(hit.OccupiedTeam);
                    }

                    if (heals) {
                        healed.Add(hit.OccupiedTeam);
                    }
                }
            }
        }

        foreach (var (circle, hitpoints) in health) {
            var now = circle.ParticipantGameStats?.m_currentHitpoints ?? hitpoints;
            if (now < hitpoints) {
                damaged.Add(circle.OccupiedTeam);
            }
            else if (now > hitpoints) {
                healed.Add(circle.OccupiedTeam);
            }
        }

        if (cast.Count + damaged.Count + healed.Count + passed.Count == 0) {
            return 0;
        }

        // A won or lost battle ends without more May Casts, which only made its end wait.
        if (BattleDecided()) {
            return 0;
        }

        var cinematicTime = 0.0f;
        var owners = _subCircles.Where(c => c.Occupied && c.AddedToDuel && c.IsAlive && c._wizard is not null).ToList();
        foreach (var owner in owners) {
            var team = owner.OccupiedTeam;
            if (!cast.Contains(team) && !damaged.Contains(team) && !healed.Contains(team) && !passed.Contains(team)) {
                continue;
            }

            var used = _petCastsThisRound.GetValueOrDefault(owner);
            foreach (var mayCast in PetMayCasts.ForWizard(owner._wizard).OrderBy(_ => Random.Shared.Next())) {
                if (used >= PetMayCasts.MaxPerRound || !owner.IsAlive) {
                    break;
                }

                var chances = PetMayCasts.Chances(mayCast, Events.Deckathalon.FightsHere(owner._wizard));
                var reason = cast.Contains(team) && PetMayCasts.Roll(chances.Cast) ? "a cast"
                    : damaged.Contains(team) && PetMayCasts.Roll(chances.Damage) ? "damage"
                    : healed.Contains(team) && PetMayCasts.Roll(chances.Heal) ? "a heal"
                    : passed.Contains(team) && PetMayCasts.Roll(chances.Pass) ? "a pass"
                    : null;
                if (reason is null) {
                    continue;
                }

                var time = CastPetSpell(owner, mayCast, reason, combatActionList, cinematicTimeSoFar + cinematicTime);
                if (time > 0) {
                    cinematicTime += time;
                    used++;
                }
            }

            _petCastsThisRound[owner] = used;
        }

        return cinematicTime;
    }

    private static readonly HashSet<kSpellEffects> s_damageEffects = [
        kSpellEffects.kDamage, kSpellEffects.kDamageNoCrit, kSpellEffects.kDamageOverTime, kSpellEffects.kMaxHealthDamage,
        kSpellEffects.kStealHealth, kSpellEffects.kDamagePerTotalPipPower, kSpellEffects.kMinionRankDamage,
        kSpellEffects.kDeferredDamage, kSpellEffects.kDivideDamage,
    ];

    private static readonly HashSet<kSpellEffects> s_healEffects = [
        kSpellEffects.kHeal, kSpellEffects.kHealOverTime, kSpellEffects.kHealPercent, kSpellEffects.kMaxHealthHeal,
        kSpellEffects.kSetHealPercent,
    ];

    private float CastPetSpell(CombatDuelSubCircle owner, PetMayCasts.MayCast mayCast, string reason,
                               CombatActionListObj combatActionList, float cinematicTimeSoFar) {
        // As the pet's item card only with [PetCasting] AsItemCard: flagged so, the game still skipped the cast ("does
        // not spell in hand").
        var test = PetMayCasts.TestMode is not null;
        var normal = test && PetMayCasts.TestNormalCard ? PetMayCasts.NormalCard(mayCast) : null;
        var card = normal is not null ? SpellFactory.GetSpell(normal) : SpellFactory.GetSpell(mayCast.SpellTemplateId);
        // Free: the game takes a card's pips off the caster when it plays it, so the pet's copy costs none (Niduus's
        // pips went down for every May Cast, 2026-10-20).
        var spell = card is null ? null : (!test && PetMayCasts.AsItemCard ? card with { m_itemCard = true } : card)
            with { m_pipCost = new SpellRank() };
        if (spell is null || CoreObjectFactory.GetCoreTemplate(spell.m_templateID) is not SpellTemplate template) {
            return 0;
        }

        // On the owner; a card that hits enemies goes at one.
        var target = PickFreeTarget(owner, template, null);
        if (target is null || !target.IsAlive || !target.AddedToDuel) {
            return 0;
        }

        Logger.Information("Duel {0} | Slot {1} | Pet May Cast {2} casts {3} on slot {4} after {5}{6}.",
            Logger.Args(_duel.m_duelID.Full, owner.SlotIndex, mayCast.Talent, normal ?? mayCast.SpellName, target.SlotIndex,
                reason, test ? $" (test {PetMayCasts.TestMode}: {PetMayCasts.TestModes[PetMayCasts.TestMode.Value]})" : ""));
        // A cheat that answers a pet about to cast (When PetCasts; CombatResolver.Reactions.cs) goes first.
        var cheatTime = PetCastCheats(owner, template, target, combatActionList, cinematicTimeSoFar);
        cinematicTimeSoFar += cheatTime;
        if (!owner.IsAlive) {
            return cheatTime;
        }

        owner._duelActor.CurrentActionCinematicOffsetSeconds = cinematicTimeSoFar;
        var action = new QueuedCombatAction { SpellCaster = owner, SelectedTarget = target, Spell = spell, SpellTemplate = template };
        var before = combatActionList.m_actionList.Count;
        // The pet's card plays as the owner's own cast, with the whole casting animation: Pet - Sleet Storm - Trigger took
        // 7.3 to 8.0 s every time in Niduus's log of 2026-10-22 (6 rounds), while the round waited [PetCasting]
        // CastSeconds (4 s), so the turns after it started early. With [Battle] FastAnimationTiming the measured
        // animation (8.0 s for Sleet Storm) is waited; CastSeconds caps the old, longer estimates only.
        var full = HandleSuccessfulAction(action, combatActionList, alreadyPaid: true);
        var cinematicTime = FastAnimationTiming ? full : Math.Min(full, PetMayCasts.CastSeconds);
        ShowInHand(owner, spell, template, combatActionList, before);
        // Sent as a plain cast, like the.db/.nb free casts the game plays. Flagged forced, as an item card or as the
        // pet's, the game skipped it ("does not spell in hand"). The flags stay as tests.
        for (var i = before; i < combatActionList.m_actionList.Count; i++) {
            combatActionList.m_actionList[i].m_forceSpell = test ? PetMayCasts.TestForced : PetMayCasts.ForceSpell;
            if (test ? PetMayCasts.TestPetFlags : PetMayCasts.ShowAsPetCast) {
                combatActionList.m_actionList[i].m_petCast = true;
                combatActionList.m_actionList[i].m_petCasted = true;
                combatActionList.m_actionList[i].m_petCastTarget = target.SlotIndex;
            }
        }

        MarkPetCasts(combatActionList, before);

        return cinematicTime + cheatTime;
    }

    /// <summary>
    /// The actions a pet's cast added (from <paramref name="before"/> on) go to the game as interrupts ([PetCasting]
    /// CastsAsInterrupt), so it does not take them for the owner's turn and tick their damage and heal over time again.
    /// </summary>
    private static void MarkPetCasts(CombatActionListObj combatActionList, int before) {
        for (var i = before; PetMayCasts.CastsAsInterrupt && i < combatActionList.m_actionList.Count; i++) {
            combatActionList.m_actionList[i].m_interrupt = InterruptUnlessGlobal(combatActionList.m_actionList[i]);
        }
    }

    /// <summary>
    /// Puts the spells of the actions from <paramref name="before"/> on (a cheat's cast, as the game is sent it) into the
    /// caster's hand for the game, which skips a wizard's spell it can't find there.
    /// </summary>
    private void PutCastsInHand(CombatDuelSubCircle owner, CombatActionListObj combatActionList, int before) {
        if (!PetCastCards.TryGetValue(owner, out var cards)) {
            PetCastCards[owner] = cards = [];
        }

        for (var i = before; i < combatActionList.m_actionList.Count; i++) {
            if (combatActionList.m_actionList[i].m_spell is { } spell && !cards.Any(c => ReferenceEquals(c, spell))) {
                cards.Add(spell);
            }
        }
    }

    /// <summary>
    /// Puts a free cast (pet May Cast, .c1/.c2) into its caster's hand for the game, which skips spells it can't find
    /// there ("does not spell in hand"), and takes its pip cost off the copy the game plays. The rank comes off after
    /// resolving, because the server also reads m_regularAdjust as a damage/heal bonus.
    /// </summary>
    private void ShowInHand(CombatDuelSubCircle owner, Spell spell, SpellTemplate template, CombatActionListObj combatActionList, int before) {
        if (spell is null) {
            return;
        }

        if (!PetCastCards.TryGetValue(owner, out var cards)) {
            PetCastCards[owner] = cards = [];
        }

        var rank = template?.m_spellRank?.m_spellRank ?? 0;
        if (PetMayCasts.ZeroCost && rank > 0) {
            var free = spell with { m_regularAdjust = spell.m_regularAdjust - rank };
            for (var i = before; i < combatActionList.m_actionList.Count; i++) {
                if (ReferenceEquals(combatActionList.m_actionList[i].m_spell, spell)) {
                    combatActionList.m_actionList[i].m_spell = free;
                }
            }

            spell = free;
        }

        cards.Add(spell);
    }

    /// <summary>
    /// .daybreaker / .nightbringer: queues a spell that casts for free this round, at the start or the end of the
    /// caster's turn. Several can be queued to chain them.
    /// </summary>
    /// <returns>How many of these the caster has queued for this round, or 0 if the spell is unknown.</returns>
    internal int AddFreeDelayedCast(CombatDuelSubCircle caster, uint spellTemplateId, bool atStart, string target = null,
                                    bool skipCast = false, char when = 'n', bool enchant = false) {
        return AddFreeDelayedCast(caster, spellTemplateId, atStart, out _, target, skipCast, when, enchant);
    }

    // C1 e: the first of these enchantments that changes the spell goes on it.
    private static readonly string[] s_autoEnchants = Imlight.Common.ConfigurationManager
        .GetValue("Battle.AutoEnchants", "Epic; Primordial; Sharpened Blade; Potent Trap; Potent Ward - Amulet; Aegis; Indemnity")
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <param name="enchantment">The enchantment the e option put on the spell, or null.</param>
    internal int AddFreeDelayedCast(CombatDuelSubCircle caster, uint spellTemplateId, bool atStart, out string enchantment,
                                    string target = null, bool skipCast = false, char when = 'n', bool enchant = false,
                                    IReadOnlyList<string> enchants = null, bool onTarget = false, bool cheat = false,
                                    List<CombatDuelSubCircle> pickedTargets = null, string tag = null, bool pet = false) {
        enchantment = null;
        var spell = SpellFactory.GetSpell(spellTemplateId);
        if (spell is null || CoreObjectFactory.GetCoreTemplate(spellTemplateId) is not SpellTemplate template) {
            return 0;
        }

        // Player cheats' picked enchantments: each one that changes the spell goes on, in order, so several can stack.
        // The card shows the first.
        var picked = enchant ? (enchants ?? []).Where(name => !string.IsNullOrWhiteSpace(name)).ToList() : [];
        foreach (var name in picked) {
            var enchantSpell = SpellFactory.Exists(name) ? SpellFactory.GetSpell(name) : null;
            if (enchantSpell is null || CoreObjectFactory.GetCoreTemplate(enchantSpell.m_templateID) is not SpellTemplate enchantTemplate
                || !CombatEnchantments.IsEnchantment(enchantTemplate)) {
                Logger.Warning("Free cast {0}: \"{1}\" is not an enchantment, so it was left off.", Logger.Args(spellTemplateId, name));
                continue;
            }

            var stacked = CombatEnchantments.Apply(template, enchantTemplate, out var changed);
            if (!changed) {
                continue;
            }

            if (spell.m_enchantment == 0) {
                CombatEnchantments.Enchant(spell, enchantSpell);
            }

            template = stacked;
            spell.m_accuracy = (byte) Math.Clamp(template.m_accuracy, 0, 100);
            enchantment = enchantment is null ? name : $"{enchantment} + {name}";
        }

        if (enchant && picked.Count == 0) {
            foreach (var name in s_autoEnchants) {
                var enchantSpell = SpellFactory.Exists(name) ? SpellFactory.GetSpell(name) : null;
                var enchanted = spell with { };
                if (enchantSpell is not null && CombatEnchantments.Enchant(enchanted, enchantSpell)
                    && CoreObjectFactory.GetCoreTemplate(enchantSpell.m_templateID) is SpellTemplate enchantTemplate) {
                    spell = enchanted;
                    template = CombatEnchantments.Apply(template, enchantTemplate, out _);
                    enchantment = name;
                    break;
                }
            }
        }

        var action = new QueuedCombatAction {
            SpellCaster = caster, Spell = spell, SpellTemplate = template, PickedTargets = pickedTargets, PicksChosen = pickedTargets is not null,
        };
        _delayedCasts.Add(new DelayedCast(action, atStart, (int) _duel.m_roundNum - 1, Free: true, Target: target, SkipCast: skipCast,
                                       When: when, OnTarget: onTarget, Cheat: cheat, Tag: tag, Pet: pet));

        return _delayedCasts.Count(d => d.Free && d.Announcement is null && d.Action.SpellCaster == caster && d.AtStart == atStart && d.When == when);
    }

    /// <summary>
    /// Queues a .ca line in the caster's c1 or c2 queue, in its place among the queued spells.
    /// </summary>
    internal void AddDelayedAnnouncement(CombatDuelSubCircle caster, string text, bool atStart, char when) {
        var action = new QueuedCombatAction { SpellCaster = caster };
        _delayedCasts.Add(new DelayedCast(action, atStart, (int) _duel.m_roundNum - 1, Free: true, When: when, Announcement: text));
    }

    private static readonly HashSet<kEffectTarget> s_enemyTargets = [
        kEffectTarget.kEnemySingle, kEffectTarget.kEnemyTeam, kEffectTarget.kEnemyTeamAllAtOnce,
        kEffectTarget.kAtLeastOneEnemy, kEffectTarget.kPreselectedEnemySingle, kEffectTarget.kMultiTargetEnemy,
        kEffectTarget.kEnemyMinion,
    ];

    /// <summary>
    /// The circle a free cast's pN (circle N of the caster's side) or eN (circle N of the other side) names, in the
    /// order the game numbers each side's circles (slot order: the creature side's symbols 1-4, the other side's
    /// 13-16), occupied or not. Null for any other code.
    /// </summary>
    internal static CombatDuelSubCircle FreeTargetCircle(CombatDuelSubCircle caster, string code) {
        if (caster is null || code is not { Length: 2 } || code[0] is not ('p' or 'e') || code[1] is < '1' or > '4') {
            return null;
        }

        var ownSide = code[0] == 'p';
        var side = caster._duelActor.SubCircles
            .Where(c => c is not null && (c.SlotType == caster.SlotType) == ownSide)
            .OrderBy(c => c.SlotIndex).ToList();
        var number = code[1] - '1';

        return number < side.Count ? side[number] : null;
    }

    /// <summary>
    /// A free delayed spell's target: for a spell aimed at enemies, the enemy the caster picked this round or else
    /// the first one standing; for anything else, the caster.
    /// </summary>
    private CombatDuelSubCircle PickFreeTarget(CombatDuelSubCircle caster, SpellTemplate template, string code) {
        // Me is the caster. pN is whoever stands on circle N of the caster's side and eN on circle N of the other
        // side, in the game's order. An empty circle casts nothing: the command already told the caster who stands
        // where.
        if (code == "me") {
            return caster;
        }

        if (FreeTargetCircle(caster, code) is { } circle) {
            return circle.Occupied ? circle : null;
        }

        if (!(template.m_effects ?? []).Any(effect => effect is not null && s_enemyTargets.Contains(effect.m_effectTarget))) {
            return caster;
        }

        var picked = _queuedCombatActions.FirstOrDefault(a => a.SpellCaster == caster)?.SelectedTarget;
        if (picked is not null && picked.IsAlive && picked.AddedToDuel && picked.OccupiedTeam != caster.OccupiedTeam) {
            return picked;
        }

        return caster._duelActor.ActiveSubCircles
            .FirstOrDefault(c => c.IsAlive && c.AddedToDuel && c.OccupiedTeam != caster.OccupiedTeam);
    }

    /// <summary>
    /// Casts the caster's Daybreaker (<paramref name="atStart"/>) or Nightbringer spells from an earlier round.
    /// </summary>
    private float CastDelayed(CombatDuelSubCircle caster, bool atStart, CombatActionListObj combatActionList, float cinematicTimeSoFar,
                              char when = 'n') {
        var due = _delayedCasts
            .Where(d => d.Action.SpellCaster == caster && d.AtStart == atStart && d.When == when && d.Round < _duel.m_roundNum)
            .ToList();
        var cinematicTime = 0.0f;
        var lines = new List<string>();
        foreach (var delayed in due) {
            _delayedCasts.Remove(delayed);
            if (delayed.Announcement is not null) {
                lines.Add(delayed.Announcement);
                continue;
            }

            var action = delayed.Action;
            // "all": a single-target spell casts once on each enemy (or each teammate).
            var targets = delayed.Free && delayed.Target == "all"
                ? AllFreeTargets(caster, action.SpellTemplate)
                : [delayed.Free ? PickFreeTarget(caster, action.SpellTemplate, delayed.Target) : action.SelectedTarget];
            foreach (var target in targets) {
                var revive = target is not null && !target.IsAlive && CanGoOnFallen(action.SpellTemplate)
                             && target.OccupiedTeam == caster.OccupiedTeam;
                if (!caster.IsAlive || target is null || (!target.IsAlive && !revive) || !target.AddedToDuel) {
                    continue;
                }

                try {
                    // A pet's Will Cast about to go off: the When PetCasts (CombatResolver.Reactions.cs) goes first.
                    if (delayed.Pet) {
                        cinematicTime += PetCastCheats(caster, action.SpellTemplate, target, combatActionList, cinematicTimeSoFar + cinematicTime);
                        if (!caster.IsAlive) {
                            continue;
                        }
                    }

                    Logger.Information("Duel {0} | Slot {1} | {2} casts its delayed spell {3} ({4}){5} on slot {6}.",
                        Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, atStart ? "Daybreaker" : "Nightbringer",
                            action.Spell?.m_templateID, (string) action.SpellTemplate?.m_name, delayed.Free ? " (command)" : "", target.SlotIndex));
                    caster._duelActor.CurrentActionCinematicOffsetSeconds = cinematicTimeSoFar + cinematicTime;

                    // The card goes out without its enchantment, or the game would play the delay a second time. Its
                    // effects keep the enchantment's changes (they come from the queued spell template).
                    var cast = new QueuedCombatAction {
                        SpellCaster = action.SpellCaster,
                        SelectedTarget = target,
                        PickedTargets = action.PickedTargets,
                        PicksChosen = action.PicksChosen,
                        SelfOnTarget = delayed.OnTarget,
                        ShownTemplateId = delayed.Free ? SideLookalikeOf(action, target) : 0,
                        // A command's free cast keeps the e option's enchantment: it never carries a delay.
                    Spell = delayed.Free ? action.Spell : DelayedCard(action.Spell),
                        SpellTemplate = action.SpellTemplate,
                    };
                    var before = combatActionList.m_actionList.Count;
                    // A cheat's tagged free cast tags what it puts on (CombatResolver.EffectTags.cs).
                    var tagging = string.IsNullOrWhiteSpace(delayed.Tag) ? null : HangingNow();
                    // A cheat's free cast marks what it puts on as its caster's (CombatResolver.CheatOwners.cs).
                    var making = delayed.Cheat ? tagging ?? HangingNow() : null;
                    var time = HandleSuccessfulAction(cast, combatActionList, alreadyPaid: true);
                    if (tagging is not null) {
                        TagNewEffects(tagging, delayed.Tag);
                    }

                    MarkCheatEffects(making, caster);
                    // Chained .ca lines show just before this spell.
                    if (lines.Count > 0 && before < combatActionList.m_actionList.Count) {
                        cinematicTime += InsertAnnouncements(combatActionList, before, combatActionList.m_actionList[before], lines, caster.SlotIndex);
                        before += lines.Count;
                        lines.Clear();
                    }
                    // C1s/.c2s: the game is told not to show the cast, so the wait is shorter.
                    if (delayed.SkipCast) {
                        for (var i = before; i < combatActionList.m_actionList.Count; i++) {
                            combatActionList.m_actionList[i].m_showCast = false;
                        }

                        time = Math.Min(time, SkipCastSeconds);
                    }

                    cinematicTime += time;
                    // A command's free cast is in no hand, so the game skipped it when a card had been played while the next
                    // round still waited for it. A side lookalike (SideLookalikeOf) is the card the game is told was cast, so
                    // that one goes in the hand.
                    if (delayed.Free) {
                        var shownCard = cast.ShownTemplateId == 0 ? null
                            : combatActionList.m_actionList.Skip(before)
                                .FirstOrDefault(a => a.m_spellCaster == caster.SlotIndex && a.m_spell?.m_templateID == cast.ShownTemplateId)?.m_spell;
                        ShowInHand(caster, shownCard ?? cast.Spell,
                            shownCard is null ? action.SpellTemplate : CoreObjectFactory.GetCoreTemplate(shownCard.m_templateID) as SpellTemplate,
                            combatActionList, before);
                    }
                    // The spell going off when the delay runs out. A command's free cast had no enchanted card on the
                    // table, so the game is shown it as a normal cast; flagged, it waits for a card it never saw.
                    for (var i = before; !delayed.Free && i < combatActionList.m_actionList.Count; i++) {
                        combatActionList.m_actionList[i].m_delayedEnchanted = true;
                    }

                    // A cheat's free cast for later (First, Last, Before, After) is out of the turn order too.
                    for (var i = before; delayed.Cheat && BossCheats.CastsAsInterrupt && i < combatActionList.m_actionList.Count; i++) {
                        combatActionList.m_actionList[i].m_interrupt = CastsAsInterrupt(combatActionList.m_actionList[i]);
                    }

                    // A pet's Will Cast is out of the turn order as well.
                    if (delayed.Pet) {
                        MarkPetCasts(combatActionList, before);
                    }
                }
                catch (Exception e) {
                    Logger.Error("Duel {0} | Slot {1} | delayed spell failed: {2}",
                        Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, e));
                }
            }
        }

        // Lines with no spell after them show after the spell before them, or else before the round's first spell.
        if (lines.Count > 0) {
            var last = combatActionList.m_actionList.FindLastIndex(a => a.m_spell is not null);
            if (last >= 0) {
                cinematicTime += InsertAnnouncements(combatActionList, last + 1, combatActionList.m_actionList[last], lines, caster.SlotIndex);
            }
            else {
                lines.ForEach(line => AddAnnouncement(line, caster.SlotIndex));
            }
        }

        return cinematicTime;
    }

    private static readonly HashSet<kEffectTarget> s_singleEnemy = [
        kEffectTarget.kEnemySingle, kEffectTarget.kPreselectedEnemySingle, kEffectTarget.kAtLeastOneEnemy,
        kEffectTarget.kMultiTargetEnemy, kEffectTarget.kEnemyMinion,
    ];

    private static readonly HashSet<kEffectTarget> s_singleFriend = [
        kEffectTarget.kFriendlySingle, kEffectTarget.kFriendlySingleNotMe, kEffectTarget.kSelf,
        kEffectTarget.kMultiTargetFriendly, kEffectTarget.kFriendlyMinion,
    ];

    /// <summary>
    /// The targets of an "all" free cast: every enemy standing for a single-enemy spell, every teammate standing for
    /// a single-friend spell, else one cast as usual (the spell already hits everyone it can).
    /// </summary>
    private List<CombatDuelSubCircle> AllFreeTargets(CombatDuelSubCircle caster, SpellTemplate template) {
        var effects = (template.m_effects ?? []).Where(effect => effect is not null).ToList();
        // A revive (Guardian Spirit) or a heal goes on fallen teammates too.
        var revive = CanGoOnFallen(template);
        var standing = caster._duelActor.ActiveSubCircles
            .Where(c => c.AddedToDuel && (c.IsAlive || revive && c.OccupiedTeam == caster.OccupiedTeam)).OrderBy(c => c.SlotIndex);
        if (effects.Any(effect => s_singleEnemy.Contains(effect.m_effectTarget))) {
            return [.. standing.Where(c => c.OccupiedTeam != caster.OccupiedTeam)];
        }

        if (effects.Any(effect => s_singleFriend.Contains(effect.m_effectTarget))) {
            return [.. standing.Where(c => c.OccupiedTeam == caster.OccupiedTeam)];
        }

        return [PickFreeTarget(caster, template, null)];
    }

    // Spells that go on a whole side, or on enemies the wizard picks (pick-your-enemies AoEs such as Meteor Strike's
    // and Blizzard's tier B, Qismah's Curse) or "at least one enemy". Each still goes off when the circle the game sent
    // is gone. The pick-your-enemies and at-least-one-enemy kinds were missing, so with the circle the game sent
    // defeated or empty (one enemy left, standing on another circle) the card did nothing.
    private static readonly HashSet<kEffectTarget> s_wholeSide = [
        kEffectTarget.kEnemyTeam, kEffectTarget.kEnemyTeamAllAtOnce, kEffectTarget.kFriendlyTeam, kEffectTarget.kFriendlyTeamAllAtOnce,
        kEffectTarget.kMultiTargetEnemy, kEffectTarget.kAtLeastOneEnemy, kEffectTarget.kMultiTargetFriendly,
    ];

    private static readonly HashSet<kEffectTarget> s_enemySide = [
        kEffectTarget.kEnemyTeam, kEffectTarget.kEnemyTeamAllAtOnce, kEffectTarget.kMultiTargetEnemy, kEffectTarget.kAtLeastOneEnemy,
    ];

    private static readonly HashSet<kEffectTarget> s_onCasterOnly = [
        kEffectTarget.kSelf, kEffectTarget.kGlobal, kEffectTarget.kCasterMinion,
    ];

    private static readonly HashSet<kEffectTarget> s_onePicked = [
        kEffectTarget.kEnemySingle, kEffectTarget.kPreselectedEnemySingle, kEffectTarget.kFriendlySingle,
        kEffectTarget.kFriendlySingleNotMe,
    ];

    // Every effect of a spell, the ones inside effect lists too.
    private static IEnumerable<SpellEffect> AllEffects(SpellTemplate template)
        => (template?.m_effects ?? []).Where(e => e is not null)
            .SelectMany(e => e is EffectListSpellEffect list ? (list.m_effectList ?? []).Where(x => x is not null).Prepend(e) : [e]);

    /// <summary>
    /// A spell on a whole side (such as Glowbug Squall) still goes off when the wizard or creature the game sent as its
    /// target was defeated earlier in the round: it goes on the first one still standing on that side, as in the real
    /// game. A spell aimed at one picked target is left alone, so it is still lost when that target is gone.
    /// </summary>
    private void RetargetGroupSpell(QueuedCombatAction action) {
        if (action?.SelectedTarget is not { } picked || action.Spell is null || picked.IsAlive && picked.AddedToDuel) {
            return;
        }

        var spell = action.SpellTemplate ?? CoreObjectFactory.GetCoreTemplate(action.Spell.m_templateID) as SpellTemplate;
        if (spell is null || IsRevive(spell)) {
            return;
        }

        var effects = AllEffects(spell).ToList();
        // A spell only on the caster (a blade, shield, aura or global on yourself) needs no target, but the game still
        // sends one, often circle 0. Once the first enemy was defeated such spells were lost as "target is dead". They go
        // on the caster. A cheat that casts a self spell onto someone else (SelfOnTarget) is left alone.
        if (!action.SelfOnTarget && action.SpellCaster is { } caster && effects.Count > 0
            && effects.All(e => s_onCasterOnly.Contains(e.m_effectTarget))) {
            Logger.Information("Duel {0} | Slot {1} | {2} goes on the caster: slot {3} the game sent is gone.",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, (string) spell.m_name, picked.SlotIndex));
            action.SelectedTarget = caster;

            return;
        }

        // What the spell really hits is in its innermost effects. Meteor Strike, Blizzard, Humongofrog, Forest Lord and
        // Sandstorm (and their tier A) are a random-damage roll (RandomSpellEffect) marked "one enemy" around damage on
        // every enemy. That outer mark kept them out, so with one enemy left, not on the circle the game sent, these
        // AoEs did nothing (a player, 2026-11-02: "some AoE spells are uncastable if there's only one opponent").
        var leaves = Hits(spell.m_effects).ToList();
        var deep = effects.Concat(leaves).ToList();
        if (!deep.Any(e => s_wholeSide.Contains(e.m_effectTarget)) || leaves.Any(e => s_onePicked.Contains(e.m_effectTarget))) {
            return;
        }

        // The side the spell goes on. The circle the game sent may be empty (a creature circle no one stands on, or
        // one a defeated creature left), and an empty circle counts as the players' side (OccupiedTeam), so an
        // enemy AoE looked for a standing player there. An empty circle takes its side from the spell instead.
        var side = picked.Occupied
            ? picked.OccupiedTeam
            : deep.Any(e => s_enemySide.Contains(e.m_effectTarget)) && action.SpellCaster is { } aoeCaster
                ? (aoeCaster.FightsFor == CombatTeam.Player ? CombatTeam.Monster : CombatTeam.Player)
                : action.SpellCaster?.FightsFor ?? picked.OccupiedTeam;
        var standing = picked._duelActor.ActiveSubCircles
            .Where(c => c.AddedToDuel && c.IsAlive && c.OccupiedTeam == side).OrderBy(c => c.SlotIndex).FirstOrDefault();
        if (standing is null) {
            return;
        }

        Logger.Information("Duel {0} | Slot {1} | {2} goes on the whole side: slot {3} is gone, so it aims at slot {4}.",
            Logger.Args(_duel.m_duelID.Full, action.SpellCaster?.SlotIndex, (string) spell.m_name, picked.SlotIndex, standing.SlotIndex));
        action.SelectedTarget = standing;
    }

    /// <summary>
    /// A spell for one teammate (a shield, blade, heal or ward aimed at kFriendlySingle or kFriendlySingleNotMe) only goes
    /// on the caster's own side. The server used to land it on whatever circle the game sent, so a friend could shield an
    /// enemy. Aimed at someone on the other side, it goes on the caster instead, or on the first teammate standing for a
    /// "not me" spell; with no one fitting the caster passes. A beguiled caster is left to AimMindAffected, and a spell
    /// that also aims at one enemy is left alone.
    /// </summary>
    private void KeepFriendlySpellOnOwnSide(QueuedCombatAction action) {
        if (action?.SelectedTarget is not { } target || action.Spell is null || action.SpellCaster is not { } caster
            || action.SelfOnTarget || caster.CombatParticipant?.m_mindcontrolled > 0) {
            return;
        }

        try {
            var spell = action.SpellTemplate ?? CoreObjectFactory.GetCoreTemplate(action.Spell.m_templateID) as SpellTemplate;
            if (spell is null) {
                return;
            }

            var aims = AllEffects(spell).Concat(Hits(spell.m_effects)).Select(e => e.m_effectTarget)
                .Where(s_onePicked.Contains).Distinct().ToList();
            if (aims.Count == 0 || aims.Any(a => a is kEffectTarget.kEnemySingle or kEffectTarget.kPreselectedEnemySingle)) {
                return;
            }

            var side = caster.FightsFor;
            if (target.OccupiedTeam == side || !target.Occupied) {
                return;
            }

            var notMe = aims.All(a => a == kEffectTarget.kFriendlySingleNotMe);
            var instead = notMe
                ? caster._duelActor.ActiveSubCircles
                    .Where(c => c != caster && c.Occupied && c.AddedToDuel && c.IsAlive && c.OccupiedTeam == side)
                    .OrderBy(c => c.SlotIndex).FirstOrDefault()
                : caster;
            Logger.Information("Duel {0} | Slot {1} | {2} is for a teammate but was aimed at slot {3} on the other side; it goes on {4}.",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, (string) spell.m_name, target.SlotIndex,
                    instead is null ? "no one (pass)" : $"slot {instead.SlotIndex}"));
            action.SelectedTarget = instead;
            action.PickedTargets = instead is null ? null : [instead];
        }
        catch (Exception e) {
            Logger.Error("Duel {0} | Keeping a friendly spell on its side failed: {1}", Logger.Args(_duel.m_duelID.Full, e));
        }
    }

    // The effects a spell lands, looking inside the wrappers that only pick one of their effects (a random roll, an
    // X-pip tier, a list). A conditional on a whole side checks each one there, so its inner effects aimed at "one"
    // are each of them: it counts as the conditional itself.
    private static IEnumerable<SpellEffect> Hits(IEnumerable<SpellEffect> effects) {
        foreach (var effect in effects ?? []) {
            var inner = effect switch {
                RandomSpellEffect random => random.m_effectList,
                VariableSpellEffect variable => variable.m_effectList,
                EffectListSpellEffect list => list.m_effectList,
                CountBasedSpellEffect counted => counted.m_effectList,
                ConditionalSpellEffect conditional when !s_wholeSide.Contains(conditional.m_effectTarget)
                    => conditional.m_elements?.Select(e => e?.m_pEffect).ToList(),
                _ => null,
            };
            if (inner is null) {
                if (effect is not null) {
                    yield return effect;
                }

                continue;
            }

            foreach (var hit in Hits(inner)) {
                yield return hit;
            }
        }
    }

    // A spell that brings a defeated participant back: it has an afterlife (kAfterlife), at the top or in a list.
    // Inner effects of a random roll, an X-pip tier or a conditional count too (Hits).
    internal static bool IsRevive(SpellTemplate template)
        => Hits(template?.m_effects).Any(e => e.m_effectType == kSpellEffects.kAfterlife);

    private static readonly HashSet<kSpellEffects> s_heals = [
        kSpellEffects.kHeal, kSpellEffects.kHealPercent, kSpellEffects.kMaxHealthHeal,
    ];

    // A spell that may go on a defeated teammate: a revive, or a heal aimed at one teammate, which brings them back as
    // in the real game. It was skipped as "target is dead". The heal may sit inside a wrapper: Dryad and the other
    // X-pip heals keep theirs in a VariableSpellEffect, which the old check never opened, so they were still lost on a
    // downed teammate.
    internal static bool CanGoOnFallen(SpellTemplate template)
        => IsRevive(template) || Hits(template?.m_effects).Any(e => s_heals.Contains(e.m_effectType)
            && e.m_effectTarget is kEffectTarget.kFriendlySingle or kEffectTarget.kFriendlySingleNotMe);

    private float ProcessQueuedAction(QueuedCombatAction action, CombatActionListObj combatActionList, float cinematicTimeSoFar) {
        var cinematicTime = 0.0f;
        {
            // If the caster is dead, skip this action.
            if (!action.SpellCaster.IsAlive) {
                Logger.Debug("Duel {0} | Slot {1} | Caster is dead. Skipping action.",
                    Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

                return cinematicTime;
            }

            // We want to invoke the overtime effects after we check for death.
            // This is because the overtime effects can kill a participant, and we want to see the animation.
            cinematicTime += InvokeOverTimeEffects(action.SpellCaster);
            cinematicTime += OverTimeTickCheats(action.SpellCaster, combatActionList, cinematicTimeSoFar + cinematicTime);

            // A null spell indicates the caster is passing their turn.
            if (action.Spell is null || action.SelectedTarget is null) {
                Logger.Debug("Duel {0} | Slot {1} | Caster is passing their turn.",
                    Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

                cinematicTime += HandlePassAction(action, combatActionList);

                return cinematicTime;
            }

            // If our target is gone or we're stunned, pass the turn. A revive (an afterlife, such as Guardian Spirit) or a
            // heal may go on a defeated teammate.
            var revivesFallenAlly = !action.SelectedTarget.IsAlive && CanGoOnFallen(action.SpellTemplate)
                                    && action.SelectedTarget.OccupiedTeam == action.SpellCaster.OccupiedTeam;
            if (    action.SpellCaster.CombatParticipant.m_stunned > 0 
                || (!action.SelectedTarget.IsAlive && !revivesFallenAlly)
                || !action.SelectedTarget.AddedToDuel) {
                // Only a stunned caster loses a round of stun (it went below zero for anyone whose target fell).
                if (action.SpellCaster.CombatParticipant.m_stunned > 0) {
                    action.SpellCaster.CombatParticipant.m_stunned--;
                }

                cinematicTime += HandlePassAction(action, combatActionList);

                Logger.Debug("Duel {0} | Slot {1} | Spell cannot occur because target is dead or caster is stunned.",
                    Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

                return cinematicTime;
            }

            // A boss cheat interrupted it: it fizzles and the card is used up, as a fizzle.
            if (action.Interrupted) {
                cinematicTime += HandleFizzleAction(action, combatActionList);
                UseUpCard(action.SpellCaster, action.Spell);
                Logger.Information("Duel {0} | Slot {1} | A boss cheat interrupts the spell.",
                    Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

                return cinematicTime;
            }

            // Determine if this spell hits or fizzles.
            var spellHits = SpellHits(action.SpellCaster, action.Spell);
            if (!spellHits) {
                cinematicTime += HandleFizzleAction(action, combatActionList);

                // Increase pips used counter by 1, even if the spell fizzled.
                action.SpellCaster._usedPipsForExperienceGain++;

                if (s_manaOnFizzle && action.Spell is not null) {
                    action.SpellCaster.DeductMana(action.Spell.m_pipCost.m_spellRank);
                }
            }
            else if (IsDelayCast(action.Spell, out var atStart)) {
                // The enchanted card is cast now, which plays the Daybreaker or Nightbringer delay; the game reads
                // an action whose spell carries that enchantment as the delay itself. The card's own spell lands on
                // the caster's next turn. It is paid for now.
                var played = InitializeCombatAction(action);
                played.m_targetSubcircleList.Add(action.SelectedTarget.SlotIndex);
                // Marks this as the delay itself. With no flag the game cast the card's spell now and again when the
                // delay ran out (two Tower Shields); with m_delayedEnchanted it cast it now.
                played.m_delayed = true;
                DoSpellCastConsequences(action.SpellCaster, played);
                combatActionList.m_actionList.Add(played);
                _delayedCasts.Add(new DelayedCast(action, atStart, (int) _duel.m_roundNum));
                Logger.Information("Duel {0} | Slot {1} | {2} delays the spell to the caster's next turn.",
                    Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, atStart ? "Daybreaker" : "Nightbringer"));
                cinematicTime += GetActionCinematicTime(action);
            }
            else {
                // Record when this caster's cinematic begins so a summoned minion appears with its cast.
                action.SpellCaster._duelActor.CurrentActionCinematicOffsetSeconds = cinematicTimeSoFar + cinematicTime;
                cinematicTime += HandleSuccessfulAction(action, combatActionList);
            }
        }

        return cinematicTime;
    }

    /// <summary>
    /// True for a card enchanted with any Daybreaker or Nightbringer (every tier), and for the game's ready-made
    /// delayed spells such as "Frost Beetle - Nightbringer" or "Imp - Daybreaker".
    /// </summary>
    private static bool IsDelayCast(Spell spell, out bool atStart) {
        atStart = false;
        if (spell is null) {
            return false;
        }

        if (spell.m_enchantment != 0
            && CoreObjectFactory.GetCoreTemplate(spell.m_enchantment) is SpellTemplate enchantment
            && CombatEnchantments.IsDaybreakerOrNightbringer(enchantment)) {
            atStart = enchantment.m_name.ToString()?.Contains("Daybreaker", StringComparison.OrdinalIgnoreCase) == true;

            return true;
        }

        if (DelayedBaseName(spell) is not null) {
            atStart = CoreObjectFactory.GetCoreTemplate(spell.m_templateID) is SpellTemplate own
                && own.m_name.ToString()?.EndsWith("Daybreaker", StringComparison.OrdinalIgnoreCase) == true;

            return true;
        }

        return false;
    }

    /// <summary>
    /// For a ready-made delayed spell ("Frost Beetle - Nightbringer"), the name of the card it casts.
    /// </summary>
    private static string DelayedBaseName(Spell spell) {
        if (CoreObjectFactory.GetCoreTemplate(spell.m_templateID) is not SpellTemplate own) {
            return null;
        }

        var name = own.m_name.ToString() ?? "";
        foreach (var suffix in new[] { " - Nightbringer", " - Daybreaker" }) {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) {
                return name[..^suffix.Length];
            }
        }

        return null;
    }

    /// <summary>
    /// The card as it is shown when the delayed spell lands: without the enchantment, or as its base card, so the
    /// game does not play the delay a second time.
    /// </summary>
    private static Spell DelayedCard(Spell spell) {
        if (spell.m_enchantment != 0) {
            return spell with { m_enchantment = 0 };
        }

        return DelayedBaseName(spell) is { } baseName && SpellFactory.GetSpell(baseName) is { } baseSpell ? baseSpell : spell;
    }

    private float HandleFizzleAction(QueuedCombatAction action, CombatActionListObj combatActionList) {
        var fizzleAction = InitializeCombatAction(action);
        fizzleAction.m_spellHits = (char) 0;
        fizzleAction.m_targetSubcircleList.Add(action.SelectedTarget.SlotIndex);
        combatActionList.m_actionList.Add(fizzleAction);

        Logger.Debug("Duel {0} | Slot {1} | Spell fizzled.",
            Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

        return SPELL_FIZZLE_TIME;
    }

    private float HandleSuccessfulAction(QueuedCombatAction action, CombatActionListObj combatActionList, bool alreadyPaid = false) {
        var cinematicTime = 0.0f;
        var combatAction = InitializeCombatAction(action);
        var spellWorthCasting = CombatActionResolver.ProcessedQueuedCombatAction(action, ref combatAction, ref cinematicTime, out var notes);

        LogCombatAction(action, combatAction, spellWorthCasting, notes);

        combatActionList.m_actionList.Add(combatAction);

        if (action.Spell is null) {
            return SPELL_PASS_TIME;
        }

        // Not worth casting: the action goes out as a pass (m_spell is null), so the game plays a pass, not the spell.
        // The round used to wait the whole spell anyway.
        if (!spellWorthCasting) {
            return SPELL_PASS_TIME;
        }

        if (!alreadyPaid) {
            DoSpellCastConsequences(action.SpellCaster, combatAction);
        }

        var animation = GetActionCinematicTime(action);
        if ((string) action.SpellTemplate?.m_name is { Length: > 0 } spellName) {
            SpellSeconds[spellName] = animation + cinematicTime;
        }

        Logger.Debug("Duel {0} | Slot {1} | Spell {2} ({3}) waits {4:0.0} s: animation {5:0.0} s + effects {6:0.0} s.",
            Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, action.Spell.m_templateID,
                (string) action.SpellTemplate?.m_name ?? "?", animation + cinematicTime, animation, cinematicTime));

        return animation + cinematicTime;
    }

    private float HandlePassAction(QueuedCombatAction action, CombatActionListObj combatActionList) {
        var passCombatAction = InitializeCombatAction(action);
        passCombatAction.m_spell = null;
        passCombatAction.m_spellHits = (char) 0;
        combatActionList.m_actionList.Add(passCombatAction);

        return SPELL_PASS_TIME;
    }

    private float InvokeOverTimeEffects(CombatDuelSubCircle caster) {
        var cinematicTime = 0.0f;
        if (caster?._hangingEffects is null) {
            return cinematicTime;
        }

        _ticked.Clear();
        try {
            // A copy of the list, since ticks take effects (and used wards) off it.
            var overTime = caster._hangingEffects
                .Where(x => x is not null && CombatRequirements.IsOverTime(x))
                .ToList();
            var auras = caster._hangingEffects.Where(CombatRequirements.IsAura).ToList();

            foreach (var effect in overTime) {
                switch (effect.m_effectType) {
                    case kSpellEffects.kDamageOverTime: {
                        cinematicTime += OVER_TIME_ACTIVATION_TIME;
                        // Only the wards of the tick's school count, and they are used up (they were not before).
                        var used = CombatEffectApplicator.TickDamage(caster, effect, effect.m_paramPerRound);
                        cinematicTime += HANGING_EFFECT_CONSUME_TIME * used;
                        _ticked.Add(effect);
                        break;
                    }
                    case kSpellEffects.kDeferredDamage:
                        // A bomb waits its rounds, then hits once with all of its damage (it did nothing before).
                        if (effect.m_numRounds <= 1) {
                            cinematicTime += OVER_TIME_ACTIVATION_TIME;
                            cinematicTime += HANGING_EFFECT_CONSUME_TIME
                                             * CombatEffectApplicator.TickDamage(caster, effect, effect.m_paramPerRound);
                            _ticked.Add(effect);
                        }
                        break;
                    case kSpellEffects.kHealOverTime:
                        // A heal over time ends with the participant: it never revives them, including after a DoT now.
                        if (!caster.IsAlive) {
                            CombatCharms.RemoveExact(caster._hangingEffects, [effect]);
                            continue;
                        }

                        cinematicTime += OVER_TIME_ACTIVATION_TIME;
                        caster.HealParticipant(effect.m_paramPerRound);
                        _ticked.Add(effect);
                        break;
                }

                effect.m_numRounds--;
                if (effect.m_numRounds <= 0) {
                    CombatCharms.RemoveExact(caster._hangingEffects, [effect]);
                }
            }

            // Auras (Fortify, Amplify, Infallible...) last their rounds and then go (they were used up on the first hit).
            foreach (var aura in auras) {
                aura.m_numRounds--;
                if (aura.m_numRounds <= 0) {
                    CombatCharms.RemoveExact(caster._hangingEffects, [aura]);
                }
            }
        }
        catch (Exception ex) {
            Logger.Error("Duel {0} | Slot {1} | Over time effects failed: {2}",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, ex));
        }

        // Is the participant dead after the effects?
        // If so, add a death animation time.
        if (!caster.IsAlive) {
            cinematicTime += DEATH_ANIMATION_TIME;
        }

        return cinematicTime;
    }

    /// <summary>
    /// A creature's (or a minion's) card aimed at an enemy never goes on its own side: an attack, trap, weakness or stun
    /// it picked for itself or a teammate goes on an enemy instead. A card that can also go on a friend is left alone,
    /// and so is a wizard's pick (a beguiled or confused creature is aimed later, when the spells are cast).
    /// </summary>
    private CombatDuelSubCircle KeepCreatureAttackOnEnemies(CombatDuelSubCircle caster, CombatDuelSubCircle target, SpellTemplate spell) {
        if (caster is null || caster.IsHumanPlayer || spell is null || target is null || target.OccupiedTeam != caster.OccupiedTeam
            || !IsAimedAtEnemyOnly(spell)) {
            return target;
        }

        var enemies = ActiveSubCircles.Where(c => c.IsAlive && c.AddedToDuel && c.OccupiedTeam != caster.OccupiedTeam).ToList();
        if (enemies.Count == 0) {
            return target;
        }

        var enemy = enemies[Random.Shared.Next(enemies.Count)];
        Logger.Information("Duel {0} | Slot {1} | {2} was aimed at {3}, on its own side; it goes on slot {4} instead.",
            Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, (string) spell.m_name,
                target == caster ? "itself" : $"slot {target.SlotIndex}", enemy.SlotIndex));

        return enemy;
    }

    private static bool IsAimedAtEnemyOnly(SpellTemplate spell) {
        var leaves = CombatEnchantments.Leaves(spell.m_effects ?? []).Where(e => e is not null).ToList();
        var atEnemy = leaves.Any(e => e.m_effectTarget is kEffectTarget.kEnemySingle or kEffectTarget.kAtLeastOneEnemy
                                         or kEffectTarget.kPreselectedEnemySingle or kEffectTarget.kMultiTargetEnemy)
                      || leaves.Any(e => CombatCharms.DamageEffects.Contains(e.m_effectType)
                                         && e.m_effectTarget is not (kEffectTarget.kSelf or kEffectTarget.kFriendlySingle
                                             or kEffectTarget.kFriendlySingleNotMe or kEffectTarget.kFriendlyTeam
                                             or kEffectTarget.kFriendlyTeamAllAtOnce or kEffectTarget.kMultiTargetFriendly
                                             or kEffectTarget.kFriendlyMinion or kEffectTarget.kMinion));
        var atFriend = leaves.Any(e => e.m_effectTarget is kEffectTarget.kFriendlySingle or kEffectTarget.kFriendlySingleNotMe
                                          or kEffectTarget.kMinion or kEffectTarget.kFriendlyMinion
                                          or kEffectTarget.kMultiTargetFriendly);

        return atEnemy && !atFriend;
    }

    private void LogQueuedCombatAction(CombatMoveType type, CombatDuelSubCircle caster, CombatDuelSubCircle target, Spell spell,
                                       List<CombatDuelSubCircle> picked = null) {
        if (type == CombatMoveType.ChangeMind) {
            Logger.Debug("Duel {0} | Slot {1} | Caster changed their mind and is not casting a spell",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex));

            return;
        }

        var targetOrSelf = target is null
            ? "null" : (target.SlotIndex == caster.SlotIndex ? "self" : target.SlotIndex.ToString());
        var spellOrPass = spell is null ? "pass" : spell.m_templateID.ToString();
        Logger.Debug("Duel {0} | Slot {1} | Caster is casting spell {2} against target {3}",
            Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, spellOrPass, targetOrSelf));
        if (picked is { Count: > 1 }) {
            Logger.Debug("Duel {0} | Slot {1} | Picked enemies: {2}.",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, string.Join(", ", picked.Select(p => p.SlotIndex))));
        }
    }

    private void LogCombatAction(QueuedCombatAction action, CombatAction combatAction, bool spellWorthCasting, string notes) {
        var spellId = action.Spell?.m_templateID ?? 0;
        var spellName = action.SpellTemplate?.m_name ?? "?";
        if (spellWorthCasting) {
            var targetsStringForLog = string.Join(", ", combatAction.m_targetSubcircleList);
            var critSuffix = combatAction.m_CritHitList?.Any(x => x.m_mult > 0f) == true ? " (Crits!)" : "";
            Logger.Debug("Duel {0} | Slot {1} | Spell {2} ({3}) hits targets [{4}]{5}",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, spellId, spellName, targetsStringForLog, critSuffix));

            // Parts of the spell the server skipped (it still cast): say which and why.
            if (!string.IsNullOrEmpty(notes)) {
                Logger.Debug("Duel {0} | Slot {1} | Spell {2} ({3}) skipped parts: {4}",
                    Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, spellId, spellName, notes));
            }
        }
        else {
            Logger.Debug("Duel {0} | Slot {1} | Spell {2} ({3}) not worth casting ({4}). Passing turn.",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, spellId, spellName,
                            string.IsNullOrEmpty(notes) ? "no effect found a target" : notes));
            combatAction.m_spell = null;
        }
    }

    private static CombatAction InitializeCombatAction(QueuedCombatAction action) => new() {
        m_spellCaster = action.SpellCaster.SlotIndex,
        m_targetSubcircleList = [],
        m_showCast = true,
        m_spellHits = (char) 1,
        m_spell = ShownSpell(action),
        m_serializedBlocks = "\u0000\u0000",
        m_shadowPactTarget = -1,
        m_petCastTarget = -1,
        m_CritHitList = [],
        m_confusedTarget = action.Confused,
    };

    // [Battle] PlayerCastsUseNormalAnimation: a wizard casting a boss's or monster's copy of a spell (the Emulate
    // globals and the like) sees the animation of the player spell that does the same thing, without the boss's own
    // part first. Copies with no such player spell keep their animation.
    private static bool s_playerCastsUseNormalAnimation => Imlight.Common.ConfigurationManager.GetValue("Battle.PlayerCastsUseNormalAnimation", true);

    private static readonly Lazy<Dictionary<uint, uint>> s_lookalikes = new(BuildLookalikes);

    /// <summary>Builds the spell lookups the first cast needs now, so the first battle after a start does not wait (BattleWarmUp).</summary>
    internal static void WarmUp() {
        _ = s_lookalikes.Value;
        _ = s_allSpells.Value;
    }

    private static Dictionary<uint, uint> BuildLookalikes() {
        try {
            var ids = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var location in CoreObjectFactory.TemplateManifest?.m_serializedTemplates ?? []) {
                string file = location?.m_filename;
                if (!string.IsNullOrEmpty(file) && location.m_id <= uint.MaxValue) {
                    ids.TryAdd(file, (uint) location.m_id);
                }
            }

            var spells = SpellFactory.AllSpellTemplates()
                .Where(s => ids.ContainsKey(s.Path))
                .Select(s => (s.Path, s.Template, ids[s.Path]));
            _ = SpellCinematics.Instance;
            var twins = SpellLookalikes.Build(spells, name => SpellCinematics.GetCinematicTemplate(name) is not null);
            Logger.Information("Spell animations: {0} boss and monster spells play a player spell's animation when a wizard casts them.",
                Logger.Args(twins.Count));

            return twins;
        }
        catch (Exception e) {
            Logger.Error("Spell animations: could not match boss spells to player spells: {0}", Logger.Args(e));

            return [];
        }
    }

    // Every spell of the game with its template id, for SideLookalikes.
    private static readonly Lazy<List<(SpellTemplate Spell, uint Id)>> s_allSpells = new(() => {
        try {
            var ids = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            foreach (var location in CoreObjectFactory.TemplateManifest?.m_serializedTemplates ?? []) {
                string file = location?.m_filename;
                if (!string.IsNullOrEmpty(file) && location.m_id <= uint.MaxValue) {
                    ids.TryAdd(file, (uint) location.m_id);
                }
            }

            return [.. SpellFactory.AllSpellTemplates().Where(s => ids.ContainsKey(s.Path)).Select(s => (s.Template, ids[s.Path]))];
        }
        catch (Exception e) {
            Logger.Error("Spell animations: could not list the spells for the side lookalikes: {0}", Logger.Args(e));

            return [];
        }
    });

    /// <summary>
    /// For a free cast going on someone its card cannot aim at (a self spell on another, a spell for its own side on
    /// the other side): the game's spell to show instead, aimed that way (SideLookalikes), or 0 to show the real one.
    /// </summary>
    private uint SideLookalikeOf(QueuedCombatAction action, CombatDuelSubCircle target) {
        var caster = action.SpellCaster;
        var template = action.SpellTemplate;
        if (target is null || caster is null || template is null) {
            return 0;
        }

        // Without OnTarget a self spell stays on its caster, so only its other effects count.
        var onCaster = target == caster || !action.SelfOnTarget && template.m_effects?.All(e => e?.m_effectTarget == kEffectTarget.kSelf) == true;
        var onOwnSide = target.OccupiedTeam == caster.OccupiedTeam;
        if (!SideLookalikes.Needed(template, onOwnSide, onCaster)) {
            return 0;
        }

        var shown = SideLookalikes.Pick(s_allSpells.Value, template, onOwnSide, onCaster);
        string name = template.m_name;
        if (shown == 0) {
            Logger.Information("Duel {0} | Slot {1} | {2} goes on slot {3}, but the game has no spell like it aimed there: the game is "
                               + "shown it as cast, so it may draw it on the caster or not at all (the server still puts it on slot {3}).",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, name, target.SlotIndex));

            return 0;
        }

        Logger.Information("Duel {0} | Slot {1} | {2} goes on slot {3}: the game is shown {4} ({5}), which aims there; the server puts on {2}'s own effects.",
            Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, name, target.SlotIndex,
                (string) (CoreObjectFactory.GetCoreTemplate(shown) as SpellTemplate)?.m_name, shown));

        return shown;
    }

    /// <summary>The spell the game is told was cast: for a wizard casting a boss copy, its player twin (same effects).</summary>
    private static Spell ShownSpell(QueuedCombatAction action) {
        if (action.ShownTemplateId != 0 && action.Spell is not null) {
            return action.Spell with { m_templateID = action.ShownTemplateId, m_enchantment = 0 };
        }

        if (!s_playerCastsUseNormalAnimation || action.Spell is null || action.SpellCaster is not { IsHumanPlayer: true }
            || !s_lookalikes.Value.TryGetValue(action.Spell.m_templateID, out var twin)) {
            return action.Spell;
        }

        Logger.Debug("Spell animations: wizard cast {0}, shown with the animation of {1}.", Logger.Args(action.Spell.m_templateID, twin));

        return action.Spell with { m_templateID = twin };
    }

    private static float GetActionCinematicTime(QueuedCombatAction action) {
        if (action.Spell is null) {
            return SPELL_PASS_TIME;
        }

        var spellName = SpellFactory.GetBaseSpellName(ShownSpell(action).m_templateID);
        _ = SpellCinematics.Instance;

        // A time set for this animation on the app's Game Rules > Animations tab (AnimationTimes.json).
        if (AnimationTimes.TrySpell(spellName, out var set)) {
            return set;
        }

        if (FastAnimationTiming) {
            try {
                return SpellCinematics.GetMeasuredSpellTime(spellName, SPELL_CAST_TIME);
            }
            catch (Exception e) {
                Logger.Error("Spell {0} | Could not work out its animation time, using the old one: {1}",
                    Logger.Args(action.Spell.m_templateID, e));
            }
        }

        return SpellCinematics.GetOldSpellTime(spellName, SPELL_CAST_TIME);
    }

    private static bool SpellHits(CombatDuelSubCircle caster, Spell spell) {
        if (caster is null || spell is null) {
            return false;
        }

        if (ConsumeDispell(caster, spell.m_magicSchoolID)) {
            return false;
        }

        if (caster.CheatNoFizzle) {
            return true;
        }

        switch (CombatDuelSubCircle.UseRule(ref caster.CheatHitRule, ref caster.CheatHitLeft)) {
            case "Hit":
                return true;
            case "Fizzle":
                return false;
        }

        var spellAccuracy = (int) spell.m_accuracy;
        var schoolName = MagicSchools.GetMagicSchool(spell.m_magicSchoolID)?.m_schoolName ?? "";
        try {
            // Accuracy is in points added to the card's own (a 70% card and 10% accuracy is 80%). The old sum floored
            // a multiplier, so any accuracy loss below 1.0 made the card 0% (always fizzles) and any gain was lost.
            var stats = caster.ResolverGameStats;
            if (stats is not null) {
                var increase = CombatEffectApplicator.AsFraction(caster.GetStatBySchool(stats.m_accBonusPercent, schoolName) + stats.m_accBonusPercentAll);
                var decrease = CombatEffectApplicator.AsFraction(caster.GetStatBySchool(stats.m_accReducePercent, schoolName) + stats.m_accReducePercentAll);
                spellAccuracy += (int) Math.Round((increase - decrease) * 100);
            }

            // An accuracy bubble on the battlefield.
            spellAccuracy += CombatEffectApplicator.GetGlobalEffect(caster._duelActor?.Duel, kSpellEffects.kModifyAccuracy, schoolName);
        }
        catch (Exception ex) {
            Logger.Error("Spell {0}: accuracy stats failed: {1}", Logger.Args(spell.m_templateID, ex));
        }

        // Apply any hanging accuracy effects (accuracy charms and auras, Smoke Screen style debuffs).
        spellAccuracy = ConsumeHangingAccuracyEffects(spellAccuracy, caster, schoolName);

        var hitChance = Random.Shared.Next(0, 100);
        
        return hitChance <= spellAccuracy;
    }

    /// <summary>
    /// Takes a played card out of the hand: a treasure card is used up for good (and leaves the deck), any
    /// other card is discarded and comes back on reshuffle.
    /// </summary>
    internal static void UseUpCard(CombatDuelSubCircle caster, Spell spell) {
        if (spell.m_treasureCard) {
            if (!caster.IsSandboxed) {
                Imlight.CoreLib.Game.Events.Deckathalon.CardUsed(caster._wizard, caster.ParticipantActor);
            }
            var consumedTemplateId = caster.ConsumeFromVault(spell);
            if (consumedTemplateId != 0 && caster._wizard != null && !caster.IsSandboxed) {
                // Persist the removal from the player's treasure card book.
                caster._wizard.SpellbookBehavior.RemoveTreasureCard(consumedTemplateId);
                WizardCollection.RemoveTreasureCard(caster._wizard, consumedTemplateId);

                // Also remove from the equipped deck's spell list so it doesn't
                // reappear when the player re-opens their deck after combat.
                var deckSlot = caster._wizard.EquipmentBehavior.SlotList
                    .FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck);
                if (deckSlot?.ItemId != null) {
                    caster._wizard.RemoveSpellFromDeck(consumedTemplateId, deckSlot.ItemId.Value);

                    // Tell the client to remove the TC from the deck UI.
                    var spellTemplate = CoreObjectFactory.GetCoreTemplate(consumedTemplateId) as SpellTemplate;
                    if (spellTemplate != null) {
                        var spellHash = StringHash.Compute(spellTemplate.m_name);
                        caster.ParticipantActor.Tell(
                            new WIZARD_12_PROTOCOL.MSG_REMOVETREASURESPELLFROMDECK {
                                SpellID = (int) spellHash,
                                EnchantmentID = 0,
                                DeckID = deckSlot.ItemId.Value,
                                Success = 1,
                                Destroy = 0
                            }, ActorRefs.NoSender);
                    }
                }
            }
        }
        else {
            caster.DiscardCard(spell);
        }
    }

    private static void DoSpellCastConsequences(CombatDuelSubCircle caster, CombatAction action) {
        if (action.m_spell is null) {
            return;
        }

        // Treasure cards are permanently consumed on successful cast.
        // Regular spells are discarded and return to the deck on reshuffle.
        UseUpCard(caster, action.m_spell);

        // FullPipConserve: like a 100% pip conserve stat, a half-used power pip comes back as a normal pip.
        var conservePips = s_fullPipConserve && caster._wizard is not null;

        // Spend any school pips the spell costs.
        caster.DeductSchoolPips(action.m_spell);

        // Deduce the players mana by the rank of the spell.
        caster.DeductMana(action.m_spell.m_pipCost.m_spellRank);

        // X-pip spells spend what they used (same GetXPipCost that chose the tier).
        if (CombatActionResolver.IsXPipSpell(action.m_spell)) {
            var xCost = CombatActionResolver.GetXPipCost(action.m_spell, caster);
            caster._usedPipsForExperienceGain += xCost;

            caster.DeductPips((MagicSchool) action.m_spell.m_magicSchoolID, xCost, conservePips);
        }
        else {
            // Increase the used pips for experience gain by the rank of the spell.
            // Even 0-rank spells will give the caster 1 pip for experience gain.
            caster._usedPipsForExperienceGain += Math.Max((byte) 1, action.m_spell.m_pipCost.m_spellRank);

            caster.DeductPips((MagicSchool) action.m_spell.m_magicSchoolID, action.m_spell.m_pipCost.m_spellRank, conservePips);
        }

        // Pip Conversion: a spell that cost pips may turn one of the caster's normal pips into a power pip.
        if (action.m_spell.m_pipCost.m_spellRank > 0 || CombatActionResolver.IsXPipSpell(action.m_spell)) {
            caster.TryPipConversion((MagicSchool) action.m_spell.m_magicSchoolID);
        }
    }

    private static bool ConsumeDispell(CombatDuelSubCircle caster, uint magicSchoolId) {
        var dispellHangingEffect = caster._hangingEffects
            .FirstOrDefault(x => x.m_effectType == kSpellEffects.kDispel
                     && StringHash.Compute(x.m_sDamageType) == magicSchoolId);

        if (dispellHangingEffect is not null) {
            caster._hangingEffects.Remove(dispellHangingEffect);
            return true;
        }
        else {
            return false;
        }
    }

    /// <remarks>
    /// The old code matched m_damageType (always 0 in the game data, so no accuracy charm ever counted), added
    /// floor(1 + param / 100) (1 point) and removed from the list while going through it, which threw.
    /// </remarks>
    private static int ConsumeHangingAccuracyEffects(int startingAccuracy, CombatDuelSubCircle caster, string schoolName) {
        if (caster?._hangingEffects is null) {
            return startingAccuracy;
        }

        var used = CombatCharms.OnePerSpell(caster._hangingEffects
            .Where(x => x is not null && x.m_effectType == kSpellEffects.kModifyAccuracy
                        && CombatCharms.SchoolMatches(x.m_sDamageType, schoolName)));

        startingAccuracy += used.Sum(x => x.m_effectParam);
        CombatCharms.RemoveExact(caster._hangingEffects, used.Where(x => !CombatRequirements.IsAura(x)));

        return startingAccuracy;
    }

}
