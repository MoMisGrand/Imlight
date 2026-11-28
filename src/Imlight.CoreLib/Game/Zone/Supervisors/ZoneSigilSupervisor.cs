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

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.Math;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.PvP;
using Imlight.CoreLib.Game.PvP.Arena;
using Imlight.CoreLib.Game.Sigils;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Game.Zone.Core;

namespace Imlight.CoreLib.Game.Zone.Supervisors;

/// <summary>
/// This class is responsible for managing the sigils within a zone. It handles the
/// loading of sigils, their initialization, and the forwarding of messages to them.
/// </summary>
internal sealed class ZoneSigilSupervisor(Core.Zone zone) : ZoneEntitySupervisor(zone) {

    private readonly Dictionary<CoreObject, IActorRef> _sigils = [];
    // How far a battle may start from the wizard when the closest circle is busy.
    private const float MAX_FREE_CIRCLE_DISTANCE = 2000f;
    private readonly Dictionary<IActorRef, ulong> _pvpSigilObjectIds = [];
    
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS))]
    public override void ReceiveZoneLoadResults(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS message) {
        // We only care about the ZoneData section of the message.
        var zoneData = message.ZoneData;

        foreach (var objectInfo in zoneData.m_objectList) {
            if (objectInfo is not MinigameSigilInfo) {
                continue;
            }

            CreatePad(objectInfo, "");
        }

        // Initialize any objects found within the zone data.
        foreach (var objectInfo in zoneData.m_objectList) {
            if (IsObjectEligibleForSpawn(objectInfo)) {
                CreateCircle(objectInfo, "");
            }
        }

        ReportLoadedWhenEntitiesLoad();
    }

    private void CreateCircle(CoreObjectInfo objectInfo, string nameSuffix) {
        var template = CoreObjectFactory.GetCoreTemplate(objectInfo.m_templateID) as GameObjectTemplate;
        if (template is null) {
            Logger.Warning("Combat sigil template {TemplateId} not found; skipping.",
                Logger.Args(objectInfo.m_templateID));

            return;
        }

        var coreObject = CoreObjectFactory.FinalizeCoreObject(objectInfo, template);
        if (coreObject is null) {
            Logger.Warning("Could not finalize combat sigil (template {TemplateId}); skipping.",
                Logger.Args(objectInfo.m_templateID));

            return;
        }

        // Sometimes the sigil may spawn in the ground.
        var newLoc = coreObject.m_location;
        newLoc.Z += 5;
        coreObject.m_location = newLoc;

        // Create the sigil actor and inform it of the details.
        var objectActor = CreateEntityActor(coreObject, template, objectInfo, nameSuffix);
        objectActor.Tell(new ZONE_102_PROTOCOL.MSG_SIGILDETAILS {
            CombatSigilObjectInfo = (CombatSigilObjectInfo) objectInfo,
        });

        _sigils.Add(coreObject, objectActor);
        _circles[coreObject.m_globalID.Full] = (objectActor, coreObject);
        if (SigilFactory.GetSigilTemplate(((CombatSigilObjectInfo) objectInfo).m_sigilType) is PvPCombatSigilTemplate) {
            _pvpSigilObjectIds.Add(objectActor, coreObject.m_globalID);
        }
    }

    private void CreatePad(CoreObjectInfo objectInfo, string nameSuffix) {
        var template = CoreObjectFactory.GetCoreTemplate(objectInfo.m_templateID) as GameObjectTemplate;
        if (template is null) {
            Logger.Warning("Dungeon sigil template {0} not found; skipping.",
                Logger.Args(objectInfo.m_templateID));

            return;
        }

        var coreObject = CoreObjectFactory.FinalizeCoreObject(objectInfo, template);
        if (coreObject is null) {
            Logger.Warning("Could not finalize dungeon sigil (template {0}); skipping.",
                Logger.Args(objectInfo.m_templateID));

            return;
        }

        // The pad octagon sits low and clips into the terrain; lift it like the combat sigils.
        var newLoc = coreObject.m_location;
        newLoc.Z += 5;
        coreObject.m_location = newLoc;

        _pads[coreObject.m_globalID.Full] = (CreateEntityActor(coreObject, template, objectInfo, nameSuffix), coreObject);
    }

    // The dungeon sigil pads, by global id, so one a spiraldb-extra/ZoneObjects change removes can be found.
    private readonly Dictionary<ulong, (IActorRef Actor, CoreObject Object)> _pads = [];

    // The battle circles, by global id, the same way.
    private readonly Dictionary<ulong, (IActorRef Actor, CoreObject Object)> _circles = [];
    private int _addedWhileRunning;

    // A dungeon sigil pad or battle circle added or removed while the zone runs; moved ones move themselves
    // (RenderComponent). Battle circles count at once too, no restart.
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEOBJECTSCHANGED))]
    public override void ReceiveZoneObjectsChanged(ZONE_102_PROTOCOL.MSG_ZONEOBJECTSCHANGED message) {
        base.ReceiveZoneObjectsChanged(message);

        foreach (var id in message.Removed) {
            if (_pads.Remove(id, out var pad)) {
                RemoveEntity(pad.Actor, pad.Object);
            }

            if (_circles.Remove(id, out var circle)) {
                _sigils.Remove(circle.Object);
                _pvpSigilObjectIds.Remove(circle.Actor);
                RemoveEntity(circle.Actor, circle.Object);
            }
        }

        foreach (var objectInfo in message.Added.OfType<MinigameSigilInfo>()) {
            // A pad the zone has already (a second visitor's house sends the same gauntlet pads) is kept.
            if (ZoneObjects.GlobalIdOf(objectInfo) is { } id && _pads.ContainsKey(id.Full)) {
                continue;
            }

            CreatePad(objectInfo, $"_{++_addedWhileRunning}");
        }

        foreach (var objectInfo in message.Added.Where(IsObjectEligibleForSpawn)) {
            CreateCircle(objectInfo, $"_{++_addedWhileRunning}");
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_REQUESTCOMBATSIGIL))]
    private void ReceiveRequestCombatSigil(ZONE_102_PROTOCOL.MSG_REQUESTCOMBATSIGIL message) {
        var firstParticipantObj = message.StartingParticipants.Values.First();

        // Find the sigil that is closest to the first participant. Forward the request to that sigil. One that had
        // a battle running already sent it back: the next closest free one near enough takes it, so a monster
        // touched beside a busy circle still fights.
        var busy = message.BusySigils;
        var closestSigil = _sigils
            .Where(x => !_pvpSigilObjectIds.ContainsKey(x.Value) && (busy is null || !busy.Contains(x.Value)))
            .OrderBy(x => Vector3.Distance(x.Key.m_location, firstParticipantObj.m_location))
            .FirstOrDefault();

        if (busy is { Count: > 0 } && (closestSigil.Value is null
            || Vector3.Distance(closestSigil.Key.m_location, firstParticipantObj.m_location) > MAX_FREE_CIRCLE_DISTANCE)) {
            Logger.Debug("Engage: {0} touched a monster but every battle circle near enough is busy ({1} busy).",
                Logger.Args(firstParticipantObj.m_debugName, busy.Count));

            return;
        }

        closestSigil.Value?.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_STARTPVPMATCH))]
    private void ReceiveStartPvPMatch(ZONE_102_PROTOCOL.MSG_STARTPVPMATCH message) {
        if (_pvpSigilObjectIds.Count == 0) {
            Logger.Error("Zone {ZoneName} has no PvP sigil; match {MatchId} cannot start.",
                Logger.Args(Zone.ZonePath, message.MatchId));

            PvPDirector.Instance?.Tell(new PVP_111_PROTOCOL.MSG_MATCHCANCELLED {
                MatchId = message.MatchId,
                Reason = PvPCancelReason.NoArena
            });

            return;
        }

        // Several sigils: the lowest object id hosts the match.
        _pvpSigilObjectIds.OrderBy(x => x.Value).First().Key.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_FORFEITPVPPARTICIPANT))]
    private void ReceiveForfeitPvPParticipant(ZONE_102_PROTOCOL.MSG_FORFEITPVPPARTICIPANT message) {
        foreach (var sigil in _pvpSigilObjectIds.Keys) {
            sigil.Forward(message);
        }
    }

    private static bool IsObjectEligibleForSpawn(CoreObjectInfo objectInfo) 
        => objectInfo is not null and CombatSigilObjectInfo;

}