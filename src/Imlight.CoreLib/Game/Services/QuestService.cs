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
 * QUEST SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages in-game quest processing and player selection mechanisms
 * for administrative and interactive game functions.
 * 
 * USAGE EXAMPLE:
 * Internal service handling quest routing and player context
 * management within the game server session.
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 09/27/2026
 */

using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Groups;
using Imlight.CoreLib.Game.Madlibs;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Game.Quests;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.Results;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Misc;
using Imlight.CoreLib.WizardData.Models.Player;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Imlight.CoreLib.Game.Services;

internal partial class QuestService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const float DEFAULT_KILL_COLLECT_CHANCE = 0.5f;
    private const string QUEST_COMPLETED_ENTRY = "Complete";
    private const string GOAL_COMPLETE_EVENT_PREFIX = "GoalComplete_";
    private const string GOAL_COMPLETION_DIALOG_TAG = "Completion";
    private const string DIALOG_ENTRY_EVENT_COMPLETION = "ENTRY";

    private const float FIRST_RUN_XP_SCALE = 1f;
    private const float SECOND_RUN_XP_SCALE = 0.5f;
    private const float LATER_RUN_XP_SCALE = 0f;
    private static readonly TimeSpan INSTANCE_QUERY_TIMEOUT = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How a goal completes: on the player's own progress, because another player in the instance completed it, or
    /// as the instance's progress is replayed to a player who joins late.
    /// </summary>
    private enum GoalCompletion {
        Own,
        Shared,
        CatchUp,
    }

    private static readonly TimeSpan PENDING_GOAL_DIALOG_TIMEOUT = TimeSpan.FromMinutes(2);
    // The game shows the next quest's offer right after the last dialog closes; 1.5 s (twice over) read as lag.
    private static readonly TimeSpan PERSONA_TRANSITION_DELAY = TimeSpan.FromMilliseconds(100);

    private readonly List<QuestTemplate> _cachedQuestOffers = [];
    // Offers that followed straight on from the quest just finished, by quest name: the NPC to let the game out of
    // the talk once the offer is answered (MSG_RELEASECHAINEDTALK).
    private readonly Dictionary<string, IActorRef> _chainedOfferTalks = new(StringComparer.Ordinal);
    private readonly List<QuestTemplate> _questTemplateCache = [];
    private int _questTemplateVersion = QuestOptions.Version;

    // The quests this session has used. After the Manager changed quests (QuestOptions), each is swapped for the one now in use.
    private List<QuestTemplate> CachedQuestTemplates {
        get {
            if (_questTemplateVersion != QuestOptions.Version) {
                _questTemplateVersion = QuestOptions.Version;
                for (var i = 0; i < _questTemplateCache.Count; i++) {
                    if (QuestTemplateCollection.GetQuestByName(_questTemplateCache[i].m_questName) is { } now) {
                        _questTemplateCache[i] = now;
                    }
                }

                // An offer made before the change is taken as it is now.
                for (var i = 0; i < _cachedQuestOffers.Count; i++) {
                    if (QuestTemplateCollection.GetQuestByName(_cachedQuestOffers[i].m_questName) is { } now) {
                        _cachedQuestOffers[i] = now;
                    }
                }
            }

            return _questTemplateCache;
        }
    }
    private readonly ObjectSerializer _goalSerializer = new(false);

    /// <summary>
    /// A persona goal whose completion dialog is on the player's screen. Live completes a persona goal only
    /// when the client reports that dialog finished (MSG_COMPLETEPERSONA, or MSG_COMPLETEDIALOG), so the goal,
    /// its results (e.g. a teleport) and the next goals wait here. Nothing is written to the character before
    /// then: if the session ends or the player changes zone first, the goal is still active and talking to
    /// the NPC replays it.
    /// </summary>
    private sealed record PendingGoalCompletion(ulong QuestId, ulong GoalId,
        IActorRef TransitionTarget, IServerMessage TransitionMessage, DateTime ShownAt);

    /// <summary>
    /// The NPC cannot be clicked while its dialog is up, so the same goal asked for again after this long
    /// means the dialog was closed without the client saying so: the goal completes then.
    /// </summary>
    private static readonly TimeSpan PENDING_GOAL_REASK_GRACE = TimeSpan.FromSeconds(2);

    private readonly List<PendingGoalCompletion> _pendingGoalCompletions = [];
    private bool _clientReportsPersonaCompletion;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new QuestService(parentActor));

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PRELOGIN))]
    private void ReceiveSendQuests(ZONE_102_PROTOCOL.MSG_PRELOGIN message) {
        // A completion dialog does not survive a zone change. Its goal was never completed, so it is
        // resent below as active and the player can talk to the NPC again.
        DropPendingGoalCompletions("zone change");

        var wizard = GetActiveWizard();
        RemoveDungeonQuestsOutsideZone(wizard);
        ForgetStaleClientQuests(wizard);

        // Quests that got new steps since they were started get them, and quest objects the active steps need again lose
        // their used look before the zone sends the wizard's mods (QuestSafety).
        PrepareQuestsForZone(wizard);

        foreach (var qInstance in wizard.QuestBehavior.CurrentQuestInstances) {
            // A client back on a retry or reattach still lists the quests it had: take each off before it is resent,
            // or the quest helper shows it twice.
            if (message.ClientKeptState) {
                SendRemoveQuest(qInstance.ID);
            }

            var qTemplate = QuestTemplateCollection.GetQuestByName(qInstance.QuestName);
            if (qTemplate is null) {
                Logger.Warning("Quest '{0}' of {1} has no template; it is not sent to the quest book.",
                    Logger.Args(qInstance.QuestName, wizard.CharId));

                continue;
            }

            // Cache the quest template so we can reference it later if needed.
            if (!CachedQuestTemplates.Contains(qTemplate)) {
                CachedQuestTemplates.Add(qTemplate);
            }

            if (!IsShownInQuestBook(qTemplate, wizard)) {
                continue;
            }

            // One quest whose data the server cannot send must not keep every quest after it out of the quest book.
            try {
                SendQuestResumeMessage(qTemplate, qInstance);
            }
            catch (Exception e) {
                Logger.Warning("Quest '{0}' of {1} could not be sent to the quest book; the others still are. {2}",
                    Logger.Args(qInstance.QuestName, wizard.CharId, e.Message));
            }
        }
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE))]
    private void ReceivePostAttach(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE message) {
        var wizard = GetActiveWizard();

        // Drop quest instance IDs that no longer have a backing instance before
        // any grant or waypoint logic runs on them.
        wizard.QuestBehavior.PruneStaleQuestIds();
        NoteProgress(wizard);

        // Dungeon quests are force-added on entry (a quest marked by a ReqInZone requirement for this
        // zone). Grant BEFORE the waypoint check so a fresh quest's enter-the-dungeon goal completes on
        // this same attach.
        TryGrantDungeonQuests(wizard, reconcileWithInstance: true);
        StartZoneEncounters(wizard);
        // A follow-on quest that starts by itself waited only for the quest before it to end: one that also needs a level
        // (AR-MidEM-MAIN-001 "Of Note" needs 125) never started once the wizard got there. Looked at again on every
        // zone entry, whatever changed (a level, an item, a badge).
        TryAutoStartQuests(wizard);
        QuestLeftovers.ReleaseHidesBlockingActiveUsage(wizard);
        QuestLeftovers.ReleaseHidesBlockingActivePersonaGoals(wizard);
        QuestHiddenObjects.ReleaseFinishedHides(wizard);
        SessionActor.GetZoneActor()?.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = "QuestStateChanged",
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject(),
            RetryRefused = true,
        });

        // Entering the zone may have triggered waypoint goals for quests.
        CheckForWaypointGoalZoneEntry(wizard);

        // Exiting the previous zone may have triggered waypoint goals for quests.
        CheckForWaypointGoalZoneExit(wizard);

        // Gates finished go-to steps opened here stay open (QuestLeftovers.OpenedWays).
        ReopenFinishedWays(wizard);

        // A quest with nothing to do, or a step that needs something turned off, is put right (QuestSafety).
        RepairActiveQuests(wizard, fromCommand: false);

        // The zone checked its EnterZone triggers before these goals moved on; triggers waiting on the next goal
        // (Old Judd in Caretaker's Tower needs "Goal 2" active) get another look now.
        RecheckEntryTriggers();
        QuestLeftovers.ReleaseHidesBlockingActiveUsage(wizard);
        QuestLeftovers.ReleaseHidesBlockingActivePersonaGoals(wizard);
        QuestHiddenObjects.ReleaseFinishedHides(wizard);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_SENDQUESTOFFERCACHEOPTION))]
    private void ReceiveQuestOfferCache(CHARACTER_103_PROTOCOL.MSG_SENDQUESTOFFERCACHEOPTION message) {
        // An NPC component (InteractQuestComponent) has sent us a quest offer to cache.
        // We need to store this in the player's session context so that when they
        // accept the quest, we can process it.
        var quest = message.Quest;
        if (quest == null) {
            // Invalid quest data, ignore.
            return;
        }

        _cachedQuestOffers.Add(quest);
        if (message.ChainedTalkNpc is not null) {
            _chainedOfferTalks[quest.m_questName] = message.ChainedTalkNpc;
        }
        else {
            _chainedOfferTalks.Remove(quest.m_questName);
        }
    }

    [MessageHandler(typeof(QUEST_MESSAGES_52_PROTOCOL.MSG_DECLINEQUEST))]
    private void ReceiveQuestDecline(QUEST_MESSAGES_52_PROTOCOL.MSG_DECLINEQUEST message)
        => ReleaseChainedTalk(message.QuestName, accepted: false);

    // The game does not leave a talk the server asked it into (the next quest offered straight after the last one):
    // without this the camera stayed on the NPC after the offer was answered.
    private void ReleaseChainedTalk(string questName, bool accepted) {
        if (questName is null || !_chainedOfferTalks.Remove(questName, out var npc)) {
            return;
        }

        npc.Tell(new ZONE_102_PROTOCOL.MSG_RELEASECHAINEDTALK {
            PlayerActor = SessionActor.ActorRef,
            QuestName = questName,
            Accepted = accepted,
        });
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_COMPLETEPERSONAGOAL))]
    private void ReceiveCompletePersonaGoal(CHARACTER_103_PROTOCOL.MSG_COMPLETEPERSONAGOAL message) {
        var questId = message.QuestID;
        var goalId = message.GoalID;

        // Check if this player has this quest and goal active.
        var wizard = GetActiveWizard();
        var qInstance = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == questId);
        if (qInstance == null) {
            Logger.Warning("Player '{0}' attempted to complete goal ID '{1}' for quest ID '{2}' but does not have that quest active.",
                Logger.Args(wizard.CharId, goalId, questId));

            return;
        }

        var gInstance = qInstance.GoalProgress
            .FirstOrDefault(g => g.ID == goalId);
        if (gInstance == null || !qInstance.IsGoalActive(gInstance.GoalName)) {
            Logger.Warning("Player '{0}' attempted to complete goal ID '{1}' for quest ID '{2}' but does not have that goal active.",
                Logger.Args(wizard.CharId, goalId, questId));

            return;
        }

        // Get the goal template for this goal.
        var qTemplate = CachedQuestTemplates
            .FirstOrDefault(q => q.m_questName == qInstance.QuestName);
        if (qTemplate == null) {
            Logger.Error("Failed to find quest template for quest '{0}' when completing goal ID '{1}'",
                Logger.Args(qInstance.QuestName, goalId));

            return;
        }

        var gTemplate = qTemplate.m_goals
            .FirstOrDefault(g => g.m_goalName == gInstance.GoalName);
        if (gTemplate == null) {
            Logger.Error("Failed to find goal template for goal '{0}' in quest '{1}' when completing goal ID '{2}'",
                Logger.Args(gInstance.GoalName, qInstance.QuestName, goalId));

            return;
        }

        if (gTemplate.m_goalType != GOAL_TYPE.GOAL_TYPE_PERSONA) {
            Logger.Warning("Player '{0}' attempted to complete goal ID '{1}' for quest ID '{2}' but that goal is not a persona goal.",
                Logger.Args(wizard.CharId, goalId, questId));

            return;
        }

        // Live sends a persona goal's completion dialog first and completes the goal only when the client
        // reports the dialog closed (MSG_COMPLETEDIALOG). Show it now and finish the goal from there.
        if (FindDialogue(gTemplate.m_dialogList, GOAL_COMPLETION_DIALOG_TAG) is not null) {
            var pending = _pendingGoalCompletions.FirstOrDefault(p => p.QuestId == questId && p.GoalId == goalId);
            if (pending is not null) {
                if (DateTime.UtcNow - pending.ShownAt < PENDING_GOAL_REASK_GRACE) {
                    Logger.Debug("Player '{0}' asked again to complete goal ID '{1}' for quest ID '{2}' while its completion dialog is open; ignoring.",
                        Logger.Args(wizard.CharId, goalId, questId));

                    return;
                }

                Logger.Information("Player '{0}' talked again for goal ID '{1}' of quest ID '{2}' with no dialog close reported; completing the goal.",
                    Logger.Args(wizard.CharId, goalId, questId));
                FinishPendingGoalCompletion(pending);

                return;
            }

            ShowGoalCompletionDialogue(gTemplate, questId, goalId);

            _pendingGoalCompletions.Add(new PendingGoalCompletion(questId, goalId,
                message.TransitionTarget, message.TransitionMessage, DateTime.UtcNow));
            Timers.StartSingleTimer(
                PendingGoalTimerKey(questId, goalId),
                new CHARACTER_103_PROTOCOL.MSG_GOALDIALOGTIMEOUT { QuestID = questId, GoalID = goalId },
                PENDING_GOAL_DIALOG_TIMEOUT);

            return;
        }

        CompleteGoal(qInstance, gTemplate);
        StartPersonaTransition(message.TransitionTarget, message.TransitionMessage);
    }

    [MessageHandler(typeof(QUEST_MESSAGES_52_PROTOCOL.MSG_COMPLETEPERSONA))]
    private void ReceiveCompletePersona(QUEST_MESSAGES_52_PROTOCOL.MSG_COMPLETEPERSONA message) {
        // Live's client sends this when a persona goal's completion dialog ends, naming the quest and goal.
        _clientReportsPersonaCompletion = true;

        var pending = _pendingGoalCompletions
            .FirstOrDefault(p => p.QuestId == message.QuestID && p.GoalId == message.GoalID);
        if (pending is null) {
            return;
        }

        FinishPendingGoalCompletion(pending);
    }

    // Picking a quest to follow in the quest book: the client moves the star, the goal text and the arrow itself and
    // only tells us. Anything sent back (its goals in v0.10.284, the whole quest in v0.10.292) made the client drop
    // the goal text and arrow, even when the quest picked was the one already followed.
    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_SWITCHACTIVEQUEST))]
    private void ReceiveSwitchActiveQuest(WIZARD2_53_PROTOCOL.MSG_SWITCHACTIVEQUEST message) {
        Logger.Debug("Quest book: {0} follows quest {1}, goal {2}.",
            Logger.Args(GetActiveWizard()?.CharId, message.ActiveQuestGID, message.ActiveGoalGID));
    }

    // The quest book's dialog history asks for a quest's dialog by the hash of its name. The game keeps its own copy
    // of every line it was shown (Data\GameData\DialogCache\<wizard>\<quest hash>.quest) and replaces that copy with
    // our answer, keeping only lines marked m_meetsRequirements. The quest files leave that mark off, so every answer
    // wiped the history to empty rows. We answer with every line the wizard has been told for the quest so far, each
    // marked, which also refills a history that was wiped.
    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_REQUESTQUESTDIALOG))]
    private void ReceiveRequestQuestDialog(WIZARD_12_PROTOCOL.MSG_REQUESTQUESTDIALOG message) {
        var wizard = GetActiveWizard();
        QuestInstance qInstance = null;
        QuestTemplate qTemplate = null;
        foreach (var quest in wizard?.QuestBehavior.CurrentQuestInstances ?? []) {
            var template = quest is null ? null : GetQuestTemplate(quest.QuestName);
            if (template is not null && StringHash.Compute(template.m_questName) == message.QuestNameID) {
                qInstance = quest;
                qTemplate = template;

                break;
            }
        }

        int parts = 0;
        var dialog = qTemplate is null ? null : BuildDialogHistory(qTemplate, qInstance, wizard, out parts);
        if (dialog is null) {
            Logger.Information("Quest book: no dialog history for quest hash {0} ({1}).",
                Logger.Args(message.QuestNameID, qTemplate?.m_questName ?? "not one of the player's quests"));

            return;
        }

        if (!new ObjectSerializer(false).Serialize(dialog, 16, out var data)) {
            Logger.Error("Quest book: the dialog history of quest {0} could not be serialized.", Logger.Args(qTemplate.m_questName));

            return;
        }

        Logger.Information("Quest book: dialog history for quest {0}: {1} lines from {2} dialogs.",
            Logger.Args(qTemplate.m_questName, dialog.m_dialogEntries.Count, parts));
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_QUESTDIALOG {
            QuestNameID = message.QuestNameID,
            ActorDialog = data,
        });
    }

    /// <summary>
    /// Every line the wizard has been told for this quest, in the order told: the offer ("Prep") and start of the
    /// quest, then for each step started its "Prep" and for each step done its "Completion". The lines are copies
    /// marked m_meetsRequirements (the game drops unmarked ones from its history); lines whose own needs the wizard
    /// does not meet are left out. Null when there is nothing to show.
    /// </summary>
    private static ActorDialog BuildDialogHistory(QuestTemplate qTemplate, QuestInstance qInstance, Wizard wizard, out int parts) {
        parts = 0;
        var told = new List<ActorDialog>();
        void Add(ActorDialogListBase list, string tag) {
            if (FindDialogue(list, tag) is { } found && !told.Contains(found)) {
                told.Add(found);
            }
        }

        Add(qTemplate.m_dialogList, "Prep");
        Add(qTemplate.m_dialogList, "Start");
        foreach (var goal in qTemplate.m_goals ?? []) {
            if (goal is null || qInstance is null) {
                continue;
            }

            bool done = qInstance.IsGoalCompleted(goal.m_goalName);
            if (done || qInstance.IsGoalActive(goal.m_goalName)) {
                Add(goal.m_dialogList, "Prep");
            }

            if (done) {
                Add(goal.m_dialogList, GOAL_COMPLETION_DIALOG_TAG);
            }
        }

        var history = new ActorDialog {
            m_dialogTag = told.FirstOrDefault()?.m_dialogTag ?? "",
            m_dialogEntries = [],
            m_madlibs = [],
            m_dialogEvents = [],
        };
        foreach (var dialog in told) {
            QuestMadlibs.NameDialogSpeakers(dialog);
            foreach (var entry in dialog.m_dialogEntries ?? []) {
                if (entry is null || !MeetsLineNeeds(entry, wizard)) {
                    continue;
                }

                var copy = (ActorDialogEntry) s_memberwiseClone.Invoke(entry, null);
                copy.m_meetsRequirements = true;
                history.m_dialogEntries.Add(copy);
            }

            foreach (var madlib in dialog.m_madlibs ?? []) {
                if (madlib is not null && !history.m_madlibs.Any(m => m.m_index == madlib.m_index)) {
                    history.m_madlibs.Add(madlib);
                }
            }
        }

        parts = told.Count;

        return history.m_dialogEntries.Count > 0 ? history : null;
    }

    private static readonly System.Reflection.MethodInfo s_memberwiseClone = typeof(object).GetMethod(
        "MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static bool MeetsLineNeeds(ActorDialogEntry entry, Wizard wizard) {
        if (entry.m_requirements?.m_requirements is not { Count: > 0 } || wizard is null) {
            return true;
        }

        try {
            return RequirementDispatcher.EvaluateRequirements(entry.m_requirements,
                new GenericRequirementContext(requirements: entry.m_requirements, playerRef: null, playerObj: null, wizard: wizard));
        } catch (Exception ex) {
            Logger.Debug("Quest book: a dialog line's needs could not be checked ({0}); it is shown.", Logger.Args(ex.Message));

            return true;
        }
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG))]
    private void ReceiveCompleteDialog(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG message) {
        // The client sends CompletionType "ENTRY" when it reaches an entry with a dialog event, and an
        // empty CompletionType once the dialog window closes. Only the close finishes a goal, and only
        // for a client that has not shown it reports persona completions itself.
        string completionType = message.CompletionType;
        if (string.Equals(completionType, DIALOG_ENTRY_EVENT_COMPLETION, StringComparison.OrdinalIgnoreCase)) {
            return;
        }

        if (_clientReportsPersonaCompletion || _pendingGoalCompletions.Count == 0) {
            return;
        }

        // Every dialog we send carries MobileID 0, so the close can't be matched by NPC. Dialogs close in
        // the order they were shown: the oldest pending goal is the one whose dialog just closed.
        FinishPendingGoalCompletion(_pendingGoalCompletions[0]);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_GOALDIALOGTIMEOUT))]
    private void ReceiveGoalDialogTimeout(CHARACTER_103_PROTOCOL.MSG_GOALDIALOGTIMEOUT message) {
        var pending = _pendingGoalCompletions
            .FirstOrDefault(p => p.QuestId == message.QuestID && p.GoalId == message.GoalID);
        if (pending is null) {
            return;
        }

        // A safety net only: a long voiced dialog can legitimately stay open for a minute.
        Logger.Warning("No dialog close reported for goal ID '{0}' of quest ID '{1}' after {2}; completing the goal anyway.",
            Logger.Args(message.GoalID, message.QuestID, PENDING_GOAL_DIALOG_TIMEOUT));

        FinishPendingGoalCompletion(pending);
    }

    private void FinishPendingGoalCompletion(PendingGoalCompletion pending) {
        _pendingGoalCompletions.Remove(pending);
        Timers.Cancel(PendingGoalTimerKey(pending.QuestId, pending.GoalId));

        // Re-check: the quest may have been dropped or the goal completed elsewhere while the dialog was up.
        var wizard = GetActiveWizard();
        var qInstance = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == pending.QuestId);
        var gInstance = qInstance?.GoalProgress
            .FirstOrDefault(g => g.ID == pending.GoalId);
        if (gInstance == null || !qInstance.IsGoalActive(gInstance.GoalName)) {
            Logger.Warning("Goal ID '{0}' of quest ID '{1}' is no longer active when its completion dialog closed; nothing to complete.",
                Logger.Args(pending.GoalId, pending.QuestId));

            return;
        }

        var gTemplate = CachedQuestTemplates
            .FirstOrDefault(q => q.m_questName == qInstance.QuestName)?.m_goals
            .FirstOrDefault(g => g.m_goalName == gInstance.GoalName);
        if (gTemplate == null) {
            Logger.Error("Failed to find goal template for goal '{0}' in quest '{1}' when its completion dialog closed.",
                Logger.Args(gInstance.GoalName, qInstance.QuestName));

            return;
        }

        // The dialog was already shown when the player talked to the NPC.
        CompleteGoal(qInstance, gTemplate, showCompletionDialogue: false);
        StartPersonaTransition(pending.TransitionTarget, pending.TransitionMessage);
    }

    private void DropPendingGoalCompletions(string reason) {
        foreach (var pending in _pendingGoalCompletions) {
            Timers.Cancel(PendingGoalTimerKey(pending.QuestId, pending.GoalId));

            Logger.Debug("Goal ID '{0}' of quest ID '{1}' left active: its completion dialog was interrupted by {2}.",
                Logger.Args(pending.GoalId, pending.QuestId, reason));
        }

        _pendingGoalCompletions.Clear();
    }

    private void StartPersonaTransition(IActorRef target, IServerMessage transitionMessage) {
        if (target is null || transitionMessage is null) {
            return;
        }

        // The NPC re-offers after the quest completion's results have had a moment to land.
        Context.System.Scheduler.ScheduleTellOnce(PERSONA_TRANSITION_DELAY, target, transitionMessage, Self);
    }

    private static string PendingGoalTimerKey(ulong questId, ulong goalId)
        => $"goal-dialog-{questId}-{goalId}";

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_COMPLETEUSAGEGOAL))]
    private void ReceiveCompleteScavengeGoal(CHARACTER_103_PROTOCOL.MSG_COMPLETEUSAGEGOAL message) {
        var questId = message.QuestID;
        var goalId = message.GoalID;

        // Check if this player has this quest and goal active.
        var wizard = GetActiveWizard();
        var qInstance = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == questId);
        if (qInstance == null) {
            Logger.Warning("Player '{0}' attempted to complete goal ID '{1}' for quest ID '{2}' but does not have that quest active.",
                Logger.Args(wizard.CharId, goalId, questId));

            return;
        }

        var gInstance = qInstance.GoalProgress
            .FirstOrDefault(g => g.ID == goalId);
        if (gInstance == null || !qInstance.IsGoalActive(gInstance.GoalName)) {
            Logger.Warning("Player '{0}' attempted to complete goal ID '{1}' for quest ID '{2}' but does not have that goal active.",
                Logger.Args(wizard.CharId, goalId, questId));

            return;
        }

        // Get the goal template for this goal.
        var qTemplate = CachedQuestTemplates
            .FirstOrDefault(q => q.m_questName == qInstance.QuestName);
        if (qTemplate == null) {
            Logger.Error("Failed to find quest template for quest '{0}' when completing goal ID '{1}'",
                Logger.Args(qInstance.QuestName, goalId));

            return;
        }

        var gTemplate = qTemplate.m_goals
            .FirstOrDefault(g => g.m_goalName == gInstance.GoalName);
        if (gTemplate == null) {
            Logger.Error("Failed to find goal template for goal '{0}' in quest '{1}' when completing goal ID '{2}'",
                Logger.Args(gInstance.GoalName, qInstance.QuestName, goalId));

            return;
        }

        if (gTemplate.m_goalType != GOAL_TYPE.GOAL_TYPE_USAGE) {
            Logger.Warning("Player '{0}' attempted to complete goal ID '{1}' for quest ID '{2}' but that goal is not a usage goal.",
                Logger.Args(wizard.CharId, goalId, questId));

            return;
        }

        wizard.IncrementQuestGoal(qInstance.QuestName, gTemplate.m_goalName);
        NoteInstanceGoalCount(wizard, qInstance, gTemplate.m_goalName);

        var goalMax = QuestMadlibs.GetGoalTotal(gTemplate);
        Logger.Information("Quest goal progress: {0} quest '{1}' goal '{2}' at {3}/{4} after a use.",
            Logger.Args(wizard.CharId, qInstance.QuestName, gTemplate.m_goalName, gInstance.CurrentProgress, goalMax));
        if (gInstance.CurrentProgress >= goalMax) {
            CompleteGoal(qInstance, gTemplate, showCompletionDialogue: !message.SuppressCompletionDialog);

            return;
        }

        SendGoalMessage(gTemplate, qInstance, 2);
    }

    // A caught fish counts for every active "catch" step that names it: the step's tag is the fish's file name
    // (Fish_Eel_SwordTail) and its adjective the fish's own. Nothing counted catches before, so fishing quests such as
    // A Fishy Competitor and Rivers of Gold could not be finished (side quest check, 2026-10-30).
    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_FISHCAUGHTFORQUESTS))]
    private void ReceiveFishCaughtForQuests(CHARACTER_103_PROTOCOL.MSG_FISHCAUGHTFORQUESTS message) {
        var wizard = GetActiveWizard();
        if (wizard?.QuestBehavior is null || message.FishTemplateId == 0) {
            return;
        }

        var fileName = Imlight.CoreLib.Shared.Resources.CoreObjectFactory.FileNameOf(message.FishTemplateId);
        var template = Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate(message.FishTemplateId) as GameObjectTemplate;
        string objectName = template?.m_objectName;
        var adjectives = (template?.m_adjectiveList ?? []).Select(a => (string) a).Where(a => !string.IsNullOrEmpty(a))
            .ToHashSet(StringComparer.Ordinal);
        bool Names(ScavengeGoalTemplate goal)
            => (goal.m_clientTags ?? []).Any(tag => (string) tag is { Length: > 0 } text
                    && (string.Equals(text, fileName, StringComparison.OrdinalIgnoreCase) || string.Equals(text, objectName, StringComparison.OrdinalIgnoreCase)))
                || (goal.m_itemAdjectives ?? []).Any(a => adjectives.Contains(a));

        foreach (var qInstance in wizard.QuestBehavior.CurrentQuestInstances.ToList()) {
            var qTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == qInstance.QuestName);
            foreach (var goal in qTemplate?.m_goals ?? []) {
                if (goal is not ScavengeGoalTemplate scavenge || !qInstance.IsGoalActive(goal.m_goalName) || !Names(scavenge)) {
                    continue;
                }

                var gInstance = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goal.m_goalName);
                var goalMax = QuestMadlibs.GetGoalTotal(goal);
                if (gInstance is null || gInstance.CurrentProgress >= goalMax) {
                    continue;
                }

                wizard.IncrementQuestGoal(qInstance.QuestName, goal.m_goalName);
                NoteInstanceGoalCount(wizard, qInstance, goal.m_goalName);
                Logger.Information("Quest goal progress: {0} quest '{1}' goal '{2}' at {3}/{4} after catching fish {5}.",
                    Logger.Args(wizard.CharId, qInstance.QuestName, goal.m_goalName, gInstance.CurrentProgress, goalMax, message.FishTemplateId));
                if (gInstance.CurrentProgress >= goalMax) {
                    CompleteGoal(qInstance, goal);
                }
                else {
                    SendGoalMessage(goal, qInstance, 2);
                }
            }
        }
    }

    // Kept Animus counts for every active "Extract" step whose tally names the monster: Know Thine Enemy (Monstrologist
    // Burke) asks for 1 "Lost Soul Essence" with no item to collect, so nothing counted it before (Monstrology, 2026-11-12).
    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_ANIMUSKEPTFORQUESTS))]
    private void ReceiveAnimusKeptForQuests(CHARACTER_103_PROTOCOL.MSG_ANIMUSKEPTFORQUESTS message) {
        try {
            var wizard = GetActiveWizard();
            if (wizard?.QuestBehavior is null || message.Animus is not { Count: > 0 }) {
                return;
            }

            var kept = message.Animus.Where(a => a.Value > 0)
                .Select(a => (Name: Imlight.CoreLib.Game.MonsterMagic.Monstrology.NameOf(a.Key), Count: a.Value))
                .ToList();
            foreach (var qInstance in wizard.QuestBehavior.CurrentQuestInstances.ToList()) {
                var qTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == qInstance.QuestName);
                foreach (var goal in qTemplate?.m_goals ?? []) {
                    if (goal is not ScavengeGoalTemplate scavenge || !qInstance.IsGoalActive(goal.m_goalName)
                        || (scavenge.m_itemAdjectives?.Count ?? 0) > 0) {
                        continue;
                    }

                    var tally = AnimusTallyName(scavenge);
                    if (tally is null) {
                        continue;
                    }

                    var count = kept.Where(k => string.Equals(k.Name, tally, StringComparison.OrdinalIgnoreCase)).Sum(k => k.Count);
                    var gInstance = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goal.m_goalName);
                    var goalMax = QuestMadlibs.GetGoalTotal(goal);
                    if (count <= 0 || gInstance is null || gInstance.CurrentProgress >= goalMax) {
                        continue;
                    }

                    for (var i = 0; i < count && gInstance.CurrentProgress < goalMax; i++) {
                        wizard.IncrementQuestGoal(qInstance.QuestName, goal.m_goalName);
                    }

                    NoteInstanceGoalCount(wizard, qInstance, goal.m_goalName);

                    Logger.Information("Quest goal progress: {0} quest '{1}' goal '{2}' at {3}/{4} after keeping {5} Animus.",
                        Logger.Args(wizard.CharId, qInstance.QuestName, goal.m_goalName, gInstance.CurrentProgress, goalMax, tally));
                    if (gInstance.CurrentProgress >= goalMax) {
                        CompleteGoal(qInstance, goal);
                    }
                    else {
                        SendGoalMessage(goal, qInstance, 2);
                    }
                }
            }
        }
        catch (Exception e) {
            Logger.Error("Quest goal progress from kept Animus failed: {0}", Logger.Args(e));
        }
    }

    // The monster an "Extract" step's tally names: "Lost Soul Essence" (or "... Animus") is the Lost Soul; null otherwise.
    private static string AnimusTallyName(ScavengeGoalTemplate goal) {
        string descriptor = goal.m_tallyCounter?.m_descriptor;
        if (string.IsNullOrWhiteSpace(descriptor)) {
            return null;
        }

        foreach (var suffix in new[] { " Essence", " Animus" }) {
            if (descriptor.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) {
                return descriptor[..^suffix.Length].Trim();
            }
        }

        return null;
    }

    // A photo counts for every active "Photomance" step that names a photographed object: the step's tag is the object's
    // file name (KM-GummyVat) or its adjective the object's own. Such objects (marked PhotoQuest) have no photo results,
    // so nothing counted these photos before and Karamelle's and Lemuria's photo steps could not be finished (Arc 4 main
    // quest check, 2026-10-31). When the game's photo can't be read, a photo taken in a photo step's own place counts.
    private const string PHOTO_QUEST_ADJECTIVE = "PhotoQuest";
    private static readonly TimeSpan SAME_PHOTO_AGAIN_AFTER = TimeSpan.FromSeconds(3);
    private readonly Dictionary<(string Quest, string Goal, uint Template), DateTime> _photoCounted = [];

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_PHOTOTAKENFORQUESTS))]
    private void ReceivePhotoTakenForQuests(CHARACTER_103_PROTOCOL.MSG_PHOTOTAKENFORQUESTS message) {
        try {
            var wizard = GetActiveWizard();
            if (wizard?.QuestBehavior is null) {
                return;
            }

            var photographed = (message.TemplateIds ?? []).Select(id => {
                var template = Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate(id) as GameObjectTemplate;
                var adjectives = (template?.m_adjectiveList ?? []).Select(a => (string) a).Where(a => !string.IsNullOrEmpty(a))
                    .ToHashSet(StringComparer.Ordinal);
                return (Id: id, FileName: Imlight.CoreLib.Shared.Resources.CoreObjectFactory.FileNameOf(id),
                    ObjectName: (string) template?.m_objectName, Adjectives: adjectives);
            }).ToList();

            var now = DateTime.UtcNow;
            foreach (var qInstance in wizard.QuestBehavior.CurrentQuestInstances.ToList()) {
                var qTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == qInstance.QuestName);
                foreach (var goal in qTemplate?.m_goals ?? []) {
                    if (goal is not ScavengeGoalTemplate scavenge || !qInstance.IsGoalActive(goal.m_goalName)) {
                        continue;
                    }

                    var photoStep = IsPhotoStep(scavenge);
                    uint counted = 0;
                    if (message.Readable) {
                        var match = photographed.FirstOrDefault(p => (photoStep || p.Adjectives.Contains(PHOTO_QUEST_ADJECTIVE))
                            && ((scavenge.m_clientTags ?? []).Any(tag => (string) tag is { Length: > 0 } text
                                    && (string.Equals(text, p.FileName, StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(text, p.ObjectName, StringComparison.OrdinalIgnoreCase)))
                                || (scavenge.m_itemAdjectives ?? []).Any(a => p.Adjectives.Contains(a))));
                        if (match.Id == 0) {
                            continue;
                        }

                        counted = match.Id;
                    }
                    else if (!photoStep || !string.Equals(goal.m_destinationZone, wizard.Zone, StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    // A burst of photos of the same thing counts once.
                    var key = (qInstance.QuestName, goal.m_goalName, counted);
                    if (_photoCounted.TryGetValue(key, out var last) && now - last < SAME_PHOTO_AGAIN_AFTER) {
                        continue;
                    }

                    var gInstance = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goal.m_goalName);
                    var goalMax = QuestMadlibs.GetGoalTotal(goal);
                    if (gInstance is null || gInstance.CurrentProgress >= goalMax) {
                        continue;
                    }

                    _photoCounted[key] = now;
                    wizard.IncrementQuestGoal(qInstance.QuestName, goal.m_goalName);
                    NoteInstanceGoalCount(wizard, qInstance, goal.m_goalName);
                    Logger.Information("Quest goal progress: {0} quest '{1}' goal '{2}' at {3}/{4} after a photo ({5}).",
                        Logger.Args(wizard.CharId, qInstance.QuestName, goal.m_goalName, gInstance.CurrentProgress, goalMax,
                            counted != 0 ? counted.ToString() : "photo not readable, taken in the step's place"));
                    if (gInstance.CurrentProgress >= goalMax) {
                        CompleteGoal(qInstance, goal);
                    }
                    else {
                        SendGoalMessage(goal, qInstance, 2);
                    }
                }
            }
        }
        catch (Exception ex) {
            Logger.Error("Quest photo steps: counting a photo failed. {0}", Logger.Args(ex));
        }
    }

    // A "Photomance" step: its picture is the photo one, or its title says Photomance.
    private static bool IsPhotoStep(GoalTemplate goal) {
        if (((string) goal.m_displayImage1 ?? "").Contains("Photomancy", StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        try {
            return ((string) goal.m_goalTitle is { Length: > 0 } key ? Imlight.CoreLib.Shared.Resources.Locale.GetEnglishName(key) ?? "" : "")
                .Contains("Photomanc", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) {
            return false;
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_COMPLETEPROXIMITYGOAL))]
    private void ReceiveCompleteProximityGoal(ZONE_102_PROTOCOL.MSG_COMPLETEPROXIMITYGOAL message) {
        // A volume component matched one of this player's active proximity goals to the
        // volume they walked into; complete the goal it named.
        var wizard = GetActiveWizard();
        var qInstance = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == message.QuestID);
        if (qInstance == null) {
            Logger.Warning("Player '{0}' attempted to complete proximity goal ID '{1}' for quest ID '{2}' but does not have that quest active.",
                Logger.Args(wizard.CharId, message.GoalID, message.QuestID));

            return;
        }

        var gInstance = qInstance.GoalProgress
            .FirstOrDefault(g => g.ID == message.GoalID);
        if (gInstance == null || !qInstance.IsGoalActive(gInstance.GoalName)) {
            Logger.Warning("Player '{0}' attempted to complete proximity goal ID '{1}' for quest ID '{2}' but does not have that goal active.",
                Logger.Args(wizard.CharId, message.GoalID, message.QuestID));

            return;
        }

        // Get the goal template for this goal.
        var qTemplate = CachedQuestTemplates
            .FirstOrDefault(q => q.m_questName == qInstance.QuestName);
        if (qTemplate == null) {
            Logger.Error("Failed to find quest template for quest '{0}' when completing proximity goal ID '{1}'",
                Logger.Args(qInstance.QuestName, message.GoalID));

            return;
        }

        var gTemplate = qTemplate.m_goals
            .FirstOrDefault(g => g.m_goalName == gInstance.GoalName);
        if (gTemplate == null) {
            Logger.Error("Failed to find goal template for goal '{0}' in quest '{1}' when completing proximity goal ID '{2}'",
                Logger.Args(gInstance.GoalName, qInstance.QuestName, message.GoalID));

            return;
        }

        if (gTemplate.m_goalType != GOAL_TYPE.GOAL_TYPE_WAYPOINT) {
            Logger.Warning("Player '{0}' attempted to complete proximity goal ID '{1}' for quest ID '{2}' but that goal is not a waypoint goal.",
                Logger.Args(wizard.CharId, message.GoalID, message.QuestID));

            return;
        }

        CompleteGoal(qInstance, gTemplate);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS))]
    private void ReceiveZoneEventForQuests(ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS message) {
        // A zone event was posted: every active goal that lists it in m_genericEvents completes.
        if (string.IsNullOrEmpty(message.EventName)) {
            return;
        }

        var wizard = GetActiveWizard();
        foreach (var qInstance in wizard.QuestBehavior.CurrentQuestInstances.ToList()) {
            var qTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == qInstance.QuestName);
            if (qTemplate?.m_goals is null) {
                continue;
            }

            foreach (var gTemplate in qTemplate.m_goals) {
                if (gTemplate.m_genericEvents is null
                    || !gTemplate.m_genericEvents.Contains(message.EventName)
                    || !qInstance.IsGoalActive(gTemplate.m_goalName)) {
                    continue;
                }

                // A "use 4 of them" step whose objects post the step's own event (Tools of the Trade's crates post
                // "GetToolCrate", and the step's tag is "GetToolCrate" too): each use already counts one through the
                // object (InteractQuestSelectComponent). The event finished the whole step at the first crate, and
                // every other wizard's crate in the area did the same (player report, 2026-11-28). Seven such steps in
                // the game: crates, Brimstone, Fire Gems, Mooshu's weapons, supplies, towers and mushrooms.
                if (IsCountedByEachUse(gTemplate, message.EventName)) {
                    continue;
                }

                CompleteGoal(qInstance, gTemplate);
            }
        }
    }

    private static bool IsCountedByEachUse(GoalTemplate goal, string eventName)
        => goal.m_goalType == GOAL_TYPE.GOAL_TYPE_USAGE
           && (goal.m_tallyCounter?.m_count ?? 1) > 1
           && goal.m_clientTags?.Any(tag => string.Equals((string) tag, eventName, StringComparison.Ordinal)) == true;

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_INSTANCEGOALCOMPLETED))]
    private void ReceiveInstanceGoalCompleted(ZONE_102_PROTOCOL.MSG_INSTANCEGOALCOMPLETED message) {
        if (SessionActor.ActorRef.Equals(message.Origin)) {
            return;
        }

        var qInstance = GetActiveWizard().QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.QuestName == message.QuestName);
        var gTemplate = CachedQuestTemplates
            .FirstOrDefault(q => q.m_questName == message.QuestName)?.m_goals?
            .FirstOrDefault(g => g.m_goalName == message.GoalName);
        if (qInstance is null || gTemplate is null || !qInstance.IsGoalActive(gTemplate.m_goalName)) {
            return;
        }

        CompleteGoal(qInstance, gTemplate, completion: GoalCompletion.Shared);
    }

    [MessageHandler(typeof(QUEST_MESSAGES_52_PROTOCOL.MSG_ACCEPTQUEST))]
    private void ReceiveQuestAccept(QUEST_MESSAGES_52_PROTOCOL.MSG_ACCEPTQUEST message) {
        var account = GetActiveAccount();
        var wizard = GetActiveWizard();

        // Do we have this quest cached?
        var questName = message.QuestName;
        var quest = _cachedQuestOffers.Find(q => q.m_questName == questName);
        if (quest == null) {
            // There's not really a good reason why a player would send us this and we *don't*
            // have it cached. Log as suspicious activity.
            account.AddInfraction(
                infractionType: InfractionType.SuspiciousBehavior,
                reason: $"Player attempted to accept quest '{questName}' which was not offered."
            );

            Logger.Warning("Player '{0}' attempted to accept quest '{1}' which was not offered.",
                Logger.Args(wizard.CharId, questName));

            return;
        }

        if (DungeonQuestIndex.IsDungeonQuest(quest.m_questName)) {
            Logger.Warning("Player '{0}' attempted to accept dungeon quest '{1}', which the instance grants.",
                Logger.Args(wizard.CharId, questName));

            return;
        }

        // Otherwise, we're good to start the quest. Send them the send quest message and send goal message(s)
        // for any of the starting goals the quest has.
        StartQuest(quest, wizard);

        // Remove it from the cached offers now that it's accepted.
        _cachedQuestOffers.RemoveAll(q => q.m_questName == quest.m_questName);
        ReleaseChainedTalk(quest.m_questName, accepted: true);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_QUESTCOMMAND))]
    private void ReceiveQuestCommand(CHARACTER_103_PROTOCOL.MSG_QUESTCOMMAND message) {
        var wizard = GetActiveWizard();
        var questName = message.QuestName?.Trim() ?? string.Empty;

        switch (message.Action) {
            case "list":
                CommandListQuests(wizard);
                return;
            case "grant":
            case "forcegrant":
                CommandGrantQuest(wizard, questName, message.Action == "forcegrant");
                return;
            case "encounter":
                StartEncounter(wizard, questName);
                return;
            case "encounter-volume": {
                // Walked into the volume of an encounter's first step (VolumeComponent): it starts, and that step is done.
                var parts = questName.Split('\n');
                if (parts.Length == 2 && !wizard.HasCompletedQuest(parts[0]) && StartEncounter(wizard, parts[0])
                    && wizard.QuestBehavior.CurrentQuestInstances.FirstOrDefault(q => q.QuestName == parts[0]) is { } started
                    && started.IsGoalActive(parts[1])
                    && CachedQuestTemplates.FirstOrDefault(q => q.m_questName == parts[0])?.m_goals?
                        .FirstOrDefault(g => g.m_goalName == parts[1]) is { } firstStep) {
                    CompleteGoal(started, firstStep);
                }
                return;
            }
            case "remove":
                CommandRemoveQuest(wizard, questName);
                return;
            case "removeall":
                CommandRemoveAllQuests(wizard);
                return;
            case "toquest":
                CommandToQuest(wizard, questName);
                return;
            case "fastforward":
                CommandFastForward(wizard);
                return;
            case "collectspells":
                CommandCollectSpells(wizard);
                return;
            case "removespells":
                CommandRemoveSpells(wizard);
                return;
            case "changeschool":
                CommandChangeSchool(wizard, questName);
                return;
            case "stuck":
                CommandStuck(wizard);
                return;
            case "stuckgo":
                CommandStuck(wizard);
                GoToStuckStep(wizard);
                return;
            // A server-run wizard (Ultimus) that stepping aside did not free goes back to where its area starts: it stood on the
            // Kraken isle, which only a teleporter leaves, for hours.
            case "botrecall":
                Logger.Information("Bot recall: {0} goes back to where {1} starts.", Logger.Args(wizard.CharId, wizard.Zone));
                SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                    DestinationZone = wizard.Zone,
                    DestinationLocation = "Start",
                    SendToClient = true,
                    // Through a real zone transfer: a teleport within the area needs a spot, not "Start".
                    ForceReload = true,
                    OwnerCharId = wizard.CharId,
                });
                return;
            // A server-run wizard (Ultimus) stuck where nothing else freed it: sent to the area of its step, as.stuck go does,
            // without.stuck's resets. A server-run wizard (Ultimus) that stands in a walk-through exit and walked every part of
            // it, and the game never took it on: Ahziael takes it through to the area the exit leads to.
            case "botzone":
                if (questName.Length == 0) {
                    return;
                }

                Logger.Information("Bot zone: {0} is taken from {1} through the exit to {2}.", Logger.Args(wizard.CharId, wizard.Zone, questName));
                SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                    DestinationZone = questName,
                    DestinationLocation = "Start",
                    SendToClient = true,
                    ForceReload = true,
                    OwnerCharId = wizard.CharId,
                });
                return;
            case "botgo":
                Logger.Information("Bot go: {0} is sent to the area of its quest step from {1}.", Logger.Args(wizard.CharId, wizard.Zone));
                GoToStuckStep(wizard);
                return;
            case "book":
                CommandQuestBook(wizard);
                return;
        }

        // The remaining actions act on an active quest. The server does not learn which quest the client
        // has tracked, so an empty name means the wizard's only active quest.
        var qInstance = ResolveCommandQuest(wizard, questName);
        if (qInstance is null) {
            return;
        }

        var qTemplate = GetQuestTemplate(qInstance.QuestName);
        if (qTemplate?.m_goals is null) {
            CommandReply($"Quest '{qInstance.QuestName}' has no template.");
            return;
        }

        switch (message.Action) {
            case "completegoal":
                CommandCompleteGoal(qInstance, qTemplate);
                break;
            case "complete":
                CommandCompleteQuest(qInstance, qTemplate);
                break;
            case "info":
                CommandQuestInfo(qInstance, qTemplate);
                break;
            default:
                CommandReply($"Unknown quest action '{message.Action}'.");
                break;
        }
    }

    private void CommandReply(string text)
        => SendToSocket(new EXTENDEDBASE_2_PROTOCOL.MSG_SERVERMESSAGE { Message = text, Modal = 0 });

    private QuestTemplate GetQuestTemplate(string questName) {
        var template = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == questName)
            ?? QuestTemplateCollection.GetQuestByName(questName);
        if (template is not null && !CachedQuestTemplates.Contains(template)) {
            CachedQuestTemplates.Add(template);
        }

        return template;
    }

    private QuestInstance ResolveCommandQuest(Wizard wizard, string questName) {
        var active = wizard.QuestBehavior.CurrentQuestInstances.Where(q => q is not null).ToList();
        if (string.IsNullOrEmpty(questName)) {
            if (active.Count == 1) {
                return active[0];
            }

            CommandReply(active.Count == 0
                ? "You have no active quests."
                : "You have several active quests: give a quest name (see '.quest list').");
            return null;
        }

        var found = active.FirstOrDefault(q => q.QuestName.Equals(questName, StringComparison.OrdinalIgnoreCase));
        if (found is null) {
            CommandReply(QuestTemplateCollection.GetQuestByName(questName) is null
                ? $"Quest '{questName}' does not exist."
                : $"You do not have the quest '{questName}' active.");
        }

        return found;
    }

    private static IEnumerable<GoalTemplate> ActiveGoals(QuestInstance qInstance, QuestTemplate qTemplate)
        => qTemplate.m_goals.Where(g => qInstance.IsGoalActive(g.m_goalName));

    private void CommandListQuests(Wizard wizard) {
        var active = wizard.QuestBehavior.CurrentQuestInstances.Where(q => q is not null).ToList();
        if (active.Count == 0) {
            CommandReply("You have no active quests.");
            return;
        }

        foreach (var qInstance in active) {
            var qTemplate = GetQuestTemplate(qInstance.QuestName);
            var goals = qTemplate?.m_goals is null
                ? []
                : ActiveGoals(qInstance, qTemplate).Select(g => g.m_goalName).ToList();
            CommandReply($"{qInstance.QuestName}: {(goals.Count == 0 ? "no active goal" : string.Join(", ", goals))}");
        }
    }

    private void CommandQuestInfo(QuestInstance qInstance, QuestTemplate qTemplate) {
        CommandReply($"{qInstance.QuestName} (level {qTemplate.m_questLevel}):");
        foreach (var gTemplate in qTemplate.m_goals) {
            var gInstance = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == gTemplate.m_goalName);
            string state;
            if (gInstance is null || gInstance.CurrentProgress < 0) {
                state = "not started";
            }
            else if (gInstance.IsGoalCompleted()) {
                state = "done";
            }
            else {
                state = IsTalliedGoal(gTemplate)
                    ? $"active {gInstance.CurrentProgress}/{QuestMadlibs.GetGoalTotal(gTemplate)}"
                    : "active";
            }

            CommandReply($"  {gTemplate.m_goalName} [{gTemplate.m_goalType}]: {state}");
        }
    }

    private void CommandCompleteGoal(QuestInstance qInstance, QuestTemplate qTemplate) {
        var goal = ActiveGoals(qInstance, qTemplate).FirstOrDefault();
        if (goal is null) {
            CommandReply($"Quest '{qInstance.QuestName}' has no active goal.");
            return;
        }

        CommandReply($"Completing goal '{goal.m_goalName}' of '{qInstance.QuestName}'.");
        CompleteGoal(qInstance, goal);
    }

    private void CommandCompleteQuest(QuestInstance qInstance, QuestTemplate qTemplate) {
        var wizard = GetActiveWizard();
        var questName = qInstance.QuestName;

        // Walk the goals the way a player would: each completion starts the next goals and, after the last
        // one, completes the quest with its end results. Bounded so a looping quest cannot hang the session.
        for (var step = 0; step < 256 && wizard.HasQuest(questName); step++) {
            var goal = ActiveGoals(qInstance, qTemplate).FirstOrDefault();
            if (goal is null) {
                break;
            }

            CompleteGoal(qInstance, goal, showCompletionDialogue: false);
        }

        if (wizard.HasQuest(questName)) {
            // Nothing left to complete (for example a goal whose requirements were not met): finish it.
            CompleteQuest(qInstance);
        }

        CommandReply(wizard.HasQuest(questName)
            ? $"Could not complete quest '{questName}'."
            : $"Completed quest '{questName}'.");
    }

    private void CommandRemoveAllQuests(Wizard wizard) {
        var current = wizard.QuestBehavior.CurrentQuestInstances
            .Where(q => q is not null)
            .ToList();
        var removed = 0;

        foreach (var quest in current) {
            QuestSafety.RememberRewardsBeforeReset(wizard, quest.QuestName);
            if (wizard.RemoveQuest(quest.QuestName)) {
                SendRemoveQuest(quest.ID);
                removed++;
            }
        }

        WizardCollection.UpdateCharacterQuestBehavior(wizard);
        TryGrantDungeonQuests(wizard);
        TryAutoStartQuests(wizard);
        RecheckEntryTriggers();
        CommandReply($"Removed {removed} quest(s) from the quest book.");
    }

    private void CommandRemoveQuest(Wizard wizard, string questName) {
        if (string.IsNullOrEmpty(questName)) {
            CommandReply("Give a quest name.");
            return;
        }

        var qInstance = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName.Equals(questName, StringComparison.OrdinalIgnoreCase));
        var registryName = qInstance?.QuestName ?? questName;
        var wasActive = qInstance is not null;
        QuestSafety.RememberRewardsBeforeReset(wizard, QuestTemplateCollection.GetQuestByName(registryName)?.m_questName ?? registryName);

        if (wasActive) {
            var questId = qInstance.ID;
            if (!wizard.RemoveQuest(qInstance.QuestName)) {
                CommandReply($"Could not remove quest '{questName}'.");
                return;
            }

            SendRemoveQuest(questId);
        }

        var cleared = wizard.QuestBehavior.RemoveAllQuestRegistryEntries(registryName);
        if (cleared > 0) {
            WizardCollection.UpdateCharacterQuestBehavior(wizard);
        }

        if (!wasActive && cleared == 0) {
            CommandReply(QuestTemplateCollection.GetQuestByName(questName) is null
                ? $"Quest '{questName}' does not exist."
                : $"You have no record of quest '{questName}'.");
            return;
        }

        NoteProgress(wizard);
        CommandReply($"Removed quest '{registryName}' ({(wasActive ? "was active" : "was not active")}, "
            + $"{cleared} registry entries cleared). It can be offered again.");
    }

    // ---------------------------------------------------------------------
    // .toquest: jump to a quest for testing
    // ---------------------------------------------------------------------

    private const int TOQUEST_MAX_EARLIER_QUESTS = 500;

    /// <summary>
    /// Puts the wizard on a quest from scratch: marks the quests before it done (with the progress flags
    /// they set, so doors open), starts it, takes the wizard to its first step and says which steps
    /// wait on a trigger, so a step the server can't fire yet can be skipped with '.quest completegoal'.
    /// </summary>
    private void CommandToQuest(Wizard wizard, string query) {
        query = query?.Trim().Trim('"', '\'', '“', '”').Trim() ?? "";
        if (query.Length == 0) {
            CommandReply("Give a quest name, for example: .toquest \"Ghost Hunters\"");
            return;
        }

        var template = FindQuestForCommand(query);
        if (template is null) {
            return;
        }

        string questName = template.m_questName;
        var earlier = MarkEarlierQuestsDone(wizard, template);

        // Start over even when the quest is active or already done. What it already rewarded is noted (QuestSafety).
        QuestSafety.RememberRewardsBeforeReset(wizard, questName);
        var active = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName.Equals(questName, StringComparison.OrdinalIgnoreCase));
        if (active is not null && wizard.RemoveQuest(active.QuestName)) {
            SendRemoveQuest(active.ID);
        }
        wizard.QuestBehavior.RemoveAllQuestRegistryEntries(questName);
        WizardCollection.UpdateCharacterQuestBehavior(wizard);

        StartQuest(template, wizard);

        CommandReply($"Now on '{QuestTitleOf(template)}' ({questName}). {earlier} earlier quest(s) marked done.");
        var step = 1;
        foreach (var goal in template.m_goals ?? []) {
            CommandReply($"  Step {step++}: {DescribeGoal(goal)}");
        }
        CommandReply("Use '.quest completegoal' to skip a step the server can't trigger yet.");

        GoToFirstStep(wizard, template);
    }

    // Takes the wizard to where the quest's first active step happens.
    private void GoToFirstStep(Wizard wizard, QuestTemplate template) {
        string questName = template.m_questName;
        var firstGoal = template.m_goals?.FirstOrDefault(g => wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q?.QuestName == questName)?.IsGoalActive(g.m_goalName) == true);
        string zone = firstGoal is WaypointGoalTemplate waypoint && !string.IsNullOrEmpty(waypoint.m_zoneTag)
            ? waypoint.m_zoneTag
            : firstGoal?.m_destinationZone;
        if (!string.IsNullOrEmpty(zone) && !zone.Equals(wizard.Zone ?? "", StringComparison.OrdinalIgnoreCase)) {
            var known = Imlight.CoreLib.Game.World.AccessPassManager.GetContainedZoneName(zone);
            if (string.IsNullOrEmpty(known)) {
                CommandReply($"The first step is in {zone}, which this server can't teleport to.");
                return;
            }

            if (Imlight.CoreLib.Game.World.TeleportRooms.Refusal(known, wizard.Zone) is { } closed) {
                CommandReply($"The first step is in {Imlight.CoreLib.Game.World.ZoneNames.Shown(known)}. {closed}");
                return;
            }

            SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                DestinationZone = known,
                DestinationLocation = "Start",
                SendToClient = true,
                OwnerCharId = wizard.CharId
            });
        }
    }

    /// <summary>Finds a quest by its code (WC-UNICORN-MAIN-001) or by the name players see (Ghost Hunters).</summary>
    private QuestTemplate FindQuestForCommand(string query) {
        var byCode = QuestTemplateCollection.GetQuestByName(query);
        if (byCode is not null) {
            return byCode;
        }

        var all = QuestTemplateCollection.GetAllQuests().Where(q => q is not null).ToList();
        var exact = all.Where(q => QuestTitleOf(q).Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = exact.Count > 0
            ? exact
            : all.Where(q => QuestTitleOf(q).Contains(query, StringComparison.OrdinalIgnoreCase)
                          || ((string) q.m_questName ?? "").Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        if (matches.Count == 1) {
            return matches[0];
        }

        if (matches.Count == 0) {
            CommandReply($"No quest is called '{query}'. The full list is quests.csv in the ID lookup folder.");
            return null;
        }

        // Several quests share a name (one per school, for example): the first, unless the name is ambiguous.
        if (exact.Count > 0 && exact.Select(q => QuestTitleOf(q)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            && exact.Count <= 7) {
            return exact.OrderBy(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase).First();
        }

        CommandReply($"{matches.Count} quests match '{query}'. Use one of these codes:");
        foreach (var quest in matches.Take(8)) {
            CommandReply($"  {(string) quest.m_questName}: {QuestTitleOf(quest)}");
        }
        return null;
    }

    private static string QuestTitleOf(QuestTemplate quest) {
        string key = quest.m_questTitle;
        var title = string.IsNullOrEmpty(key) ? "" : Imlight.CoreLib.Shared.Resources.Locale.GetEnglishName(key);
        return string.IsNullOrEmpty(title) ? (string) quest.m_questName ?? "" : title;
    }

    /// <summary>
    /// Marks every quest the given one needs done, and the quests those need, setting the flags their
    /// rewards set. Returns how many were newly marked.
    /// </summary>
    private int MarkEarlierQuestsDone(Wizard wizard, QuestTemplate target) {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { target.m_questName };
        var queue = new Queue<QuestTemplate>([target]);
        var marked = 0;

        while (queue.Count > 0 && seen.Count < TOQUEST_MAX_EARLIER_QUESTS) {
            var quest = queue.Dequeue();
            foreach (var needed in RequiredEntries(quest.m_requirements)) {
                if (!needed.m_isQuestRegistry) {
                    // A plain progress flag an earlier quest sets.
                    if (!string.IsNullOrEmpty(needed.m_entryName)) {
                        wizard.SetRegistryValue(needed.m_entryName, 1);
                    }
                    continue;
                }

                string earlierName = needed.m_questName;
                if (string.IsNullOrEmpty(earlierName) || !seen.Add(earlierName)) {
                    continue;
                }

                var earlier = QuestTemplateCollection.GetQuestByName(earlierName);
                if (earlier is not null) {
                    queue.Enqueue(earlier);
                }

                if (wizard.HasCompletedQuest(earlierName)) {
                    continue;
                }

                var active = wizard.QuestBehavior.CurrentQuestInstances
                    .FirstOrDefault(q => q is not null && q.QuestName.Equals(earlierName, StringComparison.OrdinalIgnoreCase));
                if (active is not null) {
                    QuestSafety.RememberRewardsBeforeReset(wizard, active.QuestName);
                }
                if (active is not null && wizard.RemoveQuest(active.QuestName)) {
                    SendRemoveQuest(active.ID);
                }

                wizard.SetQuestRegistryValue(earlierName, string.IsNullOrEmpty(needed.m_entryName) ? QUEST_COMPLETED_ENTRY : needed.m_entryName, 1);
                wizard.SetQuestRegistryValue(earlierName, QUEST_COMPLETED_ENTRY, 1);
                marked++;

                foreach (var result in earlier?.m_endResults?.m_results ?? []) {
                    if (result is not ResModifyEntry entry || string.IsNullOrEmpty(entry.m_entryName)) {
                        continue;
                    }

                    if (entry.m_isQuestRegistry && !string.IsNullOrEmpty(entry.m_questName)) {
                        wizard.SetQuestRegistryValue(entry.m_questName, entry.m_entryName, (ulong) entry.m_value);
                    }
                    else if (!entry.m_isQuestRegistry) {
                        wizard.SetRegistryValue(entry.m_entryName, (ulong) entry.m_value);
                    }
                }
            }
        }

        WizardCollection.UpdateCharacterQuestBehavior(wizard);
        return marked;
    }

    // The "has this entry" requirements that must be true (not the "must not have" ones), at any depth.
    private static IEnumerable<ReqHasEntry> RequiredEntries(Requirement requirement) {
        switch (requirement) {
            case ReqHasEntry entry when !entry.m_applyNOT:
                yield return entry;
                break;
            case RequirementList list when !list.m_applyNOT:
                foreach (var inner in list.m_requirements ?? []) {
                    foreach (var found in RequiredEntries(inner)) {
                        yield return found;
                    }
                }
                break;
        }
    }

    private static string DescribeGoal(GoalTemplate goal) {
        string where = goal.m_destinationZone;
        var text = goal switch {
            PersonaGoalTemplate persona => $"talk to {persona.m_personaName}",
            BountyGoalTemplate bounty => $"defeat {bounty.m_bountyTotal} {string.Join("/", bounty.m_npcAdjectives ?? [])}",
            ScavengeGoalTemplate scavenge => $"collect {scavenge.m_itemTotal} {string.Join("/", scavenge.m_itemAdjectives ?? [])}",
            WaypointGoalTemplate waypoint when !string.IsNullOrEmpty(waypoint.m_proximityTag) => $"reach {waypoint.m_proximityTag}",
            WaypointGoalTemplate waypoint => $"go to {(string) waypoint.m_zoneTag}",
            _ => $"{goal.GetType().Name.Replace("GoalTemplate", "")} goal",
        };

        // Steps finished by an event (a trigger, an object, a cutscene) are the ones most likely to need '.quest completegoal'.
        var events = goal.m_genericEvents?.Where(e => !string.IsNullOrEmpty(e)).ToList() ?? [];
        if (events.Count > 0) {
            text += $" (waits on trigger: {string.Join(", ", events)})";
        }

        return string.IsNullOrEmpty(where) ? text : $"{text} in {where}";
    }

    /// <summary>
    /// An encounter its start trigger started: the room it belongs to (StartZoneEncounters), its start volume
    /// (VolumeComponent) or a game result (ResAddEncounter). The trigger is the gate, so the encounter's own requirements
    /// are not asked: Karamelle's rebuilt dungeon encounters each need the one before (KM-KCITY-ENC-002 needs ENC-001), and
    /// one skipped room kept every later room's encounter from starting. It starts unless the wizard is on it or it is
    /// turned off. One done before starts over when it may be repeated (m_questRepeat, or the Quest Editor); otherwise it
    /// stays done.
    /// </summary>
    private bool StartEncounter(Wizard wizard, string questName) {
        if (wizard is null || string.IsNullOrEmpty(questName)
            || QuestTemplateCollection.GetQuestByName(questName) is not { } template) {
            Logger.Debug("Encounter {0} was started by a result, but the server has no such quest.", Logger.Args(questName));
            return false;
        }

        if (wizard.HasQuest(template.m_questName)) {
            return false;
        }

        if (QuestOptions.IsOff(template.m_questName)) {
            Logger.Information("Encounter {0} not started for {1}: it is turned off.", Logger.Args(template.m_questName, wizard.CharId));
            return false;
        }

        if (wizard.HasQuestRegistryValue(template.m_questName, QUEST_COMPLETED_ENTRY)) {
            if (template.m_questRepeat == 0 && !QuestOptions.IsRepeatable(template.m_questName)) {
                Logger.Information("Encounter {0} not started for {1}: done before and not repeatable.",
                    Logger.Args(template.m_questName, wizard.CharId));
                return false;
            }

            QuestSafety.RememberRewardsBeforeReset(wizard, template.m_questName);
            wizard.QuestBehavior.RemoveAllQuestRegistryEntries(template.m_questName);
            WizardCollection.UpdateCharacterQuestBehavior(wizard);
        }

        Logger.Information("Encounter {0} starts for {1}.", Logger.Args(template.m_questName, wizard.CharId));
        StartQuest(template, wizard);
        return wizard.HasQuest(template.m_questName);
    }

    private void CommandGrantQuest(Wizard wizard, string questName, bool force) {
        if (string.IsNullOrEmpty(questName)) {
            CommandReply("Give a quest name.");
            return;
        }

        var template = QuestTemplateCollection.GetQuestByName(questName);
        if (template is null) {
            CommandReply($"Quest '{questName}' does not exist.");
            return;
        }
        if (wizard.HasQuest(template.m_questName)) {
            CommandReply($"You already have the quest '{template.m_questName}'.");
            return;
        }

        if (!force) {
            if (wizard.HasQuestRegistryValue(template.m_questName, QUEST_COMPLETED_ENTRY)) {
                CommandReply($"You already completed '{template.m_questName}'. Use '.quest remove' first, or '.quest forcegrant'.");
                return;
            }

            if (template.m_requirements is not null
                && !RequirementDispatcher.EvaluateRequirements(template.m_requirements,
                    new GenericRequirementContext(
                        requirements: template.m_requirements,
                        playerRef: SessionActor.ActorRef,
                        playerObj: GetActiveGameObject(),
                        wizard: wizard))) {
                CommandReply($"You do not meet the requirements for '{template.m_questName}'. Use '.quest forcegrant' to skip them.");
                return;
            }
        }

        // Force-granting a quest the wizard already finished starts it over: its old "Complete" mark would make the
        // next load (any zone change) drop the new copy as done.
        var again = force && wizard.HasCompletedQuest(template.m_questName);
        if (again) {
            QuestSafety.RememberRewardsBeforeReset(wizard, template.m_questName);
            wizard.QuestBehavior.RemoveAllQuestRegistryEntries(template.m_questName);
            WizardCollection.UpdateCharacterQuestBehavior(wizard);
        }

        StartQuest(template, wizard);
        CommandReply($"Granted quest '{template.m_questName}'{(force ? " (requirements skipped)" : "")}{(again ? ", started over" : "")}.");
    }

    private void StartQuest(QuestTemplate quest, Wizard wizard) {
        // Quest companions follow the quests the wizard has (QuestCompanions).
        SessionActor.ActorRef.Tell(new RefreshQuestCompanions());

        // A quest the wizard already holds is never added again, so the client is not sent a second copy of it.
        if (wizard.HasQuest(quest.m_questName)) {
            Logger.Warning("Player '{0}' already has quest '{1}'; it is not started again.",
                Logger.Args(wizard.CharId, quest.m_questName));

            return;
        }

        // A quest the Manager's Quest Editor made repeatable starts fresh: the steps of the last run are forgotten.
        if (QuestOptions.IsRepeatable(quest.m_questName) && wizard.HasCompletedQuest(quest.m_questName)) {
            wizard.QuestBehavior.RemoveAllQuestRegistryEntries(quest.m_questName, keepComplete: true);
        }

        var questInstance = new QuestInstance(quest, wizard.CharId);
        if (!wizard.AddQuest(questInstance)) {
            return;
        }

        if (!CachedQuestTemplates.Contains(quest)) {
            CachedQuestTemplates.Add(quest);
        }

        SendQuestStartingMessage(quest, questInstance);
        NoteProgress(wizard);
    }

    // For the Quests tab of ImlightManager. A world a quest just opened (or one opened before this was kept) is saved
    // on the character for good too (WorldAccess).
    private void NoteProgress(Wizard wizard) {
        Imlight.CoreLib.Game.Tools.QuestGuide.Update(wizard, CommandService.IsThisPcCached(SessionActor.RemoteIp));
        Imlight.CoreLib.Game.World.WorldAccess.Remember(wizard);
        RefreshTutorialTips(wizard);
        RefreshQuestFinder(wizard);
        RecheckEntryTriggers();
    }

    /// <summary>
    /// The zone's entry triggers that turned this wizard away when they walked in get another look now that their quests
    /// moved on, as walking out and back in would give them. Belloq's Tent (Zafaria): talking to Belloq starts "defeat
    /// Belloq", and his fight is brought out only by the entry trigger, so he never came until the player left the tent
    /// and came back (a player's report, 2026-11-19).
    /// </summary>
    private void RecheckEntryTriggers() {
        var zone = SessionActor.GetZoneActor();
        if (zone is null) {
            return;
        }

        _cachedQuestOffers.RemoveAll(_ => true);

        zone.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = "EnterZone",
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject(),
            RetryRefused = true,
        });

        // Objects shown or hidden by quest progress (their spawn requirements) look again too, as on entering the zone.
        // Only a zone change re-checked them, so Moon Cliffs' Brood Mother stood beside Queen Sabina after Queensrych
        // (2026-11-26).
        zone.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = "QuestStateChanged",
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject(),
            RetryRefused = true,
        });
    }

    // Tips waiting on a quest show once it is done; the rest stay held back (TutorialTipGate).
    private void RefreshTutorialTips(Wizard wizard)
        => TutorialTipGate.Refresh(wizard, GetActiveGameObject(), SessionActor.ActorRef, SendToSocket);

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_COMBATWIN))]
    private void ReceiveCombatVictory(COMBAT_106_PROTOCOL.MSG_COMBATWIN message) {
        var wizard = GetActiveWizard();
        var foughtWithGroupMate = message.AllyCharIds?.Any(allyCharId => allyCharId != wizard.CharId
            && GroupRegistry.AreGrouped(wizard.CharId, allyCharId)) == true;

        foreach (var qInstance in wizard.QuestBehavior.CurrentQuestInstances.ToList()) {
            var qTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == qInstance.QuestName);
            if (qTemplate == null) {
                Logger.Error("Failed to find quest template for quest '{0}' when processing combat victory.",
                    Logger.Args(qInstance.QuestName));

                continue;
            }

            var combatGoals = qTemplate.m_goals
                .Where(gTemplate => gTemplate.m_goalType == GOAL_TYPE.GOAL_TYPE_BOUNTY
                    || gTemplate.m_goalType == GOAL_TYPE.GOAL_TYPE_BOUNTYCOLLECT);

            if (!combatGoals.Any()) {
                continue;
            }

            foreach (var goal in combatGoals) {
                if (!qInstance.IsGoalActive(goal.m_goalName)) {
                    continue;
                }

                if (goal is not BountyGoalTemplate bountyGoal) {
                    Logger.Error("Combat goal '{0}' in quest '{1}' is not a valid bounty goal template.",
                        Logger.Args(goal.m_goalName, qInstance.QuestName));

                    continue;
                }

                ProcessCombatGoal(wizard, qInstance, bountyGoal, message.MobAdjectives, message.MobAdjectivesPerMob, message.MobTemplateIds,
                    foughtWithGroupMate);
            }
        }
    }

    private void SendQuestStartingMessage(QuestTemplate qTemplate, QuestInstance questInstance) {
        var qMadLibs = QuestMadlibs.GetMadLibForQuest(qTemplate);
        if (!_goalSerializer.Serialize(qMadLibs, 1, out var madLibData)) {
            Logger.Error("Failed to serialize madlib data for quest '{0}'",
                Logger.Args(qTemplate.m_questName));

            return;
        }

        var rewards = GetQuestRewardsFromTemplate(qTemplate, null, SessionActor.ActorRef, GetActiveWizard());
        if (!_goalSerializer.Serialize(rewards, 1, out var serializedRewards)) {
            Logger.Error("Failed to serialize rewards for quest {0}.",
                Logger.Args(qTemplate.m_questName));

            return;
        }

        var associatedWorlds = GetAssociatedWorlds(qTemplate);
        if (!_goalSerializer.Serialize(associatedWorlds, 1, out var serializedWorlds)) {
            Logger.Error("Failed to serialize associated worlds for quest {0}.",
                Logger.Args(qTemplate.m_questName));

            return;
        }

        var qSendMsg = new QUEST_MESSAGES_52_PROTOCOL.MSG_SENDQUEST {
            QuestID = questInstance.ID,
            QuestNameID = StringHash.Compute(qTemplate.m_questName),
            QuestType = 0, // ?
            QuestLevel = qTemplate.m_questLevel,
            QuestTitle = qTemplate.m_questTitle,
            QuestInfo = "", // ?
            New = 1,
            QuestMadlibs = madLibData,
            GoalData = "", // This field is empty per packet captures.
            Rewards = serializedRewards,
            ClientTags = "",
            AssociatedWorlds = serializedWorlds,
            NoQuestHelper = qTemplate.m_noQuestHelper ? (byte) 1 : (byte) 0,
            Mainline = qTemplate.m_mainline ? (byte) 1 : (byte) 0,
            ReadyToTurnIn = 0,
            SkipQHAutoSelect = 0,
            PetOnlyQuest = qTemplate.m_playAsYourPetNPC ? (byte) 1 : (byte) 0,
            ActivityType = 0, // ?
        };

        SendQuestToClient(qSendMsg, qTemplate.m_questName);
        ShowQuestStartDialogue(qTemplate);

        // Send the quest starting goals now.
        var startedGoals = 0;
        foreach (var gTemplate in qTemplate.m_goals) {
            if (!qTemplate.m_startGoals.Contains(gTemplate.m_goalName)) {
                continue;
            }

            if (StartGoal(questInstance, gTemplate)) {
                startedGoals++;
            }
        }

        // A step can't be started for this wizard (all its requirements failed): the quest still gets one (QuestSafety).
        EnsureAStepStarted(questInstance, qTemplate, qTemplate.m_goals.Where(g => qTemplate.m_startGoals.Contains(g.m_goalName)).ToList(), startedGoals);

        // Init quest start results. A run after a reset gives no second rewards (QuestSafety.RewardsOnce).
        var startResults = QuestSafety.WithoutRepeatRewards(GetActiveWizard(), questInstance.QuestName, QuestSafety.START_STEP,
            qTemplate.m_startResults, out _);
        ResultDispatcher.ExecuteResults(
            actorContext: Context,
            results: startResults,
            playerRef: SessionActor.ActorRef,
            playerObj: GetActiveGameObject(),
            zoneActor: SessionActor.GetZoneActor(),
            questName: questInstance.QuestName,
            skipWorldEffects: !ClaimInstanceStep(InstanceQuestClaimKind.QuestStart, questInstance.QuestName, "")
        );

        ExecuteResults(QuestDynaModResults(qTemplate, starting: true), questInstance.QuestName);
    }

    /// <summary>
    /// A quest's own DynaMod list (m_dynaMods): objects it shows in another state (Vestri Hall's sigil "Glowy") or hides
    /// while the quest is active. They are added when it starts; on completion the ones that do not outlast the quest
    /// (m_existBeyondQuest) are removed. The server never read this list.
    /// </summary>
    private static ResultList QuestDynaModResults(QuestTemplate qTemplate, bool starting) {
        var results = new List<Result>();
        foreach (var mod in qTemplate?.m_dynaMods ?? []) {
            string tag = mod?.m_zoneTag;
            if (string.IsNullOrEmpty(tag) || (!mod.m_alterState && !mod.m_hideObjects)) {
                continue;
            }

            if (starting) {
                string state = mod.m_alterState ? mod.m_modState : "Off";
                results.Add(new ResAddDynaMod { m_dynaModClientTag = tag, m_dynaModState = state, m_zoneName = "", m_persist = true });
            } else if (!mod.m_existBeyondQuest) {
                results.Add(new ResRemoveDynaMod { m_dynaModClientTag = tag });
            }
        }

        return new ResultList { m_results = results };
    }

    private void ExecuteResults(ResultList results, string questName) {
        // A step or quest with no results list (rebuilt quests often have none) has nothing to run.
        if (results?.m_results is not { Count: > 0 }) {
            return;
        }

        ResultDispatcher.ExecuteResults(
            actorContext: Context,
            results: results,
            playerRef: SessionActor.ActorRef,
            playerObj: GetActiveGameObject(),
            zoneActor: SessionActor.GetZoneActor(),
            questName: questName);
    }

    private void SendQuestResumeMessage(QuestTemplate qTemplate, QuestInstance qInstance) {
        var qMadLibs = QuestMadlibs.GetMadLibForQuest(qTemplate);
        if (!_goalSerializer.Serialize(qMadLibs, 1, out var madLibData)) {
            Logger.Error("Failed to serialize madlib data for quest '{0}'",
                Logger.Args(qTemplate.m_questName));

            return;
        }

        var rewards = GetQuestRewardsFromTemplate(qTemplate, null, SessionActor.ActorRef, GetActiveWizard());
        if (!_goalSerializer.Serialize(rewards, 1, out var serializedRewards)) {
            Logger.Error("Failed to serialize rewards for quest {0}.",
                Logger.Args(qTemplate.m_questName));

            return;
        }

        var associatedWorlds = GetAssociatedWorlds(qTemplate);
        if (!_goalSerializer.Serialize(associatedWorlds, 1, out var serializedWorlds)) {
            Logger.Error("Failed to serialize associated worlds for quest {0}.",
                Logger.Args(qTemplate.m_questName));

            return;
        }

        var qSendMsg = new QUEST_MESSAGES_52_PROTOCOL.MSG_SENDQUEST {
            QuestID = qInstance.ID,
            QuestNameID = StringHash.Compute(qTemplate.m_questName),
            QuestType = 0, // ?
            QuestLevel = qTemplate.m_questLevel,
            QuestTitle = qTemplate.m_questTitle,
            QuestInfo = "", // ?
            // The game's quest helper only learns a quest from a SENDQUEST marked new, and keeps it across zone
            // changes; marked new it also shows a "New Quest" popup, so only a quest the helper lacks is marked
            // (every zone change showed one per quest).
            New = HelperKnowsQuest(qInstance.ID) ? (byte) 0 : (byte) 1,
            QuestMadlibs = madLibData,
            GoalData = "",
            Rewards = serializedRewards,
            ClientTags = "",
            AssociatedWorlds = serializedWorlds,
            NoQuestHelper = qTemplate.m_noQuestHelper ? (byte) 1 : (byte) 0,
            Mainline = qTemplate.m_mainline ? (byte) 1 : (byte) 0,
            ReadyToTurnIn = qInstance.IsReadyForTurnIn() ? (byte) 1 : (byte) 0,
            // Marked new (above), the game would make each re-sent quest the followed one in turn.
            SkipQHAutoSelect = 1,
            PetOnlyQuest = qTemplate.m_playAsYourPetNPC ? (byte) 1 : (byte) 0,
            ActivityType = 0, // ?
        };

        SendQuestToClient(qSendMsg, qTemplate.m_questName);

        // Send the quest's active goals now.
        foreach (var gTemplate in qTemplate.m_goals) {
            if (!qInstance.IsGoalActive(gTemplate.m_goalName)) {
                continue;
            }

            SendGoalMessage(gTemplate, qInstance, forceSendDestZone: true);
        }
    }

    // The quest ID each character's client was last sent for each quest, kept across sessions: a client that
    // still holds an older ID for a quest has that copy taken off before the new one is added.
    private static readonly ConcurrentDictionary<ulong, Dictionary<string, ulong>> s_clientQuestIds = new();

    private static Dictionary<string, ulong> ClientQuestIdsOf(ulong charId)
        => s_clientQuestIds.GetOrAdd(charId, _ => new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase));

    // The quests each character's game quest helper was told of (a SENDQUEST marked new) since the character was
    // picked at character select, less those taken off. A login starts a new quest helper; a zone change keeps it.
    private static readonly ConcurrentDictionary<ulong, HashSet<ulong>> s_helperQuestIds = new();

    private static HashSet<ulong> HelperQuestIdsOf(ulong charId)
        => s_helperQuestIds.GetOrAdd(charId, _ => []);

    /// <summary>The character was picked at character select: its game starts a quest helper that knows no quest.</summary>
    public static void ForgetQuestHelper(ulong charId) => s_helperQuestIds.TryRemove(charId, out _);

    /// <summary>Notes that the character's game took a quest off its list (and its quest helper).</summary>
    public static void ForgetHelperQuest(ulong charId, ulong questId) {
        if (s_helperQuestIds.TryGetValue(charId, out var known)) {
            lock (known) {
                known.Remove(questId);
            }
        }
    }

    private bool HelperKnowsQuest(ulong questId) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return false;
        }

        var known = HelperQuestIdsOf(wizard.CharId);
        lock (known) {
            return known.Contains(questId);
        }
    }

    private void SendRemoveQuest(ulong questId) {
        // Quest companions follow the quests the wizard has (QuestCompanions).
        SessionActor.ActorRef.Tell(new RefreshQuestCompanions());

        var wizard = GetActiveWizard();
        if (wizard is not null) {
            ForgetHelperQuest(wizard.CharId, questId);
        }

        SendToSocket(new QUEST_MESSAGES_52_PROTOCOL.MSG_REMOVEQUEST { QuestID = questId });
    }

    private void SendQuestToClient(QUEST_MESSAGES_52_PROTOCOL.MSG_SENDQUEST message, string questName) {
        var wizard = GetActiveWizard();
        if (wizard is not null && message.New != 0) {
            var known = HelperQuestIdsOf(wizard.CharId);
            lock (known) {
                known.Add(message.QuestID);
            }
        }

        if (wizard is not null) {
            var sent = ClientQuestIdsOf(wizard.CharId);
            lock (sent) {
                if (sent.TryGetValue(questName, out var previousId) && previousId != message.QuestID) {
                    Logger.Debug("Quest '{0}' of {1} goes to the client as {2}; its earlier copy {3} is taken off first.",
                        Logger.Args(questName, wizard.CharId, message.QuestID, previousId));
                    SendRemoveQuest(previousId);
                }

                sent[questName] = message.QuestID;
            }
        }

        SendToSocket(message);
    }

    // Quests the client was sent that the wizard no longer holds under that ID are taken off its list.
    private void ForgetStaleClientQuests(Wizard wizard) {
        if (wizard is null || !s_clientQuestIds.TryGetValue(wizard.CharId, out var sent)) {
            return;
        }

        var currentIds = wizard.QuestBehavior.CurrentQuestInstances
            .Where(q => q is not null)
            .Select(q => q.ID)
            .ToHashSet();
        lock (sent) {
            foreach (var (questName, questId) in sent.ToList()) {
                if (currentIds.Contains(questId)) {
                    continue;
                }

                sent.Remove(questName);
                SendRemoveQuest(questId);
            }
        }
    }

    private void CheckForWaypointGoalZoneEntry(Wizard wizard) {
        var currentZone = wizard.Zone;

        foreach (var quest in CachedQuestTemplates) {
            // Check to see if the quest has any waypoint goals that trigger on zone entry.
            var waypointGoals = quest.m_goals
                .Where(gTemplate => gTemplate.m_goalType == GOAL_TYPE.GOAL_TYPE_WAYPOINT)
                .Where(wTemplate => wTemplate is WaypointGoalTemplate wGoalTemplate
                    && wGoalTemplate.m_zoneEntry);

            if (!waypointGoals.Any()) {
                // No waypoint goals for this quest.
                continue;
            }

            // Check to see if the player has this goal active.
            var qInstance = wizard.QuestBehavior.CurrentQuestInstances
                .FirstOrDefault(q => q.QuestName == quest.m_questName);
            if (qInstance == null) {
                // Player doesn't have this quest.
                continue;
            }

            var activeWaypointGoals = waypointGoals
                .Where(gTemplate => qInstance.IsGoalActive(gTemplate.m_goalName));

            // Mark each of the goals complete if the player has entered the zone.
            foreach (var gTemplate in activeWaypointGoals) {
                if (gTemplate is not WaypointGoalTemplate waypointGoal) {
                    continue;
                }
                if (!QuestSpotGoals.MatchesZoneOrArrow(CachedQuestTemplates.FirstOrDefault(q => q.m_questName == qInstance.QuestName),
                        waypointGoal, currentZone)) {
                    // Player is not in the correct zone for this goal.
                    continue;
                }

                TryCompleteZoneEntryGoal(qInstance, gTemplate, wizard);
            }
        }
    }

    private void CheckForWaypointGoalZoneExit(Wizard wizard) {
        var previousZone = wizard.PreviousZone;

        foreach (var quest in CachedQuestTemplates) {
            // Check to see if the quest has any waypoint goals that trigger on zone exit.
            var waypointGoals = quest.m_goals
                .Where(gTemplate => gTemplate.m_goalType == GOAL_TYPE.GOAL_TYPE_WAYPOINT)
                .Where(wTemplate => wTemplate is WaypointGoalTemplate wGoalTemplate
                    && wGoalTemplate.m_zoneExit);

            if (!waypointGoals.Any()) {
                // No waypoint goals for this quest.
                continue;
            }

            // Check to see if the player has this goal active.
            var qInstance = wizard.QuestBehavior.CurrentQuestInstances
                .FirstOrDefault(q => q.QuestName == quest.m_questName);
            if (qInstance == null) {
                // Player doesn't have this quest.
                continue;
            }

            var activeWaypointGoals = waypointGoals
                .Where(gTemplate => qInstance.IsGoalActive(gTemplate.m_goalName));

            // Mark each of the goals complete if the player has exited the zone.
            foreach (var gTemplate in activeWaypointGoals) {
                if (gTemplate is not WaypointGoalTemplate waypointGoal) {
                    continue;
                }
                if (waypointGoal.m_zoneTag != previousZone) {
                    // Player did not exit the correct zone for this goal.
                    continue;
                }

                CompleteGoal(qInstance, gTemplate);
            }
        }
    }

    // False when the goal did not start (the wizard doesn't meet its requirements).
    private bool StartGoal(QuestInstance questInstance, GoalTemplate goalTemplate, bool ignoreRequirements = false) {
        var wizard = GetActiveWizard();

        // Goals with requirements only activate for wizards that meet them (e.g. per-school goals).
        if (!ignoreRequirements && goalTemplate.m_goalRequirements is not null
            && goalTemplate.m_goalRequirements.m_requirements is not null
            && goalTemplate.m_goalRequirements.m_requirements.Count > 0) {
            var requirementsMet = RequirementDispatcher.EvaluateRequirements(
                requirements: goalTemplate.m_goalRequirements,
                context: new QuestRequirementContext(
                    goalTemplate.m_goalRequirements,
                    SessionActor.ActorRef,
                    GetActiveGameObject(),
                    wizard,
                    questInstance.QuestName,
                    goalTemplate.m_goalName
                )
            );
            if (!requirementsMet) {
                return false;
            }
        }

        if (!wizard.StartQuestGoal(questInstance.QuestName, goalTemplate.m_goalName)) {
            Logger.Error("Failed to start goal '{0}' for quest '{1}' for player '{2}'",
                Logger.Args(goalTemplate.m_goalName, questInstance.QuestName, wizard.CharId));

            return false;
        }

        SendGoalMessage(goalTemplate, questInstance, 1);

        // Init goal activation results.
        var activationResults = QuestSafety.WithoutRepeatRewards(wizard, questInstance.QuestName,
            QuestSafety.ActivateStep(goalTemplate.m_goalName), goalTemplate.m_activateResults, out _);
        ResultDispatcher.ExecuteResults(
            actorContext: Context,
            results: activationResults,
            playerRef: SessionActor.ActorRef,
            playerObj: GetActiveGameObject(),
            zoneActor: SessionActor.GetZoneActor(),
            questName: questInstance.QuestName,
            goalName: goalTemplate.m_goalName,
            skipWorldEffects: !ClaimInstanceStep(InstanceQuestClaimKind.GoalStart, questInstance.QuestName, goalTemplate.m_goalName)
        );

        // A "defeat" step: the room looks again for its boss's spawner if that starts switched off (Krokenkahmen).
        if (goalTemplate is BountyGoalTemplate) {
            SessionActor.GetZoneActor()?.Tell(new ZONE_102_PROTOCOL.MSG_CHECKSTEPSPAWNS {
                PlayerActor = SessionActor.ActorRef,
                PlayerGameObject = GetActiveGameObject(),
            });
        }

        // What the objects and NPCs around the wizard offer may change with the new step: those already in reach send
        // their options again, as the game's ResReInteract does. Options were only sent on walking into reach, so a
        // wizard standing at EM-INNER-MAIN-008's heating element when the repair step started got no "Repair" there.
        SessionActor.GetZoneActor()?.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Messages = [new ZONE_102_PROTOCOL.MSG_REFRESHSERVICEOPTIONS { PlayerActor = SessionActor.ActorRef }],
            Targets = ZoneBroadcastTarget.Objects,
        });

        // Play goal start dialogue if it exists.
        var goalId = questInstance.GoalProgress.First(g => g.GoalName == goalTemplate.m_goalName).ID;
        ShowGoalStartDialogue(goalTemplate, questInstance.ID, goalId);

        // A step the Manager's Quest Editor skips is done as soon as it starts.
        if (QuestOptions.SkipsGoal(questInstance.QuestName, goalTemplate.m_goalName)
            && questInstance.IsGoalActive(goalTemplate.m_goalName)) {
            Logger.Information("Quest goal skipped (Quest Editor): {0} quest '{1}' goal '{2}'.",
                Logger.Args(wizard.CharId, questInstance.QuestName, goalTemplate.m_goalName));
            CompleteGoal(questInstance, goalTemplate, showCompletionDialogue: false);

            return true;
        }

        // A zone-entry goal that starts while the player is already in its zone would otherwise wait for
        // the next zone attach. Complete it now, after the start message, as the attach path does.
        TryCompleteZoneEntryGoal(questInstance, goalTemplate, wizard);

        // A step that needs something turned off, or an object the wizard already used up (QuestSafety).
        GuardStartedGoal(questInstance, goalTemplate);

        return true;
    }

    private void TryCompleteZoneEntryGoal(QuestInstance questInstance, GoalTemplate goalTemplate, Wizard wizard) {
        if (goalTemplate is not WaypointGoalTemplate waypointGoal || !waypointGoal.m_zoneEntry) {
            return;
        }
        var questTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == questInstance.QuestName);
        if (!QuestSpotGoals.MatchesZoneOrArrow(questTemplate, waypointGoal, wizard.Zone)) {
            return;
        }
        var exactSpots = QuestSpotGoals.SpotsFor(questTemplate, goalTemplate, wizard.Zone);
        // A zone-entry goal with a place (its proximity tag names a volume in this zone) finishes at that place, as in
        // the game: the volume finishes it when the wizard walks in. Crystal Storage's "grab the crystal" step finished
        // on reaching the top floor (VolumeComponent). Already standing in it finishes it now.
        if (!string.IsNullOrEmpty(waypointGoal.m_proximityTag)) {
            var playerObject = GetActiveGameObject();
            if (playerObject is not null
                && VolumeComponent.HasGoalVolume(wizard.Zone, questInstance.QuestName, goalTemplate.m_goalName,
                    playerObject.m_location.X, playerObject.m_location.Y, playerObject.m_location.Z, out var isInside)
                && !isInside) {
                return;
            }

            CompleteGoal(questInstance, goalTemplate);
            return;
        }

        // poi.dat marks a step that only means "enter this zone" with no target and the spot 0,0,0. Such a step (or one
        // with no spot at all, in the zone its m_zoneTag names) completes on entry, as m_zoneEntry says. A step with a real
        // spot still waits until the player is near it (QuestSpotGoals.OnPlayerMoved), or here when they arrive there.
        var realSpots = exactSpots.Where(s => MathF.Abs(s.X) >= 1f || MathF.Abs(s.Y) >= 1f).ToArray();
        if (realSpots.Length == 0) {
            if (exactSpots.Length == 0
                && !string.Equals(waypointGoal.m_zoneTag, wizard.Zone, StringComparison.OrdinalIgnoreCase)) {
                return;
            }
            Logger.Information("Quest {0} step {1}: entering {2} completes it (the step has no spot of its own in this zone).",
                Logger.Args(questInstance.QuestName, goalTemplate.m_goalName, wizard.Zone));
            CompleteGoal(questInstance, goalTemplate);
            return;
        }
        var at = GetActiveGameObject()?.m_location;
        if (at is { } location
            && realSpots.Any(s => (s.X - location.X) * (s.X - location.X) + (s.Y - location.Y) * (s.Y - location.Y) <= 450f * 450f)) {
            CompleteGoal(questInstance, goalTemplate);
        }
    }

    private void CompleteGoal(QuestInstance questInstance, GoalTemplate goalTemplate, bool showCompletionDialogue = true,
        GoalCompletion completion = GoalCompletion.Own) {
        var wizard = GetActiveWizard();

        if (!wizard.CompleteQuestGoal(questInstance.QuestName, goalTemplate.m_goalName)) {
            Logger.Error("Failed to complete goal '{0}' for quest '{1}' for player '{2}'",
                Logger.Args(goalTemplate.m_goalName, questInstance.QuestName, wizard.CharId));
            return;
        }

        var gInstance = questInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goalTemplate.m_goalName);
        if (gInstance == null || !gInstance.IsGoalCompleted()) {
            Logger.Error("Goal instance for goal '{0}' in quest '{1}' is not marked complete after completion.",
                Logger.Args(goalTemplate.m_goalName, questInstance.QuestName));
            return;
        }

        Logger.Information("Quest goal complete: {0} quest '{1}' goal '{2}' ({3}, {4}).",
            Logger.Args(wizard.CharId, questInstance.QuestName, goalTemplate.m_goalName, goalTemplate.m_goalType, completion));

        SendCompleteGoal(questInstance.ID, gInstance.ID);
        if (completion != GoalCompletion.CatchUp) {
            if (showCompletionDialogue) {
                ShowGoalCompletionDialogue(goalTemplate, questInstance.ID, gInstance.ID);
            }

            // The player who completes it first tells the instance; the others run only their personal results.
            var first = completion == GoalCompletion.Own
                && ClaimInstanceStep(InstanceQuestClaimKind.GoalComplete, questInstance.QuestName, goalTemplate.m_goalName);
            ResultDispatcher.ExecuteResults(
                actorContext: Context,
                results: QuestSafety.WithoutRepeatRewards(wizard, questInstance.QuestName, goalTemplate.m_goalName,
                    goalTemplate.m_completeResults, out _),
                playerRef: SessionActor.ActorRef,
                playerObj: GetActiveGameObject(),
                zoneActor: SessionActor.GetZoneActor(),
                questName: questInstance.QuestName,
                goalName: goalTemplate.m_goalName,
                skipWorldEffects: !first,
                xpScale: GetRunXpScale(wizard, questInstance.QuestName)
            );

            if (first) {
                PostGoalCompleteEvent(questInstance.QuestName, goalTemplate.m_goalName);
            }
        }

        var qTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == questInstance.QuestName);
        if (qTemplate == null) {
            Logger.Error("Failed to find quest template for quest '{0}' when completing goal '{1}'",
                Logger.Args(questInstance.QuestName, goalTemplate.m_goalName));
            return;
        }

        if (!DetermineNextGoals(qTemplate, questInstance, out var gTemplates)) {
            if (completion != GoalCompletion.CatchUp) {
                CompleteQuest(questInstance);
            }

            return;
        }

        var startedGoals = 0;
        foreach (var g in gTemplates) {
            if (StartGoal(questInstance, g)) {
                startedGoals++;
            }
        }

        QuestLeftovers.ReleaseHidesBlockingActiveUsage(wizard);
        QuestLeftovers.ReleaseHidesBlockingActivePersonaGoals(wizard);
        QuestHiddenObjects.ReleaseFinishedHides(wizard);
        RecheckEntryTriggers();

        // None of the next steps could start for this wizard: one still does, or the quest would have nothing to do.
        EnsureAStepStarted(questInstance, qTemplate, [.. gTemplates], startedGoals);

        // The Manager's Spell Quests tab shows which step each wizard is on.
        NoteProgress(wizard);
    }

    /// <summary>
    /// A go-to step finished at a gate with a wall by it opens that gate and takes the wall away for this wizard
    /// (QuestLeftovers.OpenedWays). The mods are kept, so the way stays open after a zone change or a log-in.
    /// </summary>
    private void OpenWaysAt(string questName, string goalName, string zone, Imcodec.Math.Vector3 at) {
        if (string.IsNullOrEmpty(zone)) {
            return;
        }
        foreach (var (tag, state, remove) in QuestLeftovers.OpenedWays(zone, at)) {
            Logger.Information("Quest {0} step {1}: {2} {3} where the step was finished ({4}).",
                Logger.Args(questName, goalName, tag, remove ? "goes, a wall at the gate," : $"opens to {state}", zone));
            SessionActor.ActorRef.Tell(new CHARACTER_103_PROTOCOL.MSG_ADDDYNAMOD {
                DynaMod = new ResAddDynaMod {
                    m_dynaModClientTag = tag,
                    m_dynaModState = state,
                    m_zoneName = zone,
                    m_bShowsObject = false,
                    m_dynaModRemove = remove,
                    m_persist = true,
                },
                ContextActor = SessionActor.ActorRef,
            });
        }
    }

    /// <summary>
    /// A finished "use" step opens the way it works on the quest's road, in whichever zone it is (QuestLeftovers.LinkedWays):
    /// a lever's bridge lowers and the wall on it goes, for this wizard. The mods are kept, so a way in another zone is
    /// there on arrival. With <paramref name="onlyZone"/>, only the ways in that zone (on arrival, for steps finished
    /// before this rule existed).
    /// </summary>
    private void OpenLinkedWays(QuestTemplate quest, GoalTemplate goal, string onlyZone = null) {
        List<(string Zone, string Tag, string State, bool Remove)> ways;
        try {
            ways = QuestLeftovers.LinkedWays(quest, goal);
        }
        catch (Exception e) {
            Logger.Warning("Quest {0} step {1}: the ways it opens could not be worked out: {2}",
                Logger.Args(quest?.m_questName, goal?.m_goalName, e.Message));
            return;
        }
        foreach (var (zone, tag, state, remove) in ways) {
            if (onlyZone is not null && !string.Equals(zone, onlyZone, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            Logger.Information("Quest {0} step {1}: {2} {3} in {4} (the used object works it).",
                Logger.Args(quest.m_questName, goal.m_goalName, tag, remove ? "goes, a wall on the way," : $"goes to {state}", zone));
            SessionActor.ActorRef.Tell(new CHARACTER_103_PROTOCOL.MSG_ADDDYNAMOD {
                DynaMod = new ResAddDynaMod {
                    m_dynaModClientTag = tag,
                    m_dynaModState = state,
                    m_zoneName = zone,
                    m_bShowsObject = false,
                    m_dynaModRemove = remove,
                    m_persist = true,
                },
                ContextActor = SessionActor.ActorRef,
            });
        }
    }

    /// <summary>
    /// On arrival: the ways finished go-to steps of the wizard's current quests opened in this zone, for steps finished
    /// before this rule existed. Each is placed at the step's own arrow spot; mods the wizard already has are not resent.
    /// </summary>
    private void ReopenFinishedWays(Wizard wizard) {
        var zone = wizard?.Zone;
        if (string.IsNullOrEmpty(zone)) {
            return;
        }
        foreach (var instance in wizard.QuestBehavior.CurrentQuestInstances.ToList()) {
            var quest = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == instance.QuestName);
            foreach (var goal in quest?.m_goals ?? []) {
                if (goal is null
                    || instance.GoalProgress.FirstOrDefault(g => g.GoalName == goal.m_goalName) is not { } progress
                    || !progress.IsGoalCompleted()) {
                    continue;
                }
                if (goal.m_goalType == GOAL_TYPE.GOAL_TYPE_USAGE) {
                    OpenLinkedWays(quest, goal, onlyZone: zone);
                    continue;
                }
                if (goal.m_goalType != GOAL_TYPE.GOAL_TYPE_WAYPOINT) {
                    continue;
                }
                foreach (var (spotZone, spot) in QuestArrowGoals.GetSpots(quest, goal)) {
                    if (string.Equals(spotZone, zone, StringComparison.OrdinalIgnoreCase)
                        && (MathF.Abs(spot.X) >= 1f || MathF.Abs(spot.Y) >= 1f)) {
                        OpenWaysAt(quest.m_questName, goal.m_goalName, zone, spot);
                    }
                }
            }
        }
    }

    /// <summary>
    /// A "use" step whose object is a "TeleportTo..." boat or portal (PL-TeleportToKabata, the Harbor's dinghy of
    /// PL-WALR-MAIN-015) takes the wizard on to where the quest's next step is, when that is another zone. On live the
    /// server's teleport table says where; the server's data has no entry for such objects, and their use only posts an
    /// event no zone trigger answers, so the wizard stayed on the pier (2026-11-28). The spot is where the game's quest
    /// arrow points for the next step (QuestStepSpots).
    /// </summary>
    private void RideUsedTransport(QuestTemplate quest, GoalTemplate used) {
        try {
            // A transport by its name ("TeleportTo...") or by the step's quest button picture: Ali Baboon's magic carpet in
            // The Roost (MR-AGGR-MAIN-015) is MR-MagicCarpet, and its step shows Art_Quest_CarpetTeleporter (2026-11-28).
            // Or a ride by the things' names (a pod, a wing, a streamportal: InteractQuestSelectComponent.IsRideName). The
            // Brain's streamportal (EM-SEPI-MAIN-007) ends two steps in one use, and the second, not under way when it was
            // pressed, was never looked at, so the wizard stayed in the Brain. Not any thing whose next step is in another
            // zone: Gutenstadt's jail cell door, Blackwater's cages and Nana's key took the wizard away from the step.
            if (quest?.m_goals is not { Count: > 0 } goals || used is not ScavengeGoalTemplate scavenge) {
                return;
            }

            var index = goals.FindIndex(g => g is not null && g.m_goalName == used.m_goalName);
            var named = (scavenge.m_clientTags ?? []).Any(t => ((string) t ?? "").Contains("TeleportTo", StringComparison.OrdinalIgnoreCase)
                                                           || Imlight.CoreLib.Game.Zone.Components.InteractQuestSelectComponent.IsRideName(t))
                        || ((string) scavenge.m_displayImage1 ?? "").Contains("Teleport", StringComparison.OrdinalIgnoreCase);
            if (!named) {
                return;
            }

            var wizard = GetActiveWizard();
            if (index < 0 || index + 1 >= goals.Count || wizard is null
                || Imlight.CoreLib.Game.Tools.QuestStepSpots.Find(quest, index + 2) is not { } spot
                || string.IsNullOrEmpty(spot.Zone) || string.Equals(spot.Zone, wizard.Zone, StringComparison.OrdinalIgnoreCase)) {
                return;
            }

            Logger.Information("Quest {0} step {1}: the used {2} takes {3} on to the next step in {4} ({5}).",
                Logger.Args(quest.m_questName, used.m_goalName, string.Join(",", scavenge.m_clientTags.Select(t => (string) t)),
                    wizard.CharId, spot.Zone, spot.How));
            SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
                DestinationZone = spot.Zone,
                DestinationLocation = spot.Location,
                SendToClient = true,
                ByZoneDoor = true,
                OwnerCharId = wizard.CharId,
            });
        }
        catch (Exception e) {
            Logger.Warning("Quest {0} step {1}: could not take the wizard on: {2}", Logger.Args(quest?.m_questName, used?.m_goalName, e.Message));
        }
    }
    // Zone triggers listen for this event to react to a goal (an NPC walks to a new spot, a barricade falls).
    private void PostGoalCompleteEvent(string questName, string goalName) {
        var zoneActor = SessionActor.GetZoneActor();
        if (zoneActor is null) {
            return;
        }

        var quest = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == questName);
        var goalTemplate = quest?.m_goals?.FirstOrDefault(g =>
            g is not null && string.Equals(g.m_goalName, goalName, StringComparison.OrdinalIgnoreCase));
        QuestLeftovers.ReleaseHidesBlockingActiveUsage(GetActiveWizard());
        QuestLeftovers.ReleaseHidesBlockingActivePersonaGoals(GetActiveWizard());
        if (goalTemplate?.m_goalType == GOAL_TYPE.GOAL_TYPE_WAYPOINT && GetActiveGameObject()?.m_location is { } finishedAt) {
            OpenWaysAt(questName, goalName, GetActiveWizard()?.Zone, finishedAt);
        }
        if (goalTemplate?.m_goalType == GOAL_TYPE.GOAL_TYPE_USAGE) {
            OpenLinkedWays(quest, goalTemplate);
            RideUsedTransport(quest, goalTemplate);
            foreach (var tag in QuestLeftovers.FinishedUsageBlockerTags(goalTemplate.m_destinationZone, goalTemplate)) {
                Logger.Information("Quest {0} step {1}: {2} looks like a blocker by the used object; it goes for {3} (QuestLeftovers, by name).",
                    Logger.Args(questName, goalName, tag, GetActiveWizard()?.CharId));
                zoneActor.Tell(new ZONE_102_PROTOCOL.MSG_REMOVETRIGGEROBJECT {
                    ObjectName = tag,
                });
                SessionActor.ActorRef.Tell(new CHARACTER_103_PROTOCOL.MSG_ADDDYNAMOD {
                    DynaMod = new ResAddDynaMod {
                        m_dynaModClientTag = tag,
                        m_dynaModState = "Off",
                        m_zoneName = (string)goalTemplate.m_destinationZone,
                        m_bShowsObject = false,
                        m_persist = true,
                    },
                    ContextActor = SessionActor.ActorRef,
                });
            }

            // A used object that is itself a wall is the way through: it goes for this wizard (QuestLeftovers).
            foreach (var tag in QuestLeftovers.UsedBareBlockerTags(goalTemplate.m_destinationZone, goalTemplate)) {
                Logger.Information("Quest {0} step {1}: {2} is a wall that was used as the way through; it goes for {3}.",
                    Logger.Args(questName, goalName, tag, GetActiveWizard()?.CharId));
                SessionActor.ActorRef.Tell(new CHARACTER_103_PROTOCOL.MSG_ADDDYNAMOD {
                    DynaMod = new ResAddDynaMod {
                        m_dynaModClientTag = tag,
                        m_dynaModState = "",
                        m_zoneName = (string)goalTemplate.m_destinationZone,
                        m_bShowsObject = false,
                        m_dynaModRemove = true,
                        m_persist = true,
                    },
                    ContextActor = SessionActor.ActorRef,
                });
            }
        }

        // The game's triggers wait on its own names for the steps of quests we rebuilt ("GoalComplete_<quest>_Goal 6"),
        // and on its own code for quests rebuilt from Wizard404's recordings ("GoalComplete_LM-NIGHT-MAIN-001_Goal").
        var template = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == questName);
        string[] goalNames = [goalName, .. Imlight.CoreLib.Game.Quests.VanillaGoalNames.GameNames(template, goalName)];
        string[] questNames = [questName, .. Imlight.CoreLib.WizardData.QuestCodeAliases.GameCodes(questName)];
        foreach (var questCode in questNames) {
            foreach (var goal in goalNames) {
                zoneActor.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
                    EventName = $"{GOAL_COMPLETE_EVENT_PREFIX}{questCode}_{goal}",
                    PlayerActor = SessionActor.ActorRef,
                    PlayerGameObject = GetActiveGameObject(),
                });
            }
        }
    }

    private void CompleteQuest(QuestInstance questInstance) {
        // Quest companions follow the quests the wizard has (QuestCompanions).
        SessionActor.ActorRef.Tell(new RefreshQuestCompanions());

        var wizard = GetActiveWizard();

        var xpScale = GetRunXpScale(wizard, questInstance.QuestName);
        var runCount = IsZoneDungeonQuest(wizard, questInstance.QuestName)
            ? wizard.GetQuestRegistryValue(questInstance.QuestName, QUEST_COMPLETED_ENTRY)
            : 0UL;

        if (!wizard.CompleteQuest(questInstance.QuestName)) {
            Logger.Error("Failed to complete quest '{0}' for player '{1}'",
                Logger.Args(questInstance.QuestName, wizard.CharId));
            return;
        }

        Logger.Information("Quest complete: {0} quest '{1}'.", Logger.Args(wizard.CharId, questInstance.QuestName));
        // The NPC's follow-on offer puts the quest that needs this one first (InteractQuestOfferComponent).
        Imlight.CoreLib.Game.Zone.Components.InteractQuestOfferComponent.NoteCompleted(wizard.CharId, questInstance.QuestName);

        // The quest's fixed reward is given below, so a repair of it at login is not needed.
        QuestRewardRepair.MarkDone(wizard, questInstance.QuestName);
        // Its reward as it is now counts as given, so a later catch-up gives only what is better than that.
        QuestRewardCatchUp.NoteFinished(wizard, questInstance.QuestName);

        // The "Complete" entry counts this player's completions of a dungeon quest.
        if (IsZoneDungeonQuest(wizard, questInstance.QuestName)) {
            wizard.SetQuestRegistryValue(questInstance.QuestName, QUEST_COMPLETED_ENTRY, runCount + 1);
        }

        TellOtherServices(new CHARACTER_103_PROTOCOL.MSG_BADGEEVENT { Kind = BadgeEventKind.Recheck });

        // Before the game hears the quest is done: its "quest complete" tips look at the log then.
        RefreshTutorialTips(wizard);
        SendCompleteQuest(questInstance.ID);

        var qTemplate = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == questInstance.QuestName);
        if (qTemplate == null) {
            Logger.Error("Failed to find quest template for quest '{0}' when completing quest",
                Logger.Args(questInstance.QuestName));
            return;
        }

        ShowQuestCompletionDialogue(qTemplate);

        // Listed before the results teach them, since a known spell is left out.
        var spellRewards = new LootInfoList {
            m_loot = []
        };
        AppendSpellRewards(spellRewards.m_loot, qTemplate, wizard);

        var endResults = QuestSafety.WithoutRepeatRewards(wizard, questInstance.QuestName, QuestSafety.END_STEP,
            qTemplate.m_endResults, out var rewardsAlreadyGiven);
        if (rewardsAlreadyGiven) {
            CommandReply($"You already got the rewards of '{QuestTitleOf(qTemplate)}' the first time you finished it, so it gives no gold, XP or items this time.");
        }

        ResultDispatcher.ExecuteResults(
            actorContext: Context,
            results: endResults,
            playerRef: SessionActor.ActorRef,
            playerObj: GetActiveGameObject(),
            zoneActor: SessionActor.GetZoneActor(),
            questName: questInstance.QuestName,
            skipWorldEffects: !ClaimInstanceStep(InstanceQuestClaimKind.QuestComplete, questInstance.QuestName, ""),
            xpScale: xpScale
        );

        ExecuteResults(QuestDynaModResults(qTemplate, starting: false), questInstance.QuestName);

        // Fire the "you have learned a new spell!" cinematic for the spell rewards. Only the spells
        // go here; the gold/XP/item popup is already sent by the drop table handlers (MSG_LOOT).
        if (spellRewards.m_loot.Count > 0
            && _goalSerializer.Serialize(spellRewards, 1, out var spellRewardData)) {
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_QUESTREWARDS {
                QuestID = questInstance.ID,
                LootList = spellRewardData
            });
        }

        // The worn pet gets a little XP for every finished quest ([Pets] QuestXp, 4 by default).
        if (PetRules.QuestXp > 0 && wizard.GetEquippedPetItem() is { } pet) {
            PetXpAward.Give(SessionActor.ActorRef, GetActiveGameObject(), wizard, pet, (uint) PetRules.QuestXp, PetXpSource.Quest);
        }

        // Chain advance: completion stamps the "Complete" registry entry, which is the ReqHasEntry
        // prerequisite of the next quest in the dungeon's chain.
        TryGrantDungeonQuests(wizard);
        for (var retry = 0; retry < 12; retry++) {
            var before = wizard.QuestBehavior.CurrentQuestInstances.Count;
            TryGrantDungeonQuests(wizard);
            if (wizard.QuestBehavior.CurrentQuestInstances.Count == before) break;
        }
        TryAutoStartQuests(wizard);
        QuestLeftovers.ReleaseHidesBlockingActiveUsage(wizard);
        QuestLeftovers.ReleaseHidesBlockingActivePersonaGoals(wizard);
        QuestHiddenObjects.ReleaseFinishedHides(wizard);
        RecheckEntryTriggers();
        NoteProgress(wizard);
    }

    // Our own quests that have no NPC to offer them (Wizard404 named none) carry this tag and start by themselves as
    // soon as the quest before them is done.
    private const string AUTO_START_TAG = "ImlightAutoStart";
    // A class, not a value tuple: every session reads it on a thread of its own.
    private static Tuple<int, List<QuestTemplate>> s_autoStartQuests = Tuple.Create(-1, (List<QuestTemplate>) null);


    // A quest no NPC gives that needs another quest done first (a chain's next link), and is not a dungeon's or an
    // encounter's (those start in their place).
    private static bool IsGiverlessChainQuest(QuestTemplate quest) {
        try {
            // Story quests only: a side, daily or event quest whose giver the data lacks must not fill the quest book.
            return quest is not EncounterTemplate
                && !System.Text.RegularExpressions.Regex.IsMatch(quest.m_questName.ToString() ?? "", "SIDE|DAILY|WEEKLY|BONUS|FACT|EVENT|-W404-|-ENC-",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                && !DungeonQuestIndex.IsDungeonQuest(quest.m_questName)
                && QuestMadlibs.GiverTemplateOf(quest) == 0
                && QuestOptions.GiverOf(quest.m_questName) == 0
                && Imlight.CoreLib.Game.Tools.QuestGuide.NeededQuests(quest.m_requirements).Any();
        }
        catch {
            return false;
        }
    }

    // The game's encounters, and the ones rebuilt as plain quests: named "-ENC-" or named by a zone as its own.
    private static bool IsEncounter(QuestTemplate quest)
        => quest is EncounterTemplate
        || ((string) quest.m_questName ?? "").Contains("-ENC-", StringComparison.OrdinalIgnoreCase)
        || Imlight.CoreLib.Game.World.ZoneEncounters.IsEncounter(quest.m_questName);

    private void TryAutoStartQuests(Wizard wizard) {
        // Listed again after the Manager's Quest Editor changed quests (one may now start by itself).
        var autoStart = s_autoStartQuests;
        if (autoStart.Item1 != QuestOptions.Version || autoStart.Item2 is null) {
            // Also every quest no NPC gives (no giver in the data or the Manager) that follows on from another quest: the
            // pre-world quests (WC-PreKR-C01-001 after Azteca, and the like) start on live when the quest before them ends,
            // and here nobody offered them, so players had to give them to themselves (2026-11-28).
            s_autoStartQuests = autoStart = Tuple.Create(QuestOptions.Version, QuestTemplateCollection.GetAllQuests()
                .Where(q => q?.m_requirements is not null
                    && (q.m_clientTags?.Any(t => (string) t == AUTO_START_TAG) == true || IsGiverlessChainQuest(q))
                    // An encounter starts in its dungeon (StartZoneEncounters, its volume), never on the quest before it
                    // ending: the Wizard404 rebuilds tag every quest with no giver to start by itself, and Gumdrop's
                    // KM-GUM-ENC-002 was given the moment KM-GUM-ENC-001 was done.
                    && !IsEncounter(q))
                .ToList());
            Logger.Information("Quests that start by themselves: {0}.", Logger.Args(autoStart.Item2.Count));
        }

        foreach (var template in autoStart.Item2) {
            if (wizard.HasQuest(template.m_questName)
                || QuestOptions.IsOff(template.m_questName)
                || (wizard.HasQuestRegistryValue(template.m_questName, QUEST_COMPLETED_ENTRY)
                    && !QuestOptions.IsRepeatable(template.m_questName))) {
                continue;
            }

            var context = new GenericRequirementContext(
                requirements: template.m_requirements,
                playerRef: SessionActor.ActorRef,
                playerObj: GetActiveGameObject(),
                wizard: wizard);
            if (!RequirementDispatcher.EvaluateRequirements(template.m_requirements, context)) {
                continue;
            }

            Logger.Information("Quest '{0}' starts by itself for {1}: it has no NPC to offer it.",
                Logger.Args(template.m_questName, wizard.CharId));
            StartQuest(template, wizard);
        }
    }

    private void SendGoalMessage(GoalTemplate gTemplate, QuestInstance qInstance, byte sendType = 0, bool forceSendDestZone = true) {
        // A goal of a quest the book does not show would only add an empty entry.
        if (QuestTemplateCollection.GetQuestByName(qInstance.QuestName) is { } owningQuest
            && !IsShownInQuestBook(owningQuest, GetActiveWizard())) {
            return;
        }

        var gInstance = qInstance.GoalProgress
            .FirstOrDefault(g => g.GoalName == gTemplate.m_goalName);
        if (gInstance == null) {
            // This should never happen, but log it just in case.
            Logger.Error("Quest '{0}' has no goal instance for template goal '{1}'.",
                Logger.Args(qInstance.QuestName, gTemplate.m_goalName));

            return;
        }

        // Serialize the madlib block for the goal.
        var madLibBlock = QuestMadlibs.GetAppropriateMadlibBlockForGoal(gTemplate, gInstance);
        if (!_goalSerializer.Serialize(madLibBlock, 1, out var madLibData)) {
            Logger.Error("Failed to serialize madlib data for goal '{0}' in quest '{1}'",
                Logger.Args(gTemplate.m_goalName, qInstance.QuestName));

            return;
        }

        // Serialize the client tags, if present.
        var tagList = GetClientTagList(gTemplate.m_clientTags?.Select(t => (string)t).ToArray() ?? []);
        var newSerializer = new ObjectSerializer(false);
        if (!newSerializer.Serialize(tagList, 1, out var clientTagData)) {
            Logger.Error("Failed to serialize client tag data for goal '{0}' in quest '{1}'",
                Logger.Args(gTemplate.m_goalName, qInstance.QuestName));

            clientTagData = string.Empty;
        }
        // Or, send no data if the client tag list has no entries.
        if (tagList.m_clientTags.Count <= 0) {
            clientTagData = string.Empty;
        }

        var patronIcon = GetPatronIconFromGoal(gTemplate);

        // Determine the destination zone. Do not send it if the player is currently in that zone.
        var wizard = GetActiveWizard();
        var currentZone = wizard.Zone ?? "";
        string destZone = gTemplate.m_destinationZone;
        if (!forceSendDestZone
            && !string.IsNullOrEmpty(destZone)
            && destZone.Equals(currentZone, StringComparison.OrdinalIgnoreCase)) {
            destZone = "";
        }

        // A defeat, collect or use goal shows "count/total"; a defeat goal's total is its bounty total.
        var tallied = IsTalliedGoal(gTemplate);
        var goalTotal = tallied ? QuestMadlibs.GetGoalTotal(gTemplate) : gTemplate.m_tallyCounter?.m_count ?? 0;

        var packet = new QUEST_MESSAGES_52_PROTOCOL.MSG_SENDGOAL {
            QuestID = qInstance.ID,
            GoalID = gInstance.ID,
            GoalNameID = QuestArrowGoals.GetGoalNameId(QuestTemplateCollection.GetQuestByName(qInstance.QuestName), gTemplate),
            GoalTitle = gTemplate.m_goalTitle,
            GoalLocation = gTemplate.m_locationName,
            GoalDestinationZone = (sendType == 2) ? "" : destZone,
            GoalImage1 = gTemplate.m_displayImage1,
            GoalImage2 = gTemplate.m_displayImage2,
            PersonaName = "",                    // match capture
            PatronIcon = patronIcon,
            GoalType = (byte) gTemplate.m_goalType,
            GoalStatus = 0,                      // *** ACTIVE on retail captures ***
            GoalCount = gInstance.CurrentProgress,
            UseTally = (byte) (tallied || gTemplate.m_tallyCounter is not null ? 1 : 0),
            GoalTotal = goalTotal,
            TallyText = gTemplate.m_tallyCounter?.m_descriptor ?? "",
            SubscriberGoalTotal = goalTotal,
            SendType = sendType,                 // 0=resume/start-of-zone, 1=start, 2=progress
            GoalMadlibs = madLibData,
            ClientTags = clientTagData,
            NoQuestHelper = gTemplate.m_noQuestHelper ? (byte) 1 : (byte) 0,
        };

        SendToSocket(packet);
    }

    /// <summary>
    /// Hidden quests (the tutorial's control quests and Tutorial_Intro) have no title and no goal text; sent to
    /// the client they show as a blank card in the quest book. The tutorial keeps them; nowhere else shows them.
    /// </summary>
    private static bool IsShownInQuestBook(QuestTemplate qTemplate, Wizard wizard)
        => !qTemplate.m_isHidden || TutorialService.IsTutorialZone(wizard.Zone ?? "");

    private static bool IsTalliedGoal(GoalTemplate gTemplate)
        => gTemplate.m_goalType is GOAL_TYPE.GOAL_TYPE_BOUNTY
            or GOAL_TYPE.GOAL_TYPE_BOUNTYCOLLECT
            or GOAL_TYPE.GOAL_TYPE_USAGE;

    private void SendCompleteGoal(ulong questId, ulong goalId) {
        var gCompleteMsg = new QUEST_MESSAGES_52_PROTOCOL.MSG_COMPLETEGOAL {
            QuestID = questId,
            GoalID = goalId,
        };

        SendToSocket(gCompleteMsg);
    }

    private void SendCompleteQuest(ulong questId) {
        var qCompleteMsg = new QUEST_MESSAGES_52_PROTOCOL.MSG_COMPLETEQUEST {
            QuestID = questId,
        };

        SendToSocket(qCompleteMsg);
        SendRemoveQuest(questId);
    }

    private void ProcessCombatGoal(Wizard wizard,
                                   QuestInstance qInstance,
                                   BountyGoalTemplate goalTemplate,
                                   string[] defeatedMobAdjectives,
                                   string[][] adjectivesPerMob,
                                   ulong[] templateIdsPerMob,
                                   bool foughtWithGroupMate) {
        var shouldIncrement = goalTemplate.m_goalType == GOAL_TYPE.GOAL_TYPE_BOUNTY;
        var goalMobAdjectives = goalTemplate.m_npcAdjectives ?? [];

        // The Manager's Quest Editor can let any won battle count for the step, once a battle.
        var anyCreature = QuestOptions.AnyCreatureCounts(qInstance.QuestName, goalTemplate.m_goalName);

        // A defeated mob counts when it carries one of the goal's adjectives, or has the name of the talking NPC a
        // rebuilt quest marks the foe with (BountyStandIns). Each one that counts counts once: counting matching
        // adjectives instead counted a mob with two of the step's adjectives twice ("4/2" for two monsters, Niduus's
        // log of 2026-10-25).
        bool MobCounts(int index) => adjectivesPerMob[index]?.Any(adjective => goalMobAdjectives.Contains(adjective)) == true
            || templateIdsPerMob is not null && index < templateIdsPerMob.Length
            && (Imlight.CoreLib.Game.Quests.BountyStandIns.Counts(goalMobAdjectives.Select(a => (string) a), templateIdsPerMob[index])
                || Imlight.CoreLib.Game.Quests.BountyStandIns.CountsByTally(goalTemplate, templateIdsPerMob[index]));

        var matchCount = anyCreature ? 1
            : adjectivesPerMob is { Length: > 0 }
                ? Enumerable.Range(0, adjectivesPerMob.Length).Count(MobCounts)
                : defeatedMobAdjectives.Count(adjective => goalMobAdjectives.Contains(adjective));

        // A step that names no creature at all can never be matched: the newer worlds' quests (Darkmoor, Lemuria, Novus,
        // Wallaru, Karamelle and on) are not in the game's files, and their rebuilt steps carry no adjectives, so 504
        // defeat steps stayed at 0 for good (quest check, 2026-11-28). Each creature beaten in the step's own zone counts.
        if (matchCount == 0 && goalMobAdjectives.Count == 0 && StepIsHere(goalTemplate, wizard.Zone)) {
            matchCount = Math.Max(1, adjectivesPerMob?.Length ?? 0);
            Logger.Information("Quest {0} step {1} names no creature; {2} beaten in {3} count for it.",
                Logger.Args(qInstance.QuestName, goalTemplate.m_goalName, matchCount, wizard.Zone));
        }

        if (matchCount == 0) {
            return;
        }

        if (goalTemplate.m_goalType == GOAL_TYPE.GOAL_TYPE_BOUNTYCOLLECT) {
            var chance = goalTemplate.m_tallyCounter?.m_percentChance ?? DEFAULT_KILL_COLLECT_CHANCE;
            // Most quests give the chance in percent (90, 100), a few as a fraction (1.0).
            if (chance > 1f) {
                chance /= 100f;
            }
            shouldIncrement = new Random().NextDouble() <= chance;

            // todo: live's bonus size is unknown; a group win gets one more roll at the same chance.
            if (!shouldIncrement && foughtWithGroupMate && new Random().NextDouble() <= chance) {
                shouldIncrement = true;
                SendToSocket(new WIZARD_12_PROTOCOL.MSG_GROUPQUESTCREDIT());
            }
        }

        if (shouldIncrement) {
            // The count stops at the step's total, as the quest book shows it.
            var goalMax = QuestMadlibs.GetGoalTotal(goalTemplate);
            var gInstance = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goalTemplate.m_goalName);
            for (int i = 0; i < matchCount && (gInstance is null || goalMax <= 0 || gInstance.CurrentProgress < goalMax); i++) {
                wizard.IncrementQuestGoal(qInstance.QuestName, goalTemplate.m_goalName);
            }

            NoteInstanceGoalCount(wizard, qInstance, goalTemplate.m_goalName);

            Logger.Information("Quest goal progress: {0} quest '{1}' goal '{2}' at {3}/{4} after a won battle.",
                Logger.Args(wizard.CharId, qInstance.QuestName, goalTemplate.m_goalName, gInstance?.CurrentProgress, goalMax));

            if (gInstance != null && gInstance.CurrentProgress >= goalMax) {
                CompleteGoal(qInstance, goalTemplate);

                return;
            }

            SendGoalMessage(goalTemplate, qInstance, 2);
        }
    }

    /// <summary>Whether the wizard is in the step's zone (or the step names none).</summary>
    private static bool StepIsHere(GoalTemplate goal, string zone) {
        string stepZone = goal?.m_destinationZone;
        if (string.IsNullOrEmpty(stepZone)) {
            return true;
        }

        return !string.IsNullOrEmpty(zone)
            && (string.Equals(stepZone, zone, StringComparison.OrdinalIgnoreCase)
                || zone.StartsWith(stepZone + "/", StringComparison.OrdinalIgnoreCase));
    }

    private string GetPatronIconFromGoal(GoalTemplate gTemplate) {
        // A quest with no goals list (a rebuilt or broken file) must not stop the whole quest list from being sent at login.
        var qTemplate = (CachedQuestTemplates ?? [])
            .FirstOrDefault(q => q?.m_goals?.Contains(gTemplate) == true);
        if (qTemplate == null) {
            return "";
        }

        // Check the quest dialog for the "Prep" section.
        // The patron will be whomever gave the player the quest.
        var dialogList = qTemplate.m_dialogList as ActorDialogList;
        // A quest from the game's own files can have a "Prep" section with no lines (encounters): no picture then.
        var prepDialogList = dialogList?.m_dialogs?.FirstOrDefault(de => de is not null && de.m_dialogTag == "Prep");

        return prepDialogList?.m_dialogEntries?.FirstOrDefault()?.m_picture ?? "";
    }

    private static bool DetermineNextGoals(QuestTemplate qTemplate,
                                          QuestInstance qinstance,
                                          out GoalTemplate[] newGoalTemplates) {
        var goalLogic = qTemplate.m_goalLogic;
        if (goalLogic == null || goalLogic.Count == 0) {
            Logger.Error("Quest '{0}' has no goal logic defined.",
                Logger.Args(qTemplate.m_questName));

            newGoalTemplates = null;

            return false;
        }

        var allGoalsToAdd = new List<GoalTemplate>();
        var questShouldComplete = false;

        foreach (var gLogic in goalLogic) {
            // Validate logic entry has prerequisites.
            if ((gLogic.m_goalsAND == null || gLogic.m_goalsAND.Count == 0) &&
                (gLogic.m_goalsOR == null || gLogic.m_goalsOR.Count == 0)) {
                Logger.Error("Quest '{0}' has goal logic entry with no AND or OR prerequisites, skipping.",
                    Logger.Args(qTemplate.m_questName));

                continue;
            }

            // Check AND prerequisites - all must be complete.
            bool andPrereqsMet = true;
            if (gLogic.m_goalsAND != null) {
                foreach (var goalName in gLogic.m_goalsAND) {
                    if (!qinstance.IsGoalCompleted(goalName)) {
                        andPrereqsMet = false;

                        break;
                    }
                }
            }

            if (!andPrereqsMet) {
                continue;
            }

            // Check OR prerequisites - required count must be complete.
            // Skip if no OR goals are specified.
            if (gLogic.m_goalsOR != null && gLogic.m_goalsOR.Count > 0) {
                int completedORCount = 0;
                foreach (var goalName in gLogic.m_goalsOR) {
                    if (qinstance.IsGoalCompleted(goalName)) {
                        completedORCount++;
                    }
                }

                if (completedORCount < gLogic.m_requiredORCount) {
                    continue;
                }
            }

            // Prerequisites met - validate logic entry action.
            bool hasGoalsToAdd = gLogic.m_goalsToAdd != null && gLogic.m_goalsToAdd.Count > 0;

            if (!hasGoalsToAdd && !gLogic.m_completeQuest) {
                Logger.Warning("Quest '{0}' has goal logic entry that neither adds goals nor completes quest.",
                    Logger.Args(qTemplate.m_questName));

                continue;
            }

            if (hasGoalsToAdd && gLogic.m_completeQuest) {
                Logger.Error("Quest '{0}' has goal logic entry that both adds goals AND completes quest - invalid configuration.",
                    Logger.Args(qTemplate.m_questName));

                continue;
            }

            // Handle quest completion
            if (gLogic.m_completeQuest) {
                questShouldComplete = true;

                continue;
            }

            // Get goals to add that aren't already active or complete.
            foreach (var goalName in gLogic.m_goalsToAdd) {
                var goalTemplate = qTemplate.m_goals.FirstOrDefault(g => g.m_goalName == goalName);
                if (goalTemplate == null) {
                    Logger.Warning("Goal '{0}' referenced in quest logic but not found in quest '{1}'",
                        Logger.Args(goalName, qTemplate.m_questName));
                    continue;
                }

                var goalInstance = qinstance.GoalProgress.FirstOrDefault(g => g.GoalName == goalName);
                if (goalInstance != null && (goalInstance.DoesPlayerHaveGoal() || goalInstance.IsGoalCompleted())) {
                    continue;
                }

                // Avoid duplicate goals from multiple logic entries.
                if (!allGoalsToAdd.Any(g => g.m_goalName == goalName)) {
                    allGoalsToAdd.Add(goalTemplate);
                }
            }
        }

        // Quest completion takes precedence.
        if (questShouldComplete) {
            newGoalTemplates = null;

            return false;
        }

        // Return any goals we found to add
        if (allGoalsToAdd.Count > 0) {
            newGoalTemplates = [.. allGoalsToAdd];

            return true;
        }

        // Check if there are still active goals - if so, continue quest.
        var hasActiveGoals = qinstance.GoalProgress
            .Any(g => g.DoesPlayerHaveGoal() && !g.IsGoalCompleted());

        if (hasActiveGoals) {
            // Quest should continue - there are still active goals.
            newGoalTemplates = [];

            return true;
        }

        // No active goals and no new goals to add - quest should complete.
        newGoalTemplates = [];

        return false;
    }

    private static ClientTagList GetClientTagList(string[] tags)
        => new() {
            m_clientTags = [.. tags]
        };

    private static LootInfoList GetQuestRewardsFromTemplate(QuestTemplate qTemplate,
                                                            CoreObject playerObj,
                                                            IActorRef playerActor,
                                                            Wizard playerWizard) {
        // Quest rewards are listed in drop tables by "ResDropTable" in the completion results.
        var dropTableResults = qTemplate.m_endResults
            .m_results
            .Where(x => x is ResDropTable);

        var dropTableNames = dropTableResults
            .Select(x => (x as ResDropTable).m_tableName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct()
            .ToArray();

        // "Roll" the drop tables to get the actual items.
        var rollResult = DropTableRoller.Roll(dropTableNames, playerActor, playerObj, playerWizard);

        // Convert the result into something we can send over the network.
        var convertedResults = DropTableConverter.ToLootInfoList(rollResult);

        // Spell rewards live in the results, not the drop tables; surface the wizard's own school spell.
        convertedResults.m_loot ??= [];
        AppendSpellRewards(convertedResults.m_loot, qTemplate, playerWizard);

        return convertedResults;
    }

    /// <summary>
    /// Adds the quest's spell rewards to a loot list for the reward previews. Gated results
    /// are evaluated through the single requirement engine, so a wizard only sees their
    /// own school's spell; without a wizard, gated results are skipped.
    /// </summary>
    internal static void AppendSpellRewards(List<LootInfo> loot, QuestTemplate qTemplate, Wizard playerWizard) {
        foreach (var learnSpell in qTemplate.m_endResults.m_results.OfType<ResLearnSpell>()) {
            if (learnSpell.m_templateID == 0) {
                continue;
            }

            if (learnSpell.m_requirements is not null) {
                if (playerWizard is null) {
                    continue;
                }

                var requirementContext = new GenericRequirementContext(
                    requirements: learnSpell.m_requirements,
                    playerRef: null,
                    playerObj: null,
                    wizard: playerWizard
                );
                if (!RequirementDispatcher.EvaluateRequirements(learnSpell.m_requirements, requirementContext)) {
                    continue;
                }
            }

            // A spell the wizard already knows (Pixie is taught by To Ravenwood! and again by a later quest) is no reward.
            if (playerWizard?.SpellbookBehavior?.HasSpell(learnSpell.m_templateID) == true) {
                continue;
            }

            loot.Add(new AddSpellLootInfo {
                m_lootType = LOOT_TYPE.LOOT_TYPE_ADD_SPELL,
                m_spellID = learnSpell.m_templateID,
            });
        }
    }

    private static AssociatedWorldsList GetAssociatedWorlds(QuestTemplate qTemplate) {
        var worlds = qTemplate.m_goals
            .Select(g => (string)g.m_destinationZone)
            .Where(z => !string.IsNullOrWhiteSpace(z))
            .Select(z => z.Split('/')[0])                 // "MyWorld/HubZone..." -> "MyWorld"
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        // Fallback: if the quest has no explicit destination zones but clearly belongs
        // to a world (e.g., via zone-entry waypoint), you can infer from m_zoneTag roots.
        if (worlds.Length == 0) {
            worlds = [.. qTemplate.m_goals
                .OfType<WaypointGoalTemplate>()
                .Select(w => (string)w.m_zoneTag)
                .Where(z => !string.IsNullOrWhiteSpace(z))
                .Select(z => z.Split('/')[0])
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .Distinct(StringComparer.OrdinalIgnoreCase)];
        }

        var associatedWorlds = new AssociatedWorldsList {
            m_associatedWorlds = [.. worlds]
        };

        return associatedWorlds;
    }

    private void ShowQuestStartDialogue(QuestTemplate questTemplate)
         => ShowDialogue(questTemplate.m_dialogList, "Start", "QuestStart");

    private void ShowGoalStartDialogue(GoalTemplate goalTemplate, ulong questId, ulong goalId)
        => ShowDialogue(goalTemplate.m_dialogList, "Prep", "QuestStart", questId, goalId);

    private void ShowGoalCompletionDialogue(GoalTemplate goalTemplate, ulong questId, ulong goalId)
        => ShowDialogue(goalTemplate.m_dialogList, GOAL_COMPLETION_DIALOG_TAG, "Completion", questId, goalId);

    private void ShowQuestCompletionDialogue(QuestTemplate questTemplate)
        => ShowDialogue(questTemplate.m_dialogList, "Complete", "QuestComplete");

    private void ShowDialogue(ActorDialogListBase dialogListBase, string dialogTag, string completionType, ulong questId = 0, ulong goalId = 0) {
        var dialog = FindDialogue(dialogListBase, dialogTag);
        if (dialog != null) {
            SendActorDialog(dialog, completionType, questId, goalId);
        }
    }

    // A tag with no entries (e.g. the "Completion" of WC-ST01-C02-001's last goal) is no dialog: the client
    // shows nothing and never reports it closed.
    private static ActorDialog FindDialogue(ActorDialogListBase dialogListBase, string dialogTag)
        => dialogListBase is ActorDialogList dialogList
            ? dialogList.m_dialogs?.FirstOrDefault(de => de.m_dialogTag == dialogTag
                && de.m_dialogEntries is { Count: > 0 })
            : null;

    private void SendActorDialog(ActorDialog dialogEntry, string completionType, ulong questId = 0, ulong goalId = 0) {
        QuestMadlibs.NameDialogSpeakers(dialogEntry);
        var serializer = new ObjectSerializer(Versionable: false);
        if (!serializer.Serialize(dialogEntry, 16, out var serializedData)) {
            Logger.Error("Failed to serialize '{0}' dialog.",
                Logger.Args(completionType));

            return;
        }

        var dialogMsg = new WIZARD_12_PROTOCOL.MSG_ACTORDIALOG {
            MobileID = 0,
            QuestID = questId,
            GoalID = goalId,
            CompletionType = completionType,
            ActorDialog = serializedData,
            Persona = "",
            PersonaName = "",
            PersonaIcon = "",
        };

        SendToSocket(dialogMsg);
    }

    private void RemoveDungeonQuestsOutsideZone(Wizard wizard) {
        // A relog into the same zone never arrives with a different zone, so its dungeon quests stay.
        if (wizard?.QuestBehavior is null) {
            return;
        }

        // Inside an instance the dungeon's quests belong to every zone of its container; without an answer
        // from the zone nothing is removed.
        var progress = QueryInstanceProgress();
        if (progress is null) {
            return;
        }

        IReadOnlyCollection<string> here = progress.IsInstance ? progress.Zones : [wizard.Zone];
        var keep = DungeonQuestIndex.GetQuestsForZones(here)
            .Select(t => (string)t.m_questName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A zone quest held in an open zone (one everybody shares, not a dungeon copy) is marked, so leaving the zone
        // keeps it; this also marks the ones started before the mark existed.
        if (!progress.IsInstance) {
            foreach (var held in wizard.QuestBehavior.CurrentQuestInstances
                         .Where(q => q is not null && keep.Contains(q.QuestName)).ToList()) {
                MarkOpenZoneQuest(wizard, held.QuestName);
            }
        }

        var stale = wizard.QuestBehavior.CurrentQuestInstances
            .Where(q => DungeonQuestIndex.IsDungeonQuest(q.QuestName) && !keep.Contains(q.QuestName)
                && !KeepsZoneQuestHere(wizard, q.QuestName, here))
            .ToList();

        foreach (var qInstance in stale) {
            // Progress kept in the registry goes too; the next grant starts fresh.
            wizard.QuestBehavior.RemoveAllQuestRegistryEntries(qInstance.QuestName, keepComplete: true);
            if (!RemoveQuestEverywhere(wizard, qInstance.QuestName)) {
                continue;
            }

            Logger.Information("Removed dungeon quest '{0}' from {1}: left its zone (now in '{2}').",
                Logger.Args(qInstance.QuestName, wizard.CharId, wizard.Zone));
        }
    }

    // Marks a zone quest got in an open zone (see KeepsZoneQuestHere).
    private const string OPEN_ZONE_ENTRY = "ImlightOpenZone";

    private static void MarkOpenZoneQuest(Wizard wizard, string questName) {
        if (!wizard.HasQuestRegistryValue(questName, OPEN_ZONE_ENTRY)) {
            wizard.SetQuestRegistryValue(questName, OPEN_ZONE_ENTRY, 1);
        }
    }

    // A quest that needs the player in a zone to start is only a dungeon's quest when that zone is a dungeon copy.
    // Some start in an open zone and send the player elsewhere: River Temple (Cliffside Palace, MooShu) has its first
    // fight, the Gate Key, inside a pagoda that is a copy of its own. Taking such a quest away on the way in wiped it,
    // and walking back out gave it fresh from the first step, so the player beat the Gate Key over and over. Such a
    // quest stays while the player is where one of its steps happens, and one got in an open zone stays wherever the
    // player goes, as in the real game.
    private static bool KeepsZoneQuestHere(Wizard wizard, string questName, IReadOnlyCollection<string> here) {
        if (wizard.HasQuestRegistryValue(questName, OPEN_ZONE_ENTRY)) {
            return true;
        }

        var template = QuestTemplateCollection.GetQuestByName(questName);

        return template?.m_goals?.Any(g => g is not null && !string.IsNullOrEmpty(g.m_destinationZone)
            && here.Contains((string) g.m_destinationZone, StringComparer.OrdinalIgnoreCase)) == true;
    }

    /// <summary>
    /// The encounters the zone names as its own (ZoneEncounters) whose first step is the zone itself: they start as the
    /// wizard comes in. One that starts at a volume starts there (VolumeComponent). Karamelle's dungeon encounters
    /// (KM-KCITY-ENC-001 in the Glockenspiel) and Nimbus' Training Grounds (EM-NIMB-ENC-001) never started. In an instance an encounter runs once
    /// per run; outside one, once.
    /// </summary>
    private void StartZoneEncounters(Wizard wizard) {
        var names = Imlight.CoreLib.Game.World.ZoneEncounters.Of(wizard?.Zone);
        if (names.Count == 0) {
            return;
        }

        var progress = QueryInstanceProgress();
        var inInstance = progress?.IsInstance == true;
        foreach (var name in names) {
            // Any quest the zone names counts, the encounters rebuilt from Wizard404 as plain quests too (Karamelle's).
            if (QuestTemplateCollection.GetQuestByName(name) is not { } template || wizard.HasQuest(template.m_questName)) {
                continue;
            }

            var starts = template.m_goals?.Where(g => template.m_startGoals?.Any(s => (string) s == (string) g.m_goalName) == true).ToList() ?? [];
            if (starts.Count == 0 || starts.Any(g => g is WaypointGoalTemplate w && !string.IsNullOrEmpty(w.m_proximityTag))) {
                continue;
            }

            var done = inInstance
                ? (progress.CompletedQuests ?? []).Any(q => string.Equals(q, template.m_questName, StringComparison.OrdinalIgnoreCase))
                : wizard.HasQuestRegistryValue(template.m_questName, QUEST_COMPLETED_ENTRY);
            if (done) {
                continue;
            }

            Logger.Information("Zone {0} names encounter {1} as its own; it starts as {2} comes in.",
                Logger.Args(wizard.Zone, template.m_questName, wizard.CharId));
            StartEncounter(wizard, template.m_questName);
        }
    }

    private void TryGrantDungeonQuests(Wizard wizard, bool reconcileWithInstance = false) {
        if (wizard is null) {
            return;
        }

        var progress = QueryInstanceProgress();
        var inInstance = progress?.IsInstance == true;
        var instanceZones = inInstance ? progress.Zones : null;
        // The quests as they are now, with the Manager's Quest Editor changes.
        var templates = DungeonQuestIndex.GetQuestsForZones(instanceZones ?? [wizard.Zone])
            .Select(t => QuestTemplateCollection.GetQuestByName(t.m_questName) ?? t)
            .ToList();
        if (templates.Count == 0) {
            return;
        }

        var completedQuests = (progress?.CompletedQuests ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var startedQuests = (progress?.StartedQuests ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var zoneQuestNames = templates.Select(t => (string)t.m_questName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool Eligible(QuestTemplate template) {
            if (QuestOptions.IsOff(template.m_questName)) {
                return false;
            }

            // An instance runs each quest once, whatever the player completed in earlier runs.
            var done = inInstance
                ? completedQuests.Contains(template.m_questName)
                : wizard.HasQuestRegistryValue(template.m_questName, QUEST_COMPLETED_ENTRY);
            if (done) {
                return false;
            }

            // A quest someone in the instance got goes to everyone in it, whatever they did before.
            if (inInstance && startedQuests.Contains(template.m_questName)) {
                return true;
            }

            if (template.m_requirements is null) {
                return true;
            }

            var context = new GenericRequirementContext(
                requirements: template.m_requirements,
                playerRef: null,
                playerObj: null,
                wizard: wizard) {
                InstanceZones = instanceZones,
                InstanceQuestCompleted = inInstance
                    ? name => zoneQuestNames.Contains(name)
                        ? completedQuests.Contains(name) || wizard.HasQuestRegistryValue(name, QUEST_COMPLETED_ENTRY)
                        : null
                    : null,
            };

            return RequirementDispatcher.EvaluateRequirements(template.m_requirements, context);
        }

        var remaining = templates.ToList();
        for (var pass = 0; remaining.Count > 0 && pass < remaining.Count + 2; pass++) {
            var granted = false;
            foreach (var template in remaining.ToList()) {
            var saved = wizard.QuestBehavior.CurrentQuestInstances.FirstOrDefault(q => q.QuestName == template.m_questName);
            if (saved is not null) {
                // The instance's progress wins over what the player saved for the quest.
                if (!(reconcileWithInstance && inInstance)) {
                    continue;
                }

                var savedGoals = saved.GoalProgress.Where(g => g.IsGoalCompleted()).Select(g => g.GoalName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var instanceGoals = progress.CompletedGoals.TryGetValue(template.m_questName, out var goals)
                    ? goals : [];
                if (Eligible(template) && savedGoals.SetEquals(instanceGoals)) {
                    continue;
                }

                // The player is ahead of the instance (a step done where the instance was not told, such as a room that had
                // closed): the player's progress is kept and told to the instance, so everyone moves on to it, never thrown
                // away (his log, 2026-11-15: Ultimus's Clanker win in Katzenstein's Lab was undone this way, and he could not
                // go on).
                // Only within this run: the instance started the quest and has steps of it done already (a copy saved from
                // an earlier run of the dungeon still gives way to the fresh instance, whose doors are shut again).
                if (Eligible(template) && startedQuests.Contains(template.m_questName) && instanceGoals.Length > 0
                    && savedGoals.IsSupersetOf(instanceGoals)) {
                    foreach (var goal in template.m_goals.Where(g => g is not null && savedGoals.Contains(g.m_goalName) && !instanceGoals.Contains(g.m_goalName))) {
                        Logger.Information("Instance quest sync: {0} is ahead on quest '{1}': step '{2}' is told to the instance.",
                            Logger.Args(wizard.CharId, template.m_questName, goal.m_goalName));
                        ClaimInstanceStep(InstanceQuestClaimKind.GoalComplete, template.m_questName, goal.m_goalName);
                    }

                    continue;
                }

                DropSavedDungeonQuest(wizard, saved);
            }

            if (!Eligible(template)) {
                continue;
            }

            var questInstance = new QuestInstance(template, wizard.CharId);
            if (!wizard.AddQuest(questInstance)) {
                continue;
            }

            if (!CachedQuestTemplates.Contains(template)) {
                CachedQuestTemplates.Add(template);
            }

            SendQuestStartingMessage(template, questInstance);
            remaining.Remove(template);
            granted = true;
            if (!inInstance) {
                MarkOpenZoneQuest(wizard, template.m_questName);
            }

            Logger.Information("Granted dungeon quest '{0}' to {1} in '{2}'.",
                Logger.Args(template.m_questName, wizard.CharId, wizard.Zone));

            // A player who joins an instance midway continues where it is.
            if (inInstance && progress.CompletedGoals.TryGetValue(template.m_questName, out var completedGoals)) {
                foreach (var goalName in completedGoals) {
                    var goalTemplate = template.m_goals.FirstOrDefault(g => g.m_goalName == goalName);
                    if (goalTemplate is not null && questInstance.IsGoalActive(goalName)) {
                        CompleteGoal(questInstance, goalTemplate, showCompletionDialogue: false,
                            completion: GoalCompletion.CatchUp);
                    }
                }
            }

            // Back into the same copy (a lost battle put him out, a relog, a Dungeon Recall): a counted step keeps how far
            // he got, as the copy keeps the things already used (bots' relogs reset Katzenstein's Lab crates to 0 of 3
            // while the crates stayed used, 2026-11-20). A fresh copy has no counts, so it starts over as before.
            if (inInstance) {
                RestoreInstanceGoalCounts(wizard, questInstance, template, progress.GoalCounts);
            }
        }
            if (!granted) {
                break;
            }
        }
    }

    // A counted step of a dungeon quest moved on: the copy keeps the count for this player (see RestoreInstanceGoalCounts).
    private void NoteInstanceGoalCount(Wizard wizard, QuestInstance qInstance, string goalName) {
        if (wizard is null || qInstance is null || string.IsNullOrEmpty(goalName) || !DungeonQuestIndex.IsDungeonQuest(qInstance.QuestName)) {
            return;
        }

        var goal = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goalName);
        if (goal is null || goal.CurrentProgress <= 0 || goal.CurrentProgress == int.MaxValue) {
            return;
        }

        SessionActor.GetZoneActor()?.Tell(new ZONE_102_PROTOCOL.MSG_NOTEINSTANCEGOALCOUNT {
            CharId = wizard.CharId, QuestName = qInstance.QuestName, GoalName = goalName, Count = goal.CurrentProgress,
        });
    }

    private void RestoreInstanceGoalCounts(Wizard wizard, QuestInstance qInstance, QuestTemplate template, Dictionary<string, int> counts) {
        if (counts is null || counts.Count == 0) {
            return;
        }

        foreach (var goalTemplate in template.m_goals.Where(g => g is not null)) {
            if (!counts.TryGetValue($"{wizard.CharId}|{template.m_questName}|{goalTemplate.m_goalName}", out var count) || count <= 0
                || !qInstance.IsGoalActive(goalTemplate.m_goalName)) {
                continue;
            }

            var goal = qInstance.GoalProgress.FirstOrDefault(g => g.GoalName == goalTemplate.m_goalName);
            if (goal is null || goal.CurrentProgress == int.MaxValue) {
                continue;
            }

            var max = QuestMadlibs.GetGoalTotal(goalTemplate);
            var target = max > 0 ? Math.Min(count, max) : count;
            var had = Math.Max(0, goal.CurrentProgress);
            for (var i = had; i < target; i++) {
                wizard.IncrementQuestGoal(qInstance.QuestName, goalTemplate.m_goalName);
            }

            if (goal.CurrentProgress <= had) {
                continue;
            }

            Logger.Information("Instance quest sync: {0} is back in the same copy: quest '{1}' goal '{2}' keeps its count, {3}/{4}.",
                Logger.Args(wizard.CharId, qInstance.QuestName, goalTemplate.m_goalName, goal.CurrentProgress, max));
            if (max > 0 && goal.CurrentProgress >= max) {
                CompleteGoal(qInstance, goalTemplate, showCompletionDialogue: false, completion: GoalCompletion.CatchUp);
            }
            else {
                SendGoalMessage(goalTemplate, qInstance, 2);
            }
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_INSTANCEQUESTSCHANGED))]
    private void ReceiveInstanceQuestsChanged(ZONE_102_PROTOCOL.MSG_INSTANCEQUESTSCHANGED message)
        => SyncWithInstance(GetActiveWizard());

    // Brings the player to the instance's dungeon quests as they are now: quests someone got are given, steps someone
    // did are done, and quests the instance finished are finished, so everyone inside is on the same step at all
    // times. Players in another room of the dungeon are brought along too.
    private void SyncWithInstance(Wizard wizard) {
        if (wizard?.QuestBehavior is null) {
            return;
        }

        var progress = QueryInstanceProgress();
        if (progress?.IsInstance != true) {
            return;
        }

        TryGrantDungeonQuests(wizard);

        var zoneQuests = DungeonQuestIndex.GetQuestsForZones(progress.Zones)
            .Select(t => (string) t.m_questName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var finished = (progress.CompletedQuests ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var questName in wizard.QuestBehavior.CurrentQuestInstances
                     .Where(q => q is not null && zoneQuests.Contains(q.QuestName))
                     .Select(q => q.QuestName).Distinct().ToList()) {
            var qInstance = HeldQuest(wizard, questName);
            // A step waiting on its dialog to close finishes then and tells the others itself.
            if (qInstance is null || _pendingGoalCompletions.Any(p => p.QuestId == qInstance.ID)) {
                continue;
            }

            var template = CachedQuestTemplates.FirstOrDefault(q => q.m_questName == questName)
                ?? QuestTemplateCollection.GetQuestByName(questName);
            if (template?.m_goals is null) {
                continue;
            }

            if (!CachedQuestTemplates.Contains(template)) {
                CachedQuestTemplates.Add(template);
            }

            var doneGoals = progress.CompletedGoals.TryGetValue(questName, out var goals)
                ? goals.ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];

            // Steps the instance did that are still open for this player, in quest order, until none is left.
            for (var guard = 0; guard < 64; guard++) {
                qInstance = HeldQuest(wizard, questName);
                var next = qInstance is null ? null : template.m_goals.FirstOrDefault(g => g is not null
                    && doneGoals.Contains(g.m_goalName) && qInstance.IsGoalActive(g.m_goalName));
                if (next is null) {
                    break;
                }

                Logger.Information("Instance quest sync: {0} catches up on quest '{1}' step '{2}'.",
                    Logger.Args(wizard.CharId, questName, next.m_goalName));
                CompleteGoal(qInstance, next, showCompletionDialogue: false, completion: GoalCompletion.Shared);
            }

            // The instance finished the quest: so does this player, whatever step they were on.
            qInstance = HeldQuest(wizard, questName);
            if (qInstance is not null && finished.Contains(questName)) {
                Logger.Information("Instance quest sync: {0} finishes quest '{1}' with the instance.",
                    Logger.Args(wizard.CharId, questName));
                CompleteQuest(qInstance);
            }
        }
    }

    private static QuestInstance HeldQuest(Wizard wizard, string questName)
        => wizard.QuestBehavior.CurrentQuestInstances.FirstOrDefault(q => q is not null && q.QuestName == questName);

    private void DropSavedDungeonQuest(Wizard wizard, QuestInstance saved) {
        wizard.QuestBehavior.RemoveAllQuestRegistryEntries(saved.QuestName, keepComplete: true);
        if (!RemoveQuestEverywhere(wizard, saved.QuestName)) {
            return;
        }

        Logger.Information("Replaced saved dungeon quest '{0}' of {1} with the instance's progress.",
            Logger.Args(saved.QuestName, wizard.CharId));
    }

    // Removes the quest and tells the client about every copy of it the player holds.
    private bool RemoveQuestEverywhere(Wizard wizard, string questName) {
        var questIds = wizard.QuestBehavior.CurrentQuestInstances
            .Where(q => q is not null && q.QuestName == questName)
            .Select(q => q.ID)
            .ToList();
        if (!wizard.RemoveQuest(questName)) {
            return false;
        }

        foreach (var questId in questIds) {
            SendRemoveQuest(questId);
        }

        return true;
    }

    private bool IsZoneDungeonQuest(Wizard wizard, string questName)
        => DungeonQuestIndex.GetQuestsForZones(GetInstanceZones(wizard))
            .Any(t => string.Equals(t.m_questName, questName, StringComparison.OrdinalIgnoreCase));

    // Quest XP shrinks with the player's completions of a dungeon quest: full, half, then none.
    private float GetRunXpScale(Wizard wizard, string questName) {
        if (!IsZoneDungeonQuest(wizard, questName)) {
            return 1f;
        }

        return wizard.GetQuestRegistryValue(questName, QUEST_COMPLETED_ENTRY) switch {
            0 => FIRST_RUN_XP_SCALE,
            1 => SECOND_RUN_XP_SCALE,
            _ => LATER_RUN_XP_SCALE,
        };
    }

    // True when the step is the instance's first or the quest is not shared; the world effects of a step run once.
    private bool ClaimInstanceStep(InstanceQuestClaimKind kind, string questName, string goalName) {
        var zoneActor = SessionActor.GetZoneActor();
        if (zoneActor is null || !IsZoneDungeonQuest(GetActiveWizard(), questName)) {
            return true;
        }

        try {
            return zoneActor.Ask<ZONE_102_PROTOCOL.MSG_CLAIMINSTANCEQUESTRSP>(
                new ZONE_102_PROTOCOL.MSG_CLAIMINSTANCEQUEST {
                    Kind = kind,
                    QuestName = questName,
                    GoalName = goalName,
                    Origin = SessionActor.ActorRef,
                }, INSTANCE_QUERY_TIMEOUT).Result.First;
        }
        catch (Exception ex) {
            Logger.Error("Instance quest claim for '{0}' failed: {1}", Logger.Args(questName, ex.Message));

            return true;
        }
    }

    // The zones whose dungeon quests apply to the player: the container's zones in an instance, else the zone itself.
    private IReadOnlyCollection<string> GetInstanceZones(Wizard wizard) {
        var progress = QueryInstanceProgress();

        return progress?.IsInstance == true ? progress.Zones : [wizard.Zone];
    }

    private ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTSRSP QueryInstanceProgress() {
        var zoneActor = SessionActor.GetZoneActor();
        if (zoneActor is null) {
            return null;
        }

        try {
            return zoneActor.Ask<ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTSRSP>(
                new ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTS(), INSTANCE_QUERY_TIMEOUT).Result;
        }
        catch (Exception ex) {
            Logger.Error("Instance quest query failed: {0}", Logger.Args(ex.Message));

            return null;
        }
    }

}
