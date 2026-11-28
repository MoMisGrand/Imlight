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
 */

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Imlight.CoreLib.WizardData.Implementations;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.Game.Combat;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.IO;
using Imlight.Common;

namespace Imlight.CoreLib.Shared.Behaviors;

[Serializable]
public class ServerWizGameStats : IClientTypeProvider<WizGameStats> {

    // These are stats relevant to the player's character, and not ones we can calculate from any other data.
    public int m_currentHitpoints;
    public int m_currentGold;
    public int m_baseHitpoints;
    public int m_baseMana;
    public int m_currentEventCurrency1;
    public int m_currentEventCurrency2;
    public int m_currentPvPCurrency;
    public int m_currentMana;
    public int m_currentArenaPoints;
    public List<int> m_spellChargeBase;
    public float m_potionMax;
    public float m_potionCharge;
    public Ladder m_pArenaLadder;
    public Ladder m_pDerbyLadder;
    public Ladder m_bracketLader;
    public int m_bonusHitpoints;
    public int m_bonusMana;
    public int m_bonusEnergy;
    public int m_referenceLevel;
    public byte m_gardeningLevel;
    public int m_gardeningXP;
    public bool m_invisibleToFriends;
    public bool m_showItemLock;
    public bool m_questFinderEnabled;
    // The player turned the spellbook's Quest Finder off in the game's options. It is on otherwise, as on live; the game
    // only asks for it (MSG_ADDQUESTFINDER) when the stats say it is on, and they always said off.
    public bool m_questFinderOff;
    public int m_buddyListLimit;
    public bool m_dontAllowFriendFinderCodes;
    public bool m_shadowMagicUnlocked;
    // Shadow pip slots of this wizard's own (.intothedarkness gives 1, .sp slots sets it); 0 follows the settings.
    public int m_shadowPipSlots;
    // "Shadow Dancer" (Moon Cliffs) is done: shadow magic like the game ([Battle] ShadowMagicNeedsQuest).
    public bool m_shadowQuestDone;
    // The astral school picked with .astral on top of the wizard's own ("Sun", "Moon", "Star", "Shadow"); empty for none.
    public string m_astralSchool;
    public byte m_fishingLevel;
    public int m_fishingXP;
    public uint m_subscriberBenefitFlags;
    public uint m_elixirBenefitFlags;
    public byte m_monsterMagicLevel;
    public int m_monsterMagicXP;
    public bool m_playerChatChannelIsPublic;
    public int m_extraInventorySpace;
    public bool m_rememberLastRealm;
    public bool m_newSpellbookLayoutWarning;
    public int m_pipConversionBaseAllSchools;
    public uint m_purchasedCustomEmotes1;
    public uint m_purchasedCustomTeleportEffects1;
    // Photomancy filters of this wizard's own (each bit one filter); [Photomancy] AllFilters sends every one.
    public uint m_photoFilters;
    public uint m_equippedTeleportEffect;
    public uint m_highestWorld1ID;
    public uint m_highestWorld2ID;
    public List<uint> m_activeClassProjectsList;
    public List<uint> m_disabledItemSlotIDs;
    public uint m_adventurePowerCooldownTime;
    public uint m_purchasedCustomEmotes2;
    public uint m_purchasedCustomTeleportEffects2;
    public uint m_purchasedCustomEmotes3;
    public uint m_purchasedCustomTeleportEffects3;
    public bool m_friendlyPlayer;
    public int m_emojiSkinTone;
    public uint m_showPVPOption;
    public int m_favoriteSlot;
    public byte m_cantripLevel;
    public int m_cantripXP;
    public int m_levelScaled;
    public int m_baseGoldPouch;
    public int m_baseEventCurrency1Pouch;


