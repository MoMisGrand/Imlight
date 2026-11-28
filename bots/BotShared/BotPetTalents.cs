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

using System.Linq;

namespace Imlight.CoreLib.Game.BotShared;

/// <summary>
/// The pet talents players look for, best first, for any bot's pet: its first five are the pet's talents and the next
/// one it lacks is its jewel's.
/// <list type="bullet">
/// <item>Damage: Dealer (school, flat 10), Pain-Giver (6 every school), Giver (6 school), Pain-Bringer (3 every school),
/// Boon (3 school).</item>
/// <item>Resist: Spell-Proof (10 every school), Spell-Defying (5 every school); the school wards are worse ("Uni, the
/// bridge ends here").</item>
/// <item>Pierce: Armor Breaker (3), Armor Piercer (2), every school only.</item>
/// <item>Accuracy: Sniper (9 school), Eye and Shot (less); pip talents; may-casts are nice to have.</item>
/// </list>
/// The names are the game's (its pet jewels carry the same names). The pet's stats are 260 each (PET_STAT).
/// </summary>
internal static class BotPetTalents {

    /// <summary>Every pet stat (Strength, Intellect, Agility, Will, Power) at this.</summary>
    internal const int PET_STAT = 260;

    internal static readonly string[] Stats = ["Strength", "Intellect", "Agility", "Will", "Power"];

    /// <summary>The talents for a school's wizard of a style, best first.</summary>
    /// <remarks>
    /// Accuracy or power pips already too high from his gear: the universal accuracy talents (Sniper, Sharp-Eye,
    /// Sharp-Shot, Keen Eyes) take the school ones' and Pip Boost's places.
    /// </remarks>
    internal static string[] For(string school, BotStyle style = BotStyle.Hitter, bool accuracyFull = false, bool pipsFull = false) {
        // The universal setup (school ""): damage and pierce to every school first, then resist and accuracy to every school.
        if (string.IsNullOrEmpty(school)) {
            return ["Pain-Giver", "Pain-Bringer", "Armor Breaker", "Armor Piercer", "Spell-Proof", "Spell-Defying", "Sniper", "Sharp-Eye", "Sharp-Shot"];
        }

        var talents = Base(school, style);
        if (!accuracyFull && !pipsFull) {
            return talents;
        }

        var list = talents.Select(t => t == $"{school}-Sniper" ? "Sniper"
            : t == $"{school}-Eye" ? "Sharp-Eye"
            : t == $"{school}-Shot" ? "Sharp-Shot"
            : t == "Pip Boost" && pipsFull ? "Keen Eyes"
            : t).ToList();
        if (!list.Contains("Sniper")) {
            // A tank or healer: one universal accuracy talent after its own.
            list.Add("Sniper");
        }

        return list.Distinct().ToArray();
    }

    private static string[] Base(string school, BotStyle style) => style switch {
        // Full healing: outgoing healing first, then the healing may-casts, then resist (names the game lacks are skipped).
        BotStyle.FullHealer => ["Healtastic", "Healer", "Healing Current", "Unicorn", "Fairy", "Sprite Swarm", "Spritely", "Spell-Proof", "Spell-Defying"],
        // Full tank: resist first, then health, healing taken and the may-casts that keep him up.
        BotStyle.FullTank => ["Spell-Proof", "Spell-Defying", $"{school}-Proof", "Health Boost", "Add Health", "Healthy", "Stun Block", "Fairy", "Unicorn"],
        // A tank: resist first, then the hits ("Spell-Proof", "Spell-Defying").
        BotStyle.Tank => ["Spell-Proof", "Spell-Defying", "Pain-Giver", $"{school}-Dealer", $"{school}-Giver", "Armor Breaker", "Unicorn", "Fairy"],
        // A healer: the healing may-casts, then resist and damage.
        BotStyle.Healer => ["Unicorn", "Fairy", "Spell-Proof", "Spell-Defying", "Pain-Giver", $"{school}-Dealer", "Armor Breaker", "Sprite Swarm"],
        _ => Hitter(school),
    };

    private static string[] Hitter(string school) => [
        $"{school}-Dealer", "Pain-Giver", "Spell-Proof", "Spell-Defying", $"{school}-Giver",
        "Armor Breaker", "Pain-Bringer", $"{school}-Sniper", "Armor Piercer", $"{school}-Boon",
        $"{school}-Eye", $"{school}-Shot", "Pip Boost", "Unicorn", "Fairy",
    ];

}
