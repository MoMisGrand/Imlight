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
 * COMBAT EFFECT APPLICATION SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Applies spell effects to targets with appropriate stat-based modifications,
 * handling damage calculation, healing, and status effects.
 * 
 * USAGE EXAMPLE:
 * float cinematicTime = CombatEffectApplicator.ApplyEffect(
 *     effect, charms, caster, targets);
 * 
 * NOTE:
 * 
 * TODO:
 * - Implement correct damage percent max as a limit function
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 08/14/2026
 */

using Imcodec.ObjectProperty.TypeCache;
using Akka.Actor;
using Imlight.Common;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Behaviors;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Applies the effects of spells to targets in combat, handling damage, healing, and status effects.
/// </summary>
/// <remarks>
/// This static utility class processes all spell effect types by applying appropriate modifiers based on
/// caster and target stats, hanging effects, and global duel modifiers. It handles complex calculations
/// for damage scaling, resistances, healing, and various utility effects like stuns, steals, and wards.
/// </remarks>
internal static class CombatEffectApplicator {

    // [Game Rules > Animations] Charm (AnimationTimes.cs).
    private static float HANGING_EFFECT_CONSUME_TIME => Imlight.CoreLib.Game.Spells.AnimationTimes.General(Imlight.CoreLib.Game.Spells.AnimationTimes.CHARM, 1.0f);

    // Charms, wards, auras and other effects that sit on a participant until a spell uses or removes them.
    private static readonly HashSet<kSpellEffects> s_hangingEffects = [
        kSpellEffects.kModifyOutgoingDamage, kSpellEffects.kModifyIncomingDamage, kSpellEffects.kDispel,
        kSpellEffects.kModifyAccuracy, kSpellEffects.kModifyOutgoingHeal, kSpellEffects.kModifyOutgoingHealFlat,
        kSpellEffects.kModifyIncomingHeal, kSpellEffects.kModifyIncomingHealFlat, kSpellEffects.kModifyIncomingDamageType,
        kSpellEffects.kAbsorbDamage, kSpellEffects.kCritBoost, kSpellEffects.kCritBlock,
        // Before this audit these were dropped, so spears, Stun Block, flat blades and traps, Equalize-style caps,
        // pierce auras and the like did nothing on the server.
        kSpellEffects.kModifyOutgoingArmorPiercing, kSpellEffects.kModifyIncomingArmorPiercing,
        kSpellEffects.kModifyOutgoingDamageFlat, kSpellEffects.kModifyIncomingDamageFlat, kSpellEffects.kStunBlock,
        kSpellEffects.kMaximumIncomingDamage, kSpellEffects.kModifyPowerPipChance, kSpellEffects.kPipConversion,
        kSpellEffects.kStunResist, kSpellEffects.kDispelBlock, kSpellEffects.kConfusionBlock,
        kSpellEffects.kModifyIncomingDamageOverTime, kSpellEffects.kModifyIncomingHealOverTime,
        kSpellEffects.kModifyOutgoingStealHealth, kSpellEffects.kModifyIncomingStealHealth,
        kSpellEffects.kCloakedCharm, kSpellEffects.kCloakedWard, kSpellEffects.kCloakedWardNoRemove,
    ];

    // Effect types that are handled elsewhere (the duel, the AI, the enchanting of a card) and need nothing here.
    private static readonly HashSet<kSpellEffects> s_handledElsewhere = [
        kSpellEffects.kPacify, kSpellEffects.kTaunt, kSpellEffects.kModifyHate, kSpellEffects.kPolymorph,
        kSpellEffects.kAfterlife, kSpellEffects.kInvalidSpellEffect,
        kSpellEffects.kModifyCardCloak, kSpellEffects.kModifyCardDamage, kSpellEffects.kModifyCardAccuracy,
        kSpellEffects.kModifyCardMutation, kSpellEffects.kModifyCardRank, kSpellEffects.kModifyCardArmorPiercing,
        kSpellEffects.kModifyCardHeal, kSpellEffects.kModifyCardCharm, kSpellEffects.kModifyCardWard,
        kSpellEffects.kModifyCardOutgoingDamage, kSpellEffects.kModifyCardOutgoingAccuracy, kSpellEffects.kModifyCardOutgoingHeal,
        kSpellEffects.kModifyCardOutgoingArmorPiercing, kSpellEffects.kModifyCardIncomingDamage,
        kSpellEffects.kModifyCardAbsorbDamage, kSpellEffects.kModifyCardDamagebyRank,
        kSpellEffects.kProtectCardBeneficial, kSpellEffects.kProtectCardHarmful,
    ];

    /// <summary>
    /// Applies the specified spell effect to the targets, modifying their stats and applying damage or healing as necessary.
    /// </summary>
    /// <param name="effect">The spell effect to apply.</param>
    /// <param name="charms">The charms on the caster that change this effect (from CombatCharms.ForEffect/PierceFor).</param>
    /// <param name="caster">The caster of the spell.</param>
    /// <param name="targets">The targets of the spell effect.</param>
    /// <param name="spellTemplateId">The spell cast, kept on the charms and wards it leaves so "one of each spell" works.</param>
    /// <returns>The cinematic time required for the effect to be applied.</returns>
    internal static float ApplyEffect(SpellEffect effect,
                                      SpellEffect[] charms,
                                      CombatDuelSubCircle caster,
                                      CombatDuelSubCircle[] targets,
                                      float critMultiplier = 1,
                                      uint spellTemplateId = 0) {
        charms ??= [];
        targets ??= [];
        // An effect applied from inside another (no spell of its own) keeps the outer spell's school.
        var outer = s_boostSchool;
        s_boostSchool = spellTemplateId == 0 ? outer : BoostSchoolOf(spellTemplateId);
        try {
            return ApplyEffectBody(effect, charms, caster, targets, critMultiplier, spellTemplateId);
        }
        finally {
            s_boostSchool = outer;
        }
    }

    // The school whose damage and pierce the caster's stats add to the hit being applied now: a Balance spell's, whatever
    // damage type it lands as. Null for every other spell: its damage type.
    [ThreadStatic]
    private static string s_boostSchool;

    /// <summary>
    /// The enchantment on the card being cast now (Sharpened Blade, Potent Trap...), 0 for none. Its charms and wards carry
    /// it (m_enchantmentSpellTemplateID, as the game does), so a sharpened blade stacks with a plain one of the same kind
    /// and a potent trap with a plain trap, as in the game.
    /// </summary>
    internal static uint CastEnchantment {
        get => s_castEnchantment;
        set => s_castEnchantment = value;
    }

    [ThreadStatic]
    private static uint s_castEnchantment;

    /// <summary>
    /// Where the card being cast now came from: the deck (0), a treasure card (1) or an item card from gear (2)
    /// (CombatCharms.DECK, TREASURE, ITEM). Its charms and wards carry it (CombatCharms.MarkSource), so a blade or trap
    /// stacks with the same one from another source, as in the game.
    /// </summary>
    internal static int CastSource {
        get => s_castSource;
        set => s_castSource = value;
    }

    [ThreadStatic]
    private static int s_castSource;

    // The enchantment a hanging copy keeps: its own, else the card's being cast now.
    private static uint EnchantmentOf(SpellEffect effect) => effect.m_enchantmentSpellTemplateID != 0 ? effect.m_enchantmentSpellTemplateID : s_castEnchantment;

    /// <summary>The school a spell's hits are boosted by when it is not their damage type (a Balance spell), else null.</summary>
    internal static string BoostSchoolOf(uint spellTemplateId)
        => spellTemplateId != 0 && Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate(spellTemplateId) is SpellTemplate spell
           && string.Equals((string) spell.m_sMagicSchoolName, "Balance", StringComparison.OrdinalIgnoreCase)
            ? "Balance" : null;

