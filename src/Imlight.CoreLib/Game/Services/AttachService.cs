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
 * PLAYER ATTACHMENT SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages the process of authenticating and attaching a player to a game zone, 
 * handling session validation, character initialization, and zone transfer.
 * 
 * USAGE EXAMPLE:
 * Internal service used within the game server's session management system.
 * Triggered automatically during player login process.
 * 
 * NOTE:
 * - Relies on multiple microservices for authentication and zone management
 * - Performs critical security checks during player attachment
 * 
 * TODO:
 * - Implement proper realm name resolution (currently hardcoded)
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/15/2026
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Misc;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class AttachService(SessionActor sessionActor) : MessageService(sessionActor) {

    // The official server sends MSG_LOGINCOMPLETE a median 390 ms after MSG_ATTACH.
    private const int PreLoginGapMs = 390;
    private const string COMMONS_ZONE = "WizardCity/WC_Hub";

    // The services that answer MSG_PRELOGIN are other actors, and their messages have to reach the socket first.
    private const int PreLoginMinimumDelayMs = 100;
    private const float ATTACH_TIMEOUT_SECONDS = 15.0f;

    private Account _account;
    private Wizard _wizard;
    private GAME_5_PROTOCOL.MSG_LOGINCOMPLETE _loginCompleteMessage;
    private bool _attachReceived;
    private readonly Stopwatch _sessionAge = Stopwatch.StartNew();


    [Flags]
    public enum AccountPermissions : uint {
        None = 0,

        /// <summary>
        /// Allows the player to type in chat using KingsIsle's strict whitelist dictionary.
        /// Numbers, unwhitelisted words, and personal information are blocked.
        /// </summary>
        FilteredChat = 1 << 0,

        /// <summary>
        /// Unlocks adult text chat. Allows players to freely type numbers (e.g., stats, spell counts)
        /// and words outside the strict whitelist, using only a basic profanity blacklist.
        /// </summary>
        OpenChat = 1 << 2,

        /// <summary>
        /// Enables the "btnSecureChatSetup" button on the Friends List to generate
        /// and redeem one-time True Friend Codes for direct cross-tier communication.
        /// </summary>
        TrueFriendCodes = 1 << 4,

        /// <summary>
        /// Allows the player to purchase items as gifts for friends in the Crowns Shop.
        /// If missing, the client disables the gift button with "Gifting is turned off for this account."
        /// </summary>
        Gifting = 1 << 5,

        /// <summary>
        /// Shows the bug report button (btnFeedback in HUDWindow.gui) on the player HUD.
        /// The client shows it when TestServer == 1 or this bit is set; live realms leave it off.
        /// </summary>
        BugReporting = 1 << 6,

        /// <summary>
        /// Controls access to Player vs. Player (PvP) matches, tournaments,
        /// and ranked arena queues.
        /// </summary>
        PvPAllowed = 1 << 7,

        /// <summary>
        /// Allows participating in group/team, raid, and guild chat channels.
        /// </summary>
        GroupChatAllowed = 1 << 8,

        /// <summary>
        /// Enables the "Whisper" / private messaging button on friend cards.
        /// When disabled, the player can only speak in public proximity chat.
        /// </summary>
        WhisperChat = 1 << 9,

        /// <summary>
        /// Set dynamically when entering the Master Password, or granted by the server.
        /// Enables the Parental Controls button on the Character Selection screen and
        /// the "Mute" button in the Player Report window.
        /// </summary>
        ParentalControlsUnlocked = 1 << 10,

        /// <summary>
        /// Authorizes the client to play sponsored video ads and open offerwalls.
        /// If disabled while EarnCrownsVisible is on, clicking the kiosk pops up
        /// the "Earn Crowns is disabled by Parental Controls" notification.
        /// </summary>
        EarnCrownsAllowed = 1 << 11,

        /// <summary>
        /// Toggles the visibility of the "Earn Crowns" icon on the main HUD
        /// and the corresponding toggle in the Gameplay Options menu.
        /// </summary>
        EarnCrownsVisible = 1 << 12,

        /// <summary>
        /// Allows the in-game web browser to open external URLs (help articles,
        /// account management, community event web pages).
        /// </summary>
        ExternalWebLinks = 1 << 13,

        /// <summary>
        /// Permits sending MSG_ADCLICKTHROUGH to credit the player account
        /// for completing third-party sponsor promotions.
        /// </summary>
        AdClickThrough = 1 << 14,

        /// <summary>
        /// Master toggle for friend networking (teleporting, sending friend invites,
        /// visiting castles, and private messaging).
        /// </summary>
        FriendSocialActions = 1 << 16,

        All = uint.MaxValue,

        /// <summary>
        /// Everything a live realm player gets: all bits except the test realm bug report button.
        /// </summary>
        Live = All & ~BugReporting
    }

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new AttachService(parentActor));

    /// <summary>
    /// The permissions for an account's chat level. The game reads bit 2 as open chat, else bit 0 as text chat, else
    /// menu chat only (WizardGraphicalClient r806919: test [client+0x21dc4], 4 -> 2; test 1 -> 1; else 0), and shows its
    /// chat box to match.
    /// </summary>
    internal static AccountPermissions ChatPermissionsFor(ChatMode chatMode) => chatMode switch {
        ChatMode.Closed => AccountPermissions.Live & ~(AccountPermissions.FilteredChat | AccountPermissions.OpenChat),
        ChatMode.Filtered => AccountPermissions.Live & ~AccountPermissions.OpenChat,
        _ => AccountPermissions.Live,
    };

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_ATTACH))]
    private void ReceiveAttach(GAME_5_PROTOCOL.MSG_ATTACH message) {
        var attachReceivedAt = Stopwatch.GetTimestamp();
        _attachReceived = true;
        Timers.Cancel("attach-timeout");

        Logger.Information("Session {SessionId} MSG_ATTACH received: zone {Zone}, Reattach={Reattach}, Retry={Retry}, {Elapsed}ms",
            Logger.Args(SessionActor.SessionID, (string) message.ZoneName, message.Reattach, message.Retry,
                        _sessionAge.ElapsedMilliseconds));

        // Use the session key given in the message to ensure that the user didn't bypass our login server.
        // The key will be associated with the account they're trying to log into.
        ValidateAttach(message);

        // A reattach means the client's earlier connection dropped, so the saved position is the truth.
        var zoneName = (string) message.ZoneName;
        var location = (string) message.Location;
        if (message.Reattach == 1) {
            (zoneName, location) = GetReattachDestination(zoneName, location);
            CloseStaleSession();
        }

        // The client chooses the zone and the lot, so a house zone has to be one the character may enter before it is loaded.
        if (!HouseAttach.TryAuthorize(_wizard, zoneName, message.ZoneID, out var house, out _)) {
            Logger.Information("Session {SessionId} MSG_ATTACH refused: house zone {Zone} is not available to character {CharId}",
                Logger.Args(SessionActor.SessionID, zoneName, _wizard.CharId));

            SendToSocket(new GAME_5_PROTOCOL.MSG_ATTACHFAILED {
                Error = 1
            });

            return;
        }

        // Tell the game server that the user has attached, and now we need to find a zone process for their
        // zone, or create a new one. This is an internal zone transfer that does not involve the client.
        var zoneDetails = InternalZoneTransfer(zoneName, location, house?.OwnerCharId ?? 0);
        if (zoneDetails is null || zoneDetails.ErrorCode != 0) {
            Logger.Information("Session {SessionId} MSG_ATTACH failed: zone {Zone} transfer error {ErrorCode}",
                Logger.Args(SessionActor.SessionID, zoneName, zoneDetails?.ErrorCode ?? 1));

            SendToSocket(new GAME_5_PROTOCOL.MSG_ATTACHFAILED {
                Error = zoneDetails?.ErrorCode ?? 1
            });

            return;
        }

        // Set the character's location and zone to the ones given in the message.
        _wizard.SetZone(zoneName, zoneDetails.ZoneDisplayName);
        _wizard.SetPersistentLocation(zoneDetails.Location);
        _wizard.SetPersistentOrientation(zoneDetails.Orientation);
        _wizard.SetZoneIsInstance(zoneDetails.IsInstance);

        // The services that answer MSG_PRELOGIN read the lot, and the client's owner check reads it from the deed.
        _wizard.AttachedLotGid = house?.LotGid ?? 0;
        HouseDeeds.ApplyLots(_wizard);
        AtticRegistry.Describe(_wizard);

        // A wizard whose XP went past the bar without the level following (or whose level a command set above its
        // XP) is put right before the game gets the wizard, so the bar always fits.
        RepairLevelAndExperience();

        // Tiny anti-cheat measure. When the character object is created, we recalculate the game stats.
        CharacterHelper.RecalculateGameStats(_wizard);
        // That dropped every effect the gear doesn't give, the pet's look (Play as Pet) among them.
        Commands.Protocols.CommandPetFormProtocol.RestoreAfterZoneChange(_wizard);
        // A Beastmoon form too, while the wizard is still in a battleground (Game/Battlegrounds).
        Battlegrounds.Battlegrounds.AfterZoneChange(_wizard);

        // Get the best game server for this user.
        var gameServer = GetGameServer();
        _wizard.GameServerIp = gameServer.IP;
        _wizard.GameServerPort = (ushort) gameServer.Port;

        // Items Ahziael gives back arrive now, so the game sees them; then the item check notes what the wizard
        // holds.
        ItemSafety.ItemHistory.DeliverPending(_wizard);
        ItemSafety.ItemAudit.Check(_wizard);

        // Craft the GameObject for this Wizard.
        var charGameObject = WizardObjectLoader.GetPlayerGameObject(_wizard);

        // Set the mobile id to the one given by the zone.
        charGameObject.m_nMobileID = zoneDetails.MobileId;

        // Set the Wizard's GameObject reference to what we just created.
        _wizard.GameObject = charGameObject;

        // Serialize the GameObject and send it to the client.
        var coSerializer = new CoreObjectSerializer(
            versionable: false,
            behaviors: SerializerFlags.None
        );
        var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!coSerializer.Serialize(charGameObject, flags, out var localGameObjectData)) {
            Logger.Error($"User {message.UserID} failed to serialize their player object.");

            throw new SessionFatalException($"User {message.UserID} failed to serialize their player object.");
        }

        // Serialize the critical object list.
        var serializer = new ObjectSerializer(
            Versionable: false
        );
        // The game holds its loading screen until every listed object's MSG_NEWOBJECT arrives, or 30 s. Objects are now
        // held back per player (quest-only NPCs, dynamods, spawn requirements), and each one held back from a list cost
        // the full 30 s: "Failed to load 5 critical objects in 30.00 seconds" in Unicorn Way, 1 porting from the house
        // to a friend in Ravenwood (Niduus's game log of 2026-10-25). The list is left empty unless asked for.
        var criticalObjects = GetCriticalObjects(s_waitForCriticalObjects ? zoneDetails.CriticalObjects : []);
        if (!serializer.Serialize(criticalObjects, flags, out var criticalObjectData)) {
            Logger.Error($"User {message.UserID} failed to serialize their critical object list.");

            throw new SessionFatalException($"User {message.UserID} failed to serialize their critical object list.");
        }

        var account = GetActiveAccount();
        var realmName = gameServer.RealmName ?? "Imlight";

        _loginCompleteMessage = new GAME_5_PROTOCOL.MSG_LOGINCOMPLETE() {
            RealmName = realmName,
            ServerTime = (uint) DateTimeOffset.UtcNow.ToUnixTimeSeconds(),

            // Set character data.
            Data = Compression.CompressWithLength(localGameObjectData),
            IsCSR = _account.AuthLevel > AuthLevel.None ? 1 : 0, // todo: Change this back before prod!

            Permissions = (uint) ChatPermissionsFor(Imlight.CoreLib.Game.Social.ChatFilter.CurrentChatMode(account)),

            // Set zone data.
            ZoneName = zoneName,
            ZoneID = house is null ? message.ZoneID : house.LotGid,
            DynamicZoneID = zoneDetails.DynamicZoneId,
            DynamicServerProcID = zoneDetails.DynamicZoneId,
            CriticalObjects = criticalObjectData,
            SubscriberCrownsPricePercent = 100,

            // Misc
            ShowSubscriberIcon = 0,
            // 1 made the game block the gift button ("This is not accessible on the Test Realm").
            TestServer = 0,

            // Every captured login sends 1, in every zone; the client hides its Pick Up All button while it is 0.
            PickUpAllEnabled = 1
        };

        // Send MSG_PRELOGIN so other services may do their work before we send the final login complete message.
        var preLoginMsg = new ZONE_102_PROTOCOL.MSG_PRELOGIN {
            ClientKeptState = message.Reattach == 1 || message.Retry == 1,
        };
        TellOtherServices(preLoginMsg);

        // Send the same message to ourselves after a short delay to allow other services to prepare.
        var preLoginDelay = TimeSpan.FromMilliseconds(Math.Max(
            PreLoginMinimumDelayMs,
            PreLoginGapMs - Stopwatch.GetElapsedTime(attachReceivedAt).TotalMilliseconds));
        Timers.StartSingleTimer(
            "PreLoginDelay",
            preLoginMsg,
            preLoginDelay
        );

        Logger.Information("Session {SessionId} MSG_ATTACH accepted: zone {Zone}, character {CharId}, PRELOGIN in {Delay}ms",
            Logger.Args(SessionActor.SessionID, zoneName, _wizard.CharId, (int) preLoginDelay.TotalMilliseconds));
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PRELOGIN))]
    private void ReceivePreLogin(ZONE_102_PROTOCOL.MSG_PRELOGIN message) {
        var charGameObject = _wizard.GameObject as WizClientObject;

        // The client only counts critical objects whose MSG_NEWOBJECT arrives after MSG_LOGINCOMPLETE; one
        // that arrives earlier holds its loading screen until a 30 second timeout. Joining the zone sends them.
        SendToSocket(_loginCompleteMessage);

        // Wait for the zone to confirm the player was added
        var addPlayerResponse = AddPlayerToZone(charGameObject, _wizard);
        if (addPlayerResponse.WizardGameObject == null) {
            Logger.Error($"Failed to add player {_wizard.CharId} to zone.");
            SendToSocket(new GAME_5_PROTOCOL.MSG_ATTACHFAILED {
                Error = 1
            });

            return;
        }

        // Add the player to the online player collection.
        // I don't know why this is normally blocking. Put it on a background thread.
        Task.Run(() => AddPlayerToOnlineCollection(_wizard,
                                                   _wizard.Zone,
                                                   _wizard.ZoneDisplayName,
                                                   "Centaur",
                                                   SessionActor.ActorRef));

        TellOtherServices(new SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE());

        // Attach succeeded — remove the fallback registration so stale entries
        // don't accumulate on the GameServer.
        SessionActor.ServerRef.Tell(new SERVICE_101_PROTOCOL.MSG_REMOVE_FALLBACK {
            RemoteIp = SessionActor.RemoteIp
        });

        // [Battle] UnlimitedMana: arriving in the Commons fills mana back up.
        if (Combat.CombatDuelSubCircle.UnlimitedMana && _wizard.Zone == COMMONS_ZONE
                && _wizard.GameStats.m_currentMana < _wizard.GameStats.m_baseMana) {
            _wizard.UpdateMana(_wizard.GameStats.m_baseMana);
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEMANA {
            Mana = _wizard.GameStats.m_currentMana,
            MaxMana = _wizard.GameStats.GetClientTypeAlternative().m_baseMana,
        });

        GiveStartingPotions();
        GiveCrowns();
        // Story flags of quests the wizard is past that the quests once forgot to set (Game/Quests/QuestFlagCatchUp).
        Quests.QuestFlagCatchUp.Apply(_wizard);
        TellMemberBenefits();
    }

    // Once per login, the member benefits that are on (and their time left), a moment after the wizard arrives so the
    // chat is up to show them.
    private void TellMemberBenefits() {
        var lines = Tools.MemberBenefits.GreetingFor(_wizard.AccountId);
        // Quest rewards a fix gives back (Game/Quests/QuestRewardRepair).
        lines.AddRange(Quests.QuestRewardRepair.GiveMissedRewards(SessionActor.ActorRef, _wizard));
        // Finished quests whose rewards got better since ([Character] QuestCatchUpRewards).
        lines.AddRange(Quests.QuestRewardCatchUp.GiveCatchUp(SessionActor.ActorRef, GetActiveGameObject(), _wizard));
        lines.AddRange(Events.GameEvents.GreetingFor(_wizard.AccountId));
        lines.AddRange(Imlight.CoreLib.Auth.AutoAccounts.GreetingFor(_wizard.AccountId));
        if (lines.Count == 0) {
            return;
        }

        var session = SessionActor.ActorRef;
        _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(3)).ContinueWith(_ => {
            foreach (var line in lines) {
                session.Tell(new EXTENDEDBASE_2_PROTOCOL.MSG_SERVERMESSAGE { Message = line, Modal = 0 });
            }
        });
    }

    // [Character] StartingCrowns: crowns every wizard starts with. RefillCrowns: crowns go back up to that
    // amount every time the wizard arrives somewhere.
    private static bool s_waitForCriticalObjects => ConfigurationManager.GetValue("Game Server.WaitForCriticalObjects", false);
    private static int s_startingCrowns => Math.Max(0, ConfigurationManager.GetValue("Character.StartingCrowns", 100_000_000));
    private static bool s_refillCrowns => ConfigurationManager.GetValue("Character.RefillCrowns", true);

    private void GiveCrowns() {
        // The crown shop, seamstress and packs spend the account's crowns, so that is the one balance. A wizard
        // from before kept their own; the larger of the two carries over.
        var account = _wizard.Account;
        var crowns = Math.Max(account?.Crowns ?? 0, _wizard.Crowns);
        if (!_wizard.StartingCrownsGiven || (s_refillCrowns && crowns < s_startingCrowns)) {
            crowns = Math.Max(crowns, s_startingCrowns);
        }

        if (account is not null && account.Crowns != crowns) {
            account.SetCrowns(crowns);
        }

        if (_wizard.Crowns != crowns || !_wizard.StartingCrownsGiven) {
            _wizard.SetCrowns(crowns);
        }

        if (CrownsMessage.Create(crowns) is { } crownsMsg) {
            SendToSocket(crownsMsg);
        }
    }

    // [Character] StartingPotions: every wizard has at least this many potion bottles. New bottles come full,
    // and potion vendors refill them.
    private static int s_startingPotions => Math.Clamp(ConfigurationManager.GetValue("Character.StartingPotions", 1), 0, 20);

    private void GiveStartingPotions() {
        // Plus a bottle for each finished quest that gives one: before the fix of 2026-10-28 no quest gave its bottle.
        var stats = _wizard.GameStats;
        var bottles = s_startingPotions + Quests.QuestRewardRepair.PotionSlotsFromQuests(_wizard);
        if (stats.m_potionMax < bottles) {
            var added = bottles - stats.m_potionMax;
            _wizard.UpdatePotions(Math.Min(bottles, stats.m_potionCharge + added), bottles);
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEPOTIONS {
            PotionMax = stats.m_potionMax,
            PotionCharge = stats.m_potionCharge,
        });
    }

    private (string ZoneName, string Location) GetReattachDestination(string zoneName, string location) {
        // A pending transfer saves the source zone until its attach succeeds, so the message names the truth.
        var pendingTransfer = QueryFallback(countTimeout: false);
        if (pendingTransfer is not null && pendingTransfer.Found) {
            Logger.Information("Session {SessionId} Reattach=1: transfer from {SourceZone} is pending, keeping destination {Zone}",
                Logger.Args(SessionActor.SessionID, pendingTransfer.FallbackZone, zoneName));

            return (zoneName, location);
        }

        if (string.IsNullOrEmpty(_wizard.Zone)) {
            Logger.Information("Session {SessionId} Reattach=1: no saved zone for {CharId}, keeping {Zone}",
                Logger.Args(SessionActor.SessionID, _wizard.CharId, zoneName));

            return (zoneName, location);
        }

        Logger.Information("Session {SessionId} Reattach=1: using saved zone {SavedZone} instead of {Zone}",
            Logger.Args(SessionActor.SessionID, _wizard.Zone, zoneName));

        return (_wizard.Zone, Util.GetCompactStringFromVector(_wizard.Location, _wizard.Orientation));
    }

    private void CloseStaleSession() {
        if (!TryGetOnlinePlayer(_wizard.CharId, out var onlinePlayer)
            || onlinePlayer.SessionId == SessionActor.SessionID) {
            return;
        }

        Logger.Information("Session {SessionId} Reattach=1: closing session {StaleSessionId} of {CharId}",
            Logger.Args(SessionActor.SessionID, onlinePlayer.SessionId, _wizard.CharId));

        SessionActor.ServerRef.Tell(new SERVER_100_PROTOCOL.MSG_KICKSESSION {
            SessionID = onlinePlayer.SessionId
        });
    }

    private void ValidateAttach(GAME_5_PROTOCOL.MSG_ATTACH message) {
        if (!ValidateLoginKey(message.LoginKey, message.UserID, message.CharID, out var account)) {
            SendToSocket(new GAME_5_PROTOCOL.MSG_ATTACHFAILED() {
                Error = 1,
                Rejected = 1,
            });

            throw new SessionFatalException(
                $"User [{message.UserID}] failed to validate login key: {message.LoginKey}.");
        }
        if (!GetWizardFromAccount(account, message.CharID, out var wizard)) {
            SendToSocket(new GAME_5_PROTOCOL.MSG_ATTACHFAILED() {
                Error = 1,
                NoDisconnect = 1, // @todo: find out what these error codes mean.
                Rejected = 1,
            });

            throw new SessionFatalException($"User [{message.UserID}] tried to attach with a character " +
                                            $"they did not have.");
        }

        // This is the first authentication action the user will send on the game server. Send messages to the
        // other services denoting both the account and character this SessionActor just logged into.
        SetAccountInternally(account);
        SetCharacterInternally(wizard);
    }

    private bool ValidateLoginKey(ByteString key, ulong userId, ulong charId, out Account account) {
        account = null;

        var msg = new SERVER_100_PROTOCOL.MSG_VALIDATESESSIONKEY() {
            Key = key,
            UserID = userId,
            CharID = charId,
            SessionActor = SessionActor
        };
        var rsp = AskServer<SERVER_100_PROTOCOL.MSG_VALIDATESESSIONKEYRSP>(msg);

        account = rsp.Account;

        return rsp.ErrorCode == 0;
    }

    private bool GetWizardFromAccount(Account account, ulong charId, out Wizard character) {
        var result = account.GetCharacter(charId);
        character = result;

        return result is not null;
    }

    private void SetAccountInternally(Account account) {
        TellOtherServices(new ACCOUNT_104_PROTOCOL.MSG_ACCOUNT() {
            Account = account
        });

        this._account = account;
    }

    private void SetCharacterInternally(Wizard character) {
        TellOtherServices(new CHARACTER_103_PROTOCOL.MSG_SETACTIVEWIZARD {
            Wizard = character
        });

        this._wizard = character;
    }

    private ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP InternalZoneTransfer(string zoneName, string location, ulong houseOwnerCharId = 0) {
        var (ownerCharId, isPrivate) = ZoneInstanceOwners.Resolve(_wizard.CharId, zoneName, houseOwnerCharId);
        // A copy loaded with a variant (such as the Ravenwood sigil's Malistaire room) is made again with it when the
        // server no longer has it, such as after a restart; it is always a private copy.
        var variant = houseOwnerCharId != 0 ? "" : ZoneVariants.ForAttach(_wizard.CharId, zoneName);
        var zoneMsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = zoneName,
            DestinationLocation = location,
            SendToClient = false,
            OwnerCharId = ownerCharId,
            IsPrivate = isPrivate || variant.Length > 0,
            Variant = variant,
        };

        return AskOtherService<ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP>(zoneMsg);
    }

    private ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP AddPlayerToZone(WizClientObject charObj, Wizard wizard) {
        var msg = new ZONE_102_PROTOCOL.MSG_ADDPLAYER {
            PlayerActor = SessionActor.ActorRef,
            PlayerObject = charObj,
            Wizard = wizard,
            ActualWizardName = wizard.PlayerNameBehavior.GetWizardName(),
        };

        return AskOtherService<ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP>(msg);
    }

