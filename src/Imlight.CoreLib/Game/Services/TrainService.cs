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
 * TRAIN SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages player spell training mechanics, including spell learning 
 * and training point management.
 * 
 * USAGE EXAMPLE:
 * Internal service handling spell training interactions within 
 * the game server session.
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Joji
 * Version: KALI 1.0
 * Last Updated: 10/14/2026
 */

using Akka.Actor;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.Common;
using Imlight.CoreLib.Game.Badges;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Gardening;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Randomization;
using Imlight.CoreLib.WizardData.Models.Player;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.Game.Services;

internal class TrainService(SessionActor sessionActor) : MessageService(sessionActor) {
    
    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new TrainService(parentActor));

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_TRAIN))]
    private void ReceiveTrain(WIZARD_12_PROTOCOL.MSG_TRAIN message) {
        // Query the zone for the NPC by the ID
        var msg = new ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY() {
            GlobalID = message.MobileID
        };
        var response = AskOtherService<ZONE_102_PROTOCOL.MSG_QUERYZONEENTITYRSP>(msg);
        if (response is null || response.ZoneObject is null) {
            var wizardName = GetActiveWizard().PlayerNameBehavior.GetWizardName();
            Logger.Error("{0} searched for training NPC {1} (mobile ID), but it was not found within the zone.",
                Logger.Args(wizardName, message.MobileID));

            return;
        }

        // Ensure that the interacted object has a TrainerComponent.
        var trainerComponent = response.ZoneObject.GetComponentOfType<InteractTrainerComponent>();
        if (trainerComponent is null) {
            Logger.Error("NPC {0} does not have a TrainerComponent.", Logger.Args(response.ZoneObject.ActiveGameObject.m_debugName));

            return;
        }

        // We don't need to inform the TrainerComponent of our interaction, as the client
        // doesn't even send an interaction message upon training.
        var wizard = GetActiveWizard();

        // Ensure that the training index is within the bounds of the spell inventory.
        if (message.TrainingIndex < 0 || message.TrainingIndex >= trainerComponent.SpellInventory.Count) {
            Logger.Error("Wizard {0} attempted to train spell at index {1}, but it is out of bounds.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), message.TrainingIndex));

            return;
        }

        var spellEntry = trainerComponent.SpellInventory[message.TrainingIndex];

        // [Trainers] VanillaTrainers: the real game's rules, and no randomizer swaps or Imlight training settings.
        if (trainerComponent.IsVanilla) {
            TrainVanilla(wizard, trainerComponent, message.TrainingIndex, (uint) spellEntry.TemplateID, response.ZoneObject);

            return;
        }

        // In randomizer mode the trainer offered this wizard's swapped spell; teach that one.
        var spellId = trainerComponent.TeachesAsListed
            ? (uint) spellEntry.TemplateID
            : Randomizer.MapSpell(wizard, (uint) spellEntry.TemplateID);
        var spellTemplate = (SpellTemplate) CoreObjectFactory.GetCoreTemplate(spellId);

        if (BadgeGate.Blocks(spellTemplate?.m_purchaseRequirements, spellEntry.TemplateID, SessionActor.ActorRef, GetActiveGameObject(), wizard, SessionActor.GetZoneActor())) {
            Logger.Warning("Wizard {0} attempted to train spell {1} without the badge it requires.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellEntry.TemplateID));

            return;
        }

        // Determine if the wizard has enough training points to learn the spell.
        // Wizards that are of the same magic school as the spell they are training have a cost of 0.
        var spellCost = trainerComponent.CostFor(wizard, spellTemplate);
        if (trainerComponent.IsCustom) {
            Logger.Information("Custom trainer: {0} trains spell {1} (index {2}) for {3} of their {4} training points.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellId, message.TrainingIndex, spellCost, wizard.MagicSchoolBehavior.TrainingPoints));
        }

        // A garden trainer sells for gold, from the gardening rank the spell needs.
        var gold = 0;
        var gardenRank = trainerComponent.GardenRankFor(message.TrainingIndex, spellId);
        if (gardenRank is { } needed) {
            gold = GardenLessons.PriceOf(spellTemplate);
            var rank = GardenLessons.RankOf(wizard);
            if (rank < needed || wizard.GameStats.m_currentGold < gold) {
                Logger.Warning("Wizard {0} tried to buy garden spell {1} ({2} gold, rank {3}) with {4} gold at rank {5}.",
                    Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellId, gold, needed, wizard.GameStats.m_currentGold, rank));
                SendToSocket(new WIZARD_12_PROTOCOL.MSG_SPELLTRAINCOMPLETE { SpellID = spellId, DisplayText = "WizTraining_00000040", Success = 0 });

                return;
            }
        }

        if (wizard.MagicSchoolBehavior.TrainingPoints < spellCost) {
            Logger.Error("Wizard {0} attempted to train spell {1} but does not have enough training points.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellId));

            return;
        }

        var spell = SpellFactory.GetSpell(spellId);
        var spellLearnedSuccess = wizard.LearnSpell(spell);
        if (!spellLearnedSuccess) {
            Logger.Error("Wizard {0} attempted to train spell {1} but failed to learn it.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellId));

            return;
        }

        var addSpellMsg = new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK() {
            SpellID = (int) spellId
        };
        SendToSocket(addSpellMsg);

        if (gold > 0) {
            LootGranter.UpdateWizardGold(SessionActor.ActorRef, wizard, -gold);
            Logger.Information("Gardening: {0} bought garden spell {1} for {2} gold.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellId, gold));
        }

        // A garden spell costs no training points, so a training point reset leaves it alone.
        if (gardenRank is null) {
            TrainingReset.Record(wizard, spellId, spellCost);
        }

        var newTrainingPoints = wizard.MagicSchoolBehavior.TrainingPoints - spellCost;
        wizard.UpdateTrainingPoints(newTrainingPoints);

        var updateTrainingMsg = new WIZARD_12_PROTOCOL.MSG_UPDATETRAINING() {
            TrainingPoints = newTrainingPoints
        };
        SendToSocket(updateTrainingMsg);

        var trainCompleteMsg = new WIZARD_12_PROTOCOL.MSG_SPELLTRAINCOMPLETE() {
            SpellID = spellId,
            DisplayText = "WizTraining_00000040",
            Success = 1
        };
        SendToSocket(trainCompleteMsg);
        OfferTrainerAgain(response.ZoneObject);
    }

    // The game closes the training window once a spell is learned and drops the trainer's Press X. The trainer offers
    // itself again, so more spells can be trained without walking away and back.
    private void OfferTrainerAgain(ZoneEntity trainer)
        => trainer?.GetComponentOfType<InteractServiceMementoComponent>()?.ActorRef.Tell(
            new ZONE_102_PROTOCOL.MSG_REFRESHSERVICEOPTIONS { PlayerActor = SessionActor.ActorRef });


    private void TrainVanilla(Wizard wizard, InteractTrainerComponent trainer, int index, uint spellId, ZoneEntity trainerEntity) {
        var wizardName = wizard.PlayerNameBehavior.GetWizardName();
        if (CoreObjectFactory.GetCoreTemplate(spellId) is not SpellTemplate spellTemplate || wizard.SpellbookBehavior.HasSpell(spellId)) {
            Logger.Warning("Vanilla trainers: {0} tried to train spell {1}, which is not a spell or is known already.", Logger.Args(wizardName, spellId));

            return;
        }

        var verdict = trainer.JudgeVanilla(wizard, index, spellTemplate);
        if (!verdict.CanTrain) {
            Logger.Warning("Vanilla trainers: {0} can't train {1} yet: {2}.", Logger.Args(wizardName, (string) spellTemplate.m_name, verdict.Why));
            // The game cannot be told of quest, school or badge needs in the window (VanillaTrainers.ShownRequirements),
            // so the spell can still be picked there; say in chat why it was not learned. The window's own line
            // ("Don't forget to add this new Spell to your Deck!") is left out: it read as if the spell was learned.
            SendToSocket(new EXTENDEDBASE_2_PROTOCOL.MSG_SERVERMESSAGE {
                Message = $"You can't learn {(string) spellTemplate.m_name} yet: it {verdict.Why}.", Modal = 0,
            });
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_SPELLTRAINCOMPLETE { SpellID = spellId, DisplayText = "", Success = 0 });

            return;
        }

        if (!wizard.LearnSpell(SpellFactory.GetSpell(spellId))) {
            Logger.Error("Wizard {0} attempted to train spell {1} but failed to learn it.", Logger.Args(wizardName, spellId));

            return;
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK { SpellID = (int) spellId });
        if (verdict.Gold > 0) {
            LootGranter.UpdateWizardGold(SessionActor.ActorRef, wizard, -verdict.Gold);
        }

        var vanillaSpell = trainer.VanillaSpellOf(spellId);
        if ((vanillaSpell?.Kind ?? "School") == "School") {
            TrainingReset.Record(wizard, spellId, verdict.Cost);
        }

        Imlight.CoreLib.Game.World.VanillaTrainers.Trained(wizard, vanillaSpell);
        var newTrainingPoints = wizard.MagicSchoolBehavior.TrainingPoints - verdict.Cost;
        wizard.UpdateTrainingPoints(newTrainingPoints);
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATETRAINING { TrainingPoints = newTrainingPoints });
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_SPELLTRAINCOMPLETE { SpellID = spellId, DisplayText = "WizTraining_00000040", Success = 1 });
        OfferTrainerAgain(trainerEntity);
        Logger.Information("Vanilla trainers: {0} trained {1} for {2} training points and {3} gold.",
            Logger.Args(wizardName, (string) spellTemplate.m_name, verdict.Cost, verdict.Gold));
    }

    // The game's reset window (opened by TrainingReset.OpenWindow) answers with one of these; which one is not known
    // yet, so both are taken, and only from a wizard who was just shown the window.
    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_RESPEC))]
    private void ReceiveRespec(WIZARDHOUSING_50_PROTOCOL.MSG_RESPEC message)
        => AnswerRespecWindow("MSG_RESPEC");

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_RESPECCONFIRM))]
    private void ReceiveRespecConfirm(WIZARD_12_PROTOCOL.MSG_RESPECCONFIRM message)
        => AnswerRespecWindow("MSG_RESPECCONFIRM");

    private void AnswerRespecWindow(string messageName) {
        var wizard = GetActiveWizard();
        Logger.Information("Respec | {0} answered the reset window with {1}.",
            Logger.Args(wizard?.PlayerNameBehavior?.GetWizardName(), messageName));
        if (!TrainingReset.TakeWindowAnswer(wizard)) {
            return;
        }

        var (spells, points) = TrainingReset.Reset(SessionActor.ActorRef, wizard);
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_RESPECCONFIRM {
            Failure = 0,
            WebFailure = 0,
            Credits = wizard.Account?.Crowns ?? 0
        });
        TrainingReset.Tell(SessionActor.ActorRef, ResetText(spells, points));
    }

    internal static string ResetText(int spells, int points)
        => spells == 0
            ? "You have no training points to get back."
            : $"Your training points are reset: {spells} spells left your spellbook and you got {points} training points back. "
              + "If your deck still shows them, log out and back in.";

}
