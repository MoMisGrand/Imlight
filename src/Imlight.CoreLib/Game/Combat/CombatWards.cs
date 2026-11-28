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
 * COMBAT DEFENSIVE MODIFIER SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Manages damage resistance and absorption (wards) that modify incoming spell 
 * effects based on magic school and effect type.
 * 
 * USAGE EXAMPLE:
 * var wards = CombatWards.FindAppliedWards(target, effect);
 * int modifiedDamage = CombatWards.GetIncomingDamageFromWards(wards, initialDamage);
 * 
 * NOTE:
 * Handles different ward types including damage reductions, absorb shields,
 * and damage type conversion effects. Maintains proper application order for
 * multiple ward effects.
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 3/18/2025
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Spells;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Provides utility methods for handling defensive combat modifiers (wards) in combat.
/// </summary>
/// <remarks>
/// Manages the selection and application of incoming damage modifiers, determining which
/// wards affect specific incoming spells based on damage type. Handles both beneficial
/// (damage reducing, absorbing) and harmful (damage increasing) wards.
/// </remarks>
internal static class CombatWards {

    // The wards that change incoming damage: shields, traps, absorbs, prisms and flat ones.
    private static bool IsDamageWard(SpellEffect x) => x?.m_effectType is kSpellEffects.kModifyIncomingDamage
        or kSpellEffects.kAbsorbDamage or kSpellEffects.kModifyIncomingDamageType or kSpellEffects.kModifyIncomingDamageFlat;

    /// <summary>
    /// The wards on the target that change incoming damage, in the order they were put on. Damage auras (Fortify,
    /// Brace, Frenzy's trap) are among them; they are never used up (see <see cref="Consume"/>).
    /// </summary>
    internal static List<SpellEffect> FindAppliedWards(CombatDuelSubCircle target,
                                                       SpellEffect spellEffect,
                                                       kHangingDisposition disposition = kHangingDisposition.kBoth)
        => target?._hangingEffects is { } hanging
            ? [.. hanging.Where(x => IsDamageWard(x) && CombatCharms.Disposed(x, disposition))]
            : [];

    /// <summary>
    /// Every ward on the participant (not auras) of a disposition, newest first: what a removal or steal takes. Shields
    /// are the beneficial ones, traps the harmful ones. (The old lists had them the wrong way round, and kept only one
    /// ward in all, since wards carried no spell id.)
    /// </summary>
    internal static List<SpellEffect> All(CombatDuelSubCircle target, kHangingDisposition disposition = kHangingDisposition.kBoth)
        => target?._hangingEffects is { } hanging
            ? [.. hanging.Where(x => x is not null && CombatRequirements.IsWard(x) && CombatCharms.Disposed(x, disposition)).Reverse()]
            : [];

    /// <summary>
    /// Calculates the incoming damage from the given wards.
    /// </summary>
    internal static int GetIncomingDamageFromWards(List<SpellEffect> wards, int initialDamage = 0) {
        var noPierce = 0f;

        return GetIncomingDamageFromWards(wards, initialDamage, ref noPierce);
    }

    /// <summary>
    /// Calculates the incoming damage from the given wards, with the caster's pierce (a fraction) taken off each shield
    /// in turn. What a shield does not use goes on to the next, and what is left (in pierce) to the target's resist.
    /// </summary>
    internal static int GetIncomingDamageFromWards(List<SpellEffect> wards, int initialDamage, ref float pierce) {
        foreach (var ward in wards) {
            if (ward.m_effectType == kSpellEffects.kAbsorbDamage) {
                // Absorbs will absorb the flat damage, up to the effect param.
                var absorbAmount = ward.m_paramPerRound;
                var absorbedDamage = Math.Max(0, Math.Min(initialDamage, absorbAmount));

                ward.m_paramPerRound -= absorbedDamage;

                initialDamage -= absorbedDamage;
                continue;
            }

            // Type conversion wards change the school only, never the amount.
            if (ward.m_effectType == kSpellEffects.kModifyIncomingDamageType) {
                continue;
            }

            if (ward.m_effectType == kSpellEffects.kModifyIncomingDamageFlat) {
                initialDamage = Math.Max(0, initialDamage + ward.m_effectParam);
                continue;
            }

            var damageChange = ward.m_effectParam / 100.0f;
            if (damageChange < 0 && pierce > 0) {
                var pierced = Math.Min(pierce, -damageChange);
                damageChange += pierced;
                pierce -= pierced;
            }

            initialDamage = (int) Math.Floor(initialDamage * (1 + damageChange));
        }

        return Math.Max(0, initialDamage);
    }

    /// <summary>
    /// The wards that change a hit of <paramref name="school"/>, one of each spell, in the order they were put on. A prism
    /// for the hit's school (or for all schools) turns the hit into its school (<paramref name="finalSchool"/>) where it
    /// stands: the shields and traps put on before it count with the old school, the ones after it with the new one.
    /// </summary>
    /// <remarks>
    /// A prism's m_sDamageType is the school it converts and m_effectParam the new school's name hash (Fire Prism: Fire to
    /// 72777, Ice). The prism was read as a school index (so it did nothing) and went off on any school. Before 2026-11-19
    /// the prism always went first, so a trap put on before it (Storm Trap, then Storm Prism) was skipped by the server
    /// while the game used it up: the bubbles and the damage disagreed.
    /// </remarks>
    internal static List<SpellEffect> GetWardsBySchool(SpellEffect[] wards, string school, out string finalSchool) {
        finalSchool = school;
        var used = new List<SpellEffect>();
        var prismUsed = false;

        foreach (var ward in wards ?? []) {
            if (ward is null) {
                continue;
            }

            if (ward.m_effectType == kSpellEffects.kModifyIncomingDamageType) {
                // One prism a hit, the first one for the school the hit has at that point.
                if (prismUsed || !CombatCharms.SchoolMatches(ward.m_sDamageType, finalSchool)) {
                    continue;
                }

                var converted = MagicSchools.GetMagicSchool((uint) ward.m_effectParam)?.m_schoolName
                                ?? MagicSchools.GetMagicSchool(ward.m_effectParam)?.m_schoolName;
                if (!string.IsNullOrEmpty(converted)) {
                    finalSchool = converted;
                }

                prismUsed = true;
                used.Add(ward);

                continue;
            }

            if (CombatCharms.SchoolMatches(ward.m_sDamageType, finalSchool)) {
                used.Add(ward);
            }
        }

        // One of each spell (an enchanted one counts apart from the plain one); the prism is kept as it is.
        var kept = new HashSet<SpellEffect>(CombatCharms.OnePerSpell(used.Where(w => w.m_effectType != kSpellEffects.kModifyIncomingDamageType)),
                                            ReferenceEqualityComparer.Instance);

        return [.. used.Where(w => w.m_effectType == kSpellEffects.kModifyIncomingDamageType || kept.Contains(w))];
    }

    /// <summary>
    /// Takes the used wards off the target: a shield, trap or prism goes once used, an absorb once it has nothing left,
    /// and an aura stays until its rounds run out.
    /// </summary>
    internal static void Consume(CombatDuelSubCircle target, IEnumerable<SpellEffect> used) {
        CombatCharms.RemoveExact(target?._hangingEffects, used.Where(x => !CombatRequirements.IsAura(x)
            && (x.m_effectType != kSpellEffects.kAbsorbDamage || x.m_paramPerRound <= 0)));
    }

}