    // These are stats that we can calculate from other data, and don't need to be stored in the player's character data.
    [JsonIgnore] public int m_baseEventCurrency2Pouch;
    [JsonIgnore] public int m_basePvPCurrencyPouch;
    [JsonIgnore] public int m_energyMax;
    [JsonIgnore] public List<float> m_dmgBonusPercent;
    [JsonIgnore] public List<float> m_dmgBonusFlat;
    [JsonIgnore] public List<float> m_accBonusPercent;
    [JsonIgnore] public List<float> m_apBonusPercent;
    [JsonIgnore] public List<float> m_dmgReducePercent;
    [JsonIgnore] public List<float> m_dmgReduceFlat;
    [JsonIgnore] public List<float> m_accReducePercent;
    [JsonIgnore] public List<float> m_healBonusPercent;
    [JsonIgnore] public List<float> m_healIncBonusPercent;
    [JsonIgnore] public List<int> m_spellChargeBonus;
    [JsonIgnore] public float m_dmgBonusPercentAll;
    [JsonIgnore] public float m_dmgBonusFlatAll;
    [JsonIgnore] public float m_accBonusPercentAll;
    [JsonIgnore] public float m_apBonusPercentAll;
    [JsonIgnore] public float m_dmgReducePercentAll;
    [JsonIgnore] public float m_dmgReduceFlatAll;
    [JsonIgnore] public float m_accReducePercentAll;
    [JsonIgnore] public float m_healBonusPercentAll;
    [JsonIgnore] public float m_healIncBonusPercentAll;
    [JsonIgnore] public int m_spellChargeBonusAll;
    [JsonIgnore] public float m_powerPipBase;
    [JsonIgnore] public float m_powerPipBonusPercentAll;
    [JsonIgnore] public float m_xpPercentIncrease;
    [JsonIgnore] public List<float> m_criticalHitPercentBySchool;
    [JsonIgnore] public List<float> m_blockPercentBySchool;
    [JsonIgnore] public List<float> m_criticalHitRatingBySchool;
    [JsonIgnore] public List<float> m_blockRatingBySchool;
    [JsonIgnore] public int m_balanceMastery;
    [JsonIgnore] public int m_deathMastery;
    [JsonIgnore] public int m_fireMastery;
    [JsonIgnore] public int m_iceMastery;
    [JsonIgnore] public int m_lifeMastery;
    [JsonIgnore] public int m_mythMastery;
    [JsonIgnore] public int m_stormMastery;
    [JsonIgnore] public int m_maximumNumberOfIslands;
    [JsonIgnore] public float m_stunResistancePercent;
    [JsonIgnore] public int m_shadowPipMax;
    [JsonIgnore] public List<float> m_fishingLuckBonusPercent;
    [JsonIgnore] public float m_fishingLuckBonusPercentAll;
    [JsonIgnore] public List<float> m_pipConversionRatingPerSchool;
    [JsonIgnore] public float m_pipConversionPercentAll;
    [JsonIgnore] public List<float> m_pipConversionPercentPerSchool;
    [JsonIgnore] public List<int> m_pipConversionBasePerSchool;
    [JsonIgnore] public float m_archmasteryBase;
    [JsonIgnore] public float m_archmasteryBonus;
    // Archmastery % from gear, jewels, pets and creature stats (the game's table holds 0.05 for +5%, -0.5 for -50%).
    [JsonIgnore] public float m_archmasteryBonusPercent;
    [JsonIgnore] public float m_criticalHitPercentAll;
    [JsonIgnore] public float m_blockPercentAll;
    [JsonIgnore] public float m_criticalHitRatingAll;
    [JsonIgnore] public float m_blockRatingAll;
    [JsonIgnore] public float m_shadowPipRating;
    [JsonIgnore] public float m_bonusShadowPipRating;
    [JsonIgnore] public float m_shadowPipRateAccumulated;
    [JsonIgnore] public float m_shadowPipRateThreshold;
    [JsonIgnore] public int m_shadowPipRatePercentage;
    [JsonIgnore] public int m_highestCharacterLevelOnAccount;
    [JsonIgnore] public int m_highestCharacterWorldOnAccount;
    [JsonIgnore] public uint m_schoolID;
    [JsonIgnore] public ByteString m_currentZoneName;
    [JsonIgnore] public int m_petActChance;
    [JsonIgnore] public float m_shadowPipBonusPercent;
    [JsonIgnore] public float m_wispBonusPercent;
    [JsonIgnore] public float m_pipConversionRatingAll;
    [JsonIgnore] public byte m_startingPips;
    [JsonIgnore] public byte m_startingPowerPips;

    // What AstralSchools.Apply last added, so it can be taken back before the perks are added again.
    [JsonIgnore] internal AstralPerks AstralPerksAdded;

    [JsonIgnore] public MagicSchool MagicSchool;
    [JsonIgnore] public int Level;