    private static float ApplyEffectBody(SpellEffect effect,
                                         SpellEffect[] charms,
                                         CombatDuelSubCircle caster,
                                         CombatDuelSubCircle[] targets,
                                         float critMultiplier,
                                         uint spellTemplateId) {
        var cinematicTime = 0.0f;

        if (effect.m_effectTarget == kEffectTarget.kGlobal) {
            ApplyGlobalEffect(effect, caster._duelActor.Duel, spellTemplateId);

            return cinematicTime;
        }

        if (s_hangingEffects.Contains(effect.m_effectType)) {
            ApplyHangingEffect(effect, targets, spellTemplateId);

            return cinematicTime;
        }

        switch (effect.m_effectType) {
            case kSpellEffects.kDamage:
                cinematicTime += ApplyFlatDamageEffect(effect, charms, caster, targets, critMultiplier);
                break;
            // Damage for each pip the target has (Mana Burn, Steal Pips, Mighty Judgement - Shadow - MOB).
            case kSpellEffects.kDamagePerTotalPipPower:
                cinematicTime += ApplyDamagePerPipEffect(effect, charms, caster, targets, critMultiplier);
                break;
            // No critical (Dark Pact, Voodoo and the like).
            case kSpellEffects.kDamageNoCrit:
                cinematicTime += ApplyFlatDamageEffect(effect, charms, caster, targets);
                break;
            // The damage is shared out among the targets (Qismah's Curse, Scorching Scimitars).
            case kSpellEffects.kDivideDamage: {
                var hit = targets.Where(t => t is not null && t.IsAlive).ToArray();
                if (hit.Length > 0) {
                    var share = effect with { m_effectParam = effect.m_effectParam / hit.Length };
                    cinematicTime += ApplyFlatDamageEffect(share, charms, caster, hit, critMultiplier);
                }

                break;
            }
            case kSpellEffects.kDamageOverTime:
                cinematicTime += ApplyDamageOverTime(effect, charms, caster, targets, spellTemplateId);
                break;
            // A bomb: its damage goes off in one hit once its rounds run out (Fire Elf PA, Timebomb).
            case kSpellEffects.kDeferredDamage:
                cinematicTime += ApplyDamageOverTime(effect, charms, caster, targets, spellTemplateId, deferred: true);
                break;
            case kSpellEffects.kHeal:
                cinematicTime += ApplyFlatHealEffect(effect, charms, caster, targets, critMultiplier);
                break;
            case kSpellEffects.kHealOverTime:
                cinematicTime += ApplyHealOverTime(effect, charms, caster, targets, spellTemplateId);
                break;
            // Heals by a share of the target's maximum health (m_effectParam percent).
            case kSpellEffects.kHealPercent:
            case kSpellEffects.kMaxHealthHeal:
                foreach (var target in targets.Where(t => t?.ParticipantGameStats is not null)) {
                    var healed = DoHealToTarget(target, (int) Math.Ceiling(target.ParticipantGameStats.m_baseHitpoints * effect.m_effectParam / 100.0),
                        RevivesWithHeal(effect, caster, target));
                    RewrittenAI.OnHeal(caster, target, healed);
                }

                break;
            // Brings the target's health up to m_effectParam percent of its maximum (Blessing).
            case kSpellEffects.kSetHealPercent:
                foreach (var target in targets.Where(t => t?.ParticipantGameStats is not null && t.IsAlive)) {
                    var wanted = (int) Math.Ceiling(target.ParticipantGameStats.m_baseHitpoints * effect.m_effectParam / 100.0);
                    var missing = wanted - target.ParticipantGameStats.m_currentHitpoints;
                    if (missing > 0) {
                        target.HealParticipant(missing);
                    }
                }

                break;
            case kSpellEffects.kStealHealth:
                cinematicTime += ApplyStealHealthEffect(effect, charms, caster, targets, critMultiplier);
                break;
            case kSpellEffects.kStun:
                cinematicTime += ApplyStunEffect(effect, targets);
                break;
            // Beguile, Confuse and Spy (CombatResolver.MindEffects.cs).
            case kSpellEffects.kMindControl:
                CombatResolver.ApplyMindControl(effect, caster, targets);
                break;
            case kSpellEffects.kConfusion:
                CombatResolver.ApplyConfusion(effect, targets);
                break;
            case kSpellEffects.kClue:
                CombatResolver.ApplySpied(effect, targets);
                break;
            case kSpellEffects.kSummonCreature:
            case kSpellEffects.kSpawnCreature:
                ApplySummonCreature(effect, caster);
                break;
            case kSpellEffects.kInstantKill:
            case kSpellEffects.kKillCreature:
                cinematicTime += ApplyKillCreatureEffect(effect, targets);
                break;
            case kSpellEffects.kModifyPips:
                ApplyModifyPipsEffect(effect, targets);
                break;
            case kSpellEffects.kModifyPowerPips:
                foreach (var target in targets.Where(t => t is not null && t.IsAlive)) {
                    target.ChangePips(null, effect.m_effectParam);
                }

                break;
            case kSpellEffects.kModifyShadowPips:
                foreach (var target in targets.Where(t => t is not null && t.IsAlive)) {
                    target.ChangePips(null, effect.m_effectParam, shadow: true);
                }

                break;
            // A school pip of the effect's school (Arch Master, Empower - School Pip).
            case kSpellEffects.kModifySchoolPips:
                if (Enum.TryParse<MagicSchool>((string) effect.m_sDamageType, true, out var pipSchool)) {
                    foreach (var target in targets.Where(t => t is not null && t.IsAlive)) {
                        target.ChangePips(pipSchool, effect.m_effectParam);
                    }
                }

                break;
            case kSpellEffects.kMaxHealthDamage:
                cinematicTime += ApplyMaxHealthDamageEffect(effect, targets);
                break;
            // Shadow Backlash Damage: the target's backlash as a share of its health (CombatResolver.ShadowMagic.cs).
            case kSpellEffects.kBacklashDamage:
                CombatResolver.ApplyBacklashDamage(targets);
                break;
            case kSpellEffects.kReshuffle:
                foreach (var target in targets.Where(t => t?._combatDeck is not null)) {
                    ApplyReshuffleEffect(target);
                }

                break;
            case kSpellEffects.kRemoveCharm:
                cinematicTime += ApplyRemoveCharmEffect(effect, targets);
                break;
            case kSpellEffects.kRemoveWard:
                cinematicTime += ApplyRemoveWardEffect(effect, targets);
                break;
            case kSpellEffects.kStealCharm:
                cinematicTime += ApplyStealCharmEffect(effect, caster, targets);
                break;
            case kSpellEffects.kStealWard:
                cinematicTime += ApplyStealWardEffect(effect, caster, targets);
                break;
            case kSpellEffects.kDetonateOverTime:
                cinematicTime += ApplyDetonateEffect(effect, targets);
                break;
            // Cleanses: Triage, Mass Triage, Cleanse, and taking an enemy's heal over time.
            case kSpellEffects.kRemoveOverTime:
                cinematicTime += Remove(targets, t => OverTimes(t, effect.m_disposition), effect);
                break;
            case kSpellEffects.kRemoveAura:
                cinematicTime += Remove(targets, t => Auras(t, effect.m_disposition), effect);
                break;
            // The Devourer's Devour (and its End): the wizard sits out the rounds in between. The game hides them and
            // gives them no cards; the server passes for them so no one waits out the planning countdown.
            case kSpellEffects.kAutoPass:
                foreach (var target in targets.Where(t => t?.ParticipantObject is not null)) {
                    target.AutoPassFor = target.ParticipantObject.m_globalID.Full;
                }

                break;
            case kSpellEffects.kStopAutoPass:
                foreach (var target in targets.Where(t => t is not null)) {
                    target.AutoPassFor = 0;
                }

                break;
            // Push: the caster's own effects go onto the target (Hot Potato, Push Charm).
            case kSpellEffects.kPushCharm:
                cinematicTime += Move(caster, targets, effect, CombatCharms.All, toTarget: true);
                break;
            case kSpellEffects.kPushWard:
                cinematicTime += Move(caster, targets, effect, CombatWards.All, toTarget: true);
                break;
            case kSpellEffects.kPushOverTime:
                cinematicTime += Move(caster, targets, effect, OverTimes, toTarget: true);
                break;
            case kSpellEffects.kStealOverTime:
                cinematicTime += Move(caster, targets, effect, OverTimes, toTarget: false);
                break;
            case kSpellEffects.kSwapCharm:
                cinematicTime += Swap(caster, targets, effect, CombatCharms.All);
                break;
            case kSpellEffects.kSwapWard:
                cinematicTime += Swap(caster, targets, effect, CombatWards.All);
                break;
            case kSpellEffects.kSwapOverTime:
                cinematicTime += Swap(caster, targets, effect, OverTimes);
                break;
            case kSpellEffects.kSwapAll:
                cinematicTime += Swap(caster, targets, effect, CombatCharms.All);
                cinematicTime += Swap(caster, targets, effect, CombatWards.All);
                cinematicTime += Swap(caster, targets, effect, OverTimes);
                break;
            // A card given to the target (a boss's "So here's a card!": Failed Ritual Oni's Locust Swarm, Thrym's Ice
            // Wyvern and some 320 more "GiveSpell" and "ASTH" spells). The card is m_effectParam. The server never did
            // these, so the card never reached the hand. It goes into the target's next hand, as a cheat's AddCard puts
            // it: a wizard sees it at the next planning phase, a creature's AI can pick it.
            case kSpellEffects.kAddSpellToHand:
            case kSpellEffects.kAddSpellToDeck: {
                var card = GivenCard(effect);
                if (card == 0) {
                    Logger.Debug("Spell {0}: {1} names no card.", Logger.Args(spellTemplateId, effect.m_effectType));

                    break;
                }

                foreach (var target in targets.Where(t => t is not null && t.IsAlive)) {
                    if (effect.m_effectType == kSpellEffects.kAddSpellToHand) {
                        target.GiveCardToHand(card);
                    }
                    else {
                        target.GiveCardToDeck(card);
                    }
                }

                break;
            }
            // More (or fewer) rounds on the target's damage or heal over time effects.
            case kSpellEffects.kModifyOverTimeDuration:
                foreach (var target in targets.Where(t => t?._hangingEffects is not null)) {
                    foreach (var overTime in OverTimes(target, effect.m_disposition)) {
                        var index = target._hangingEffects.FindIndex(x => ReferenceEquals(x, overTime));
                        if (index >= 0) {
                            target._hangingEffects[index] = overTime with {
                                m_numRounds = Math.Max(1, overTime.m_numRounds + effect.m_effectParam),
                            };
                            CombatResolver.CarryTags(overTime, target._hangingEffects[index]);
                        }
                    }
                }

                break;
            default:
                if (!s_handledElsewhere.Contains(effect.m_effectType)) {
                    Logger.Debug("Spell {0}: effect {1} is not done by the server; only the game shows it.",
                        Logger.Args(spellTemplateId, effect.m_effectType));
                }

                break;
        }

        return cinematicTime;
    }

