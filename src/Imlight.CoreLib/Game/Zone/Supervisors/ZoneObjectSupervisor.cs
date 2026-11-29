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
using System.Linq;
using Akka.Actor;
using Imcodec.Math;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Quests;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Zone.Supervisors;

/// <summary>
/// Exists as a child actor of a <see cref="Zone"/> and is the supervisor 
/// for any objects that are created within the zone.
/// <remarks>Initializes any <see cref="CoreObjectInfo"/> found within <see cref="ZoneData.m_objectList"/> field of the
/// given zone data.</remarks>
/// </summary>
/// <param name="zone">The zone that this supervisor is responsible for.</param>
internal sealed class ZoneObjectSupervisor(Core.Zone zone) : ZoneEntitySupervisor(zone) {

    // The zone's placed objects with the data to create one again; the actor is null while a trigger has it removed.
    private readonly List<PlacedObject> _placed = [];

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS))]
    public override void ReceiveZoneLoadResults(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS message) {
        // We only care about the ZoneData section of the message.
        var zoneData = message.ZoneData;

        // Initialize any objects found within the zone data.
        foreach (var objectInfo in zoneData.m_objectList) {
            if (!IsObjectEligibleForSpawn(objectInfo)) {
                continue;
            }

            // The same NPC is often placed twice in one spot, once per quest stage (each copy has its own spawn
            // requirements). Nothing here shows a copy to only some players, so keep just the first one.
            if (IsDuplicatePlacement(objectInfo)) {
                Logger.Debug("Skipped a second copy of {0} (template {1}) placed in the same spot.",
                    Logger.Args(objectInfo.m_zoneTag, objectInfo.m_templateID.Full));

                continue;
            }

            var template = (GameObjectTemplate) CoreObjectFactory.GetCoreTemplate(objectInfo.m_templateID);
            if (template is null) {
                Logger.Warning("Could not create {0} because template ID {1} was not found.",
                    Logger.Args(objectInfo.m_zoneTag, objectInfo.m_templateID.Full));

                continue;
            }

            if (IsUnusedEditorStandIn(template)) {
                Logger.Debug("Zone {0}: left out the editor stand-in {1} (template {2}); the live game does not show it.",
                    Logger.Args(Zone.ZonePath, (string) template.m_objectName, objectInfo.m_templateID.Full));

                continue;
            }

            // Its state set, so a quest that changes it plays the animation on the way (States/StateTransitions).
            Imlight.CoreLib.Game.States.StateTransitions.Note(Zone.ZonePath, objectInfo.m_zoneTag, template);

            var coreObject = Make(objectInfo, template);
            if (coreObject is null) {
                Logger.Warning("Could not finalize CoreObject {0} with template ID {1}.",
                    Logger.Args(objectInfo.m_zoneTag, objectInfo.m_templateID.Full));

                continue;
            }

            // One the On and Off tab turned off (TurnedOff) is kept without an entity, so it can come back.
            if (IsOff(objectInfo)) {
                _placed.Add(new PlacedObject(objectInfo, template, coreObject, null) { Off = true });

                continue;
            }

            // Determine if this is a critical object.
            // If so, register it with the Zone.
            if (IsCriticalObject(template)) {
                RegisterCriticalObject(coreObject.m_globalID);
            }

            var actor = CreateEntityActor(coreObject, template, objectInfo);
            _placed.Add(new PlacedObject(objectInfo, template, coreObject, actor));
        }

        ReportLoadedWhenEntitiesLoad();
    }

    // The server's copy of a placed object. One the game also builds itself from its zone file, at the same spot, takes the
    // id the game gives its own copy (ClientBuiltObjects), so everything the server sends about it (a removal, a state, an
    // interaction) reaches the object the player sees, and no second copy is sent while the game has its own (ClientCopies).
    private CoreObject Make(CoreObjectInfo info, GameObjectTemplate template) {
        var coreObject = CoreObjectFactory.FinalizeCoreObject(info, template);
        if (coreObject is not null
            && Imlight.CoreLib.Game.Zone.Core.ClientBuiltObjects.TryGlobalId(Zone.ZonePath, Zone.DynamicZoneId, info, out var id)) {
            coreObject.m_globalID = id;
        }

        return coreObject;
    }

    // The most walls one by-name removal may take (ReceiveRemoveTriggerObject).
    private const int MAX_BY_NAME = 3;

    private const float DUPLICATE_DISTANCE = 15.0f;

    private bool IsDuplicatePlacement(CoreObjectInfo objectInfo)
        => objectInfo.m_spawnRequirements is not null
           && _placed.Any(p => p.Info.m_templateID.Full == objectInfo.m_templateID.Full
                               && Distance(p.Info.m_location, objectInfo.m_location) < DUPLICATE_DISTANCE);

    private static float Distance(Vector3 a, Vector3 b) {
        var x = a.X - b.X;
        var y = a.Y - b.Y;
        var z = a.Z - b.Z;

        return MathF.Sqrt((x * x) + (y * y) + (z * z));
    }

    private static bool IsObjectEligibleForSpawn(CoreObjectInfo objectInfo) {
        if (objectInfo is null) {
            return false;
        }

        // Do not spawn combat sigils within this supervisor.
        if (objectInfo is CombatSigilObjectInfo) {
            return false;
        }

        // Dungeon-entry sigil pads spawn within ZoneSigilSupervisor.
        if (objectInfo is MinigameSigilInfo) {
            return false;
        }

        return true;
    }

    /*
     * EDITOR STAND-INS The zone editor's placeholders (template adjective "EditorOnly", with a DeletedBehavior) are left
     * in the zone files but never shown by the live game. The Labyrinth's Detention tower 4 keeps
     * "DS-StandIn-VladimirDarkflame", a boss looking Vladimir Darkflame, a step from the real one, so players saw his
     * boss form before they could talk to him. Others: WC-StandIn-Glowstorm, DS-StandIn-SylviaDrake,
     * KR-Standin-Spider_Giant_A. A stand-in a quest talks to stays (Lemuria's Standin-Bantam_02, Krokotopia's
     * StandIn-DrakeLockley and StandIn-Pork).
     */
    private static bool IsUnusedEditorStandIn(GameObjectTemplate template) {
        var adjectives = template.m_adjectiveList;
        if (adjectives is null || !adjectives.Any(a => string.Equals(a, "EditorOnly", StringComparison.OrdinalIgnoreCase))) {
            return false;
        }

        if (template.m_behaviors is null
            || !template.m_behaviors.Any(b => b is not null && (string) b.m_behaviorName == "DeletedBehavior")) {
            return false;
        }

        return !Imlight.CoreLib.Game.Zone.Components.InteractPersonaGoalComponent.ShouldAttachToEntity(template);
    }

    private static bool IsCriticalObject(CoreTemplate template) {
        if (template is not GameObjectTemplate goTemplate) {
            return false;
        }

        // Check if the adjectives contain "Critical."
        var adjectives = goTemplate.m_adjectiveList;
        return adjectives is not null
            && adjectives.Any(adj => string.Equals(adj, "Critical", StringComparison.OrdinalIgnoreCase));
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SPAWNENTITY))]
    private void ReceiveSpawnEntity(ZONE_102_PROTOCOL.MSG_SPAWNENTITY message) {
        var coreObject = message.CoreObject;
        var template = message.Template;

        var objectActor = CreateEntityActor(coreObject, template, null);
        if (objectActor is null) {
            Logger.Error("Failed to spawn entity from MSG_SPAWNENTITY.");
            return;
        }

        // Spawned entities (summoned pets) can be stopped while the zone lives on.
        Context.Watch(objectActor);

        // Reply with the created entity.
        var rsp = new ZONE_102_PROTOCOL.MSG_SPAWNENTITYRSP {
            EntityActor = objectActor,
            SpawnedObject = coreObject
        };
        Sender.Tell(rsp);
    }

    // An object a spiraldb-extra/ZoneObjects file (or the Customs tab's placements) added or removed while the zone runs.
    private int _addedWhileRunning;

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEOBJECTSCHANGED))]
    public override void ReceiveZoneObjectsChanged(ZONE_102_PROTOCOL.MSG_ZONEOBJECTSCHANGED message) {
        base.ReceiveZoneObjectsChanged(message);
        if (message.SwitchesChanged) {
            ApplySwitches();

            return;
        }

        if (message.OwnMovesChanged) {
            ApplyOwnMoves();

            return;
        }

        foreach (var placed in _placed.Where(p => message.Removed.Contains(p.Object.m_globalID.Full)).ToList()) {
            if (placed.Actor is not null) {
                RemoveEntity(placed.Actor, placed.Object);
            }

            _placed.Remove(placed);
        }

        foreach (var objectInfo in message.Added) {
            // Sigil pads and battle circles are ZoneSigilSupervisor's (round 8 logged every gauntlet pad here as not made,
            // though ZoneSigilSupervisor made it).
            if (!IsObjectEligibleForSpawn(objectInfo)) {
                continue;
            }

            if (CoreObjectFactory.GetCoreTemplate(objectInfo.m_templateID) is not GameObjectTemplate template
                || CoreObjectFactory.FinalizeCoreObject(objectInfo, template) is not { } coreObject) {
                Logger.Warning("Zone {0}: the added object {1} (template {2}) could not be made.",
                    Logger.Args(Zone.ZoneName, objectInfo?.m_zoneTag, objectInfo?.m_templateID.Full));

                continue;
            }

            if (IsOff(objectInfo)) {
                _placed.Add(new PlacedObject(objectInfo, template, coreObject, null) { Off = true });

                continue;
            }

            var actor = CreateEntityActor(coreObject, template, objectInfo, $"_{++_addedWhileRunning}");
            _placed.Add(new PlacedObject(objectInfo, template, coreObject, actor));
        }
    }

    // Blood Moon moved some of the zone's own objects (ZoneMoves): each one that changed place leaves the players and comes
    // back at its new place (one that is off or taken away by a trigger just keeps the new place for when it returns).
    private void ApplyOwnMoves() {
        var moved = 0;
        foreach (var placed in _placed) {
            if (!Imlight.CoreLib.Game.Zone.Core.ZoneMoves.Apply(placed.Info) || placed.Actor is null) {
                continue;
            }

            RemoveEntity(placed.Actor, placed.Object);
            placed.Object = Make(placed.Info, placed.Template);
            placed.Actor = placed.Object is null ? null : CreateEntityActor(placed.Object, placed.Template, placed.Info, $"_{++_addedWhileRunning}");
            moved++;
        }

        if (moved > 0) {
            Logger.Information("Zone {0}: {1} of its own objects moved (Blood Moon).", Logger.Args(Zone.ZonePath, moved));
        }
    }

    private static bool IsOff(CoreObjectInfo info)
        => Imlight.CoreLib.Game.World.TurnedOff.IsObjectOff(info.m_templateID.Full, info.m_zoneTag);

    // The On and Off switches changed (TurnedOff): an object now off leaves the players, one on again comes back (unless a
    // trigger has it taken away).
    private void ApplySwitches() {
        var gone = 0;
        var back = 0;
        foreach (var placed in _placed) {
            var off = IsOff(placed.Info);
            if (off == placed.Off) {
                continue;
            }

            placed.Off = off;
            if (off && placed.Actor is not null) {
                RemoveEntity(placed.Actor, placed.Object);
                placed.Actor = null;
                gone++;
            }
            else if (!off && placed.Actor is null && !placed.TriggerRemoved) {
                placed.Object = Make(placed.Info, placed.Template);
                placed.Actor = CreateEntityActor(placed.Object, placed.Template, placed.Info, $"_{++_addedWhileRunning}");
                back++;
            }
        }

        if (gone + back > 0) {
            Logger.Information("Zone {0}: {1} objects turned off and {2} turned on again.", Logger.Args(Zone.ZonePath, gone, back));
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_REMOVETRIGGEROBJECT))]
    private void ReceiveRemoveTriggerObject(ZONE_102_PROTOCOL.MSG_REMOVETRIGGEROBJECT message) {
        // A trigger that names a wall by a name no placed object carries ("...Collision" when the zone placed "..._Col"):
        // the walls of the zone that share a name word with it go instead (MoMisGrand, #1747). Guarded: only walls tied to
        // the asked name by a word that names the thing, at most MAX_BY_NAME of them, and every one is logged, so a trigger
        // can never take every gate and wall of a zone away.
        var requested = message.ObjectName?.ToString();
        if (!string.IsNullOrEmpty(requested)
            && QuestLeftovers.LooksLikeBlocker(requested)
            && !_placed.Any(p => IsNamed(p, requested))) {
            var byName = _placed.Where(p =>
                    p.Actor is not null
                    && p.Info?.m_zoneTag is { Length: > 0 } tag
                    && (tag.ToString().Contains("Collision", StringComparison.OrdinalIgnoreCase)
                        || tag.ToString().Contains("Barrier", StringComparison.OrdinalIgnoreCase)
                        || tag.ToString().Contains("Blocker", StringComparison.OrdinalIgnoreCase)
                        || tag.ToString().Contains("Gate", StringComparison.OrdinalIgnoreCase))
                    && QuestLeftovers.SharesNameWord(requested, tag.ToString()))
                .ToList();
            if (byName.Count > MAX_BY_NAME) {
                Logger.Warning("Zone {0}: a trigger asked to remove {1}, which is not placed; {2} walls share its name, too many to guess, so none goes.",
                    Logger.Args(Zone.ZonePath, requested, byName.Count));
            }
            else {
                foreach (var placed in byName) {
                    Logger.Information("Zone {0}: a trigger asked to remove {1}, which is not placed; {2} goes in its place (by name).",
                        Logger.Args(Zone.ZonePath, requested, placed.Info.m_zoneTag));
                    placed.TriggerRemoved = true;
                    ZoneRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                        Message = new GAME_5_PROTOCOL.MSG_REMOVEOBJECT { GameObjectID = placed.Object.m_globalID },
                        Targets = ZoneBroadcastTarget.Players,
                    });
                    ZoneRef.Tell(new ZONE_102_PROTOCOL.MSG_RELEASEMOBILEID { MobileId = placed.Object.m_nMobileID });
                    EntityActors.Remove(placed.Actor);
                    Context.Stop(placed.Actor);
                    placed.Actor = null;
                }
            }
        }

        foreach (var placed in _placed.Where(p => IsNamed(p, message.ObjectName))) {
            placed.TriggerRemoved = true;
            if (placed.Actor is null) {
                continue;
            }

            ZoneRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = new GAME_5_PROTOCOL.MSG_REMOVEOBJECT { GameObjectID = placed.Object.m_globalID },
                Targets = ZoneBroadcastTarget.Players,
            });
            ZoneRef.Tell(new ZONE_102_PROTOCOL.MSG_RELEASEMOBILEID { MobileId = placed.Object.m_nMobileID });

            EntityActors.Remove(placed.Actor);
            Context.Stop(placed.Actor);
            placed.Actor = null;
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDTRIGGEROBJECT))]
    private void ReceiveAddTriggerObject(ZONE_102_PROTOCOL.MSG_ADDTRIGGEROBJECT message) {
        var named = _placed.Where(p => IsNamed(p, message.ObjectName)).ToList();
        if (named.Count == 0) {
            return;
        }

        // The object comes back in the state the result names; one that never left takes it as a state change.
        if (!string.IsNullOrEmpty(message.StateName)) {
            Zone.ScriptState.SetObjectState(message.ObjectName, message.StateName);
        }

        foreach (var placed in named) {
            placed.TriggerRemoved = false;
            if (placed.Off) {
                continue;
            }

            if (placed.Actor is null) {
                placed.Object = Make(placed.Info, placed.Template);
                placed.Actor = CreateEntityActor(placed.Object, placed.Template, placed.Info);
            }
            else if (!string.IsNullOrEmpty(message.StateName)) {
                ZoneRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                    Messages = [new ZONE_102_PROTOCOL.MSG_ENTERSTATE {
                        ObjectName = message.ObjectName,
                        StateName = message.StateName,
                        ExclusiveToSender = false,
                    }],
                    Targets = ZoneBroadcastTarget.Objects,
                });
            }
        }
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_SPAWNHOUSETRAINER))]
    private void ReceiveSpawnHouseTrainer(SERVICE_101_PROTOCOL.MSG_SPAWNHOUSETRAINER message) {
        // Every visitor entering asks for the house's trainers; one already standing is kept.
        if (_placed.Any(p => p.Actor is not null && IsNamed(p, message.Tag))) {
            return;
        }

        // The same message brings the sellers of seller furniture (HouseVendors).
        // The same message brings the banks of bank chests (HouseBanks).
        var created = Imlight.CoreLib.Game.Bank.HouseBanks.IsBankTag(message.Tag)
            ? Imlight.CoreLib.Game.Bank.HouseBanks.TryCreate(message, out var info, out var trainer, out var template)
            : Imlight.CoreLib.Game.World.HouseVendors.IsVendorTag(message.Tag)
            ? Imlight.CoreLib.Game.World.HouseVendors.TryCreate(message, out info, out trainer, out template)
            : Imlight.CoreLib.Game.World.HouseTrainers.TryCreate(message, out info, out trainer, out template);
        if (created) {
            _placed.Add(new PlacedObject(info, template, trainer, CreateEntityActor(trainer, template, info)));
        }
    }

    [MessageHandler(typeof(Terminated))]
    private void ReceiveEntityTerminated(Terminated message)
        => EntityActors.Remove(message.ActorRef);

    private static bool IsNamed(PlacedObject placed, string zoneTag)
        => string.Equals(placed.Info.m_zoneTag, zoneTag, StringComparison.OrdinalIgnoreCase);

    private void RegisterCriticalObject(GID id) {
        var msg = new ZONE_102_PROTOCOL.MSG_REGISTERCRITICALOBJECT {
            ObjectID = id
        };

        base.ZoneRef.Tell(msg);
    }

    private sealed class PlacedObject(CoreObjectInfo info, GameObjectTemplate template, CoreObject coreObject, IActorRef actor) {

        public CoreObjectInfo Info { get; } = info;
        public GameObjectTemplate Template { get; } = template;
        public CoreObject Object { get; set; } = coreObject;
        public IActorRef Actor { get; set; } = actor;
        // Taken away by a trigger, and turned off on the On and Off tab: it has an entity only when it is neither.
        public bool TriggerRemoved { get; set; }
        public bool Off { get; set; }

    }

}
