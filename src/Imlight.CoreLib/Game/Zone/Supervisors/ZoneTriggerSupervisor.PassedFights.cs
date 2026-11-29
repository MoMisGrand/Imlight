/*
 * WAYS ON THAT OPEN AFTER A FIGHT THE WIZARD ALREADY WON
 *
 * A dungeon's way on often opens only when its boss dies: the Beastman Tunnels' (EM_Z01_MountainPath) "Trigger Exit"
 * waits for "Enable_Trigger Exit", which the boss's death trigger posts. A wizard who beat the boss for the quest and
 * comes back in a fresh copy of the dungeon meets no boss (the step is done, so it does not spawn), and the way on never
 * opened, so the wizard could not go on to Mountain Village's elevator for EM-AERI-J-MAIN-006 step 13.
 *
 * When a wizard enters a zone that one of their quests has already gone through (the step before the one under way was
 * here, the one under way is in a place right by it: ResTeleportHandler.OnwardStepOf), the events that turn on its
 * teleport triggers are posted for them, as long as only a fight's end posts those events. The game files are not changed.
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Zone.Supervisors;

internal sealed partial class ZoneTriggerSupervisor {

    private void OpenPassedFights(ZONE_102_PROTOCOL.MSG_POSTEVENT message) {
        if (message.PlayerActor is null) {
            return;
        }

        try {
            // Event -> whether only triggers that fire on a won fight (Monster_Killed) post it.
            var postedBy = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (trigger, _) in _orderedTriggers) {
                foreach (var post in trigger?.m_results?.m_results?.OfType<ResPostEvent>() ?? []) {
                    string name = post.m_eventName;
                    if (string.IsNullOrEmpty(name)) {
                        continue;
                    }

                    var byFight = trigger.m_fireEvents?.Any(e => (string) e == "Monster_Killed") == true;
                    postedBy[name] = postedBy.TryGetValue(name, out var before) ? before && byFight : byFight;
                }
            }

            var events = new List<string>();
            foreach (var (trigger, _) in _orderedTriggers) {
                var on = trigger?.m_activateEvents?.Select(e => (string) e).Where(e => !string.IsNullOrEmpty(e)).ToList() ?? [];
                if (on.Count == 0 || on.Contains(START_ZONE_EVENT) || !HasTeleportResult(trigger)
                    || Zone.ScriptState.IsTriggerEnabled(trigger.m_triggerName)) {
                    continue;
                }

                events.AddRange(on.Where(e => postedBy.TryGetValue(e, out var byFight) && byFight));
            }

            if (events.Count == 0
                || Imlight.CoreLib.Game.Results.Handlers.ResTeleportHandler.OnwardStepOf(Zone.ZonePath,
                    Core.ZoneTrigger.QueryWizard(message.PlayerActor)) is not { } onward) {
                return;
            }

            foreach (var name in events.Distinct()) {
                Logger.Information("Zone {0}: {1} goes on in {2}, so this zone's fight is behind them; posting {3} to open the way on.",
                    Logger.Args(Zone.ZonePath, onward.Quest, onward.Zone, name));
                Self.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
                    EventName = name,
                    PlayerActor = message.PlayerActor,
                    PlayerGameObject = message.PlayerGameObject,
                });
            }
        }
        catch (Exception ex) {
            Logger.Debug("Zone {0}: could not check fights already won: {1}", Logger.Args(Zone.ZonePath, ex.Message));
        }
    }

}