    // The card a kAddSpellToHand / kAddSpellToDeck effect gives: the game files keep it in m_effectParam (all 345 of them),
    // m_spellTemplateID as a fallback. 0: none, or no such spell.
    private static uint GivenCard(SpellEffect effect) {
        foreach (var id in new[] { (uint) effect.m_effectParam, effect.m_spellTemplateID }) {
            if (id != 0 && id != uint.MaxValue && Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate(id) is SpellTemplate) {
                return id;
            }
        }

        return 0;
    }

    /// <summary>
    /// KDamagePerTotalPipPower: the game files leave m_effectParam at -1 and put the damage for each pip in m_numRounds
    /// ("100 damage per target pip" is m_numRounds 100). The game works the hit out from the target's pips, power pips
    /// counting 2, and draws it from that; with the -1 taken as the damage, the server hit for 0 while the game showed
    /// the creature killed, so it vanished from its circle and the battle went on.
    /// </summary>
    private static float ApplyDamagePerPipEffect(SpellEffect effect,
                                                 SpellEffect[] charms,
                                                 CombatDuelSubCircle caster,
                                                 CombatDuelSubCircle[] targets,
                                                 float critMultiplier) {
        var perPip = effect.m_numRounds > 0 ? effect.m_numRounds : Math.Max(0, effect.m_effectParam);
        var cinematicTime = 0f;
        var first = true;
        foreach (var target in targets.Where(t => t is not null)) {
            var pips = PipPower(target);
            Logger.Debug("Damage per pip to slot {0}: {1} for each of its {2} pip power.", Logger.Args(target.SlotIndex, perPip, pips));
            var hit = effect with { m_effectType = kSpellEffects.kDamage, m_effectParam = perPip * pips, m_numRounds = 0 };
            var time = ApplyFlatDamageEffect(hit, charms, caster, [target], critMultiplier);
            if (first) {
                cinematicTime = time;
                first = false;
            }
        }

        return cinematicTime;
    }

    // A participant's pips as the game counts them for a pip-power spell: a pip is 1, a power or school pip 2.
    internal static int PipPower(CombatDuelSubCircle who) {
        if (who?.CombatParticipant?.m_pipCount is not { } pips) {
            return 0;
        }

        return pips.m_genericPips + (pips.m_powerPips + pips.m_balancePips + pips.m_deathPips + pips.m_firePips
                                     + pips.m_icePips + pips.m_lifePips + pips.m_mythPips + pips.m_stormPips) * 2;
    }

    private static float ApplyFlatDamageEffect(SpellEffect effect,
                                               SpellEffect[] charms,
                                               CombatDuelSubCircle caster,
                                               CombatDuelSubCircle[] targets,
                                               float critMultiplier = 1) {
        var (cinematicTime, _) = ApplyDamageEffect(effect, charms, caster, targets, critMultiplier);

        return cinematicTime;
    }

    // The damage a spell effect deals before the target's own wards and resist: caster stats, charms and the bubble.
    private static int OutgoingDamage(SpellEffect effect, SpellEffect[] charms, CombatDuelSubCircle caster) {
        int damageFromCaster = effect.m_effectParam;

        // Calculate damage increase from caster stats.
        var boostSchool = s_boostSchool ?? effect.m_sDamageType;
        var damageFlatIncrease = GetFlatDamageIncrease(caster, boostSchool);
        var damagePercentIncrease = 1 + GetPercentDamageIncrease(caster, boostSchool);
        damageFromCaster = (int) Math.Floor((damageFromCaster * damagePercentIncrease) + damageFlatIncrease);

        // Calculate damage changes from hanging effects.
        damageFromCaster = CombatCharms.GetOutgoingDamageFromCharms(charms, damageFromCaster);

        var duel = caster._duelActor.Duel;
        var bubbleDamageIncrease = GetGlobalEffectDamageModifier(duel, effect.m_sDamageType, caster);

        return (int) Math.Floor(damageFromCaster * (1 + bubbleDamageIncrease));
    }

    /// <summary>
    /// The caster's pierce for a damage effect, as a fraction: gear, pierce charms and auras (spears, Infallible), the
    /// card's own pierce (Extraordinary) and a pierce bubble (Age of Reckoning). Only gear counted before.
    /// </summary>
    private static float OutgoingPierce(SpellEffect effect, SpellEffect[] charms, CombatDuelSubCircle caster) {
        var pierce = GetPierce(caster, s_boostSchool ?? effect.m_sDamageType);
        pierce += charms.Where(c => c.m_effectType == kSpellEffects.kModifyOutgoingArmorPiercing).Sum(c => c.m_effectParam) / 100f;
        pierce += effect.m_armorPiercingParam / 100f;
        pierce += GetGlobalEffect(caster._duelActor.Duel, kSpellEffects.kModifyOutgoingArmorPiercing, effect.m_sDamageType, caster) / 100f;

        return Math.Clamp(pierce, 0f, 1f);
    }

