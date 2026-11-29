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

using Imcodec.IO;
using Imcodec.Math;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Effects;
using Imlight.CoreLib.Game.ItemSafety;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Shared.Utilities;
using Imlight.CoreLib.WizardData.Collections;
using System;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Serialization;
using Imlight.CoreLib.Game.Rentals;
using Raven.Client.Exceptions;

namespace Imlight.CoreLib.WizardData.Models.Player;

[Serializable]
public class Wizard {

    public ulong AccountId { get; set; }
    public ulong CharId {
        get;
        set {
            var gameObjectId = GetGameObjectId(value);
            field = value;
            GameObject.m_characterId = (GID) value;
            GameObject.m_globalID = gameObjectId;
            GameObject.m_permID = gameObjectId;
        }
    }
    [JsonIgnore] public ulong GameObjectID => GetGameObjectId(CharId);

    // Player objects use a separate ID from saved characters. Zero means no player.
    // Keep this mapping here so offline callers do not need an attached Wizard.
    public static ulong GetGameObjectId(ulong charId) => charId == 0 ? 0 : checked(charId + 2);

    // Only for player object IDs; item, NPC and zone IDs use their own identities.
    public static bool TryGetCharacterId(ulong gameObjectId, out ulong charId) {
        charId = gameObjectId > 2 ? gameObjectId - 2 : 0;
        return charId != 0;
    }
    public string Zone { get; set; }
    public string ZoneDisplayName { get; set; }
    public string PreviousZone { get; set; }
    // Whether Zone is an instance (a dungeon, a tower, a house, an arena). A login never goes back into one: it
    // starts at SafeZone, the last place outside any instance, like live does.
    public bool ZoneIsInstance { get; set; }
    public string SafeZone { get; set; }
    public string SafeZoneDisplayName { get; set; }
    public string SafeLocation { get; set; }

    public ulong InteriorStowedMountId { get; set; }
    // Crowns, and whether the starting crowns were given ([Character] StartingCrowns).
    public int Crowns { get; set; }
    public bool StartingCrownsGiven { get; set; }
    // .overdose: every battle starts with Quickening already cast on this wizard.
    public bool Overdose { get; set; }
    // The missed quest rewards already given back to this wizard (Game/Quests/QuestRewardRepair).
    public List<string> RewardRepairs { get; set; } = [];
    // The best reward each finished quest gave, where it is more than its first one (Game/Quests/QuestRewardCatchUp).
    public Dictionary<string, QuestRewardCredit> QuestRewardCredits { get; set; } = [];
    // Quest steps whose rewards this wizard already got on a run that was later removed or started over, by quest
    // ("start", "end", or a step's name); a retaken quest gives them no second time (Game/Quests/QuestSafety).
    public Dictionary<string, List<string>> QuestRewardsGiven { get; set; } = [];
    // Quest objects that took their used look for this wizard (Game/Quests/QuestSafety brings them back when needed).
    public List<UsedQuestLook> UsedQuestLooks { get; set; } = [];
    // The tutorial tips this wizard read; the game shows them no more (Game/Quests/TutorialTipGate).
    public List<uint> TutorialTipsRead { get; set; } = [];
    // Badges earned by older fork builds. BadgeService moves them into BadgeBehavior at login.
    public List<uint> Badges { get; set; } = [];
    // The Monstrology tome: the Animus kept for each monster (its tome template id), see Game/Monstrology.
    public Dictionary<uint, int> MonsterTome { get; set; } = [];
    public string MarkedZone { get; set; }
    public string MarkedZoneDisplayName { get; set; }
    public uint LastLoginTime { get; set; }
    public long TimeHomeLastClicked { get; set; }

    /// <summary>
    /// The lot of every house the character was issued, by the template of the deed or structure item.
    /// </summary>
    public Dictionary<uint, ulong> HouseLots { get; set; } = [];

    /// <summary>
    /// What each picked up vault, shed or poster in the backpack or the bank holds, by the global id of its item. A vault
    /// keeps its contents wherever it goes; placed, they are on the house's PlacedItem, in the attic on the AtticItem.
    /// Changed under HouseDeeds.BackpackLock.
    /// </summary>
    public Dictionary<ulong, HouseVault> PackedVaults { get; set; } = [];

    public byte World { get; set; }
    public PrivacyOptions PrivacyOptions { get; set; } = new();
    public Imcodec.Math.Vector3 Location {
        get => GameObject.m_location;
        set {
            GameObject.m_location = value;
            _hasLocation = true;
        }
    }
    public Imcodec.Math.Vector3 Orientation {
        get => GameObject.m_orientation;
        set {
            GameObject.m_orientation = value;
            _hasOrientation = true;
        }
    }

    public Imcodec.Math.Vector3 MarkedLocation { get; set; }
    public Imcodec.Math.Vector3 MarkedOrientation { get; set; }

    public WizardCharacterBehavior WizardAvatar { get; set; }
    // The look picked in the Magic Mirror (MagicMirror.Parts order, -1 = not changed), sent again on every zone entry.
    public int[] MirrorLook { get; set; }
    // 2 since the looks are numbered from the game's avatar table (older saved looks were wrong and are dropped), 3 since
    // hair colors are the game's own numbers and the look is written into WizardAvatar.
    public int MirrorLookVersion { get; set; }
    // The look the wizard had before its first Magic Mirror change (MagicMirror.Parts order), for `.mirror reset`.
    public int[] MirrorStartLook { get; set; }
    public ServerWizPlayerNameBehavior PlayerNameBehavior { get; set; }
    // The backpack knows its wizard, so the server's own bots get their bigger backpack (BotBackpack).
    private ServerWizInventoryBehavior _inventoryBehavior;
    public ServerWizInventoryBehavior InventoryBehavior {
        get => _inventoryBehavior;
        set {
            _inventoryBehavior = value;
            if (value is not null) {
                value.Owner = this;
            }
        }
    }
    public ServerWizStorageBehavior StorageBehavior { get; set; }
    public ServerWizEquipmentBehavior EquipmentBehavior { get; set; }
    public ServerMagicSchoolBehavior MagicSchoolBehavior { get; set; }
    public ServerWizSpellbookBehavior SpellbookBehavior { get; set; }
    public ServerMountOwnerBehavior MountOwnerBehavior { get; set; }
    public ServerPetSnackBehavior PetSnackBehavior { get; set; }
    public ServerAlchemyBehavior AlchemyBehavior { get; set; }
    public ServerFriendBehavior FriendsBehavior { get; set; }
    [JsonIgnore] public ServerObjectStateBehavior ObjectStateBehavior { get; set; }
    public ServerWizGameStats GameStats { get; set; }
    public ServerPetOwnerBehavior PetOwnerBehavior { get; set; }
    public ServerQuestBehavior QuestBehavior { get; set; }
    public ServerBadgeBehavior BadgeBehavior { get; set; } = new();
    public ServerPvPEloBehavior PvPEloBehavior { get; set; } = new();
    public ServerFishingBehavior FishingBehavior { get; set; } = new();

    [JsonIgnore] public Account Account;
    // Holds character data before attachment and is replaced by the initialized player object.
    [JsonIgnore] public WizClientObject GameObject {
        get;
        set {
            ArgumentNullException.ThrowIfNull(value);
            value.m_characterId = (GID) CharId;
            value.m_globalID = GameObjectID;
            value.m_permID = GameObjectID;
            if (_hasLocation) {
                value.m_location = field.m_location;
            }
            if (_hasOrientation) {
                value.m_orientation = field.m_orientation;
            }
            field = value;
            HasInitializedGameObject = true;
        }
    } = new();
    // Set when attachment replaces the offline data object; does not imply zone entry.
    [JsonIgnore] public bool HasInitializedGameObject { get; private set; }
    [JsonIgnore] public List<GameEffectBase> GameEffects = [];

    /// <summary>
    /// A copy of <see cref="GameEffects"/> to walk. Other services add and remove effects while a wizard arrives in an
    /// area, and walking or copying the live list then threw ("Collection was modified", "Destination array was not
    /// long enough") and restarted the wizard's services (2026-11-24). A copy caught mid-change is taken again. A list
    /// changed from two places at once can also hold an empty slot, which threw when the effects were sent (08:02,
    /// 2026-11-24), so empty slots are left out of the copy.
    /// </summary>
    internal GameEffectBase[] GameEffectsCopy() {
        for (var attempt = 0; ; attempt++) {
            try {
                return [.. GameEffects.ToArray().Where(e => e is not null)];
            }
            catch (ArgumentException) when (attempt < 4) {
            }
        }
    }

    /// <summary>
    /// An id no current effect has. The count was used before, but once an effect came off, the next one took the id
    /// of one still on, and the game kept only one of the two (the pet's Black Mantle never reached the deck window).
    /// </summary>
    internal int NextEffectId() => GameEffects.Count == 0 ? 0 : GameEffects.Max(effect => effect?.m_internalID ?? -1) + 1;
    // Stats the worn pet's talents and the socketed jewels added, so they can be taken off exactly.
    [JsonIgnore] internal List<(string Name, WizStatisticEffect Effect)> AppliedPetEffects = [];
    [JsonIgnore] internal List<GameEffectInfo> AppliedJewelEffects = [];
    // Card effects of the worn pet and socketed jewels, and what changed since the game was last told.
    [JsonIgnore] internal List<GameEffectBase> AppliedCardEffects = [];
    [JsonIgnore] internal List<GameEffectBase> AddedCardEffects = [];
    [JsonIgnore] internal List<GameEffectBase> RemovedCardEffects = [];
    [JsonIgnore] public string GameServerIp;
    [JsonIgnore] public ushort GameServerPort;
    [JsonIgnore] public string QueuedZoneName;
    [JsonIgnore] public string QueuedZoneLocation;
    [JsonIgnore] public ulong AttachedLotGid;
    [JsonIgnore] public ulong AtticContainerGid;
    [JsonIgnore] public int AtticItemCount;
    [JsonIgnore] public ulong QueuedLotGid;
    [JsonIgnore] internal DynamodSet DynamodSet { get; set; }
    [JsonIgnore] internal bool IsInCombatGrace { get; set; }
    [JsonIgnore] internal bool IsInDuel { get; set; }

    /// <summary>
    /// Tracks the current emote state of the player during this session.
    /// Defaults to Unremarkable (idle).
    /// </summary>
    [JsonIgnore]
    public uint CurrentAnimationState { get; set; } = 0;
    /**
     * Each RadialMenuData blob contains a header followed by a list of 18-byte slot records:
     * 00..03 uint32 Class Type Hash of the radial page container
     * 04..07 uint32 Serialization Property Mask (Prop_Transmit | Prop_AuthorityTransmit)
     * 08..11 uint32 Container Object / GID header
     * 12..13 uint16 List count
     * Serialized RadialMenuSlotInfo. Each slot entry in the list has 4 fields
     */
    // The menus are binary; a ByteString is stored as UTF-8 text, which mangles bytes above 0x7F. They are stored as
    // base64 instead; the old mangled text is dropped.
    [JsonIgnore]
    public ByteString RadialMenuData { get => FromBase64(RadialMenu1Base64); set => RadialMenu1Base64 = ToBase64(value); }
    [JsonIgnore]
    public ByteString RadialMenu2Data { get => FromBase64(RadialMenu2Base64); set => RadialMenu2Base64 = ToBase64(value); }
    [JsonIgnore]
    public ByteString RadialMenu3Data { get => FromBase64(RadialMenu3Base64); set => RadialMenu3Base64 = ToBase64(value); }

    public string RadialMenu1Base64 { get; set; }
    public string RadialMenu2Base64 { get; set; }
    public string RadialMenu3Base64 { get; set; }

    private static string ToBase64(ByteString data) => data.IsEmpty ? null : Convert.ToBase64String((byte[]) data);

    private static ByteString FromBase64(string text) {
        if (string.IsNullOrEmpty(text)) {
            return ByteString.Empty;
        }

        try {
            return Convert.FromBase64String(text);
        } catch (FormatException) {
            return ByteString.Empty;
        }
    }

    public ByteString CrownShopWishlist { get; set; }

    // The quests the player hid with the quest book's "Hide Quest" button (HiddenQuestsBehavior m_hiddenQuestsData, sent
    // by the game in MSG_UPDATEUSERHIDDENQUESTS). Kept as base64 like the radial menus so no byte is mangled.
    [JsonIgnore]
    public ByteString HiddenQuestsData { get => FromBase64(HiddenQuestsBase64); set => HiddenQuestsBase64 = ToBase64(value); }

    public string HiddenQuestsBase64 { get; set; }

    // Pixie Post messages waiting in the Mail tab of the friends window (PixiePostService).
    public List<PixiePost> PixiePosts { get; set; } = new();

    [JsonIgnore] private bool _hasLocation;
    [JsonIgnore] private bool _hasOrientation;
    [JsonIgnore] private readonly uint _defaultPetTemplateId = 126412; // Black Cat Pet;
    private const string TutorialStartingZone = "WizardCity/Tutorial_Exterior";

    // Constructor: Used for deserialization. If this is not present, the default constructor will be used.
    [JsonConstructor]
    public Wizard() { }

