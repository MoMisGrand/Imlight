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
 * INTERACT PERSONA GOAL COMPONENT
 * ========================================================================
 * 
 * PURPOSE:
 * Manages persona goal completion interactions for NPCs that are targets of persona goals.
 * Shows the bright yellow '?' wizbang when a player can complete a persona goal with this NPC.
 * 
 * USAGE EXAMPLE:
 * Automatically attached to NPCs that are referenced as persona goals in quest templates.
 * 
 * NOTE:
 * Only attaches to NPCs that are referenced by name in PersonaGoalTemplate entries.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 09/27/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.Math;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal class PlayerPersonaGoalState {

    public bool HasActiveGoal { get; set; }
    public PersonaGoalTemplate ActiveGoal { get; set; }
    public ulong ActiveQuestId { get; set; }
    public ulong ActiveGoalId { get; set; }
    public DateTime LastUpdated { get; set; }

}

internal sealed class InteractPersonaGoalComponent(ZoneEntity entity)
    : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory, IWithTimers {

    private const string COMPLETE_NPC_ICON = "Complete";
    private const double WIZBANG_UPDATE_INTERVAL_SECONDS = 1.0;
    private const float QUEST_COMPLETION_TRANSITION_DELAY_MS = 150f;

    public string ServiceName => "QuestPersonaGoalService";
    public string NpcIcon => "";
    public string NpcNameKey => null;
    public string NpcTextKey => null;
    public string StateName => "";
    public string InteractWizBang => "";
    public string DisplayKey => "";

    public ITimerScheduler Timers { get; set; }

    private WizBangs _wizBang = WizBangs.None;
    public WizBangs WizBang {
        get => _wizBang;
        private set {
            _wizBang = value;
        }
    }

    private readonly Dictionary<string, List<PersonaGoalTemplate>> _personaGoalsByQuest = [];
    private readonly Dictionary<ulong, DateTime> _lastWizBangUpdate = [];
    private readonly Dictionary<ulong, PlayerPersonaGoalState> _cachedPlayerStates = [];
    private string _npcName;

    public static bool ShouldAttachToEntity(CoreTemplate template) {
        if (template is not GameObjectTemplate goTemplate ||
            !template.m_behaviors.Any(x => x is NPCBehaviorTemplate) ||
            template.m_behaviors.Any(x => x is DuelistBehaviorTemplate)) {

            return false;
        }

        var npcName = goTemplate.m_objectName;

        // Check if this NPC is referenced as a persona goal target in any quest (or the Manager's Quest Editor made it one).
        var personas = PersonaNames();
        if (!string.IsNullOrEmpty(npcName) && personas.Contains(Imlight.CoreLib.Game.Quests.PersonaName.Key(npcName))
            || IsRegistrarTemplate(npcName) && personas.Any(IsRegistrarTemplate)
            || Imlight.CoreLib.Game.Quests.QuestOptions.NamesNpc(goTemplate.m_templateID)) {
            return true;
        }

        // Some Ravenwood zone copies use a localized NPC template name rather than the quest's
        // suffixed object name. Attach the service to Lincoln copies so OnStart can resolve the
        // alias with the actual zone context.
        var englishName = Locale.GetEnglishName(goTemplate.m_displayName.ToString());
        return englishName.Contains("Lincoln", StringComparison.OrdinalIgnoreCase)
            && SpiralDB.QuestTemplates.Where(x => x?.m_goals is not null)
                .SelectMany(quest => quest.m_goals.OfType<PersonaGoalTemplate>())
                .Any(goal => IsRegistrarTemplate(goal.m_personaName)
                    && goal.m_destinationZone.ToString().Contains("Ravenwood", StringComparison.OrdinalIgnoreCase));
    }

    // A class, not a value tuple: zones read it on threads of their own, so it must never be half written.
    private static Tuple<int, HashSet<string>> s_personaNames = Tuple.Create(-1, new HashSet<string>());
    private static readonly object s_personaNamesLock = new();

    // The persona of every "talk to" step, worked out once for each set of quest changes (it was once for every NPC).
    private static HashSet<string> PersonaNames() {
        var known = s_personaNames;
        if (known.Item1 == Imlight.CoreLib.Game.Quests.QuestOptions.Version) {
            return known.Item2;
        }

        // One thread works it out; the rest wait for that one instead of each working it out at once.
        lock (s_personaNamesLock) {
            known = s_personaNames;
            var version = Imlight.CoreLib.Game.Quests.QuestOptions.Version;
            if (known.Item1 == version) {
                return known.Item2;
            }

            var names = SpiralDB.QuestTemplates
                .Where(quest => quest?.m_goals is not null)
                .SelectMany(quest => quest.m_goals.OfType<PersonaGoalTemplate>())
                .Select(goal => (string) goal.m_personaName)
                .Where(name => !string.IsNullOrEmpty(name))
                .SelectMany(name => new[] { name, Imlight.CoreLib.Game.Quests.PersonaName.Key(name) })
                .ToHashSet(StringComparer.Ordinal);
            s_personaNames = Tuple.Create(version, names);

            return names;
        }
    }

    public static Vector3? ActiveGoalSpot(ZoneEntity entity, Wizard wizard) {
        var component = entity.GetComponentOfType<InteractPersonaGoalComponent>();
        var placed = entity.ActiveGameObject?.m_location;
        if (component is null || wizard is null || !placed.HasValue) return null;

        try {
            var state = component.GetOrUpdatePlayerState(wizard);
            // Only an NPC to talk to moves to the arrow's spot. An object to use stays where the zone places it: the
            // Winch Vine (EM-Winch01, EM-AERI-J-MAIN-006) went 470 away from where the wizard sees it, and its Press X
            // never showed (2026-11-28).
            if (!state.HasActiveGoal || state.ActiveGoal is not PersonaGoalTemplate) return null;
            // And only when this very object is the one the talk step names, in its zone: a talk step of another quest
            // moved the Vine Barrier (EM-Vine_Blocker, EM-AERI-J-ENC-002) away from where it stands (2026-11-28).
            if (!IsActiveTargetInZone(entity, wizard)) return null;
            var questName = wizard.QuestBehavior.CurrentQuestInstances
                .FirstOrDefault(q => q.ID == state.ActiveQuestId)?.QuestName;
            var quest = questName is null ? null : QuestTemplateCollection.GetQuestByName(questName);
            if (quest is null) return null;

            foreach (var (zone, spot) in QuestArrowGoals.GetSpots(quest, state.ActiveGoal)) {
                var destination = state.ActiveGoal.m_destinationZone;
                if (!string.IsNullOrEmpty(destination)
                    && !string.Equals(zone, destination, StringComparison.OrdinalIgnoreCase)) continue;
                var dx = spot.X - placed.Value.X;
                var dy = spot.Y - placed.Value.Y;
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance > 600d && distance < 8000d) return spot;
            }
        } catch {
        }
        return null;
    }

    /// <summary>
    /// True when the wizard has an active quest goal whose persona is this entity. Such an NPC shows
    /// the goal instead of his quest offers and underway entries.
    /// </summary>
    public static bool HasPendingGoalFor(ZoneEntity entity, Wizard wizard) {
        var personaGoalComponent = entity.GetComponentOfType<InteractPersonaGoalComponent>();

        return personaGoalComponent != null && personaGoalComponent.GetServiceOptions(wizard).Any();
    }

    // Only an active talk goal for this persona in its destination zone can override a hide.
    internal static bool IsActiveTargetInZone(ZoneEntity entity, Wizard wizard) {
        var component = entity.GetComponentOfType<InteractPersonaGoalComponent>();
        if (component is null || wizard is null) {
            return false;
        }

        if (component._goalsVersion != Imlight.CoreLib.Game.Quests.QuestOptions.Version) {
            component.CachePersonaGoals();
        }

        return component.FindActivePersonaGoal(wizard, exactTargetInZone: true).HasValue;
    }

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard wizard) {
        if (wizard is null) {
            yield break;
        }

        // While the player is in the trainer's spell picker, do not keep the quest choice mixed into
        // the spell list. The goal is offered again when the NPC menu is closed.
        if (InteractTrainerComponent.IsShowingSpellOptions(Entity, wizard)) {
            yield break;
        }

        var state = GetOrUpdatePlayerState(wizard, forceUpdate: true);

        // The memento wizbang tick reads this property; refresh it from live state.
        WizBang = state.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;

        if (!state.HasActiveGoal || state.ActiveGoal == null) {
            yield break;
        }

        var questName = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == state.ActiveQuestId)?.QuestName;
        var qTemplate = questName is null ? null : QuestTemplateCollection.GetQuestByName(questName);

        yield return new GoalEntry {
            m_questID = state.ActiveQuestId,
            m_goalID = state.ActiveGoalId,
            m_goalTitle = state.ActiveGoal.m_goalTitle,
            m_questTitle = qTemplate?.m_questTitle ?? questName,
            m_displayKey = qTemplate?.m_questTitle ?? state.ActiveGoal.m_goalTitle,
            m_iconKey = COMPLETE_NPC_ICON,
            m_serviceName = ServiceName,
        };
    }

    public override void OnStart() {
        var npcDisplayName = string.Empty;
        if (Entity.Template is GameObjectTemplate goTemplate) {
            _npcName = goTemplate.m_objectName;
            npcDisplayName = Locale.GetEnglishName(goTemplate.m_displayName.ToString());
        }

        _npcDisplayName = npcDisplayName;
        CachePersonaGoals();
    }

    private string _npcDisplayName = string.Empty;
    private int _goalsVersion = -1;

    // The persona goals that reference this NPC, cached at start and again after the Manager changed quests.
    private void CachePersonaGoals() {
        _goalsVersion = Imlight.CoreLib.Game.Quests.QuestOptions.Version;
        _personaGoalsByQuest.Clear();
        _cachedPlayerStates.Clear();
        var questTemplates = QuestTemplateCollection
            .GetAllQuests()
            .Where(x => x is not null)
            .ToList();

        foreach (var questTemplate in questTemplates) {
            foreach (var goal in questTemplate.m_goals.OfType<PersonaGoalTemplate>()) {
                if (!PersonaNamesMatch(goal.m_personaName, _npcName, _npcDisplayName, Entity.Zone?.ZoneData?.m_zoneName)) {
                    continue;
                }

                if (!_personaGoalsByQuest.TryGetValue(questTemplate.m_questName, out var value)) {
                    value = [];
                    _personaGoalsByQuest[questTemplate.m_questName] = value;
                }

                value.Add(goal);
            }
        }
    }

    /// <summary>
    /// A persona goal names the NPC by its object name (WC-ST01-NPC04) or, in most quests, by the persona
    /// the NPC's template registers, which is the object name plus "_Persona" (WC-ST01-NPC03_Persona).
    /// </summary>
    private static bool IsPersonaOf(string personaName, string npcName)
        => Imlight.CoreLib.Game.Quests.PersonaName.Names(personaName, npcName);

    private static bool PersonaNamesMayMatch(string personaName, string npcName)
        => IsPersonaOf(personaName, npcName)
            || IsRegistrarTemplate(personaName) && IsRegistrarTemplate(npcName);

    /// <summary>
    /// The Commons and Ravenwood registrars have separate templates. The Ravenwood quest targets its
    /// suffixed template, but some Ravenwood zone data uses the shared template name for the spawned copy.
    /// Restrict that alias to Ravenwood so the Commons registrar cannot complete the Ravenwood goal.
    /// </summary>
    private static bool PersonaNamesMatch(string personaName, string npcName, string npcDisplayName, string zoneName)
        => IsPersonaOf(personaName, npcName)
            || IsRegistrarTemplate(personaName)
                && (IsRegistrarTemplate(npcName) || npcDisplayName.Contains("Lincoln", StringComparison.OrdinalIgnoreCase))
                && zoneName?.Contains("Ravenwood", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsRegistrarTemplate(string name)
        => name is "WC-HUB-NPC08" or "WC-HUB-NPC08-B" or "WC-HUB-NPC08-B_Persona";

    public override void OnPlayerJoin(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (_goalsVersion != Imlight.CoreLib.Game.Quests.QuestOptions.Version) {
            CachePersonaGoals();
        }

        if (_personaGoalsByQuest.Count <= 0) {
            WizBang = WizBangs.None;

            return;
        }

        var state = GetOrUpdatePlayerState(playerWizard, forceUpdate: true);
        WizBang = state.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;
    }

    public override void OnPlayerMove(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (_goalsVersion != Imlight.CoreLib.Game.Quests.QuestOptions.Version) {
            CachePersonaGoals();
        }

        if (playerWizard is null || _personaGoalsByQuest.Count <= 0) {
            return;
        }

        var now = DateTime.UtcNow;
        var playerId = playerWizard.CharId;

        if (_lastWizBangUpdate.TryGetValue(playerId, out var lastUpdate)) {
            if ((now - lastUpdate).TotalSeconds < WIZBANG_UPDATE_INTERVAL_SECONDS) {
                return;
            }
        }

        _lastWizBangUpdate[playerId] = now;
        var state = GetOrUpdatePlayerState(playerWizard, forceUpdate: true);
        WizBang = state.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;
    }

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        var state = GetOrUpdatePlayerState(playerCharacter, forceUpdate: true);
        if (state.HasActiveGoal) {
            HandlePersonaGoalCompletion(playerActor, playerCharacter, playerObject, state);

            return;
        }

        Entity.GetComponentOfType<InteractServiceMementoComponent>()?.EndTalk(playerActor, "no quest step here");
    }

    private PlayerPersonaGoalState GetOrUpdatePlayerState(Wizard wizard, bool forceUpdate = false) {
        if (_goalsVersion != Imlight.CoreLib.Game.Quests.QuestOptions.Version) {
            CachePersonaGoals();
        }

        var playerId = wizard.CharId;
        var now = DateTime.UtcNow;

        if (!forceUpdate && _cachedPlayerStates.TryGetValue(playerId, out var cachedState)) {
            if ((now - cachedState.LastUpdated).TotalSeconds < WIZBANG_UPDATE_INTERVAL_SECONDS
                && IsCachedGoalStillActive(wizard, cachedState)) {
                return cachedState;
            }
        }

        var state = new PlayerPersonaGoalState { LastUpdated = now };

        var activeGoalResult = FindActivePersonaGoal(wizard);
        if (activeGoalResult.HasValue) {
            state.HasActiveGoal = true;
            state.ActiveGoal = activeGoalResult.Value.Goal;
            state.ActiveQuestId = activeGoalResult.Value.QuestId;
            state.ActiveGoalId = activeGoalResult.Value.GoalId;
        }

        _cachedPlayerStates[playerId] = state;

        return state;
    }

    private static bool IsCachedGoalStillActive(Wizard wizard, PlayerPersonaGoalState state) {
        // The quest can end (completed, abandoned) inside the cache window, so the cached ids may be dead.
        if (!state.HasActiveGoal) {
            return true;
        }

        var quest = wizard.QuestBehavior.CurrentQuestInstances.FirstOrDefault(q => q.ID == state.ActiveQuestId);

        return quest is not null && quest.IsGoalActive(state.ActiveGoal.m_goalName);
    }

    private (PersonaGoalTemplate Goal, ulong QuestId, ulong GoalId)? FindActivePersonaGoal(Wizard wizard, bool exactTargetInZone = false) {
        // Find any of the player's current quests that have cached persona goals for this NPC.
        var relevantQuests = wizard.QuestBehavior.CurrentQuestInstances
            .Where(q => _personaGoalsByQuest.ContainsKey(q.QuestName))
            .ToList();

        // Then, check if any of those goals are active and can be completed with this NPC.
        foreach (var quest in relevantQuests) {
            if (!_personaGoalsByQuest.TryGetValue(quest.QuestName, out var questPersonaGoals)) {
                continue;
            }

            foreach (var goal in questPersonaGoals) {
                if (exactTargetInZone && (!IsPersonaOf(goal.m_personaName, _npcName)
                    || string.IsNullOrEmpty(goal.m_destinationZone)
                    || (!string.Equals(goal.m_destinationZone, Entity.Zone?.ZonePath, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(goal.m_destinationZone, Entity.Zone?.ZoneData?.m_zoneName, StringComparison.OrdinalIgnoreCase)))) {
                    continue;
                }

                var gInstance = quest.GoalProgress.FirstOrDefault(g => g.GoalName == goal.m_goalName);
                if (gInstance is null || !quest.IsGoalActive(goal.m_goalName)) {
                    continue;
                }

                return (goal, quest.ID, gInstance.ID);
            }
        }

        return null;
    }

    private void HandlePersonaGoalCompletion(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, PlayerPersonaGoalState state) {
        var goalCompleteMsg = new CHARACTER_103_PROTOCOL.MSG_COMPLETEPERSONAGOAL {
            QuestID = state.ActiveQuestId,
            GoalID = state.ActiveGoalId,
        };

        // Only trigger seamless transition if this persona goal completion will complete the quest.
        // The QuestService starts it once the goal has really completed: with a completion dialog that
        // is only after the player closes it, so a timer started here could re-offer mid-dialog.
        if (WillPersonaGoalCompletionCompleteQuest(playerCharacter, state)) {
            goalCompleteMsg.TransitionTarget = ActorRef;
            goalCompleteMsg.TransitionMessage = new ZONE_102_PROTOCOL.MSG_STARTSEAMLESSTRANSITION {
                PlayerActor = playerActor,
                PlayerCharacter = playerCharacter,
                PlayerObject = playerObject
            };
        }

        playerActor.Tell(goalCompleteMsg);

        // Invalidate cached state since quest status has changed after goal completion.
        _cachedPlayerStates.Remove(playerCharacter.CharId);

        // Recalculate wizbang immediately to check for new available goals.
        var newState = GetOrUpdatePlayerState(playerCharacter, forceUpdate: true);
        WizBang = newState.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;

        // A teacher's goal ends in the game's training window: send the spells it shows.
        InteractTrainerComponent.ShowSpellsAfterGoal(Entity, playerActor, playerCharacter);
    }

    private static bool WillPersonaGoalCompletionCompleteQuest(Wizard playerCharacter, PlayerPersonaGoalState state) {
        // Get the quest instance for this goal
        var qInstance = playerCharacter.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == state.ActiveQuestId);
        if (qInstance == null) {
            return false;
        }

        // Get the quest template.
        var qTemplate = QuestTemplateCollection.GetQuestByName(qInstance.QuestName);
        if (qTemplate?.m_goalLogic == null || qTemplate.m_goalLogic.Count == 0) {
            return false;
        }

        // Simulate what will happen after this persona goal is completed.
        // We need to check if completing this goal will result in quest completion.
        foreach (var gLogic in qTemplate.m_goalLogic) {
            // Check if this logic entry has prerequisites.
            if ((gLogic.m_goalsAND == null || gLogic.m_goalsAND.Count == 0) &&
                (gLogic.m_goalsOR == null || gLogic.m_goalsOR.Count == 0)) {
                continue;
            }

            // Check AND prerequisites - all must be complete (including our soon-to-be-completed goal).
            bool andPrereqsMet = true;
            if (gLogic.m_goalsAND != null) {
                foreach (var goalName in gLogic.m_goalsAND) {
                    // Consider our current goal as completed for this check.
                    bool isCompleted = goalName == state.ActiveGoal.m_goalName || qInstance.IsGoalCompleted(goalName);
                    if (!isCompleted) {
                        andPrereqsMet = false;
                        break;
                    }
                }
            }

            if (!andPrereqsMet) {
                continue;
            }

            // Check OR prerequisites - required count must be complete.
            if (gLogic.m_goalsOR != null && gLogic.m_goalsOR.Count > 0) {
                int completedORCount = 0;
                foreach (var goalName in gLogic.m_goalsOR) {
                    // Consider our current goal as completed for this check.
                    bool isCompleted = goalName == state.ActiveGoal.m_goalName || qInstance.IsGoalCompleted(goalName);
                    if (isCompleted) {
                        completedORCount++;
                    }
                }

                if (completedORCount < gLogic.m_requiredORCount) {
                    continue;
                }
            }

            // If this logic entry will complete the quest, return true.
            if (gLogic.m_completeQuest) {
                return true;
            }
        }

        return false;
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_STARTSEAMLESSTRANSITION))]
    private void HandleStartSeamlessTransition(ZONE_102_PROTOCOL.MSG_STARTSEAMLESSTRANSITION message) {
        var playerActor = message.PlayerActor;
        var playerCharacter = message.PlayerCharacter;
        var playerObject = message.PlayerObject;

        var serviceMementoComponent = Entity.GetComponentOfType<InteractServiceMementoComponent>();
        if (serviceMementoComponent == null) {
            Logger.Warning("Cannot trigger service re-evaluation: NPC {0} does not have InteractServiceMementoComponent",
                Logger.Args(Entity.ActiveGameObject.m_nMobileID));

            return;
        }

        // Only go on to the next quest when this NPC has one for the wizard now. Asking the game to talk again with
        // nothing to offer held the camera on the NPC.
        if (Entity.GetComponentOfType<InteractQuestOfferComponent>() is not { } offers || !offers.HasOfferFor(playerCharacter)) {
            // Said in the log, so a next quest that never came can be traced to its NPC and needs.
            Logger.Information("Next quest: {0} has none to offer {1} after the talk ({2}).",
                Logger.Args(Entity.Info?.m_zoneTag, playerCharacter?.CharId,
                    Entity.GetComponentOfType<InteractQuestOfferComponent>() is { } o ? o.WhyNoOffer(playerCharacter) : "it gives no quests"));
            return;
        }

        var reinteractMsg = new QUEST_MESSAGES_52_PROTOCOL.MSG_INTERACTNPC {
            GlobalID = Entity.ActiveGameObject.m_nMobileID,
            ServiceName = "",
            Reinteract = 2,
            ServiceIndex = 0,
            RequestedSigilMode = 0
        };
        playerActor.Tell(reinteractMsg);

        var delayedQuestOfferMsg = new ZONE_102_PROTOCOL.MSG_TRIGGERSEAMLESSTRANSITION {
            PlayerActor = playerActor,
            PlayerCharacter = playerCharacter,
            PlayerObject = playerObject
        };

        Timers.StartSingleTimer(
            "delayed_quest_offer",
            delayedQuestOfferMsg,
            TimeSpan.FromMilliseconds(QUEST_COMPLETION_TRANSITION_DELAY_MS));
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_TRIGGERSEAMLESSTRANSITION))]
    private void HandleSeamlessTransition(ZONE_102_PROTOCOL.MSG_TRIGGERSEAMLESSTRANSITION message) {
        var serviceMementoComponent = Entity.GetComponentOfType<InteractServiceMementoComponent>();
        if (serviceMementoComponent == null) {
            Logger.Warning("No service memento component found for delayed quest offer");

            return;
        }

        // The offer can be gone in the moment since the talk was asked for (taken on another NPC): end the talk.
        if (Entity.GetComponentOfType<InteractQuestOfferComponent>() is not { } offers || !offers.HasOfferFor(message.PlayerCharacter)) {
            serviceMementoComponent.EndTalk(message.PlayerActor, "next quest no longer offered");

            return;
        }

        var questOfferMsg = new ZONE_102_PROTOCOL.MSG_ZONEINTERACTION {
            GlobalID = Entity.ActiveGameObject.m_nMobileID,
            ServiceName = "QuestOfferService",
            ServiceIndex = 0,
            PlayerActor = message.PlayerActor,
            PlayerCharacter = message.PlayerCharacter,
            PlayerObject = message.PlayerObject,
            Reinteract = 2
        };

        serviceMementoComponent.ActorRef.Tell(questOfferMsg);
    }

}