    private static float ApplyDamageOverTime(SpellEffect effect,
                                             SpellEffect[] charms,
                                             CombatDuelSubCircle caster,
                                             CombatDuelSubCircle[] targets,
                                             uint spellTemplateId,
                                             bool deferred = false) {
        var cinematicTime = charms.Length * HANGING_EFFECT_CONSUME_TIME;
        var damageFromCaster = OutgoingDamage(effect, charms, caster);
        var pierce = OutgoingPierce(effect, charms, caster);
        var rounds = Math.Max(1, effect.m_numRounds);

        foreach (var target in targets) {
            if (target?._hangingEffects is null || !target.IsAlive) {
                continue;
            }

            // Calculate damage reduction from target stats, less the caster's pierce.
            var damageReductionFlat = GetFlatDamageReduction(target, effect.m_sDamageType);
            var damageReductionPercent = Pierced(GetPercentDamageReduction(target, effect.m_sDamageType), pierce);
            var reducedDamage = (int) Math.Floor(damageFromCaster * (1 - damageReductionPercent) - damageReductionFlat);

            // Ensure that damage isn't negative.
            reducedDamage = Math.Max(reducedDamage, 0);

            // A copy for each target, so a tick never changes the spell itself.
            target._hangingEffects.Add(effect with {
                m_numRounds = rounds,
                // A bomb keeps all of its damage for the one hit at the end.
                m_paramPerRound = deferred ? reducedDamage : reducedDamage / rounds,
                m_spellTemplateID = spellTemplateId != 0 ? spellTemplateId : effect.m_spellTemplateID,
            });
        }

        return cinematicTime;
    }

    private static float ApplyHealOverTime(SpellEffect effect,
                                           SpellEffect[] charms,
                                           CombatDuelSubCircle caster,
                                           CombatDuelSubCircle[] targets,
                                           uint spellTemplateId) {
        var healFromCaster = effect.m_effectParam;
        var cinematicTime = 0.0f;
        var rounds = Math.Max(1, effect.m_numRounds);

        // Calculate heal increase from gear
        var percentOutgoingHealIncrease = GetPercentOutgoingHealIncrease(caster);
        healFromCaster = (int) Math.Ceiling(healFromCaster * (1 + percentOutgoingHealIncrease));

        // Calculate heal increase/decrease from hanging effects on caster
        cinematicTime += charms.Length * HANGING_EFFECT_CONSUME_TIME;
        healFromCaster = CombatCharms.GetOutgoingHealFromCharms(charms, healFromCaster);

        // Calculate heal increase from current bubble
        var duel = caster._duelActor.Duel;
        var bubbleHealIncrease = GetGlobalEffectHealingModifier(duel, caster);
        healFromCaster = (int) Math.Ceiling(healFromCaster * (1 + bubbleHealIncrease));

        foreach (var target in targets) {
            if (target?._hangingEffects is null || !target.IsAlive) {
                continue;
            }

            // Calculate heal increase from target stats
            var percentIncomingHealIncrease = GetPercentIncomingHealIncrease(target);
            var healPerTarget = (int) Math.Ceiling(healFromCaster * (1 + percentIncomingHealIncrease));

            RewrittenAI.OnHeal(caster, target, healPerTarget);
            target._hangingEffects.Add(effect with {
                m_numRounds = rounds,
                m_paramPerRound = healPerTarget / rounds,
                m_spellTemplateID = spellTemplateId != 0 ? spellTemplateId : effect.m_spellTemplateID,
            });
        }

        return cinematicTime;
    }

    private static float ApplyStealHealthEffect(SpellEffect effect,
                                                SpellEffect[] charms,
                                                CombatDuelSubCircle caster,
                                                CombatDuelSubCircle[] targets,
                                                float critMultiplier) {
        var (cinematicTime, damageDealt) = ApplyDamageEffect(effect, charms, caster, targets, critMultiplier);
        var casterHealTotal = (int) Math.Floor(damageDealt * (effect.m_healModifier > 0 ? effect.m_healModifier : 0.5f));
        DoHealToTarget(caster, casterHealTotal);

        return cinematicTime;
    }

    private static (float cinematicTime, int damageDealt) ApplyDamageEffect(SpellEffect effect,
                                                                            SpellEffect[] charms,
                                                                            CombatDuelSubCircle caster,
                                                                            CombatDuelSubCircle[] targets,
                                                                            float critMultiplier = 1) {
        var cinematicTime = charms.Length * HANGING_EFFECT_CONSUME_TIME;
        var damageFromCaster = OutgoingDamage(effect, charms, caster);

        var casterStats = caster?.ParticipantGameStats;
        Logger.Debug("Damage from slot {0}: effect {1} base {2}, after boosts and charms {3} (before crits, extra x{4}). Raw stats: damage {5} school + {6} all,"
                     + " flat {7}, pierce {8} school + {9} all, charms [{10}].",
            Logger.Args(caster?.SlotIndex, effect.m_effectType, effect.m_effectParam, damageFromCaster, critMultiplier,
                caster?.GetStatBySchool(casterStats?.m_dmgBonusPercent, effect.m_sDamageType), casterStats?.m_dmgBonusPercentAll,
                caster is null ? 0 : GetFlatDamageIncrease(caster, effect.m_sDamageType),
                caster?.GetStatBySchool(casterStats?.m_apBonusPercent, effect.m_sDamageType), casterStats?.m_apBonusPercentAll,
                string.Join(", ", charms.Select(c => $"{c.m_effectType} {c.m_effectParam}"))));

        // Pierce (armor piercing) goes through the target's shields first, then what is left through its resist.
        var pierce = OutgoingPierce(effect, charms, caster);

        // Apply damage to each target
        var damageDealt = 0;
        var hits = new List<string>();
        foreach (var target in targets) {
            if (target?._hangingEffects is null) {
                continue;
            }

            // A landed critical multiplies the fully-boosted outgoing damage by a variable factor (this target's block
            // lowers it); wards and resist still reduce it.
            var damage = (int) Math.Floor(damageFromCaster * CritOn(target, critMultiplier, isHeal: false));
            var pierceLeft = pierce;

            // Pierce traps and the like on the target (kModifyIncomingArmorPiercing): more (or, when negative, less)
            // pierce for hits against it. A trap goes once used; an aura stays.
            var incomingPierce = CombatCharms.OnePerSpell(target._hangingEffects.Where(x => x?.m_effectType == kSpellEffects.kModifyIncomingArmorPiercing
                && (string.IsNullOrEmpty(x.m_sDamageType) || CombatCharms.SchoolMatches(x.m_sDamageType, effect.m_sDamageType))));
            if (incomingPierce.Count > 0) {
                pierceLeft = Math.Clamp(pierceLeft + incomingPierce.Sum(x => x.m_effectParam) / 100f, 0f, 1f);
                CombatWards.Consume(target, incomingPierce);
            }

            // Teammates with an Intercept (Shadow Sentinel, Renegade Druid's Druids) take their share of the hit before
            // the target's shields see it, in the order they cast it; they are hit once the cast is over, with only
            // their resist, as in the game (CombatResolver.ShadowMagic.cs, FlushIntercepts). Before, the interceptor
            // was hit at once and stopped intercepting when that defeated it, while the game kept it intercepting to
            // the end of the cast, so the two disagreed on who was hurt and health jumped at the next round.
            foreach (var (interceptor, interceptPercent) in CombatResolver.Interceptors(target)) {
                var share = CombatResolver.InterceptShare(damage, interceptPercent);
                if (share <= 0) {
                    continue;
                }

                damage -= share;
                s_pendingIntercepts.Add(new PendingIntercept(interceptor, share, effect.m_sDamageType,
                    effect.m_effectType == kSpellEffects.kStealHealth ? caster : null,
                    effect.m_healModifier > 0 ? effect.m_healModifier : 0.5f));
                hits.Add($"{TargetName(interceptor)}: intercepts {share}");
            }

            // Calculate damage changes from target hanging effects.
            var wards = CombatWards.FindAppliedWards(target, effect);
            wards = CombatWards.GetWardsBySchool([.. wards], effect.m_sDamageType, out var finalSchool);
            cinematicTime += wards.Count * HANGING_EFFECT_CONSUME_TIME;
            damage = CombatWards.GetIncomingDamageFromWards(wards, damage, ref pierceLeft);

            // A cheat's "hits heal me": that share of the hit heals the target instead.
            var turned = (int) Math.Floor(damage * Math.Clamp(target.HitShare("HealFromHits"), 0, 100) / 100.0);
            var dealt = DoDamageToTarget(target, damage - turned, finalSchool, pierceLeft);
            if (turned > 0 && target.IsAlive) {
                target.HealParticipant(turned);
                target.SyncParticipantHealth();
            }

            HitShares(caster, target, dealt);
            damageDealt += dealt;
            hits.Add($"{TargetName(target)}: dealt {dealt}");

            // The shields, traps and prism this hit used go; an absorb stays until it is used up.
            CombatWards.Consume(target, wards);
        }

        TellRealDamage(caster, hits);

        return (cinematicTime, damageDealt);
    }

