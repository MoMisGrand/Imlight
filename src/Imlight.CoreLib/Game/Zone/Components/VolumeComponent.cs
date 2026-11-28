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
 * VOLUME COMPONENT
 * ========================================================================
 * 
 * PURPOSE:
 * Manages spatial trigger volumes in the game world, tracking player 
 * proximity and triggering enter/exit events for specific areas.
 * 
 * USAGE EXAMPLE:
 * 
 * NOTE:
 * Uses actor-based messaging for volume event triggering.
 * Supports dynamic player tracking within defined spatial volumes.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 09/26/2026
 */

using Akka.Actor;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Game.DailyAssignments;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class VolumeComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IComponentFactory {

    // Keyed by the player's actor: a CoreObject is a record, so its hash changes with every move.
    private readonly HashSet<IActorRef> _playersInRange = [];
    private readonly List<(string QuestName, string GoalName)> _volumeGoals = [];
    private Volume _volume;

    public static bool ShouldAttachToEntity(CoreTemplate template) 
        => template is GameObjectTemplate goT && goT.m_templateID == 1700;

    public override void OnPlayerJoin(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        var isInside = _volume != null && (IsBox ? IsInsideBox(playerObj) : IsInRadius(playerObj, _volume.m_radius));
        if (!isInside || !_playersInRange.Add(playerActor)) {
            return;
        }

        // A player who spawns inside a volume is treated as having walked in.
        OnProximityEnter(playerObj, playerActor, playerWizard, playerSpawned: true);
    }

    public override void OnPlayerLeave(IActorRef playerActor, ulong id) => _playersInRange.Remove(playerActor);

    public override void OnPlayerMove(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (_volume == null) {
            return;
        }

        var isInside = IsBox ? IsInsideBox(playerObj) : IsInRadius(playerObj, _volume.m_radius);
        if (isInside && _playersInRange.Add(playerActor)) {
            OnProximityEnter(playerObj, playerActor, playerWizard);
        } else if (!isInside && _playersInRange.Remove(playerActor)) {
            OnProximityExit(playerObj, playerActor);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_VOLUMEDETAILS))]
    private void ReceiveVolumeDetails(ZONE_102_PROTOCOL.MSG_VOLUMEDETAILS message) {
        _volume = message.Volume;

        // Track every quest goal that references this volume by its proximity tag, so we
        // only ever bother a player's quest service for goals this volume actually activates.
        string volumeName = _volume.m_volumeName;
        if (string.IsNullOrEmpty(volumeName)) {
            return;
        }

        var zonePath = Entity.Zone?.ZonePath;

        // A place some Daily Assignment visits: remembered so the game can be told where it is.
        try {
            var center = Entity.ActiveGameObject.m_location;
            DailyAssignmentData.RememberVolume(zonePath, volumeName, center.X, center.Y, center.Z,
                _volume.m_radius > 0 ? _volume.m_radius : MathF.Max(_volume.m_length, _volume.m_width) / 2);
        }
        catch (Exception ex) {
            Logger.Error("Daily Assignments | Remembering volume {0} failed. {1}", Logger.Args(volumeName, ex.Message));
        }

        foreach (var quest in QuestTemplateCollection.GetAllQuests()) {
            foreach (var goal in quest.m_goals) {
                // The tag is the volume's name or, as most game quests write it, its enter event ("Enter_<name>").
                // A copied volume keeps the editor's " (1)" on its name: MooShu's Tree of Life quest ("Left Behind")
                // names "Tree of Life", but the sphere round the tree is "Tree of Life (1)" (the plain one is the
                // small hidden-oyster spot behind it), so the copy counts too.
                if (goal is not WaypointGoalTemplate waypointGoal
                    || string.IsNullOrEmpty(waypointGoal.m_proximityTag)
                    || (waypointGoal.m_proximityTag != volumeName
                        && WithoutCopyNumber(volumeName) != waypointGoal.m_proximityTag
                        && _volume.m_enterEvents?.Any(e => (string) e == waypointGoal.m_proximityTag) != true
                        && !IsRenamedGoalVolume(zonePath, waypointGoal, volumeName))) {
                    continue;
                }

                // Only track goals that target this zone (when one is specified).
                if (!string.IsNullOrEmpty(waypointGoal.m_zoneTag)
                    && waypointGoal.m_zoneTag != zonePath) {
                    continue;
                }

                _volumeGoals.Add((quest.m_questName, goal.m_goalName));

                // An encounter whose first step is this volume starts when a player walks in (QuestService "encounter").
                if (quest is EncounterTemplate && quest.m_startGoals?.Any(s => (string) s == (string) goal.m_goalName) == true) {
                    _encounterStarts.Add((quest.m_questName, goal.m_goalName));
                }
                RememberGoalVolume(zonePath, quest.m_questName, goal.m_goalName);
            }
        }
    }

    // Zone path -> the names of its volumes (volumes.xml), read once.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> s_zoneVolumeNames
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The names of a zone's volumes (volumes.xml), read once; empty when the file cannot be read.</summary>
    internal static HashSet<string> ZoneVolumeNames(string zonePath) => s_zoneVolumeNames.GetOrAdd(zonePath ?? "", zone => {
        var found = new HashSet<string>(StringComparer.Ordinal);
        try {
            if (zone.Length > 0 && ResourceManager.TryLoadArchive(zone, out var wad) && wad.OpenFile("volumes.xml")?.ToArray() is { } bytes
                && new BindSerializer().Deserialize<WizZoneVolumes>(bytes, 1, out var volumes) && volumes?.m_volumes is not null) {
                foreach (var volume in volumes.m_volumes.Where(v => v is not null && !string.IsNullOrEmpty(v.m_volumeName))) {
                    found.Add((string) volume.m_volumeName);
                }
            }
        }
        catch (Exception ex) {
            Logger.Debug("Volumes: could not read the volumes of {0}: {1}", Logger.Args(zone, ex.Message));
        }

        return found;
    });

    /// <summary>
    /// Whether the zone file has a volume a step's proximity tag can finish at: the named volume, a copy of it (" (1)"),
    /// or the one renamed volume with a suffix (IsRenamedGoalVolume). A zone whose volumes cannot be read counts as having
    /// it, so nothing else takes over there.
    /// </summary>
    internal static bool ZoneHasVolumeFor(string zonePath, string proximityTag) {
        if (string.IsNullOrEmpty(proximityTag)) {
            return true;
        }

        var names = ZoneVolumeNames(zonePath);
        if (names.Count == 0) {
            return true;
        }

        var wanted = proximityTag.StartsWith("Enter_", StringComparison.Ordinal) ? proximityTag["Enter_".Length..] : proximityTag;
        return names.Any(n => n == wanted || n == proximityTag || WithoutCopyNumber(n) == wanted)
            || names.Count(n => n.StartsWith(wanted + "_", StringComparison.Ordinal)) == 1;
    }

    /// <summary>
    /// Whether this volume is the step's volume under a later name: the step names a volume its zone does not have, and
    /// this is the zone's one volume called that name and a suffix. Thieves' Den's "Activator Volume MR-CATE-MAIN-013" is
    /// "Activator Volume MR-CATE-MAIN-013_Goal02" in the zone file, so the step (MR-CATE-MAIN-013) never finished
    /// (2026-11-28).
    /// </summary>
    private static bool IsRenamedGoalVolume(string zonePath, WaypointGoalTemplate goal, string volumeName) {
        string tag = goal.m_proximityTag;
        if (string.IsNullOrEmpty(zonePath) || string.IsNullOrEmpty(tag)
            || !string.IsNullOrEmpty(goal.m_zoneTag) && !string.Equals(goal.m_zoneTag, zonePath, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        var wanted = tag.StartsWith("Enter_", StringComparison.Ordinal) ? tag["Enter_".Length..] : tag;
        if (wanted.Length < 8 || !volumeName.StartsWith(wanted + "_", StringComparison.Ordinal)) {
            return false;
        }

        var names = ZoneVolumeNames(zonePath);

        if (names.Any(n => n == wanted || WithoutCopyNumber(n) == wanted)) {
            return false;
        }

        if (names.Count(n => n.StartsWith(wanted + "_", StringComparison.Ordinal)) != 1) {
            return false;
        }

        Logger.Information("Volumes: {0} in {1} counts for quest step {2}, which names {3} (not in the zone file).",
            Logger.Args(volumeName, zonePath, goal.m_goalName, wanted));
        return true;
    }

    /// <summary>
    /// Encounters (EncounterTemplate, from the game's own quest files) that start in this volume. In the game the volume's
    /// trigger starts them (ResAddEncounter), but the server's types cannot read which encounter a zone's trigger names,
    /// so the encounter whose first step is reaching this volume is the one it starts. Only for a player who has not done
    /// it yet.
    /// </summary>
    private readonly List<(string Quest, string Goal)> _encounterStarts = [];

    private void StartEncounters(IActorRef playerActor, Wizard playerWizard) {
        foreach (var (questName, goalName) in _encounterStarts) {
            if (playerWizard.HasQuest(questName) || playerWizard.HasCompletedQuest(questName)) {
                continue;
            }

            playerActor.Tell(new CHARACTER_103_PROTOCOL.MSG_QUESTCOMMAND {
                Action = "encounter-volume",
                QuestName = questName + "\n" + goalName,
            });
        }
    }

    /*
     * ZONE-ENTRY GOALS WITH A PLACE
     * A waypoint goal can be marked both "on zone entry" and with a proximity tag. The game finishes it at the tagged
     * place, not at the door: Dragonspyre's "Pick up the Spare" (DS-NEC2-C01-008) step 2 is set on entering the Crystal
     * Storage but tagged with the volume round the storage on the top floor, and the server finished it on arrival
     * (Niduus, 2026-11-25). Every such goal whose volume a zone has is remembered here, with where the volume is, so the
     * quest service waits for the place (or finishes it at once when the wizard already stands in it).
     */
    private static readonly ConcurrentDictionary<(string Zone, string Quest, string Goal), List<(float X, float Y, float Z, float Radius)>>
        s_goalVolumes = new();

    private void RememberGoalVolume(string zonePath, string questName, string goalName) {
        if (string.IsNullOrEmpty(zonePath)) {
            return;
        }

        var center = Entity.ActiveGameObject.m_location;
        var radius = _volume.m_radius > 0 ? _volume.m_radius : MathF.Max(_volume.m_length, _volume.m_width) / 2;
        var spots = s_goalVolumes.GetOrAdd((zonePath, questName, goalName), _ => []);
        lock (spots) {
            if (!spots.Any(s => s.X == center.X && s.Y == center.Y && s.Z == center.Z)) {
                spots.Add((center.X, center.Y, center.Z, radius));
            }
        }
    }

    /// <summary>
    /// True when the zone has a volume for this goal's proximity tag; <paramref name="isInside"/> tells whether the
    /// given spot is in one of them.
    /// </summary>
    internal static bool HasGoalVolume(string zonePath, string questName, string goalName, float x, float y, float z,
        out bool isInside) {
        isInside = false;
        if (string.IsNullOrEmpty(zonePath) || !s_goalVolumes.TryGetValue((zonePath, questName, goalName), out var spots)) {
            return false;
        }

        lock (spots) {
            isInside = spots.Any(s => {
                float dx = x - s.X, dy = y - s.Y, dz = z - s.Z;
                return dx * dx + dy * dy + dz * dz <= s.Radius * s.Radius;
            });
        }

        return true;
    }

    /// <summary>"Tree of Life (1)" -> "Tree of Life"; a name without a copy number comes back as it is.</summary>
    internal static string WithoutCopyNumber(string name) {
        if (string.IsNullOrEmpty(name) || !name.EndsWith(')')) {
            return name;
        }
        int open = name.LastIndexOf(" (", StringComparison.Ordinal);
        if (open <= 0 || open + 2 >= name.Length - 1) {
            return name;
        }
        for (int i = open + 2; i < name.Length - 1; i++) {
            if (!char.IsDigit(name[i])) {
                return name;
            }
        }
        return name[..open];
    }

    private bool IsBox
        => _volume.m_radius <= 0 && _volume.m_length > 0 && _volume.m_width > 0;

    private bool IsInsideBox(CoreObject obj) {
        // Length runs along the volume's local X and width along its local Y, both centered on it.
        var center = Entity.ActiveGameObject.m_location;
        var dx = obj.m_location.X - center.X;
        var dy = obj.m_location.Y - center.Y;
        var yaw = _volume.m_orientation.Z;
        var localX = (dx * MathF.Cos(yaw)) + (dy * MathF.Sin(yaw));
        var localY = (dy * MathF.Cos(yaw)) - (dx * MathF.Sin(yaw));

        return MathF.Abs(localX) <= _volume.m_length / 2 && MathF.Abs(localY) <= _volume.m_width / 2;
    }

    private void OnProximityEnter(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard, bool playerSpawned = false) {
        foreach (var enterEvent in _volume.m_enterEvents) {
            var postEventMsg = new ZONE_102_PROTOCOL.MSG_POSTEVENT {
                EventName = enterEvent,
                PlayerActor = playerActor,
                PlayerGameObject = playerObj,
                PlayerSpawned = playerSpawned
            };

            Entity.ZoneRef.Tell(postEventMsg);
        }

        // Quest proximity goals are tied to the volume by name; if the player has one of
        // this volume's goals active, tell their quest service to complete it.
        NotifyProximityGoals(playerObj, playerActor, playerWizard);
        OfferTransportInteract(show: true, playerActor);

        string volumeName = _volume.m_volumeName;
        if (DailyAssignmentData.IsAssignmentVolume(volumeName)) {
            playerActor.Tell(new DailyAssignmentVolumeEntered { ZonePath = Entity.Zone?.ZonePath, VolumeName = volumeName });
        }
    }

    private void NotifyProximityGoals(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (_volumeGoals.Count == 0 || playerWizard is null) {
            return;
        }

        if (_encounterStarts.Count > 0) {
            StartEncounters(playerActor, playerWizard);
        }

        foreach (var (questName, goalName) in _volumeGoals) {
            var qInstance = playerWizard.QuestBehavior.CurrentQuestInstances
                .FirstOrDefault(q => q.QuestName == questName);
            if (qInstance is null || !qInstance.IsGoalActive(goalName)) {
                continue;
            }

            var gInstance = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goalName);
            if (gInstance is null) {
                continue;
            }

            playerActor.Tell(new ZONE_102_PROTOCOL.MSG_COMPLETEPROXIMITYGOAL {
                QuestID = qInstance.ID,
                GoalID = gInstance.ID,
            });
        }
    }

    private void OnProximityExit(CoreObject playerObj, IActorRef playerActor) {
        foreach (var exitEvent in _volume.m_exitEvents) {
            var postEventMsg = new ZONE_102_PROTOCOL.MSG_POSTEVENT {
                EventName = exitEvent,
                PlayerActor = playerActor,
                PlayerGameObject = playerObj
            };

            Entity.ZoneRef.Tell(postEventMsg);
        }

        OfferTransportInteract(show: false, playerActor);
    }

    private void OfferTransportInteract(bool show, IActorRef playerActor) {
        if (playerActor is null || _volume is null || Entity.Zone?.TriggersByName is not { } triggers) {
            return;
        }

        // A POI or quest volume must not offer a ladder. Only a volume named for that ride does.
        if (!InteractDoorTeleportComponent.HasTransportName(_volume.m_volumeName)
            && _volume.m_enterEvents?.Any(enter => InteractDoorTeleportComponent.HasTransportName((string)enter)) != true) {
            return;
        }

        var center = Entity.ActiveGameObject.m_location;
        Trigger match = null;
        var rank = 0;
        var distance = float.MaxValue;
        foreach (var trigger in triggers.Values) {
            if (!InteractDoorTeleportComponent.VolumeOwnsTransport(_volume, trigger, center.X, center.Y)) {
                continue;
            }

            var thisRank = TransportRank(_volume, trigger);
            var info = trigger.m_triggerObjInfo;
            var dx = center.X - (info?.m_locationX ?? center.X);
            var dy = center.Y - (info?.m_locationY ?? center.Y);
            var thisDistance = (dx * dx) + (dy * dy);
            if (thisRank < rank || (thisRank == rank && thisDistance >= distance)) {
                continue;
            }

            match = trigger;
            rank = thisRank;
            distance = thisDistance;
        }

        if (match is null) {
            var near = triggers.Values.FirstOrDefault(trigger =>
                InteractDoorTeleportComponent.IsTransportTrigger(trigger)
                && trigger.m_triggerObjInfo is { } info
                && ((center.X - info.m_locationX) * (center.X - info.m_locationX))
                    + ((center.Y - info.m_locationY) * (center.Y - info.m_locationY)) <= 800f * 800f);
            if (near is not null || InteractDoorTeleportComponent.HasTransportName(_volume.m_volumeName)) {
                Logger.Information("Transport volume {0} entered at {1},{2} radius {3}; no trigger matched. Nearest {4}.",
                    Logger.Args(_volume.m_volumeName, center.X, center.Y, _volume.m_radius, near?.m_triggerName));
            }

            return;
        }

        var actor = Entity.Zone.ActorFor(match.m_triggerName, (string)match.m_triggerObjInfo?.m_zoneTag)
            ?? Entity.SelfRef;
        if (actor is null) {
            Logger.Information("Transport volume {0} matched {1} but has no object to prompt.",
                Logger.Args(_volume.m_volumeName, match.m_triggerName));
            return;
        }

        actor.Tell(new TransportVolumePrompt {
            Show = show,
            PlayerActor = playerActor,
            TriggerName = match.m_triggerName,
        });
    }

    private static int TransportRank(Volume volume, Trigger trigger) {
        var fires = trigger.m_fireEvents;
        if (fires is { Count: > 0 } && volume.m_enterEvents?.Any(enter =>
                fires.Any(fire => string.Equals((string)enter, (string)fire, StringComparison.OrdinalIgnoreCase))) == true) {
            return 3;
        }

        var volumeName = VolumeComponent.WithoutCopyNumber(volume.m_volumeName);
        string[] names = [trigger.m_triggerName, (string)trigger.m_triggerObjInfo?.m_zoneTag];
        if (names.Any(name => string.Equals(volumeName, name, StringComparison.OrdinalIgnoreCase)
                              || string.Equals(volume.m_volumeName, name, StringComparison.OrdinalIgnoreCase))) {
            return 2;
        }

        return 1;
    }

}