    // ctor
    public ServerWizGameStats(MagicSchool magicSchool, int level) {
        MagicSchool = magicSchool;
        // A new wizard's school straight away (it was only set when a saved wizard loaded, so a wizard made since the server
        // started had none in battle until the next restart).
        m_schoolID = (uint) magicSchool;
        Level = level;

        m_baseGoldPouch = ConfigurationManager.Settings["Character.BaseGoldPouch"].AsInt();
        m_baseEventCurrency1Pouch = ConfigurationManager.Settings["Character.BaseLunariPouch"].AsInt();
    }

    /// <summary>
    /// Copies the stats of the wizard with full health and mana. A duel that must not change the wizard fights with
    /// the copy.
    /// </summary>
    internal ServerWizGameStats CopyForDuel() {
        var copy = (ServerWizGameStats) MemberwiseClone();
        copy.m_currentHitpoints = m_baseHitpoints;
        copy.m_currentMana = m_baseMana;

        return copy;
    }

    private bool ShadowSlotsShown => CombatDuelSubCircle.ShadowPipsOn && (!CombatDuelSubCircle.ShadowMagicNeedsQuest || m_shadowQuestDone);

    /// <summary>
    /// Clears what gear, pets and jewels add, so the stats can be added up again. Without it every rebuild added the
    /// gear on top of the last one: logging in rebuilt twice, so 67% resist was 134% in battle (immune).
    /// </summary>
    internal void ClearEquipmentStats() {
        AstralPerksAdded = default;
        m_bonusShadowPipRating = 0;
        m_dmgBonusPercent = null;
        m_dmgBonusFlat = null;
        m_accBonusPercent = null;
        m_apBonusPercent = null;
        m_dmgReducePercent = null;
        m_dmgReduceFlat = null;
        m_criticalHitRatingBySchool = null;
        m_blockRatingBySchool = null;
        m_pipConversionRatingPerSchool = null;
        m_pipConversionRatingAll = 0;
        m_archmasteryBonus = 0;
        m_archmasteryBonusPercent = 0;
        m_dmgBonusPercentAll = 0;
        m_dmgBonusFlatAll = 0;
        m_accBonusPercentAll = 0;
        m_apBonusPercentAll = 0;
        m_dmgReducePercentAll = 0;
        m_dmgReduceFlatAll = 0;
        m_healBonusPercentAll = 0;
        m_healIncBonusPercentAll = 0;
        m_powerPipBonusPercentAll = 0;
        m_stunResistancePercent = 0;
        m_criticalHitRatingAll = 0;
        m_blockRatingAll = 0;
        m_startingPips = 0;
        m_startingPowerPips = 0;
        m_balanceMastery = m_deathMastery = m_fireMastery = m_iceMastery = 0;
        m_lifeMastery = m_mythMastery = m_stormMastery = 0;
    }

    internal void SetBaseStats() {
        var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(MagicSchool, Level);

        this.m_baseHitpoints = baseStats.m_hitpoints;
        this.m_baseMana = baseStats.m_mana;
        this.m_powerPipBase = baseStats.m_pipChance;
        this.m_energyMax = baseStats.m_petEnergy;
    }