    // An interceptor's share of a hit, waiting for the end of the cast (the game's CombatParticipant list at +0x320,
    // applied by CombatSpellEffects::ProcessInterceptDamage once the action is done). A Steal Health hit heals its caster
    // from what the interceptor loses.
    private readonly record struct PendingIntercept(CombatDuelSubCircle Interceptor, int Damage, string School,
                                                    CombatDuelSubCircle Stealer, float HealModifier);

    // A duel resolves one cast at a time on its thread.
    [ThreadStatic] private static List<PendingIntercept> s_pendingInterceptsList;
    private static List<PendingIntercept> s_pendingIntercepts => s_pendingInterceptsList ??= [];

    /// <summary>
    /// The end of a cast: each interceptor takes the shares it caught, through its own resist (no shields), as the game
    /// does. Called by CombatActionResolver after every cast and once more at the end of the round.
    /// </summary>
    internal static void FlushIntercepts() {
        if (s_pendingInterceptsList is not { Count: > 0 } pending) {
            return;
        }

        var all = pending.ToList();
        pending.Clear();
        foreach (var hit in all) {
            if (hit.Interceptor?.ParticipantGameStats is null || !hit.Interceptor.IsAlive) {
                continue;
            }

            var taken = DoDamageToTarget(hit.Interceptor, hit.Damage, hit.School);
            hit.Interceptor.SyncParticipantHealth();
            Logger.Information("Slot {0} | Intercepted {1} ({2}), took {3}.", Logger.Args(hit.Interceptor.SlotIndex, hit.Damage, hit.School, taken));
            if (hit.Stealer is { IsAlive: true } stealer && taken > 0) {
                DoHealToTarget(stealer, (int) Math.Floor(taken * hit.HealModifier));
            }
        }
    }

    // The game works out its own damage number with its diminishing returns, so it can show less than the server
    // dealt. The caster gets the real amount per enemy in chat. The lines are off until a wizard turns them on with
    // `.stats damage`.
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> DamageLinesOn = new();

    private static void TellRealDamage(CombatDuelSubCircle caster, List<string> hits) {
        if (hits.Count == 0 || caster is not { IsHumanPlayer: true, ParticipantActor: not null }
            || caster._wizard is null || !DamageLinesOn.ContainsKey(caster._wizard.CharId)) {
            return;
        }

        // One line per enemy, so an AoE lists each one.
        foreach (var hit in hits) {
            caster.ParticipantActor.Tell(new Imcodec.MessageLayer.Generated.EXTENDEDBASE_2_PROTOCOL.MSG_SERVERMESSAGE { Message = hit, Modal = 0 });
        }
    }

    private static readonly Dictionary<ulong, string> s_creatureNames = [];

    // The enemy's name as the game shows it: a custom's own name, else the creature's from the ID catalog.
    internal static string TargetName(CombatDuelSubCircle target) {
        var creature = target.ParticipantObject;
        if (target.IsHumanPlayer || creature is null) {
            return $"Slot {target.SlotIndex + 1}";
        }

        if (Customs.NameOf(creature.m_globalID.Full) is { } custom) {
            return custom;
        }

        var templateId = (ulong) creature.m_templateID.Full;
        lock (s_creatureNames) {
            if (!s_creatureNames.TryGetValue(templateId, out var name)) {
                name = Imlight.CoreLib.Shared.Resources.IdCatalog.IsReady
                    ? Imlight.CoreLib.Shared.Resources.IdCatalog.Search(Imlight.CoreLib.Shared.Resources.IdCatalogKind.Creature,
                        templateId.ToString(), 1).FirstOrDefault()?.Name
                    : null;
                if (name is not null) {
                    s_creatureNames[templateId] = name;
                }
            }

            return name ?? $"Slot {target.SlotIndex + 1}";
        }
    }

    /// <summary>
    /// A damage over time tick (or a bomb going off) on <paramref name="target"/>: the target's shields, traps and
    /// prism for its school change it and are used up, as in the game. Before, every ward of every school changed each
    /// tick and none was ever used.
    /// </summary>
    /// <returns>How many wards the tick used.</returns>
    internal static int TickDamage(CombatDuelSubCircle target, SpellEffect overTime, int damage) {
        var wards = CombatWards.FindAppliedWards(target, overTime);
        wards = CombatWards.GetWardsBySchool([.. wards], overTime.m_sDamageType, out _);
        damage = CombatWards.GetIncomingDamageFromWards(wards, damage);
        damage = CapDamage(target, damage);
        target.DamageParticipant(Math.Max(0, damage));
        CombatWards.Consume(target, wards);

        return wards.Count;
    }

    private static float ApplyFlatHealEffect(SpellEffect effect,
                                             SpellEffect[] charms,
                                             CombatDuelSubCircle caster,
                                             CombatDuelSubCircle[] targets,
                                             float critMultiplier = 1) {
        int healFromCaster = effect.m_effectParam;
        var cinematicTime = 0.0f;

        // Calculate heal increase from gear
        var percentOutgoingHealIncrease = GetPercentOutgoingHealIncrease(caster);
        healFromCaster = (int) Math.Ceiling(healFromCaster * (1 + percentOutgoingHealIncrease));

        // Calculate heal increase/decrease from hanging effects on caster
        cinematicTime += charms.Length * HANGING_EFFECT_CONSUME_TIME;
        healFromCaster = CombatCharms.GetOutgoingHealFromCharms(charms, healFromCaster);

        // Calculate heal increase from current bubble
        var duel = caster._duelActor.Duel;
        var bubbleHealIncrease = GetGlobalEffectHealingModifier(duel, caster);
        healFromCaster = (int) Math.Ceiling(healFromCaster * (1 + bubbleHealIncrease));

        // Apply heal to each target. A landed critical doubles the fully-boosted outgoing heal (a teammate never blocks
        // it); incoming heal boosts still apply.
        foreach (var target in targets) {
            if (target is not null) {
                var heal = (int) Math.Ceiling(healFromCaster * CritOn(target, critMultiplier, isHeal: true));
                var healed = DoHealToTarget(target, heal, RevivesWithHeal(effect, caster, target));
                // Rewritten AI: healing gives the healer threat (RewrittenAI.cs).
                RewrittenAI.OnHeal(caster, target, healed);
            }
        }

        return cinematicTime;
    }

    private static void ApplyReshuffleEffect(CombatDuelSubCircle caster)
        => caster.Reshuffle();

    /// <summary>
    /// Aegis and Indemnity: a protected charm or ward survives one removal or steal and loses its protection.
    /// Returns the chosen effects that really go.
    /// </summary>
    private static List<SpellEffect> Unprotected(CombatDuelSubCircle target, SpellEffect remover, IEnumerable<SpellEffect> chosen) {
        var going = new List<SpellEffect>();
        foreach (var hanging in chosen.ToList()) {
            var index = target._hangingEffects.FindIndex(x => ReferenceEquals(x, hanging));
            if (hanging.m_protected && !remover.m_bypassProtection && index >= 0) {
                target._hangingEffects[index] = hanging with { m_protected = false };
                CombatResolver.CarryTags(hanging, target._hangingEffects[index]);
            }
            else {
                going.Add(hanging);
            }
        }

        return going;
    }

    // How many a removal or steal takes: -1 (and anything below 1) means all of them.
    private static int HowMany(SpellEffect effect) => effect.m_effectParam < 1 ? int.MaxValue : effect.m_effectParam;

    private static float ApplyRemoveCharmEffect(SpellEffect effect, CombatDuelSubCircle[] targets)
        => Remove(targets, t => CombatCharms.All(t, effect.m_disposition), effect);

