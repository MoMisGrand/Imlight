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
 * INTERACT SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages player interactions with game world objects, NPCs, and services, 
 * handling complex interaction routing mechanisms.
 * 
 * USAGE EXAMPLE:
 * Internal service processing player interaction messages within 
 * the game server session.
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 3/18/2025
 */

using System;
using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Services;

internal class InteractService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const string DIALOG_ENTRY_EVENT_COMPLETION = "ENTRY";

    // The NPC the player last used, so its options can be sent again once its dialog or shop closes.
    private IActorRef _lastInteractedNpc;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new InteractService(parentActor));

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG))]
    private void ReceiveCompleteDialog(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG message) {
        // "ENTRY" reports an event part way through a dialog; anything else means the dialog closed.
        string completionType = message.CompletionType;
        if (!string.Equals(completionType, DIALOG_ENTRY_EVENT_COMPLETION, StringComparison.OrdinalIgnoreCase)) {
            RefreshLastInteractedNpc();
        }
    }

    [MessageHandler(typeof(QUEST_MESSAGES_52_PROTOCOL.MSG_COMPLETEPERSONA))]
    private void ReceiveCompletePersona(QUEST_MESSAGES_52_PROTOCOL.MSG_COMPLETEPERSONA message)
        => RefreshLastInteractedNpc();

    private void RefreshLastInteractedNpc() {
        _lastInteractedNpc?.Tell(new ZONE_102_PROTOCOL.MSG_REFRESHSERVICEOPTIONS {
            PlayerActor = SessionActor.ActorRef,
        });
    }

    [MessageHandler(typeof(QUEST_MESSAGES_52_PROTOCOL.MSG_INTERACTNPC))]
    private void ReceiveNpcInteract(QUEST_MESSAGES_52_PROTOCOL.MSG_INTERACTNPC message) {
        var wizard = GetActiveWizard();

        // A player is closing their shop
        if (message.ServiceName == "") {
            CloseShop(wizard.GameObjectID);
            RefreshLastInteractedNpc();
            return;
        }

        // RequestedSigilMode: 2 when a dungeon sigil is pressed with the game's Advanced Mode button on (Game/World/AdvancedMode).
        HandleInteraction(message, msg => msg.GlobalID, msg => msg.ServiceName, msg => msg.ServiceIndex, message.RequestedSigilMode);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_INTERACTOPTION))]
    private void ReceiveInteractOption(GAME_5_PROTOCOL.MSG_INTERACTOPTION message)
        => HandleInteraction(message, msg => msg.ObjectID, msg => "Interact", msg => (uint) msg.OptionIndex);

    // Objects pressed that the zone did not find, with the time of the first such press (see HandleInteraction).
    private readonly System.Collections.Generic.Dictionary<ulong, DateTime> _unknownPresses = [];
    private static readonly TimeSpan UNKNOWN_AGAIN_AFTER = TimeSpan.FromSeconds(5);

    private void HandleInteraction<T>(T message, Func<T, ulong> getObjectId, Func<T, string> getServiceName, Func<T, uint> getServiceIndex,
                                      uint requestedSigilMode = 0) {
        var wizard = GetActiveWizard();

        // A group mate's mount with a free seat: MountRideService answers that one.
        if (Mounts.MountRides.IsDriverObject(getObjectId(message))) {
            return;
        }

        // Search for the interaction object.
        var npc = GetZoneObject(getObjectId(message));
        if (npc == null) {
            Logger.Error("{0} searched for NPC by global ID {1} but one was not found",
                Logger.Args(wizard.CharId, getObjectId(message)));

            // The game still holds an object this zone does not have (seen after a server restart: presses on a
            // hatchery sigil went to an old copy and did nothing). Drop it so the real one is used. Furniture is no
            // zone object either (a crafting station's click is handled by HousingService); it stays.
            var unknownId = getObjectId(message);
            if (Housing.HousingGids.IsHousingObject(unknownId)) {
                return;
            }

            // A zone that is busy (still starting up after a restart) answers too late, which looks the same as no object:
            // the Brazier of Dawn (PL-FROZ-MAIN-005) was taken off the screen that way and could not be used (2026-11-28).
            // So only a second press on the same object, a few seconds later, that still finds nothing removes it.
            var now = DateTime.UtcNow;
            var pressedBefore = _unknownPresses.TryGetValue(unknownId, out var first) && now - first >= UNKNOWN_AGAIN_AFTER;
            if (!_unknownPresses.ContainsKey(unknownId)) {
                _unknownPresses[unknownId] = now;
            }

            if (pressedBefore && (unknownId <= 2 || !TryGetOnlinePlayer(unknownId - 2, out _))) {
                _unknownPresses.Remove(unknownId);
                SendToSocket(new GAME_5_PROTOCOL.MSG_REMOVEOBJECT { GameObjectID = unknownId });
            }

            return;
        }

        // Check if the interacted object contains a service memento component.
        var serviceMementoComponent = npc.GetComponentOfType<InteractServiceMementoComponent>();
        if (serviceMementoComponent == null) {
            Logger.Error("{0} interacted with NPC {1} but it does not contain a service memento component",
                Logger.Args(wizard.CharId, getObjectId(message)));

            return;
        }

        var actor = SessionActor.ActorRef;
        var gameObj = GetActiveGameObject();

        // Inform the service memento component that the player is interacting with it.
        var msg = new ZONE_102_PROTOCOL.MSG_ZONEINTERACTION {
            GlobalID = getObjectId(message),
            ServiceName = getServiceName(message),
            ServiceIndex = getServiceIndex(message),
            PlayerActor = actor,
            PlayerCharacter = wizard,
            PlayerObject = gameObj,
            RequestedSigilMode = requestedSigilMode,
        };
        serviceMementoComponent.ActorRef.Tell(msg);
        _lastInteractedNpc = serviceMementoComponent.ActorRef;
    }

    private void CloseShop(ulong gameObjectId) {
        var enableMovementStateMsg = new GAME_5_PROTOCOL.MSG_ENTERSTATE() {
            GameObjectID = gameObjectId,
            State = StringHash.Compute("Moving"),
            IgnoreIfCurrentStateIsOff = 1
        };
        ZoneBroadcast(enableMovementStateMsg, false);

        var clearWizBangMsg = new GAME_5_PROTOCOL.MSG_WIZBANG() {
            GameObjectID = gameObjectId,
            WizBangID = (uint) WizBangs.None
        };
        ZoneBroadcast(clearWizBangMsg, false);
    }

}