    // Constructor: Used for character creation.
    public Wizard(MagicSchool wizardSchoolType, WizardCharacterBehavior avatar, uint nameIndices, byte level = 1) {
        CharId = RandomGen.GenerateGUID();
        Zone = ConfigurationManager.Settings["Character.TutorialDisabled"].AsBool()
            ? ConfigurationManager.Settings["Character.StartingZone"]
            : TutorialStartingZone;
        World = ConfigurationManager.Settings["Character.StartingWorld"].AsByte();
        LastLoginTime = (uint) DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Do behaviors.
        WizardAvatar = avatar;
        InitializeDefaultEquipment();
        InitializePlayerName(nameIndices);
        InitializeMagicSchoolBehavior(wizardSchoolType, level);
        InitializeSpellbookBehavior();
        InitializeMountOwnerBehavior();
        InitializeWizardGameStats(wizardSchoolType, level);
        InitializeDefaultPetSnackBehavior();
        InitializePetOwnerBehavior();
        InitializeDefaultInventory();
        InitializeDefaultStorage();
        InitializeAlchemyBehavior();

        ObjectStateBehavior = new ServerObjectStateBehavior("PlayerMobileStates");
        QuestBehavior = new ServerQuestBehavior();

        DynamodSet = new DynamodSet(CharId);
        DynamodCollection.AddDynamodSet(DynamodSet);
    }

    /// <summary>
    /// A wizard the server plays (Game/BotPlayers): never stored. Its character id is in the bots' own range
    /// (BotIds), so a save for it finds no character and writes nothing.
    /// </summary>
    [JsonIgnore] public bool IsBot { get; private set; }

    /// <summary>
    /// A Bot Players wizard: made like a new character from the character maker, but kept in memory only (no dynamod set,
    /// no starter items, nothing written to the database).
    /// </summary>
    internal static Wizard NewBot(ulong charId, MagicSchool school, WizardCharacterBehavior avatar, uint nameIndices, byte level) {
        var bot = new Wizard { IsBot = true };
        bot.CharId = charId;
        bot.LastLoginTime = (uint) DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bot.WizardAvatar = avatar;
        bot.InitializeDefaultEquipment();
        bot.InitializePlayerName(nameIndices);
        bot.InitializeMagicSchoolBehavior(school, level);
        bot.InitializeSpellbookBehavior();
        bot.InitializeMountOwnerBehavior();
        bot.InitializeWizardGameStats(school, level);
        bot.InitializeDefaultPetSnackBehavior();
        bot.InitializePetOwnerBehavior();
        bot.InitializeDefaultInventory();
        bot.InitializeDefaultStorage();
        bot.InitializeAlchemyBehavior();
        bot.ObjectStateBehavior = new ServerObjectStateBehavior("PlayerMobileStates");
        bot.QuestBehavior = new ServerQuestBehavior();

        return bot;
    }

    public WizClientObject GetInitializedGameObject()
        => HasInitializedGameObject ? GameObject : null;

    public void SaveLocation()
        => WizardCollection.UpdateCharacterLocation(this, Location, Orientation.Z);

    public void SetPersistentLocation(Imcodec.Math.Vector3 loc) {
        Location = loc;

        // Persistent save.
        WizardCollection.UpdateCharacterLocation(this, loc, Orientation.Z);
    }

    public void SetPersistentOrientation(float orientation) {
        Orientation = new Imcodec.Math.Vector3(0, 0, orientation);

        // Persistent save.
        WizardCollection.UpdateCharacterLocation(this, Location, Orientation.Z);
    }

    // The path walked lately, so leaving a zone can step a little back out of the sigil or door that was used.
    private readonly List<(Imcodec.Math.Vector3 Location, float Yaw)> _recentPath = [];
    private const int RecentPathSize = 64;
    private const float RecentPathSpacing = 20f;

    public void NoteWalkedTo(Imcodec.Math.Vector3 location, float yaw) {
        lock (_recentPath) {
            if (_recentPath.Count > 0 && Distance2D(_recentPath[^1].Location, location) < RecentPathSpacing) {
                return;
            }

            if (_recentPath.Count == RecentPathSize) {
                _recentPath.RemoveAt(0);
            }

            _recentPath.Add((location, yaw));
        }
    }

    /// <summary>
    /// The newest spot on the path walked lately that is at least <paramref name="distance"/> away from where the
    /// wizard stands now, or the current spot when the wizard did not walk that far.
    /// </summary>
    public (Imcodec.Math.Vector3 Location, float Yaw) GetSpotStepsBack(float distance) {
        lock (_recentPath) {
            for (var i = _recentPath.Count - 1; i >= 0; i--) {
                if (Distance2D(_recentPath[i].Location, Location) >= distance) {
                    return _recentPath[i];
                }
            }
        }

        return (Location, Orientation.Z);
    }

    private static float Distance2D(Imcodec.Math.Vector3 a, Imcodec.Math.Vector3 b)
        => MathF.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    public void SetZoneIsInstance(bool isInstance) {
        if (ZoneIsInstance == isInstance) {
            return;
        }

        ZoneIsInstance = isInstance;
        WizardCollection.UpdateCharacter(CharId, existing => existing.ZoneIsInstance = isInstance);
    }

    public void SetSafeSpot(string zone, string zoneDisplayName, string location) {
        SafeZone = zone;
        SafeZoneDisplayName = zoneDisplayName;
        SafeLocation = location;
        WizardCollection.UpdateCharacter(CharId, existing => {
            existing.SafeZone = zone;
            existing.SafeZoneDisplayName = zoneDisplayName;
            existing.SafeLocation = location;
        });
    }

    public void SetZone(string zone, string zoneDisplayName) {
        PreviousZone = Zone;

        Zone = zone;
        ZoneDisplayName = zoneDisplayName;

        // Persistent save.
        WizardCollection.UpdateCharacterZone(this, zone, zoneDisplayName);
    }

    public bool SetLevel(byte level) {
        var school = MagicSchoolBehavior.MagicSchool;
        var currentLevel = MagicSchoolBehavior.Level;
        var oldBaseStats = MagicLevelsConfig.GetPlayerLevelInfo(school, currentLevel);

        MagicSchoolBehavior.Level = level;
        GameStats.Level = level;

        var newBaseStats = MagicLevelsConfig.GetPlayerLevelInfo(school, level);
        var healthDifference = newBaseStats.m_hitpoints - oldBaseStats.m_hitpoints;
        var manaDifference = newBaseStats.m_mana - oldBaseStats.m_mana;
        var powerPipDifference = newBaseStats.m_pipChance - oldBaseStats.m_pipChance;
        var energyDifference = newBaseStats.m_petEnergy - oldBaseStats.m_petEnergy;

        GameStats.m_baseHitpoints += healthDifference;
        GameStats.m_baseMana += manaDifference;
        GameStats.m_powerPipBase += powerPipDifference;
        GameStats.m_energyMax += energyDifference;

        // Don't reset XP - preserve overflow XP when leveling up.
        // XP is managed by AddExperiencePoints/RemoveExperiencePoints.

        // Persistent save.
        WizardCollection.UpdateCharacterLevel(this);

        return true;
    }

    /// <summary>
    /// The game's own Level Lock is on: the level and the XP bar stay where they were when it was locked, and XP earned
    /// is banked (OverflowXp) until the wizard unlocks.
    /// </summary>
    [JsonIgnore] public bool LevelLocked => MagicSchoolBehavior.LevelIsLocked != 0;

    /// <summary>
    /// The XP banked while the level is locked.
    /// </summary>
    [JsonIgnore] public int BankedExperience => Math.Max(MagicSchoolBehavior.OverflowXp, 0);

    /// <summary>
    /// Locks the level: the level and XP stay as they are; XP earned from now on is banked.
    /// </summary>
    /// <returns>False when it was locked already.</returns>
    public bool LockLevel() {
        if (LevelLocked) {
            return false;
        }

        MagicSchoolBehavior.LevelIsLocked = 1;
        WizardCollection.UpdateCharacterLevel(this);

        return true;
    }

    /// <summary>
    /// Unlocks the level and gives all the XP banked while it was locked, levelling the wizard up as far as it reaches.
    /// </summary>
    /// <returns>The XP that was banked and is now given (0 when it wasn't locked or nothing was banked).</returns>
    public int UnlockLevel() {
        if (!LevelLocked) {
            return 0;
        }

        var banked = BankedExperience;
        MagicSchoolBehavior.LevelIsLocked = 0;
        MagicSchoolBehavior.OverflowXp = 0;
        if (banked > 0) {
            AddExperiencePoints(banked);
        }
        else {
            WizardCollection.UpdateCharacterLevel(this);
        }

        return banked;
    }

    public void AddExperiencePoints(int xp) {
        if (LevelLocked && xp > 0) {
            // Banked, not given: the level and the bar stay as they were when locked.
            MagicSchoolBehavior.OverflowXp = (int) Math.Min((long) BankedExperience + xp, int.MaxValue);
            WizardCollection.UpdateCharacterLevel(this);

            return;
        }

        MagicSchoolBehavior.ExperiencePoints += xp;

        // If the level at XP is greater than the current level, we need to level up (never past the max level).
        var levelAtXp = LevelAtExperienceCapped();
        if (levelAtXp > MagicSchoolBehavior.Level) {
            var levelUpSuccess = SetLevel(levelAtXp);
            if (!levelUpSuccess) {
                Logger.Warning("Could not level up player {0} to level {1}.",
                    Logger.Args(PlayerNameBehavior.GetWizardName(), levelAtXp));

                return;
            }

            // SetLevel already saved to database, so we're done.
            return;
        }

        // Only save to database if we didn't level up (SetLevel already saved).
        WizardCollection.UpdateCharacterLevel(this);
    }

    /// <summary>
    /// The level this wizard's XP reaches, no higher than the max level (Character.MaxLevel, live).
    /// </summary>
    private byte LevelAtExperienceCapped() {
        var level = MagicLevelsConfig.GetPlayerLevelAtExperience(MagicSchoolBehavior.ExperiencePoints);
        var max = MagicLevelsConfig.MaxLevel;
        return max > 0 && level > max ? (byte) max : level;
    }

    /// <summary>
    /// Makes the level and the XP agree, so the XP bar is never past its end or before its start. XP past the bar
    /// levels the wizard up; a wizard whose level was set by a command or an elixir and whose XP is below the bar gets
    /// the XP that level starts at. Nothing is ever taken away.
    /// </summary>
    /// <returns>The level before and after.</returns>
    public (int Before, int After) MatchLevelToExperience() {
        var before = MagicSchoolBehavior.Level;
        var levelAtXp = LevelAtExperienceCapped();
        if (levelAtXp <= 0) {
            // The level table isn't loaded.
            return (before, before);
        }

        if (levelAtXp > before) {
            SetLevel(levelAtXp);
        }
        else if (levelAtXp < before) {
            var start = MagicLevelsConfig.GetExperiencePointsAtLevel(before);
            if (start > MagicSchoolBehavior.ExperiencePoints) {
                MagicSchoolBehavior.ExperiencePoints = start;
                WizardCollection.UpdateCharacterLevel(this);
            }
        }

        return (before, MagicSchoolBehavior.Level);
    }

    /// <summary>
    /// After a level was set by a command or an elixir: puts the XP at the start of the new level when it is outside
    /// that level's bar, so the next XP gain doesn't jump the level back.
    /// </summary>
    /// <returns>The XP before the change.</returns>
    public int FitExperienceToLevel() {
        var before = MagicSchoolBehavior.ExperiencePoints;
        var level = MagicSchoolBehavior.Level;
        var start = MagicLevelsConfig.GetExperiencePointsAtLevel(level);
        var next = MagicLevelsConfig.GetExperiencePointsAtLevel(level + 1);
        var pastBar = next > start && before >= next && level < MagicLevelsConfig.MaxLevel;
        if (before < start || pastBar) {
            MagicSchoolBehavior.ExperiencePoints = start;
            WizardCollection.UpdateCharacterLevel(this);
        }

        return before;
    }

    public void RemoveExperiencePoints(int xp) {
        MagicSchoolBehavior.ExperiencePoints -= xp;

        // If the level at XP is less than the current level, we need to level down.
        var levelAtXp = MagicLevelsConfig.GetPlayerLevelAtExperience(MagicSchoolBehavior.ExperiencePoints);
        if (levelAtXp < MagicSchoolBehavior.Level) {
            var levelDownSuccess = SetLevel(levelAtXp);
            if (!levelDownSuccess) {
                Logger.Warning("Could not level down player {0} to level {1}.",
                    Logger.Args(PlayerNameBehavior.GetWizardName(), levelAtXp));

                return;
            }

            // SetLevel already saved to database, so we're done.
            return;
        }

        // Only save to database if we didn't level down (SetLevel already saved).
        WizardCollection.UpdateCharacterLevel(this);
    }

    public void SetMarkedLocation(Imcodec.Math.Vector3 loc, Imcodec.Math.Vector3 orientation, string zone, string zoneDisplayName) {
        MarkedLocation = loc;
        MarkedOrientation = orientation;
        MarkedZone = zone;
        MarkedZoneDisplayName = zoneDisplayName;

        // Persistent save.
        WizardCollection.UpdateCharacterMarkedLocation(this, loc, orientation, zone, zoneDisplayName);
    }

    public void SetTimeHomeLastClicked(long time) {
        TimeHomeLastClicked = time;

        WizardCollection.UpdateCharacterTimeWentHome(this, time);
    }

