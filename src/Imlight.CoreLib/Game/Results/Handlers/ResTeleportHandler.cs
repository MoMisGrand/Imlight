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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Battlegrounds;
using Imlight.CoreLib.Game.Events;
using Imlight.CoreLib.Game.Housing;
using Imlight.CoreLib.Game.Raids;
using Imlight.CoreLib.Game.Results.Contexts;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Results.Handlers;

internal sealed class ResTeleportHandler : BaseResultHandler<ResTeleport> {

    public override bool Execute(IResultContext context) {
        if (context.GetPlayerObj() is not WizClientObject playerObj) {
            return false;
        }

        // A player who spawned inside a door's volume would be sent straight back out of it.
        if (context.IsPlayerSpawn()) {
            return true;
        }

        var destinationZone = Result.m_destinationZone;
        var destinationLocation = Result.m_destinationLoc;

        // A teleport with no destination in a scene's script (its trigger fires on an event, not on walking into a
        // volume) places the wizard for the scene, in this zone: never a way out. The Temple of Light's
        // "Trigger-StartCinematic" ends with one; as a way out it threw the wizard out of the temple before Bat came.
        if (string.IsNullOrEmpty(destinationZone) && string.IsNullOrEmpty(destinationLocation)
            && context is GenericResultContext { TriggerName: { Length: > 0 } sceneTrigger }
            && context.GetZonePath() is { Length: > 0 } sceneZone
            && FiresOnlyOnEvents(sceneZone, sceneTrigger)) {
            if (SceneSpot(sceneZone) is { } sceneSpot) {
                Logger.Information("Teleport: scene trigger {0} in {1} names no destination; the wizard is placed at {2} for the scene.",
                    Logger.Args(sceneTrigger, sceneZone, sceneSpot));
                context.GetPlayerRef().Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                    DestinationZone = sceneZone,
                    DestinationLocation = sceneSpot,
                    SendToClient = true,
                    OwnerCharId = playerObj.m_characterId,
                });
            }
            else {
                Logger.Information("Teleport: scene trigger {0} in {1} names no destination and the zone has no spot for the scene; the wizard stays.",
                    Logger.Args(sceneTrigger, sceneZone));
            }

