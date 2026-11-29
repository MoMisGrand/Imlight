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
 * WIZARD SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages wizard character state, including location tracking, 
 * level management, and game state synchronization.
 * 
 * USAGE EXAMPLE:
 * Internal service handling wizard-specific interactions within 
 * the game server session.
 * 
 * NOTE:
 * - Updates wizard location and orientation
 * - Manages level-up mechanics and stat updates
 * - Provides internal wizard state management
 * 
 * TODO:
 * - Enhance level-up stat calculation
 * - Review location and orientation compression logic
 * 
 * Created by: Jooty, Joji
 * Version: KALI 1.0
 * Last Updated: 09/26/2026
 */

using Akka.Actor;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.Shared.Character;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Math;
using Microsoft.Extensions.ObjectPool;
using System;
using Imlight.Common;

namespace Imlight.CoreLib.Game.Services;

internal class WizardService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const float DIRECTION_STEPS = 250f;
    private static readonly TimeSpan s_locationSaveEvery = TimeSpan.FromSeconds(5);
    private DateTime _lastLocationSave;

    private Wizard _activeWizard;
    private CoreObject _activeWizardGameObject;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new WizardService(parentActor));

    protected override void OnPreDispose() {
        try {
            _activeWizard?.SaveLocation();
        }
        catch (Exception ex) {
            Logger.Error("Failed to save wizard location during disconnect: {0}",
                Logger.Args(ex));
        }
        finally {
            base.OnPreDispose();
        }
    }

    #region Internal Handlers

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP))]
    private void ReceiveZoneAddPlayerResponse(ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP message)
        => _activeWizardGameObject = message.WizardGameObject;

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_SETACTIVEWIZARD))]
    private void ReceiveSetActiveWizard(CHARACTER_103_PROTOCOL.MSG_SETACTIVEWIZARD message) {
        _activeWizard = message.Wizard;
        _activeWizard.UpdateLastLoginTime((uint) DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        // Player cheats (PlayerCheats.cs) go to the wizard played on the server's own PC, or to whom their Ifs pick.
        Imlight.CoreLib.Game.Combat.PlayerCheats.NoteWizard(_activeWizard, CommandService.IsThisPcCached(SessionActor.RemoteIp));
        // Its next zone is its log in, for the cheats outside battle (OutsideCheats.cs).
        Imlight.CoreLib.Game.Combat.OutsideCheats.NoteLogIn(_activeWizard.CharId);
        Imlight.CoreLib.Game.Tools.WizardList.Changed();
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD))]
    private void ReceiveQueryActiveWIzard(CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD message)
        => Sender.Tell(new CHARACTER_103_PROTOCOL.MSG_CHARACTER() {
            Wizard = _activeWizard,
            WizardGameObject = _activeWizardGameObject
        });

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_LEVELUP))]
    private void ReceiveSetLevel(CHARACTER_103_PROTOCOL.MSG_LEVELUP message) {
        // This is the internal level up message. It most likely happened due to a developer command.
        var beforeLevel = _activeWizard.MagicSchoolBehavior.Level;
        var levelUpSuccess = _activeWizard.SetLevel(message.NewLevel);
        if (!levelUpSuccess) {
            return;
        }

        GiveLevelTrainingPoints(beforeLevel, _activeWizard.MagicSchoolBehavior.Level);

        // The XP moves to the start of the new level, so the bar isn't past its end (or before its start) and the
        // next XP gain doesn't jump the level back.
        var beforeXP = _activeWizard.FitExperienceToLevel();
        SendXpChange(beforeXP);

        SendLevelUp(_activeWizard.MagicSchoolBehavior.Level);
        SendLevelUpStats(_activeWizard.MagicSchoolBehavior.Level);
        AnnounceLevelChange();
    }

    /// <summary>
    /// After a level up: the new maximums, and with [Character] FullRestoreOnLevelUp (on, like the real game) full health,
    /// mana and energy, gear and pets included. The game adds gear itself, so the maximums sent leave it out
    /// (GetClientTypeAlternative), as the refill commands do; sending the level table's health as the current health left
    /// the bars short of full for any wizard wearing gear.
    /// </summary>
    private void SendLevelUpStats(int level) {
        var stats = _activeWizard.GameStats;
        var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(_activeWizard.MagicSchoolBehavior.MagicSchool, level);
        var clientStats = stats.GetClientTypeAlternative();
        var restore = ConfigurationManager.GetValue("Character.FullRestoreOnLevelUp", true);

        if (restore) {
            _activeWizard.UpdateHealth(stats.m_baseHitpoints);
            _activeWizard.UpdateMana(stats.m_baseMana);
            _activeWizard.UpdateEnergy(stats.m_energyMax);
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEHEALTH() {
            CharacterID = _activeWizardGameObject.m_globalID,
            NewHealth = stats.m_currentHitpoints,
            NewHealthMax = clientStats.m_baseHitpoints,
            DisplayDiff = 1,
        });
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEMANA() {
            Mana = stats.m_currentMana,
            MaxMana = clientStats.m_baseMana,
            DisplayDiff = 1,
        });
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEPOWERPIP() { PowerPip = baseStats.m_pipChance });
        SendToSocket(new PET_9_PROTOCOL.MSG_PETENERGYMAX() { MaxEnergy = clientStats.m_energyMax });
        if (_activeWizard.PetOwnerBehavior is { } petOwner) {
            SendToSocket(new PET_9_PROTOCOL.MSG_PETENERGYTICK() {
                GlobalID = _activeWizardGameObject.m_globalID,
                Energy = petOwner.Energy,
                MaxEnergy = clientStats.m_energyMax,
                TickTime = (int) petOwner.LastEnergyTickEpoch,
            });
        }
    }

    /// <summary>
    /// Gives the training points the levels just gained bring: the game's own and the [Trainers] rules (LevelTrainingPoints).
    /// </summary>
    private void GiveLevelTrainingPoints(int beforeLevel, int afterLevel) {
        var points = LevelTrainingPoints.ForLevels(_activeWizard.MagicSchoolBehavior.MagicSchool, beforeLevel, afterLevel);
        if (points <= 0) {
            return;
        }

        var newTrainingPoints = _activeWizard.MagicSchoolBehavior.TrainingPoints + points;
        _activeWizard.UpdateTrainingPoints(newTrainingPoints);
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATETRAINING() {
            TrainingPoints = newTrainingPoints
        });
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_GAINXP))]
    private void ReceiveGainXP(CHARACTER_103_PROTOCOL.MSG_GAINXP message) {
        if (_activeWizard is null) {
            return;
        }

        var beforeLevel = _activeWizard.MagicSchoolBehavior.Level;
        var beforeXP = _activeWizard.MagicSchoolBehavior.ExperiencePoints;
        var xpGained = message.XP;

        if (_activeWizard.LevelLocked && xpGained > 0) {
            // Level Lock: the XP is banked, the level and the bar stay as they are (given on unlock).
            _activeWizard.AddExperiencePoints(xpGained);
            SendBankedExperience();

            return;
        }

        _activeWizard.AddExperiencePoints(xpGained);
        GaveExperience(beforeLevel, beforeXP);
    }

    /// <summary>
    /// After XP was given: tells the game the XP change first, then the level it reached, with that level's training
    /// points and stats.
    /// </summary>
    private void GaveExperience(int beforeLevel, int beforeXP) {
        var afterLevel = _activeWizard.MagicSchoolBehavior.Level;

        // Inform the client of the XP change first, then of the level it reached.
        SendXpChange(beforeXP);

        if (beforeLevel != afterLevel) {
            GiveLevelTrainingPoints(beforeLevel, afterLevel);

            // The player leveled up. AddExperiencePoints already called SetLevel internally,
            // so we just need to tell the game and send stat updates to the client.
            SendLevelUp(afterLevel);
            SendLevelUpStats(afterLevel);
            AnnounceLevelChange();
        }
    }

    /// <summary>
    /// The game's own Level Lock button. The game sent this and nothing answered it, so the lock never held. Unlock 0
    /// locks: the level and XP stay where they are and XP earned is banked. Unlock 1 gives all the banked XP,
    /// levelling the wizard up as far as it reaches.
    /// </summary>
    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_LOCKLEVEL))]
    private void ReceiveLockLevel(WIZARD3_56_PROTOCOL.MSG_LOCKLEVEL message)
        => SetLevelLock(message.Unlock == 0, fromGame: true);

    /// <summary>
    /// `.levellock on|off`: the same as the game's button, for a game whose button can't be found.
    /// </summary>
    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_SETLEVELLOCK))]
    private void ReceiveSetLevelLock(CHARACTER_103_PROTOCOL.MSG_SETLEVELLOCK message) {
        if (_activeWizard is null) {
            return;
        }

        if (message.Lock is { } lockIt) {
            SetLevelLock(lockIt, fromGame: false);

            return;
        }

        SayToPlayer(_activeWizard.LevelLocked
            ? $"Your level is locked at {_activeWizard.MagicSchoolBehavior.Level}. XP saved up: {_activeWizard.BankedExperience:N0}. Type .levellock off to get it."
            : $"Your level is not locked. Type .levellock on to keep level {_activeWizard.MagicSchoolBehavior.Level}; XP you earn is saved up until you unlock.");
    }

    private void SetLevelLock(bool lockIt, bool fromGame) {
        if (_activeWizard is null) {
            return;
        }

        var name = _activeWizard.PlayerNameBehavior?.GetWizardName();
        if (lockIt) {
            if (!_activeWizard.LockLevel()) {
                SayToPlayer($"Your level is already locked at {_activeWizard.MagicSchoolBehavior.Level}.");
                SendBankedExperience();

                return;
            }

            Logger.Information("Level Lock: {0} locked at level {1} with {2} XP ({3}).",
                Logger.Args(name, _activeWizard.MagicSchoolBehavior.Level, _activeWizard.MagicSchoolBehavior.ExperiencePoints,
                    fromGame ? "game button" : "command"));
            SendBankedExperience();
            SayToPlayer($"Level locked at {_activeWizard.MagicSchoolBehavior.Level}. XP you earn is saved up and given when you unlock.");

            return;
        }

        if (!_activeWizard.LevelLocked) {
            SayToPlayer("Your level is not locked.");
            SendBankedExperience();

            return;
        }

        var beforeLevel = _activeWizard.MagicSchoolBehavior.Level;
        var beforeXP = _activeWizard.MagicSchoolBehavior.ExperiencePoints;
        var banked = _activeWizard.UnlockLevel();
        SendBankedExperience();
        GaveExperience(beforeLevel, beforeXP);

        var afterLevel = _activeWizard.MagicSchoolBehavior.Level;
        Logger.Information("Level Lock: {0} unlocked, {1} saved XP given, level {2} -> {3} ({4}).",
            Logger.Args(name, banked, beforeLevel, afterLevel, fromGame ? "game button" : "command"));
        SayToPlayer(banked <= 0
            ? "Level unlocked. No XP was saved up."
            : afterLevel > beforeLevel
                ? $"Level unlocked. You got the {banked:N0} XP saved up and are level {afterLevel} now."
                : $"Level unlocked. You got the {banked:N0} XP saved up.");
    }

    /// <summary>
    /// Tells the game how much XP is banked by the Level Lock.
    /// </summary>
    private void SendBankedExperience()
        => SendToSocket(new WIZARD3_56_PROTOCOL.MSG_UPDATEOVERFLOWXP {
            OverflowXP = (uint) _activeWizard.BankedExperience
        });

    private void SayToPlayer(string text)
        => SendToSocket(new EXTENDEDBASE_2_PROTOCOL.MSG_SERVERMESSAGE { Message = text, Modal = 0 });

    /// <summary>
    /// Tells the game the wizard's XP changed from <paramref name="beforeXP"/> to what it is now.
    /// </summary>
    private void SendXpChange(int beforeXP) {
        var nowXP = _activeWizard.MagicSchoolBehavior.ExperiencePoints;
        if (nowXP == beforeXP) {
            return;
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEXP {
            GlobalID = _activeWizard.GameObjectID,
            XP = nowXP - beforeXP,
            OldXP = beforeXP,
        });
    }

    /// <summary>
    /// Tells the wizard's own game straight away that it reached <paramref name="level"/>, and the others in the zone.
    /// The level up used to go only through the zone, so a game that was between zones or just arriving never got it:
    /// the server had the new level but the game kept the old one and showed the XP past the end of the bar.
    /// </summary>
    private void SendLevelUp(int level) {
        var levelUpMessage = new WIZARD_12_PROTOCOL.MSG_LEVELUP {
            GlobalID = _activeWizard.GameObjectID,
            NewLevel = level,
            Data = "0000000000"
        };
        SendToSocket(levelUpMessage);
        ZoneBroadcast(levelUpMessage, true);
    }

    private void AnnounceLevelChange()
        => TellOtherServices(new GROUP_109_PROTOCOL.MSG_LEVELCHANGED {
            CharId = _activeWizard.CharId,
            NewLevel = (uint) _activeWizard.MagicSchoolBehavior.Level
        });

    #endregion

    #region Game Handlers

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVE))]
    private void ReceiveClientMove(GAME_5_PROTOCOL.MSG_CLIENTMOVE message) {
        // A game coming back after a disconnect (Reattach=1) sends moves before its wizard is loaded here; those threw
        // a NullReferenceException ("service null L:lambda_method"). The first move after the load is saved.
        if (_activeWizard is null) {
            return;
        }

        // Save the player's location and direction on interval.
        // Restore actual location information, as it is compressed by a factor of 4 and unsigned.
        // Yaw is represented in radians in the client, but transmitted to the server as degrees.
        var position = new Vector3(
            unchecked((short) message.LocationX * 4),
            unchecked((short) message.LocationY * 4),
            unchecked((short) message.LocationZ * 4));
        _activeWizard.Location = position;

        // Direction is a byte: 250 steps make a full turn, as the server packs it for MSG_SERVERTELEPORT.
        var radians = message.Direction / DIRECTION_STEPS * (2 * System.MathF.PI);
        _activeWizard.Orientation = new Vector3(0, 0, radians);
        _activeWizard.NoteWalkedTo(position, radians);

        // Saved every few seconds as well as at logout, so a crash or a stopped server still puts the wizard back
        // where they stood and facing the same way.
        var now = DateTime.UtcNow;
        if (now - _lastLocationSave >= s_locationSaveEvery) {
            _lastLocationSave = now;
            _activeWizard.SaveLocation();
        }

        // For the Position card in ImlightManager.
        Imlight.CoreLib.Game.Tools.PlayerPositions.Update(_activeWizard.CharId, _activeWizard.PlayerNameBehavior?.GetWizardName(),
            _activeWizard.Zone, position.X, position.Y, position.Z, radians, CommandService.IsThisPcCached(SessionActor.RemoteIp));
        // And how they look, for Blood Moon.
        Imlight.CoreLib.Game.Tools.PlayerPositions.Look(_activeWizard.CharId, _activeWizard);
    }

    #endregion
    
}
