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
 * COMBAT PARTICIPANT CONTROLLER
 * ========================================================================
 * 
 * PURPOSE:
 * Manages individual participant data and state within a duel, providing
 * methods to modify health, mana, pips, and track spell effects on the participant.
 * 
 * USAGE EXAMPLE:
 * var subCircle = new CombatDuelSubCircle(duelActor, radius, rotation, color, index);
 * subCircle.AssignParticipant(actor, participantObject);
 * subCircle.DamageParticipant(damage);
 * 
 * NOTE:
 * Each subcircle handles deck management, spell casting costs, and
 * participant-specific stat calculations during effect resolution.
 * 
 * TODO:
 * - This should derive from ZoneEntityComponent
 * - Check if creature can be stunned
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/14/2026
 */

using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.Math;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.PvP.Data;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Imlight.CoreLib.Game.Combat;

internal enum CombatSlotType {
    
    Creature,
    Player

}

/// <summary>
/// Represents a position in the combat duel for a single participant, managing their combat state, spells, and effects.
/// </summary>
/// <remarks>
/// Each subcircle maintains a participant's combat data including their position in the duel, stats, cards, pips, 
/// and hanging effects. It provides methods to manipulate the participant's state through damage, healing, and
/// spell effects. Subcircles are assigned to either the player or monster team and positioned within the duel
/// according to the sigil template.
/// </remarks>
public partial class CombatDuelSubCircle {
    
    private const float AGGRO_TIME_IN_SECONDS = 0.75f;
    internal const byte MAX_PIP_COUNT = 7;

    private static bool s_schoolPips => ConfigurationManager.GetValue("Battle.SchoolPips", true);
    private static bool s_moonPowerPipsDouble => ConfigurationManager.GetValue("Battle.MoonPowerPipsDouble", true);

    // TEST: the Ahmarra game fills the plate's School corner from the participant's m_primaryMagicSchoolID, only when
    // m_pvp is off (or a game option is on), yet it stays empty for everyone. Bit 1 sends m_pvp the other way, bit 2
    // also sends m_savedPrimaryMagicSchoolID, to see which the game wants. Read at each battle, so a change works at
    // the next battle.
    private static int s_plateSchoolTest => ConfigurationManager.GetValue("Battle.PlateSchoolTest", 0);

    private void ApplyPlateSchoolTest() {
        var test = s_plateSchoolTest;
        if (test == 0 || CombatParticipant is not { } participant) {
            return;
        }

        if ((test & 1) != 0) {
            participant.m_pvp = !participant.m_pvp;
        }

        if ((test & 2) != 0) {
            participant.m_savedPrimaryMagicSchoolID = participant.m_primaryMagicSchoolID;
        }

        Logger.Information("Plate school test {0} for {1}: pvp {2}, school {3}, saved school {4}.",
            Logger.Args(test, SlotName, participant.m_pvp, participant.m_primaryMagicSchoolID, participant.m_savedPrimaryMagicSchoolID));
    }
    private const byte PLAYER_HAND_SIZE = 7;

    internal string SlotName { get; set; }
    internal CombatSlotType SlotType { get; set; }
    internal int SlotIndex { get; private set; }
    internal Vector3 WorldPosition { get; set; }
    internal float WorldRotation { get; set; }
    internal IActorRef ParticipantActor { get; private set; }
    internal CoreObject ParticipantObject { get; private set; }
    internal ServerWizGameStats ParticipantGameStats { get; private set; }
    // The stats the client gets. A duel that scales stats sends them unscaled and lets the client scale them itself.
    internal WizGameStats ClientGameStats => _clientGameStats ?? ParticipantGameStats?.GetCombatGameStats();
    internal WizGameStats ResolverGameStats => _resolverGameStats ?? CombatParticipant?.m_pGameStats;
    internal CombatParticipant CombatParticipant { get; private set; }
    internal bool AddedToDuel { get; set;}
    internal bool IsSummonedMinion { get; private set; }
    // The wizard who summoned this minion (their global id), or 0 for a creature's minion (PlayerMinions.cs).
    internal ulong MinionOwnerId { get; set; }
    // A sandboxed wizard fights with a copy of their stats, so nothing of the duel reaches the saved wizard.
    internal bool IsSandboxed { get; private set; }
    // A wizard who fights with a copy of their stats: a sandboxed one, or one in the Deckathalon (its own stats, made by
    // Deckathalon.StatsFor). The battle changes only the copy's health and mana; a Deckathalon battle still uses up the
    // treasure cards it casts.
    internal bool FightsWithCopy { get; private set; }

    // The character whose Beastmoon beast fights in this circle (Game/Battlegrounds/BeastCombat.cs), or 0: its health
    // is kept between battles.
    private ulong _beastCharId;

    private void NoteBeastHealth() {
        if (_beastCharId != 0 && ParticipantGameStats is { } stats) {
            Imlight.CoreLib.Game.Battlegrounds.BeastCombat.NoteHealth(_beastCharId, stats.m_currentHitpoints);
        }
    }
    internal List<SpellEffect> _hangingEffects { get {
        if (CombatParticipant is null) {
            return null;
        }
        if (CombatParticipant is not null && CombatParticipant.m_hangingEffects is null) {
            CombatParticipant.m_hangingEffects = [];
        }

        return CombatParticipant.m_hangingEffects;
    }}
    public uint AvailableSpells {
        get {
            if (_combatDeck is null) {
                return 0;
            }

            return (uint) _combatDeck.RemainingCardCount;
        }
    }
    public uint TotalSpells {
        get {
            if (_combatDeck is null) {
                return 0;
            }

            return (uint) _combatDeck.TotalCardCount;
        }
    }
    internal bool Occupied => ParticipantObject is not null;
    internal bool IsHumanPlayer => ParticipantObject?.m_templateID == 1;
    // A creature of the AI: neither a wizard nor a minion that a wizard or creature summoned.
    internal bool IsAiCreature => Occupied && !IsHumanPlayer && !IsSummonedMinion;
    // The side of the circle the participant stands on; a minion stands on the side of its summoner.
    internal CombatTeam OccupiedTeam => SlotType == CombatSlotType.Creature && Occupied ? CombatTeam.Monster : CombatTeam.Player;
    // The side the participant fights for now: the other side while it is beguiled (kMindControl, CombatResolver.MindEffects.cs).
    internal CombatTeam FightsFor => CombatParticipant?.m_mindcontrolled > 0
        ? OccupiedTeam == CombatTeam.Player ? CombatTeam.Monster : CombatTeam.Player
        : OccupiedTeam;
    // Confusion: the chance (percent) on each of its turns that the participant's spell goes on a random target.
    internal int ConfusionChance;
    internal bool IsAlive => ParticipantGameStats?.m_currentHitpoints > 0;
    internal bool CheatNoFizzle;

    // Cheats (CombatResolver.ExtraCheats.cs): its next spells always land ("Hit") or fizzle ("Fizzle"), and always or never
    // crit ("Crit", "NoCrit"), for so many more spells (-1: the rest of the battle).
    // A cheat locked fleeing: the Flee button counts as a pass (NoFlee).
    internal bool CheatNoFlee;
    // A spell's kAutoPass (The Devourer's Devour): the server passes for this wizard each round until a kStopAutoPass, so
    // a battle where every wizard is devoured goes on at once instead of waiting out each planning countdown. Kept with
    // the participant it was put on, so a new one in the circle does not inherit it.
    internal ulong AutoPassFor;
    internal bool AutoPassing => AutoPassFor != 0 && ParticipantObject is not null && ParticipantObject.m_globalID.Full == AutoPassFor && IsAlive;
    internal string CheatHitRule = "";
    internal int CheatHitLeft;
    internal string CheatCritRule = "";
    internal int CheatCritLeft;

    /// <summary>A cheat's rule for this spell (and one spell less of it), or "".</summary>
    internal static string UseRule(ref string rule, ref int left) {
        if (rule.Length == 0 || left == 0) {
            return "";
        }

        var now = rule;
        if (left > 0 && --left == 0) {
            rule = "";
        }

        return now;
    }

    // Cheats (HitShare): Thorns (who hits it takes this percent back), Lifesteal (it heals this percent of what it deals),
    // HealFromHits (this percent of a hit heals it instead), each to its last round (0: the rest of the battle).
    internal readonly Dictionary<string, (int Percent, int UntilRound)> CheatHitShares = new(StringComparer.OrdinalIgnoreCase);
    // The last hit's damage it took and dealt, for the "last hit" If and Remember.
    internal int CheatLastHitTaken;
    internal int CheatLastHitDealt;

    /// <summary>A cheat's hit share of this kind in this round, in percent (0: none).</summary>
    internal int HitShare(string kind) {
        if (!CheatHitShares.TryGetValue(kind, out var share)) {
            return 0;
        }

        var round = (int) (_duelActor?.Duel?.m_roundNum ?? 0);

        return share.UntilRound == 0 || round <= share.UntilRound ? share.Percent : 0;
    }

    internal CombatDeck _combatDeck;
    private WizGameStats _clientGameStats;
    private WizGameStats _resolverGameStats;
    internal readonly CombatDuelComponent _duelActor;
    internal Wizard _wizard;
    internal int _usedPipsForExperienceGain = 0;

    private readonly float _radius;
    private readonly float _rotation;
    private readonly Color _color;

    // ctor
    internal CombatDuelSubCircle(CombatDuelComponent duelActor, float radius, float rotation, Color color, int index) {
        _duelActor = duelActor;
        _radius = radius;
        _rotation = rotation;
        _color = color;
        SlotIndex = index;
    }

    internal CombatParticipant AssignParticipant(IActorRef actor, CoreObject participantObject, bool isSummonedMinion = false,
                                                 int minionOwnerSubCircle = 0) {
        ParticipantActor = actor;
        ParticipantObject = participantObject;
        IsSummonedMinion = isSummonedMinion;

        // Set the CombatParticipant based on what team they are.
        if (IsHumanPlayer) {
            InitializePlayerSubCircle();
        }
        else {
            InitializeCreatureSubCircle(isSummonedMinion, minionOwnerSubCircle);
        }

        // Inform the actor that they've been added to a duel.
        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL {
            DuelActor = _duelActor.ActorRef,
            Duel = _duelActor,
            SubCircle = this,
            SlotPosition = WorldPosition,
            SlotOrientation = WorldRotation
        };
        ParticipantActor.Tell(msg);

        // We don't need to await this.
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        PlayEntranceAnimation(participantObject, actor);
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed

        return this.CombatParticipant;
    }

    internal void RemoveParticipant() {
        ParticipantActor = null;
        ParticipantObject = null;
        CombatParticipant = null;
        AddedToDuel = false;
        MinionOwnerId = 0;
        _bossOverride = null;
    }

    internal Hand DrawHand() {
        // A cheat's hand tricks wait for this hand (CombatDuelSubCircle.Cheats.cs).
        CheatHandBeforeDraw();
        var newHand = _combatDeck.GetHand();
        CheatHandAfterDraw();
        WithFusions(newHand);
        CombatParticipant.m_pHand = newHand;

        return newHand;
    }

    /// <summary>
    /// Gives a hand going to the game the wizard's fusions (SpellFusions.cs): the fused spells it can make
    /// (m_spellFusionIDList) and which cards fuse (m_fusionState).
    /// </summary>
    internal Hand WithFusions(Hand hand) {
        if (hand is null || !IsHumanPlayer || _wizard is null) {
            return hand;
        }

        if (!SpellFusions.Enabled) {
            hand.m_spellFusionIDList = [];

            return hand;
        }

        var recipes = SpellFusions.KnownRecipes(_wizard);
        hand.m_spellFusionIDList = [.. recipes.SelectMany(r => r.Outputs).Distinct()];
        SpellFusions.MarkHand(hand.m_spellList, recipes);

        return hand;
    }

    /// <summary>
    /// Fuses two cards of the current hand into the fused spell: both leave the hand (used up) and the fused card takes
    /// the place of the first one.
    /// </summary>
    internal void FuseCards(Spell first, Spell second, Spell fused) {
        _combatDeck.Fuse(first, second, fused);
    }

    /// <summary>
    /// A monster's hand for the round: the cards it did not play go back into its deck first, so it gets a whole
    /// new hand. Kept cards piled up into a hand of blades and traps it never played, and it passed every round.
    /// </summary>
    internal Hand DrawFreshHand() {
        _combatDeck.ReturnHandToDeck();

        return DrawHand();
    }

