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
 * INTERACT QUEST OFFER COMPONENT
 * ========================================================================
 * 
 * PURPOSE:
 * Manages quest offer interactions for NPCs that can give quests to players.
 * Shows the bright yellow '!' wizbang when a player can accept a new quest.
 * 
 * USAGE EXAMPLE:
 * Automatically attached to NPCs that give quests based on quest dialog configuration.
 * 
 * NOTE:
 * Only attaches to NPCs that have "Prep" dialogs in quest templates.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/22/2025
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Madlibs;
using Imlight.CoreLib.Game.Quests;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal class PlayerQuestOfferState {
    public bool HasAvailableQuest => AvailableQuests.Count > 0;
    public QuestTemplate AvailableQuest => HasAvailableQuest ? AvailableQuests[0] : null;
    public List<QuestTemplate> AvailableQuests { get; } = [];
    public DateTime LastUpdated { get; set; }
}

internal sealed class InteractQuestOfferComponent(ZoneEntity entity)
    : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory {

    // The menu icon of a quest to start: the yellow ! (the client's "Start" key, GUI/QuestButtons/Art_Quest_Start.dds).
    private const string PREP_NPC_ICON = "Start";
    private const double WIZBANG_UPDATE_INTERVAL_SECONDS = 1.0;

    public string ServiceName => "QuestOfferService";
    public string NpcIcon => "";
    public string NpcNameKey => null;
    public string NpcTextKey => null;
    public string StateName => "";
    public string InteractWizBang => "";
    public string DisplayKey => "";

    private WizBangs _wizBang = WizBangs.None;
    public WizBangs WizBang {
        get => _wizBang;
        private set {
            _wizBang = value;
        }
    }

    private readonly List<QuestTemplate> _givesQuests = [];
    private readonly Dictionary<ulong, DateTime> _lastWizBangUpdate = [];
    private readonly Dictionary<ulong, PlayerQuestOfferState> _cachedPlayerStates = [];

    public static bool ShouldAttachToEntity(CoreTemplate template) {
        if (template is not GameObjectTemplate goTemplate ||
            !template.m_behaviors.Any(x => x is NPCBehaviorTemplate) ||
            template.m_behaviors.Any(x => x is DuelistBehaviorTemplate)) {

            return false;
        }

        // An NPC who gives a quest (the Prep line's persona's NPC, not its actor template ID: Pesky Pirates). Every NPC
        // a quest step talks to gets the service too, so the Manager's Quest Editor can make any of them a giver live.
        return GiverTemplates().Contains(goTemplate.m_templateID)
            || InteractPersonaGoalComponent.ShouldAttachToEntity(template)
            || QuestOptions.NamesNpc(goTemplate.m_templateID);
    }

    // A class, not a value tuple: zones read it on threads of their own, so it must never be half written.
    private static Tuple<int, HashSet<ulong>> s_givers = Tuple.Create(-1, new HashSet<ulong>());
    private static readonly object s_giversLock = new();

    // The giver of every quest, worked out once for each set of quest changes (it was once for every NPC of every zone).
    private static HashSet<ulong> GiverTemplates() {
        var known = s_givers;
        if (known.Item1 == QuestOptions.Version) {
            return known.Item2;
        }

        // One thread works it out; the rest wait for that one instead of each working it out at once.
        lock (s_giversLock) {
            known = s_givers;
            var version = QuestOptions.Version;
            if (known.Item1 == version) {
                return known.Item2;
            }

            var givers = SpiralDB.QuestTemplates
                .Where(x => x?.m_dialogList is ActorDialogList)
                .Select(QuestMadlibs.GiverTemplateOf)
                .Where(id => id != 0)
                .ToHashSet();
            s_givers = Tuple.Create(version, givers);

            return givers;
        }
    }

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard wizard) {
        if (wizard is null) {
            yield break;
        }

        // Persona goals take priority over quest offers: offer nothing until the goal is done.
        if (InteractPersonaGoalComponent.HasPendingGoalFor(Entity, wizard)) {
            yield break;
        }

        // Always fresh: the quest a goal just finished unlocks must be offered at once (Firecat Alley).
        var state = GetOrUpdatePlayerState(wizard, forceUpdate: true);

        // The memento wizbang tick reads this property; refresh it from live state.
        WizBang = state.HasAvailableQuest ? WizBangs.StartQuest : WizBangs.None;

        // One option per quest the wizard can take, so an NPC with several lets the player pick.
        foreach (var quest in state.AvailableQuests) {
            yield return new PrepEntry {
                m_displayKey = quest.m_questTitle,
                m_iconKey = PREP_NPC_ICON,
                m_serviceName = ServiceName,
            };
        }
    }

    public override void OnStart() => CacheGivenQuests();

    private int _givesVersion = -1;

    // The quests this NPC gives, cached at start and again after the Manager changed quests.
    private void CacheGivenQuests() {
        _givesVersion = QuestOptions.Version;
        _givesQuests.Clear();
        foreach (var questTemplate in QuestTemplateCollection.GetAllQuests()) {
            if (questTemplate?.m_dialogList is not ActorDialogList && QuestOptions.GiverOf(questTemplate?.m_questName) == 0) {
                continue;
            }

            var templateId = QuestMadlibs.GiverTemplateOf(questTemplate);

            if (templateId == entity.ActiveGameObject.m_templateID
                || IsSameCharacterHandIn(questTemplate, templateId, entity.ActiveGameObject.m_templateID)) {
                _givesQuests.Add(questTemplate);
            }
        }

        _givesQuests.Sort((a, b) => string.Compare(a.m_questTitle, b.m_questTitle, StringComparison.Ordinal));
        _cachedPlayerStates.Clear();
    }

    /// <summary>
    /// Whether this NPC is another copy of the quest's giver (same name) that a quest this one needs is handed in to. One
    /// character often has several templates: Alwyn WoodWard takes Planning the Attack in Last Wood (KR-LastWood-NPC31),
    /// while the data names his Foothold copy (KR-LastWood-NPC02) as the giver of First Through the Breach, so he took the
    /// quest in and offered nothing (2026-11-26). The one handed in to now offers the next quest too, as live.
    /// </summary>
    private static bool IsSameCharacterHandIn(QuestTemplate quest, ulong giverId, ulong npcId) {
        if (giverId == 0 || npcId == 0 || quest?.m_requirements is null
            || Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate(giverId) is not GameObjectTemplate giver
            || Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate(npcId) is not GameObjectTemplate npc) {
            return false;
        }

        var giverName = EnglishName(giver.m_displayName);
        if (string.IsNullOrEmpty(giverName) || !string.Equals(giverName, EnglishName(npc.m_displayName), StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        return Imlight.CoreLib.Game.Tools.QuestGuide.NeededQuests(quest.m_requirements)
            .Select(QuestTemplateCollection.GetQuestByName)
            .Any(needed => needed?.m_goals?.Any(goal => goal is PersonaGoalTemplate persona
                && QuestMadlibs.SpeakerTemplateOf(persona.m_personaName, 0) == npcId) == true);
    }

    private static string EnglishName(string key)
        => string.IsNullOrEmpty(key) ? "" : Imlight.CoreLib.Shared.Resources.Locale.GetEnglishName(key) is { Length: > 0 } name ? name : key;

    public override void OnPlayerJoin(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (_givesVersion != QuestOptions.Version) {
            CacheGivenQuests();
        }

        if (_givesQuests.Count <= 0) {
            WizBang = WizBangs.None;

            return;
        }

        var state = GetOrUpdatePlayerState(playerWizard, forceUpdate: true);
        WizBang = state.HasAvailableQuest ? WizBangs.StartQuest : WizBangs.None;
    }

    public override void OnPlayerMove(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (_givesVersion != QuestOptions.Version) {
            CacheGivenQuests();
        }

        if (playerWizard is null || _givesQuests.Count <= 0) {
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
        WizBang = state.HasAvailableQuest ? WizBangs.StartQuest : WizBangs.None;
    }

    /// <summary>
    /// Set by the service memento just before <see cref="OnServiceInteraction"/> when the offer follows straight on
    /// from the quest just finished (the server asked the game to talk again, Reinteract 2).
    /// </summary>
    internal bool NextOfferChained { get; set; }

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        var chained = NextOfferChained;
        NextOfferChained = false;

        // The index is this service's own option: the quest at that place in the list it showed.
        var state = GetOrUpdatePlayerState(playerCharacter, forceUpdate: true);
        if (state.HasAvailableQuest) {
            var quests = state.AvailableQuests;
            HandleQuestOffer(playerActor, quests[(int) Math.Min(serviceOptionIndex, (uint) quests.Count - 1)], playerCharacter, chained);

            return;
        }

        Entity.GetComponentOfType<InteractServiceMementoComponent>()?.EndTalk(playerActor, "no quest to offer");
    }

    /// <summary>True when this NPC has a quest the wizard can take right now.</summary>
    internal bool HasOfferFor(Wizard wizard)
        => wizard is not null && GetServiceOptions(wizard).Any();

    /// <summary>For the log: each quest this NPC gives and why it is not offered to the wizard now.</summary>
    internal string WhyNoOffer(Wizard wizard) {
        if (wizard is null) {
            return "no wizard";
        }

        if (_givesVersion != QuestOptions.Version) {
            CacheGivenQuests();
        }

        if (InteractPersonaGoalComponent.HasPendingGoalFor(Entity, wizard)) {
            return "a talk step with this NPC is still open";
        }

        if (_givesQuests.Count == 0) {
            return "gives no quests";
        }

        return string.Join("; ", _givesQuests.Take(8).Select(quest => {
            string name = quest.m_questName;
            if (QuestOptions.IsOff(name)) return $"{name}: turned off";
            if (wizard.HasQuest(name)) return $"{name}: already has it";
            if (wizard.HasCompletedQuest(name) && !QuestOptions.IsRepeatable(name)) return $"{name}: done";
            var met = quest.m_requirements == null || RequirementDispatcher.EvaluateRequirements(quest.m_requirements,
                new QuestRequirementContext(quest.m_requirements, null, null, wizard, name));
            return met ? $"{name}: offerable" : $"{name}: needs {Imlight.CoreLib.Game.Sigils.SigilRequirements.Describe(quest.m_requirements)}";
        }));
    }

    private PlayerQuestOfferState GetOrUpdatePlayerState(Wizard wizard, bool forceUpdate = false) {
        if (_givesVersion != QuestOptions.Version) {
            CacheGivenQuests();
        }

        var playerId = wizard.CharId;
        var now = DateTime.UtcNow;

        if (!forceUpdate && _cachedPlayerStates.TryGetValue(playerId, out var cachedState)) {
            if ((now - cachedState.LastUpdated).TotalSeconds < WIZBANG_UPDATE_INTERVAL_SECONDS) {
                return cachedState;
            }
        }

        var state = new PlayerQuestOfferState { LastUpdated = now };

        // Check if player has any available quests from this NPC.
        foreach (var quest in _givesQuests) {
            // A dungeon quest is granted by the instance on entry, never offered by an NPC.
            if (DungeonQuestIndex.IsDungeonQuest(quest.m_questName)) {
                continue;
            }

            // Turned off or skipped in the Manager's Quest Editor.
            if (QuestOptions.IsOff(quest.m_questName)) {
                continue;
            }

            // Switched off for this NPC on the Manager's NPCs page.
            if (Imlight.CoreLib.Game.World.NpcChanges.For(entity.ActiveGameObject.m_templateID.MParts.TemplateId) is { } npcChange && !npcChange.OffersQuest(quest.m_questName)) {
                continue;
            }

            var hasQuest = wizard.HasQuest(quest.m_questName);
            var hasCompleted = wizard.HasCompletedQuest(quest.m_questName) && !QuestOptions.IsRepeatable(quest.m_questName);

            // Only show quest offer if player doesn't have it and hasn't completed it.
            if (hasQuest || hasCompleted) {
                continue;
            }

            var requirementsMet = quest.m_requirements == null || RequirementDispatcher.EvaluateRequirements(
                requirements: quest.m_requirements,
                context: new QuestRequirementContext(quest.m_requirements, null, null, wizard, quest.m_questName));

            if (requirementsMet) {
                state.AvailableQuests.Add(quest);
            }
        }

        // The story first: right after a quest ends the NPC offers the first quest it has, and that was the first by title.
        // Ambrose offered a Commons side quest (WC-COMMONS-SIDE-004) after WC-midMR-MAIN-001 instead of the next main
        // quest, so the story looked stuck (2026-11-28). Main quests come before side, daily and weekly ones; among them the
        // ones that follow on from a quest the wizard finished; then by title.
        if (state.AvailableQuests.Count > 1) {
            // Before all: the quest that needs the one the wizard finished last. Ione Virga offered a spell quest
            // (AR-POL-SPEL-001-Storm) instead of AR-midMR-MAIN-001, which needs the quest just handed in to her.
            s_lastCompleted.TryGetValue(wizard.CharId, out var justDone);
            var ordered = state.AvailableQuests
                .OrderBy(q => Needs(q, justDone) ? 0 : 1)
                .ThenBy(q => IsSideQuest(q.m_questName) ? 1 : 0)
                .ThenBy(q => FollowsOnFromDone(q, wizard) ? 0 : 1)
                .ThenBy(q => (string) q.m_questTitle, StringComparer.Ordinal)
                .ToList();
            state.AvailableQuests.Clear();
            state.AvailableQuests.AddRange(ordered);
        }

        _cachedPlayerStates[playerId] = state;

        return state;
    }

    // Each wizard's most recently completed quest (QuestService notes it).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, string> s_lastCompleted = new();

    internal static void NoteCompleted(ulong charId, string questName) {
        if (!string.IsNullOrEmpty(questName)) {
            s_lastCompleted[charId] = questName;
        }
    }

    private static bool Needs(QuestTemplate quest, string done) {
        if (string.IsNullOrEmpty(done) || quest?.m_requirements is null) {
            return false;
        }

        try {
            return Imlight.CoreLib.Game.Tools.QuestGuide.NeededQuests(quest.m_requirements)
                .Any(q => string.Equals(q, done, StringComparison.OrdinalIgnoreCase));
        }
        catch {
            return false;
        }
    }

    // Side, daily, weekly, event, spell, pet, crafting and badge quests, by the words in their codes
    // ("WC-COMMONS-SIDE-004", "AR-POL-SPEL-001-Storm", "DM-SPELL-BALANCE-180").
    private static bool IsSideQuest(string code)
        => !string.IsNullOrEmpty(code)
           && System.Text.RegularExpressions.Regex.IsMatch(code, "SIDE|DAILY|WEEKLY|BONUS|FACT|EVENT|-W404-|SPEL|CRAFT|-PET|BADGE",
               System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // Whether the quest needs a quest the wizard has finished: it is the next one of a chain.
    private static bool FollowsOnFromDone(QuestTemplate quest, Wizard wizard) {
        try {
            return quest.m_requirements is not null
                && Imlight.CoreLib.Game.Tools.QuestGuide.NeededQuests(quest.m_requirements).Any(wizard.HasCompletedQuest);
        }
        catch {
            return false;
        }
    }

    private void HandleQuestOffer(IActorRef playerActor, QuestTemplate quest, Wizard playerCharacter, bool chained) {
        SendInteractAvailableQuest(playerActor, quest);
        ShowQuestInfoDialog(playerActor, quest);
        SendQuestOfferDialog(playerActor, quest, playerCharacter);
        SendQuestOfferCacheOption(playerActor, quest,
            chained ? Entity.GetComponentOfType<InteractServiceMementoComponent>()?.ActorRef : null);
    }

    private void ShowQuestInfoDialog(IActorRef playerActor, QuestTemplate quest) {
        var dialogList = quest.m_dialogList as ActorDialogList;
        var prepDialogList = dialogList?.m_dialogs.FirstOrDefault(de => de.m_dialogTag == "Prep");

        if (prepDialogList == null) {
            Logger.Error("Quest {0} has no 'Prep' dialog entry.",
                Logger.Args(quest.m_questName));

            return;
        }

        SendActorDialog(playerActor, prepDialogList, "QuestInfo");
    }

    private void SendActorDialog(IActorRef playerActor, ActorDialog dialogEntry, string completionType, ulong questId = 0, ulong goalId = 0) {
        QuestMadlibs.NameDialogSpeakers(dialogEntry);
        var serializer = new ObjectSerializer(Versionable: false);
        if (!serializer.Serialize(dialogEntry, 16, out var serializedData)) {
            Logger.Error("Failed to serialize '{0}' dialog.",
                Logger.Args(completionType));

            return;
        }

        var dialogMsg = new WIZARD_12_PROTOCOL.MSG_ACTORDIALOG {
            MobileID = questId > 0 ? new GID(Entity.ActiveGameObject.m_nMobileID) : Entity.ActiveGameObject.m_nMobileID,
            QuestID = questId,
            GoalID = goalId,
            CompletionType = completionType,
            ActorDialog = serializedData,
            Persona = "",
            PersonaName = "",
            PersonaIcon = "",
        };

        playerActor.Tell(dialogMsg);
    }

    private void SendQuestOfferDialog(IActorRef playerActor, QuestTemplate quest, Wizard playerCharacter) {
        var startingGoals = quest.m_goals
            .Where(g => quest.m_startGoals.Contains(g.m_goalName))
            .ToList();

        var startingGoalCompilation = new GoalCompilation {
            m_goals = [.. startingGoals.Select(goal => new GoalEntryFull {
                m_personaName = "",
                m_goalType = (int) goal.m_goalType,
                m_goalCount = 0,
                m_goalTotal = goal.m_tallyCounter?.m_count ?? 0,
                m_useTally = goal.m_tallyCounter is not null,
                m_tallyText = goal.m_tallyCounter?.m_descriptor ?? string.Empty,
                m_tallyText2 = goal.m_tallyCounter?.m_descriptor2 ?? string.Empty,
                m_goalTitle = goal.m_goalTitle,
                m_goalLocation = goal.m_locationName,
                m_goalDestinationZone = goal.m_destinationZone,
                m_goalImage1 = goal.m_displayImage1,
                m_goalImage2 = goal.m_displayImage2,
                m_goalNameID = QuestArrowGoals.GetGoalNameId(quest, goal),
                m_goalMadlibs = QuestMadlibs.GetAppropriateMadlibBlockForGoal(goal, null)
            })]
        };

        var serializer = new ObjectSerializer(Versionable: false);
        if (!serializer.Serialize(startingGoalCompilation, 1, out var serializedGoals)) {
            Logger.Error("Failed to serialize starting goals for quest {0}.",
                Logger.Args(quest.m_questName));

            return;
        }

        var rewards = GetQuestRewardsFromTemplate(quest, null, playerActor, playerCharacter);
        if (!serializer.Serialize(rewards, 1, out var serializedRewards)) {
            Logger.Error("Failed to serialize rewards for quest {0}.",
                Logger.Args(quest.m_questName));

            return;
        }

        var questOfferMsg = new QUEST_MESSAGES_52_PROTOCOL.MSG_QUESTOFFER {
            MobileID = Entity.ActiveGameObject.m_nMobileID,
            QuestName = quest.m_questName,
            QuestTitle = quest.m_questTitle,
            QuestInfo = "",
            Level = quest.m_questLevel,
            Rewards = serializedRewards,
            GoalData = serializedGoals,
            Mainline = (byte) (quest.m_mainline ? 1 : 0),
        };

        playerActor.Tell(questOfferMsg);
    }

    private static void SendQuestOfferCacheOption(IActorRef playerActor, QuestTemplate quest, IActorRef chainedTalkNpc) {
        var cacheMsg = new CHARACTER_103_PROTOCOL.MSG_SENDQUESTOFFERCACHEOPTION {
            Quest = quest,
            ChainedTalkNpc = chainedTalkNpc,
        };

        playerActor.Tell(cacheMsg);
    }

    private static LootInfoList GetQuestRewardsFromTemplate(QuestTemplate qTemplate,
                                                            CoreObject playerObj,
                                                            IActorRef playerActor,
                                                            Wizard playerWizard) {
        if (qTemplate?.m_endResults is null || qTemplate.m_endResults.m_results is null) {
            return new LootInfoList();
        }

        var dropTableResults = qTemplate.m_endResults
            .m_results
            .Where(x => x is ResDropTable);

        var dropTableNames = dropTableResults
            .Select(x => (x as ResDropTable).m_tableName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct()
            .ToArray();

        var rollResult = DropTableRoller.Roll(dropTableNames, playerActor, playerObj, playerWizard);
        var convertedResults = DropTableConverter.ToLootInfoList(rollResult);

        // Spell rewards live in the results, not the drop tables; surface the wizard's own school spell.
        convertedResults.m_loot ??= [];
        QuestService.AppendSpellRewards(convertedResults.m_loot, qTemplate, playerWizard);

        return convertedResults;
    }

    private void SendInteractAvailableQuest(IActorRef playerActor, QuestTemplate quest) {
        var msg = new WIZARD_12_PROTOCOL.MSG_INTERACTAVAILABLEQUEST {
            MobileID = Entity.ActiveGameObject.m_nMobileID,
            QuestName = quest.m_questName
        };

        playerActor.Tell(msg);
    }

}