#pragma warning disable CS1998 // Async method lacks 'await' operators and will run synchronously
    private async void AddPlayerToOnlineCollection(Wizard wizard,
#pragma warning restore CS1998 // Async method lacks 'await' operators and will run synchronously
                                                   string zoneName,
                                                   string zoneDisplayName,
                                                   string realmName,
                                                   IActorRef playerActor) {
        var onlinePlayerRef = new OnlinePlayer {
            SessionId = SessionActor.SessionID,
            AccountId = wizard.AccountId,
            CharacterId = wizard.CharId,
            CurrentZone = zoneName,
            CurrentRealm = realmName,
            ActorPath = playerActor.Path.ToString(),
            WizardName = wizard.PlayerNameBehavior?.GetWizardName(),
            Level = wizard.MagicSchoolBehavior?.Level ?? 0,
            School = wizard.MagicSchoolBehavior?.MagicSchool.ToString(),
        };

        OnlinePlayerCollection.AddOnlinePlayer(onlinePlayerRef);
    }

    private SERVER_100_PROTOCOL.MSG_SERVERINFO GetGameServer() {
        var msg = new SERVER_100_PROTOCOL.MSG_QUERYSERVER();

        return AskServer<SERVER_100_PROTOCOL.MSG_SERVERINFO>(msg);
    }

    protected override void PreStart() {
        Timers.StartSingleTimer(
            "attach-timeout",
            new SERVICE_101_PROTOCOL.MSG_ATTACH_TIMEOUT(),
            TimeSpan.FromSeconds(ATTACH_TIMEOUT_SECONDS)
        );

        base.PreStart();
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ATTACH_TIMEOUT))]
    private void ReceiveAttachTimeout(SERVICE_101_PROTOCOL.MSG_ATTACH_TIMEOUT _) {
        if (_attachReceived) {
            return;
        }

        Logger.Warning("Attach timeout for session {SessionId}: sessionValid={SessionValid}, elapsed={Elapsed}ms",
            Logger.Args(SessionActor.SessionID, SessionActor.SessionValid, _sessionAge.ElapsedMilliseconds));

        // Query the GameServer for fallback data registered by the old session.
        var rsp = QueryFallback(countTimeout: true);
        var hasFallback = rsp is not null && rsp.Found;
        var priorTimeouts = rsp?.PriorTimeouts ?? 0;

        var action = AttachTimeoutPolicy.Decide(SessionActor.SessionValid, priorTimeouts, hasFallback);
        Logger.Information("Session {SessionId} attach timeout decision: {Action}, priorTimeouts={PriorTimeouts}, hasFallback={HasFallback}",
            Logger.Args(SessionActor.SessionID, action, priorTimeouts, hasFallback));

        if (action == AttachTimeoutAction.Redirect) {
            Logger.Information("Session {SessionId} fallback found for {RemoteIp}, redirecting to zone {Zone}.",
                Logger.Args(SessionActor.SessionID, SessionActor.RemoteIp, rsp.FallbackZone));

            var transferIp = ClientAddress.For(SessionActor, rsp.GameServerIp);
            var serverTransfer = new GAME_5_PROTOCOL.MSG_SERVERTRANSFER {
                IP = transferIp,
                TCPPort = rsp.GameServerPort,
                UDPPort = rsp.GameServerPort,
                UserID = rsp.UserId,
                CharID = rsp.CharId,
                ZoneName = rsp.FallbackZone,
                ZoneID = rsp.FallbackZoneId,
                Location = rsp.FallbackLocation,
                Slot = 0,
                SessionSlot = 0,
                SessionID = 0,
                TargetPlayerID = rsp.CharId,
                TransitionID = 1,
                FallbackIP = transferIp,
                FallbackTCPPort = rsp.GameServerPort,
                FallbackUDPPort = rsp.GameServerPort,
                FallbackZone = rsp.FallbackZone,
                FallbackZoneID = rsp.FallbackZoneId
            };
            SendToSocket(serverTransfer);

            // Remove the fallback entry now that we've consumed it.
            SessionActor.ServerRef.Tell(new SERVICE_101_PROTOCOL.MSG_REMOVE_FALLBACK {
                RemoteIp = SessionActor.RemoteIp
            });

            return;
        }

        // The client resends its saved ATTACH on a new socket when this one closes after its handshake.
        Logger.Warning("Session {SessionId} closing after attach timeout for {RemoteIp}.",
            Logger.Args(SessionActor.SessionID, SessionActor.RemoteIp));
        CloseSession();
    }

    private SERVICE_101_PROTOCOL.MSG_QUERY_FALLBACK_RSP QueryFallback(bool countTimeout) {
        var query = new SERVICE_101_PROTOCOL.MSG_QUERY_FALLBACK {
            RemoteIp = SessionActor.RemoteIp,
            CountTimeout = countTimeout
        };

        return AskServer<SERVICE_101_PROTOCOL.MSG_QUERY_FALLBACK_RSP>(query);
    }

    private static CriticalObjectList GetCriticalObjects(List<GID> objectIDs) => new() { m_objList = objectIDs };

    /// <summary>
    /// Makes the level and the XP agree (Wizard.MatchLevelToExperience); levels gained this way bring their training
    /// points, as a level up would.
    /// </summary>
    private void RepairLevelAndExperience() {
        try {
            var (before, after) = _wizard.MatchLevelToExperience();
            if (after > before) {
                var points = LevelTrainingPoints.ForLevels(_wizard.MagicSchoolBehavior.MagicSchool, before, after);
                if (points > 0) {
                    _wizard.UpdateTrainingPoints(_wizard.MagicSchoolBehavior.TrainingPoints + points);
                }

                Logger.Information("Level repair: {0} had XP {1} past level {2}'s bar, now level {3} (+{4} training points).",
                    Logger.Args(_wizard.PlayerNameBehavior?.GetWizardName(), _wizard.MagicSchoolBehavior.ExperiencePoints,
                        before, after, points));
            }
        }
        catch (Exception exception) {
            Logger.Warning("Level repair failed for {0}: {1}", Logger.Args(_wizard.CharId, exception.Message));
        }
    }
}