    internal Hand GetCurrentHand() {
        // As-is, no draw or refill: a discard frees a slot this turn and the client must see it open.
        return WithFusions(new() { m_spellList = _combatDeck.LastGivenHand ?? [] });
    }

    /// <summary>
    /// Appends the given spells to the current hand, created from the template IDs.
    /// </summary>
    internal void AddSpellsToHand(uint[] spellTemplateIds) {
        if (_combatDeck is null) {
            return;
        }

        foreach (var tid in spellTemplateIds ?? []) {
            var spell = SpellFactory.GetSpell(tid);
            if (spell is not null) {
                _combatDeck.AddCardToHand(spell);
            }
        }
    }

    /// <summary>
    /// Puts copies of a spell that is not in the deck into the current hand, as many as fit (.draw).
    /// </summary>
    /// <returns>How many cards were added.</returns>
    internal int DrawExtraCards(uint spellTemplateId, int amount) {
        if (_combatDeck is null) {
            return 0;
        }

        var added = 0;
        while (added < amount && _combatDeck.HandRoom > 0) {
            var spell = SpellFactory.GetSpell(spellTemplateId);
            if (spell is null) {
                break;
            }

            _combatDeck.AddExtraCardToHand(spell);
            added++;
        }

        return added;
    }

    /// <summary>
    /// How many more cards fit in the current hand.
    /// </summary>
    internal int HandRoom => _combatDeck?.HandRoom ?? 0;

    /// <summary>The cards this circle's deck holds for the battle (empty before its deck is made).</summary>
    internal List<(uint Id, int Copies)> DeckCards => _combatDeck?.AllCards.ToList() ?? [];

    /// <summary>
    /// Empties the current hand.
    /// </summary>
    internal void ClearHand() {
        _combatDeck?.ClearHand();
    }

    /// <summary>
    /// Sets this participant's pips to exactly the given count of generic pips, no power pips, capped at
    /// the max.
    /// </summary>
    internal void SetPips(int count) {
        if (CombatParticipant is null) {
            return;
        }

        CombatParticipant.m_pipCount.m_genericPips = (byte) Math.Clamp(count, 0, MAX_PIP_COUNT);
        CombatParticipant.m_pipCount.m_powerPips = 0;
    }

    internal void DiscardCard(Spell spell) {
        _combatDeck.Discard(spell);
    }

    internal void ConsumeCard(Spell spell) {
        _combatDeck.ConsumeCard(spell);
    }

    internal Spell GetSpellFromLastHand(byte index) {
        if (_combatDeck.LastGivenHand is null || index >= _combatDeck.LastGivenHand.Count) {
            return null;
        }

        return _combatDeck.LastGivenHand[index];
    }

    // .overdose: the wizard's battles start with Quickening already cast on them.
    private bool _overdoseApplied;
    private static readonly Lazy<SpellTemplate> s_quickening = new(() => {
        var spells = SpellFactory.AllSpellTemplates().Select(t => t.Template).Where(t => t is not null && !t.m_Treasure).ToList();

        bool Named(SpellTemplate t, string word) => ((string) t.m_name ?? "").Contains(word, StringComparison.OrdinalIgnoreCase)
            || ((string) t.m_displayName ?? "").Contains(word, StringComparison.OrdinalIgnoreCase);

        // The internal name can differ from the card's name, so the ID list (which knows the card names) is asked first.
        var fromCatalog = IdCatalog.Search(IdCatalogKind.Spell, "Quickening", 20)
            .Select(e => CoreObjectFactory.GetCoreTemplate((uint) e.Id) as SpellTemplate)
            .Where(t => t?.m_effects is { Count: > 0 })
            .OrderBy(t => t.m_Treasure)
            .FirstOrDefault();

        return fromCatalog
            ?? spells.FirstOrDefault(t => string.Equals((string) t.m_name, "Quickening", StringComparison.OrdinalIgnoreCase))
            ?? spells.FirstOrDefault(t => Named(t, "Quickening"))
            ?? spells.FirstOrDefault(t => Named(t, "Quicken"));
    });

    private void ApplyOverdoseOnce() {
        if (_overdoseApplied || _wizard?.Overdose != true) {
            return;
        }

        _overdoseApplied = true;
        try {
            if (s_quickening.Value is not { } quickening) {
                Logger.Warning("Overdose: no Quickening spell was found.");

                return;
            }

            var effects = quickening.m_effects ?? [];
            Logger.Information("Overdose: {0} starts the battle with {1} ({2}).", Logger.Args(_wizard.CharId,
                (string) quickening.m_name, string.Join(", ", effects.Select(e => $"{e?.m_effectType} {e?.m_effectParam}"))));
            foreach (var effect in effects) {
                // A copy, so nothing changes the shared spell. Effects the battle can't take on are skipped.
                if (effect is null || effect.m_effectTarget == kEffectTarget.kGlobal) {
                    continue;
                }

                CombatEffectApplicator.ApplyEffect(effect with { m_effectTarget = kEffectTarget.kSelf }, [], this, [this]);
            }
        }
        catch (Exception e) {
            // Never let this take the battle (or the server) down.
            Logger.Error("Overdose failed for {0}: {1}", Logger.Args(_wizard.CharId, e.ToString()));
        }
    }

    /// <summary>
    /// The round's pips, then Archmastery. <paramref name="highestArchmastery"/> is the most Archmastery anyone
    /// in the battle has.
    /// </summary>
    internal void DoPipGain(float highestArchmastery) {
        GainPips();
        RefillLightAndShadow();
        if (ArchmasteryActive) {
            ArchmasteryRound(highestArchmastery);
        }
    }

    /// <summary>
    /// .lightnshadow on: every free or normal pip slot becomes a power pip, shadow pips fill up and mana is full.
    /// School pips are kept.
    /// </summary>
    private void RefillLightAndShadow() {
        if (_wizard is null || !BattleModes.LightAndShadow.IsOn(_wizard.CharId)) {
            return;
        }

        var pips = CombatParticipant.m_pipCount;
        pips.m_powerPips += pips.m_genericPips;
        pips.m_genericPips = 0;
        if (TotalPips(pips) < MAX_PIP_COUNT) {
            pips.m_powerPips += (byte) (MAX_PIP_COUNT - TotalPips(pips));
        }

        _cheatShadowMagic = true;
        var shadow = ShownShadowSlots(MaxShadowPips);
        pips.m_shadowPips = (byte) Math.Max(pips.m_shadowPips, shadow);

        var fullMana = ParticipantGameStats.m_baseMana;
        if (fullMana > 0 && ParticipantGameStats.m_currentMana < fullMana) {
            if (FightsWithCopy) {
                ParticipantGameStats.m_currentMana = fullMana;
            }
            else {
                _wizard.UpdateMana(fullMana);
            }
            ParticipantActor.Tell(new WIZARD_12_PROTOCOL.MSG_UPDATEMANA {
                Mana = fullMana,
                MaxMana = ParticipantGameStats.GetClientTypeAlternative().m_baseMana,
                DisplayDiff = 1,
            });
        }
    }

    /// <summary>
    /// How this round's pip came, as the game's CombatParticipant::PipAquiredByEnum (MSG_COMBATPIPS m_acq): 0 none
    /// (every slot full), 1 a pip, 2 a power pip.
    /// </summary>
    internal uint PipAcquired { get; private set; }

    private void GainPips() {
        PipAcquired = 0;
        ApplyOverdoseOnce();

        // Shadow pips sit in their own slots, so they roll whether or not the normal slots are full.
        RollShadowPip();

        // If the participant has the maximum amount of pips, do not gain any more (but maybe convert one).
        var pipCount = CombatParticipant.m_pipCount;
        if (TotalPips(pipCount) >= MAX_PIP_COUNT) {
            if (!ArchmasteryActive) {
                ConvertToSchoolPip();
            }

            return;
        }

        // Randomizer mode rolls how many pips come this round; otherwise it is one.
        var gains = Randomization.Randomizer.RandomizePips ? Randomization.Randomizer.RollPipGain() : 1;

        // Never leave someone with no pips at all, or nothing in their hand can be cast.
        if (gains == 0 && TotalPips(pipCount) == 0) {
            gains = 1;
        }

        // A cheat's pip gain (0: none, as it says).
        if (CheatPipGains() is { } cheatGains) {
            gains = cheatGains;
        }
        // GainSchoolPips: the archmastery gauge fills by SchoolPipChance each round; once full, the next pip
        // comes as a school pip, no stats needed.
        var schoolGauge = ArchmasterySchool != 0 && !ArchmasteryActive;
        if (schoolGauge && _schoolGauge < GAUGE_FULL) {
            _schoolGauge = Math.Min(GAUGE_FULL, _schoolGauge + s_schoolPipChance);
        }

        for (var i = 0; i < gains; i++) {
            if (TotalPips(pipCount) >= MAX_PIP_COUNT) {
                return;
            }

            if (schoolGauge && _schoolGauge >= GAUGE_FULL && SchoolPipTarget() is { } gainSchool) {
                SetSchoolPips(pipCount, gainSchool, (byte) (SchoolPips(pipCount, gainSchool)!.Value + 1));
                _schoolGauge = 0;

                continue;
            }

            var gainedPowerPip = CheatPowerPip() ?? DeterminePowerPipGain();
            if (gainedPowerPip) {
                pipCount.m_powerPips++;
                PipAcquired = 2;
            }
            else {
                pipCount.m_genericPips++;
                PipAcquired = Math.Max(PipAcquired, 1u);
            }
        }
    }

    /// <summary>
    /// Every pip slot in use: generic, power and school pips.
    /// </summary>
    internal static int TotalPips(PipCount pips)
        => pips.m_genericPips + pips.m_powerPips + pips.m_balancePips + pips.m_deathPips + pips.m_firePips
           + pips.m_icePips + pips.m_lifePips + pips.m_mythPips + pips.m_stormPips;

    /// <summary>
    /// [Battle] SchoolPips: with every pip slot full, a round turns one power pip into a school pip of the
    /// participant's own school. School pips pay for the school pip cost some spells have.
    /// </summary>
    private void ConvertToSchoolPip() {
        var pipCount = CombatParticipant.m_pipCount;
        if (!s_schoolPips || pipCount.m_powerPips == 0) {
            return;
        }

        if (SchoolPipTarget() is not { } school) {
            return;
        }

        pipCount.m_powerPips--;
        SetSchoolPips(pipCount, school, (byte) (SchoolPips(pipCount, school)!.Value + 1));
    }

    // [Battle] GainSchoolPips: a wizard's new pip can come as a school pip (SchoolPipChance %), no stats needed.
    private static bool s_gainSchoolPips => ConfigurationManager.GetValue("Battle.GainSchoolPips", false);
    private static int s_schoolPipChance => Math.Clamp(ConfigurationManager.GetValue("Battle.SchoolPipChance", 25), 0, 100);
    // [Battle] RandomSchoolPips: school pips come in a random school instead of the participant's own.
    private static bool s_randomSchoolPips => ConfigurationManager.GetValue("Battle.RandomSchoolPips", false);
    // [Battle] NaturalShadowPips: wizards get shadow pips without the shadow pip rating stat.
    private static bool s_naturalShadowPips => ConfigurationManager.GetValue("Battle.NaturalShadowPips", false);
    private const int NATURAL_SHADOW_PIP_CHANCE = 25;
    // [Battle] ShadowMagicNeedsQuest: like the game, a wizard has no shadow magic until "Shadow Dancer" (Moon Cliffs,
    // Khrysalis, the quest that teaches the first shadow spell) is done, or gear, jewels or pets give shadow pip rating.
    private static bool s_shadowMagicNeedsQuest => ConfigurationManager.GetValue("Battle.ShadowMagicNeedsQuest", true);
    internal static bool ShadowMagicNeedsQuest => s_shadowMagicNeedsQuest;
    internal const string SHADOW_MAGIC_QUEST = "KR-MOON-C14-001";
    // [Battle] NaturalShadowPipLimit: the most shadow pips the gauge gives on its own (2, like the game). Spells,
    // cheats and commands can give more, up to the shadow pip limits. 0 means no limit of its own. A boss with its own
    // shadow pip count (cheat file or Bosses tab) keeps it.
    private static int s_naturalShadowPipLimit => Math.Clamp(ConfigurationManager.GetValue("Battle.NaturalShadowPipLimit", 2), 0, NO_SHADOW_LIMIT);