    /// <summary>
    /// Returns a full <see cref="WizGameStats"/> object that contains all stats relevant to combat.
    /// </summary>
    /// <returns></returns>
    public WizGameStats GetCombatGameStats() {
        return new WizGameStats() {
            m_stunResistancePercent = m_stunResistancePercent,
            m_baseHitpoints = m_baseHitpoints,
            m_currentHitpoints = m_currentHitpoints,
            m_baseMana = m_baseMana,
            m_currentMana = m_currentMana,
            m_dmgBonusPercent = m_dmgBonusPercent,
            m_dmgBonusFlat = m_dmgBonusFlat,
            m_accBonusPercent = m_accBonusPercent,
            m_apBonusPercent = m_apBonusPercent,
            m_dmgReducePercent = m_dmgReducePercent,
            m_dmgReduceFlat = m_dmgReduceFlat,
            m_accReducePercent = m_accReducePercent,
            m_healBonusPercent = m_healBonusPercent,
            m_healIncBonusPercent = m_healIncBonusPercent,
            m_spellChargeBonus = m_spellChargeBonus,
            m_dmgBonusPercentAll = m_dmgBonusPercentAll,
            m_dmgBonusFlatAll = m_dmgBonusFlatAll,
            m_accBonusPercentAll = m_accBonusPercentAll,
            m_apBonusPercentAll = m_apBonusPercentAll,
            m_dmgReducePercentAll = m_dmgReducePercentAll,
            m_dmgReduceFlatAll = m_dmgReduceFlatAll,
            m_accReducePercentAll = m_accReducePercentAll,
            m_healBonusPercentAll = m_healBonusPercentAll,
            m_healIncBonusPercentAll = m_healIncBonusPercentAll,
            m_spellChargeBonusAll = m_spellChargeBonusAll,
            m_powerPipBase = m_powerPipBase,
            m_powerPipBonusPercentAll = m_powerPipBonusPercentAll,
            m_xpPercentIncrease = m_xpPercentIncrease,
            // The wizard's school; the battle health bar shows its icon from this. Always the real school, astral or
            // not.
            m_schoolID = m_schoolID != 0 ? m_schoolID : (uint) MagicSchool,
            // The client's cinematic re-simulates the crit from the rating and percent we send here.
            m_criticalHitPercentBySchool = ToChanceList(m_criticalHitRatingBySchool, Level),
            m_blockPercentBySchool = ToChanceList(m_blockRatingBySchool, Level),
            m_criticalHitRatingBySchool = m_criticalHitRatingBySchool,
            m_blockRatingBySchool = m_blockRatingBySchool,
            m_criticalHitRatingAll = m_criticalHitRatingAll,
            m_blockRatingAll = m_blockRatingAll,
            m_criticalHitPercentAll = CombatCriticals.RatingToChance(m_criticalHitRatingAll, Level),
            m_blockPercentAll = CombatCriticals.RatingToChance(m_blockRatingAll, Level),
            // School Mastery from amulets and other gear: the game only lets a power pip pay 2 for a mastered school's
            // cards when the battle stats say so. Left out, mastery cards it could afford stayed greyed out.
            m_balanceMastery = m_balanceMastery,
            m_deathMastery = m_deathMastery,
            m_fireMastery = m_fireMastery,
            m_iceMastery = m_iceMastery,
            m_lifeMastery = m_lifeMastery,
            m_mythMastery = m_mythMastery,
            m_stormMastery = m_stormMastery,
        };
    }

    private static List<float> ToChanceList(List<float> ratings, int level) {
        if (ratings is null) {
            return null;
        }

        var chances = new List<float>(ratings.Count);
        foreach (var rating in ratings) {
            chances.Add(CombatCriticals.RatingToChance(rating, level));
        }

        return chances;
    }

