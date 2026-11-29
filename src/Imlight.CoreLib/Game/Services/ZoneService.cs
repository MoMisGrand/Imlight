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
 * ZONE SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages zone interactions, player transfers, and zone-specific 
 * mechanics within the game server session.
 * 
 * USAGE EXAMPLE:
 * Internal service handling complex zone transition, spawning, 
 * and player management processes.
 * 
 * NOTE:
 * - Home goes to the dorm, or to the equipped house when there is one; from inside any house but the dorm it goes to
 *   the dorm (HouseDeeds.ResolveEquippedHouse).
 * - A house teleport request the client does not answer within a few seconds is followed by a plain zone transfer
 *   request for the same house, so a visitor is not left on the loading screen.
 *
 * TODO:
 *
 * Created by: Jooty, Jeff
 * Version: KALI 1.0
 * Last Updated: 10/22/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing;
using Imlight.CoreLib.Game.Sigils;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Game.Effects;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class ZoneService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const int ZONE_REMOVAL_WAIT_TIME_IN_SECONDS = 8;
    private const int ZONE_HEAL_TICK_INTERVAL_IN_SECONDS = 5;
    private const float TELEPORT_EFFECTS_TIME = 2.0f;
    private const string ENTER_ZONE_EVENT_NAME = "EnterZone";
    private const string DIALOG_ENTRY_EVENT_COMPLETION = "ENTRY";

    // The official server sends MSG_SERVERTRANSFER about 400 ms after the ACK; saving the wizard adds about 50 ms.
    private const int ZoneTransferDelayMs = 350;

    private const string DeedZoneTimeoutKey = "deedzone-timeout";
    private const string HouseTeleportFallbackKey = "house-teleport-fallback";
    private static readonly TimeSpan HouseTeleportFallbackTime = TimeSpan.FromSeconds(8);
    private const string BackpackFullForHouseText = "Your backpack is full. Make room for your house deed and try again.";

    public IActorRef ZoneActor;

    private readonly TimeSpan _zoneRemovalWaitTime = TimeSpan.FromSeconds(ZONE_REMOVAL_WAIT_TIME_IN_SECONDS);
    private bool _randomBackflips
        => ConfigurationManager.Settings["April Fools.RandomBackFlips"].AsBool();
    private readonly ZoneTransferGate _transferGate = new();

    // How long other doors wait after the game says it must download the zone a door leads to (it then asks again).
    private static readonly TimeSpan PatchWaitForDoors = TimeSpan.FromSeconds(45);
    private DateTime _patchWaitUntil = DateTime.MinValue;
    private uint _currentDynamicZoneId;
    private bool _currentZoneIsInstance;

    // How far back along the path walked the login spot is put, so it is not on the sigil or in the door used.
    private const float SAFE_SPOT_STEP_BACK = 200f;
    private HouseEntry _pendingHouseEntry;
    // Where the wizard came into the instance zone they are in: the Dungeon Recall button brings them back there.
    private string _instanceArrival;

    private const string SIGIL_ENTER_TIMER_KEY = "sigilenter";
    private const float SIGIL_COUNTDOWN_SECONDS = 10.0f;
    private const float SIGIL_YAW_ERROR_COMPENSATION = 1.58f; // Gamebryo yaw compensation
    private ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY _activeSigilEntryValue;
    private ulong _countingId;

    // The sigil countdown this player is in, if any. Kept in s_countingDown by the player's game object too, so the
    // server's own wizards (Ultimus) hold still on the pad while it runs.
    private ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY _activeSigilEntry {
        get => _activeSigilEntryValue;
        set {
            _activeSigilEntryValue = value;
            if (value is null) {
                if (_countingId != 0) {
                    s_countingDown.TryRemove(_countingId, out _);
                    _countingId = 0;
                }
            }
            else if (GetActiveGameObject()?.m_globalID.Full is { } id and not 0) {
                _countingId = id;
                s_countingDown[id] = DateTime.UtcNow;
            }
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, DateTime> s_countingDown = new();

    /// <summary>Whether the player with this game object is counting down on a sigil now (at most two minutes).</summary>
    internal static bool IsCountingDown(ulong globalId)
        => s_countingDown.TryGetValue(globalId, out var since) && DateTime.UtcNow - since < TimeSpan.FromMinutes(2);
    private DateTime _sigilEntryStarted;
    // After the countdown starts the player is moved onto the pad; their position may lag behind for a moment.
    // Moves while the player is being put on their circle are not theirs; after that any move stops the
    // countdown.
    private static readonly TimeSpan SIGIL_SETTLE_TIME = TimeSpan.FromSeconds(2.5);
    private const float SIGIL_MOVE_TOLERANCE = 10.0f;
    private DateTime _sigilSettleUntil;
    private Imcodec.Math.Vector3 _sigilAnchor;

    private readonly CoreObjectSerializer _effectSerializer = new(
        behaviors: SerializerFlags.None
    );
    private readonly CoreObjectSerializer _zoneObjectSerializer = new(
        versionable: false,
        behaviors: SerializerFlags.None
    );

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new ZoneService(parentActor));

    protected override void OnPreDispose() {
        var gameObj = GetActiveGameObject();
        if (gameObj is null) {
            base.OnPreDispose();
            return;
        }

        var globalId = gameObj.m_globalID;

        // If the zone reference is not null, we'll tell the zone to remove the player.
        // Logging out inside a dungeon gives the Dungeon Recall button at the next login, as in the live game.
        try {
            OfferDungeonRecall(null, null);
        }
        catch (Exception ex) {
            Logger.Error("Session {0}: the Dungeon Recall at logout failed: {1}", Logger.Args(SessionActor.SessionID, ex.Message));
        }

        ZoneActor?.Tell(new ZONE_102_PROTOCOL.MSG_REMOVEPLAYER() {
            PlayerActor = SessionActor.ActorRef,
            GlobalId = globalId,
            MobileId = gameObj.m_nMobileID,
        });
        ZoneActor = null;

        // Remove the player from the online player collection.
        OnlinePlayerCollection.RemoveOnlinePlayer(SessionActor.SessionID);

        Timers.Cancel("sync-crowns");

        base.OnPreDispose();
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE))]
    private void ReceivePostAttach(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE message) {
        // Send immediate effects.
        var wizard = GetActiveWizard();
        var timeHomeLastClicked = DateTimeOffset.FromUnixTimeSeconds(wizard.TimeHomeLastClicked);
        var timeDifference = DateTimeOffset.UtcNow.Subtract(timeHomeLastClicked);

        if (timeDifference.TotalSeconds < 30) {
            SendCantGoHomeEffect(timeHomeLastClicked);
        }

        var postEventMsg = new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = ENTER_ZONE_EVENT_NAME,
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject()
        };
        ZoneActor.Tell(postEventMsg);

        // The HUD starts empty in every zone, so a Dungeon Recall the wizard has is shown again.
        _instanceArrival = _currentZoneIsInstance
            ? Util.GetCompactStringFromVector(wizard.Location, wizard.Orientation)
            : null;
        DungeonRecall.OnAttach(SessionActor.ActorRef, wizard.CharId);

        // Logged in inside a zone the On and Off tab turned off: off to the Commons (never turned off), so nobody is stuck.
        if (Imlight.CoreLib.Game.World.TurnedOff.IsZoneOff(wizard.Zone) && !Timers.IsTimerActive("zonetransfer")) {
            Logger.Information("{0} logged in inside {1}, which is turned off; sending them to the Commons.",
                Logger.Args(wizard.CharId, wizard.Zone));
            InformGameClient(Imlight.CoreLib.Game.World.TurnedOff.ZONE_OFF_MESSAGE + " You are going to the Commons.", true);
            SendTeleportEffects();
            Timers.StartSingleTimer("zonetransfer", new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                DestinationZone = Imlight.CoreLib.Game.World.TurnedOff.ALWAYS_ON_ZONE,
                DestinationLocation = "Start",
                SendToClient = true,
                OwnerCharId = wizard.CharId,
            }, TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME));
        }

        // Sync crowns. Send an immediate sync, then periodic sync so that whenever the
        // character stats page or Crown Shop is opened, the crowns display correctly.
        var crownMsg = new WIZARD_12_PROTOCOL.MSG_CROWNBALANCE {
            Failure = 0,
            TotalCrowns = wizard.Account.Crowns,
            CharacterID = wizard.CharId,
            CacheBalanceForCSSegmentation = 1
        };
        SendToSocket(crownMsg);
        Timers.StartPeriodicTimer("sync-crowns", crownMsg, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));

        return;
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_CROWNBALANCE))]
    private void ReceiveCrownBalanceTimer(WIZARD_12_PROTOCOL.MSG_CROWNBALANCE message) {
        var wizard = GetActiveWizard();
        if (wizard != null) {
            message.TotalCrowns = wizard.Account.Crowns;
            message.CharacterID = wizard.CharId;
            SendToSocket(message);
        }
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_POSTZONEEVENTFROMCLIENT))]
    private void ReceivePostZoneEventFromClient(GAME_5_PROTOCOL.MSG_POSTZONEEVENTFROMCLIENT message) {
        // An event the client's own scripting posts (e.g. the end of a cutscene): quest goals that list it
        // in their generic events complete for every player in the zone.
        if (string.IsNullOrEmpty(message.EventName) || ZoneActor is null) {
            return;
        }

        ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Messages = [new ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS { EventName = message.EventName }],
            Targets = ZoneBroadcastTarget.Players,
        });

        // The zone's scripts wait for it too, as "CLIENTEVENT.<event>" (the Temple of Light's "CLIENTEVENT.EVENT-CineDone"
        // brings Bat out after its scene); it only ever reached the quests.
        string clientEvent = message.EventName;
        ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = clientEvent.StartsWith("CLIENTEVENT.", StringComparison.OrdinalIgnoreCase) ? clientEvent : "CLIENTEVENT." + clientEvent,
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject(),
        });
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG))]
    private void ReceiveCompleteDialog(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG message) {
        // A dialog entry with an m_dialogEvent is reported as CompletionType "ENTRY" when the client reaches
        // it. Live posts that event to the zone, where triggers act on it (e.g. Bartleby's mouth opening).
        string completionType = message.CompletionType;
        string entryEvent = message.EntryEvent;
        if (!string.Equals(completionType, DIALOG_ENTRY_EVENT_COMPLETION, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(entryEvent) || ZoneActor is null) {
            return;
        }

        ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = entryEvent,
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject()
        });
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONETRANSFER))]
    private void ReceiveZoneTransferRequest(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message)
        => RequestZoneTransfer(message);

    /// <summary>
    /// Starts a transfer. Returns the game world's answer, or null when the transfer was not asked for (a transfer
    /// already queued, or a house that cannot be entered).
    /// </summary>
    private ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP RequestZoneTransfer(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        if (_transferGate.IsQueued) {
            return null;
        }

        // While the game downloads the place a door leads to, the player still stands where door volumes overlap. Jade
        // Palace's Water Dojo door (the early MooShu quest) sits partly inside the gate to Shoshun Village, so the gate took
        // the player away while the dojo loaded and they ended up in the wrong zone. A second door waits until the first
        // one's download is done; commands and anything else still go through.
        if (message.ByZoneDoor && _transferGate.State == ZoneTransferState.Nacked && DateTime.UtcNow < _patchWaitUntil
            && GetActiveWizard() is { QueuedZoneName: { Length: > 0 } waiting }
            && !string.Equals(waiting, message.DestinationZone, StringComparison.OrdinalIgnoreCase)) {
            Logger.Information("Session {0}: a door to {1} waits; the game is still loading {2} for the door before it.",
                Logger.Args(SessionActor.SessionID, message.DestinationZone ?? "(none)", waiting));

            return null;
        }

        // A dungeon's way out that names no destination goes back to the last spot outside any instance. So does the
        // exit of a room that is not an instance (Arcanum's Hall of Shadow, whose exit the game renamed since SpiralDB's
        // capture, kept the player in), as long as that spot is in another zone.
        if (message.LeaveInstance && string.IsNullOrEmpty(message.DestinationZone)) {
            var leaving = GetActiveWizard();
            if (leaving is null || string.IsNullOrEmpty(leaving.SafeZone)
                || !_currentZoneIsInstance && string.Equals(leaving.SafeZone, leaving.Zone, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(leaving.SafeLocation) || HouseZoneIndex.IsHouseZone(leaving.SafeZone)) {
                Logger.Warning("Session {0}: a way out of {1} names no destination and there is no spot outside to go back to.",
                    Logger.Args(SessionActor.SessionID, leaving?.Zone));

                return null;
            }

            Logger.Information("Session {0}: the way out of {1} names no destination; going back to {2}.",
                Logger.Args(SessionActor.SessionID, leaving.Zone, leaving.SafeZone));
            message.DestinationZone = leaving.SafeZone;
            message.DestinationLocation = leaving.SafeLocation;
            message.OwnerCharId = leaving.CharId;
        }

        // A way into another zone that names no spot of it (nothing, "Start", or a name the zone does not have) lands at
        // the zone's spot named after the place the player leaves, when it has one: leaving the Princess's Hovel lands at
        // Yakhal Mountain's From_PrincessHovel, not the mountain's start (MR-YAKH-MAIN-005).
        if (!message.LeaveInstance && GetActiveWizard()?.Zone is { Length: > 0 } fromZone
            && !string.IsNullOrEmpty(message.DestinationZone) && !HouseZoneIndex.IsHouseZone(message.DestinationZone)) {
            var named = message.DestinationLocation?.ToString() ?? "";
            var isSpot = named.Length > 0 && !string.Equals(named, "Start", StringComparison.OrdinalIgnoreCase)
                && (named.Contains(',') || ArrivalSpots.Locations(message.DestinationZone).Contains(named, StringComparer.OrdinalIgnoreCase));
            if (!isSpot && ArrivalSpots.ComingFrom(message.DestinationZone, fromZone) is { } arrival) {
                Logger.Information("Session {0}: the way from {1} into {2} names {3}; arriving at {4}, the spot for coming from there.",
                    Logger.Args(SessionActor.SessionID, fromZone, message.DestinationZone, named.Length > 0 ? named : "no spot", arrival));
                message.DestinationLocation = arrival;
            }
        }

        // A zone (or world) the On and Off tab turned off (TurnedOff) cannot be gone into: the player is told and stays put.
        // A move inside the zone they are in is still fine.
        if (message.SendToClient && Imlight.CoreLib.Game.World.TurnedOff.IsZoneOff(message.DestinationZone)
            && !string.Equals(message.DestinationZone, GetActiveWizard()?.Zone, StringComparison.OrdinalIgnoreCase)) {
            Logger.Information("Session {0}: {1} is turned off; the transfer there was refused.",
                Logger.Args(SessionActor.SessionID, message.DestinationZone));
            InformGameClient(Imlight.CoreLib.Game.World.TurnedOff.ZONE_OFF_MESSAGE, true);

            return null;
        }

        // A trigger or a script that teleports into a house zone names no lot, so the player's own house in that zone is used.
        if (message.SendToClient && message.HouseEntry is null && HouseZoneIndex.IsHouseZone(message.DestinationZone)
            && !TryUseOwnHouse(message)) {
            return null;
        }

        // The client loads a house zone from the entry, so every way into a house has to bring one for that zone.
        if (message.SendToClient && !IsValidHouseTransfer(message)) {
            Logger.Warning("Session {SessionId} refused a transfer to {Zone}: the house entry {Entry} does not fit.",
                Logger.Args(SessionActor.SessionID, message.DestinationZone, message.HouseEntry?.Zone));
            InformGameClient("You cannot travel to that house.", true);

            return null;
        }

        // A player who went into a dungeon with a team is in the copy of the player who started it. Walking on to the
        // dungeon's next room keeps them in that copy, so the team stays together (each player went to a copy of their
        // own before, because the room's door names no owner).
        var teamOwner = TeamDungeonOwner(message);
        if (teamOwner != 0) {
            message.OwnerCharId = teamOwner;
        }

        // Sending the server transfer request to the server will allocate and load the zone.
        var zoneDetails = AskServer<ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP>(message);
        if (teamOwner != 0 && zoneDetails.ErrorCode == 0) {
            var wizard = GetActiveWizard();
            if (zoneDetails.IsInstance) {
                ZoneInstanceOwners.Assign(wizard.CharId, message.DestinationZone, teamOwner);
                Logger.Information("Session {0}: {1} goes on to {2} in the dungeon copy of {3}.",
                    Logger.Args(SessionActor.SessionID, wizard.CharId, message.DestinationZone, teamOwner));
            }
            else {
                ZoneInstanceOwners.Clear(wizard.CharId, message.DestinationZone);
            }
        }

        if (message.SendToClient && zoneDetails.ErrorCode == 0) {
            // Check if the destination zone is the same as the current zone. If so, just teleport the player.
            var wizard = GetActiveWizard();
            if (!message.ForceReload && message.DestinationZone == wizard.Zone && message.HouseLotGid == wizard.AttachedLotGid) {
                // A move within the zone goes by coordinates, so a named spot is looked up in the zone first. "TalkToAeriel"
                // (EM-AERI-J-MAIN-011's incantation) and the fort's "Upstairs" read as 0,0,0 and put the wizard at the
                // middle of the map or its start.
                if (!LooksLikeCoordinates(message.DestinationLocation)) {
                    if (NamedSpotOf(message.DestinationZone, message.DestinationLocation) is not { } spotCoords) {
                        Logger.Warning("Session {0}: a move within {1} names the spot {2}, which the zone does not have; the wizard stays.",
                            Logger.Args(SessionActor.SessionID, message.DestinationZone, message.DestinationLocation));
                        return zoneDetails;
                    }

                    message.DestinationLocation = spotCoords;
                }

                // The zone set a place (mobile id) aside for a wizard arriving; one moving within it keeps their own, so the
                // spare is given back. Every touch of a street teleporter used to keep one for good.
                if (zoneDetails.MobileId != 0 && zoneDetails.MobileId != GetActiveGameObject()?.m_nMobileID) {
                    zoneDetails.ZoneActorRef?.Tell(new ZONE_102_PROTOCOL.MSG_RELEASEMOBILEID { MobileId = zoneDetails.MobileId });
                }

                // A teleporter within the area (Triton Avenue's "To Lower Triton", the Kraken isle's way over) waits a moment
                // with its sparkle before it sends the wizard, as in the game. It sent them the instant they touched it, so
                // whoever landed beside the way back was sent straight back, over and over. While one is on its way, touching
                // another does nothing.
                var delay = TeleporterDelaySeconds;
                // Just sent by a teleporter: the one they land on (often the way back) does nothing for a few seconds, and
                // as they are already standing in it, it only works again once they walk off and back on.
                if (message.ByZoneDoor && DateTime.UtcNow < _doorCooldownUntil) {
                    Logger.Debug("Session {0}: a teleporter was touched {1:0.0} s before the cool down after the last one ended; ignored.",
                        Logger.Args(SessionActor.SessionID, (_doorCooldownUntil - DateTime.UtcNow).TotalSeconds));

                    return zoneDetails;
                }

                // Still standing where the last teleporter put them (the pad of the way back): its edge can fire again
                // while they stand there, which sent Niduus back after the cool down (log 2026-11-12 23:42:48). Only once
                // they have walked off it does a teleporter there work again.
                if (message.ByZoneDoor && _doorLanding is not null) {
                    Logger.Debug("Session {0}: a teleporter was touched before the wizard walked off the spot the last one put them; ignored.",
                        Logger.Args(SessionActor.SessionID));

                    return zoneDetails;
                }

                if (message.ByZoneDoor) {
                    _doorCooldownUntil = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(0, delay) + TeleporterCooldownSeconds);
                    var lands = Util.GetVectorFromCompactString(message.DestinationLocation ?? "");
                    _doorLanding = lands.X != 0 || lands.Y != 0 ? (lands.X, lands.Y) : null;
                }

                if (message.ByZoneDoor && delay > 0) {
                    if (Timers.IsTimerActive(IN_AREA_TELEPORT)) {
                        return zoneDetails;
                    }

                    SendTeleportEffects();
                    Timers.StartSingleTimer(IN_AREA_TELEPORT, new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                        DestinationZone = message.DestinationZone,
                        DestinationLocation = message.DestinationLocation,
                        SendToClient = true,
                        OwnerCharId = message.OwnerCharId,
                    }, TimeSpan.FromSeconds(delay));

                    return zoneDetails;
                }

                DoTeleport(message.DestinationLocation);

                return zoneDetails;
            }

            try {
                OfferDungeonRecall(message, zoneDetails);
                DungeonRecall.SetInDungeon(wizard.CharId, EntersDungeon(message, zoneDetails));
            }
            catch (Exception ex) {
                Logger.Error("Session {0}: the Dungeon Recall failed: {1}", Logger.Args(SessionActor.SessionID, ex.Message));
            }

            ReadyClientForZoneTransfer(message);
        }
        else if (zoneDetails.ErrorCode != 0) {
            // The server has returned an error code. This means the zone transfer failed.
            InformGameClient("Failed to transfer to zone: " + zoneDetails.ErrorMessage, true);
        }
        else {
            // If we're not sending this message to the client, it means the zone is being loaded
            // for MSG_ATTACH. In which case, the client is already prepared for the zone transfer.
            SetZone(zoneDetails.ZoneActorRef);
            _currentDynamicZoneId = zoneDetails.DynamicZoneId;
            // A login outside any instance is not in a dungeon; a reattach into one stays as it was.
            if (!zoneDetails.IsInstance && GetActiveWizard() is { } attaching) {
                DungeonRecall.SetInDungeon(attaching.CharId, false);
            }
            _currentZoneIsInstance = zoneDetails.IsInstance;
        }

        Sender.Tell(zoneDetails);

        return zoneDetails;
    }

    /// <summary>
    /// Leaving a dungeon by anything but its own doors (fleeing, losing a battle, the Commons or Home button, a world gate,
    /// logging out) gives the Dungeon Recall button back into the same copy, as in the live game (DungeonRecall).
    /// </summary>
    /// <param name="message">The transfer out, or null when the wizard logs out.</param>
    /// <param name="zoneDetails">Where the transfer goes, or null when the wizard logs out.</param>
    private void OfferDungeonRecall(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message, ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP zoneDetails) {
        var wizard = GetActiveWizard();
        if (!_currentZoneIsInstance || wizard is null || string.IsNullOrEmpty(wizard.Zone) || !DungeonRecall.Enabled
            || !DungeonRecall.IsInDungeon(wizard.CharId) || message is { ByZoneDoor: true } or { LeaveInstance: true } || wizard.AttachedLotGid != 0
            || HouseZoneIndex.IsHouseZone(wizard.Zone) || Imlight.CoreLib.Game.Events.Deckathalon.IsFloorZone(wizard.Zone)) {
            return;
        }

        var owner = ZoneInstanceOwners.TryGetOwner(wizard.CharId, wizard.Zone, out var assigned) ? assigned : wizard.CharId;
        if (Imlight.CoreLib.Game.PvP.PvPRegistry.IsMatchInstanceOwner(owner)) {
            return;
        }

        // Going on into another room of the same copy (the button itself, a sigil back in) is not leaving it.
        if (zoneDetails is { IsInstance: true } && message.OwnerCharId == owner && message.HouseEntry is null
            && !HouseZoneIndex.IsHouseZone(message.DestinationZone)) {
            return;
        }

        DungeonRecall.Offer(message is null ? null : SessionActor.ActorRef, wizard.CharId, owner, wizard.Zone,
            _instanceArrival, wizard.ZoneDisplayName, QuestStillHere(wizard, wizard.Zone));
    }

    /// <summary>
    /// Whether the wizard still has a quest to do in this dungeon: one of its own quests, or a step of a quest that is in
    /// it. Then leaving it gives the recall even after a boss in it was beaten.
    /// </summary>
    private static bool QuestStillHere(Wizard wizard, string zone) {
        try {
            var own = DungeonQuestIndex.GetQuestsForZones([zone]).Select(q => (string) q.m_questName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var quest in wizard.QuestBehavior?.CurrentQuestInstances ?? []) {
                if (quest is null) {
                    continue;
                }

                if (own.Contains(quest.QuestName)) {
                    return true;
                }

                var template = QuestTemplateCollection.GetQuestByName(quest.QuestName);
                foreach (var goal in template?.m_goals ?? []) {
                    if (goal is not null && quest.IsGoalActive(goal.m_goalName)
                        && Imlight.CoreLib.Game.Tools.OverlayQuestTracker.StepZone(goal) is { Length: > 0 } stepZone
                        && (Imlight.CoreLib.Game.Tools.OverlayQuestTracker.SameZone(stepZone, zone)
                            || Imlight.CoreLib.Game.Tools.OverlayQuestTracker.SameZone(zone, stepZone))) {
                        return true;
                    }
                }
            }
        }
        catch (Exception e) {
            Logger.Debug("Dungeon Recall: could not read the quests of {0}: {1}", Logger.Args(wizard.CharId, e.Message));
        }

        return false;
    }

    /// <summary>
    /// Whether a transfer goes into a dungeon, raid or private copy, which is what Dungeon Recall is for. A private
    /// transfer into an instance is one (a sigil, a raid gate, the button, [Instance] PrivateZones); a door or teleport
    /// into an instance is one only when it leads on from one (the dungeon's next room). Anything else that loads as an
    /// instance, such as a shop or house interior in the open world, is not.
    /// </summary>
    private bool EntersDungeon(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message, ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP zoneDetails) {
        var wizard = GetActiveWizard();
        if (!zoneDetails.IsInstance || message.HouseEntry is not null || HouseZoneIndex.IsHouseZone(message.DestinationZone)
            || Imlight.CoreLib.Game.Events.Deckathalon.IsFloorZone(message.DestinationZone)
            || Imlight.CoreLib.Game.PvP.PvPRegistry.IsMatchInstanceOwner(message.OwnerCharId)) {
            return false;
        }

        return message.IsPrivate || (_currentZoneIsInstance && DungeonRecall.IsInDungeon(wizard.CharId));
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_RESUMEINSTANCETELEPORTPLAYER))]
    private void ReceiveResumeInstance(WIZARD2_53_PROTOCOL.MSG_RESUMEINSTANCETELEPORTPLAYER message) {
        // The Dungeon Recall button: back into the copy of the dungeon the wizard left, where they came into that room.
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        if (!DungeonRecall.TryGet(wizard.CharId, out var ticket)) {
            Logger.Information("Session {0}: {1} pressed Dungeon Recall, but that dungeon is gone.",
                Logger.Args(SessionActor.SessionID, wizard.CharId));
            InformGameClient("That dungeon has closed.", true);
            SendToSocket(new WIZARD2_53_PROTOCOL.MSG_CLEARRESUMEINSTANCE());

            return;
        }

        if (wizard.IsInDuel) {
            InformGameClient("You cannot use Dungeon Recall during a battle.", true);

            return;
        }

        Logger.Information("Session {0}: {1} uses Dungeon Recall back to {2} (copy of {3}).",
            Logger.Args(SessionActor.SessionID, wizard.CharId, ticket.Zone, ticket.OwnerCharId));

        // The attach after the transfer has to land in the same copy (ZoneInstanceOwners), as a sigil team's does.
        if (ticket.OwnerCharId != wizard.CharId) {
            ZoneInstanceOwners.Assign(wizard.CharId, ticket.Zone, ticket.OwnerCharId);
        }
        else {
            ZoneInstanceOwners.Clear(wizard.CharId, ticket.Zone);
        }

        SendTeleportEffects();
        Timers.StartSingleTimer("zonetransfer", new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = ticket.Zone,
            DestinationLocation = ticket.Location,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = ticket.OwnerCharId,
        }, TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME));
    }

    // The owner of the dungeon copy the player is in, when it is a teammate's and the transfer is an ordinary one out of
    // it (a door or teleport of the room, which names the player as owner); 0 otherwise.
    private ulong TeamDungeonOwner(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        if (!message.SendToClient || message.IsPrivate || message.HouseEntry is not null || !_currentZoneIsInstance) {
            return 0;
        }

        var wizard = GetActiveWizard();
        if (wizard is null || message.OwnerCharId != wizard.CharId || HouseZoneIndex.IsHouseZone(wizard.Zone)
            || !ZoneInstanceOwners.TryGetOwner(wizard.CharId, wizard.Zone, out var owner) || owner == wizard.CharId) {
            return 0;
        }

        return owner;
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_ZONETRANSFERACK))]
    private void ReceiveZoneTransferAck(GAME_5_PROTOCOL.MSG_ZONETRANSFERACK message) {
        // The client has accepted the zone transfer. We can now send the server transfer message.
        var previous = _transferGate.State;
        var accepted = _transferGate.TryAck();
        LogTransferStep("ZONETRANSFERACK received", previous, accepted);
        if (accepted) {
            // The answer to a house teleport's fallback request: the house handshake is over.
            if (_pendingHouseEntry is not null) {
                Timers.Cancel(DeedZoneTimeoutKey);
                Timers.Cancel(HouseTeleportFallbackKey);
                _pendingHouseEntry = null;
            }

            DoZoneTransfer();
        }
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_ZONETRANSFERNACK))]
    private void ReceiveZoneTransferNack(GAME_5_PROTOCOL.MSG_ZONETRANSFERNACK message) {
        // The client has denied the zone transfer.
        Logger.Debug("Client was not OK with zone transfer!");
        var previous = _transferGate.State;
        var accepted = _transferGate.TryNack();
        LogTransferStep("ZONETRANSFERNACK received", previous, accepted);
        if (accepted && _pendingHouseEntry is not null) {
            Timers.Cancel(DeedZoneTimeoutKey);
            Timers.Cancel(HouseTeleportFallbackKey);
            _pendingHouseEntry = null;
            GetActiveWizard().QueuedLotGid = 0;
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY))]
    private void ReceiveStartSigilEntry(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY message) {
        if (message.ContinueCountdown && _activeSigilEntry is not null && !_transferGate.IsQueued) {
            // Same countdown, new destination (the partner stepped off, so this player goes alone when it ends).
            Logger.Information("{0}: the countdown goes on with a new destination (instance owner {1}).",
                Logger.Args(SigilLogName(message), message.InstanceOwnerCharId));
            _activeSigilEntry.InstanceOwnerCharId = message.InstanceOwnerCharId;
            _activeSigilEntry.KeepInstance = message.KeepInstance;
            _activeSigilEntry.OnFailed = message.OnFailed ?? _activeSigilEntry.OnFailed;

            return;
        }

        // A player already counting down stays where they stand when the countdown restarts.
        var restarted = false;
        if (message.Restart && _activeSigilEntry is not null && !_transferGate.IsQueued) {
            // No timer end on screen: the new start below restarts the countdown the player already sees.
            Logger.Information("{0}: countdown restarted for the pair.", Logger.Args(SigilLogName(message)));
            Timers.Cancel(SIGIL_ENTER_TIMER_KEY);
            _activeSigilEntry = null;
            restarted = true;
        }

        if (_transferGate.IsQueued || _activeSigilEntry is not null) {
            Logger.Information("{0}: a countdown or transfer is already running; '{1}' ignored.",
                Logger.Args(SigilLogName(message), message.DestinationZone));
            TellSigilFailed(message, CHARACTER_103_PROTOCOL.HatchTripFailure.Busy, "a countdown or transfer is already running");

            return;
        }

        if (string.IsNullOrEmpty(message.DestinationZone)) {
            TellSigilFailed(message, CHARACTER_103_PROTOCOL.HatchTripFailure.TransferFailed, "no destination");

            return;
        }

        // Force a dismount.
        SessionActor.ActorRef.Tell(
            new ZONE_102_PROTOCOL.MSG_ENFORCEINTERIORMOUNT { Force = true }
        );

        _activeSigilEntry = message;
        _sigilEntryStarted = DateTime.UtcNow;
        var countdown = message.CountdownSeconds > 0 ? message.CountdownSeconds : SIGIL_COUNTDOWN_SECONDS;

        if (!message.NoSigil && !restarted && (!message.NoSnap || message.SnapToCentre)) {
            SnapPlayerToSigilFace(message);
        }

        if (!restarted) {
            _sigilSettleUntil = DateTime.UtcNow + SIGIL_SETTLE_TIME;
            _sigilAnchor = GetActiveGameObject()?.m_location ?? default;
        }

        if (!message.NoSigil && !message.NoTimerBroadcast) {
            SendSigilTimer(new WIZARD_12_PROTOCOL.MSG_MINIGAMETIMERSTART {
                Time = countdown,
                SigilGID = message.SigilGID,
                Teleport = 0,
            });
        }

        Timers.StartSingleTimer(
            SIGIL_ENTER_TIMER_KEY,
            new ZONE_102_PROTOCOL.MSG_SIGILENTER(),
            TimeSpan.FromSeconds(countdown));

        Logger.Information("{0} countdown started -> '{1}' (instance owner {2}, face {3})",
            Logger.Args(SigilLogName(message), message.DestinationZone, message.InstanceOwnerCharId, message.FaceSlot));
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SIGILENTER))]
    private void ReceiveSigilEnter(ZONE_102_PROTOCOL.MSG_SIGILENTER message) {
        if (_activeSigilEntry is null) {
            return;
        }

        var wizard = GetActiveWizard();
        var gameObj = GetActiveGameObject();
        if (wizard is null || gameObj is null) {
            return;
        }

        // If the player walked off the pad during the countdown and the client's walk-off cancel never
        // arrived, drop the transfer instead of yanking them from across the street.
        if (IsOffSigilPad(wizard, _activeSigilEntry)) {
            CancelSigilCountdown();

            return;
        }

        var entry = _activeSigilEntry;
        _activeSigilEntry = null;

        // A pair shares the instance of the first player (InstanceOwnerCharId); only that player rebuilds it.
        var owner = entry.InstanceOwnerCharId != 0 ? entry.InstanceOwnerCharId : wizard.CharId;
        Logger.Information("{0}: entering instance '{1}' (player {2}, owner {3}, fresh {4})",
            Logger.Args(SigilLogName(entry), entry.DestinationZone, wizard.CharId, owner, !entry.KeepInstance));

        // The game attaches again once it is in the zone, and the attach must land in the same copy: the owner's for a
        // player who went with a dungeon sigil's team, their own otherwise. The hatching trips keep their own record.
        if (entry.OnFailed is not CHARACTER_103_PROTOCOL.MSG_HATCHTRIPFAILED) {
            if (owner != wizard.CharId) {
                ZoneInstanceOwners.Assign(wizard.CharId, entry.DestinationZone, owner);
            }
            else {
                ZoneInstanceOwners.Clear(wizard.CharId, entry.DestinationZone);
            }
        }

        var tpMsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.DestinationZone,
            DestinationLocation = entry.DestinationLoc,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = owner,
            ResetInstance = !entry.KeepInstance,
            JoiningTeam = owner != wizard.CharId,
            Variant = entry.Variant,
        };
        ZoneVariants.Remember(wizard.CharId, entry.DestinationZone, entry.Variant);

        SendTeleportEffects();
        ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP answer;
        try {
            answer = RequestZoneTransfer(tpMsg);
            // A pet hatching trip is a private copy, but not a dungeon: leaving it gives no Dungeon Recall.
            if (entry.OnFailed is CHARACTER_103_PROTOCOL.MSG_HATCHTRIPFAILED) {
                DungeonRecall.SetInDungeon(wizard.CharId, false);
            }
        }
        catch (Exception ex) {
            Logger.Error("{0}: asking for '{1}' failed. {2}", Logger.Args(SigilLogName(entry), entry.DestinationZone, ex));
            answer = null;
        }

        if (answer is null || answer.ErrorCode != 0) {
            Logger.Warning("{0}: the transfer to '{1}' did not go through ({2}).",
                Logger.Args(SigilLogName(entry), entry.DestinationZone, answer is null ? "not started" : answer.ErrorMessage ?? answer.ErrorCode.ToString()));
            TellSigilFailed(entry, CHARACTER_103_PROTOCOL.HatchTripFailure.TransferFailed,
                answer is null ? "the transfer was not started" : $"error {answer.ErrorCode} {answer.ErrorMessage}");
        }
    }

    /// <summary>
    /// The countdown is drawn by the pad itself and counts down in each game on its own, so everyone in the zone is
    /// told, not only the player on it.
    /// </summary>
    private void SendSigilTimer(Imcodec.MessageLayer.IMessage timerMessage) {
        if (ZoneActor is null) {
            SendToSocket(timerMessage);

            return;
        }

        ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = timerMessage,
            Selfless = false,
            Targets = ZoneBroadcastTarget.Players,
        });
    }

    private static string SigilLogName(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry)
        => string.IsNullOrEmpty(entry?.LogName) ? "Dungeon sigil" : entry.LogName;

    private void TellSigilFailed(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry, CHARACTER_103_PROTOCOL.HatchTripFailure failure, string detail) {
        if (entry?.OnFailed is CHARACTER_103_PROTOCOL.MSG_HATCHTRIPFAILED hatch) {
            hatch.Failure = failure;
            hatch.Detail = detail;
        }

        if (entry?.OnFailed is not null) {
            TellOtherServices(entry.OnFailed);
        }
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_LEAVESIGILTIMERWAITING))]
    private void ReceiveLeaveSigilTimerWaiting(WIZARD_12_PROTOCOL.MSG_LEAVESIGILTIMERWAITING message) {
        if (_activeSigilEntry is null) {
            return;
        }

        // The small hatchery pads are not sigils the game counts the player as standing on, so it sends this the
        // moment the countdown starts; the distance check at the end of the countdown stands in. The hatchery pads
        // too: with two players on a duo pad the game sent this a few seconds into the countdown although both stood
        // still. The distance check at the end of the countdown stands in.
        if (_activeSigilEntry.NoSnap || _activeSigilEntry.OnFailed is CHARACTER_103_PROTOCOL.MSG_HATCHTRIPFAILED) {
            Logger.Information("{0}: the game says the player left the pad; ignored for this pad.", Logger.Args(SigilLogName(_activeSigilEntry)));

            return;
        }

        Logger.Information("Client left the dungeon sigil pad — cancelling countdown.");
        CancelSigilCountdown();
    }


    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PATCHINGBLOCKED))]
    private void ReceivePatchingBlocked(WIZARD_12_PROTOCOL.MSG_PATCHINGBLOCKED message) {
        var previous = _transferGate.State;
        var accepted = _transferGate.TryNack();
        if (accepted) {
            _patchWaitUntil = DateTime.UtcNow + PatchWaitForDoors;
        }
        LogTransferStep("PATCHINGBLOCKED received", previous, accepted);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_RETRYTELEPORT))]
    private void ReceiveRetryTeleport(GAME_5_PROTOCOL.MSG_RETRYTELEPORT message) {
        var previous = _transferGate.State;
        var accepted = _transferGate.TryRetry();
        LogTransferStep("RETRYTELEPORT received", previous, accepted);
        if (accepted) {
            DoZoneTransfer();
        }
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_ZONEHOP))]
    private void ReceiveZoneHop(WIZARD2_53_PROTOCOL.MSG_ZONEHOP message) {
        // This message is sent when the client has enabled classic mode and wants to reload their current zone.
        var character = GetActiveWizard();

        var previous = _transferGate.State;
        if (!_transferGate.TryRequest()) {
            LogTransferStep("ZONEHOP ignored", previous, false);

            return;
        }

        var zoneTransferRequestMessage = new GAME_5_PROTOCOL.MSG_ZONETRANSFERREQUEST {
            ZoneName = character.Zone,
            SendAck = 0
        };
        SendToSocket(zoneTransferRequestMessage);

        character.QueuedZoneName = character.Zone;
        character.QueuedZoneLocation = Util.GetCompactStringFromVector(character.Location, character.Orientation);
        character.QueuedLotGid = character.AttachedLotGid;
        LogTransferStep("ZONETRANSFERREQUEST sent", previous, true);
    }

    // This button and the GotoDorm button are locked client-side until level 2.
    // jooty, again? cmon man
    internal const string COMMONS_ZONE = "WizardCity/WC_Hub";

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_GOHOME))]
    private void ReceiveGoHome(WIZARD_12_PROTOCOL.MSG_GOHOME message) {
        // this teleports the wizard to the world hub, NOT their home/dorm. for that you want MSG_GOTODORM. goofy ahh naming scheme
        // Like the game: the button goes to the hub of the world you are in (the Oasis in Krokotopia, and so on).
        var wizard = GetActiveWizard();
        Logger.Information("{0} pressed the Commons button in {1}.", Logger.Args(wizard.CharId, wizard.Zone));
        SendTeleportEffects();

        // From a house preview, the button goes back to where the wizard was shopping.
        if (IsHousePreviewZone(wizard.Zone)) {
            Logger.Information("{0} leaves the house preview {1}.", Logger.Args(wizard.CharId, wizard.Zone));
            Timers.StartSingleTimer("zonetransfer", new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                LeaveInstance = true,
                SendToClient = true,
                OwnerCharId = wizard.CharId,
            }, TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME));

            return;
        }

        // A visitor the owner sends away answers with this message too, so a house zone leaves the way its exit
        // trigger does. Anywhere else, the button goes to this world's hub, or the Commons when the world has none.
        if (!HouseExits.TryResolve(wizard.Zone, out var destinationZone, out var destinationLocation)) {
            ResolveWorldHub(wizard.Zone, out destinationZone, out destinationLocation);
        }
        // A Beastmoon arena's exit button (the match window's BattlegroundExitButton sends this) leads back to the
        // Beastmoon pavilion, where the event's match ends (Game/Battlegrounds).
        if (Game.Battlegrounds.Battlegrounds.LogsInAtPavilion(wizard)) {
            destinationZone = Game.Battlegrounds.Battlegrounds.RETURN_ZONE;
            destinationLocation = Game.Battlegrounds.Battlegrounds.RETURN_LOCATION;
        }

        Logger.Information("{0} goes to {1} {2}.", Logger.Args(wizard.CharId, destinationZone, destinationLocation));

        var tpmsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = destinationZone,
            DestinationLocation = destinationLocation,
            SendToClient = true,
            OwnerCharId = wizard.CharId,
        };

        wizard.SetTimeHomeLastClicked(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        var delay = TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME);
        Timers.StartSingleTimer("zonetransfer", tpmsg, delay);
    }

    /// <summary>
    /// A house's Preview button, in the housing shops and the Crown Shop: the wizard goes to a copy of the house's preview
    /// zone of their own (the deed's preview zone). The Commons button there brings them back to where they were.
    /// </summary>
    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_PREVIEW_ISLAND))]
    private void ReceivePreviewIsland(GAME_5_PROTOCOL.MSG_PREVIEW_ISLAND message) {
        var wizard = GetActiveWizard();
        if (wizard is null || _transferGate.IsQueued || Timers.IsTimerActive("zonetransfer")) {
            return;
        }

        if (!HouseTemplates.TryGet(message.TemplateID, out var house) || string.IsNullOrEmpty(house.PreviewZone)) {
            Logger.Information("{0} asked to preview house {1}, which has no preview zone.", Logger.Args(wizard.CharId, message.TemplateID));
            InformGameClient("This house has no preview.");

            return;
        }

        Logger.Information("{0} previews house {1} in {2}.", Logger.Args(wizard.CharId, message.TemplateID, house.PreviewZone));
        SendTeleportEffects();
        Timers.StartSingleTimer("zonetransfer", new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = house.PreviewZone,
            DestinationLocation = "Start",
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = wizard.CharId,
        }, TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME));
    }

    // The shops' house preview zones (Housing_AvalonTier1/Exterior_Preview and the like).
    internal static bool IsHousePreviewZone(string zone)
        => !string.IsNullOrEmpty(zone) && zone.StartsWith("Housing", StringComparison.OrdinalIgnoreCase)
            && zone.Contains("_Preview", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The hub the Commons button leads to from <paramref name="zone"/>, from the game's WorldHubZones.xml. A part of a
    /// world with its own entry (Krokotopia/KT_Selenopolis) uses that entry; zones of a world the list does not name
    /// lead to the Commons.
    /// </summary>
    internal static void ResolveWorldHub(string zone, out string hubZone, out string hubLocation) {
        _ = WorldHubZones.Instance;
        var parts = (zone ?? "").Split('/');
        var hub = (parts.Length > 2 ? WorldHubZones.GetHubForZone(parts[1]) : null) ?? WorldHubZones.GetHubForZone(parts[0]);
        if (hub is null || string.IsNullOrEmpty(hub.m_hubZone.ToString())) {
            hub = WorldHubZones.GetHubForZone("WizardCity");
        }

        hubZone = hub is null || string.IsNullOrEmpty(hub.m_hubZone.ToString()) ? COMMONS_ZONE : hub.m_hubZone.ToString();
        hubLocation = hub is null || string.IsNullOrEmpty(hub.m_location.ToString()) ? "Start" : hub.m_location.ToString();
    }

    // This button and the GoHome button are locked client-side until level 2.
    // jooty, again? cmon man
    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_GOTODORM))]
    private void ReceiveGotoHouse(WIZARD_12_PROTOCOL.MSG_GOTODORM message) {
        if (_transferGate.IsQueued || Timers.IsTimerActive("zonetransfer")) {
            return;
        }

        var wizard = GetActiveWizard();
        HouseEntry entry;
        try {
            if (!TryPrepareHomeButton(wizard, out entry)) {
                return;
            }
        }
        catch (Exception ex) {
            Logger.Error("Home button of character {CharId} in {Zone} failed: {Error}", Logger.Args(wizard.CharId, wizard.Zone, ex));
            InformGameClient("Your house is not available right now. Please try again later.", true);

            return;
        }

        SendTeleportEffects();

        var tpmsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.Zone,
            DestinationLocation = HouseDeeds.EntryLocation,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = entry.OwnerCharId,
            HouseEntry = entry,
        };

        wizard.SetTimeHomeLastClicked(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        var delay = TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME);
        Timers.StartSingleTimer("zonetransfer", tpmsg, delay);
    }

    /// <summary>
    /// Picks the house the Home button goes to and gets it ready: the dorm when no house is equipped, the
    /// equipped house when one is, and the dorm from inside any house that is not the dorm.
    /// </summary>
    /// <param name="wizard">The character who pressed Home.</param>
    /// <param name="entry">The house entry for the transfer when this returns <c>true</c>.</param>
    /// <returns><c>false</c> when the player stays where they are; the player has been told why when it matters.</returns>
    private bool TryPrepareHomeButton(Wizard wizard, out HouseEntry entry) {
        entry = null;

        // The client has no in-house check for its Home button, and a same-zone teleport cannot name a house location.
        var dorm = HouseDeeds.ResolveHome(wizard);
        var equipped = HouseDeeds.ResolveEquippedHouse(wizard);
        var inHouse = wizard.AttachedLotGid != 0;
        var inDorm = inHouse && dorm.Lot != 0 && wizard.AttachedLotGid == dorm.Lot;

        // Inside any house but the dorm (an equipped castle, the trainer hall, a friend's house), Home leads to the dorm.
        var toDorm = (inHouse && !inDorm) || equipped == 0;
        Logger.Information("{0} pressed the Home button in {1} (lot {2}): equipped house {3}, dorm lot {4}, going to {5}.",
            Logger.Args(wizard.CharId, wizard.Zone, wizard.AttachedLotGid, equipped, dorm.Lot,
                toDorm ? (inDorm ? "nowhere (already in the dorm)" : "the dorm") : $"the equipped house {equipped}"));
        if (toDorm && inDorm) {
            return false;
        }

        HouseGrantFailure failure;
        if (!toDorm) {
            if (HouseDeeds.TryPrepareHouse(wizard, equipped, out entry, out failure)) {
                return true;
            }

            Logger.Warning("The equipped house {0} of character {1} could not be prepared ({2}); Home goes to the dorm.",
                Logger.Args(equipped, wizard.CharId, failure));
            if (failure == HouseGrantFailure.BackpackFull) {
                InformGameClient(BackpackFullForHouseText, true);

                return false;
            }

            if (inDorm) {
                InformGameClient("Your house is not available right now. Please try again later.", true);

                return false;
            }
        }

        if (!HouseDeeds.TryPrepareHome(wizard, out entry, out failure)) {
            InformGameClient(failure == HouseGrantFailure.BackpackFull
                ? BackpackFullForHouseText
                : "Your house is not available right now. Please try again later.", true);

            return false;
        }

        return true;
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_HOUSEDOOR))]
    private void ReceiveHouseDoor(ZONE_102_PROTOCOL.MSG_HOUSEDOOR message) {
        if (_transferGate.IsQueued || Timers.IsTimerActive("zonetransfer")) {
            return;
        }

        // The door sits in a house zone, and the house the player is in decides what is on the other side.
        if (!HouseTravel.TryEnterByDoor(GetActiveWizard(), message.DoorGid, out var entry, out var failure)) {
            if (failure == HouseTravelFailure.BackpackFull) {
                InformGameClient(BackpackFullForHouseText, true);
            }

            return;
        }

        ReceiveZoneTransferRequest(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.Zone,
            DestinationLocation = string.IsNullOrEmpty(message.LocationName) ? HouseDeeds.EntryLocation : message.LocationName,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = entry.OwnerCharId,
            HouseEntry = entry,
        });
    }

    // The way home in a Monstrodome's arena goes back into the house the player came from; with nothing remembered (a
    // server restart), to the last spot outside, as a dungeon's way out does.
    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_LEAVEMONSTRODOME))]
    private void ReceiveLeaveMonstrodome(CHARACTER_103_PROTOCOL.MSG_LEAVEMONSTRODOME message) {
        if (_transferGate.IsQueued || Timers.IsTimerActive("zonetransfer")) {
            return;
        }

        var wizard = GetActiveWizard();
        if (wizard is null || !Imlight.CoreLib.Game.MonsterMagic.Monstrodome.IsArenaZone(wizard.Zone)) {
            return;
        }

        if (Imlight.CoreLib.Game.MonsterMagic.Monstrodome.TryGetReturn(wizard.CharId, out var ownerCharId, out var houseTemplateId)) {
            if (HouseTravel.TryEnterHouseOf(wizard, ownerCharId, houseTemplateId, out var entry, out var failure)) {
                Logger.Information("Monstrodome: {0} goes home to the house of {1} ({2}).", Logger.Args(wizard.CharId, ownerCharId, entry.Zone));
                ReceiveZoneTransferRequest(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                    DestinationZone = entry.Zone,
                    DestinationLocation = HouseDeeds.EntryLocation,
                    SendToClient = true,
                    IsPrivate = true,
                    OwnerCharId = entry.OwnerCharId,
                    HouseEntry = entry,
                });

                return;
            }

            if (failure == HouseTravelFailure.BackpackFull) {
                InformGameClient(BackpackFullForHouseText, true);

                return;
            }

            Logger.Warning("Monstrodome: {0} cannot go back into the house of {1}: {2}.", Logger.Args(wizard.CharId, ownerCharId, failure));
        }

        ReceiveZoneTransferRequest(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            LeaveInstance = true,
            ByZoneDoor = true,
            SendToClient = true,
            OwnerCharId = wizard.CharId,
        });
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_WORLDTELEPORTREQUEST))]
    private void ReceiveWorldTeleportRequest(WIZARD_12_PROTOCOL.MSG_WORLDTELEPORTREQUEST message) {
        if (message.World.Length == 0) { // user clicked "exit", remove the wizbang
            var wizBangMsg = new GAME_5_PROTOCOL.MSG_WIZBANG() {
                GameObjectID = GetActiveWizard().GameObjectID,
                WizBangID = (uint) WizBangs.None
            };

            ZoneBroadcast(wizBangMsg, false);

            return;
        }

        // A place a world's zone gate lists (ZoneGates): to its zone and landing spot, when the wizard's quests opened it.
        if (ZoneGates.ByZone(message.World.ToString()) is { } gatePlace) {
            if (!ZoneGates.IsOpen(GetActiveWizard(), gatePlace)) {
                Logger.Warning("{0} asked a zone gate for {1}, which their quests have not opened ({2}).",
                    Logger.Args(GetActiveWizard().CharId, gatePlace.Zone, gatePlace.Entry));

                return;
            }

            Logger.Information("{0} goes through a zone gate to {1} ({2}).",
                Logger.Args(GetActiveWizard().CharId, gatePlace.Zone, gatePlace.Spot));
            ReceiveZoneTransferRequest(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                DestinationZone = gatePlace.Zone,
                DestinationLocation = gatePlace.Spot ?? "",
                SendToClient = true,
            });

            return;
        }

        // Only a world the Spiral Door listed for this wizard (WorldAccess).
        WorldAccess.Remember(GetActiveWizard());
        var world = message.World.ToString();
        if (!WorldAccess.OpenWorlds(GetActiveWizard()).Contains(world.Split('/')[0])) {
            Logger.Warning("{0} asked the Spiral Door for {1}, which their quests have not opened.",
                Logger.Args(GetActiveWizard().CharId, world));

            return;
        }

        var zoneMap = WorldHubZones.GetHubForZone(message.World);
        if (zoneMap is null) {
            Logger.Error("{0} tried to teleport to an invalid world: {1}",
                Logger.Args(GetActiveWizard().CharId, message.World));

            return;
        }

        var zoneName = zoneMap.m_universeTPZone;
        var zoneLocation = zoneMap.m_universeTPLocation;

        var msg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER() {
            DestinationZone = zoneName,
            DestinationLocation = zoneLocation,
            SendToClient = true
        };
        ReceiveZoneTransferRequest(msg);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDPLAYER))]
    private void ReceiveAddPlayer(ZONE_102_PROTOCOL.MSG_ADDPLAYER message) {
        // This is an internal message from MSG_ATTACH to add the player to the zone.
        if (ZoneActor is null) {
            throw new NullReferenceException(nameof(ZoneActor));
        }

        ZoneActor.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP))]
    private void ReceiveAddPlayerRsp(ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP message) {
        // I've just been added to a zone. I need to spawn myself for all the other players.
        SpawnMyself();

        // Dismount in no-mount zones, re-equip on leaving (EquipmentService owns the reconcile).
        SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ENFORCEINTERIORMOUNT());

        // Cheats outside battle (OutsideCheats.cs): log in and coming into a zone.
        Imlight.CoreLib.Game.Combat.OutsideCheats.ZoneEntered(GetActiveWizard(), SessionActor.ActorRef);

        if (_randomBackflips) {
            var wizard = GetActiveWizard();
            Timers.StartPeriodicTimer("backflip", new ZONE_102_PROTOCOL.MSG_RANDOMFLIPS {
                ZoneName = wizard.Zone,
                SenderCharID = wizard.CharId
            },
            TimeSpan.FromSeconds(25));
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERADDEDTOZONE))]
    private void ReceiveNewPlayerAddedToZone(ZONE_102_PROTOCOL.MSG_PLAYERADDEDTOZONE message) {
        // A new player has been added to the zone. We need to spawn them.
        // Skip if this is myself.
        if (message.PlayerActor == SessionActor.ActorRef) {
            Logger.Error("{0} {1} received {2} for self.",
                Logger.Args(SessionActor.ActorRef, SessionActor.SessionID, message.GetType()));

            return;
        }

        // Spawn myself for the new player.
        SpawnMyselfFor(message.PlayerActor);
    }

    // Every 25 seconds, a random player in your zone will do a backflip
    // They will only be backflipping for you, nobody else, not even for themselves
    // If you look at the first letter of each variable in this function, it actually spells out the word "gaslit"
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_RANDOMFLIPS))]
    private void ReceiveRandomFlips(ZONE_102_PROTOCOL.MSG_RANDOMFLIPS message) {
        var rand = new Random();
        var players = OnlinePlayerCollection.GetPlayersInZone(message.ZoneName);
        players = players.Where(p => p.CharacterId != message.SenderCharID).ToArray();
        if (players.Length < 1) {
            return;
        }

        players = players.Where(p => p.CharacterId != message.SenderCharID).ToArray();

        var randomPlayerIndex = rand.Next(0, players.Length - 1);
        var randomPlayer = players[randomPlayerIndex];
        var castEffect = new CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTEFFECT {
            GameObjectID = Wizard.GetGameObjectId(randomPlayer.CharacterId),
            SpellTemplateID = 1521398842,
            AnimationName = "P_B_Cantrip_Emote_Backflip"
        };

        SendToSocket(castEffect);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERREMOVEDFROMZONE))]
    private void ReceivePlayerRemovedFromZone(ZONE_102_PROTOCOL.MSG_PLAYERREMOVEDFROMZONE message) {
        // A player has been removed from the zone. We need to remove them.
        // Skip if this is myself.
        if (message.PlayerActor == SessionActor.ActorRef) {
            Logger.Error("{0} {1} received {2} for self.",
                Logger.Args(SessionActor.ActorRef, SessionActor.SessionID, message.GetType()));

            return;
        }

        // Remove the player from the zone.
        var removeMsg = new GAME_5_PROTOCOL.MSG_REMOVEOBJECT {
            GameObjectID = message.GlobalId
        };

        SendToSocket(removeMsg);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST))]
    private void ReceiveZoneBroadcast(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST message) {
        if (ZoneActor is null) {
            var messageType = message.Message?.GetType() ?? message.Messages?.FirstOrDefault()?.GetType();
            Logger.Debug("Session {SessionId} dropped a zone broadcast of {MessageType}: it has no zone.",
                Logger.Args(SessionActor.SessionID, messageType?.Name));

            return;
        }

        ZoneActor.Tell(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERMOVE))]
    private void ReceiveZoneInteraction(ZONE_102_PROTOCOL.MSG_PLAYERMOVE message) {
        // This is an exception. Sometimes the MoveService interval happens as we zone transfer.
        if (ZoneActor is null) {
            return;
        }

        // Stepping off the pad stops the countdown right away, not only when it runs out. The game's own walk-off
        // message is not sent for every pad.
        if (_activeSigilEntry is { NoSigil: false } entry && GetActiveWizard() is { } wizard) {
            var here = wizard.Location;
            if (DateTime.UtcNow < _sigilSettleUntil) {
                _sigilAnchor = here;
            }
            else if (IsOffSigilPad(wizard, entry) || SigilPadCheck.IsOff(here.X - _sigilAnchor.X, here.Y - _sigilAnchor.Y, SIGIL_MOVE_TOLERANCE / 1.25f)) {
                CancelSigilCountdown();
            }
        }

        ZoneActor.Forward(message);
    }

    private static bool IsOffSigilPad(Wizard wizard, ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry) {
        // A trip with no pad (a Team Up team, Game/TeamUp) goes from wherever the player is.
        if (entry.NoSigil && string.IsNullOrEmpty(entry.SigilLoc)) {
            return false;
        }

        var pad = Util.GetVectorFromCompactString(entry.SigilLoc);
        var pos = wizard.Location;

        return SigilPadCheck.IsOff(pad.X - pos.X, pad.Y - pos.Y, entry.Radius);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY))]
    private void ReceiveQueryZoneObject(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY message) {
        if (ZoneActor is null) {
            Logger.Debug("Session {SessionId} answered a zone entity query with nothing: it has no zone.",
                Logger.Args(SessionActor.SessionID));
            Sender.Tell(new ZONE_102_PROTOCOL.MSG_QUERYZONEENTITYRSP { Found = false });

            return;
        }

        ZoneActor.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SENDTOHUB))]
    private void ReceiveBootToHub(ZONE_102_PROTOCOL.MSG_SENDTOHUB message) {
        var wizard = GetActiveWizard();
        var zoneName = wizard.Zone;

        // A private room's exit (the duel component found it in the zone's copy) beats the world's hub.
        if (!string.IsNullOrEmpty(message.DestinationZone)) {
            Logger.Information("Leaving {0} by its exit after a battle: {1} {2}",
                Logger.Args(zoneName, message.DestinationZone, message.DestinationLocation));
            ReceiveZoneTransferRequest(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                DestinationZone = message.DestinationZone,
                DestinationLocation = message.DestinationLocation ?? "",
                SendToClient = true,
                OwnerCharId = wizard.CharId // as the room's exit doors send it
            });

            return;
        }

        var worldHubMap = WorldHubZones.GetHubForZone(zoneName);
        if (worldHubMap is null) {
            Logger.Error("Could not find world hub mapping for zone {0}",
                Logger.Args(zoneName));

            return;
        }

        var destinationZoneName = worldHubMap.m_hubZone;
        var destinationZoneLocation = worldHubMap.m_location;

        var msg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER() {
            DestinationZone = destinationZoneName,
            DestinationLocation = destinationZoneLocation,
            SendToClient = true
        };

        ReceiveZoneTransferRequest(msg);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_MOVEINZONE))]
    private void ReceiveMoveInZone(CHARACTER_103_PROTOCOL.MSG_MOVEINZONE message) {
        if (string.IsNullOrEmpty(message.Location) || GetActiveGameObject() is null) {
            return;
        }

        DoTeleport(message.Location);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_RAIDLEAVE))]
    private void ReceiveRaidLeave(CHARACTER_103_PROTOCOL.MSG_RAIDLEAVE message) {
        var wizard = GetActiveWizard();
        if (wizard is null || !Raids.Raids.IsRaidZone(wizard.Zone)) {
            return;
        }

        var transfer = Raids.Raids.ReturnTransfer(wizard);
        Logger.Information("Raids | {0} leaves {1} for {2} {3}.",
            Logger.Args(wizard.CharId, wizard.Zone, transfer.DestinationZone, transfer.DestinationLocation));
        ReceiveZoneTransferRequest(transfer);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_RAIDREWARD))]
    private void ReceiveRaidReward(CHARACTER_103_PROTOCOL.MSG_RAIDREWARD message) {
        var wizard = GetActiveWizard();
        if (wizard is null || !string.Equals(wizard.Zone, message.Zone, StringComparison.OrdinalIgnoreCase)) {
            return;
        }

        try {
            Raids.RaidRewards.Grant(SessionActor.ActorRef, wizard, message.Zone);
        }
        catch (Exception ex) {
            Logger.Error("Raids | Giving {0} the drops of {1} failed: {2}", Logger.Args(wizard.CharId, message.Zone, ex));
        }
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_DOTELEPORTEFFECTS))]
    private void ReceiveTeleportEffects(CHARACTER_103_PROTOCOL.MSG_DOTELEPORTEFFECTS message) {
        SendTeleportEffects();
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEHEALTICK))]
    private void ReceiveZoneHealTick(ZONE_102_PROTOCOL.MSG_ZONEHEALTICK message) {
        var wizard = GetActiveWizard();
        var currentWizardHealth = wizard.GameStats.m_currentHitpoints;
        var maxWizardHealth = wizard.GameStats.m_baseHitpoints;

        // If this wizard is max health, skip.
        if (currentWizardHealth >= maxWizardHealth) {
            return;
        }

        // Update our Wizard server side.
        var healPercent = message.MaxHealthPercent;
        float healAmount = healPercent / 100 * maxWizardHealth;
        var newHealth = Math.Min(currentWizardHealth + (int) healAmount, maxWizardHealth);

        wizard.UpdateHealth(newHealth);

        // Inform the client about the new health changes.
        // The client has a max health increase effect applied, so sending it here would double the health client side.
        var magicSchool = wizard.MagicSchoolBehavior.MagicSchool;
        var level = wizard.MagicSchoolBehavior.Level;
        var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(magicSchool, level);
        var normMaxHealth = baseStats.m_hitpoints;

        var networkMessage = new WIZARD_12_PROTOCOL.MSG_UPDATEHEALTH() {
            CharacterID = wizard.GameObject.m_globalID,
            NewHealth = newHealth,
            NewHealthMax = normMaxHealth,
            DisplayDiff = 1,
        };
        SendToSocket(networkMessage);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_REALM_INFO_QUERY))]
    private void ReceiveRealmInfoQuery(GAME_5_PROTOCOL.MSG_REALM_INFO_QUERY message) {
        // Query the LoginServer's GameServerPool for the realm list.
        var realmListMsg = new SERVER_100_PROTOCOL.MSG_REALMLIST();
        var realmList = AskServer<SERVER_100_PROTOCOL.MSG_REALMLIST>(realmListMsg);

        var currentRealm = "Imlight";
        var currentZone = GetActiveWizard()?.Zone ?? "";

        // Query our own game server for the current realm name.
        try {
            var serverInfo = AskServer<SERVER_100_PROTOCOL.MSG_SERVERINFO>(
                new SERVER_100_PROTOCOL.MSG_QUERYSERVER());
            currentRealm = serverInfo.RealmName ?? currentRealm;
        }
        catch { }

        // Serialize the realm list as a RealmInfoList PropertyClass blob.
        // The client expects this exact type; we cannot fabricate the format.
        var realmInfoList = new RealmInfoList {
            m_infoList = []
        };
        for (int i = 0; i < realmList.RealmNames.Length; i++) {
            realmInfoList.m_infoList.Add(new RealmInfo {
                m_realmName = realmList.RealmNames[i],
                m_displayName = realmList.RealmNames[i],
                m_realmPopulation = realmList.PlayerCounts[i]
            });
        }

        var serializer = new ObjectSerializer(
            Versionable: false,
            Behaviors: SerializerFlags.None
        );
        if (!serializer.Serialize(realmInfoList, (PropertyFlags) 31, out var realmInfoBlob)) {
            Logger.Error("Failed to serialize RealmInfoList for MSG_REALM_INFO_QUERY.");

            return;
        }

        // Serialize an empty instance list; the client requires a valid
        // InstanceInfoList PropertyClass blob, not an empty string.
        var instanceInfoList = new InstanceInfoList {
            m_instanceList = new List<InstanceInfo>()
        };
        if (!serializer.Serialize(instanceInfoList, (PropertyFlags) 31, out var instanceInfoBlob)) {
            Logger.Error("Failed to serialize InstanceInfoList for MSG_REALM_INFO_QUERY.");

            return;
        }

        var rsp = new GAME_5_PROTOCOL.MSG_REALM_INFO_QUERY {
            RealmInfoList = realmInfoBlob,
            CurrentRealm = currentRealm,
            InstanceInfoList = instanceInfoBlob,
            CurrentZone = currentZone
        };
        SendToSocket(rsp);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_TRANSFER_REALMS))]
    private void ReceiveTransferRealms(GAME_5_PROTOCOL.MSG_TRANSFER_REALMS message) {
        var wizard = GetActiveWizard();
        var account = GetActiveAccount();

        if (wizard is null || account is null) {
            return;
        }

        // Ask the LoginServer to create a session key on the target realm's game server.
        var createKeyMsg = new SERVER_100_PROTOCOL.MSG_CREATEPLAYERKEY {
            Account = account,
            TargetRealmName = message.RealmName
        };

        SERVER_100_PROTOCOL.MSG_CREATEPLAYERKEYRSP keyRsp;
        try {
            keyRsp = AskServer<SERVER_100_PROTOCOL.MSG_CREATEPLAYERKEYRSP>(createKeyMsg);
        }
        catch {
            Logger.Error("Failed to create player key for realm transfer to {Realm}.",
                Logger.Args(message.RealmName));

            return;
        }

        if (!keyRsp.Success) {
            Logger.Warning("Realm transfer to {Realm} failed; realm not found.",
                Logger.Args(message.RealmName));

            return;
        }

        // Send MSG_SERVERTRANSFER to redirect the client to the new game server.
        var transferIp = ClientAddress.For(SessionActor, keyRsp.IP);
        var serverTransfer = new GAME_5_PROTOCOL.MSG_SERVERTRANSFER {
            IP = transferIp,
            TCPPort = keyRsp.Port,
            UDPPort = keyRsp.Port,
            Key = 0, // Session key is already stored on the target server.
            UserID = account.AccountId,
            CharID = wizard.CharId,
            ZoneName = wizard.Zone,
            ZoneID = new Imcodec.Types.GID((ulong) keyRsp.Port),
            Location = Util.GetCompactStringFromVector(wizard.Location, wizard.Orientation),
            Slot = 0,
            SessionSlot = 0,
            SessionID = 0,
            TargetPlayerID = wizard.CharId,
            TransitionID = 1,
            FallbackIP = transferIp,
            FallbackTCPPort = keyRsp.Port,
            FallbackUDPPort = keyRsp.Port,
            FallbackZone = wizard.Zone,
            FallbackZoneID = new Imcodec.Types.GID((ulong) keyRsp.Port)
        };
        SendToSocket(serverTransfer);
    }

    [MessageHandler(typeof(GAME2_55_PROTOCOL.MSG_CURRENTREALM))]
    private void ReceiveCurrentRealm(GAME2_55_PROTOCOL.MSG_CURRENTREALM message) {
        var wizard = GetActiveWizard();
        var currentZone = wizard?.Zone ?? "";

        var currentRealm = "Imlight";
        try {
            var serverInfo = AskServer<SERVER_100_PROTOCOL.MSG_SERVERINFO>(
                new SERVER_100_PROTOCOL.MSG_QUERYSERVER());
            currentRealm = serverInfo.RealmName ?? currentRealm;
        }
        catch { }

        var rsp = new GAME2_55_PROTOCOL.MSG_CURRENTREALM {
            CurrentRealm = currentRealm,
            CurrentZone = currentZone
        };
        SendToSocket(rsp);
    }

    // Leaving a zone outside any instance remembers where the wizard stood, a few steps back from the way out. A login
    // after logging out inside an instance starts there instead of inside it (GameTransitionService).
    private void RememberSafeSpot(Wizard character) {
        if (_currentZoneIsInstance || string.IsNullOrEmpty(character.Zone) || character.AttachedLotGid != 0
            || HouseZoneIndex.IsHouseZone(character.Zone)) {
            return;
        }

        try {
            var (spot, yaw) = character.GetSpotStepsBack(SAFE_SPOT_STEP_BACK);
            character.SetSafeSpot(character.Zone, character.ZoneDisplayName, Imlight.CoreLib.Shared.Resources.Util.GetCompactStringFromVector(spot, new Imcodec.Math.Vector3(0, 0, yaw)));
        }
        catch (Exception ex) {
            Logger.Error("Session {SessionId} could not remember the safe spot: {Message}", Logger.Args(SessionActor.SessionID, ex.Message));
        }
    }

    private void SetZone(IActorRef actorRef) {
        ZoneActor = actorRef;
    }

    private void ReadyClientForZoneTransfer(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        var character = GetActiveWizard();
        var previous = _transferGate.State;
        if (!_transferGate.TryRequest()) {
            LogTransferStep("ZONETRANSFERREQUEST not sent", previous, false);

            return;
        }

        character.QueuedZoneName = message.DestinationZone;
        character.QueuedZoneLocation = message.DestinationLocation;
        character.QueuedLotGid = message.HouseLotGid;
        _pendingHouseEntry = message.HouseEntry;

        if (message.HouseEntry is not null) {
            SendHouseZoneRequest(character, message.HouseEntry, message.DestinationLocation);
            LogTransferStep($"house zone request ({message.HouseEntry.Kind}) sent", previous, true);

            return;
        }

        // Ask the client if it's okay with being transferred.
        var msg = new GAME_5_PROTOCOL.MSG_ZONETRANSFERREQUEST {
            ZoneName = message.DestinationZone,
            SendAck = 1
        };
        SendToSocket(msg);

        LogTransferStep("ZONETRANSFERREQUEST sent", previous, true);
    }

    private bool TryUseOwnHouse(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        if (HouseTravel.TryEnterZone(GetActiveWizard(), message.DestinationZone, out var entry, out var failure)) {
            message.HouseEntry = entry;
            message.IsPrivate = true;
            message.OwnerCharId = entry.OwnerCharId;

            return true;
        }

        Logger.Information("Session {SessionId} cannot teleport into house zone {Zone}: {Failure}.",
            Logger.Args(SessionActor.SessionID, message.DestinationZone, failure));
        InformGameClient(failure == HouseTravelFailure.BackpackFull ? BackpackFullForHouseText : "You cannot travel to that house.", true);

        return false;
    }

    private bool IsValidHouseTransfer(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        var entry = message.HouseEntry;
        if (entry is null) {
            return !HouseZoneIndex.IsHouseZone(message.DestinationZone);
        }

        return entry.LotGid != 0 && string.Equals(entry.Zone, message.DestinationZone, StringComparison.OrdinalIgnoreCase);
    }

    private void SendHouseZoneRequest(Wizard character, HouseEntry entry, string location) {
        // A house transfer has no ZONETRANSFERREQUEST: the client's echo of this message is its answer.
        foreach (var itemGid in entry.NewItemGids) {
            var item = character.InventoryBehavior.GetItem(itemGid);
            if (item is null || !ItemSync.SendAdded(SessionActor.ActorRef, character, item)) {
                Logger.Error("Session {SessionId} could not send the new house item {ItemId} to the client.",
                    Logger.Args(SessionActor.SessionID, itemGid));
            }
        }

        // The game never answers a door's or a teleport's house request (Niduus's 2026-10-23 log: 14 of 14 went
        // unanswered, and the fallback 8 s later made every house room slow to enter). The plain zone transfer request
        // loads the same zone at once; the lot and the owner stay queued, so the attach still lands in the house.
        if (entry.Kind is HouseEntryKind.Teleport or HouseEntryKind.Door) {
            StartDeedZoneTimeout();
            Logger.Information("Session {SessionId}: {Kind} into {Zone} (lot {Lot}) goes by a plain zone transfer request.",
                Logger.Args(SessionActor.SessionID, entry.Kind, character.QueuedZoneName, character.QueuedLotGid));
            SendToSocket(new GAME_5_PROTOCOL.MSG_ZONETRANSFERREQUEST {
                ZoneName = character.QueuedZoneName,
                SendAck = 1
            });

            return;
        }

        // A friend's spot arrives as coordinates, but the teleport request names a location in the house zone. Both
        // visits that sent coordinates here hung on the loading screen; the transfer itself still takes the player to
        // the coordinates.
        var requestLocation = entry.Kind == HouseEntryKind.Teleport && IsCoordinates(location) ? HouseDeeds.EntryLocation : location;
        SendToSocket(entry.CreateRequest(requestLocation));

        StartDeedZoneTimeout();
        // A door into a house's inside goes unanswered just the same, so it gets the same fallback.
        if (entry.Kind is HouseEntryKind.Teleport or HouseEntryKind.Door) {
            Timers.StartSingleTimer(HouseTeleportFallbackKey, new SERVICE_101_PROTOCOL.MSG_HOUSETELEPORT_FALLBACK(), HouseTeleportFallbackTime);
        }
    }

    private static bool IsCoordinates(string location)
        => !string.IsNullOrEmpty(location) && location.Split(',').Length == 4;

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_HOUSETELEPORT_FALLBACK))]
    private void OnHouseTeleportFallback(SERVICE_101_PROTOCOL.MSG_HOUSETELEPORT_FALLBACK _) {
        if (_pendingHouseEntry is not { Kind: HouseEntryKind.Teleport or HouseEntryKind.Door } || _transferGate.State != ZoneTransferState.Requested) {
            return;
        }

        // The client did not answer the house teleport request, which is what a visitor on the loading screen sees
        // forever. A plain zone transfer request loads the same zone; the lot and the owner stay queued, so the attach
        // still lands in the owner's house.
        try {
            var character = GetActiveWizard();
            Logger.Information("Session {SessionId}: no answer to the house teleport request for {Zone} (lot {Lot}) after {Seconds} s; "
                    + "sending a plain zone transfer request instead.",
                Logger.Args(SessionActor.SessionID, character.QueuedZoneName, character.QueuedLotGid, HouseTeleportFallbackTime.TotalSeconds));
            SendToSocket(new GAME_5_PROTOCOL.MSG_ZONETRANSFERREQUEST {
                ZoneName = character.QueuedZoneName,
                SendAck = 1
            });
        }
        catch (Exception ex) {
            Logger.Error("Session {SessionId} could not send the house teleport fallback: {Error}", Logger.Args(SessionActor.SessionID, ex));
            AbortDeedZoneTransfer("house teleport fallback failed");
        }
    }

    private void StartDeedZoneTimeout() {
        Timers.StartSingleTimer(DeedZoneTimeoutKey, new SERVICE_101_PROTOCOL.MSG_DEEDZONE_TIMEOUT(), HousingSettings.DeedZoneTimeout);
    }

    private void AbortDeedZoneTransfer(string step) {
        Timers.Cancel(DeedZoneTimeoutKey);
        Timers.Cancel(HouseTeleportFallbackKey);
        var previous = _transferGate.State;
        var accepted = _transferGate.TryNack();
        LogTransferStep(step, previous, accepted);

        _pendingHouseEntry = null;
        GetActiveWizard().QueuedLotGid = 0;
        InformGameClient("The house could not be prepared. Please try again.", true);
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTDEEDZONE))]
    private void ReceiveDeedZoneEcho(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTDEEDZONE message)
        => HandleHouseZoneEcho(_pendingHouseEntry?.Read(message) ?? HouseEchoStatus.NotForThisEntry, "REQUESTDEEDZONE");

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONETELEPORT))]
    private void ReceiveHousingZoneTeleportEcho(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONETELEPORT message)
        => HandleHouseZoneEcho(_pendingHouseEntry?.Read(message) ?? HouseEchoStatus.NotForThisEntry, "REQUESTHOUSINGZONETELEPORT");

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONE))]
    private void ReceiveHousingZoneEcho(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONE message)
        => HandleHouseZoneEcho(_pendingHouseEntry?.Read(message) ?? HouseEchoStatus.NotForThisEntry, "REQUESTHOUSINGZONE");

    private void HandleHouseZoneEcho(HouseEchoStatus status, string messageName) {
        // Only the echo of the request we sent counts. Anything else the client sends under these names is ignored.
        if (status == HouseEchoStatus.NotForThisEntry || _transferGate.State != ZoneTransferState.Requested) {
            return;
        }

        switch (status) {
            case HouseEchoStatus.Ready:
                Timers.Cancel(DeedZoneTimeoutKey);
                Timers.Cancel(HouseTeleportFallbackKey);
                var previous = _transferGate.State;
                var accepted = _transferGate.TryAck();
                LogTransferStep($"{messageName} echo received", previous, accepted);
                if (accepted) {
                    _pendingHouseEntry = null;
                    DoZoneTransfer();
                }

                break;
            case HouseEchoStatus.Patching:
                // The client is still patching the house zone archive.
                StartDeedZoneTimeout();

                break;
            default:
                AbortDeedZoneTransfer($"{messageName} refused by the client");

                break;
        }
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_DEEDZONE_TIMEOUT))]
    private void OnDeedZoneTimeout(SERVICE_101_PROTOCOL.MSG_DEEDZONE_TIMEOUT _) {
        if (_pendingHouseEntry is null || _transferGate.State != ZoneTransferState.Requested) {
            return;
        }

        AbortDeedZoneTransfer("house zone request timed out");
    }

    private void LogTransferStep(string step, ZoneTransferState previous, bool accepted) {
        Logger.Information("Session {SessionId} {Step} -> {Zone}, gate {Previous} -> {Current}, accepted={Accepted}",
            Logger.Args(SessionActor.SessionID, step, GetActiveWizard()?.QueuedZoneName, previous, _transferGate.State, accepted));
    }

    private void DoZoneTransfer() {
        // Remove the player from their current zone. We're awaiting a reply so the zone can properly clean up
        // before we continue on potentially a different thread.
        try {
            var removePlayerMsg = new ZONE_102_PROTOCOL.MSG_REMOVEPLAYER() {
                PlayerActor = SessionActor.ActorRef,
                GlobalId = GetActiveGameObject().m_globalID,
                IsPlayerStillConnected = true,
                MobileId = GetActiveGameObject().m_nMobileID
            };
            _ = ZoneActor.Ask<ZONE_102_PROTOCOL.MSG_REMOVEPLAYERRSP>(removePlayerMsg, _zoneRemovalWaitTime).Result;

            // Remove the player from the online player collection.
            OnlinePlayerCollection.RemoveOnlinePlayer(SessionActor.SessionID);
        }
        catch {
            Logger.Warning("Zone removal timeout of {0} seconds exceeded.", Logger.Args(ZONE_REMOVAL_WAIT_TIME_IN_SECONDS));
        }

        // Defer the server transfer so the client can finish tearing down zone objects.
        Timers.StartSingleTimer("zone-transfer-delay", new SERVICE_101_PROTOCOL.MSG_ZONETRANSFER_DELAY(),
                                TimeSpan.FromMilliseconds(ZoneTransferDelayMs));
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ZONETRANSFER_DELAY))]
    private void OnZoneTransferDelay(SERVICE_101_PROTOCOL.MSG_ZONETRANSFER_DELAY _) {
        var character = GetActiveWizard();
        if (character.QueuedZoneName is null) {
            LogTransferStep("transfer delay elapsed with no queued zone", _transferGate.State, false);

            return;
        }

        var previous = _transferGate.State;
        var accepted = _transferGate.TrySend();
        LogTransferStep("transfer delay elapsed", previous, accepted);
        if (!accepted) {
            return;
        }

        var account = GetSocketAccount();

        // Persist the current zone and location as explicit fallback data so the
        // Wizard record reflects where the player should return if the new attach fails.
        WizardCollection.UpdateCharacterZone(character, character.Zone, character.ZoneDisplayName);
        WizardCollection.UpdateCharacterLocation(character, character.Location, character.Orientation.Z);
        RememberSafeSpot(character);

        var transferIp = ClientAddress.For(SessionActor, character.GameServerIp);
        // A failed transfer out of a house falls back into it, and the house is named by its lot.
        var fallbackZoneId = character.AttachedLotGid != 0 ? character.AttachedLotGid : _currentDynamicZoneId;
        var serverTransfer = new GAME_5_PROTOCOL.MSG_SERVERTRANSFER() {
            IP = transferIp,
            TCPPort = character.GameServerPort,
            UDPPort = character.GameServerPort,
            UserID = account.AccountId,
            CharID = character.CharId,
            ZoneName = character.QueuedZoneName,
            ZoneID = character.QueuedLotGid,
            Location = character.QueuedZoneLocation,
            Slot = 0,
            SessionSlot = 0,
            SessionID = 0,
            TargetPlayerID = character.CharId,
            TransitionID = 1,
            FallbackIP = transferIp,
            FallbackTCPPort = character.GameServerPort,
            FallbackUDPPort = character.GameServerPort,
            FallbackZone = character.Zone,
            FallbackZoneID = fallbackZoneId
        };
        SendToSocket(serverTransfer);
        // The game closes this connection and opens a new one for the next zone: not a disconnect (DisconnectLog).
        SessionActor.ExpectedEnd = "zone change";
        Logger.Information("Session {SessionId} SERVERTRANSFER sent -> {Zone} {Ip}:{Port}",
            Logger.Args(SessionActor.SessionID, character.QueuedZoneName, transferIp, character.GameServerPort));

        // Register fallback data on the GameServer so the new session can
        // proactively recover if MSG_ATTACH never arrives.
        SessionActor.ServerRef.Tell(new SERVICE_101_PROTOCOL.MSG_REGISTER_FALLBACK {
            RemoteIp = SessionActor.RemoteIp,
            UserId = account.AccountId,
            CharId = character.CharId,
            FallbackZone = character.Zone,
            FallbackZoneId = fallbackZoneId,
            FallbackLocation = Util.GetCompactStringFromVector(character.Location, character.Orientation),
            GameServerIp = character.GameServerIp,
            GameServerPort = character.GameServerPort
        });
    }

    private const string IN_AREA_TELEPORT = "in-area-teleport";

    // Until when a teleporter within the area does nothing for this wizard: the delay plus the cool down after one sent them.
    private DateTime _doorCooldownUntil = DateTime.MinValue;

    // Where the last teleporter within the area put the wizard, until they walk WALKED_OFF_PAD away from it.
    private (float X, float Y)? _doorLanding;
    private const float WALKED_OFF_PAD = 300f;

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVE))]
    private void ReceiveClientMoveForTeleporters(GAME_5_PROTOCOL.MSG_CLIENTMOVE message) {
        if (_doorLanding is not { } pad) {
            return;
        }

        // Locations arrive divided by 4.
        var x = unchecked((short) message.LocationX) * 4f;
        var y = unchecked((short) message.LocationY) * 4f;
        var dx = x - pad.X;
        var dy = y - pad.Y;
        if (dx * dx + dy * dy > WALKED_OFF_PAD * WALKED_OFF_PAD && DateTime.UtcNow >= _doorCooldownUntil) {
            _doorLanding = null;
        }
    }

    /// <summary>How long after a teleporter within an area sends a wizard no teleporter works for them ([World] TeleporterCooldownSeconds, live).</summary>
    private static double TeleporterCooldownSeconds => Math.Clamp(ConfigurationManager.GetValue("World.TeleporterCooldownSeconds", 5.0), 0, 60);

    /// <summary>How long a teleporter within an area waits before sending the wizard ([World] TeleporterDelaySeconds, live).</summary>
    private static double TeleporterDelaySeconds => Math.Clamp(ConfigurationManager.GetValue("World.TeleporterDelaySeconds", 1.5), 0, 10);

    // "x,y,z[,yaw]" (an empty location is the zone's own default and counts too).
    private static bool LooksLikeCoordinates(string location) {
        if (string.IsNullOrWhiteSpace(location)) {
            return true;
        }

        var parts = location.Split(',');
        return parts.Length >= 3 && parts.Take(3).All(p => float.TryParse(p.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, Imcodec.Math.Vector3>> s_namedSpots =
        new(StringComparer.OrdinalIgnoreCase);

    // The zone's named spot ("TalkToAeriel", "Start") as "x,y,z,0", or null when the zone has none by that name.
    private static string NamedSpotOf(string zonePath, string name) {
        var spots = s_namedSpots.GetOrAdd(zonePath ?? "", zone => {
            var found = new Dictionary<string, Imcodec.Math.Vector3>(StringComparer.OrdinalIgnoreCase);
            try {
                if (ResourceManager.TryLoadArchive(zone, out var wad) && ResourceManager.OpenZoneData(wad)?.ToArray() is { } bytes
                    && new BindSerializer().Deserialize<WizZoneData>(bytes, 1u, out var data)) {
                    foreach (var spot in data?.m_locationList ?? []) {
                        if ((string) spot?.m_locName is { Length: > 0 } spotName) {
                            found.TryAdd(spotName, spot.m_location);
                        }
                    }
                }
            }
            catch (Exception e) {
                Logger.Debug("Could not read the spots of {0}: {1}", Logger.Args(zone, e.Message));
            }

            return found;
        });

        return spots.TryGetValue(name?.Trim() ?? "", out var at)
            ? string.Join(",", new[] { at.X, at.Y, at.Z, 0f }.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            : null;
    }

    private void DoTeleport(string location) {
        var coords = Util.GetVectorFromCompactString(location);

        // The spot is checked first, so the wizard never lands inside a wall, a pillar or furniture: street
        // teleporters, custom teleporters, raids and teleports within the same area.
        var zonePath = GetActiveWizard()?.Zone;
        if (Zone.Core.SafeLanding.Enabled && !string.IsNullOrEmpty(zonePath) && (coords.X != 0 || coords.Y != 0 || coords.Z != 0)) {
            var wanted = new System.Numerics.Vector3(coords.X, coords.Y, coords.Z);
            var landing = Zone.Core.SafeLanding.Check(zonePath, wanted);
            if (landing is { Moved: true } moved) {
                Logger.Information("Safe landing: {0} at {1} is {2}; the wizard lands at {3} instead.",
                    Logger.Args(zonePath, wanted, moved.Why, moved.Spot));
                coords = new Imcodec.Math.Vector4(moved.Spot.X, moved.Spot.Y, moved.Spot.Z, coords.W);
            }
            else if (landing is null) {
                Logger.Warning("Safe landing: {0} at {1} has no open floor near it; the wizard lands there anyway.",
                    Logger.Args(zonePath, wanted));
            }
        }

        var compressedCoords = coords / 4;

        var directionYaw = coords.W % (2 * Math.PI);
        if (directionYaw < 0) {
            directionYaw += 2 * Math.PI;
        }

        var serverTele = new GAME_5_PROTOCOL.MSG_SERVERTELEPORT() {
            // Signed 16-bit fields, as the client's moves send them: a plain cast would turn a negative spot into 0.
            LocationX = unchecked((ushort) (short) MathF.Round(compressedCoords.X)),
            LocationY = unchecked((ushort) (short) MathF.Round(compressedCoords.Y)),
            LocationZ = unchecked((ushort) (short) MathF.Round(compressedCoords.Z)),
            Direction = (byte) Math.Round(directionYaw / (2 * Math.PI) * 250),
            MobileID = GetActiveGameObject().m_nMobileID,
        };
        var broadcastMsg = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = serverTele,
            Selfless = false,
        };
        ReceiveZoneBroadcast(broadcastMsg);

        // The teleport effect put the wizard in the game's "Teleport" state (it fades the wizard out and blocks talking
        // and battles). A move to another zone loads the wizard anew, but one within the same area kept them in it, so
        // after a street teleporter, a recall or a teleport to someone close by the wizard stayed faded out for
        // everyone. The wizard is brought back into the world here.
        SendBackInWorld();
    }

    private void SendBackInWorld() {
        var wizard = GetActiveWizard();
        if (wizard?.GameObject is null) {
            return;
        }

        ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = new GAME_5_PROTOCOL.MSG_ENTERSTATE {
                GameObjectID = wizard.GameObject.m_globalID,
                State = StringHash.Compute(IN_WORLD_STATE),
            },
            Selfless = false,
        });
    }

    // The player's state set (PlayerMobileStates) has a Teleport category: InWorld, and Teleport while going.
    internal const string IN_WORLD_STATE = "InWorld";

    private void SpawnMyself() {
        var wizard = GetActiveWizard();
        var properGameObj = WizardObjectLoader.GetPlayerGameObject(wizard);

        var flags = PropertyFlags.Prop_Public | PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_zoneObjectSerializer.Serialize(properGameObj, flags, out var gameObjData)) {
            Logger.Error("Failed to serialize game object for {0}",
                Logger.Args(wizard.CharId));

            return;
        }

        var addMsg = new GAME_5_PROTOCOL.MSG_NEWOBJECT {
            Data = gameObjData,
        };
        var broadcastMsg = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = addMsg
        };

        ZoneActor.Tell(broadcastMsg);

        // Right behind the object, so the other players' games walk this wizard at their real speed (mount, gear).
        // The wizard's own game gets its effects from the EquipmentService.
        foreach (var speedMsg in SharedSpeed.CurrentMessages(wizard)) {
            ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = speedMsg,
                Selfless = true,
                Sender = SessionActor.ActorRef,
                Targets = ZoneBroadcastTarget.Players,
            });
        }

        // A passenger on a group mate's mount (or the riders on this wizard's own) sits there for the players here.
        foreach (var rideMsg in Mounts.MountRides.SpawnMessages(wizard)) {
            ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = rideMsg,
                Selfless = true,
                Sender = SessionActor.ActorRef,
                Targets = ZoneBroadcastTarget.Players,
            });
        }
    }

    private void SpawnMyselfFor(IActorRef actorRef) {
        var wizard = GetActiveWizard();
        var properGameObj = WizardObjectLoader.GetPlayerGameObject(wizard);

        var flags = PropertyFlags.Prop_Public | PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_zoneObjectSerializer.Serialize(properGameObj, flags, out var gameObjData)) {
            Logger.Error("Failed to serialize game object for {0}",
                Logger.Args(wizard.CharId));

            return;
        }

        var addMsg = new GAME_5_PROTOCOL.MSG_NEWOBJECT {
            Data = gameObjData,
        };

        actorRef.Tell(addMsg);
        foreach (var speedMsg in SharedSpeed.CurrentMessages(wizard)) {
            actorRef.Tell(speedMsg);
        }

        // A passenger on a group mate's mount (or the riders on this wizard's own) sits there for late arrivals too.
        foreach (var rideMsg in Mounts.MountRides.SpawnMessages(wizard)) {
            actorRef.Tell(rideMsg);
        }

        // A wizard playing as their pet looks like it to players who arrive later too.
        if (Commands.Protocols.CommandPetFormProtocol.LookMessage(wizard) is { } petLook) {
            actorRef.Tell(petLook);
        }

        // A wizard in a Beastmoon form looks like their beast to them too.
        foreach (var beastLook in Battlegrounds.BeastForm.LookMessages(wizard)) {
            actorRef.Tell(beastLook);
        }
    }

    private void SendTeleportEffects() {
        var wizard = GetActiveWizard();
        var now = DateTimeOffset.UtcNow;

        SendCantGoHomeEffect(now);

        // what does this do? who knows! its probably important.
        var enterState = new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = wizard.GameObject.m_globalID,
            State = StringHash.Compute("Teleport"),
        };
        var broadcastWrapper = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = enterState,
            Selfless = false,
        };
        ReceiveZoneBroadcast(broadcastWrapper);

        SendRecallHomeEffect(now);
    }

    private void SendCantGoHomeEffect(DateTimeOffset unixTimeStart) {
        var wizard = GetActiveWizard();
        NamedEffect effect = new NamedEffect {
            m_effectNameID = StringHash.Compute("CantGoHome"),
            m_endTime = (uint) unixTimeStart.AddSeconds(30).ToUnixTimeSeconds(),
            m_internalID = wizard.NextEffectId(),
        };

        wizard.GameEffects.Add(effect);

        var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_zoneObjectSerializer.Serialize(effect, flags, out var serializedEffect)) {
            Logger.Error("Failed to serialize game object for {0}",
                Logger.Args(wizard.CharId));

            return;
        }

        var addEffect = new GAME_5_PROTOCOL.MSG_ADDEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            EffectData = serializedEffect
        };

        SendToSocket(addEffect);
    }

    private void SendRecallHomeEffect(DateTimeOffset time) {
        var wizard = GetActiveWizard();

        // on live servers, the end time is 200 seconds from the time gohome is sent. i still have no clue why.
        // also on live servers, when teleporting in zone, it will send the effects like 3 times. i also have no clue on this either.
        var effect = new NamedEffect {
            m_effectNameID = StringHash.Compute("RecallHome"),
            m_endTime = (uint) time.AddSeconds(2).ToUnixTimeSeconds(),
            m_internalID = wizard.NextEffectId(),
        };

        wizard.GameEffects.Add(effect);

        var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_effectSerializer.Serialize(effect, flags, out var serializedEffect)) {
            Logger.Error("Failed to serialize game object for {0}",
                Logger.Args(wizard.CharId));

            return;
        }

        var addEffect = new GAME_5_PROTOCOL.MSG_ADDEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            EffectData = serializedEffect
        };
        var broadcastWrapper = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = addEffect,
            Selfless = false,
        };
        ReceiveZoneBroadcast(broadcastWrapper);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_CANCELSIGILENTRY))]
    private void ReceiveCancelSigilEntry(ZONE_102_PROTOCOL.MSG_CANCELSIGILENTRY message)
        => CancelSigilCountdown(silent: true);

    private void CancelSigilCountdown(bool silent = false) {
        var entry = _activeSigilEntry;
        _activeSigilEntry = null;
        Timers.Cancel(SIGIL_ENTER_TIMER_KEY);

        if (entry is null) {
            return;
        }

        // A hatchery pad keeps counting down while anyone is on it; the pad ends it when the last player leaves.
        if (!entry.NoSigil && entry.OnFailed is not CHARACTER_103_PROTOCOL.MSG_HATCHTRIPFAILED) {
            SendSigilTimer(new WIZARD_12_PROTOCOL.MSG_MINIGAMETIMEREND { SigilGID = entry.SigilGID });
        }

        // Give the player their mount back.
        SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ENFORCEINTERIORMOUNT());

        if (silent) {
            Logger.Information("{0} countdown cancelled to start another.", Logger.Args(SigilLogName(entry)));

            return;
        }

        Logger.Information("{0} countdown cancelled (stepped off pad)", Logger.Args(SigilLogName(entry)));
        TellSigilFailed(entry, CHARACTER_103_PROTOCOL.HatchTripFailure.Cancelled, "stepped off the pad");
    }

    private void SnapPlayerToSigilFace(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry) {
        var gameObj = GetActiveGameObject();
        var wizard = GetActiveWizard();
        if (gameObj is null || wizard is null) {
            return;
        }

        var pad = Util.GetVectorFromCompactString(entry.SigilLoc);
        float faceX, faceY, faceZ = pad.Z, faceYaw;
        if (entry.SnapToCentre) {
            faceX = pad.X;
            faceY = pad.Y;
            faceYaw = gameObj.m_orientation.Z;
        }
        else if (TryGetSigilFaceSlot(entry, out var slotPos, out var slotYaw)) {
            faceX = slotPos.X;
            faceY = slotPos.Y;
            faceZ = slotPos.Z;
            faceYaw = slotYaw;
        }
        else {
            // Fallback: offset off the pad centre toward where the player approached from, facing centre.
            var here = wizard.Location;
            double dx = here.X - pad.X, dy = here.Y - pad.Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            const double SIGIL_FACE_OFFSET = 220.0;
            double ox, oy;
            if (len > 1.0) {
                ox = dx / len * SIGIL_FACE_OFFSET;
                oy = dy / len * SIGIL_FACE_OFFSET;
            }
            else {
                ox = -Math.Cos(pad.W) * SIGIL_FACE_OFFSET;
                oy = -Math.Sin(pad.W) * SIGIL_FACE_OFFSET;
            }

            faceX = (float) (pad.X + ox);
            faceY = (float) (pad.Y + oy);
            double yaw = Math.Atan2(-oy, -ox);
            yaw = (2 * Math.PI) - yaw - SIGIL_YAW_ERROR_COMPENSATION;
            if (yaw < 0) {
                yaw += 2 * Math.PI;
            }

            faceYaw = (float) yaw;
        }

        // Broadcast the slide (Selfless=false so the player sees their own drag-in) + set authoritative pos.
        ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = new WIZARD_12_PROTOCOL.MSG_AGGRO {
                GlobalID = gameObj.m_globalID,
                LocX = faceX,
                LocY = faceY,
                LocZ = faceZ,
                Yaw = faceYaw,
            },
            Selfless = false,
        });
        gameObj.m_location = new Imcodec.Math.Vector3(faceX, faceY, faceZ);
        gameObj.m_orientation = new Imcodec.Math.Vector3(0, 0, faceYaw);
    }

    private static bool TryGetSigilFaceSlot(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry,
                                            out Imcodec.Math.Vector3 pos, out float yaw) {
        pos = default;
        yaw = 0f;
        if (string.IsNullOrEmpty(entry.SigilType) || string.IsNullOrEmpty(entry.SigilLoc)) {
            return false;
        }

        var template = SigilFactory.GetSigilTemplate(entry.SigilType);
        var subCircles = template?.m_subCircles;
        if (subCircles is null || subCircles.Count == 0) {
            return false;
        }

        // Player faces only (dungeon-entry sigils shouldn't carry monster circles, but filter defensively).
        var playerSlots = new List<SigilSubCircle>();
        foreach (var sc in subCircles) {
            if (sc is null || sc.m_locationType == "MonsterCircle") {
                continue;
            }

            playerSlots.Add(sc);
        }
        if (playerSlots.Count == 0) {
            return false;
        }

        var slot = playerSlots[Math.Clamp(entry.FaceSlot, 0, playerSlots.Count - 1)];
        var pad = Util.GetVectorFromCompactString(entry.SigilLoc);

        double sigilRotation = pad.W;
        if (sigilRotation < 0) {
            sigilRotation += 2 * Math.PI;
        }

        double rotationRadians = slot.m_rotation * (Math.PI / 180.0);
        // A smaller pad (a housing gauntlet's, HouseGauntlets) has its circles nearer its centre.
        double slotRadius = slot.m_radius * (entry.SigilScale > 0 ? entry.SigilScale : 1.0);
        double sx = pad.X + (slotRadius * Math.Cos(rotationRadians - sigilRotation));
        double sy = pad.Y + (slotRadius * Math.Sin(rotationRadians - sigilRotation));

        double faceYaw = Math.Atan2(pad.Y - sy, pad.X - sx);
        faceYaw = (2 * Math.PI) - faceYaw - SIGIL_YAW_ERROR_COMPENSATION;
        if (faceYaw < 0) {
            faceYaw += 2 * Math.PI;
        }

        pos = new Imcodec.Math.Vector3((float) sx, (float) sy, pad.Z);
        yaw = (float) faceYaw;

        return true;
    }

}