    /// <summary>
    /// The school a new school pip goes to: a random one with RandomSchoolPips, else the participant's own
    /// (null when they have no primary school).
    /// </summary>
    private MagicSchool? SchoolPipTarget() {
        if (s_randomSchoolPips) {
            return s_pipSchools[Random.Shared.Next(s_pipSchools.Length)];
        }

        // The school picked for the gauge in the deck, else the participant's own. The deck's pick counts for the
        // [Battle] SchoolPips conversion too, when Archmastery is off.
        foreach (var id in new[] { (uint) (CheatSchoolNow ?? MagicSchool.None), ArchmasterySchool, _deckArchmasterySchool, ParticipantGameStats.m_schoolID, OwnOrbSchool }) {
            var school = (MagicSchool) id;
            if (id != 0 && SchoolPips(CombatParticipant.m_pipCount, school) is not null) {
                return school;
            }
        }

        return null;
    }

    // [Battle] ShadowPips: shadow pips, which shadow spells cost, kept in their own slots.
    private static bool s_shadowPips => ConfigurationManager.GetValue("Battle.ShadowPips", true);
    // 0 means no limit (up to NO_SHADOW_LIMIT, which keeps the count inside a byte).
    private const int NO_SHADOW_LIMIT = 50;
    private static int s_playerMaxShadowPips => ShadowLimit(ConfigurationManager.GetValue("Battle.PlayerShadowPipLimit", 0));
    private static int s_creatureMaxShadowPips => ShadowLimit(ConfigurationManager.GetValue("Battle.CreatureShadowPipLimit", 0));

    // [Battle] PlayerShadowPipMin: the fewest shadow pips a wizard holds; they top back up each round.
    private static int s_playerMinShadowPips => Math.Clamp(ConfigurationManager.GetValue("Battle.PlayerShadowPipMin", 0), 0, NO_SHADOW_LIMIT);
    // [Battle] CreatureShadowPips: creatures can get shadow pips at all.
    private static bool s_creatureShadowPips => ConfigurationManager.GetValue("Battle.CreatureShadowPips", true);
    // [Battle] RandomCreatureShadowPips: each creature, each battle, has CreatureShadowMagicChance % to get shadow magic.
    private static bool s_randomCreatureShadowPips => ConfigurationManager.GetValue("Battle.RandomCreatureShadowPips", false);
    private static int s_creatureShadowMagicChance => Math.Clamp(ConfigurationManager.GetValue("Battle.CreatureShadowMagicChance", 50), 0, 100);
    // [Randomizer] RandomizeShadowPips: each wizard's shadow pip limit is rolled (1 to 5) from the seed, and
    // each creature gets shadow magic at random.
    private static bool s_randomizeShadowPips => Randomization.Randomizer.Enabled && !Randomization.Randomizer.Tame && ConfigurationManager.GetValue("Randomizer.RandomizeShadowPips", false);
    private const int RANDOM_SHADOW_LIMIT_MAX = 5;
    private bool? _creatureRolledShadowMagic;

    // A boss whose cheat file sets ShadowPips (BossCheats.cs) holds that many, whatever the creature settings say.
    // ShadowPips from the app's Bosses tab (BossOverrides.cs) wins over the cheat file; 0 there means none.
    private (int Most, int Chance) BossShadowPips {
        get {
            if (_wizard is not null || ParticipantObject is null) {
                return (0, 0);
            }

            var cheat = BossCheats.ShadowPipsOf(ParticipantObject.m_templateID);
            if (_bossOverride?.ShadowPips is { } most) {
                var chance = _bossOverride.ShadowPipChance ?? (cheat.Most > 0 ? cheat.Chance : 25);

                return most > 0 ? (Math.Min(most, NO_SHADOW_LIMIT), Math.Clamp(chance, 0, 100)) : (0, 0);
            }

            return cheat;
        }
    }

    // The app's Bosses tab set ShadowPips to 0: this boss never gets shadow pips.
    private bool BossHasNoShadowPips => _wizard is null && _bossOverride?.ShadowPips is <= 0;

    /// <summary>
    /// Whether a beguile (mind control) may take this participant over: a boss set to Beguilable: No in the Bosses tab
    /// says no (CombatResolver.MindEffects.cs).
    /// </summary>
    internal bool CanBeBeguiled => _wizard is not null || _bossOverride?.Beguilable != false;

    private int MaxShadowPips => _wizard is null ? BossShadowPips.Most > 0 ? BossShadowPips.Most : s_creatureMaxShadowPips
        : ParticipantGameStats?.m_shadowPipSlots is int slots and > 0 ? Math.Min(slots, NO_SHADOW_LIMIT)
        : s_randomizeShadowPips ? 1 + Randomization.Randomizer.PickIndex(_wizard, "ShadowPipLimit", 0, RANDOM_SHADOW_LIMIT_MAX)
        : s_playerMaxShadowPips;

    private bool CreatureHasShadowMagic {
        get {
            if (!s_creatureShadowPips && !s_randomizeShadowPips) {
                return false;
            }

            if (!s_randomCreatureShadowPips && !s_randomizeShadowPips) {
                return true;
            }

            _creatureRolledShadowMagic ??= Random.Shared.Next(100) < s_creatureShadowMagicChance;

            return _creatureRolledShadowMagic.Value;
        }
    }

    private static int ShadowLimit(int value) => value <= 0 ? NO_SHADOW_LIMIT : Math.Min(value, NO_SHADOW_LIMIT);

    /// <summary>
    /// The most shadow pips the gauge gives on its own: [Battle] NaturalShadowPipLimit, under the shadow pip limit.
    /// </summary>
    private int NaturalMaxShadowPips {
        get {
            var max = MaxShadowPips;
            // Bosses with their own count, and wizards given their own slots (.sp slots), fill all of them.
            if (s_naturalShadowPipLimit <= 0 || BossShadowPips.Most > 0 || ParticipantGameStats?.m_shadowPipSlots > 0) {
                return max;
            }

            return Math.Min(max, s_naturalShadowPipLimit);
        }
    }

    // The shadow pip slots the client lays out for a limit.
    private static int ShownShadowSlots(int max) => max >= NO_SHADOW_LIMIT ? SHOWN_SHADOW_SLOTS_WITHOUT_LIMIT : Math.Max(max, 1);

    /// <summary>
    /// Whether a wizard has earned shadow magic like the game: "Shadow Dancer" done, or shadow pip rating from gear,
    /// jewels or pets. Always true with [Battle] ShadowMagicNeedsQuest off.
    /// </summary>
    internal static bool EarnedShadowMagic(Wizard wizard, ServerWizGameStats stats) {
        if (!s_shadowMagicNeedsQuest || wizard is null) {
            return true;
        }

        if (stats is not null && stats.m_bonusShadowPipRating > 0) {
            return true;
        }

        if (wizard.GameStats?.m_shadowQuestDone == true) {
            return true;
        }

        if (!wizard.HasCompletedQuest(SHADOW_MAGIC_QUEST)) {
            return false;
        }

        // Done before this check existed: remember it, so the shadow slots show at login too.
        wizard.MarkShadowQuestDone();

        return true;
    }

    // The level table's shadow pip rating (from level 90 in the game's data), once a wizard has shadow magic.
    private float LevelShadowPipRating() {
        if (_wizard is null || ParticipantGameStats is null) {
            return 0;
        }

        return Shared.Character.MagicLevelsConfig.GetPlayerLevelInfo((MagicSchool) ParticipantGameStats.m_schoolID, ParticipantGameStats.Level)?.m_shadowPipRating ?? 0f;
    }
    private static int s_shadowPipChance => Math.Clamp(ConfigurationManager.GetValue("Battle.ShadowPipChance", 0), 0, 100);

    /// <summary>
    /// Each round, maybe gives a shadow pip. The chance is ShadowPipChance if set, else the participant's own
    /// shadow pip rating (from level and gear) as a percent.
    /// </summary>
    private void RollShadowPip() {
        var pipCount = CombatParticipant.m_pipCount;
        var max = MaxShadowPips;
        if (!HasShadowMagic) {
            return;
        }

        // [Battle] PlayerShadowPipMin: a wizard never holds fewer shadow pips than this.
        if (_wizard is not null && pipCount.m_shadowPips < Math.Min(s_playerMinShadowPips, max)) {
            pipCount.m_shadowPips = (byte) Math.Min(s_playerMinShadowPips, max);
        }

        // [Battle] NaturalShadowPipLimit: the gauge stops here; more only come from spells and cheats.
        if (pipCount.m_shadowPips >= NaturalMaxShadowPips) {
            return;
        }

        // The chance fills the shadow gauge each round; a full gauge (GAUGE_FULL) gives the pip.
        _shadowGauge += ShadowPipChance();
        if (_shadowGauge >= GAUGE_FULL) {
            _shadowGauge -= GAUGE_FULL;
            pipCount.m_shadowPips++;
        }
    }

    private int ShadowPipChance() {
        var chance = s_shadowPipChance > 0
            ? s_shadowPipChance
            : (int) Math.Round(ParticipantGameStats.m_shadowPipRating + ParticipantGameStats.m_bonusShadowPipRating + LevelShadowPipRating());
        if ((s_naturalShadowPips || HasOwnShadowMagic) && _wizard is not null && chance <= 0) {
            chance = NATURAL_SHADOW_PIP_CHANCE;
        }
        if (_wizard is null && chance <= 0 && BossShadowPips.Most > 0) {
            chance = BossShadowPips.Chance;
        }

        return Math.Clamp(chance, 0, (int) GAUGE_FULL);
    }

    // Shadow and archmastery (school pip) gauges, 0 to GAUGE_FULL, shown around the pip slots.
    private const float GAUGE_FULL = 100f;
    // How many shadow pip slots the client lays out when there is no limit.
    private const int SHOWN_SHADOW_SLOTS_WITHOUT_LIMIT = 5;
    private float _shadowGauge;
    private float _schoolGauge;

    // The changes from the app's Bosses tab for the creature in this circle (BossOverrides.cs), or null.
    private BossOverrides.BossOverride _bossOverride;

    /// <summary>
    /// The school the archmastery gauge fills toward, as the client wants it (0 when none).
    /// </summary>
    internal uint ArchmasterySchool {
        get {
            if (_wizard is null) {
                // A creature with Archmastery fills toward its own school (one of the seven; Shadow and the Astral
                // schools have no school pips).
                var own = CheatSchoolNow ?? (MagicSchool) CombatParticipant.m_primaryMagicSchoolID;
                return ArchmasteryActive && Archmastery.Schools.Contains(own) ? (uint) own : 0;
            }

            return !(s_gainSchoolPips || ArchmasteryActive) ? 0
                : CheatSchoolNow is { } cheatSchool && Archmastery.Schools.Contains(cheatSchool) ? (uint) cheatSchool
                : IsOrbSchool(_deckArchmasterySchool) ? _deckArchmasterySchool : OwnOrbSchool;
        }
    }

    // Only the seven schools have school pips and a Power Orb icon. Anything else (0, an old deck value, a school the game
    // has no orb for) left the orb blank and no school pip ever came.
    private static bool IsOrbSchool(uint school) => school != 0 && Archmastery.Schools.Contains((MagicSchool) school);

    // The wizard's own school for the orb: the battle stats', else the stats' school, else the wizard's.
    private uint OwnOrbSchool {
        get {
            if (IsOrbSchool(ParticipantGameStats?.m_schoolID ?? 0)) {
                return ParticipantGameStats.m_schoolID;
            }

            if (ParticipantGameStats is { } stats && IsOrbSchool((uint) stats.MagicSchool)) {
                return (uint) stats.MagicSchool;
            }

            var own = _wizard?.MagicSchoolBehavior?.MagicSchool ?? MagicSchool.None;

            return IsOrbSchool((uint) own) ? (uint) own : 0;
        }
    }

    // The school picked for the gauge in the equipped deck (or on the orb this battle), or 0 when none was picked.
    private uint _deckArchmasterySchool;

    internal static bool SchoolGaugeOn => s_gainSchoolPips || Archmastery.Enabled;