    // Stun blocks stay: a ward removal does not take them.
    private static float ApplyRemoveWardEffect(SpellEffect effect, CombatDuelSubCircle[] targets)
        => Remove(targets, t => [.. CombatWards.All(t, effect.m_disposition).Where(x => x.m_effectType != kSpellEffects.kStunBlock)], effect);

    private static float Remove(CombatDuelSubCircle[] targets, Func<CombatDuelSubCircle, List<SpellEffect>> find, SpellEffect effect) {
        var cinematicTime = 0.0f;
        foreach (var target in targets) {
            if (target?._hangingEffects is null) {
                continue;
            }

            var going = Unprotected(target, effect, find(target).Take(HowMany(effect)));
            cinematicTime += going.Count * HANGING_EFFECT_CONSUME_TIME;
            CombatCharms.RemoveExact(target._hangingEffects, going);
        }

        return cinematicTime;
    }

    private static float ApplyStealCharmEffect(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets)
        => Move(caster, targets, effect, CombatCharms.All, toTarget: false);

    private static float ApplyStealWardEffect(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets)
        => Move(caster, targets, effect, (t, d) => [.. CombatWards.All(t, d).Where(x => x.m_effectType != kSpellEffects.kStunBlock)],
                toTarget: false);

    // Moves effects between the caster and each target: a push gives the caster's own, a steal takes the target's.
    private static float Move(CombatDuelSubCircle caster, CombatDuelSubCircle[] targets, SpellEffect effect,
                              Func<CombatDuelSubCircle, kHangingDisposition, List<SpellEffect>> find, bool toTarget) {
        var cinematicTime = 0.0f;
        foreach (var target in targets) {
            if (target?._hangingEffects is null || caster?._hangingEffects is null || ReferenceEquals(target, caster)) {
                continue;
            }

            var from = toTarget ? caster : target;
            var to = toTarget ? target : caster;
            var going = Unprotected(from, effect, find(from, effect.m_disposition).Take(HowMany(effect)));
            cinematicTime += going.Count * HANGING_EFFECT_CONSUME_TIME;
            CombatCharms.RemoveExact(from._hangingEffects, going);
            to._hangingEffects.AddRange(going);
        }

        return cinematicTime;
    }

    // Swaps the effects of a kind between the caster and each target.
    private static float Swap(CombatDuelSubCircle caster, CombatDuelSubCircle[] targets, SpellEffect effect,
                              Func<CombatDuelSubCircle, kHangingDisposition, List<SpellEffect>> find) {
        var cinematicTime = 0.0f;
        foreach (var target in targets) {
            if (target?._hangingEffects is null || caster?._hangingEffects is null || ReferenceEquals(target, caster)) {
                continue;
            }

            var mine = find(caster, effect.m_disposition).Take(HowMany(effect)).ToList();
            var theirs = find(target, effect.m_disposition).Take(HowMany(effect)).ToList();
            CombatCharms.RemoveExact(caster._hangingEffects, mine);
            CombatCharms.RemoveExact(target._hangingEffects, theirs);
            caster._hangingEffects.AddRange(theirs);
            target._hangingEffects.AddRange(mine);
            cinematicTime += (mine.Count + theirs.Count) * HANGING_EFFECT_CONSUME_TIME;
        }

        return cinematicTime;
    }

    // A participant's damage over time (harmful) and heal over time (beneficial) effects, newest first.
    private static List<SpellEffect> OverTimes(CombatDuelSubCircle target, kHangingDisposition disposition)
        => target?._hangingEffects is { } hanging
            ? [.. hanging.Where(x => x?.m_effectType is kSpellEffects.kDamageOverTime or kSpellEffects.kHealOverTime
                                      or kSpellEffects.kDeferredDamage
                                     && CombatCharms.Disposed(x, disposition)).Reverse()]
            : [];

    private static List<SpellEffect> Auras(CombatDuelSubCircle target, kHangingDisposition disposition)
        => target?._hangingEffects is { } hanging
            ? [.. hanging.Where(x => CombatRequirements.IsAura(x) && !CombatResolver.IsShadowSelf(x) && CombatCharms.Disposed(x, disposition)).Reverse()]
            : [];

    /// <summary>
    /// Puts a charm, ward or aura on each target: a copy each, carrying the spell's id. Every target used to get the
    /// spell's own effect object, so an absorb shared one pool among all its targets, using it changed the spell for
    /// the rest of the battle, and with no spell id only one charm and one ward ever counted on a hit.
    /// </summary>
    private static void ApplyHangingEffect(SpellEffect effect, CombatDuelSubCircle[] targets, uint spellTemplateId) {
        var id = spellTemplateId != 0 ? spellTemplateId : effect.m_spellTemplateID;
        foreach (var target in targets) {
            if (target?._hangingEffects is not { } hanging) {
                continue;
            }

            var copy = effect with {
                m_spellTemplateID = id,
                m_enchantmentSpellTemplateID = EnchantmentOf(effect),
                m_paramPerRound = effect.m_effectType == kSpellEffects.kAbsorbDamage ? effect.m_effectParam : effect.m_paramPerRound,
            };

            CombatCharms.MarkSource(copy, s_castSource);

            // A participant has one aura at a time: a new one (Fortify, Amplify, Frenzy...) takes the old one's place.
            if (CombatRequirements.IsAura(copy)) {
                hanging.RemoveAll(x => CombatRequirements.IsAura(x) && !CombatResolver.StaysWithNewAura(x) && (x.m_spellTemplateID != id || id == 0));
            }

            hanging.Add(copy);
        }
    }

    // Deals a percentage of the target's maximum health; m_effectParam is the percent.
    private static float ApplyMaxHealthDamageEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        var cinematicTime = 0.0f;
        foreach (var target in targets) {
            if (target is null || !target.IsAlive) {
                continue;
            }

            var maxHealth = target.ParticipantGameStats.m_baseHitpoints;
            var damage = (int) Math.Floor(maxHealth * (effect.m_effectParam / 100.0f));
            target.DamageParticipant(damage);
        }