            return true;
        }

        // Only a way that names no destination (neither here nor in the stored teleports) is sent on to the quest's room: a
        // door with its own destination goes there. Replacing real destinations sent every door of a building to the
        // wizard's quest zone: the Thieves' Vault's way out went to the Aggrobah palace (2026-11-28).
        if (context is GenericResultContext { TriggerName: { } triggerName }
            && string.IsNullOrEmpty(destinationZone)
            && StoredTeleport(context) is null
            && context.GetZonePath() is { } forwardZone
            && forwardZone.Contains("/Interiors/", StringComparison.OrdinalIgnoreCase)
            && TryDungeonForwardGate(playerObj.m_characterId, forwardZone, triggerName)
            && ActiveDungeonRoom(context.GetPlayerRef(), forwardZone, playerObj.m_characterId, triggerName) is { } activeRoom) {
            Logger.Information("Dungeon room (A): trigger {0} in {1} names no destination; it goes forward to {2} ({3}) for {4}.",
                Logger.Args(triggerName, forwardZone, activeRoom.Zone, activeRoom.Location, playerObj.m_characterId));
            destinationZone = activeRoom.Zone;
            destinationLocation = activeRoom.Location;
        }

        // A clickable portal (Dragon's Roost's portal to the Academy) runs its own teleport, which names no destination:
        // the teleport stored under the portal's name (SpiralDB or spiraldb-extra/DungeonTeleports) says where it goes.
        if (string.IsNullOrEmpty(destinationZone) && StoredTeleport(context) is { } stored) {
            destinationZone = stored.m_destinationZone;
            destinationLocation = stored.m_destinationLoc;
        }

        // An airship flight (Marleybone's blimps to Chelsea Court and the Ironworks) teleports the player off at the end
        // of the trip, and names no destination either: it goes where the ride's own sign goes (RideZones). The players
        // sat on the blimp after it landed until they clicked the sign.
        if (string.IsNullOrEmpty(destinationZone)
            && Imlight.CoreLib.Game.World.RideZones.TryGetTripEnd(context.GetZonePath(), out var tripZone, out var tripLoc)) {
            destinationZone = tripZone;
            destinationLocation = tripLoc;
        }

        if (string.IsNullOrEmpty(destinationZone)) {
            if (context is GenericResultContext { TriggerName: { } roomTrigger }
                && !roomTrigger.Contains("Backdoor", StringComparison.OrdinalIgnoreCase)
                && !roomTrigger.Contains("Exit", StringComparison.OrdinalIgnoreCase)
                && IsForwardDungeonTrigger(roomTrigger)
                && ActiveDungeonRoom(context.GetPlayerRef(), context.GetZonePath(), playerObj.m_characterId) is { } roomTarget) {
                destinationZone = roomTarget.Zone;
                destinationLocation = roomTarget.Location;
                Logger.Information("Dungeon room (B): teleport trigger {0} in {1} names no destination; goes forward to {2} ({3}) for {4}.",
                    Logger.Args(roomTrigger, context.GetZonePath(), destinationZone, destinationLocation, playerObj.m_characterId));
            }

            // A raid's teleport pad names no destination either: it goes to the location at the pad's other end.
            if (context is GenericResultContext { TriggerName: { } padTriggerName }
                && Raids.Raids.TeleportTarget(context.GetZonePath(), padTriggerName) is { } padTarget) {
                return RaidResult.MoveTo(context, padTarget);
            }

            // So does a Beastmoon arena's (Game/Battlegrounds/BattlegroundTeleports.cs).
            if (context is GenericResultContext { TriggerName: { } bgTrigger }
                && Battlegrounds.BattlegroundTeleports.Target(context.GetZonePath(), bgTrigger) is { } bgTarget) {
                return RaidResult.MoveTo(context, bgTarget);
            }

            // The Deckathalon's tower floors name none either: their portals go up a floor or back to the arena.
            if (Events.Deckathalon.FloorTeleport(context.GetPlayerRef(), playerObj.m_characterId, context.GetZonePath(),
                    (context as GenericResultContext)?.TriggerName)) {
                return true;
            }

            // A teleport that belongs to a quest (its name carries the quest's code, or its requirements wait on the quest's
            // steps) goes where that quest goes on: the zone of the wizard's step now under way. On live KingsIsle's server
            // knows each such trigger's place; 168 triggers in the game's zones name none at all, and Ravenwood's tower
            // teleports for the school quests, MooShu's plague raid steps and more left the wizard standing (teleport
            // check, 2026-11-28).
            // A way whose name names a place of its own area goes there, whatever quest the wizard is on: Zruvan Grotto's
            // "Teleport location-ToScrollkeeper" is the House of Scrolls' door, the Chronocle Chamber's
            // "...-ToTimelessTower" its way back to the Timeless Tower. Only when exactly one place of the area fits
            // (2026-11-28).
            // A way whose zone has its landing spot under the same name ("Teleport_Up_5thFloor (1)" lands on the Beacon of
            // Hope's "Target_Up_5thFloor") goes to that spot in this zone. The stored teleports pair most such ways, but not
            // one with a copy number, which then went to the zone its name seemed to name.
            if (string.IsNullOrEmpty(destinationZone)
                && context is GenericResultContext { TriggerName: { Length: > 0 } spotTrigger }
                && LandingSpotNamedFor(context.GetZonePath(), spotTrigger) is { } landing) {
                Logger.Information("Teleport: trigger {0} in {1} names no destination; it lands on {2} in the same zone.",
                    Logger.Args(spotTrigger, context.GetZonePath(), landing));
                return RaidResult.MoveTo(context, landing);
            }

            if (string.IsNullOrEmpty(destinationZone)
                && context is GenericResultContext { TriggerName: { Length: > 0 } namedTrigger }
                && NamedPlaceInArea(context.GetZonePath(), namedTrigger) is { } namedZone) {
                destinationZone = namedZone;
                destinationLocation = "";
                Logger.Information("Teleport: trigger {0} in {1} names no destination; its name names {2} of the same area.",
                    Logger.Args(namedTrigger, context.GetZonePath(), namedZone));
            }

            if (string.IsNullOrEmpty(destinationZone)
                && context is GenericResultContext { TriggerName: { Length: > 0 } questTrigger }
                && QuestTriggerZone(context, questTrigger) is { } questZone) {
                destinationZone = questZone.Zone;
                destinationLocation = "";
                Logger.Information("Teleport: trigger {0} in {1} names no destination; it belongs to {2}, whose step is in {3}.",
                    Logger.Args(questTrigger, context.GetZonePath(), questZone.Quest, destinationZone));
            }

            // The exits of a house zone name no destination, so the player leaves to the hub of the house's world. Not
            // reached once a rule above found the destination: it overwrote it, so the dungeon-room rule (B) never took
            // anyone forward and those triggers counted as the way out (2026-11-28).
            if (string.IsNullOrEmpty(destinationZone)
                && !HouseExits.TryResolve(context.GetZonePath(), out destinationZone, out destinationLocation)) {
                // A dungeon's exit that names none takes the player back to where they were before the dungeon (their
                // session knows whether this zone is an instance and where that was). Some exits are not called Exit:
                // the Besieged Ship's is Teleport_2_Bale and the Hungry Lizard's "Teleport location", and they name no
                // spot either, so any such teleport inside an interior is its way out.
                var exitName = (context as GenericResultContext)?.TriggerName;
                var interiorWayOut = string.IsNullOrEmpty(Result.m_destinationLoc)
                    && (context.GetZonePath() ?? "").Contains("/Interiors/", StringComparison.OrdinalIgnoreCase);
                // The wizard's step is in another room or floor of this zone: there, not out (SameZoneStepSpot). A way on
                // is told by its name ("(1)", "Room", ...) or by the zone turning it on only partway through (after a
                // fight): Halls of Confusion's "Trigger" waits for Enable_Trigger, while its way out is on from the start.
                if (exitName is not null && interiorWayOut && !exitName.Contains("Exit", StringComparison.OrdinalIgnoreCase)
                    && (IsForwardDungeonTrigger(exitName) || TurnedOnLater(context.GetZonePath(), exitName))
                    && SameZoneStepSpot(context, playerObj) is { } floor) {
                    Logger.Information("Teleport: trigger {0} in {1} names no destination; the wizard's step is in this zone, so it goes to {2}.",
                        Logger.Args(exitName, context.GetZonePath(), floor.Name ?? floor.Spot));
                    if (floor.Name is not null) {
                        return RaidResult.MoveTo(context, floor.Name);
                    }

                    context.GetPlayerRef().Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                        DestinationZone = context.GetZonePath(),
                        DestinationLocation = floor.Spot,
                        SendToClient = true,
                        ByZoneDoor = true,
                        OwnerCharId = playerObj.m_characterId,
                    });
                    return true;
                }
                // An exit the zone opens only partway through (after its boss), on a quest whose last step was here and
                // whose next is elsewhere, leads on to that next step, not back the way the wizard came. The Beastman
                // Tunnels' "Trigger Exit" (EM_Z01_MountainPath) opens after the boss of EM-AERI-J-MAIN-006 step 12 and
                // leads on to Mountain Village's elevator for step 13; the way back put the wizard in the Stockade.
                if (exitName is not null && (exitName.Contains("Exit", StringComparison.OrdinalIgnoreCase) || interiorWayOut)
                    && TurnedOnLater(context.GetZonePath(), exitName)
                    && OnwardStep(context, playerObj) is { } onward) {
                    Logger.Information("Teleport: exit {0} of {1} opened partway through; {2} goes on in {3}, so it leads there ({4}).",
                        Logger.Args(exitName, context.GetZonePath(), onward.Quest, onward.Zone, onward.Location));
                    context.GetPlayerRef().Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                        DestinationZone = onward.Zone,
                        DestinationLocation = onward.Location,
                        SendToClient = true,
                        ByZoneDoor = true,
                        OwnerCharId = playerObj.m_characterId,
                    });
                    return true;
                }

                if (exitName is not null
                    && (exitName.Contains("Exit", StringComparison.OrdinalIgnoreCase) || interiorWayOut)) {
                    context.GetPlayerRef().Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                        LeaveInstance = true,
                        ByZoneDoor = true,
                        SendToClient = true,
                        OwnerCharId = playerObj.m_characterId,
                    });

                    return true;
                }

                Logger.Warning("A teleport in {0} names no destination zone; the player stays where they are.",
                    Logger.Args(context.GetZonePath()));

                return false;
            }
        }

        if (context is GenericResultContext { TriggerName: { Length: > 0 } padName }
            && string.Equals(destinationZone, context.GetZonePath(), StringComparison.OrdinalIgnoreCase)
            && PartnerArrival(destinationZone, padName, destinationLocation) is { } partnerSpot) {
            destinationLocation = partnerSpot;
        }

        var msg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = destinationZone,
            DestinationLocation = destinationLocation,
            SendToClient = true,
            ByZoneDoor = true,
            OwnerCharId = playerObj.m_characterId
        };

        context.GetPlayerRef().Tell(msg);

        return true;
    }

    /// <summary>
    /// A teleport inside an interior that names no destination, while the wizard's step is in this same zone but far from
    /// them (another floor): the zone's named spot nearest that step. Mongu Refuge's "Teleport location (1)" is the way up
    /// to Room02 for MR-RUBA-MAIN-003, but with no destination it counted as the way out and put the wizard outside
    /// (2026-11-28). When no named spot is near the step (Halls of Confusion has only "Start", MR-RUBA-MAIN-011), the
    /// step's own spot. Null when no step of the wizard's quests is here, or the spot is where they stand.
    /// </summary>
    private static (string Name, string Spot)? SameZoneStepSpot(IResultContext context, WizClientObject playerObj) {
        try {
            var zone = context.GetZonePath();
            if (string.IsNullOrEmpty(zone) || context.GetZoneActor() is not { } zoneActor || context.GetPlayerRef() is not { } playerRef) {
                return null;
            }

            var wizard = playerRef.Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD(),
                TimeSpan.FromMilliseconds(750)).Result?.Wizard;
            if (wizard?.QuestBehavior?.CurrentQuestInstances is null) {
                return null;
            }

            var here = playerObj.m_location;
            (float X, float Y, float Z)? target = null;
            foreach (var instance in wizard.QuestBehavior.CurrentQuestInstances.ToList()) {
                var quest = QuestTemplateCollection.GetQuestByName(instance.QuestName);
                foreach (var progress in instance.GoalProgress ?? []) {
                    if (!instance.IsGoalActive(progress.GoalName)
                        || quest?.m_goals?.FirstOrDefault(g => g is not null && g.m_goalName == progress.GoalName) is not { } goal) {
                        continue;
                    }

                    foreach (var (spotZone, spot) in Imlight.CoreLib.Game.Services.QuestArrowGoals.GetSpots(quest, goal)) {
                        var far = ((spot.X - here.X) * (spot.X - here.X)) + ((spot.Y - here.Y) * (spot.Y - here.Y));
                        if (string.Equals(spotZone, zone, StringComparison.OrdinalIgnoreCase)
                            && (MathF.Abs(spot.X) >= 1f || MathF.Abs(spot.Y) >= 1f) && far > 1000f * 1000f) {
                            target = (spot.X, spot.Y, spot.Z);
                        }
                    }
                }
            }

            if (target is not { } t) {
                return null;
            }

            var zoneData = zoneActor.Ask<ZONE_102_PROTOCOL.MSG_QUERYZONEDATARSP>(new ZONE_102_PROTOCOL.MSG_QUERYZONEDATA(),
                TimeSpan.FromSeconds(2)).Result?.ZoneData;
            var best = zoneData?.m_locationList?
                .Where(l => l is not null && !string.IsNullOrEmpty(l.m_locName))
                .OrderBy(l => ((l.m_location.X - t.X) * (l.m_location.X - t.X)) + ((l.m_location.Y - t.Y) * (l.m_location.Y - t.Y)))
                .FirstOrDefault();
            if (best is not null) {
                var fromStep = ((best.m_location.X - t.X) * (best.m_location.X - t.X)) + ((best.m_location.Y - t.Y) * (best.m_location.Y - t.Y));
                var fromHere = ((best.m_location.X - here.X) * (best.m_location.X - here.X)) + ((best.m_location.Y - here.Y) * (best.m_location.Y - here.Y));
                if (fromStep <= 1000f * 1000f && fromHere > 600f * 600f) {
                    return ((string) best.m_locName, null);
                }
            }

            // No named spot by the step: the step's own spot (the landing check moves the wizard off any wall there).
            return (null, string.Join(",", new[] { t.X, t.Y, t.Z, 0f }.Select(v => v.ToString(CultureInfo.InvariantCulture))));
        }
        catch (Exception e) {
            Logger.Debug("Teleport: no step spot in this zone: {0}", Logger.Args(e.Message));
            return null;
        }
    }
    /// <summary>
    /// The next place of a quest that just went through this zone: a quest of the wizard's whose step under way is in
    /// another zone while the step before it was here. Lands at that zone's named spot nearest the step (an arrival spot
    /// such as Mountain Village's "BeastmanElevator"), else beside the step's own spot. Null when no quest goes on like that.
    /// </summary>
    private static (string Quest, string Zone, string Location)? OnwardStep(IResultContext context, WizClientObject playerObj) {
        try {
            var zone = context.GetZonePath();
            if (string.IsNullOrEmpty(zone) || context.GetPlayerRef() is not { } playerRef) {
                return null;
            }

            var wizard = playerRef.Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD(),
                TimeSpan.FromMilliseconds(750)).Result?.Wizard;
            return OnwardStepOf(zone, wizard);
        }
        catch (Exception e) {
            Logger.Debug("Teleport: no onward step: {0}", Logger.Args(e.Message));
        }

        return null;
    }

    /// <summary>The same for a wizard already at hand (ZoneTriggerSupervisor.PassedFights).</summary>
    internal static (string Quest, string Zone, string Location)? OnwardStepOf(string zone, Wizard wizard) {
        if (string.IsNullOrEmpty(zone) || wizard is null) {
            return null;
        }

        try {
            foreach (var instance in wizard?.QuestBehavior?.CurrentQuestInstances?.ToList() ?? []) {
                var quest = QuestTemplateCollection.GetQuestByName(instance.QuestName);
                var goals = quest?.m_goals ?? [];
                for (var index = 1; index < goals.Count; index++) {
                    if (goals[index]?.m_goalName is not { } goalName || !instance.IsGoalActive(goalName)) {
                        continue;
                    }

                    var before = Imlight.CoreLib.Game.Tools.QuestStepSpots.Find(quest, index)?.Zone;
                    if (!string.Equals(before, zone, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals((string) goals[index - 1]?.m_destinationZone, zone, StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    var next = Imlight.CoreLib.Game.Tools.QuestStepSpots.Find(quest, index + 1);
                    if (next is null || string.IsNullOrEmpty(next.Zone) || string.Equals(next.Zone, zone, StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    // Only on to a place right by the dungeon (its area, or a zone the live game connects it to): a quest
                    // that goes back to its giver across the world still leaves by the way the wizard came.
                    if (!SameArea(zone, next.Zone)
                        && !Imlight.CoreLib.Game.World.ZoneLinks.Of(zone).Contains(next.Zone, StringComparer.OrdinalIgnoreCase)) {
                        continue;
                    }

                    return (instance.QuestName, next.Zone, NamedSpotNear(next.Zone, next.Location) ?? next.Location);
                }
            }
        }
        catch (Exception e) {
            Logger.Debug("Teleport: no onward step: {0}", Logger.Args(e.Message));
        }

        return null;
    }

    // The zone's named spot within 800 of the given coordinates ("x,y,z,..."), or null.
    /// <summary>
    /// The spot of the zone named "Target_" and the way's own name, its "Trigger_"/"Teleport_" start and copy number left
    /// out: "Teleport_Up_5thFloor (1)" lands on "Target_Up_5thFloor". Null when the zone has no such spot.
    /// </summary>
    private static string LandingSpotNamedFor(string zone, string triggerName) {
        var name = System.Text.RegularExpressions.Regex.Replace(triggerName ?? "", @"\s*\(\d+\)\s*$", "");
        foreach (var prefix in new[] { "Trigger_", "Trigger ", "Teleport_", "Teleport " }) {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                name = name[prefix.Length..];
            }
        }

        if (name.Length < 4) {
            return null;
        }

        try {
            if (ResourceManager.TryLoadArchive(zone, out var wad) && wad.OpenFile("gamedata.bin")?.ToArray() is { } bytes
                && new BindSerializer().Deserialize<WizZoneData>(bytes, 1, out var data)) {
                return data?.m_locationList?
                    .Select(l => (string) l?.m_locName)
                    .FirstOrDefault(n => n is not null && string.Equals(n, "Target_" + name, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception e) {
            Logger.Debug("Teleport: could not read the spots of {0}: {1}", Logger.Args(zone, e.Message));
        }

        return null;
    }

    private static string NamedSpotNear(string zone, string location) {
        var parts = (location ?? "").Split(',');
        if (parts.Length < 2 || !float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            || !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) {
            return null;
        }

        try {
            if (ResourceManager.TryLoadArchive(zone, out var wad) && wad.OpenFile("gamedata.bin")?.ToArray() is { } bytes
                && new BindSerializer().Deserialize<WizZoneData>(bytes, 1, out var data)) {
                var best = data?.m_locationList?
                    .Where(l => l is not null && !string.IsNullOrEmpty(l.m_locName))
                    .OrderBy(l => ((l.m_location.X - x) * (l.m_location.X - x)) + ((l.m_location.Y - y) * (l.m_location.Y - y)))
                    .FirstOrDefault();
                if (best is not null
                    && ((best.m_location.X - x) * (best.m_location.X - x)) + ((best.m_location.Y - y) * (best.m_location.Y - y)) <= 800f * 800f) {
                    return best.m_locName;
                }
            }
        }
        catch (Exception e) {
            Logger.Debug("Teleport: could not read the spots of {0}: {1}", Logger.Args(zone, e.Message));
        }

        return null;
    }

    // Zone path -> trigger name -> its fire events, read once.
    private static readonly ConcurrentDictionary<string, Dictionary<string, List<string>>> s_fireEvents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the trigger plays a scene (a cinematic among its results) and fires only on posted events, never on a volume
    /// being walked into, nor on entering the zone or a teleport volume: those are ways in and out.
    /// </summary>
    private static bool FiresOnlyOnEvents(string zone, string triggerName) {
        var byTrigger = s_fireEvents.GetOrAdd(zone, z => {
            var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            try {
                if (ResourceManager.TryLoadArchive(z, out var wad) && wad.OpenFile("triggers.xml")?.ToArray() is { } bytes
                    && new BindSerializer().Deserialize<WizZoneTriggers>(bytes, 1, out var triggers) && triggers?.m_triggers is not null) {
                    foreach (var trigger in triggers.m_triggers.Where(t => t is not null && !string.IsNullOrEmpty(t.m_triggerName))) {
                        // Only a trigger that plays a scene itself: an event-fired way on (Xibalba's after the boss) stays one.
                        if (trigger.m_results?.m_results?.Any(r => r is not null && r.GetType().Name.Contains("Cinematic", StringComparison.Ordinal)) != true) {
                            continue;
                        }

                        found[(string) trigger.m_triggerName] = trigger.m_fireEvents?.Select(e => (string) e).Where(e => !string.IsNullOrEmpty(e)).ToList() ?? [];
                    }
                }
            }
            catch (Exception e) {
                Logger.Debug("Teleport: could not read the trigger events of {0}: {1}", Logger.Args(z, e.Message));
            }

            return found;
        });

        return byTrigger.TryGetValue(triggerName, out var events) && events.Count > 0
               && events.All(e => !e.StartsWith("Enter_", StringComparison.Ordinal) && !e.StartsWith("Exit_", StringComparison.Ordinal)
                                  && e is not ("EnterZone" or "StartZone"));
    }

    // The zone's one spot for the player in a scene ("Location_PlayerCine"), or null.
    private static string SceneSpot(string zone) {
        try {
            if (ResourceManager.TryLoadArchive(zone, out var wad) && wad.OpenFile("gamedata.bin")?.ToArray() is { } bytes
                && new BindSerializer().Deserialize<WizZoneData>(bytes, 1, out var data)) {
                var spots = data?.m_locationList?.Where(l => l is not null && ((string) l.m_locName ?? "").Contains("Cine", StringComparison.OrdinalIgnoreCase))
                    .Select(l => (string) l.m_locName).ToList() ?? [];
                return spots.Count == 1 ? spots[0] : spots.FirstOrDefault(s => s.Contains("Player", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception e) {
            Logger.Debug("Teleport: could not read the spots of {0}: {1}", Logger.Args(zone, e.Message));
        }

        return null;
    }

    // Zone path -> its triggers that are off until an event turns them on (not on from "StartZone").
    private static readonly ConcurrentDictionary<string, HashSet<string>> s_turnedOnLater = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the zone's file has this trigger off at first, turned on only by a later event (a won fight's
    /// Enable_Trigger). A dungeon's way out works from the start; a way on to the next room opens partway through.
    /// </summary>
    private static bool TurnedOnLater(string zone, string triggerName) {
        if (string.IsNullOrEmpty(zone) || string.IsNullOrEmpty(triggerName)) {
            return false;
        }

        var later = s_turnedOnLater.GetOrAdd(zone, z => {
            var names = new HashSet<string>(StringComparer.Ordinal);
            try {
                if (ResourceManager.TryLoadArchive(z, out var wad) && wad.OpenFile("triggers.xml")?.ToArray() is { } bytes
                    && new BindSerializer().Deserialize<WizZoneTriggers>(bytes, 1, out var triggers) && triggers?.m_triggers is not null) {
                    foreach (var trigger in triggers.m_triggers.Where(t => t is not null)) {
                        var on = trigger.m_activateEvents?.Select(e => e.ToString()).Where(e => !string.IsNullOrEmpty(e)).ToList() ?? [];
                        if (on.Count > 0 && !on.Contains("StartZone", StringComparer.OrdinalIgnoreCase)) {
                            names.Add((string) trigger.m_triggerName);
                        }
                    }
                }
            }
            catch (Exception e) {
                Logger.Debug("Teleport: could not read the triggers of {0}: {1}", Logger.Args(z, e.Message));
            }

            return names;
        });

        return later.Contains(triggerName);
    }

    // Zone path -> trigger name -> the quests its requirements name (ReqHasGoal, ReqHasQuest, ReqHasEntry), read once.
    private static readonly ConcurrentDictionary<string, Dictionary<string, HashSet<string>>> s_triggerQuests = new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex s_questCode =
        new(@"[A-Z]{2,4}(?:-[A-Za-z0-9]+){1,4}", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static Dictionary<string, HashSet<string>> TriggerQuests(string zone) => s_triggerQuests.GetOrAdd(zone, z => {
        var byTrigger = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        try {
            if (ResourceManager.TryLoadArchive(z, out var wad) && wad.OpenFile("triggers.xml")?.ToArray() is { } bytes
                && new BindSerializer().Deserialize<WizZoneTriggers>(bytes, 1, out var triggers) && triggers?.m_triggers is not null) {
                foreach (var trigger in triggers.m_triggers.Where(t => t is not null && !string.IsNullOrEmpty(t.m_triggerName))) {
                    var quests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    CollectQuests(trigger.m_requirements, quests);
                    if (quests.Count > 0) {
                        byTrigger[(string) trigger.m_triggerName] = quests;
                    }
                }
            }
        }
        catch (Exception e) {
            Logger.Debug("Teleport: could not read the trigger quests of {0}: {1}", Logger.Args(z, e.Message));
        }

        return byTrigger;
    });

    private static void CollectQuests(RequirementList list, HashSet<string> quests) {
        foreach (var requirement in list?.m_requirements ?? []) {
            string quest = requirement switch {
                ReqHasGoal { m_applyNOT: false } goal => (string) goal.m_questName,
                ReqHasQuest { m_applyNOT: false } has => (string) has.m_questName,
                ReqHasEntry { m_applyNOT: false } entry => (string) entry.m_questName,
                _ => null,
            };
            if (!string.IsNullOrEmpty(quest)) {
                quests.Add(Imlight.CoreLib.WizardData.QuestCodeAliases.Resolve(quest) ?? quest);
            }

            if (requirement is RequirementList nested) {
                CollectQuests(nested, quests);
            }
        }
    }

    /// <summary>
    /// The quest a destination-less teleport belongs to and the zone of the wizard's step of it now under way, when that
    /// is another zone: the quest its requirements wait on, or the quest whose code its name carries ("Teleport
    /// WC-BAL-C02-001"; a shortened code such as "WC-LIFE-C02" names the quests starting with it). Null otherwise.
    /// </summary>
    private static (string Quest, string Zone)? QuestTriggerZone(IResultContext context, string triggerName) {
        try {
            var zone = context.GetZonePath();
            if (string.IsNullOrEmpty(zone) || context.GetPlayerRef() is not { } playerRef) {
                return null;
            }

            var linked = TriggerQuests(zone).TryGetValue(triggerName, out var fromRequirements)
                ? new HashSet<string>(fromRequirements, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var codes = s_questCode.Matches(triggerName).Select(m => m.Value).Where(c => c.Count(ch => ch == '-') >= 2).ToList();
            // A way that names no quest still leads to a step of the wizard's in a place of this same area: Zruvan Grotto's
            // "Teleport location-ToScrollkeeper" is the door to the House of Scrolls (MR_Z09_HouseOfScrolls) for
            // MR-CARA-ENC-002 and left the wizard standing (2026-11-28).
            // Outdoors only: inside an interior a way that names nothing is its way out, and must stay that.
            var anyQuestInArea = linked.Count == 0 && codes.Count == 0;
            if (anyQuestInArea && zone.Contains("/Interiors/", StringComparison.OrdinalIgnoreCase)) {
                return null;
            }

            var wizard = playerRef.Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD(),
                TimeSpan.FromMilliseconds(750)).Result?.Wizard;
            foreach (var instance in wizard?.QuestBehavior?.CurrentQuestInstances?.ToList() ?? []) {
                if (!anyQuestInArea && !linked.Contains(instance.QuestName)
                    && !codes.Any(code => instance.QuestName.StartsWith(code, StringComparison.OrdinalIgnoreCase))) {
                    continue;
                }

                var quest = QuestTemplateCollection.GetQuestByName(instance.QuestName);
                var goals = quest?.m_goals ?? [];
                for (var index = 0; index < goals.Count; index++) {
                    if (goals[index]?.m_goalName is not { } goalName || !instance.IsGoalActive(goalName)) {
                        continue;
                    }

                    var stepZone = Imlight.CoreLib.Game.Tools.QuestStepSpots.Find(quest, index + 1)?.Zone;
                    if (string.IsNullOrEmpty(stepZone)) {
                        stepZone = goals[index].m_destinationZone;
                    }

                    // A way that names no quest goes to a step's place only when its own name names that place
                    // ("ToScrollkeeper" and MR_Z09_HouseOfScrolls): with two quests in the area it took the first one's
                    // step instead (MR-CARA-MAIN-020's Chronocle Chamber, 2026-11-28).
                    // Or the step's zone is one of this zone's connections in the live game (ZoneLinks): the Aeriel hub's
                    // nameless "Teleport location (1)" is the way to the Jungle that EM-AERI-S-MAIN-003 goes on in.
                    if (!string.IsNullOrEmpty(stepZone) && !string.Equals(stepZone, zone, StringComparison.OrdinalIgnoreCase)
                        && (!anyQuestInArea
                            || SameArea(zone, stepZone) && NameNamesPlace(triggerName, stepZone)
                            || Imlight.CoreLib.Game.World.ZoneLinks.Of(zone).Contains(stepZone, StringComparer.OrdinalIgnoreCase))) {
                        return (instance.QuestName, stepZone);
                    }

                    // The step is one place further: the connection of this zone that leads there. Crusher's Cave
                    // (EM_Z01_CrushersLair) is inside the Jungle, and the Aeriel hub's gate leads to the Jungle (2026-11-28).
                    if (anyQuestInArea && !string.IsNullOrEmpty(stepZone) && WayTowards(zone, stepZone) is { } nextZone) {
                        return (instance.QuestName, nextZone);
                    }
                }
            }
        }
        catch (Exception e) {
            Logger.Debug("Teleport: no quest step for trigger {0}: {1}", Logger.Args(triggerName, e.Message));
        }

        return null;
    }

    private sealed record DungeonRoomTarget(string Zone, string Location);

    private static readonly ConcurrentDictionary<(ulong CharacterId, string Zone, string Trigger), DateTime> s_forwardEvents = new();

    private static bool IsForwardDungeonTrigger(string triggerName)
        => triggerName?.Contains("(1)", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Contains("Trigger teleport", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Contains("Room", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Contains("Floor", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Contains("Level", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Contains("Next", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Contains("Passage", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Contains("TeleportVol", StringComparison.OrdinalIgnoreCase) == true
           || triggerName?.Equals("To_Alto_Alto_Secret", StringComparison.OrdinalIgnoreCase) == true;

    private static bool TryDungeonForwardGate(ulong charId, string zone, string trigger) {
        var key = (charId, zone, trigger);
        var now = DateTime.UtcNow;
        if (s_forwardEvents.TryGetValue(key, out var last) && now - last < TimeSpan.FromMilliseconds(900)) {
            return false;
        }

        s_forwardEvents[key] = now;
        return true;
    }

    /// <summary>
    /// Whether a way that names no destination is a way on to the quest's room rather than the way out: the room is
    /// another room of this place by name (WC_Firecat_CabalSafehouse and ..._CabalSafehouse02), the way carries a quest
    /// code, or the zone turns the way on only partway through. The Chronocle Chamber's "ToTimelessTower" is its way out
    /// and took the wizard on to the House of Scrolls, a building of the same area (2026-11-28).
    /// </summary>
    private static bool LooksLikeWayOn(string currentZone, string destination, string triggerName) {
        if (string.IsNullOrEmpty(triggerName)) {
            return true;
        }

        static string Place(string zone) {
            var leaf = zone[(zone.LastIndexOf('/') + 1)..];
            return System.Text.RegularExpressions.Regex.Replace(leaf, @"(_?Room)?_?\d+$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        var here = Place(currentZone);
        var there = Place(destination);
        return there.StartsWith(here, StringComparison.OrdinalIgnoreCase) || here.StartsWith(there, StringComparison.OrdinalIgnoreCase)
            || s_questCode.Matches(triggerName).Any(m => m.Value.Count(ch => ch == '-') >= 2)
            || TurnedOnLater(currentZone, triggerName);
    }

    private static DungeonRoomTarget ActiveDungeonRoom(IActorRef playerActor, string currentZone, ulong charId, string triggerName = null) {
        if (playerActor is null
            || string.IsNullOrEmpty(currentZone)
            || !currentZone.Contains("/Interiors/", StringComparison.OrdinalIgnoreCase)) {
            return null;
        }

        try {
            var character = playerActor
                .Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(
                    new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD(),
                    TimeSpan.FromMilliseconds(750))
                .Result;
            var wizard = character?.Wizard;
            if (wizard?.QuestBehavior?.CurrentQuestInstances is null) {
                Logger.Information("Dungeon room: no active wizard quest list in {0}.", Logger.Args(currentZone));
                return null;
            }

            foreach (var instance in wizard.QuestBehavior.CurrentQuestInstances) {
                var quest = QuestTemplateCollection.GetQuestByName(instance.QuestName);
                if (quest?.m_goals is null) {
                    continue;
                }

                foreach (var progress in instance.GoalProgress ?? []) {
                    if (!instance.IsGoalActive(progress.GoalName)) {
                        continue;
                    }

                    var goal = quest.m_goals.FirstOrDefault(g =>
                        g is not null && g.m_goalName == progress.GoalName);
                    var destination = (string)(goal?.m_destinationZone ?? "");
                    if (string.IsNullOrEmpty(destination)
                        || string.Equals(destination, currentZone, StringComparison.OrdinalIgnoreCase)
                        || !destination.Contains("/Interiors/", StringComparison.OrdinalIgnoreCase)
                        || !SameDungeonFamily(currentZone, destination)
                        || !LooksLikeWayOn(currentZone, destination, triggerName)) {
                        continue;
                    }

                    Logger.Information("Dungeon room: active goal {0}/{1} leads forward to {2}.",
                        Logger.Args(instance.QuestName, progress.GoalName, destination));
                    return new DungeonRoomTarget(destination, "Start");
                }
            }
        }
        catch (Exception ex) {
            Logger.Warning("Could not resolve an active dungeon-room goal for character {0}: {1}",
                Logger.Args(charId, ex.Message));
        }

        return null;
    }

    private static bool SameDungeonFamily(string a, string b) {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)
            || a.LastIndexOf('/') < 0
            || b.LastIndexOf('/') < 0) {
            return false;
        }

        var aParent = a[..a.LastIndexOf('/')];
        var bParent = b[..b.LastIndexOf('/')];
        if (!aParent.Equals(bParent, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        // One folder holds every building of a world, so the rooms of one dungeon are also told by the area in their
        // names: MR_Z07_AliChamber and MR_Z07_Trap are one (Thieves' Den), MR_Z07_ThievesVault and MR_Z02_PalaceMain not.
        return string.Equals(AreaOf(a[(a.LastIndexOf('/') + 1)..]), AreaOf(b[(b.LastIndexOf('/') + 1)..]), StringComparison.OrdinalIgnoreCase);
    }

    // The one zone of this zone's area (same world, same "XX_Znn" part) that the way's name names; null when none or more
    // than one fits.
    internal static string NamedPlaceInArea(string zone, string triggerName) {
        if (string.IsNullOrEmpty(zone)) {
            return null;
        }

        // The zone's connections in the live game (ZoneLinks) decide when they are known: its only connection, or the one of
        // them the name names. No guess outside them.
        if (Imlight.CoreLib.Game.World.ZoneLinks.Knows(zone)) {
            var linked = Imlight.CoreLib.Game.World.ZoneLinks.Of(zone)
                .Where(code => !string.Equals(code, zone, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return linked.Count == 1 ? linked[0] : Best(linked);
        }

        var world = zone.Split('/')[0];
        var others = Imlight.CoreLib.Game.World.ZoneNames.All
            .Where(z => !string.Equals(z.Code, zone, StringComparison.OrdinalIgnoreCase))
            .Select(z => z.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // The places of this area first; with none, the world's outdoor zones ("...-CaterwaulCanyons" from Zruvan Grotto).
        return Best(others.Where(code => SameArea(zone, code)))
            ?? Best(others.Where(code => code.StartsWith(world + "/", StringComparison.OrdinalIgnoreCase)
                && !code.Contains("/Interiors/", StringComparison.OrdinalIgnoreCase)));

        // The one place the most words of the name fit ("ToTimelessTower": Timeless Tower over Timeless Center).
        string Best(IEnumerable<string> codes) {
            var scored = codes.Select(code => (Code: code, Score: NameWordsIn(triggerName, code, zone))).Where(s => s.Score > 0).ToList();
            if (scored.Count == 0) {
                return null;
            }

            var top = scored.Max(s => s.Score);
            var best = scored.Where(s => s.Score == top).ToList();
            return best.Count == 1 ? best[0].Code : null;
        }
    }

    // How many of a way's name words (5 letters or more, not "teleport", "location", "trigger") are in a place's name, by
    // their first six letters.
    // Words also in <paramref name="own"/>'s name (the way's own zone) do not count: "EM-TeleporterTowerSycorax01" names
    // the Tower of Sycorax it stands in, not Raider Tower.
    private static int NameWordsIn(string triggerName, string zone, string own = null) {
        var place = new string([.. zone[(zone.LastIndexOf('/') + 1)..].Where(char.IsLetter).Select(char.ToLowerInvariant)]);
        var ownPlace = own is null ? "" : new string([.. own[(own.LastIndexOf('/') + 1)..].Where(char.IsLetter).Select(char.ToLowerInvariant)]);
        return NameParts(triggerName)
            .Where(w => ownPlace.Length == 0 || !ownPlace.Contains(w, StringComparison.Ordinal))
            .Count(w => place.Contains(w, StringComparison.Ordinal));
    }

    // What of a way's name can name a place: its words of 5 letters or more (not "teleport", "location", "trigger"), by
    // their first six letters, and its whole parts between "_", "-" and spaces when they are 5 letters or more, in full:
    // "Teleport_To_BatCave" names EM_Z02_BatCave, though "Bat" and "Cave" are each too short.
    private static IEnumerable<string> NameParts(string triggerName) {
        static bool Plain(string w) => w.Length >= 5
            && w is not ("teleport" or "teleporter" or "location" or "trigger" or "portal" or "instance" or "activator" or "volume");

        var words = System.Text.RegularExpressions.Regex.Matches(triggerName ?? "", "[A-Z]?[a-z]+|[A-Z]+(?![a-z])")
            .Select(m => m.Value.ToLowerInvariant())
            .Where(Plain)
            .Select(w => w.EndsWith('s') && w.Length > 5 ? w[..^1] : w)
            .Select(w => w.Length > 6 ? w[..6] : w);
        var parts = System.Text.RegularExpressions.Regex.Split(triggerName ?? "", "[^A-Za-z]+")
            .Select(t => t.ToLowerInvariant())
            .Where(t => Plain(t) && !t.StartsWith("teleport", StringComparison.Ordinal));
        return words.Concat(parts).Distinct();
    }

    // The one connection of this zone that leads on to the target: a connection whose own connections hold it, else the
    // one outdoor connection of the target's area (the zone a building or cave of that area is in). Null otherwise.
    private static string WayTowards(string zone, string target) {
        var links = Imlight.CoreLib.Game.World.ZoneLinks.Of(zone)
            .Where(code => !string.Equals(code, zone, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (links.Count == 0) {
            return null;
        }

        var via = links.Where(code => Imlight.CoreLib.Game.World.ZoneLinks.Of(code).Contains(target, StringComparer.OrdinalIgnoreCase)).ToList();
        if (via.Count == 1) {
            return via[0];
        }

        var outdoors = links.Where(code => !code.Contains("/Interiors/", StringComparison.OrdinalIgnoreCase) && SameArea(code, target)).ToList();
        return outdoors.Count == 1 ? outdoors[0] : null;
    }

    // Whether a way's name names a place: one of its words (5 letters or more, not "teleport", "location", "trigger") is in
    // the place's name, by its first six letters ("Scrollkeeper" and "HouseOfScrolls").
    internal static bool NameNamesPlace(string triggerName, string zone) {
        var place = new string([.. zone[(zone.LastIndexOf('/') + 1)..].Where(char.IsLetter).Select(char.ToLowerInvariant)]);
        return NameParts(triggerName).Any(w => place.Contains(w, StringComparison.Ordinal));
    }

    // Same world and same area by name ("Mirage/MR_Z09_ZruvanGrotto" and "Mirage/Interiors/MR_Z09_HouseOfScrolls"), whatever
    // the folder.
    private static bool SameArea(string a, string b) {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)
            || !string.Equals(a.Split('/')[0], b.Split('/')[0], StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        var areaA = AreaOf(a[(a.LastIndexOf('/') + 1)..]);
        var areaB = AreaOf(b[(b.LastIndexOf('/') + 1)..]);
        return areaA.Contains("_Z", StringComparison.OrdinalIgnoreCase) && string.Equals(areaA, areaB, StringComparison.OrdinalIgnoreCase);
    }

    // "MR_Z07_AliChamber" -> "MR_Z07": the world prefix and the zone number, when the name has them; else the name without
    // its last part ("DS_Chasm_Gauntlet_4Room2" -> "DS_Chasm_Gauntlet").
    private static string AreaOf(string leaf) {
        leaf ??= "";
        var match = System.Text.RegularExpressions.Regex.Match(leaf, @"^([A-Za-z]+_Z\d+)(?:[_A-Za-z]|$)");
        if (match.Success) {
            return match.Groups[1].Value;
        }

        var last = leaf.LastIndexOf('_');
        return last > 0 ? leaf[..last] : leaf;
    }

    /// <summary>
    /// A teleporter within a zone whose stored destination is the arrival spot beside its own pad ("TeleTo&lt;X&gt;" landing
    /// at "LocationFrom&lt;X&gt;") would put the wizard back on the floor they are leaving. Yakhal Mountain's TeleToMid03,
    /// TeleToLower01 and TeleToMid01 were stored like that (MR-YAKH-MAIN-005, 2026-11-28). The right spot is the one
    /// beside the partner pad: the other teleporter whose way leads to this pad's spot. Null when nothing needs changing.
    /// </summary>
    private static string PartnerArrival(string zone, string padName, string destination) {
        try {
            var lands = Util.GetVectorFromCompactString(destination ?? "");
            if ((lands.X == 0 && lands.Y == 0) || ArrivalSpots.ArrivalBeside(zone, padName) is not { } own
                || !ArrivalSpots.Near(own, lands.X, lands.Y, lands.Z, 100f)) {
                return null;
            }

            var pads = (Imlight.CoreLib.WizardData.Collections.ZoneDataCollection.GetZoneData(zone)?.Teleports ?? [])
                .Where(t => t?.Teleport is not null && !string.IsNullOrEmpty(t.TriggerName))
                .Select(t => (Name: (string) t.TriggerName, Lands: Util.GetVectorFromCompactString(t.Teleport.m_destinationLoc ?? ""),
                    Beside: ArrivalSpots.ArrivalBeside(zone, t.TriggerName)))
                .Where(t => t.Beside is not null)
                .ToList();

            // The pads (other than the pad itself) whose way lands beside the given pad's spot.
            List<ArrivalSpots.Spot> LandingAt(ArrivalSpots.Spot spot, string self) => [.. pads
                .Where(t => !string.Equals(t.Name, self, StringComparison.OrdinalIgnoreCase) && t.Beside.Name != spot.Name
                    && ArrivalSpots.Near(spot, t.Lands.X, t.Lands.Y, t.Lands.Z, 100f))
                .Select(t => t.Beside).DistinctBy(s => s.Name)];

            // The partner's way leads here, so this way goes back beside the partner.
            var partners = LandingAt(own, padName);

            // Two partner pads both stored as landing beside themselves (Yakhal's TeleToMid03 and TeleToLower01): the one
            // other pad like that whose spot no way leads to either.
            if (partners.Count == 0) {
                partners = [.. pads
                    .Where(t => !string.Equals(t.Name, padName, StringComparison.OrdinalIgnoreCase) && t.Beside.Name != own.Name
                        && ArrivalSpots.Near(t.Beside, t.Lands.X, t.Lands.Y, t.Lands.Z, 100f) && LandingAt(t.Beside, t.Name).Count == 0)
                    .Select(t => t.Beside).DistinctBy(s => s.Name)];
            }

            if (partners.Count != 1) {
                return null;
            }

            var spot = partners[0];
            Logger.Information("Teleport: {0} in {1} is stored as landing beside its own pad ({2}); it goes to {3} beside its partner pad.",
                Logger.Args(padName, zone, own.Name, spot.Name));

            return string.Join(",", new[] { spot.X, spot.Y, spot.Z, spot.Direction }.Select(v => v.ToString(CultureInfo.InvariantCulture)));
        }
        catch (Exception e) {
            Logger.Debug("Teleport: could not check {0}'s partner pad: {1}", Logger.Args(padName, e.Message));
            return null;
        }
    }

    // The stored teleport of the trigger or object these results run for, when it names a destination.
    private static ResTeleport StoredTeleport(IResultContext context) {
        if (context is not GenericResultContext { TriggerName: { Length: > 0 } name } || context.GetZonePath() is not { Length: > 0 } zone) {
            return null;
        }

        var stored = Imlight.CoreLib.WizardData.Collections.ZoneDataCollection.GetZoneData(zone)?.Teleports?
            .FirstOrDefault(t => string.Equals(t?.TriggerName, name, StringComparison.Ordinal))?.Teleport;

        return string.IsNullOrEmpty(stored?.m_destinationZone) ? null : stored;
    }

}