    private DeckBehavior EquippedDeck(out int deckSize) {
        deckSize = 0;
        var equipment = _wizard?.EquipmentBehavior;
        var deckSlot = equipment?.SlotList?.FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck);
        var deckItem = deckSlot?.ItemId is null ? null
            : equipment.EquippedItems?.FirstOrDefault(i => i.m_globalID == deckSlot.ItemId);
        if (deckItem is null || !CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deckItem, out var deck)) {
            return null;
        }

        var template = CoreObjectFactory.GetCoreTemplate(deckItem.m_templateID);
        deckSize = template?.m_behaviors?.OfType<DeckBehaviorTemplate>().FirstOrDefault()?.m_maxSpells ?? 0;

        return deck;
    }

    // The deck's pick as one of the seven schools (Archmastery.ToSchoolId), or 0 for "my own school".
    private uint DeckArchmasterySchool() => Archmastery.ToSchoolId(EquippedDeck(out _)?.m_archmasterySchool ?? 0) ?? 0;

    /// <summary>
    /// The school picked on the Power Orb mid-battle (or on the deck while in battle): new school pips come in it
    /// from the next round. 0 goes back to the wizard's own school.
    /// </summary>
    internal void SetArchmasterySchool(uint school) {
        if (_wizard is null) {
            return;
        }

        _deckArchmasterySchool = Archmastery.ToSchoolId(school) ?? 0;
        CombatParticipant.m_archmasterySchool = ArchmasterySchool;
        CombatParticipant.m_archmasteryFlags = ArchmasterySchool != 0 ? Archmastery.ALL_SCHOOL_FLAGS : 0;
        Logger.Information("Archmastery school for {0} is now {1}.", Logger.Args(_wizard.CharId, (MagicSchool) ArchmasterySchool));
    }

    internal float ArchmasteryPoints => ArchmasterySchool == 0 ? 0
        : ArchmasteryActive ? Math.Min(_archmasteryPower, 1f) * GAUGE_FULL
        : _schoolGauge;

    // [Archmastery] Like the game: the Power Orb fills each round, fastest for whoever has the most Archmastery in
    // the battle (see Archmastery.cs). Each point of power turns a power pip into a school pip; with 3 points left,
    // a white pip becomes a power pip.
    private float _archmasteryPower;
    private float? _archmasteryRating;
    private float? _archmasteryEfficiency;

    private bool ArchmasteryActive => Archmastery.Enabled && ArchmasteryRating > 0;

    /// <summary>
    /// This combatant's Archmastery: the level table from level 50, [Archmastery] BonusRating, gear, jewels and pets
    /// for wizards; the creature's own stats for creatures.
    /// </summary>
    internal float ArchmasteryRating {
        get {
            // A creature's school and level are on its participant, which may not be made yet.
            if (!Archmastery.Enabled || ParticipantGameStats is null || (_wizard is null && CombatParticipant is null)) {
                return 0;
            }

            return _archmasteryRating ??= ComputeArchmasteryRating();
        }
    }

    private float ComputeArchmasteryRating() {
        try {
            var isPlayer = _wizard is not null;
            var school = isPlayer ? (MagicSchool) (OwnOrbSchool is var own and not 0 ? own : ParticipantGameStats.m_schoolID)
                : (MagicSchool) CombatParticipant.m_primaryMagicSchoolID;
            var level = isPlayer ? ParticipantGameStats.Level : CombatParticipant.m_mobLevel;
            var rating = Archmastery.RatingOf(ParticipantGameStats, school, level, isPlayer);
            if (rating > 0) {
                Logger.Debug("Archmastery for {0} (level {1}): {2}.", Logger.Args(SlotName, level, rating));
            }

            return rating;
        }
        catch (Exception e) {
            Logger.Error("Archmastery could not be worked out for {0}: {1}", Logger.Args(SlotName, e.Message));

            return 0;
        }
    }

    /// <summary>
    /// "Power Orb Efficiency": 100% outside PvP; in PvP, how full the main deck is of PvP cards.
    /// </summary>
    private float ArchmasteryEfficiency {
        get {
            if (_archmasteryEfficiency is { } known) {
                return known;
            }

            try {
                var pvp = _duelActor.Duel.m_bPVP;
                var size = 0;
                var deck = pvp && _wizard is not null ? EquippedDeck(out size) : null;
                _archmasteryEfficiency = Archmastery.Efficiency(pvp, deck, size);
            }
            catch (Exception e) {
                Logger.Error("Power Orb efficiency could not be worked out for {0}: {1}", Logger.Args(SlotName, e.Message));
                _archmasteryEfficiency = 1f;
            }

            return _archmasteryEfficiency.Value;
        }
    }

    private void ArchmasteryRound(float highest) {
        _archmasteryPower = Math.Min(Archmastery.MAX_POWER,
            _archmasteryPower + Archmastery.FillThisRound(ArchmasteryRating, highest, ArchmasteryEfficiency));

        // Power pips turn into school pips first, a point of power each.
        var pipCount = CombatParticipant.m_pipCount;
        while (_archmasteryPower >= 1f && pipCount.m_powerPips > 0 && SchoolPipTarget() is { } school) {
            pipCount.m_powerPips--;
            SetSchoolPips(pipCount, school, (byte) (SchoolPips(pipCount, school)!.Value + 1));
            _archmasteryPower -= 1f;
        }

        // Then, with enough power left, a white pip turns into a power pip.
        var powerPipCost = Archmastery.PowerPipCost;
        if (_archmasteryPower >= powerPipCost && pipCount.m_genericPips > 0) {
            pipCount.m_genericPips--;
            pipCount.m_powerPips++;
            _archmasteryPower -= powerPipCost;
        }

        CombatParticipant.m_archmasteryPoints = ArchmasteryPoints;
    }

    /// <summary>
    /// Fills in what the client needs to lay out shadow pip slots and draw the shadow gauge. Wizards get
    /// shadow magic unlocked whenever shadow pips are on.
    /// </summary>
    internal void ApplyPipGauges(WizGameStats stats) {
        if (stats is null) {
            return;
        }

        // The game only builds the Power Orb (and its school picker ring) when the battle stats show Archmastery,
        // (1 + percent) * base + bonus above 0.01. The server's own rating goes in whole so the two always agree.
        stats.m_archmasteryBase = ArchmasteryRating;
        stats.m_archmasteryBonusFlat = 0;
        stats.m_archmasteryBonusPercentage = 0;

        // .mastery and .allknowing: the game decides which cards a wizard can afford from these, so they are sent too.
        foreach (var school in IsAllKnowing ? _cheatMasteries.Concat(Commands.Protocols.CommandPipProtocol.Schools.Select(s => (uint) s)) : _cheatMasteries) {
            switch ((MagicSchool) school) {
                case MagicSchool.Storm: stats.m_stormMastery = Math.Max(stats.m_stormMastery, 1); break;
                case MagicSchool.Fire: stats.m_fireMastery = Math.Max(stats.m_fireMastery, 1); break;
                case MagicSchool.Ice: stats.m_iceMastery = Math.Max(stats.m_iceMastery, 1); break;
                case MagicSchool.Myth: stats.m_mythMastery = Math.Max(stats.m_mythMastery, 1); break;
                case MagicSchool.Life: stats.m_lifeMastery = Math.Max(stats.m_lifeMastery, 1); break;
                case MagicSchool.Death: stats.m_deathMastery = Math.Max(stats.m_deathMastery, 1); break;
                case MagicSchool.Balance: stats.m_balanceMastery = Math.Max(stats.m_balanceMastery, 1); break;
            }
        }

        if (!HasShadowMagic) {
            return;
        }

        stats.m_shadowMagicUnlocked = true;
        stats.m_shadowPipMax = Math.Max(ShownShadowSlots(NaturalMaxShadowPips),
            CombatParticipant?.m_pipCount?.m_shadowPips ?? 0);
        stats.m_shadowPipRating = ShadowPipChance();
        stats.m_shadowPipRateAccumulated = _shadowGauge;
        stats.m_shadowPipRateThreshold = GAUGE_FULL;
        stats.m_shadowPipRatePercentage = (int) _shadowGauge;
    }

    /// <summary>
    /// Shown shadow pip slots in the settings the server uses, for the login stats.
    /// </summary>
    internal static int ShownPlayerShadowSlots
        => ShownShadowSlots(s_naturalShadowPipLimit > 0 ? Math.Min(s_playerMaxShadowPips, s_naturalShadowPipLimit) : s_playerMaxShadowPips);

    internal static bool ShadowPipsOn => s_shadowPips;

    // A wizard who used .intothedarkness has shadow magic of their own, whatever the toggles say.
    private bool HasOwnShadowMagic => _wizard is not null && ParticipantGameStats?.m_shadowMagicUnlocked == true;

    // .pip give shadow: shadow slots for the rest of this battle, so the given pips show on the circle.
    private bool _cheatShadowMagic;

    private bool HasShadowMagic => _cheatShadowMagic
        || (_wizard is null ? s_shadowPips && !BossHasNoShadowPips && (CreatureHasShadowMagic || BossShadowPips.Most > 0)
                            : (s_shadowPips && EarnedShadowMagic(_wizard, ParticipantGameStats)) || HasOwnShadowMagic);

    private static readonly MagicSchool[] s_pipSchools = [
        MagicSchool.Balance, MagicSchool.Death, MagicSchool.Fire, MagicSchool.Ice,
        MagicSchool.Life, MagicSchool.Myth, MagicSchool.Storm,
    ];

    private static byte? SchoolPips(PipCount pips, MagicSchool school) => school switch {
        MagicSchool.Balance => pips.m_balancePips,
        MagicSchool.Death   => pips.m_deathPips,
        MagicSchool.Fire    => pips.m_firePips,
        MagicSchool.Ice     => pips.m_icePips,
        MagicSchool.Life    => pips.m_lifePips,
        MagicSchool.Myth    => pips.m_mythPips,
        MagicSchool.Storm   => pips.m_stormPips,
        _ => null,
    };

    /// <summary>
    /// A spell's pip change (kModifyPowerPips, kModifyShadowPips, kModifySchoolPips): above 0 gives, below 0 takes.
    /// Gains fill free pip slots, then turn normal pips into the kind given, never past the 7 slots.
    /// </summary>
    /// <param name="school">For school pips, the school; null for power pips.</param>
    internal void ChangePips(MagicSchool? school, int amount, bool shadow = false) {
        if (CombatParticipant?.m_pipCount is not { } pips || amount == 0) {
            return;
        }

        if (shadow) {
            var max = Math.Max(1, MaxShadowPips >= NO_SHADOW_LIMIT ? SHOWN_SHADOW_SLOTS_WITHOUT_LIMIT : MaxShadowPips);
            pips.m_shadowPips = (byte) Math.Clamp(pips.m_shadowPips + amount, 0, Math.Max(max, pips.m_shadowPips));

            return;
        }

        byte Get() => school is { } s ? SchoolPips(pips, s) ?? 0 : pips.m_powerPips;
        void Set(int value) {
            if (school is { } s) {
                SetSchoolPips(pips, s, (byte) value);
            }
            else {
                pips.m_powerPips = (byte) value;
            }
        }

        if (school is { } known && SchoolPips(pips, known) is null) {
            return;
        }

        if (amount < 0) {
            Set(Math.Max(0, Get() + amount));

            return;
        }

        for (var i = 0; i < amount; i++) {
            if (TotalPips(pips) < MAX_PIP_COUNT) {
                Set(Get() + 1);
            }
            else if (pips.m_genericPips > 0) {
                pips.m_genericPips--;
                Set(Get() + 1);
            }
            else {
                break;
            }
        }
    }

    private static void SetSchoolPips(PipCount pips, MagicSchool school, byte value) {
        switch (school) {
            case MagicSchool.Balance: pips.m_balancePips = value; break;
            case MagicSchool.Death:   pips.m_deathPips = value; break;
            case MagicSchool.Fire:    pips.m_firePips = value; break;
            case MagicSchool.Ice:     pips.m_icePips = value; break;
            case MagicSchool.Life:    pips.m_lifePips = value; break;
            case MagicSchool.Myth:    pips.m_mythPips = value; break;
            case MagicSchool.Storm:   pips.m_stormPips = value; break;
        }
    }

    // The school pips a spell costs, school by school.
    private static IEnumerable<(MagicSchool School, byte Cost)> SchoolPipCosts(SpellRank rank) {
        if (rank is null) {
            yield break;
        }

        yield return (MagicSchool.Balance, rank.m_balancePips);
        yield return (MagicSchool.Death, rank.m_deathPips);
        yield return (MagicSchool.Fire, rank.m_firePips);
        yield return (MagicSchool.Ice, rank.m_icePips);
        yield return (MagicSchool.Life, rank.m_lifePips);
        yield return (MagicSchool.Myth, rank.m_mythPips);
        yield return (MagicSchool.Storm, rank.m_stormPips);
    }

    /// <summary>
    /// Whether the participant has the school pips a spell costs.
    /// </summary>
    internal bool HasSchoolPipsForSpell(Spell spell)
        => (s_anySchoolPips
               ? s_pipSchools.Sum(school => SchoolPips(CombatParticipant.m_pipCount, school) ?? 0)
                 >= SchoolPipCosts(spell.m_pipCost).Sum(c => c.Cost)
               : SchoolPipCosts(spell.m_pipCost).All(c => c.Cost == 0 || (SchoolPips(CombatParticipant.m_pipCount, c.School) ?? 0) >= c.Cost))
           && (spell.m_pipCost is null || CombatParticipant.m_pipCount.m_shadowPips >= spell.m_pipCost.m_shadowPips);

    // [Battle] AnySchoolPips: a school pip of any school pays for any school's pip cost.
    private static bool s_anySchoolPips => ConfigurationManager.GetValue("Battle.AnySchoolPips", false);

    /// <summary>
    /// Spends the school pips a spell costs.
    /// </summary>
    internal void DeductSchoolPips(Spell spell) {
        var pipCount = CombatParticipant.m_pipCount;
        if (spell.m_pipCost is { m_shadowPips: > 0 } rank) {
            pipCount.m_shadowPips = (byte) Math.Max(0, pipCount.m_shadowPips - rank.m_shadowPips);
        }

        var unpaid = 0;
        foreach (var (school, cost) in SchoolPipCosts(spell.m_pipCost)) {
            if (cost > 0 && SchoolPips(pipCount, school) is { } have) {
                SetSchoolPips(pipCount, school, (byte) Math.Max(0, have - cost));
                unpaid += Math.Max(0, cost - have);
            }
        }

        // With AnySchoolPips, what the spell's own schools could not pay comes from the other schools, the
        // fullest first.
        while (s_anySchoolPips && unpaid > 0) {
            var fullest = s_pipSchools.OrderByDescending(school => SchoolPips(pipCount, school) ?? 0).First();
            var have = SchoolPips(pipCount, fullest) ?? 0;
            if (have == 0) {
                break;
            }

            var take = Math.Min(have, unpaid);
            SetSchoolPips(pipCount, fullest, (byte) (have - take));
            unpaid -= take;
        }
    }

    // .mastery: schools this wizard counts as mastering for the rest of this battle.
    private readonly HashSet<uint> _cheatMasteries = [];

    /// <summary>
    /// .mastery: this wizard counts as mastering the school for the rest of this battle.
    /// </summary>
    internal void GrantMastery(MagicSchool school) => _cheatMasteries.Add((uint) school);

    // .allknowing on: mastery of every school in every battle.
    private bool IsAllKnowing => _wizard is not null && BattleModes.AllKnowing.IsOn(_wizard.CharId);

    /// <summary>
    /// .pip give: adds pips for the rest of this battle. Normal, power and school pips share the 7 slots: they
    /// fill empty slots first, then turn normal pips into the asked kind. Shadow pips go in their own slots.
    /// </summary>
    /// <param name="kind">"light", "power", "shadow", "all" (power and shadow) or a school name.</param>
    /// <param name="amount">How many, or -1 for as many as fit.</param>
    /// <returns>What changed, for the chat window.</returns>
    internal string GivePips(string kind, int amount) {
        var pips = CombatParticipant?.m_pipCount;
        if (pips is null) {
            return "Your pips could not be changed.";
        }

        if (kind == "all") {
            var power = GivePips("power", amount);
            var shadow = GivePips("shadow", amount);

            return $"{power} {shadow}";
        }

        if (kind == "shadow") {
            _cheatShadowMagic = true;
            var max = MaxShadowPips >= NO_SHADOW_LIMIT ? SHOWN_SHADOW_SLOTS_WITHOUT_LIMIT : Math.Max(MaxShadowPips, 1);
            var target = amount < 0 ? max : Math.Min(max, pips.m_shadowPips + amount);
            var added = Math.Max(0, target - pips.m_shadowPips);
            pips.m_shadowPips = (byte) Math.Max(pips.m_shadowPips, target);

            return $"+{added} shadow pips ({pips.m_shadowPips} of {max}).";
        }

        MagicSchool? school = kind switch {
            "light" or "power" => null,
            _ => Enum.TryParse<MagicSchool>(kind, true, out var parsed) && SchoolPips(pips, parsed) is not null ? parsed : null,
        };
        if (kind is not ("light" or "power") && school is null) {
            return $"\"{kind}\" is not a pip type. Use light, power, shadow, all or a school such as fire.";
        }

        var wanted = amount < 0 ? MAX_PIP_COUNT : amount;
        var given = 0;
        void AddOne() {
            if (kind == "light") {
                pips.m_genericPips++;
            }
            else if (kind == "power") {
                pips.m_powerPips++;
            }
            else {
                SetSchoolPips(pips, school.Value, (byte) (SchoolPips(pips, school.Value)!.Value + 1));
            }

            given++;
        }

        while (given < wanted && TotalPips(pips) < MAX_PIP_COUNT) {
            AddOne();
        }

        // No empty slot left: normal pips turn into the asked kind.
        while (given < wanted && kind != "light" && pips.m_genericPips > 0) {
            pips.m_genericPips--;
            AddOne();
        }

        // School pips are the Archmastery pips: they fill the school slots, not the Archmastery gauge.
        var name = kind == "light" ? "normal" : school is { } picked ? $"{picked} Archmastery" : kind;

        return given == 0 ? $"No room for more {name} pips." : $"+{given} {name} pips.";
    }

    internal bool HasSchoolMastery(uint magicSchoolID) {
        if (ParticipantGameStats.m_schoolID == magicSchoolID || _cheatMasteries.Contains(magicSchoolID) || IsAllKnowing
            || (CheatSchoolNow is { } cheatSchool && (uint) cheatSchool == magicSchoolID)
            || AstralSchools.Masters(ParticipantGameStats, magicSchoolID)) {
            return true;
        }

        return (MagicSchool) magicSchoolID switch {
            MagicSchool.Storm   => ParticipantGameStats.m_stormMastery   > 0,
            MagicSchool.Fire    => ParticipantGameStats.m_fireMastery    > 0,
            MagicSchool.Ice     => ParticipantGameStats.m_iceMastery     > 0,
            MagicSchool.Myth    => ParticipantGameStats.m_mythMastery    > 0,
            MagicSchool.Life    => ParticipantGameStats.m_lifeMastery    > 0,
            MagicSchool.Death   => ParticipantGameStats.m_deathMastery   > 0,
            MagicSchool.Balance => ParticipantGameStats.m_balanceMastery > 0,
            // Power pips count as 2 for Moon spells (polymorphs and the rest) for every wizard and creature, whatever
            // their school. Live: [Battle] MoonPowerPipsDouble.
            MagicSchool.Moon    => s_moonPowerPipsDouble,
            _ => false,
        };
    }

    internal bool HasSchoolMastery(string school) {
        if (Enum.TryParse<MagicSchool>(school, out var magicSchool)) {
            return HasSchoolMastery((uint)magicSchool);
        }

        Logger.Warning("Failed to parse magic school \"{0}\" from string.", Logger.Args(school));

        return false;
    }

    internal T GetStatBySchool<T>(List<T> list, string magicSchool) {
        if (list is null) {
            return default;
        }
        if (!typeof(T).IsPrimitive && !typeof(T).IsEnum) {
            throw new ArgumentException("List items must be primitive types or enums");
        }

        // A spell school with no stat entry ("All", "None", an empty name, or a list shorter than the schools) has no
        // school stat. This threw before and took the whole round with it, so no spell of that round cast.
        if (MagicSchools.GetMagicSchool(StatSchool(magicSchool)) is not { } school) {
            return default;
        }

        var index = (int) school.m_schoolIndex;

        return index >= 0 && index < list.Count ? list[index] : default;
    }

    internal bool HasPipsForSpell(Spell spell) {
        // X-pip spells scale to any pip count; no fixed minimum.
        if (CombatActionResolver.IsXPipSpell(spell)) {
            return true;
        }

        var spellRank = spell.m_pipCost?.m_spellRank ?? 0;
        var genericPips = CombatParticipant.m_pipCount.m_genericPips;
        var powerPips = CombatParticipant.m_pipCount.m_powerPips;
        var isMastered = HasSchoolMastery(spell.m_magicSchoolID);

        // Power pips count as 2 generic pips if the spell is mastered.
        var totalPips = isMastered
            ? genericPips + (powerPips * 2)
            : genericPips + powerPips;

        // School pips left after the spell's own school pip cost pay for its rank too: one of the spell's school as a
        // power pip, any other as a normal pip. Full pips turn power pips into school pips each round, so without this
        // a wizard ended up unable to cast while the game still offered the cards.
        var (ownSchool, otherSchools) = SpareSchoolPips(spell);
        totalPips += (isMastered ? ownSchool * 2 : ownSchool) + otherSchools;

        return totalPips >= spellRank && HasSchoolPipsForSpell(spell) && HasManaForSpell(spell);
    }

    /// <summary>
    /// Whether the game itself counts power pips as 2 for a school. It does that only for the wizard's own school
    /// (CombatParticipant m_primaryMagicSchoolID) and for the 7 schools with a mastery stat (an amulet). Taken from the
    /// client's CombatParticipant::CanCastSpell (r806919, 0x14202aaa0 and 0x141c78730). Moon, Sun, Star and Shadow have
    /// no mastery stat, so the game never doubles power pips for them.
    /// </summary>
    internal bool GameSeesMastery(uint magicSchoolID) {
        if (CombatParticipant is { } participant && (uint) participant.m_primaryMagicSchoolID == magicSchoolID) {
            return true;
        }

        var stats = ParticipantGameStats;
        if (stats is null) {
            return false;
        }

        return (MagicSchool) magicSchoolID switch {
            MagicSchool.Storm   => stats.m_stormMastery   > 0,
            MagicSchool.Fire    => stats.m_fireMastery    > 0,
            MagicSchool.Ice     => stats.m_iceMastery     > 0,
            MagicSchool.Myth    => stats.m_mythMastery    > 0,
            MagicSchool.Life    => stats.m_lifeMastery    > 0,
            MagicSchool.Death   => stats.m_deathMastery   > 0,
            MagicSchool.Balance => stats.m_balanceMastery > 0,
            _ => false,
        };
    }

    /// <summary>
    /// A hand as the game should get it. Where the server counts power pips as 2 for a card and the game does not
    /// (Moon spells with [Battle] MoonPowerPipsDouble, cheat masteries), the game greyed the card out although the
    /// wizard could cast it. The game checks a card against its m_pipCost, so such a card goes to the game with
    /// the pip cost the game can see the wizard paying. The card face keeps its own number (the game draws that
    /// from the template), and the server still charges the real cost. The server's own hand is not changed.
    /// </summary>
    internal Hand ForGame(Hand hand) {
        if (hand?.m_spellList is not { Count: > 0 } list || !IsHumanPlayer || CombatParticipant?.m_pipCount is null) {
            return hand;
        }

        List<Spell> cards = null;
        for (var i = 0; i < list.Count; i++) {
            var shown = CostTheGameAccepts(list[i]);
            if (!ReferenceEquals(shown, list[i])) {
                cards ??= [.. list];
                cards[i] = shown;
            }
        }

        return cards is null ? hand : new Hand { m_spellList = cards, m_spellFusionIDList = hand.m_spellFusionIDList };
    }

    private Spell CostTheGameAccepts(Spell spell) {
        if (spell?.m_pipCost is not { m_spellRank: > 0 } cost || CombatActionResolver.IsXPipSpell(spell)
            || !HasSchoolMastery(spell.m_magicSchoolID) || GameSeesMastery(spell.m_magicSchoolID)
            || !HasPipsForSpell(spell)) {
            return spell;
        }

        // What the game surely counts without mastery: every pip 1 and power pips 1. School pips are left out: the game
        // does not count another school's pips toward a Shadow, Moon, Sun or Star spell, so a Death wizard who took Shadow
        // with 6 power pips and a Death school pip was shown Efreet Shadow Xerxes (8 pips) at 7 and it stayed grey.
        // Showing a lower cost is safe: the server has checked the real cost above (HasPipsForSpell) and charges it.
        var pips = CombatParticipant.m_pipCount;
        var gameCounts = pips.m_genericPips + pips.m_powerPips;
        if (gameCounts >= cost.m_spellRank) {
            return spell;
        }

        return spell with { m_pipCost = cost with { m_spellRank = (byte) Math.Max(0, gameCounts) } };
    }

    /// <summary>
    /// The participant's pips and mana next to what a spell costs, for the log.
    /// </summary>
    internal string DescribePipsFor(Spell spell) {
        var pips = CombatParticipant.m_pipCount;
        var cost = spell.m_pipCost;
        var schools = string.Join(" ", s_pipSchools.Select(school => (school, have: SchoolPips(pips, school) ?? 0))
            .Where(p => p.have > 0).Select(p => $"{p.have} {p.school}"));
        var costSchools = string.Join(" ", SchoolPipCosts(cost).Where(c => c.Cost > 0).Select(c => $"{c.Cost} {c.School}"));

        return $"has {pips.m_genericPips} pips + {pips.m_powerPips} power + school [{schools}] + {pips.m_shadowPips} shadow, "
               + $"mana {(_wizard is null ? "-" : ParticipantGameStats.m_currentMana.ToString())}; "
               + $"card costs {cost?.m_spellRank ?? 0} pips{(costSchools.Length > 0 ? $" + school [{costSchools}]" : "")}"
               + $"{(cost?.m_shadowPips > 0 ? $" + {cost.m_shadowPips} shadow" : "")}, school {(MagicSchool) spell.m_magicSchoolID}, "
               + $"mastered {HasSchoolMastery(spell.m_magicSchoolID)}, school pips enough {HasSchoolPipsForSpell(spell)}";
    }

    // The school pips not needed for the spell's school pip cost: those of the spell's school and the rest.
    private (int Own, int Other) SpareSchoolPips(Spell spell) {
        var pips = CombatParticipant.m_pipCount;
        var costs = SchoolPipCosts(spell?.m_pipCost).ToDictionary(c => c.School, c => (int) c.Cost);
        int own = 0, other = 0;
        foreach (var school in s_pipSchools) {
            var spare = Math.Max(0, (SchoolPips(pips, school) ?? 0) - costs.GetValueOrDefault(school));
            if ((uint) school == spell?.m_magicSchoolID) {
                own += spare;
            }
            else {
                other += spare;
            }
        }

        return (own, other);
    }

    internal bool TryStun() {
        // A boss set to Stunable: No in the app's Bosses tab shrugs stuns off (no stun, no stun block).
        if (_wizard is null && _bossOverride?.Stunable == false) {
            return false;
        }

        CombatParticipant.m_stunned = 1;

        return true;
    }

    internal void DamageParticipant(int damage) {
        // If the participant is a player, update their health.
        if (_wizard is not null && !FightsWithCopy) {
            var currentHealth = ParticipantGameStats.m_currentHitpoints;
            var newHealth = currentHealth - damage;

            // Make sure the health doesn't go below 0.
            if (newHealth < 0) {
                newHealth = 0;
            }

            // Update the health of the player.
            _wizard.UpdateHealth(newHealth);
        }
        else {
            // Make sure the health doesn't go below 0.
            if (ParticipantGameStats.m_currentHitpoints - damage < 0) {
                ParticipantGameStats.m_currentHitpoints = 0;
            }
            else {
                ParticipantGameStats.m_currentHitpoints -= damage;
            }
        }

        NoteBeastHealth();
    }

    /// <summary>
    /// Sets the health outright, even from 0 (an afterlife, or a wizard getting up after a won battle), and keeps the
    /// participant's own health in step.
    /// </summary>
    internal void SetHealthTo(int health) {
        if (ParticipantGameStats is null) {
            return;
        }

        health = Math.Max(0, health);
        if (_wizard is not null && !FightsWithCopy) {
            _wizard.UpdateHealth(health);
        }
        else {
            ParticipantGameStats.m_currentHitpoints = health;
        }

        NoteBeastHealth();
        SyncParticipantHealth();
    }

    /// <summary>
    /// Puts the server's health into the participant (m_playerHealth, m_maxPlayerHealth and its game stats), which the
    /// game reads for the health ring on the duel circle. They were only set when the participant joined, so a later
    /// re-send (a late joiner's MSG_COMBATADD, the participant list) carried the health from the start of the battle.
    /// </summary>
    internal void SyncParticipantHealth() {
        if (CombatParticipant is not { } participant || ParticipantGameStats is not { } stats) {
            return;
        }

        var most = participant.m_maxPlayerHealth > 0 ? participant.m_maxPlayerHealth : stats.m_baseHitpoints;
        participant.m_maxPlayerHealth = Math.Max(most, stats.m_currentHitpoints);
        participant.m_playerHealth = Math.Max(0, stats.m_currentHitpoints);
        if (participant.m_pGameStats is { } combatStats) {
            combatStats.m_currentHitpoints = participant.m_playerHealth;
        }
    }

    internal void HealParticipant(int heal) {
        // Healing never brings a defeated participant back.
        if (!IsAlive) {
            return;
        }

        // If the participant is a player, update their health.
        if (_wizard is not null && !FightsWithCopy) {
            var currentHealth = ParticipantGameStats.m_currentHitpoints;
            var newHealth = currentHealth + heal;

            // Make sure the health doesn't go above the max health.
            if (newHealth > ParticipantGameStats.m_baseHitpoints) {
                newHealth = ParticipantGameStats.m_baseHitpoints;
            }

            // Update the health of the player.
            _wizard.UpdateHealth(newHealth);
        }
        else {
            // Make sure the health doesn't go above the max health.
            if (ParticipantGameStats.m_currentHitpoints + heal > ParticipantGameStats.m_baseHitpoints) {
                ParticipantGameStats.m_currentHitpoints = ParticipantGameStats.m_baseHitpoints;
            }
            else {
                ParticipantGameStats.m_currentHitpoints += heal;
            }
        }

        NoteBeastHealth();
    }

    // [Battle] UnlimitedMana: spells cost no mana, and mana refills in the Commons.
    internal static bool UnlimitedMana => ConfigurationManager.GetValue("Battle.UnlimitedMana", false);

    internal void DeductMana(int mana) {
        // If the participant is a player, update their mana.
        // Creature's don't have mana.
        if (_wizard is null || UnlimitedMana || mana <= 0) {
            return;
        }

        var currentMana = ParticipantGameStats.m_currentMana;
        var newMana = Math.Max(0, currentMana - mana);

        // Update the mana of the player, and the mana globe on their screen. A PvP duel only changes its copy.
        if (FightsWithCopy) {
            ParticipantGameStats.m_currentMana = newMana;
        }
        else {
            _wizard.UpdateMana(newMana);
        }
        ParticipantActor.Tell(new WIZARD_12_PROTOCOL.MSG_UPDATEMANA {
            Mana = newMana,
            MaxMana = ParticipantGameStats.GetClientTypeAlternative().m_baseMana,
            DisplayDiff = 1,
        });
    }

    /// <summary>
    /// A wizard needs at least as much mana as the spell's pip cost to cast it (unless UnlimitedMana is on).
    /// </summary>
    private bool HasManaForSpell(Spell spell)
        => _wizard is null || UnlimitedMana || ParticipantGameStats.m_currentMana >= (spell.m_pipCost?.m_spellRank ?? 0);

    // [Battle] FullPipConversion (on by default): a wizard with any Pip Conversion for a spell's school always gets
    // the conversion. Off, the chance is the rating times the game's first-tier scalar (0.00205,
    // WizStatisticEffectConfig), with no diminishing returns: 100 rating is about 20%, 500 or more is 100%.
    private static bool s_fullPipConversion => ConfigurationManager.GetValue("Battle.FullPipConversion", true);
    private const float DEFAULT_PIP_CONVERSION_SCALAR = 0.00205f;

    /// <summary>
    /// The wizard's Pip Conversion rating for a school: that school's rating plus the all-schools one.
    /// </summary>
    internal float PipConversionRating(MagicSchool school) {
        var stats = ParticipantGameStats;
        if (_wizard is null || stats is null) {
            return 0;
        }

        return stats.m_pipConversionRatingAll + GetStatBySchool(stats.m_pipConversionRatingPerSchool, school.ToString());
    }

    internal float PipConversionChance(MagicSchool school) {
        var rating = PipConversionRating(school);
        if (rating <= 0) {
            return 0;
        }
        if (s_fullPipConversion) {
            return 1;
        }

        var scalar = Imlight.CoreLib.Game.Effects.WizStatisticEffectConfigLoader.Config?.m_pipConversionLevelData?
            .FirstOrDefault()?.m_levelValues?.FirstOrDefault()?.m_scalarBase ?? 0f;

        return Math.Clamp(rating * (scalar > 0 ? scalar : DEFAULT_PIP_CONVERSION_SCALAR), 0f, 1f);
    }

    /// <summary>
    /// Pip Conversion (the game's "Converted to Power Pip!"): after a wizard casts a spell that cost pips, the Pip
    /// Conversion chance for the spell's school turns one of their normal pips into a power pip.
    /// </summary>
    internal void TryPipConversion(MagicSchool school) {
        var pips = CombatParticipant.m_pipCount;
        if (pips.m_genericPips == 0) {
            return;
        }

        var chance = PipConversionChance(school);
        if (chance <= 0 || Random.Shared.NextDouble() >= chance) {
            return;
        }

        pips.m_genericPips--;
        pips.m_powerPips++;
        Logger.Debug("Pip Conversion ({0} rating {1}, {2:P0}): {3} had a normal pip turned into a power pip.",
            Logger.Args(school, PipConversionRating(school), chance, SlotName));
    }

    internal void DeductPips(MagicSchool school, byte spellRank, bool fullPipConserve = false) {
        var isMastered = HasSchoolMastery((uint) school);
        var pipCount = CombatParticipant.m_pipCount;

        // Normal pips go first, like the game: a 1 pip card costs a normal pip, never a power pip, while there is one.
        // A mastered card pays 2 at a time with power pips (and school pips of its school), and its odd last pip with
        // a normal pip. Every step pays something or stops, so the loop always ends. (It used to stop below 14, so a
        // 14 pip X spell, like Tempest with 7 power pips, cost nothing at all.)
        while (spellRank > 0) {
            var ownSchoolPips = SchoolPips(pipCount, school) ?? 0;
            var otherSchool = s_pipSchools.Where(other => other != school && (SchoolPips(pipCount, other) ?? 0) > 0)
                .Cast<MagicSchool?>().FirstOrDefault();

            if (isMastered && spellRank >= 2 && pipCount.m_powerPips > 0) {
                pipCount.m_powerPips--;
                spellRank -= 2;
            }
            else if (isMastered && spellRank >= 2 && ownSchoolPips > 0) {
                // A school pip of the spell's school pays like a power pip.
                SetSchoolPips(pipCount, school, (byte) (ownSchoolPips - 1));
                spellRank -= 2;
            }
            else if (pipCount.m_genericPips > 0) {
                pipCount.m_genericPips--;
                spellRank--;
            }
            else if (otherSchool is { } other) {
                // Any other school pip pays like a normal pip.
                SetSchoolPips(pipCount, other, (byte) (SchoolPips(pipCount, other).Value - 1));
                spellRank--;
            }
            else if (pipCount.m_powerPips > 0) {
                pipCount.m_powerPips--;
                if (isMastered && spellRank == 1) {
                    // A power pip is worth 2 here; paying the last 1 with it wastes half. Pip conserve
                    // (100% with FullPipConserve) hands that half back as a normal pip.
                    if (fullPipConserve) {
                        pipCount.m_genericPips++;
                    }

                    break;
                }

                spellRank--;
            }
            else if (ownSchoolPips > 0) {
                SetSchoolPips(pipCount, school, (byte) (ownSchoolPips - 1));
                spellRank = (byte) Math.Max(0, spellRank - (isMastered ? 2 : 1));
            }
            else {
                break;
            }
        }
    }

    /// <summary>
    /// What the participant's school pips are worth to a spell of <paramref name="school"/>: one of its own school
    /// is 2 when mastered, every other one 1 (as DeductPips spends them).
    /// </summary>
    internal int SchoolPipsWorth(MagicSchool school, bool isMastered) {
        var pips = CombatParticipant.m_pipCount;
        var worth = 0;
        foreach (var each in s_pipSchools) {
            var have = SchoolPips(pips, each) ?? 0;
            worth += each == school && isMastered ? have * 2 : have;
        }

        return worth;
    }

    internal void DeductAllPips() {
        var ourPipCount = CombatParticipant.m_pipCount;
        ourPipCount.m_powerPips = 0;
        ourPipCount.m_genericPips = 0;
        ourPipCount.m_shadowPips = 0;
        foreach (var school in s_pipSchools) {
            SetSchoolPips(ourPipCount, school, 0);
        }
    }

    internal void Reshuffle() => _combatDeck.Reshuffle();

    /// <summary>
    /// Draws a random treasure card from the vault and adds it to the current hand.
    /// </summary>
    /// <returns>The drawn spell, or null if no vault cards available or hand is full.</returns>
    internal Spell DrawFromVault() => _combatDeck.DrawFromVault();

    /// <summary>
    /// Gets the number of treasure cards remaining in the vault.
    /// </summary>
    internal int VaultRemainingCount => _combatDeck.VaultRemainingCount;

    /// <summary>How many cards are in the hand now (a treasure card can be drawn while there is room).</summary>
    internal int HandCount => _combatDeck.LastGivenHand?.Count ?? 0;

    /// <summary>
    /// Gets the number of treasure cards currently in the hand.
    /// </summary>
    internal int TreasureCardsInHand => _combatDeck.TreasureCardsInHand;

    /// <summary>
    /// Permanently consumes a successfully cast treasure card from the vault.
    /// </summary>
    internal uint ConsumeFromVault(Spell spell) => _combatDeck.ConsumeFromVault(spell);

    // A creature's battle stats as the game is told them, with its school (the health bar shows its icon from it).
    private static WizGameStats CreatureCombatStats(ServerWizGameStats gameStats, MagicSchool school) {
        var stats = gameStats.GetCombatGameStats();
        stats.m_schoolID = (uint) school;

        return stats;
    }

    // Scales the copy of the wizard's stats to the Level Scaling Elixir's level. The scaled health starts at the same share
    // of the scaled most as the wizard's health of their own most, so a hurt wizard stays hurt; the game is told the
    // stats as they are, as in a scaled PvP duel (it scales them itself by the elixir's effect).
    private void ScaleToElixir(string effectName) {
        var ownHealth = _wizard.GameStats.m_currentHitpoints;
        var ownMost = Math.Max(1, _wizard.GameStats.m_baseHitpoints);
        var unscaled = ParticipantGameStats.GetCombatGameStats();
        if (!PvPLeagueScaling.TryScaleStats(effectName, ParticipantGameStats)) {
            return;
        }

        var scaledMost = Math.Max(1, ParticipantGameStats.m_baseHitpoints);
        var share = Math.Clamp((double) ownHealth / ownMost, 0, 1);
        ParticipantGameStats.m_currentHitpoints = Math.Max(1, (int) Math.Ceiling(share * scaledMost));
        _clientGameStats = unscaled;
        _resolverGameStats = ParticipantGameStats.GetCombatGameStats();
        Logger.Information("Level scaling ({0}): {1} fights with {2}/{3} health ({4}/{5} unscaled).",
            Logger.Args(effectName, SlotName, ParticipantGameStats.m_currentHitpoints, scaledMost, ownHealth, ownMost));
    }

    private void InitializePlayerSubCircle() {
        // todo: this method is a mess.
        var queryCharacterMsg = new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD();
        _wizard = ParticipantActor
            .Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(queryCharacterMsg)
            .Result
            .Wizard;
        _deckArchmasterySchool = DeckArchmasterySchool();
        if (_deckArchmasterySchool != 0) {
            Logger.Debug("Deck school pip gauge school: {0}.", Logger.Args(_deckArchmasterySchool));
        }

        IsSandboxed = _duelActor.Duel.m_bPVP;
        // The Deckathalon (Game/Events/Deckathalon.cs): the stats of the wizard's level and deck, and treasure cards only.
        var deckathalon = !IsSandboxed && Imlight.CoreLib.Game.Events.Deckathalon.FightsHere(_wizard);
        // A Level Scaling Elixir from the Scales of Knowledge (Game/LevelScaling/LevelScales.cs): against creatures the
        // wizard fights with a copy of their stats scaled to its level.
        // A wizard in a Beastmoon form fights as the beast (Game/Battlegrounds/BeastCombat.cs): its deck, hand, health and
        // starting pips, on a copy of the wizard's stats.
        var beast = IsSandboxed || deckathalon ? null : Imlight.CoreLib.Game.Battlegrounds.BeastCombat.For(_wizard);
        var levelScaling = IsSandboxed || deckathalon || beast is not null ? null : Imlight.CoreLib.Game.LevelScaling.LevelScales.ActiveEffect(_wizard);
        FightsWithCopy = IsSandboxed || deckathalon || levelScaling is not null || beast is not null;
        ParticipantGameStats = deckathalon ? Imlight.CoreLib.Game.Events.Deckathalon.StatsFor(_wizard)
            : FightsWithCopy ? _wizard.GameStats.CopyForDuel() : _wizard.GameStats;
        if (beast is not null) {
            _beastCharId = _wizard.CharId;
            ParticipantGameStats.m_baseHitpoints = beast.Health;
            ParticipantGameStats.m_bonusHitpoints = 0;
            ParticipantGameStats.m_currentHitpoints = Imlight.CoreLib.Game.Battlegrounds.BeastCombat.CurrentHealth(_wizard.CharId, beast);
            ParticipantGameStats.m_startingPips = (byte) Math.Min(beast.StartingPips, MAX_PIP_COUNT);
            ParticipantGameStats.m_startingPowerPips = (byte) Math.Min(beast.StartingPowerPips, MAX_PIP_COUNT);
        }
        // The astral school's perks again, so a change to [AstralSchools] applies from this battle on. The Deckathalon
        // fights with level and deck stats only.
        if (!deckathalon) {
            AstralSchools.Apply(ParticipantGameStats);
        }
        var combatStats = ParticipantGameStats.GetCombatGameStats();
        // What the game is told this wizard fights with, to hold next to .stats and the game's Stats page.
        Logger.Debug("Stats sent to the game for {0}: damage [{1}] + {2} all, resist [{3}] + {4} all, pierce [{5}] + {6} all, flat [{7}] + {8} all.",
            Logger.Args(SlotName, string.Join(", ", combatStats.m_dmgBonusPercent ?? []), combatStats.m_dmgBonusPercentAll,
                string.Join(", ", combatStats.m_dmgReducePercent ?? []), combatStats.m_dmgReducePercentAll,
                string.Join(", ", combatStats.m_apBonusPercent ?? []), combatStats.m_apBonusPercentAll,
                string.Join(", ", combatStats.m_dmgBonusFlat ?? []), combatStats.m_dmgBonusFlatAll));
        if (IsSandboxed && PvPLeagueScaling.TryScaleDuelStats(_duelActor.PvPLeagueId, ParticipantGameStats)) {
            _clientGameStats = combatStats;
            _resolverGameStats = ParticipantGameStats.GetCombatGameStats();
        }
        else if (levelScaling is not null) {
            ScaleToElixir(levelScaling);
        }

        // Collage spells the player has learned and temporary spells (perhaps from equipment)
        // into one list to create the combat hand. Treasure cards go into a separate vault.
        var allSpells = new List<CombatDeckSpellData>();
        var vaultSpells = new List<CombatDeckSpellData>();
        if (_wizard.SpellbookBehavior.SpellList is not null) {
            foreach (var spell in _wizard.SpellbookBehavior.SpellList) {
                // Fishing, gardening, cantrip and Castle Magic spells are never drawn in battle.
                if (!Imlight.CoreLib.Game.Spells.SpellFactory.CanGoInDeck(spell.m_templateID)) {
                    continue;
                }

                var template = CoreObjectFactory.GetCoreTemplate(spell.m_templateID);
                var isTreasureCard = template is SpellTemplate spellTemplate
                    && (spellTemplate.m_Treasure || ((string)spellTemplate.m_name).EndsWith(" TC"));

                // A deck entry the player hasn't learned is a treasure card if they own it as one (item cards
                // live in TemporarySpells). Spells a starter deck comes with are never learned, and must stay
                // regular spells even once the player has learned others (such as randomizer starting spells).
                if (!isTreasureCard
                    && _wizard.SpellbookBehavior.LearnedSpellTemplateIds is { Count: > 0 }
                    && !_wizard.SpellbookBehavior.LearnedSpellTemplateIds.Contains(spell.m_templateID)
                    && _wizard.SpellbookBehavior.TreasureCardCount(spell.m_templateID) > 0) {
                    isTreasureCard = true;
                }

                if (isTreasureCard) {
                    // Treasure cards go to the vault (separate pool, drawn on demand).
                    vaultSpells.Add(new CombatDeckSpellData {
                        TemplateId = spell.m_templateID,
                        Quantity = spell.m_quantity,
                        IsTreasureCard = true
                    });
                }
                else {
                    // Regular spells go to the main deck.
                    allSpells.Add(new CombatDeckSpellData {
                        TemplateId = spell.m_templateID,
                        Quantity = spell.m_quantity,
                    });
                }
            }
        }

        // Count temporary spells as 1 quantity, skipping any that the player
        // has excluded via the spell deck UI (MSG_UPDATEITEMSPELLEXCLUSIONLIST).
        var temporarySpells = new List<CombatDeckSpellData>();
        var equippedDeckId = _wizard.EquipmentBehavior.SlotList
            .FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck)?.ItemId;
        var skipped = new Dictionary<uint, int>();
        foreach (var tempSpell in _wizard.SpellbookBehavior.TemporarySpells) {
            // Skip as many copies of this item spell as are crossed out for the equipped deck.
            if (equippedDeckId != null) {
                skipped.TryGetValue(tempSpell.m_templateID, out var done);
                if (done < _wizard.SpellbookBehavior.ExcludedItemSpellCount(equippedDeckId.Value, tempSpell.m_templateID)) {
                    skipped[tempSpell.m_templateID] = done + 1;

                    continue;
                }
            }

            // A Blood Moon card keeps its own look and is never swapped by the randomizer.
            var customCard = CustomCards.IdOf(tempSpell);
            // Randomizer mode may swap each gear card for another spell of the same type and pip cost.
            var itemCardId = customCard != 0 ? tempSpell.m_templateID : Randomization.Randomizer.RollItemCard(tempSpell.m_templateID);

            // If the spell data already exists, increase the quantity.. otherwise add it.
            var existingSpell = temporarySpells.Find(s => s.TemplateId == itemCardId && s.CustomCard == customCard);
            if (existingSpell is not null) {
                existingSpell.Quantity++;
            }
            else {
                temporarySpells.Add(new CombatDeckSpellData {
                    TemplateId = itemCardId,
                    Quantity = 1,
                    IsItemCard = true,
                    CustomCard = customCard,
                });
            }
        }
        allSpells.AddRange(temporarySpells);
        if (deckathalon && Imlight.CoreLib.Game.Events.Deckathalon.TreasureCardsOnly) {
            Logger.Information("Deckathalon: {0} fights with treasure cards only ({1} in the deck).", Logger.Args(_wizard.CharId, vaultSpells.Sum(v => (int) v.Quantity)));
            allSpells.Clear();
        }
        Logger.Information("Battle deck for {0}: deck {1}, {2} item cards from gear, {3} left out as crossed out ({4}); saved crossed out: {5}.",
            Logger.Args(_wizard.CharId, equippedDeckId, _wizard.SpellbookBehavior.TemporarySpells.Count, skipped.Values.Sum(),
                string.Join(", ", skipped.Select(pair => $"{pair.Key} x{pair.Value}")),
                string.Join("; ", _wizard.SpellbookBehavior.ExcludedItemSpellIds.Select(pair => $"deck {pair.Key}: {string.Join(", ", pair.Value)}"))));
        var handSize = PLAYER_HAND_SIZE;
        if (beast is not null) {
            allSpells = [.. beast.Deck.Select(d => new CombatDeckSpellData { TemplateId = d.TemplateId, Quantity = d.Quantity })];
            vaultSpells.Clear();
            handSize = beast.HandSize;
            Logger.Information("Beastmoon | {0} fights as {1}: deck {2}, a hand of {3}, {4} health.",
                Logger.Args(_wizard.CharId, beast.FormName, beast.DeckName, handSize, beast.Health));
        }

        _combatDeck = new CombatDeck(allSpells, vaultSpells, handSize);

        CombatParticipant = new CombatParticipant {
            m_ownerID = ParticipantObject.m_globalID,
            m_templateID = 219902325553, // recorded from live
            m_isPlayer = true,
            m_zoneID = _duelActor.SigilId,
            m_isMonster = 0,
            m_teamID = (int) OccupiedTeam,
            m_primaryMagicSchoolID = (int) _wizard.MagicSchoolBehavior.MagicSchool,
            m_pipCount = DetermineStartingPips(),
            m_pipRoundRates = new(),
            m_originalTeam = (int) OccupiedTeam,
            m_maxHandSize = handSize,
            m_playerHealth = ParticipantGameStats.m_currentHitpoints,
            m_maxPlayerHealth = ParticipantGameStats.m_baseHitpoints,
            // The client's crit sim reads the participant level from m_mobLevel (it zeroes its
            // crit chance below the level threshold when this is missing).
            m_mobLevel = ParticipantGameStats.Level,
            m_myTeamTurn = _duelActor.Duel.m_firstTeamToAct == (int) OccupiedTeam,
            m_pGameStats = combatStats,
            m_pPlayDeck = new PlayDeck(),
            m_subcircle = SlotIndex,
            m_dynamicSymbol = DynamicSymbol,
            m_PipsSuspended = false,
            m_shadowPipRateThreshold = GAUGE_FULL,
            m_maxArchmasteryPoints = GAUGE_FULL,
            m_archmasterySchool = ArchmasterySchool,
            // The schools the Power Orb may be switched to in battle: any of the seven, like the deck window.
            m_archmasteryFlags = ArchmasterySchool != 0 ? Archmastery.ALL_SCHOOL_FLAGS : 0,
            m_pvp = IsSandboxed,

            m_color = _color,
            m_rotation = _rotation,
            m_radius = _radius,
        };
        ApplyPlateSchoolTest();
        ApplyPipGauges(CombatParticipant.m_pGameStats);
        // What the Power Orb by the wizard's name fills toward: ask for this line when school pips "never come".
        Logger.Information("Power Orb for {0}: school {1}, Archmastery {2} (deck pick {3}, own school {4}).",
            Logger.Args(_wizard?.CharId, (MagicSchool) ArchmasterySchool, ArchmasteryRating, (MagicSchool) _deckArchmasterySchool,
                (MagicSchool) OwnOrbSchool));
    }

    private void InitializeCreatureSubCircle(bool asMinion = false, int minionOwnerSubCircle = 0) {
        var queryGameStatsMsg = new COMBAT_106_PROTOCOL.MSG_QUERYCREATURESTATS();
        var creatureStats = ParticipantActor
            .Ask<COMBAT_106_PROTOCOL.MSG_CREATURESTATS>(queryGameStatsMsg)
            .Result;

        // Convert the creature stats to a combat deck.
        var spellData = new List<CombatDeckSpellData>();
        foreach (var spell in creatureStats.SpellList) {
            if (spell is null) {
                continue;
            }

            spellData.Add(new CombatDeckSpellData {
                TemplateId = spell.m_templateID,
                Quantity = spell.m_quantity
            });
        }

        // Changes saved in the app's Bosses tab (BossOverrides): the creature fights with a copy of its stats, so it
        // keeps the game's own, and a changed file counts from the next battle.
        var gameStats = creatureStats.GameStats;
        var school = creatureStats.MagicSchool;
        var level = creatureStats.CombatLevel;
        // A custom (Customs.cs) has its own changes instead of its creature's.
        _bossOverride = BossOverrides.For(Customs.KeyOf(ParticipantObject));
        if (_bossOverride is { } boss) {
            gameStats = BossOverrides.Apply(boss, gameStats, ref school, ref level);
            spellData = BossOverrides.DeckOf(boss) ?? spellData;
        }

        // [Roshambo] Enabled (live): the creature fights with Roshambo versions of its cards. A wizard's own minion keeps its deck.
        if (!asMinion || OccupiedTeam == CombatTeam.Monster) {
            var template = CoreObjectFactory.GetCoreTemplate(ParticipantObject.m_templateID.Full) as GameObjectTemplate;
            var isBoss = template?.m_behaviors?.OfType<NPCBehaviorTemplate>().Any(npc => npc.IsBoss()) == true;
            string who = ParticipantObject.m_debugName;
            spellData = RoshamboDecks.Apply(spellData, isBoss, _bossOverride?.Deck is { Count: > 0 }, who);
        }

        _combatDeck = new CombatDeck(spellData, [], PLAYER_HAND_SIZE);

        ParticipantGameStats = gameStats;
        CombatParticipant = new CombatParticipant {
            m_ownerID = ParticipantObject.m_globalID,
            m_templateID = 2199023290637, // Captured 2199023290637 from live
            m_isPlayer = false,
            m_zoneID = _duelActor.SigilId,
            m_isMonster = 0, // Live server sends 0
            // Minions are creatures on the player team; m_isPlayer stays false.
            m_teamID = (int) OccupiedTeam,
            // A creature's original team is its own side. It was 0 (the players' team), and a wizard who came into the
            // zone after the battle began read those creatures as teammates: blades and shields could pick them.
            m_originalTeam = (int) OccupiedTeam,
            m_isMinion = asMinion,
            m_maxHandSize = PLAYER_HAND_SIZE,
            m_primaryMagicSchoolID = (int) school,
            m_pipCount = DetermineStartingPips(),
            m_pipRoundRates = new(),
            m_playerHealth = gameStats.m_currentHitpoints,
            m_maxPlayerHealth = gameStats.m_baseHitpoints,
            // todo: a PvE minion has always been told it acts with the creatures, is that right?
            m_myTeamTurn = _duelActor.Duel.m_firstTeamToAct == (int) (_duelActor.Duel.m_bPVP ? OccupiedTeam : CombatTeam.Monster),
            m_pGameStats = CreatureCombatStats(gameStats, school),
            m_mobLevel = level,

            m_minionStartingHealth = asMinion ? gameStats.m_currentHitpoints : 0,
            m_curMaxHP = asMinion ? gameStats.m_baseHitpoints : 0,
            // The client links a minion to its owner through this sub-circle.
            m_minionSubCircle = asMinion ? minionOwnerSubCircle : 0,

            m_subcircle = SlotIndex,
            m_dynamicSymbol = DynamicSymbol,
            m_pvp = _duelActor.Duel.m_bPVP,

            m_color = _color,
            m_rotation = _rotation,
            m_radius = _radius,
        };
        ApplyPlateSchoolTest();
        // A creature with Archmastery in its stats has a Power Orb of its own school.
        if (ArchmasterySchool is var orbSchool and not 0) {
            CombatParticipant.m_maxArchmasteryPoints = GAUGE_FULL;
            CombatParticipant.m_archmasterySchool = orbSchool;
            CombatParticipant.m_archmasteryFlags = Archmastery.FlagOf((MagicSchool) orbSchool);
        }
        ApplyPipGauges(CombatParticipant.m_pGameStats);
    }

    private async Task PlayEntranceAnimation(CoreObject participantObject, IActorRef participantActor) {
        // Send the "Sigil" state to the zone so the client transitions the object.
        _duelActor.ZoneBroadcast(new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = participantObject.m_globalID,
            State = StringHash.Compute("Sigil")
        });

        // Send aggro to the participant.
        _duelActor.ZoneBroadcast(new WIZARD_12_PROTOCOL.MSG_AGGRO {
            GlobalID = participantObject.m_globalID,
            LocX = WorldPosition.X,
            LocY = WorldPosition.Y,
            LocZ = WorldPosition.Z,
            Yaw = WorldRotation,
            SigilGID = _duelActor.SigilId
        });

        // Set the actual position of the game object to the sigil.
        participantObject.m_location = new Vector3(WorldPosition.X, WorldPosition.Y, WorldPosition.Z);
        participantObject.m_orientation = new Vector3(0, 0, WorldRotation);

        // Wait the amount of time it takes for the actor to enter the sigil, then set
        // their state to stationary.
        await Task.Delay((int) (AGGRO_TIME_IN_SECONDS * 1000));

        // Broadcast the "Stationary" state to the zone so the client knows the
        // entrance animation is complete and the participant is now at the sigil.
        _duelActor.ZoneBroadcast(new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = participantObject.m_globalID,
            State = StringHash.Compute("Stationary")
        });
    }

    // The circles of the creature side show Dagger, Key, Gem and Spiral (1 to 4), the others Sun, Eye, Star and Moon (9
    // to 12), whoever stands on them. The player circles are slots 4 to 7: SlotIndex + 9 was 13 to 16, which the game
    // has no symbol for, so a wizard's card showed the shadow icon instead of their circle's.
    private DynamicSigilSymbol DynamicSymbol
        => (DynamicSigilSymbol) ((SlotType == CombatSlotType.Creature ? 1 : 9) + SlotIndex % 4);

    private PipCount DetermineStartingPips() {
        // .harmony on: all 7 pips as power pips and full shadow pips.
        if (_wizard is not null && BattleModes.Harmony.IsOn(_wizard.CharId)) {
            _cheatShadowMagic = true;
            var shadow = MaxShadowPips >= NO_SHADOW_LIMIT ? SHOWN_SHADOW_SLOTS_WITHOUT_LIMIT : Math.Max(MaxShadowPips, 1);

            return new PipCount { m_powerPips = MAX_PIP_COUNT, m_shadowPips = (byte) shadow };
        }

        var pipCount = new PipCount() {
            m_powerPips = ParticipantGameStats.m_startingPowerPips,
            m_genericPips = ParticipantGameStats.m_startingPips
        };
        if (_wizard is not null) {
            // Where a wizard's power pips come from: gear that starts them with pips, and the chance each new pip has.
            var stats = ParticipantGameStats;
            Logger.Debug("{0} starts with {1} pips and {2} power pips (gear); power pip chance {3:0.#}% (level {4:0.#}% + gear {5:0.#}%).",
                Logger.Args(_wizard.PlayerNameBehavior.GetWizardName(), pipCount.m_genericPips, pipCount.m_powerPips,
                    100 * (stats.m_powerPipBase + stats.m_powerPipBonusPercentAll), 100 * stats.m_powerPipBase,
                    100 * stats.m_powerPipBonusPercentAll));
        }


        // Ensure that the total number of pips does not exceed MAX_PIP_COUNT.
        if (pipCount.m_genericPips + pipCount.m_powerPips > MAX_PIP_COUNT) {
            int excessPips = pipCount.m_genericPips + pipCount.m_powerPips - MAX_PIP_COUNT;

            // Reduce generic pips first if there is an excess
            if (excessPips <= pipCount.m_genericPips) {
                pipCount.m_genericPips -= (byte) excessPips;
            }
            else {
                // If excess pips are more than generic pips, set generic pips to 0
                // and adjust power pips accordingly
                excessPips -= pipCount.m_genericPips;
                pipCount.m_genericPips = 0;
                pipCount.m_powerPips -= (byte) excessPips;
            }
        }

        return pipCount;
    }

    private bool DeterminePowerPipGain() {
        var stats = ResolverGameStats;
        var powerPipChance = 100 * (stats.m_powerPipBase + stats.m_powerPipBonusPercentAll);

        // The roll is 0 to 99, so "below" the chance: with "at or below", 0% still gave a power pip 1 time in
        // 100.
        return powerPipChance > 0 && Random.Shared.Next(0, 100) < powerPipChance;
    }

}