    /// <summary>
    /// Returns a minimalist <see cref="WizGameStats"/> object that only contains base level/magic school stats.
    /// Expects that the caller will fill in the rest of the stats.
    /// </summary>
    /// <returns></returns>
    public WizGameStats GetClientTypeAlternative() {
        var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(MagicSchool, Level);

        return new WizGameStats() {
            // The character sheet shows it.
            m_stunResistancePercent = m_stunResistancePercent,
            // We want *only* base level/magic school stats here.
            // We can't send the character game stats because the EquipmentService will broadcast the equipment effects,
            // causing each stat to duplicate.
            m_baseHitpoints = baseStats.m_hitpoints,
            m_baseMana = baseStats.m_mana,
            m_energyMax = baseStats.m_petEnergy,
            m_powerPipBase = baseStats.m_pipChance,

            m_baseGoldPouch = m_baseGoldPouch,
            m_currentHitpoints = m_currentHitpoints,
            m_currentGold = m_currentGold,
            m_currentEventCurrency1 = m_currentEventCurrency1,
            m_currentEventCurrency2 = m_currentEventCurrency2,
            // Event currency 2 is Beastmoon's Battle Coins; the match window shows "current/pouch".
            m_baseEventCurrency2Pouch = Game.Battlegrounds.BeastmoonProgress.BattleCoinCap,
            m_currentPvPCurrency = m_currentPvPCurrency,
            m_currentMana = m_currentMana,
            m_currentArenaPoints = m_currentArenaPoints,
            m_spellChargeBase = m_spellChargeBase,
            m_potionMax = m_potionMax,
            m_potionCharge = m_potionCharge,
            m_pArenaLadder = m_pArenaLadder,
            m_pDerbyLadder = m_pDerbyLadder,
            m_bracketLader = m_bracketLader,
            m_bonusHitpoints = m_bonusHitpoints,
            m_bonusMana = m_bonusMana,
            m_bonusEnergy = m_bonusEnergy,
            m_referenceLevel = m_referenceLevel,
            m_gardeningLevel = m_gardeningLevel,
            m_gardeningXP = m_gardeningXP,
            m_invisibleToFriends = m_invisibleToFriends,
            m_showItemLock = m_showItemLock,
            // Castle space; never sent before, while equipping a castle did nothing.
            m_maximumNumberOfIslands = Imlight.CoreLib.Game.Housing.HousingSettings.CastleSpace,
            m_questFinderEnabled = !m_questFinderOff,
            m_buddyListLimit = m_buddyListLimit,
            m_dontAllowFriendFinderCodes = m_dontAllowFriendFinderCodes,
            // The client shows the Spell Deck's Shadow tab from this, so it is on whenever shadow pips are on
            // ([Battle] ShadowPips), as the shadow trainers are; the Shadow tab went missing when it waited for
            // "Shadow Dancer". Battles send their own stats, so shadow pips still wait for it.
            m_shadowMagicUnlocked = m_shadowMagicUnlocked || CombatDuelSubCircle.ShadowPipsOn,
            // With [Battle] ShadowMagicNeedsQuest, the shadow pip slots wait for "Shadow Dancer" (gear rating shows in battle).
            m_shadowPipMax = m_shadowPipSlots > 0 ? m_shadowPipSlots
                : ShadowSlotsShown || m_shadowMagicUnlocked
                ? CombatDuelSubCircle.ShownPlayerShadowSlots
                : m_shadowPipMax,
            m_fishingLevel = m_fishingLevel,
            m_fishingXP = m_fishingXP,
            // The member benefits switched on in the Imlight app ([Character] MemberBenefits when it has set none).
            m_subscriberBenefitFlags = Imlight.CoreLib.Game.Tools.MemberBenefits.Flags(m_subscriberBenefitFlags),
            m_elixirBenefitFlags = m_elixirBenefitFlags,
            m_monsterMagicLevel = m_monsterMagicLevel,
            m_monsterMagicXP = m_monsterMagicXP,
            m_playerChatChannelIsPublic = m_playerChatChannelIsPublic,
            m_extraInventorySpace = m_extraInventorySpace,
            m_rememberLastRealm = m_rememberLastRealm,
            m_newSpellbookLayoutWarning = m_newSpellbookLayoutWarning,
            m_pipConversionBaseAllSchools = m_pipConversionBaseAllSchools,
            // The level table's Archmastery; the client adds gear and jewels to it for the character sheet.
            m_archmasteryBase = Imlight.CoreLib.Game.Combat.Archmastery.BaseRating(MagicSchool, Level),
            m_purchasedCustomEmotes1 = m_purchasedCustomEmotes1,
            m_purchasedCustomTeleportEffects1 = m_purchasedCustomTeleportEffects1,
            m_photoFilters = Imlight.CoreLib.Game.Photomancy.Photomancy.Filters(m_photoFilters),
            m_equippedTeleportEffect = m_equippedTeleportEffect,
            m_highestWorld1ID = m_highestWorld1ID,
            m_highestWorld2ID = m_highestWorld2ID,
            m_activeClassProjectsList = m_activeClassProjectsList,
            m_disabledItemSlotIDs = m_disabledItemSlotIDs,
            m_adventurePowerCooldownTime = m_adventurePowerCooldownTime,
            m_purchasedCustomEmotes2 = m_purchasedCustomEmotes2,
            m_purchasedCustomTeleportEffects2 = m_purchasedCustomTeleportEffects2,
            m_purchasedCustomEmotes3 = m_purchasedCustomEmotes3,
            m_purchasedCustomTeleportEffects3 = m_purchasedCustomTeleportEffects3,
            m_friendlyPlayer = m_friendlyPlayer,
            m_emojiSkinTone = m_emojiSkinTone,
            m_showPVPOption = m_showPVPOption,
            m_favoriteSlot = m_favoriteSlot,
            m_cantripLevel = m_cantripLevel,
            m_cantripXP = m_cantripXP,
            m_levelScaled = m_levelScaled,
            m_highestCharacterLevelOnAccount = m_highestCharacterLevelOnAccount,
            m_highestCharacterWorldOnAccount = m_highestCharacterWorldOnAccount,
            // The character page's school (the astral school with [AstralSchools] ShowAsSchoolIcon on).
            m_schoolID = AstralSchools.ShownSchoolId(MagicSchool, m_astralSchool),
        };
    }
    
}