        return cinematicTime;
    }

    // Adds or removes generic pips (signed m_effectParam). Gains respect the 7-pip cap; steals
    // only take generic pips, so a power-pip-only target keeps them.
    private static void ApplyModifyPipsEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        foreach (var target in targets) {
            if (target is null || !target.IsAlive) {
                continue;
            }

            var pipCount = target.CombatParticipant.m_pipCount;
            var genericPips = pipCount.m_genericPips;
            if (effect.m_effectParam >= 0) {
                pipCount.m_genericPips = (byte) Math.Min(genericPips + effect.m_effectParam,
                                                        CombatDuelSubCircle.MAX_PIP_COUNT - (CombatDuelSubCircle.TotalPips(pipCount) - genericPips));
            }
            else {
                pipCount.m_genericPips = (byte) Math.Max(genericPips + effect.m_effectParam, 0);
            }
        }
    }

    // Sets off the targets' damage (or heal) over time effects at once: each deals what it has left, times
    // m_healModifier (2 for "Detonate 200"). m_effectParam is how many to set off, below 0 for all of them.
    private static float ApplyDetonateEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        var cinematicTime = 0.0f;
        var heals = effect.m_disposition == kHangingDisposition.kBeneficial;
        var kind = heals ? kSpellEffects.kHealOverTime : kSpellEffects.kDamageOverTime;
        var multiplier = effect.m_healModifier > 0 ? effect.m_healModifier : 1f;

        foreach (var target in targets) {
            if (target is null || target.ParticipantObject is null || !target.IsAlive) {
                continue;
            }

            var overTime = target._hangingEffects.Where(x => x.m_effectType == kind && x.m_numRounds > 0).ToList();
            if (effect.m_effectParam >= 0) {
                overTime = [.. overTime.Take(effect.m_effectParam)];
            }

            if (overTime.Count == 0) {
                continue;
            }

            var total = (int) Math.Floor(overTime.Sum(x => (long) x.m_paramPerRound * x.m_numRounds) * multiplier);
            CombatCharms.RemoveExact(target._hangingEffects, overTime);
            cinematicTime += overTime.Count * HANGING_EFFECT_CONSUME_TIME;

            if (heals) {
                target.HealParticipant(total);
            }
            else {
                target.DamageParticipant(total);
            }

            Logger.Information("Detonate on slot {0}: {1} over time effects, {2} {3}.",
                               Logger.Args(target.SlotIndex, overTime.Count, total, heals ? "healing" : "damage"));
        }

        return cinematicTime;
    }

    // Kills the effect's targets outright; the round cleanup sends MSG_COMBATDEATH for the corpse.
    // kKillCreature only kills the named creature: m_effectParam is the template id to match.
    private static float ApplyKillCreatureEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        foreach (var target in targets) {
            if (target is null || target.ParticipantObject is null || !target.IsAlive) {
                continue;
            }

            if (effect.m_effectType == kSpellEffects.kKillCreature
                && target.ParticipantObject.m_templateID.Full != (ulong) effect.m_effectParam) {
                continue;
            }

            target.DamageParticipant(target.ParticipantGameStats.m_currentHitpoints);
        }

        return 0.0f;
    }

    // m_effectParam is the creature template id to spawn.
    private static void ApplySummonCreature(SpellEffect effect, CombatDuelSubCircle caster) {
        if (effect.m_effectParam <= 0 || caster?._duelActor is null) {
            return;
        }

        caster._duelActor.SummonMinion((uint) effect.m_effectParam, caster);
    }

    /// <summary>
    /// The cast's stun resist roll (0 to 99), sent to the game in its CombatAction (m_stunResistRoll) so the game
    /// shows the same resist the server decided; null rolls per target.
    /// </summary>
    [ThreadStatic] internal static byte? StunResistRoll;

    // The crit roll of the cast being resolved (CombatCriticals.cs), or null outside a cast.
    [ThreadStatic] internal static CombatCriticals.CastCrits Crits;

    // The crit multiplier one target takes from this hit: the cast's roll against it (only an enemy's block counts),
    // times any multiplier the caller passed.
    private static float CritOn(CombatDuelSubCircle target, float critMultiplier, bool isHeal)
        => Crits is { } crits && target is not null ? crits.For(target, isHeal).Multiplier * critMultiplier : critMultiplier;

    private static float ApplyStunEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        var cinematicTime = 0.0f;

        foreach (var target in targets) {
            // If this target is dead, do nothing.
            if (target is null || !target.IsAlive) {
                continue;
            }

            // Check to see if this target has a stun block.
            var spellBlock = target._hangingEffects.FirstOrDefault(x => x.m_effectType == kSpellEffects.kStunBlock);
            if (spellBlock is not null) {
                // Remove the stun block and do nothing else.
                CombatCharms.RemoveExact(target._hangingEffects, [spellBlock]);
                cinematicTime += HANGING_EFFECT_CONSUME_TIME;

                continue;
            }

            // Stun Resistance (a fraction, 1.45 for 145%) is the chance to shrug the stun off; 100% or more always does.
            var stunResist = target._wizard is not null ? target.ParticipantGameStats?.m_stunResistancePercent ?? 0f : 0f;
            var roll = StunResistRoll is { } castRoll ? castRoll / 100.0 : Random.Shared.NextDouble();
            if (stunResist > 0 && roll < stunResist) {
                Logger.Information("{0} resisted a stun (Stun Resistance {1:P0}).", Logger.Args(target.ParticipantObject?.m_debugName ?? $"slot {target.SlotIndex}", stunResist));

                continue;
            }

            Logger.Information("Stun on {0}: Stun Resistance {1:P0}, not resisted.", Logger.Args(target.ParticipantObject?.m_debugName ?? $"slot {target.SlotIndex}", stunResist));
            if (target.TryStun()) {
                // A stun of more than one round (m_effectParam) keeps the target stunned for that long.
                if (effect.m_effectParam > 1) {
                    target.CombatParticipant.m_stunned = Math.Max(target.CombatParticipant.m_stunned, effect.m_effectParam);
                }

                // Creature was stunned. Add a stun block hanging effect.
                var stunBlockEffect = new SpellEffect {
                    m_effectType = kSpellEffects.kStunBlock,
                    m_spellTemplateID = effect.m_spellTemplateID,
                };

                target._hangingEffects.Add(stunBlockEffect);
            }
        }

        return cinematicTime;
    }

    /// <summary>
    /// Puts a global (a bubble) on the battlefield. One bubble at a time: a new spell's bubble takes the old one's
    /// place, but a bubble with two effects (Age of Reckoning: pierce and critical) keeps both.
    /// </summary>
    private static void ApplyGlobalEffect(SpellEffect spellEffect, Duel duel, uint spellTemplateId) {
        var effects = duel.m_duelModifier.m_battlefieldEffects;
        var id = spellTemplateId != 0 ? spellTemplateId : spellEffect.m_spellTemplateID;
        effects.RemoveAll(x => x is null || id == 0 || x.m_spellTemplateID != id);
        effects.Add(spellEffect with { m_spellTemplateID = id });
    }

    private static int DoDamageToTarget(CombatDuelSubCircle target, int damage, string damageType, float pierce = 0) {
        // Calculate damage reduction from target stats, less the pierce the shields left.
        var damageReductionFlat = GetFlatDamageReduction(target, damageType);
        var damageReductionPercent = Pierced(GetPercentDamageReduction(target, damageType), pierce);
        var reducedDamage = (int) Math.Floor(damage * (1 - damageReductionPercent) - damageReductionFlat);

        // Ensure that damage isn't negative.
        var beforeCap = Math.Max(reducedDamage, 0);
        reducedDamage = CapDamage(target, beforeCap);

        // The game works a hit out on its own; when it gets more than this, it shows a creature dying that the server
        // keeps alive. Logged to compare.
        Logger.Debug("Damage to slot {0}: {1} {2} in, resist {3:P0} (after pierce {4:P0}), flat {5}, {6} after resist{7}, health {8} -> {9}.",
            Logger.Args(target.SlotIndex, damage, damageType, GetPercentDamageReduction(target, damageType), damageReductionPercent,
                damageReductionFlat, beforeCap, reducedDamage < beforeCap ? $", capped to {reducedDamage}" : "",
                target.ParticipantGameStats?.m_currentHitpoints, (target.ParticipantGameStats?.m_currentHitpoints ?? 0) - reducedDamage));

        target.DamageParticipant(reducedDamage);

        return reducedDamage;
    }

    // Cheats: the last hit each side saw, thorns back on the attacker and lifesteal for it (never below 1 health).
    private static void HitShares(CombatDuelSubCircle caster, CombatDuelSubCircle target, int dealt) {
        // Rewritten AI: the damage a hit really did counts as threat (RewrittenAI.cs), on or off.
        RewrittenAI.OnDamage(caster, target, dealt);
        target.CheatLastHitTaken = dealt;
        if (caster is null || caster == target || dealt <= 0) {
            return;
        }

        caster.CheatLastHitDealt = dealt;
        var thorns = dealt * target.HitShare("Thorns") / 100;
        var now = caster.ParticipantGameStats?.m_currentHitpoints ?? 0;
        if (thorns > 0 && now > 1) {
            caster.DamageParticipant(Math.Min(thorns, now - 1));
            caster.SyncParticipantHealth();
            Logger.Information("Slot {0} | Thorns: {1} damage back to slot {2}.", Logger.Args(target.SlotIndex, Math.Min(thorns, now - 1), caster.SlotIndex));
        }

        var stolen = dealt * caster.HitShare("Lifesteal") / 100;
        if (stolen > 0 && caster.IsAlive) {
            caster.HealParticipant(stolen);
            caster.SyncParticipantHealth();
            Logger.Information("Slot {0} | Lifesteal: heals {1}.", Logger.Args(caster.SlotIndex, stolen));
        }
    }

    // Equalize and the like: a bubble or ward that caps the damage of one hit.
    private static int CapDamage(CombatDuelSubCircle target, int damage) {
        var caps = (target._duelActor?.Duel?.m_duelModifier?.m_battlefieldEffects ?? [])
            .Concat(target._hangingEffects ?? [])
            .Where(x => x?.m_effectType == kSpellEffects.kMaximumIncomingDamage && x.m_effectParam > 0)
            .Select(x => x.m_effectParam)
            .ToList();

        return caps.Count > 0 ? Math.Min(damage, caps.Min()) : damage;
    }

    /// <summary>
    /// A heal aimed at one teammate who is defeated brings them back with the heal, as in the real game. A heal on a
    /// whole side only heals who stands.
    /// </summary>
    private static bool RevivesWithHeal(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle target)
        => target is { IsAlive: false, Occupied: true } && caster is not null && target.OccupiedTeam == caster.OccupiedTeam
           && effect.m_effectTarget is kEffectTarget.kFriendlySingle or kEffectTarget.kFriendlySingleNotMe;

    /// <summary>
    /// A heal landing on the target: its heal wards (Infection-style -heal, or +heal) change it and are used up, then
    /// the target's incoming heal stat. Heal wards were kept but never read. With revive, a defeated target gets up
    /// with the heal (up to its most health).
    /// </summary>
    private static int DoHealToTarget(CombatDuelSubCircle target, int heal, bool revive = false) {
        if (target?.ParticipantGameStats is null) {
            return 0;
        }

        var wards = CombatCharms.OnePerSpell((target._hangingEffects ?? [])
            .Where(x => x?.m_effectType is kSpellEffects.kModifyIncomingHeal or kSpellEffects.kModifyIncomingHealFlat)).ToList();
        foreach (var ward in wards) {
            heal = ward.m_effectType == kSpellEffects.kModifyIncomingHeal
                ? (int) Math.Floor(heal * (1 + ward.m_effectParam / 100.0f))
                : heal + ward.m_effectParam;
        }

        CombatCharms.RemoveExact(target._hangingEffects, wards.Where(x => !CombatRequirements.IsAura(x)));

        var percentIncomingHealIncrease = GetPercentIncomingHealIncrease(target);
        heal = Math.Max(0, (int) Math.Ceiling(heal * (1 + percentIncomingHealIncrease)));
        if (revive && !target.IsAlive) {
            if (heal > 0) {
                // A wizard's server health already counts gear; a creature's most health is its base and bonus.
                var stats = target.ParticipantGameStats;
                var most = target.IsHumanPlayer ? stats.m_baseHitpoints : stats.m_baseHitpoints + stats.m_bonusHitpoints;
                target.SetHealthTo(most > 0 ? Math.Min(heal, most) : heal);
                Logger.Information("Slot {0} | A heal brings them back with {1} health.", Logger.Args(target.SlotIndex, stats.m_currentHitpoints));
            }

            return heal;
        }

        target.HealParticipant(heal);

        return heal;
    }

    private static float GetFlatDamageIncrease(CombatDuelSubCircle caster, string damageType) {
        var damageFlatIncrease = caster.GetStatBySchool(caster.ParticipantGameStats.m_dmgBonusFlat, damageType);

        return damageFlatIncrease + caster.ParticipantGameStats.m_dmgBonusFlatAll;
    }

    /// <summary>
    /// Damage, resist, pierce and accuracy stats are all fractions (0.29 for 29%): gear, jewels, pets and creatures alike,
    /// as the "Stat added" log lines show. This used to read any total above 1.5 as percent and divide it by 100, so The
    /// One Ring's +300% damage turned 440% into 4% and the server's Tempest did a third of what the game showed. Kept as
    /// the one place that says what unit a stat is in.
    /// </summary>
    internal static float AsFraction(float value)
        => value;

    private static float GetPercentDamageIncrease(CombatDuelSubCircle caster, string damageType) {
        var damagePercentIncrease = caster.GetStatBySchool(caster.ParticipantGameStats.m_dmgBonusPercent, damageType);
        damagePercentIncrease = AsFraction(damagePercentIncrease + caster.ParticipantGameStats.m_dmgBonusPercentAll);

        return damagePercentIncrease;
    }

    /// <summary>
    /// The caster's pierce (armor piercing) for a school as a fraction, 0 to 1. Gear, jewels and the Bosses tab give it
    /// (m_apBonusPercent); before this nothing in battle read it.
    /// </summary>
    internal static float GetPierce(CombatDuelSubCircle caster, string damageType) {
        var stats = caster.ParticipantGameStats;
        if (stats is null || MagicSchools.GetMagicSchool(damageType) is null) {
            return 0f;
        }

        return Math.Clamp(AsFraction(caster.GetStatBySchool(stats.m_apBonusPercent, damageType) + stats.m_apBonusPercentAll), 0f, 1f);
    }

    // Pierce lowers resist down to zero, never below: a weakness (resist under zero) stays as it is.
    private static float Pierced(float resist, float pierce)
        => resist > 0 ? Math.Max(0f, resist - pierce) : resist;

    private static float GetFlatDamageReduction(CombatDuelSubCircle target, string damageType) {
        var stats = CombatPolymorph.TimedForm(target) ?? target.ParticipantGameStats;
        var damageReductionFlat = target.GetStatBySchool(stats.m_dmgReduceFlat, damageType);

        return damageReductionFlat + stats.m_dmgReduceFlatAll;
    }

    private static float GetPercentDamageReduction(CombatDuelSubCircle target, string damageType) {
        // A creature in another form for some rounds takes hits with that form's resists (CombatPolymorph.TimedForm).
        var stats = CombatPolymorph.TimedForm(target) ?? target.ParticipantGameStats;
        var damageReductionPercent = target.GetStatBySchool(stats.m_dmgReducePercent, damageType);

        return AsFraction(damageReductionPercent + stats.m_dmgReducePercentAll);
    }

    private static float GetPercentOutgoingHealIncrease(CombatDuelSubCircle caster)
        => caster.ParticipantGameStats.m_healBonusPercentAll;

    private static float GetPercentIncomingHealIncrease(CombatDuelSubCircle target)
        => target.ParticipantGameStats.m_healIncBonusPercentAll;

    // The bubble's damage change for a school: a school bubble (Inferno Salamander's) or an all-school one (Power Play
    // gives +25% to all, sDamageType "All", and was never matched).
    private static float GetGlobalEffectDamageModifier(Duel duel, string damageType, CombatDuelSubCircle caster)
        => GetGlobalEffect(duel, kSpellEffects.kModifyOutgoingDamage, damageType, caster) / 100.0f;

    // Bubbles a player's cheat put up, with the side they help. The game only draws the lookalike bubble at its own size,
    // so a cheat size that also reached the other side made its hits far bigger on the server than the game showed: a
    // 666% global made a boss's Minotaur Death Sun hit for 10,013 where the game drew 921, and a wizard the game showed
    // standing was found dead next round.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SpellEffect, object> s_oneSided = new();

    /// <summary>Makes a bubble help only the given side (a player cheat's "to all ally spells" global).</summary>
    internal static void KeepToSide(SpellEffect bubble, CombatTeam side) {
        if (bubble is not null) {
            s_oneSided.AddOrUpdate(bubble, side);
        }
    }

    // Whether a bubble works for this caster: every bubble does, except one kept to the other side.
    private static bool WorksFor(SpellEffect bubble, CombatDuelSubCircle caster)
        => caster is null || !s_oneSided.TryGetValue(bubble, out var side) || (CombatTeam) side == caster.OccupiedTeam;

    /// <summary>The sum of the battlefield's effects of a type for a school (or for all schools).</summary>
    internal static int GetGlobalEffect(Duel duel, kSpellEffects type, string school, CombatDuelSubCircle caster = null) {
        var effects = duel?.m_duelModifier?.m_battlefieldEffects;
        if (effects is null) {
            return 0;
        }

        return effects.Where(x => x is not null && x.m_effectType == type && WorksFor(x, caster)
                                  && (school is null || CombatCharms.SchoolMatches(x.m_sDamageType, school)))
            .Sum(x => x.m_effectParam);
    }

    private static float GetGlobalEffectHealingModifier(Duel duel, CombatDuelSubCircle caster) {
        var healBubble = duel.m_duelModifier.m_battlefieldEffects
            .FirstOrDefault(x => x?.m_effectType == kSpellEffects.kModifyOutgoingHeal && WorksFor(x, caster));

        if (healBubble is not null) {
            return healBubble.m_effectParam / 100.0f;
        }

        return 0.0f;
    }

}