    /// <summary>
    /// Unlocks every teleport effect (each bit of the three purchased masks is one effect).
    /// </summary>
    public void UnlockAllTeleportEffects() {
        GameStats.m_purchasedCustomTeleportEffects1 = uint.MaxValue;
        GameStats.m_purchasedCustomTeleportEffects2 = uint.MaxValue;
        GameStats.m_purchasedCustomTeleportEffects3 = uint.MaxValue;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void SetCrowns(int crowns) {
        Crowns = Math.Max(0, crowns);
        StartingCrownsGiven = true;

        // Persistent save.
        WizardCollection.UpdateCharacterCrowns(this);
    }

    public void SetOverdose(bool on) {
        Overdose = on;

        // Persistent save.
        WizardCollection.UpdateCharacterOverdose(this);
    }

    /// <summary>
    /// Makes the wizard a wizard of another school (.changeschool): their school, and the base health, mana and power pip
    /// chance of that school at their level. Their spells are changed by the command, not here. The game shows the new
    /// school after the wizard logs out and back in.
    /// </summary>
    public void SetSchool(MagicSchool school) {
        var level = MagicSchoolBehavior.Level;
        var oldBaseStats = MagicLevelsConfig.GetPlayerLevelInfo(MagicSchoolBehavior.MagicSchool, level);
        var newBaseStats = MagicLevelsConfig.GetPlayerLevelInfo(school, level);

        MagicSchoolBehavior.MagicSchool = school;
        GameStats.MagicSchool = school;
        GameStats.m_schoolID = (uint) school;

        // As SetLevel does: only the school's part changes, so elixir and gear bonuses stay.
        GameStats.m_baseHitpoints += newBaseStats.m_hitpoints - oldBaseStats.m_hitpoints;
        GameStats.m_baseMana += newBaseStats.m_mana - oldBaseStats.m_mana;
        GameStats.m_powerPipBase += newBaseStats.m_pipChance - oldBaseStats.m_pipChance;
        GameStats.m_energyMax += newBaseStats.m_petEnergy - oldBaseStats.m_petEnergy;

        if (HasInitializedGameObject && CoreObjectFactory.FindBehaviorInstance<ClientMagicSchoolBehavior>(GameObject, out var schoolBehavior)) {
            schoolBehavior.m_schoolOfFocus = Imlight.CoreLib.Game.Combat.AstralSchools.ShownSchoolId(school, GameStats.m_astralSchool);
        }

        // Persistent save.
        WizardCollection.UpdateCharacterSchool(this);
        WizardCollection.UpdateCharacterGameStats(this);
    }

    /// <summary>
    /// Sets the teleport effect the game plays when this wizard teleports. The game reads it from the magic school
    /// behavior as an item template id (a CE_Teleport custom emote, such as 1457191 Shadowstride) and plays that item's
    /// animations; 0 plays the normal sparkle (client 0x14133e2e0, read 2026-10-25).
    /// </summary>
    public void EquipTeleportEffect(uint effect) {
        GameStats.m_equippedTeleportEffect = effect;
        MagicSchoolBehavior.EquippedTeleportEffect = effect;

        if (HasInitializedGameObject && CoreObjectFactory.FindBehaviorInstance<ClientMagicSchoolBehavior>(GameObject, out var schoolBehavior)) {
            schoolBehavior.m_equippedTeleportEffect = effect;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterTeleportEffect(this);
    }

    /// <summary>
    /// Makes the worn teleport effect (the item in the PIITeleportEffect slot) the one the game plays, or the normal
    /// sparkle when none is worn.
    /// </summary>
    /// <returns>The template id now in use, 0 for the normal sparkle.</returns>
    public uint WearTeleportEffect() {
        var worn = EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.PIITeleportEffect);
        var templateId = worn is null ? 0u : (uint) worn.m_templateID;
        if (templateId != MagicSchoolBehavior.EquippedTeleportEffect || templateId != GameStats.m_equippedTeleportEffect) {
            EquipTeleportEffect(templateId);
        }

        return templateId;
    }

    /// <summary>
    /// Gives the wizard shadow magic of their own with <paramref name="slots"/> shadow pip slots, the shadow
    /// gauge and shadow pips in battle, even with [Battle] ShadowPips off.
    /// </summary>
    public void UnlockShadowMagic(int slots = 1) {
        GameStats.m_shadowMagicUnlocked = true;
        GameStats.m_shadowPipSlots = slots;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    /// <summary>
    /// Sets the astral school picked with .astral ("Sun", "Moon", "Star", "Shadow"; null for none), puts its perks in
    /// the stats and saves it.
    /// </summary>
    public void SetAstralSchool(string school) {
        GameStats.m_astralSchool = school;
        Imlight.CoreLib.Game.Combat.AstralSchools.Apply(GameStats);

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    /// <summary>
    /// Remembers that "Shadow Dancer" is done: the wizard has shadow magic like the game ([Battle] ShadowMagicNeedsQuest).
    /// </summary>
    public void MarkShadowQuestDone() {
        if (GameStats is null || GameStats.m_shadowQuestDone) {
            return;
        }

        GameStats.m_shadowQuestDone = true;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void SetInvisibleToFriends(bool invisible) {
        GameStats.m_invisibleToFriends = invisible;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    /// <summary>
    /// Sets the item lock flag of the game stats (WizGameStats.m_showItemLock), which the client asks for with MSG_ITEMLOCK.
    /// </summary>
    /// <param name="show">The flag the client asked for.</param>
    public void SetShowItemLock(bool show) {
        GameStats.m_showItemLock = show;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    /// <summary>
    /// Turns the spellbook's Quest Finder on or off for this wizard (the game's Options, MSG_QUESTFINDEROPTION). It is on
    /// unless the player turned it off.
    /// </summary>
    public void SetQuestFinder(bool enabled) {
        GameStats.m_questFinderOff = !enabled;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void SetMaxGold(int maxGold) {
        GameStats.m_baseGoldPouch = maxGold;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void AddGold(int gold) {
        if (GameStats.m_currentGold + gold > GameStats.m_baseGoldPouch) {
            GameStats.m_currentGold = GameStats.m_baseGoldPouch; // Do not exceed gold pouch.
        }
        else {
            GameStats.m_currentGold += gold;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void RemoveGold(int gold) {
        GameStats.m_currentGold -= gold;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void AddLunari(int lunari) {
        if (GameStats.m_currentEventCurrency1 + lunari > GameStats.m_baseEventCurrency1Pouch) {
            GameStats.m_currentEventCurrency1 = GameStats.m_baseEventCurrency1Pouch;
        } else {
            GameStats.m_currentEventCurrency1 += lunari;
        }

        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void RemoveLunari(int lunari) {
        GameStats.m_currentEventCurrency1 -= lunari;
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateHealth(int newHealth) {
        GameStats.m_currentHitpoints = newHealth;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateMaxHealth(int newMaxHealth) {
        GameStats.m_baseHitpoints = newMaxHealth;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateMana(int newMana) {
        GameStats.m_currentMana = newMana;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateEnergy(int newEnergy) {
        PetOwnerBehavior.SetEnergy(newEnergy);

        // Persistent save.
        WizardCollection.UpdateCharacterPetOwnerBehavior(this);
    }

    /// <summary>
    /// Lowers the energy to the maximum when it is above it, such as after taking off gear that gave energy. Returns
    /// true when it was lowered.
    /// </summary>
    public bool CapEnergyAtMax() {
        if (PetOwnerBehavior is null || PetOwnerBehavior.Energy <= GameStats.m_energyMax) {
            return false;
        }

        UpdateEnergy(GameStats.m_energyMax);

        return true;
    }

    public void UpdateMaxMana(int newMaxMana) {
        GameStats.m_baseMana = newMaxMana;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateCantripLevel(byte newCantripLevel) {
        GameStats.m_cantripLevel = newCantripLevel;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateLastLoginTime(uint time) {
        LastLoginTime = time;

        // Persistent save.
        WizardCollection.UpdateCharacterLastLoginTime(this);
    }

    public void UpdateTrainingPoints(int newTrainingPoints) {
        MagicSchoolBehavior.TrainingPoints = newTrainingPoints;

        // Persistent save.
        WizardCollection.UpdateCharacterTrainingPoints(this);
    }

    /// <summary>
    /// How many more items fit in the backpack, counted as the client counts them: worn gear takes a slot too.
    /// Worn elixirs, teleport effects and victory dances do not: counting them locked the backpack at 74/75. A
    /// new item that does not fit goes to the bank, see ItemPlacement.
    /// </summary>
    [JsonIgnore] public int BackpackFreeSlots
        => Math.Max(0, InventoryBehavior.FreeSlots - CountWornGear());

    private static readonly HashSet<EquipmentSlotType> s_gearSlots = [
        EquipmentSlotType.Hat, EquipmentSlotType.Robe, EquipmentSlotType.Shoes, EquipmentSlotType.Weapon,
        EquipmentSlotType.Athame, EquipmentSlotType.Amulet, EquipmentSlotType.Ring, EquipmentSlotType.Pet,
        EquipmentSlotType.Mount, EquipmentSlotType.Deck,
    ];

    /// <summary>
    /// The worn gear that takes a backpack slot, see <see cref="BackpackFreeSlots"/>.
    /// </summary>
    [JsonIgnore] public int WornGearSlots => CountWornGear();

    private int CountWornGear() {
        var slots = EquipmentBehavior?.SlotList;
        var items = EquipmentBehavior?.EquippedItems;
        if (slots is null || items is null) {
            return 0;
        }

        // An item listed both as worn and in the backpack (an old save) is counted once, with the backpack.
        return items.Count(item => Imlight.CoreLib.Game.Bank.BankRules.TakesBackpackSlot(item)
            && InventoryBehavior?.HasItem(item.m_globalID) != true
            && slots.Any(slot => slot.ItemId.Value == item.m_globalID.Value && s_gearSlots.Contains(slot.SlotType)));
    }

    public bool AddItemToInventory(ulong itemId, out WizClientObjectItem item)
        => TryCreateItem(itemId, out item) && AddInitializedItemToInventory(item);

    /// <summary>
    /// Builds a new item of a template for this character, with its behaviors initialized. A pet template builds a
    /// hatched pet. The item is stored nowhere yet.
    /// </summary>
    /// <param name="templateId">The template of the item.</param>
    /// <param name="item">The new item, or null.</param>
    /// <returns>False when the template is not an item or a pet that can be made.</returns>
    public bool TryCreateItem(ulong templateId, out WizClientObjectItem item) {
        if (templateId <= uint.MaxValue && PetFactory.IsPetTemplate((uint) templateId)) {
            item = PetFactory.CreateHatchedPet(CharId, (uint) templateId);

            return item is not null;
        }

        // The template may be a spell, a missing template or anything else that is not an item.
        item = CoreObjectFactory.FinalizeCoreObject(templateId) as WizClientObjectItem;
        if (item is null) {
            Logger.Warning("Cannot create item from template {0} because it is not an item.", Logger.Args(templateId));

            return false;
        }

        item.m_characterId = (GID) CharId;
        CoreObjectFactory.InitializeCoreObjectBehaviors(item, item.m_templateID);

        return true;
    }

    public bool AddItemToInventory(ulong itemId, int primaryColor, int secondaryColor, out WizClientObjectItem item) {
        if (!TryCreateItem(itemId, out item)) {
            return false;
        }

        item.m_primaryColor = primaryColor;
        item.m_secondaryColor = secondaryColor;

        return AddItemToInventory(item);
    }


    public bool AddItemToInventory(WizClientObjectItem item) {
        if (item is null) {
            Logger.Warning("Cannot add item to inventory because that item does not exist.");

            return false;
        }

        CoreObjectFactory.InitializeCoreObjectBehaviors(item, item.m_templateID);

        return AddInitializedItemToInventory(item);
    }

    /// <param name="ignoreLimit">True for a Crown Shop item, which the game lets past a full backpack.</param>
    public bool AddInitializedItemToInventory(WizClientObjectItem item, bool ignoreLimit = false) {
        if (item is null) {
            Logger.Warning("Cannot add item to inventory because that item does not exist.");

            return false;
        }

        // Ensure that the item is associated with this Wizard.
        item.m_characterId = (GID) CharId;

        var success = InventoryBehavior.AddItem(item, ignoreLimit);
        if (!success) {
            Logger.Warning("Could not add item {0} to player {1}'s inventory.",
                Logger.Args(item.m_globalID.Value, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => InventoryBehavior.RemoveItem(item), item);
    }

    public bool AddHatchedPetToInventory(uint templateId, out WizClientObjectItem pet) {
        // The pet factory owns the pet's behavior state, so this skips the template
        // re-initialization that AddItemToInventory does.
        pet = PetFactory.CreateHatchedPet(CharId, templateId);
        if (pet is null) {
            return false;
        }

        return AddPetToInventory(pet);
    }

    /// <param name="ignoreLimit">True for a Crown Shop pet, which the game lets past a full backpack.</param>
    public bool AddPetToInventory(WizClientObjectItem pet, bool ignoreLimit = false) {
        // Completing the pet first lets the first save store its genes and stats.
        PetProgression.EnsureInitialized(pet);
        if (!InventoryBehavior.AddItem(pet, ignoreLimit)) {
            Logger.Warning("Could not add pet {0} to player {1}'s inventory.",
                Logger.Args(pet.m_globalID, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => InventoryBehavior.RemoveItem(pet), pet);
    }

    /// <summary>
    /// Finds a pet item among the inventory items and the equipped items.
    /// </summary>
    /// <param name="petItemId">The global id of the pet item.</param>
    /// <returns>The item, or null if the wizard does not have it.</returns>
    public WizClientObjectItem FindPetItem(ulong petItemId)
        => InventoryBehavior?.GetItem(petItemId) ?? EquipmentBehavior?.GetItem(petItemId);

    /// <summary>
    /// Gets the pet item in the pet equipment slot.
    /// </summary>
    /// <returns>The item, or null if no pet is equipped.</returns>
    public WizClientObjectItem GetEquippedPetItem() {
        var petItemId = EquipmentBehavior?.GetEquippedPetId() ?? 0;

        return petItemId == 0 ? null : EquipmentBehavior.GetItem(petItemId);
    }

    /// <summary>
    /// Completes a hatched pet's state (genes, stats, happiness, talents, ratings) and saves the pet if that changed it.
    /// </summary>
    /// <param name="pet">The pet item.</param>
    /// <returns>True if the pet changed and was saved.</returns>
    public bool InitializePet(WizClientObjectItem pet) {
        if (!PetProgression.EnsureInitialized(pet)) {
            return false;
        }

        // Persistent save.
        return SavePet(pet);
    }

    /// <summary>
    /// Saves a pet's item behavior to the database.
    /// </summary>
    /// <param name="pet">The pet item.</param>
    /// <returns>True if the stored pet was found and saved.</returns>
    public bool SavePet(WizClientObjectItem pet) {
        if (WizardItemCollection.SavePetBehavior(pet)) {
            return true;
        }

        Logger.Warning("Pet {PetId} of {CharId} is not stored, so its state was not saved.", Logger.Args(pet?.m_globalID.Full, CharId));

        return false;
    }

    /// <summary>
    /// Whether an item of the backpack or the bank is a vault that holds items, which may not be thrown away, sold or
    /// fed to a pet, because what it holds would go with it.
    /// </summary>
    /// <param name="itemId">The global id of the item.</param>
    /// <returns>True for a vault that holds anything.</returns>
    public bool IsFilledVault(ulong itemId)
        => PackedVaults is not null && PackedVaults.TryGetValue(itemId, out var vault) && vault?.HoldsItems == true;

    /// <param name="kind">Why it leaves, for the item history.</param>
    /// <param name="reason">Plain words for the item history; null names the calling code.</param>
    public bool RemoveItemFromInventory(ulong itemId, ItemRecordKind kind = ItemRecordKind.Removed, string reason = null,
                                        [CallerMemberName] string caller = "", [CallerFilePath] string file = "") {
        // Every caller destroys the item, and a vault would take its contents with it.
        if (IsFilledVault(itemId)) {
            Logger.Warning("Vaults: refused to remove vault {ItemId} of {CharId} from the backpack, it still holds items.",
                Logger.Args(itemId, CharId));

            return false;
        }

        var success = InventoryBehavior.RemoveItem(itemId, out var item);
        if (!success) {
            Logger.Warning("Could not remove item {0} from player {1}'s inventory.",
                Logger.Args(itemId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // A copy first, so the item can be given back.
        ItemHistory.Record(CharId, item, kind, reason, caller, file);

        // Persistent save.
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    /// <summary>
    /// Removes several backpack items with one item-history save and one character save, so a big Sell More
    /// answers right away. Filled vaults and items not in the backpack are skipped.
    /// </summary>
    /// <returns>The ids that were removed.</returns>
    public List<ulong> RemoveItemsFromInventory(IEnumerable<ulong> itemIds, string reason, ItemRecordKind kind = ItemRecordKind.Removed) {
        var removed = new List<ulong>();
        var items = new List<WizClientObjectItem>();
        foreach (var itemId in itemIds) {
            if (IsFilledVault(itemId) || !InventoryBehavior.RemoveItem(itemId, out var item)) {
                continue;
            }

            removed.Add(itemId);
            items.Add(item);
        }

        if (removed.Count == 0) {
            return removed;
        }

        // Copies first, so the items can be given back.
        ItemHistory.RecordMany(CharId, items, kind, reason);

        // Persistent save.
        WizardCollection.UpdateCharacterItems(this);

        return removed;
    }

    // Equipping and the deck window's card moves run on different services of the session. Copying a deck's spells into a
    // new deck sends the new deck's equip and then a card add for every spell at once: a card that came while the new deck
    // was between the backpack and the deck slot found it in neither, and every copied card failed. They now take turns.
    private readonly object _deckMoveLock = new();

    public bool InventoryToEquipmentTransfer(ulong itemId, out List<GameEffectBase> equipEffects, out List<GameEffectBase> unequipEffects) {
        lock (_deckMoveLock) {
            return InventoryToEquipmentTransferNow(itemId, out equipEffects, out unequipEffects);
        }
    }

    private bool InventoryToEquipmentTransferNow(ulong itemId, out List<GameEffectBase> equipEffects, out List<GameEffectBase> unequipEffects) {
        equipEffects = null;
        unequipEffects = null;

        // Get the template for this item. Using this template we can get the slot this object should be on.
        // Checked before the item leaves the backpack: an item with no slot used to throw here and vanish.
        var heldItem = InventoryBehavior.GetItem(itemId);
        if (heldItem is null) {
            Logger.Warning("Tried to equip item with global id {0} that does not exist in player inventory.", Logger.Args(itemId));
            return false;
        }

        var template = ItemHelper.GetItemTemplate(heldItem);
        EquipmentSlot slot = null;
        try {
            slot = template is null ? null : ItemHelper.GetItemSlot(template);
        }
        catch (InvalidOperationException) {
        }

        if (slot is null) {
            Logger.Warning("Item {0} (template {1}) has no equipment slot, so it stays in the backpack.",
                Logger.Args(itemId, heldItem.m_templateID));
            return false;
        }

        // Remove the item from the inventory.
        if (!InventoryBehavior.RemoveItem(itemId, out var inventoryItem)) {
            Logger.Warning("Tried to equip item with global id {0} that does not exist in player inventory.", Logger.Args(itemId));
            return false;
        }

        // Get the item that is currently in the slot, if there is one. We want to remove its effects.
        // A new Victory Dance joins the worn ones while there is room; with all five worn it replaces the oldest.
        var replacedItem = slot.SlotType == EquipmentSlotType.PIIVictoryDance
                           && EquipmentBehavior.GetVictoryDances().Count < ServerWizEquipmentBehavior.MaxVictoryDances
            ? null
            : EquipmentBehavior.GetItemInSlot(slot.SlotType);
        if (replacedItem != null) {
            if (!EquipmentToInventoryTransfer(replacedItem.m_globalID, out unequipEffects)) {
                Logger.Warning("Could not replace item {0} from slot {1}.",
                    Logger.Args(replacedItem.m_globalID, slot.SlotType));

                return false;
            }
        }

        // Add the item to the equipment.
        var equipResult = EquipmentBehavior.EquipItem(inventoryItem, slot.SlotType);
        if (!equipResult) {
            Logger.Warning("Tried to equip item with global id {0} that is already equipped.",
                Logger.Args(itemId));

            return false;
        }

        // If this object is a mount, we'll also want to update the mount owner behavior.
        if (slot.SlotType == EquipmentSlotType.Mount) {
            EquipMount(template, inventoryItem);
        }
        if (slot.SlotType == EquipmentSlotType.Deck) {
            InformSpellbookOfNewDeck(template, inventoryItem.m_globalID);
        }
        if (slot.SlotType == EquipmentSlotType.Pet) {
            EquipPet(template, inventoryItem);
        }
        if (slot.SlotType == EquipmentSlotType.PIIVictoryDance) {
            PickVictoryDance();
        }
        if (slot.SlotType == EquipmentSlotType.PIITeleportEffect) {
            WearTeleportEffect();
        }

        // Persistent save.
        WizardCollection.UpdateCharacterItems(this);

        // Debug log.
        Logger.Debug("{0} equips item {1}", Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));

        equipEffects = CharacterEffectHelper.AddEffectsToWizard(this, template);
        EquipmentExtras.Refresh(this);

        return true;
    }

    public bool EquipmentToInventoryTransfer(ulong itemId, out List<GameEffectBase> unequipEffects) {
        unequipEffects = null;

        // Get the actual item. We'll also grab the template to remove the effects from the wizard.
        var item = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == itemId);
        var template = ItemHelper.GetItemTemplate(item);
        var slot = ItemHelper.GetItemSlot(template);

        // Remove the item from the equipment.
        var unequipResult = EquipmentBehavior.UnequipItem(itemId);
        if (!unequipResult) {
            Logger.Warning("Tried to unequip item with global id {0} that is not equipped.",
                Logger.Args(itemId));

            return false;
        }

        // Add the item to the inventory. It is already the wizard's, so a full backpack takes it past its limit: the
        // limit used to drop it here, and the next save lost it for good.
        var invAddResult = InventoryBehavior.ReturnItem(item);
        if (!invAddResult) {
            Logger.Warning("Tried to add item with global id {0} to inventory, but it already exists. It stays worn.",
                Logger.Args(itemId));
            EquipmentBehavior.EquipItem(item, slot.SlotType);

            return false;
        }

        unequipEffects = ResetUnequippedSlot(template, slot.SlotType);

        // Persistent save.
        WizardCollection.UpdateCharacterItems(this);

        // Debug log.
        Logger.Debug("{0} unequips item {1}",
            Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));

        return true;
    }

    /// <summary>
    /// Takes a rental item away, worn or in the backpack. A worn item does not pass through the backpack, so a full backpack cannot block it.
    /// </summary>
    /// <param name="itemId">The global id of the rental item.</param>
    /// <param name="removal">What the caller needs to tell the client; null if the wizard does not have the item.</param>
    /// <returns>False if the wizard has no such item.</returns>
    internal bool RemoveRentalItem(ulong itemId, out RentalRemoval removal) {
        removal = null;

        var worn = EquipmentBehavior.GetItem(itemId);
        var item = worn ?? InventoryBehavior.GetItem(itemId);
        if (item is null) {
            return false;
        }

        removal = worn is null ? RentalRemoval.FromBackpack(item) : UnequipWornRental(item);

        if (InventoryBehavior.HasItem(itemId)) {
            InventoryBehavior.RemoveItem(itemId, out _);
        }

        if (InteriorStowedMountId == itemId) {
            InteriorStowedMountId = 0;
            WizardCollection.UpdateCharacterInteriorStowedMount(this);
        }

        WizardCollection.UpdateCharacterItems(this);

        // A document that outlives a failed delete is not in the id lists, so the rental cannot come back.
        try {
            WizardItemCollection.RemoveItem(CharId, itemId, reason: "rental ran out");
        } catch (Exception ex) when (ex is TimeoutException or RavenException) {
            Logger.Error("Failed to delete the document of expired rental {0}: {1}", Logger.Args(itemId, ex.Message));
        }

        return true;
    }

    /// <summary>
    /// Adds an item whose behaviors are initialized to the character's bank and stores it.
    /// </summary>
    /// <param name="item">The item to bank.</param>
    /// <returns>False if the bank is full, already holds the item or the character could not be saved.</returns>
    public bool AddItemToBank(WizClientObjectItem item) {
        if (item is null) {
            Logger.Warning("Cannot add item to the bank because that item does not exist.");

            return false;
        }

        // Ensure that the item is associated with this Wizard.
        item.m_characterId = (GID) CharId;

        if (!StorageBehavior.AddItem(item)) {
            Logger.Warning("Could not add item {ItemId} to the bank of character {CharId}.",
                Logger.Args(item.m_globalID.Full, CharId));

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => StorageBehavior.RemoveItem(item), item);
    }

    /// <summary>
    /// Moves a backpack item into the bank. Both lists change in the one write of the wizard document, so the
    /// item is never in two lists or in none. An equipped item has to be unequipped first.
    /// </summary>
    /// <param name="itemId">The global id of the backpack item.</param>
    /// <returns>False, with nothing changed, if the item is not in the backpack, the bank has no room or the save failed.</returns>
    public bool InventoryToBankTransfer(ulong itemId) {
        var item = InventoryBehavior.GetItem(itemId);
        if (item is null) {
            Logger.Warning("Tried to bank item with global id {ItemId} that does not exist in the inventory of character {CharId}.",
                Logger.Args(itemId, CharId));

            return false;
        }

        if (!StorageBehavior.HasRoomFor(item)) {
            Logger.Debug("The bank of character {CharId} is full. Cannot bank item {ItemId}.", Logger.Args(CharId, itemId));

            return false;
        }

        InventoryBehavior.RemoveItem(item);
        if (!StorageBehavior.AddItem(item)) {
            InventoryBehavior.ReturnItem(item);

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => {
            StorageBehavior.RemoveItem(item);
            InventoryBehavior.ReturnItem(item);
        });
    }

    /// <summary>
    /// Moves a bank item into the backpack. Both lists change in the one write of the wizard document.
    /// </summary>
    /// <param name="itemId">The global id of the bank item.</param>
    /// <returns>False, with nothing changed, if the item is not in the bank, the backpack is full or the save failed.</returns>
    public bool BankToInventoryTransfer(ulong itemId) {
        var item = StorageBehavior.GetItem(itemId);
        if (item is null) {
            Logger.Warning("Tried to take item with global id {ItemId} from the bank of character {CharId}, but it is not there.",
                Logger.Args(itemId, CharId));

            return false;
        }

        if (BackpackFreeSlots < 1) {
            Logger.Debug("The inventory of character {CharId} is full. Cannot take item {ItemId} from the bank.", Logger.Args(CharId, itemId));

            return false;
        }

        StorageBehavior.RemoveItem(item);
        if (!InventoryBehavior.AddItem(item)) {
            StorageBehavior.AddItem(item);

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => {
            InventoryBehavior.RemoveItem(item);
            StorageBehavior.AddItem(item);
        });
    }

    /// <summary>
    /// Raises the capacity of the bank, see <see cref="ServerWizStorageBehavior.Expand"/>, and saves it. The caller
    /// tells the client with MSG_UPDATEBANKLIMIT.
    /// </summary>
    /// <param name="amount">How much capacity to add.</param>
    /// <returns>False, with the capacity as it was, if the character could not be saved.</returns>
    public bool ExpandBank(int amount) {
        var previous = StorageBehavior.BankLimit;
        StorageBehavior.Expand(amount);

        return SaveItemsOrRollBack(() => StorageBehavior.BankLimit = previous);
    }

    /// <summary>
    /// Sets the capacity of the bank to a value, whatever the expansion ceiling says, and saves it. The caller tells
    /// the client with MSG_UPDATEBANKLIMIT.
    /// </summary>
    /// <param name="limit">The new capacity, 1 or more.</param>
    /// <returns>False, with the capacity as it was, if the limit is below 1 or the character could not be saved.</returns>
    public bool SetBankLimit(int limit) {
        if (limit < 1) {
            return false;
        }

        var previous = StorageBehavior.BankLimit;
        StorageBehavior.BankLimit = limit;

        return SaveItemsOrRollBack(() => StorageBehavior.BankLimit = previous);
    }

    private bool SaveItemsOrRollBack(System.Action rollBack, params WizClientObjectItem[] addedItems) {
        try {
            if (WizardCollection.UpdateCharacterItems(this, addedItems)) {
                return true;
            }
        } catch (Exception ex) {
            Logger.Error("Could not save the items of character {CharId}: {Reason}", Logger.Args(CharId, ex.Message));
        }

        rollBack();

        return false;
    }

    public bool AddSnack(ulong snackTemplateId, out ClientPetSnackItem snackObj) {
        if (PetSnackBehavior.HasSnack(snackTemplateId)) {
            snackObj = PetSnackBehavior.GetSnack(snackTemplateId);
        }
        else {
            snackObj = (ClientPetSnackItem) CoreObjectFactory.FinalizeCoreObject(snackTemplateId);
            snackObj.m_characterId = (GID) CharId;
            snackObj.m_quantity = 1;
        }

        return AddSnack(snackObj);
    }

    public bool AddSnack(ClientPetSnackItem snack) {
        if (snack is null) {
            Logger.Warning("Cannot add snack to snack bag because that snack does not exist.");
            return false;
        }

        CoreObjectFactory.InitializeCoreObjectBehaviors(snack, snack.m_templateID);

        // Ensure that the item is associated with this Wizard.
        snack.m_characterId = (GID) CharId;

        var success = PetSnackBehavior.AddSnack(snack);
        if (!success) {
            Logger.Warning("Could not add snack {0} to player {1}'s snackbag.",
                Logger.Args(snack.m_globalID, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (snack.m_quantity > 1) {
            // Persistent save.
            WizardPetSnackCollection.UpdateSnack(snack);
            WizardCollection.UpdateCharacterItems(this);

            return true;
        }

        // Persistent save.
        WizardPetSnackCollection.AddSnack(snack);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    /// <summary>
    /// Adds up to <paramref name="count"/> of one snack in a single step: the stack grows once and is saved once,
    /// so a big Buy More answers right away instead of saving every copy.
    /// </summary>
    /// <returns>How many were added: fewer than asked when the stack fills up (999), 0 when nothing fit.</returns>
    public int AddSnacks(ulong snackTemplateId, int count, out ClientPetSnackItem snackObj) {
        snackObj = PetSnackBehavior.GetSnack(snackTemplateId);
        var existing = snackObj is not null;
        var room = ServerPetSnackBehavior.MaxStack - (existing ? snackObj.m_quantity : 0);
        var added = Math.Min(count, room);
        if (added <= 0) {
            return 0;
        }

        if (existing) {
            snackObj.m_quantity += added;
            WizardPetSnackCollection.UpdateSnack(snackObj);
        }
        else {
            snackObj = (ClientPetSnackItem) CoreObjectFactory.FinalizeCoreObject(snackTemplateId);
            if (snackObj is null) {
                return 0;
            }

            CoreObjectFactory.InitializeCoreObjectBehaviors(snackObj, snackObj.m_templateID);
            snackObj.m_characterId = (GID) CharId;
            snackObj.m_quantity = added;
            if (!PetSnackBehavior.AddSnack(snackObj)) {
                return 0;
            }

            WizardPetSnackCollection.AddSnack(snackObj);
        }

        WizardCollection.UpdateCharacterItems(this);

        return added;
    }

    public bool RemoveSnack(ulong globalId, out ClientPetSnackItem snack)
        => RemoveSnack(globalId, 1, out snack);

    /// <summary>
    /// Takes several snacks out of a stack in the snack bag and saves the bag.
    /// </summary>
    /// <param name="globalId">The global id of the snack stack.</param>
    /// <param name="count">How many snacks to take, at least 1 and at most the stack's quantity.</param>
    /// <param name="snack">The stack after the snacks were taken.</param>
    /// <returns>True if the snacks were taken.</returns>
    public bool RemoveSnack(ulong globalId, int count, out ClientPetSnackItem snack) {
        if (!PetSnackBehavior.RemoveSnack(globalId, count, out snack)) {
            Logger.Warning("Could not remove snack with global ID {0} from player {1}'s snackbag.",
                Logger.Args(globalId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (snack.m_quantity <= 0) {
            // Persistent save.
            WizardPetSnackCollection.RemoveSnack(snack);
            WizardCollection.UpdateCharacterItems(this);

            return true;
        }

        // Persistent save.
        WizardPetSnackCollection.UpdateSnack(snack);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    /// <summary>
    /// Whether an item belongs in the snack bag or the reagent bag instead of the backpack's item list.
    /// </summary>
    /// <param name="item">The item in question.</param>
    /// <returns>True for a pet snack or a reagent, by its class or by its template.</returns>
    internal static bool IsBagStack(WizClientObjectItem item)
        => item is ClientPetSnackItem or ClientReagentItem
            || CoreObjectFactory.GetCoreTemplate(item.m_templateID) is PetSnackItemTemplate or ReagentItemTemplate;

    /// <summary>
    /// Adds one unit of a pet snack or reagent to its bag, as a stack, the way buying one does.
    /// </summary>
    /// <param name="templateId">The template of the snack or reagent.</param>
    /// <param name="stack">The stack in the bag after the add.</param>
    /// <returns>False when the stack is full or the template is neither.</returns>
    internal bool AddToBag(ulong templateId, out WizClientObjectItem stack) {
        stack = null;
        switch (CoreObjectFactory.GetCoreTemplate(templateId)) {
            case PetSnackItemTemplate:
                var snackAdded = AddSnack(templateId, out var snack);
                stack = snack;

                return snackAdded;
            case ReagentItemTemplate:
                var reagentAdded = AddReagent(templateId, out var reagent);
                stack = reagent;

                return reagentAdded;
            default:
                return false;
        }
    }

    /// <summary>
    /// Takes fishing, gardening, cantrip and Castle Magic spells out of every deck (see SpellFactory.CanGoInDeck).
    /// Decks filled before that check had the starter fishing spells in them.
    /// </summary>
    /// <returns>How many cards came out.</returns>
    internal int RemoveNonBattleSpellsFromDecks() {
        var removed = 0;
        try {
            var decks = InventoryBehavior.Items.Concat(EquipmentBehavior?.EquippedItems ?? [])
                .Where(item => item is not null)
                .GroupBy(item => item.m_globalID.Full)
                .Select(g => g.First())
                .ToList();
            foreach (var deck in decks) {
                if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deck, out var deckBehavior)) {
                    continue;
                }

                var wrong = (deckBehavior.m_spellList ?? [])
                    .Where(s => !Imlight.CoreLib.Game.Spells.SpellFactory.CanGoInDeck(s.m_templateID))
                    .Select(s => (s.m_templateID, Copies: Math.Max(1, (int) s.m_quantity)))
                    .ToList();
                if (wrong.Count == 0) {
                    continue;
                }

                // The equipped deck's cards are also held by the spellbook, which may be its own copy of the list.
                var equipped = EquipmentBehavior?.EquippedItems?.Any(i => i?.m_globalID.Full == deck.m_globalID.Full) == true;
                foreach (var (templateId, copies) in wrong) {
                    for (var i = 0; i < copies; i++) {
                        if (equipped && !ReferenceEquals(SpellbookBehavior.SpellList, deckBehavior.m_spellList)) {
                            SpellbookBehavior.RemoveSpellFromDeck(templateId);
                        }

                        WizardItemCollection.RemoveSpellFromDeck(deck.m_globalID.Full, templateId);
                        removed++;
                    }
                }

                deckBehavior.m_spellList?.RemoveAll(s => !Imlight.CoreLib.Game.Spells.SpellFactory.CanGoInDeck(s.m_templateID));
            }

            if (removed > 0) {
                Logger.Information("Took {0} fishing, gardening, cantrip or Castle Magic cards out of {1}'s decks.",
                    Logger.Args(removed, PlayerNameBehavior.GetWizardName()));
            }
        }
        catch (Exception ex) {
            Logger.Error("Could not take the non-battle spells out of {0}'s decks. {1}", Logger.Args(CharId, ex.Message));
        }

        return removed;
    }

    /// <summary>
    /// Moves pet snacks and reagents that were stored as single items in the backpack or the bank into their bags.
    /// Loot used to grant a snack as an item: the client then listed it in the backpack with a quantity of 0, the
    /// bank window computed 0 snacks to move and showed "Shared Bank Full" (BankingWindow 0x1406979a6), and the
    /// client log said "GroupInventory : Item PetSnacks_1_AlligatorPear does not have an appropriate category".
    /// </summary>
    /// <returns>How many items went into a bag.</returns>
    internal int MoveStrayStacksIntoBags() {
        var strays = InventoryBehavior.Items.Where(IsBagStack).Select(item => (Item: item, InBank: false))
            .Concat((StorageBehavior?.Items ?? []).Where(IsBagStack).Select(item => (Item: item, InBank: true)))
            .ToList();
        var moved = 0;
        foreach (var (item, inBank) in strays) {
            if (!AddToBag(item.m_templateID, out _)) {
                Logger.Warning("The stray stack item {ItemId} (template {TemplateId}) of {CharId} could not go into its bag, it stays where it is.",
                    Logger.Args(item.m_globalID.Full, item.m_templateID.Full, CharId));

                continue;
            }

            if (inBank) {
                StorageBehavior.RemoveItem(item);
            } else {
                InventoryBehavior.RemoveItem(item.m_globalID, out _);
            }

            WizardItemCollection.RemoveItem(CharId, item.m_globalID, record: false);
            moved++;
        }

        if (moved > 0) {
            WizardCollection.UpdateCharacterItems(this);
            Logger.Information("Moved {Count} pet snacks and reagents of {CharId} that were stored as items into their bags.",
                Logger.Args(moved, CharId));
        }

        return moved;
    }

    public bool AddReagent(ulong reagentTemplateId, out ClientReagentItem reagentObj) {
        if (AlchemyBehavior.HasReageant(reagentTemplateId)) {
            reagentObj = AlchemyBehavior.GetReagent(reagentTemplateId);
        }
        else {
            reagentObj = (ClientReagentItem) CoreObjectFactory.FinalizeCoreObject(reagentTemplateId);
            reagentObj.m_characterId = (GID) CharId;
            reagentObj.m_quantity = 1;
        }

        return AddReagent(reagentObj);
    }

    public bool AddReagent(ClientReagentItem reagent) {
        if (reagent is null) {
            Logger.Warning("Cannot add reagent to reagent bag because that reagent does not exist.");

            return false;
        }

        // Ensure that the item is associated with this Wizard.
        reagent.m_characterId = (GID) CharId;

        var success = AlchemyBehavior.AddReagent(reagent);
        if (!success) {
            Logger.Warning("Could not add reagent {0} to player {1}'s reagent bag.",
                Logger.Args(reagent.m_globalID, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardReagentCollection.AddReagent(reagent);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    /// <summary>
    /// Adds up to <paramref name="count"/> of one reagent in a single step: the stack grows once and is saved once,
    /// so a big Buy More answers right away instead of saving every copy.
    /// </summary>
    /// <returns>How many were added: fewer than asked when the stack fills up (999), 0 when nothing fit.</returns>
    public int AddReagents(ulong reagentTemplateId, int count, out ClientReagentItem reagentObj) {
        reagentObj = AlchemyBehavior.GetReagent(reagentTemplateId);
        var existing = reagentObj is not null;
        var room = ServerAlchemyBehavior.MaxStack - (existing ? reagentObj.m_quantity : 0);
        var added = Math.Min(count, room);
        if (added <= 0) {
            return 0;
        }

        if (existing) {
            reagentObj.m_quantity += added;
        }
        else {
            reagentObj = (ClientReagentItem) CoreObjectFactory.FinalizeCoreObject(reagentTemplateId);
            if (reagentObj is null) {
                return 0;
            }

            reagentObj.m_characterId = (GID) CharId;
            reagentObj.m_quantity = added;
            if (!AlchemyBehavior.AddReagent(reagentObj)) {
                return 0;
            }
        }

        WizardReagentCollection.SetReagentQuantity(reagentObj);
        WizardCollection.UpdateCharacterItems(this);

        return added;
    }

    public bool RemoveReagent(ulong globalId, out ClientReagentItem reagent) {
        if (!AlchemyBehavior.RemoveReagent(globalId, out reagent)) {
            Logger.Warning("Could not remove reagent with global ID {0} from player {1}'s reagent bag.",
                Logger.Args(globalId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (reagent.m_quantity <= 0) {
            // Persistent save.
            WizardReagentCollection.RemoveReagent(reagent);
            WizardCollection.UpdateCharacterItems(this);

            return true;
        }

        // Persistent save.
        WizardReagentCollection.UpdateReagent(reagent);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    /// <summary>
    /// Takes several units out of a reagent stack and saves the bag (crafting uses up its reagents this way).
    /// </summary>
    public bool RemoveReagents(ulong globalId, int count, out ClientReagentItem reagent) {
        if (!AlchemyBehavior.RemoveReagents(globalId, count, out reagent)) {
            Logger.Warning("Could not take {0} of reagent {1} from player {2}'s reagent bag.",
                Logger.Args(count, globalId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        if (reagent.m_quantity <= 0) {
            WizardReagentCollection.RemoveReagent(reagent);
        }
        else {
            WizardReagentCollection.UpdateReagent(reagent);
        }
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    public void SetNameOverride(string newName) {
        PlayerNameBehavior.NameOverride = newName;

        // Persistent save.
        WizardCollection.UpdateCharacterNameOverride(this);
    }

    /// <summary>
    /// Gives the wizard a new name: name keys from the game's name lists, or a custom name (empty keeps the keys).
    /// </summary>
    public void Rename(uint nameKeys, string customName) {
        PlayerNameBehavior.NameIndices = nameKeys;
        PlayerNameBehavior.NameOverride = customName ?? "";

        // Persistent save.
        WizardCollection.UpdateCharacterName(this);
    }

    public void SetBadgeOverride(string newBadge) {
        PlayerNameBehavior.BadgeTitle = newBadge;

        // Persistent save.
        WizardCollection.UpdateCharacterBadgeOverride(this);
    }

    public bool LearnSpell(Spell spell) {
        if (SpellbookBehavior.LearnedSpellTemplateIds.Contains(spell.m_templateID)) {
            Logger.Warning("{0} Tried to learn spell with template ID {1} that is already known.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), spell.m_templateID));

            return false;
        }

        SpellbookBehavior.AddSpellToBook(spell);

        // Persistent save.
        WizardCollection.LearnSpell(this, spell.m_templateID);

        return true;
    }

    public bool UnlearnSpell(uint spellTemplateId) {
        if (!SpellbookBehavior.LearnedSpellTemplateIds.Contains(spellTemplateId)) {
            Logger.Warning("{0} Tried to unlearn spell with template ID {1} that is not known.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), spellTemplateId));

            return false;
        }

        SpellbookBehavior.RemoveSpellFromBook(spellTemplateId);

        // Persistent save.
        WizardCollection.UnlearnSpell(this, spellTemplateId);

        return true;
    }

    public void AddTemporarySpell(Spell spell) {
        SpellbookBehavior.AddTemporarySpellToBook(spell);
    }

    public void RemoveTemporarySpell(uint spellTemplateId) {
        SpellbookBehavior.RemoveTemporarySpellFromBook(spellTemplateId);
    }

    public bool AddSpellToDeck(uint spellTemplateId, ulong deckId) {
        lock (_deckMoveLock) {
            return AddSpellToDeckNow(spellTemplateId, deckId);
        }
    }

    private bool AddSpellToDeckNow(uint spellTemplateId, ulong deckId) {
        if (!Imlight.CoreLib.Game.Spells.SpellFactory.CanGoInDeck(spellTemplateId)) {
            Logger.Debug("Spell {0} is not a battle spell and does not go in {1}'s deck.",
                Logger.Args(spellTemplateId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Find the actual item in the inventory.
        var item = InventoryBehavior.Items.FirstOrDefault(i => i.m_globalID == deckId);
        if (item is null) {
            // The item may be equipped instead.
            item = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == deckId);
            if (item is null) {
                Logger.Warning("Could not find item with global ID {0} in player {1}'s inventory or equipment.",
                    Logger.Args(deckId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            // If the item is equipped, we'll also want to update the spellbook behavior.
            var addedSuccess = SpellbookBehavior.AddSpellToDeck(spellTemplateId);
            if (!addedSuccess) {
                Logger.Debug("Could not add spell with template ID {0} to player {1}'s deck.",
                    Logger.Args(spellTemplateId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            WizardItemCollection.AddSpellToDeck(deckId, spellTemplateId);

            return true;
        }

        // Regardless, we'll want to add this spell to the deck item's DeckBehavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(item, out var deckBehavior)) {
            Logger.Error("Could not find deck behavior for item with global ID {0}.",
                Logger.Args(spellTemplateId));

            return false;
        }

        // A new deck (from a shop, a drop or .mod additem) has no list yet: one kept only here was lost, and the card
        // could not be taken out again.
        var spellList = deckBehavior.m_spellList ??= [];
        var spellDeckData = spellList.FirstOrDefault(s => s.m_templateID == spellTemplateId);
        if (spellDeckData is null) {
            // It may not be included yet. We'll add another entry.
            var newSpellDeckData = new SpellData {
                m_templateID = spellTemplateId,
                m_quantity = 1
            };
            spellList.Add(newSpellDeckData);
        }
        else {
            // Otherwise, we'll just increment the quantity.
            spellDeckData.m_quantity++;
        }

        // Persistent save.
        WizardItemCollection.AddSpellToDeck(deckId, spellTemplateId);

        return true;
    }

    public bool RemoveSpellFromDeck(uint spellTemplateId, ulong deckId) {
        lock (_deckMoveLock) {
            return RemoveSpellFromDeckNow(spellTemplateId, deckId);
        }
    }

    private bool RemoveSpellFromDeckNow(uint spellTemplateId, ulong deckId) {
        // Find the actual item in the inventory.
        var item = InventoryBehavior.Items.FirstOrDefault(i => i.m_globalID == deckId);
        if (item is null) {
            // The item may be equipped instead.
            item = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == deckId);
            if (item is null) {
                Logger.Warning("Could not find item with global ID {0} in player {1}'s inventory or equipment.",
                    Logger.Args(deckId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            // If the item is equipped, we'll also want to update the spellbook behavior.
            var removedSuccess = SpellbookBehavior.RemoveSpellFromDeck(spellTemplateId);
            if (!removedSuccess) {
                Logger.Warning("Could not remove spell with template ID {0} from player {1}'s deck.",
                    Logger.Args(spellTemplateId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            WizardItemCollection.RemoveSpellFromDeck(deckId, spellTemplateId);

            return true;
        }

        // Regardless, we'll want to remove this spell from the deck item's DeckBehavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(item, out var deckBehavior)) {
            Logger.Error("Could not find deck behavior for item with global ID {0}.",
                Logger.Args(spellTemplateId));

            return false;
        }

        var spellList = deckBehavior.m_spellList ?? [];
        var spellDeckData = spellList.FirstOrDefault(s => s.m_templateID == spellTemplateId);
        if (spellDeckData is null) {
            Logger.Warning("Could not find spell with template ID {0} in player {1}'s deck.",
                Logger.Args(spellTemplateId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (spellDeckData.m_quantity > 1) {
            spellDeckData.m_quantity--;
        }
        else {
            spellList.Remove(spellDeckData);
        }

        // Persistent save.
        WizardItemCollection.RemoveSpellFromDeck(deckId, spellTemplateId);

        return true;
    }

    /// <summary>
    /// Adds a treasure card to a deck, consuming one copy from the player's treasure card book.
    /// </summary>
    /// <param name="spellTemplateId">The template ID of the spell.</param>
    /// <param name="deckId">The global ID of the deck item.</param>
    /// <returns>True if the card was added successfully.</returns>
    public bool AddTreasureCardToDeck(uint spellTemplateId, ulong deckId) {
        // Verify the player owns this treasure card.
        var ownedCount = SpellbookBehavior.TreasureCardCount(spellTemplateId);
        if (ownedCount <= 0) {
            Logger.Warning("Player {0} tried to add treasure card {1} to deck but owns none.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), spellTemplateId));

            return false;
        }

        // Use the existing spell-to-deck logic, then consume from the book.
        var addedToDeck = AddSpellToDeck(spellTemplateId, deckId);
        if (!addedToDeck) {
            return false;
        }

        // Consume one copy from the treasure card book.
        SpellbookBehavior.RemoveTreasureCard(spellTemplateId);
        WizardCollection.RemoveTreasureCard(this, spellTemplateId);

        return true;
    }

    /// <summary>
    /// Removes a treasure card from a deck, returning it to the player's treasure card book
    /// (unless <paramref name="destroy"/> is true).
    /// </summary>
    /// <param name="spellTemplateId">The template ID of the spell.</param>
    /// <param name="deckId">The global ID of the deck item.</param>
    /// <param name="destroy">If true, the card is destroyed instead of returned to the book.</param>
    /// <returns>True if the card was removed successfully.</returns>
    public bool RemoveTreasureCardFromDeck(uint spellTemplateId, ulong deckId, bool destroy = false) {
        // Remove from the deck.
        var removedFromDeck = RemoveSpellFromDeck(spellTemplateId, deckId);
        if (!removedFromDeck) {
            return false;
        }

        if (!destroy) {
            // Return the card to the treasure book.
            SpellbookBehavior.AddTreasureCard(spellTemplateId);
            WizardCollection.AddTreasureCard(this, spellTemplateId);
        }

        return true;
    }

    public ObjState EnterState(string stateName)
        => ObjectStateBehavior.SetState(stateName);

    public bool AddDynamod(string zoneName, string clientTag, string modState) {
        DynamodSet ??= new DynamodSet(CharId);

        var dynamod = new Dynamod {
            ZoneName = zoneName,
            ClientTag = clientTag,
            ModState = modState
        };

        var addSuccess = DynamodSet.AddDynamod(dynamod);

        if (!addSuccess) {
            Logger.Warning("Could not add Dynamod to player {0}'s DynamodSet.",
                Logger.Args(PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        DynamodCollection.UpdateDynamodSet(DynamodSet, dynamod);

        return true;
    }

    public bool RemoveDynamod(string clientTag) {
        if (DynamodSet is null) {
            return false;
        }

        var removeSuccess = DynamodSet.RemoveDynamod(clientTag);

        if (!removeSuccess) {
            return false;
        }

        // Persistent save.
        DynamodCollection.RemoveDynamod(DynamodSet.CharId, clientTag);

        return true;
    }

    public bool AddPendingFriendRequest(ulong characterId) {
        var addSuccess = FriendsBehavior.AddPendingFriendRequest(characterId);
        if (!addSuccess) {
            Logger.Warning("Could not add pending friend request ({0}) for player {1}.",
                Logger.Args(characterId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        return true;
    }

    public bool AddOrRepairRelationship(ulong newFriendId) {
        // Create a new relationship. We're then going to add it to the collection. The collection will return
        // an existing, restored relationship if one exists. Otherwise, it'll return what we send it as a parameter.
        var newRelationship = new Relationship {
            FirstPlayerId = this.CharId,
            SecondPlayerId = newFriendId,
            RelationshipId = RandomGen.GenerateGUID(),
            RelationshipEpochInSeconds = (uint) DateTimeOffset.Now.ToUnixTimeSeconds(),
        };
        var newOrExistingRelationship = BuddyRelationshipCollection.AddRelationship(newRelationship);

        // If the relationship epoch is different, this is a restored relationship.
        if (newRelationship.RelationshipEpochInSeconds != newOrExistingRelationship.RelationshipEpochInSeconds) {
            // This is an existing relationship that has now been restored.
            Logger.Debug("Player {0} has restored a relationship with player {1}.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), newFriendId));

            FriendsBehavior.AddOrUpdateRelationship(newOrExistingRelationship);
        }
        else {
            // Otherwise, this is a new relationship.
            Logger.Debug("Player {0} has added player {1} as a friend.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), newFriendId));

            FriendsBehavior.AddOrUpdateRelationship(newRelationship);
        }

        return true;
    }

    public bool AddOrRepairRelationship(Relationship relationship) {
        FriendsBehavior.AddOrUpdateRelationship(relationship);

        return true;
    }

    public bool RemovePendingFriendRequest(ulong friendId) {
        var removeSuccess = FriendsBehavior.RemovePendingFriendRequest(friendId);
        if (!removeSuccess) {
            Logger.Warning("Could not remove pending friend request ({0}) for player {1}.",
                Logger.Args(friendId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        return true;
    }

    public bool RemoveFriend(ulong friendId) {
        var relationship = FriendsBehavior.Breakup(friendId);
        if (relationship is null) {
            Logger.Warning("Could not remove friend ({0}) for player {1}.",
                Logger.Args(friendId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        BuddyRelationshipCollection.UpdateRelationship(relationship);

        return true;
    }

    public bool IgnorePlayer(ulong playerId) {
        var relationship = FriendsBehavior.Ignore(this.CharId, playerId);
        if (relationship is null) {
            Logger.Warning("Could not ignore player ({0}) for player {1}.",
                Logger.Args(playerId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save; use AddRelationship so the row is created when this
        // is the very first interaction between the two characters.
        BuddyRelationshipCollection.AddRelationship(relationship);

        return true;
    }

    public bool UnignorePlayer(ulong playerId) {
        var relationship = FriendsBehavior.Unignore(playerId);
        if (relationship is null) {
            Logger.Warning("Could not unignore player ({0}) for player {1}.",
                Logger.Args(playerId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        BuddyRelationshipCollection.UpdateRelationship(relationship);

        return true;
    }

    public bool AddQuest(QuestInstance quest) {
        var addSuccess = QuestBehavior.AddQuest(quest);
        if (!addSuccess) {
            Logger.Warning("Could not add quest {0} for player {1}.",
                Logger.Args(quest.QuestName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.AddQuestInstance(quest);

        return true;
    }

    public bool RemoveQuest(string questName) {
        var removeSuccess = QuestBehavior.RemoveQuest(questName);
        if (!removeSuccess) {
            // Skipping the tutorial removes tutorial quests the wizard never had (6 lines per new wizard): only a
            // quest the wizard holds and that still won't go is worth a warning.
            if (HasQuest(questName)) {
                Logger.Warning("Could not remove quest {0} for player {1}.", Logger.Args(questName, PlayerNameBehavior.GetWizardName()));
            }
            else {
                Logger.Debug("Quest {0} to remove is not held by {1}; nothing to do.", Logger.Args(questName, PlayerNameBehavior.GetWizardName()));
            }

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.RemoveQuestInstance(CharId, questName);

        return true;
    }

    public bool HasQuest(string questName)
        => QuestBehavior.HasQuest(questName);

    public bool HasCompletedQuest(string questName)
        => QuestBehavior.HasCompletedQuest(questName);

    public bool CompleteQuest(string questName) {
        var questStatus = QuestBehavior.CompleteQuest(questName);
        if (!questStatus) {
            Logger.Warning("Could not mark quest {0} as completed for player {1}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.RemoveQuestInstance(CharId, questName);

        if (string.Equals(questName, Imlight.CoreLib.Game.Combat.CombatDuelSubCircle.SHADOW_MAGIC_QUEST, StringComparison.OrdinalIgnoreCase)) {
            MarkShadowQuestDone();
        }

        return questStatus;
    }

    public bool StartQuestGoal(string questName, string goalName) {
        var startSuccess = QuestBehavior.StartQuestGoal(questName, goalName);
        if (!startSuccess) {
            Logger.Warning("Could not start quest goal {0} for quest {1} for player {2}.",
                Logger.Args(goalName, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var questId = QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName == questName).ID;
        if (questId is 0) {
            Logger.Error("Could not find quest ID for quest {0} for player {1}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.StartQuestGoal(questId, goalName);

        return true;
    }

    public bool IncrementQuestGoal(string questName, string goalName) {
        var incrementSuccess = QuestBehavior.IncrementQuestGoal(questName, goalName);
        if (!incrementSuccess) {
            Logger.Warning("Could not increment quest goal {0} for quest {1} for player {2}.",
                Logger.Args(goalName, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var questId = QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName == questName).ID;
        if (questId is 0) {
            Logger.Error("Could not find quest ID for quest {0} for player {1}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.IncrementQuestGoal(questId, goalName);

        return true;
    }

    public bool CompleteQuestGoal(string questName, string goalName) {
        var completeSuccess = QuestBehavior.CompleteQuestGoal(questName, goalName);
        if (!completeSuccess) {
            Logger.Warning("Could not complete quest goal {0} for quest {1} for player {2}.",
                Logger.Args(goalName, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var questId = QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName == questName).ID;
        if (questId is 0) {
            Logger.Error("Could not find quest ID for quest {0} for player {1}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.CompleteQuestGoal(questId, goalName);

        return true;
    }

    public bool RemoveRegistryValue(string key) {
        if (!QuestBehavior.HasRegistryValue(key)) {
            return true;
        }

        if (!QuestBehavior.RemoveRegistryValue(key)) {
            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool RemoveQuestRegistryValue(string questName, string key) {
        if (!QuestBehavior.HasQuestRegistryValue(questName, key)) {
            return true;
        }

        if (!QuestBehavior.RemoveQuestRegistryValue(questName, key)) {
            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool HasRegistryValue(string key)
        => QuestBehavior.HasRegistryValue(key);

    public bool HasQuestRegistryValue(string questName, string key)
        => QuestBehavior.HasQuestRegistryValue(questName, key);

    public ulong GetRegistryValue(string key)
        => QuestBehavior.GetRegistryValue(key);

    public ulong GetQuestRegistryValue(string questName, string key)
        => QuestBehavior.GetQuestRegistryValue(questName, key);

    public bool SetRegistryValue(string key, ulong value) {
        var setSuccess = QuestBehavior.SetRegistryValue(key, value);
        if (!setSuccess) {
            Logger.Warning("Could not set registry value {0} for player {1}.",
                Logger.Args(key, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool SetQuestRegistryValue(string questName, string key, ulong value) {
        var setSuccess = QuestBehavior.SetQuestRegistryValue(questName, key, value);
        if (!setSuccess) {
            Logger.Warning("Could not set quest registry value {0} for quest {1} for player {2}.",
                Logger.Args(key, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool IncrementRegistryValue(string key) {
        var incrementSuccess = QuestBehavior.IncrementRegistryValue(key);
        if (!incrementSuccess) {
            Logger.Warning("Could not increment registry value {Key} for player {PlayerName}.",
                Logger.Args(key, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool IncrementQuestRegistryValue(string questName, string key) {
        var incrementSuccess = QuestBehavior.IncrementQuestRegistryValue(questName, key);
        if (!incrementSuccess) {
            Logger.Warning("Could not increment quest registry value {Key} for quest {QuestName} for player {PlayerName}.",
                Logger.Args(key, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public void UpdatePotions(Single newPotionCharge, Single newPotionMax) {
        GameStats.m_potionCharge = newPotionCharge;
        GameStats.m_potionMax = newPotionMax;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    internal void AfterDatabaseLoad() {
        AfterDatabaseLoadStorageBehavior();
        AfterDatabaseLoadVictoryDance();
        AfterDatabaseLoadWizardGameStats();
        AfterDatabaseLoadSpellbookBehavior();
        AfterDatabaseloadMountOwnerBehavior();
        AfterDatabaseLoadPetOwnerBehavior();
        AfterDatabaseLoadPets();
        AfterDatabaseLoadAlchemyBehavior();
        AfterDatabaseLoadQuestBehavior();
        AfterDatabaseLoadRentals();

        ObjectStateBehavior ??= new ServerObjectStateBehavior("PlayerMobileStates");
        FriendsBehavior ??= new ServerFriendBehavior();
        QuestBehavior ??= new ServerQuestBehavior();
        DynamodSet ??= new DynamodSet(CharId);
    }

    private void EquipMount(WizItemTemplate template, WizClientObjectItem item) {
        var mountEquipSuccess = MountOwnerBehavior.EquipMount(template, item);
        if (!mountEquipSuccess) {
            Logger.Warning("Could not equip mount {0} to player {1}.",
                Logger.Args(template.m_objectName, PlayerNameBehavior.GetWizardName()));

            return;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterMount(this);
    }

    private RentalRemoval UnequipWornRental(WizClientObjectItem item) {
        var template = ItemHelper.GetItemTemplate(item);
        var slotType = ItemHelper.GetItemSlot(template).SlotType;
        var slotIndex = EquipmentBehavior.GetSlotOfItem(item.m_globalID);
        EquipmentBehavior.UnequipItem(item.m_globalID);
        var removedEffects = ResetUnequippedSlot(template, slotType);

        return new RentalRemoval(true, slotType, slotIndex, removedEffects, item.m_templateID.Full);
    }

    private List<GameEffectBase> ResetUnequippedSlot(WizItemTemplate template, EquipmentSlotType slotType) {
        // If this object is a mount, we'll also want to update the mount owner behavior.
        if (slotType == EquipmentSlotType.Mount) {
            UnequipMount();
        }
        if (slotType == EquipmentSlotType.Pet) {
            UnequipPet();
        }
        if (slotType == EquipmentSlotType.PIIVictoryDance) {
            PickVictoryDance();
        }
        if (slotType == EquipmentSlotType.PIITeleportEffect) {
            WearTeleportEffect();
        }

        var removedEffects = CharacterEffectHelper.RemoveEffectsFromWizard(this, template);
        EquipmentExtras.Refresh(this);

        return removedEffects;
    }

    /// <summary>
    /// Picks one of the worn Victory Dances at random as the one the game plays after the next won battle (0 when none
    /// is worn), saves it, and returns its template ID. The game asks for a new pick at the end of every won battle
    /// (MSG_UPDATEAFTERCOMBATDANCE), so with two or more worn the dance changes from battle to battle.
    /// </summary>
    public uint PickVictoryDance() {
        var templateId = RandomVictoryDance();
        if (WizardAvatar is not null) {
            WizardAvatar.m_afterCombatVictoryDance = templateId;
        }

        if (HasInitializedGameObject && CoreObjectFactory.FindBehaviorInstance<WizardCharacterBehavior>(GameObject, out var avatarBehavior)) {
            avatarBehavior.m_afterCombatVictoryDance = templateId;
        }

        WizardCollection.UpdateCharacterVictoryDance(this);

        return templateId;
    }

    private uint RandomVictoryDance() {
        var dances = EquipmentBehavior?.GetVictoryDances() ?? [];

        return dances.Count == 0 ? 0u : (uint) dances[Random.Shared.Next(dances.Count)].m_templateID;
    }

    private void AfterDatabaseLoadVictoryDance() {
        if (WizardAvatar is not null) {
            WizardAvatar.m_afterCombatVictoryDance = RandomVictoryDance();
        }
    }

    private void UnequipMount() {
        MountOwnerBehavior.UnequipMount();

        // Persistent save.
        WizardCollection.UpdateCharacterMount(this);
    }

    private void EquipPet(WizItemTemplate template, WizClientObjectItem item) {
        PetOwnerBehavior.EquipPet(template, item);

        // Persistent save.
        WizardCollection.UpdateCharacterPetOwnerBehavior(this);
    }

    private void UnequipPet() {
        PetOwnerBehavior.UnequipPet();

        // Persistent save.
        WizardCollection.UpdateCharacterPetOwnerBehavior(this);
    }

    private void InformSpellbookOfNewDeck(WizItemTemplate template, ulong deckGlobalId) {
        // The caller of this method has already equipped the deck to the player.
        // This method just updates the spellbook behavior to reflect the new deck.

        // Get the actual item from equipment.
        var deckItem = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == deckGlobalId);
        if (deckItem is null) {
            Logger.Error("Could not find deck item with global ID {0}.",
                Logger.Args(deckGlobalId));

            return;
        }

        // Get the deck behavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deckItem, out var deckBehavior)) {
            Logger.Error("Could not find deck behavior for item with global ID {0}.",
                Logger.Args(deckGlobalId));

            return;
        }

        var deckEquipSuccess = SpellbookBehavior.EquipDeck(template, deckBehavior);
        if (!deckEquipSuccess) {
            Logger.Warning("Could not equip deck {0} to player {1}.",
                Logger.Args(template.m_objectName, PlayerNameBehavior.GetWizardName()));

            return;
        }
    }

    private void InitializeDefaultInventory()
        => InventoryBehavior = new ServerWizInventoryBehavior {
            Items = [],
            InventoryItemIds = []
        };

    private void InitializeDefaultStorage()
        => StorageBehavior = new ServerWizStorageBehavior();

    private void AfterDatabaseLoadStorageBehavior() {
        // Characters stored before the bank existed have no storage behavior yet.
        StorageBehavior ??= new ServerWizStorageBehavior();
    }

    /// <summary>
    /// Adds the starter kit items (config-driven) to the inventory and database.
    /// Called on first attach: in the tutorial, or on first login when the tutorial is disabled.
    /// </summary>
    /// <param name="withDefaultPet">False for items handed out on top of the kit, which already brought the pet.</param>
    public List<WizClientObjectItem> GrantStarterItems(IEnumerable<ulong> templateIds, bool withDefaultPet = true) {
        var itemsToAdd = new List<WizClientObjectItem>();
        foreach (var templateId in templateIds) {
            var cObj = (WizClientObjectItem) CoreObjectFactory.FinalizeCoreObject(templateId);
            CoreObjectFactory.InitializeCoreObjectBehaviors(cObj, templateId);
            cObj.m_characterId = (GID) CharId;

            itemsToAdd.Add(cObj);
            InventoryBehavior.InventoryItemIds.Add(cObj.m_globalID);
            InventoryBehavior.Items.Add(cObj);
        }

        // The default pet must be created through the pet factory. 
        var defaultPet = withDefaultPet ? PetFactory.CreateHatchedPet(CharId, _defaultPetTemplateId) : null;
        if (defaultPet is null) {
            if (withDefaultPet) {
                Logger.Error("Could not create default pet (template {0}) for Wizard {1}.",
                    Logger.Args(_defaultPetTemplateId, CharId));
            }
        }
        else {
            PetProgression.EnsureInitialized(defaultPet);

            // Add pet to inventory.
            itemsToAdd.Add(defaultPet);
            InventoryBehavior.InventoryItemIds.Add(defaultPet.m_globalID);
            InventoryBehavior.Items.Add(defaultPet);
        }

        // This is a different method that bulk uploads items to the database.
        var success = WizardItemCollection.AddDefaultItems(itemsToAdd);
        if (!success) {
            Logger.Error("Could not add default items for Wizard {0} to database.",
                Logger.Args(CharId));
        }

        WizardCollection.UpdateCharacterItems(this);

        return itemsToAdd;
    }

    private void InitializeDefaultEquipment()
        => EquipmentBehavior = new ServerWizEquipmentBehavior {
            SlotList = [],
            EquippedItemIds = [],
            EquippedItems = [],
        };

    private void InitializePlayerName(uint nameIndices) {
        PlayerNameBehavior = new ServerWizPlayerNameBehavior {
            NameIndices = nameIndices,
            UseRank = false,
            Gender = WizardAvatar.m_eGender,
            Race = WizardAvatar.m_eRace,
            ChatPermissions = 0,
            PvpIconId = 0,
            LocaleId = 0,
            FriendlyPlayer = false,
            Volunteer = false,
            GuildName = 0,
        };
    }

    private void InitializeMagicSchoolBehavior(MagicSchool school, byte level) {
        MagicSchoolBehavior = new ServerMagicSchoolBehavior {
            MagicSchool = school,
            ExperiencePoints = 0,
            Level = level,
            TrainingPoints = 0,
            OverflowXp = 0,
            LevelIsLocked = 0,
            EquippedTeleportEffect = 0,
        };
    }

    private void InitializeSpellbookBehavior() {
        SpellbookBehavior = new ServerWizSpellbookBehavior();
    }

    private void AfterDatabaseLoadRentals() {
        // A stored 0 predates the not-started default, and the client would show it as a started timer.
        foreach (var (_, behavior) in RentalItems.Enumerate(this)) {
            if (behavior.m_expireTime == 0) {
                behavior.m_expireTime = RentalItems.UNSET;
            }
        }
    }

    private void InitializeDefaultPetSnackBehavior() {
        PetSnackBehavior = new ServerPetSnackBehavior() {
            Snacks = [],
            SnackItemIds = []
        };
    }

    private void AfterDatabaseLoadSpellbookBehavior() {
        // Find the deck in our equipment.
        var idInSlot = EquipmentBehavior.SlotList.FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck)?.ItemId;
        if (idInSlot is null) {
            // Normal behavior; we just don't have a deck equipped.
            return;
        }

        // Get the actual item.
        var deckItem = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == idInSlot);
        if (deckItem is null) {
            Logger.Error("Could not find deck item with global ID {0}.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the deck behavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deckItem, out var deckBehavior)) {
            Logger.Error("Could not find deck behavior for item with global ID {0}.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the template. This gives us information like the max instance count, what school the deck is, etc.
        var deckTemplate = CoreObjectFactory.GetCoreTemplate(deckItem.m_templateID);
        if (deckTemplate is null) {
            Logger.Error("Could not find deck template with global ID {0}.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the DeckBehaviorTemplate within the deck template.
        if (deckTemplate.m_behaviors.FirstOrDefault(b => b is DeckBehaviorTemplate) is not DeckBehaviorTemplate deckBehaviorTemplate) {
            Logger.Error("Could not find deck behavior template within deck template with global ID {0}.",
                Logger.Args(idInSlot));

            return;
        }

        // Finally, initialize the spellbook behavior with the deck behavior.
        SpellbookBehavior.InitializeProperties(deckBehaviorTemplate);
        SpellbookBehavior.InitializeSpells(deckBehavior);
    }

    private void InitializeMountOwnerBehavior() {
        MountOwnerBehavior = new ServerMountOwnerBehavior();
    }

    private void AfterDatabaseloadMountOwnerBehavior() {
        // FOund our mount in the equipment.
        var idInSlot = EquipmentBehavior.SlotList.FirstOrDefault(s => s.SlotType == EquipmentSlotType.Mount)?.ItemId;
        if (idInSlot is null) {
            // Normal behavior; we just don't have a mount equipped.
            return;
        }

        // Get the actual item.
        var mountItem = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == idInSlot);
        if (mountItem is null) {
            Logger.Error("Could not find mount item with global ID {0}.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the template for this item.
        var mountTemplate = ItemHelper.GetItemTemplate(mountItem);
        MountOwnerBehavior.EquipMount(mountTemplate, mountItem);
    }

    private void InitializeWizardGameStats(MagicSchool school, byte level) {
        GameStats = new ServerWizGameStats(school, level);
        CharacterHelper.RecalculateGameStats(this);

        GameStats.m_currentHitpoints = GameStats.m_baseHitpoints;
        GameStats.m_currentMana = GameStats.m_baseMana;
    }

    private void InitializePetOwnerBehavior() {
        PetOwnerBehavior = new ServerPetOwnerBehavior {
            MaxSlots = 1
        };
        PetOwnerBehavior.SetEnergy(GameStats.m_energyMax);
    }

    private void InitializeAlchemyBehavior() {
        AlchemyBehavior = new ServerAlchemyBehavior() {
            Reagents = [],
            Recipes = [],
            CraftingSlots = [],
            ReagentItemIds = []
        };
    }

    private void AfterDatabaseLoadPets() {
        // Pets hatched before genes existed get theirs on this first load, saved together.
        List<WizClientObjectItem> completedPets = [];
        foreach (var pet in (InventoryBehavior?.Items ?? []).Concat(EquipmentBehavior?.EquippedItems ?? [])) {
            try {
                // Pets made with their behaviors out of the template's order stop the game at login.
                if (PetFactory.IsPetTemplate((uint) pet.m_templateID) && PetFactory.AlignBehaviorsToTemplate(pet)) {
                    Logger.Information("Reordered the behaviors of pet {PetId} of {CharId}.", Logger.Args(pet.m_globalID.Full, CharId));
                    WizardItemCollection.SaveItemBehaviors(pet);
                }

                if (PetProgression.EnsureInitialized(pet)) {
                    completedPets.Add(pet);
                }
            } catch (Exception ex) {
                Logger.Error("Could not complete pet {PetId} of {CharId}: {Message}", Logger.Args(pet.m_globalID.Full, CharId, ex.Message));
            }
        }

        if (completedPets.Count == 0) {
            return;
        }

        try {
            var saved = WizardItemCollection.SavePetBehaviors(CharId, completedPets);
            if (saved != completedPets.Count) {
                Logger.Warning("Completed {Count} pets of {CharId}, but only {Saved} are stored.", Logger.Args(completedPets.Count, CharId, saved));
            }
        } catch (Exception ex) {
            Logger.Error("Could not save the completed pets of {CharId}: {Message}", Logger.Args(CharId, ex.Message));
        }
    }

    private void AfterDatabaseLoadPetOwnerBehavior() {
        // The stored maximum keeps energy elixir bonuses, but never drops below what the level gives.
        var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(MagicSchoolBehavior.MagicSchool, MagicSchoolBehavior.Level);
        if (GameStats.m_energyMax < baseStats.m_petEnergy) {
            GameStats.m_energyMax = baseStats.m_petEnergy;
        }

        var maxEnergy = GameStats.m_energyMax;

        if (PetOwnerBehavior is null) {
            PetOwnerBehavior = new ServerPetOwnerBehavior();
            PetOwnerBehavior.SetEnergy(maxEnergy);

            return;
        }

        // Rebuild runtime MorphingSlots from persisted Eggs DTO.
        PetOwnerBehavior.RebuildRuntimeSlots();

        // If the last energy tick is in the future, don't bother.
        if (PetOwnerBehavior.LastEnergyTickEpoch > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
            return;
        }

        // Deduce how much energy has been regained since the last tick.
        var energyTickIntervalInSeconds = PetOwnerBehavior.EnergyTickIntervalInSeconds;
        var lastEnergyTickEpoch = PetOwnerBehavior.LastEnergyTickEpoch;
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var timeDifference = currentTime - lastEnergyTickEpoch;
        var energyRegained = timeDifference / energyTickIntervalInSeconds;

        // If the player has regained more energy than their max, set it to the max.
        var newEnergy = PetOwnerBehavior.Energy + energyRegained > maxEnergy
            ? maxEnergy
            : (int) (PetOwnerBehavior.Energy + energyRegained);
        if (newEnergy == PetOwnerBehavior.Energy) {
            PetOwnerBehavior.SetEnergy(newEnergy);

            return;
        }

        UpdateEnergy(newEnergy);
    }

    private void AfterDatabaseLoadWizardGameStats() {
        var highestLevelWizard = Account.GetHighestLevelWizard();
        var highestLevelOnAcc = highestLevelWizard.MagicSchoolBehavior.Level;

        GameStats.Level = MagicSchoolBehavior.Level;
        GameStats.MagicSchool = MagicSchoolBehavior.MagicSchool;
        GameStats.m_schoolID = (uint) MagicSchoolBehavior.MagicSchool;
        GameStats.m_highestCharacterLevelOnAccount = highestLevelOnAcc;

        CharacterHelper.RecalculateGameStats(this);
    }

    private void AfterDatabaseLoadAlchemyBehavior()
        => AlchemyBehavior ??= new ServerAlchemyBehavior() {
            Reagents = [],
            Recipes = [],
            CraftingSlots = [],
            ReagentItemIds = []
        };

    // Completed goals count most, then how far the goals under way have come.
    private static long QuestProgressScore(QuestInstance quest) {
        var goals = quest.GoalProgress ?? [];
        var completed = goals.Count(g => g is not null && g.IsGoalCompleted());
        var underway = goals.Where(g => g is not null && g.DoesPlayerHaveGoal() && !g.IsGoalCompleted())
            .Sum(g => (long) g.CurrentProgress + 1);

        return (completed * 1_000_000L) + underway;
    }

    private void AfterDatabaseLoadQuestBehavior() {
        QuestBehavior ??= new ServerQuestBehavior();

        // Ensure that we have no duplicate quest instances active and remove completed quests. Of two copies of one
        // quest, the one furthest along stays.
        var savedIds = QuestBehavior.CurrentQuestIDs.ToHashSet();
        var originalOrder = QuestBehavior.CurrentQuestInstances.ToList();
        var uniqueQuests = new List<QuestInstance>();
        var ordered = QuestBehavior.CurrentQuestInstances
            .Where(q => q is not null)
            .OrderByDescending(QuestProgressScore)
            .ThenByDescending(q => savedIds.Contains(q.ID))
            .ToList();
        foreach (var quest in ordered) {
            // Remove duplicate quests.
            var kept = uniqueQuests.FirstOrDefault(q => string.Equals(q.QuestName, quest.QuestName, StringComparison.OrdinalIgnoreCase));
            if (kept is not null) {
                Logger.Warning("Found duplicate quest instance {0} ({1}) for player {2}. Keeping {3}, which is further along.",
                    Logger.Args(quest.QuestName, quest.ID, PlayerNameBehavior.GetWizardName(), kept.ID));

                QuestBehavior.CurrentQuestInstances.Remove(quest);
                QuestInstanceCollection.RemoveQuestInstance(quest.ID);

                continue;
            }

            // Remove completed quests. A quest the Quest Editor made repeatable keeps its "Complete" mark while a new
            // run is under way, so that run stays.
            if (QuestBehavior.HasCompletedQuest(quest.QuestName)
                && !Imlight.CoreLib.Game.Quests.QuestOptions.IsRepeatable(quest.QuestName)) {
                QuestBehavior.CurrentQuestInstances.Remove(quest);
                QuestInstanceCollection.RemoveQuestInstance(CharId, quest.QuestName);

                continue;
            }

            uniqueQuests.Add(quest);
        }

        QuestBehavior.CurrentQuestInstances = [.. uniqueQuests.OrderBy(originalOrder.IndexOf)];

        // A step we fixed (a walk-in step that is a "use this object" step in the game) keeps the kind of step it was
        // when the wizard got it; it takes the quest's kind now, so a wizard already on it can finish it.
        foreach (var quest in QuestBehavior.CurrentQuestInstances) {
            var goals = QuestTemplateCollection.GetQuestByName(quest.QuestName)?.m_goals;
            foreach (var goal in quest.GoalProgress ?? []) {
                var template = goals?.FirstOrDefault(g => g is not null && g.m_goalName == goal.GoalName);
                if (template is not null && goal.GoalType != template.m_goalType) {
                    goal.GoalType = template.m_goalType;
                }
            }
        }

        // Prune stale quest IDs whose instance docs were removed above, and persist.
        var questIdsBefore = QuestBehavior.CurrentQuestIDs.ToList();
        QuestBehavior.CurrentQuestIDs.Clear();
        QuestBehavior.CurrentQuestIDs.AddRange(QuestBehavior.CurrentQuestInstances.Select(q => q.ID));
        if (questIdsBefore.SequenceEqual(QuestBehavior.CurrentQuestIDs)) {
            return;
        }

        WizardCollection.UpdateCharacterQuestBehavior(this);
    }

    public void UnlockCustomEmote(int emoteBit) {
        if (emoteBit < 0 || emoteBit >= 96) {
            return;
        }

        if (emoteBit < 32) {
            GameStats.m_purchasedCustomEmotes1 |= (1u << emoteBit);
        }
        else if (emoteBit < 64) {
            GameStats.m_purchasedCustomEmotes2 |= (1u << (emoteBit - 32));
        }
        else {
            GameStats.m_purchasedCustomEmotes3 |= (1u << (emoteBit - 64));
        }

        WizardCollection.UpdateCharacterGameStats(this);
    }

    public int CountEmotesUnlocked() {
        return BitOperations.PopCount(GameStats.m_purchasedCustomEmotes1)
         + BitOperations.PopCount(GameStats.m_purchasedCustomEmotes2)
         + BitOperations.PopCount(GameStats.m_purchasedCustomEmotes3);
    }

    public void UnlockCustomTeleportEffect(int emoteBit) {
        if (emoteBit < 0 || emoteBit >= 96) {
            return;
        }

        if (emoteBit < 32) {
            GameStats.m_purchasedCustomTeleportEffects1 |= (1u << emoteBit);
        }
        else if (emoteBit < 64) {
            GameStats.m_purchasedCustomTeleportEffects2 |= (1u << (emoteBit - 32));
        }
        else {
            GameStats.m_purchasedCustomTeleportEffects3 |= (1u << (emoteBit - 64));
        }

        WizardCollection.UpdateCharacterGameStats(this);
    }

    public int CountTeleportEffectsUnlocked() {
        return BitOperations.PopCount(GameStats.m_purchasedCustomTeleportEffects1)
             + BitOperations.PopCount(GameStats.m_purchasedCustomTeleportEffects2)
             + BitOperations.PopCount(GameStats.m_purchasedCustomTeleportEffects3);
    }
}
