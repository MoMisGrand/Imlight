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
 * RENDER COMPONENT
 * ========================================================================
 * 
 * PURPOSE:
 * Manages object rendering and visibility mechanics for game entities, 
 * handling player-specific object creation, spawning, and despawning.
 * 
 * USAGE EXAMPLE:
 * 
 * NOTE:
 * Supports dynamic object rendering based on player proximity.
 * MSG_NEWOBJECT creates an object in the client's world and MSG_REMOVEOBJECT removes it. An object that
 * comes back into range is sent again with MSG_NEWOBJECT, as live servers do: this client ignores
 * MSG_ADDOBJECT.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 09/27/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.Cryptography;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.Math;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Quests;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class RenderComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IComponentFactory, IWithTimers {

    public ITimerScheduler Timers { get; set; }

    // How long an object that moved stays away before it is sent at its new place, so the game has let the old one go.
    private const int SHOW_AGAIN_DELAY_IN_MS = 400;
    private const string SHOW_AGAIN_TIMER = "ShowAgainAfterMove";

    private const string SPAWN_STATE_NAME = "On";
    private const string DESPAWN_STATE_NAME = "Off";

    private readonly CoreObjectSerializer _serializer = new(
        versionable: false,
        behaviors: SerializerFlags.None
    );
    private readonly PropertyFlags _propertyFlags = PropertyFlags.Prop_Public
                                                  | PropertyFlags.Prop_Transmit
                                                  | PropertyFlags.Prop_AuthorityTransmit;
    // Keyed by the player's actor: CoreObject is a record, so its hash follows its location and a move replaces it.
    private readonly HashSet<IActorRef> _playersInRange = [];
    private readonly Dictionary<Wizard, IActorRef> _playersWithRequirementsMet = [];
    private readonly Dictionary<IActorRef, Wizard> _playerIgnoreBecauseDynamod = [];
    private float _renderDistance;
    private bool _doesDistanceCheck = false;
    // Players this object has seen join. One that was in the zone before the object was made (added while the zone
    // runs, or brought back by a trigger) got it from OnStart and is counted on their first move.
    private readonly HashSet<IActorRef> _joinedPlayers = [];
    // A creature in a battle: it stays sent to everyone in it however far they are (MSG_SHOWDUELPARTICIPANT).
    private bool _heldByDuel;
    // Players a quest-only object is kept from until their quest (or the zone's script) calls for it, and when each was
    // last checked again.
    private readonly Dictionary<IActorRef, Wizard> _hiddenUntilQuest = [];
    // Players in the zone who did not meet the object's spawn requirements yet: looked at again as they move, so an
    // object a quest step brings out shows without leaving the zone (the Young Battledrake on The Final Countdown).
    private readonly Dictionary<IActorRef, Wizard> _waitingOnRequirements = [];
    private readonly Dictionary<IActorRef, System.DateTime> _questCheckedAt = [];
    private static readonly System.TimeSpan QUEST_CHECK_INTERVAL = System.TimeSpan.FromSeconds(2);

    // The enemy show check. Every player whose game this object was sent to, and has not been taken from since, and
    // where each player in the zone was last seen. An enemy looks at them every few seconds and sends itself to anyone
    // near it who should see it and was never sent it.
    private const string SHOW_CHECK_TIMER = "EnemyShowCheck";
    private readonly HashSet<IActorRef> _sentTo = [];
    private readonly Dictionary<IActorRef, (CoreObject Object, Wizard Wizard)> _lastSeen = [];
    private readonly Dictionary<IActorRef, System.DateTime> _spotCheckedAt = [];
    // A trigger or animation took the object away from everyone (ZoneEntity.DespawnObject); the check leaves it away.
    private bool _removedByScript;
    // The zone turned the object Off for everyone (a trigger, a quest or a puzzle, such as a wall or gate that opens). An
    // Off object can keep its collision in the game, so a player could walk into a wall nobody could see, and anyone who
    // came into the zone afterwards was sent the object whole, in its first state, solid and in the way. Now it is taken
    // from every game and sent to nobody until the zone turns it on again.
    private bool _offForZone;
    private static double ShowCheckSeconds
        => System.Math.Clamp(ConfigurationManager.GetValue("World.EnemyShowCheckSeconds", 3.0), 0, 60);
    private static readonly System.TimeSpan DUEL_RESEND_DELAY = System.TimeSpan.FromSeconds(3);

    // Models missing after teleports. The game takes a little while to let go of an object it was told to remove (it fades
    // out first). An object sent again inside that time is dropped ("MSG_NewObject received object... That already present"
    // in WizardClient.log), and once the old copy is gone the object is missing until the player walks away and back. This
    // happens when a wizard teleports away and straight back (a teleporter pad and its way back, a recall, a teleport to a
    // friend nearby), or steps over the edge of an object's draw distance and back. An object sent to a player within this
    // time of being taken from them waits out the rest of it first.
    private static readonly System.TimeSpan SHOW_AFTER_REMOVE_DELAY = System.TimeSpan.FromMilliseconds(750);
    private const string SHOW_AFTER_REMOVE_TIMER = "ShowAfterRemove_";
    // When the object was last taken from each player's game, and from everyone's (OnDisabled).
    private readonly Dictionary<IActorRef, System.DateTime> _removedAt = [];
    private System.DateTime _removedFromAllAt = System.DateTime.MinValue;
    // Players the object waits to be sent to (the timer above is running for them).
    private readonly HashSet<IActorRef> _showPending = [];

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate gameObjectTemplate
        && gameObjectTemplate.m_behaviors.Any(x => x is RenderBehaviorTemplate)
        || template is CombatSigilTemplate // bug fix: combat sigil templtaes don't have any behaviors
        // A pet game's object (PetGameMorph in the pet morph zone) has no model, but the game runs the pet game's messages
        // through its ClientPetGameBehavior, so the client must be sent it.
        || template is GameObjectTemplate { m_behaviors: var behaviors } && behaviors.Any(x => x is PetGameBehaviorTemplate)
        // The solo hatchery sigil (Teleport Pet Morphing 1P) has no model either, but the game only shows its press-X
        // prompt for an object it was sent.
        || template is GameObjectTemplate { m_templateID: SOLO_HATCH_SIGIL_TEMPLATE_ID }
        // Any press-X object with no model (a ladder or zip-line such as KR-TyrianGorge-LadderD): the game shows its press-X
        // only for an object it was sent (2026-11-25).
        || template is GameObjectTemplate interactable
            && interactable.m_behaviors?.Any(x => x is InteractableBehaviorTemplate) == true
        // A thing whose model comes with its animations and states, not a render behavior: the World Tree's trap door to
        // the Altar Chamber (WC-AltarChamber-TrapDoor, "ON") and its room stages (WC_Ravenwood_Teleporter_Stages,
        // "Stage04"). Never sent, the quest's states had nothing to show on and the trap door's hole never opened.
        || template is GameObjectTemplate animated
            && animated.m_behaviors?.Any(x => x is AnimationBehaviorTemplate) == true
            && animated.m_behaviors.Any(x => x is ObjectStateBehaviorTemplate);

    private const uint SOLO_HATCH_SIGIL_TEMPLATE_ID = 266075;

    public override void OnStart() {
        // A combat minion never distance-culls; it lives only for the duel. A summoned pet
        // follows its owner, so the spawn location it would be culled by goes stale.
        _doesDistanceCheck = !Entity.IsCombatOnlyMinion
            && Entity.ActiveGameObject is not WizClientPet
            && Entity.Template.m_behaviors
                .OfType<AnimationBehaviorTemplate>()
                .Any(anim => anim.m_bFadesIn || anim.m_bFadesOut);

        _renderDistance = Entity.Zone.ZoneData.m_farClip;

        // Trigger requirements on an object's state ("Snake obelisk is Idle_On") start from the state it is placed in.
        Entity.Zone.ScriptState.SeedObjectDefault(Entity.Info?.m_zoneTag, Entity.Info?.m_startState);

        // Made again while the zone has it turned off (a trigger brought it back, or it moved): it stays away.
        _offForZone = TurnedOffByZone();

        // Players already in the zone are sorted out on their first move (see OnPlayerMove).
        if (!IsQuestOnly && !_offForZone) {
            CreateObjectForAllPlayers();
        }

        if (IsEnemy) {
            // Started at once and looked at each tick, so a change to the setting applies without a restart.
            Timers.StartPeriodicTimer(SHOW_CHECK_TIMER, new ZONE_102_PROTOCOL.MSG_ENEMYSHOWCHECK(),
                System.TimeSpan.FromSeconds(1), System.TimeSpan.FromSeconds(1));
        }
    }

    public override void OnEnabled() {
        _removedByScript = false;
        if (_offForZone) {
            return;
        }

        if (IsQuestOnly) {
            foreach (var player in _playersWithRequirementsMet.Values.Where(p => !_playerIgnoreBecauseDynamod.ContainsKey(p))) {
                CreateObjectForPlayer(player);
            }
        }
        else {
            CreateObjectForAllPlayers();
        }

        // Everyone tracked as able to see the object was just sent it, so the next move can cull or restore them.
        foreach (var player in _playersWithRequirementsMet.Values) {
            if (!_playerIgnoreBecauseDynamod.ContainsKey(player)) {
                _playersInRange.Add(player);
            }
        }
    }

    public override void OnDisabled() {
        // Broadcast the removal of the object to all players.
        PlayerBroadcast(new GAME_5_PROTOCOL.MSG_REMOVEOBJECT {
            GameObjectID = Entity.ActiveGameObject.m_globalID
        });

        // Nobody has the object any more. The requirements record stays so a re-enable can send it again.
        _playersInRange.Clear();
        _sentTo.Clear();
        _removedFromAllAt = System.DateTime.UtcNow;
        CancelPendingShows();
    }

    public override void OnPlayerJoin(CoreObject player, IActorRef suspect, Wizard wizard) {
        _joinedPlayers.Add(suspect);
        _lastSeen[suspect] = (player, wizard);

        // Check to see if dynamods would enable/disable this object.
        // We don't need to check for spawns, only despawns.
        // A mod names its zone by path ("Khrysalis/KR_Z04_TyrianGorge"), as quests write it. Only the zone file's own name
        // was compared, which never matches a path, so every mod of a named zone was skipped when a wizard came in and an
        // object a quest took away was sent again on every login (2026-11-26).
        var relevantDynaMods = wizard?.DynamodSet?.Dynamods?
            .Where(d => d is not null && NamedBy(d.ClientTag))
            .Where(d => string.IsNullOrEmpty(d.ZoneName)
                     || d.ZoneName.Equals(Entity.Zone?.ZonePath, System.StringComparison.OrdinalIgnoreCase)
                     || d.ZoneName.Equals(Entity.Zone.ZoneData.m_zoneName, System.StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];
        string persistedState = null;
        foreach (var mod in relevantDynaMods) {
            // If the player has a dynamod that disables this object, do not spawn it for them.
            if (IsDespawnState(mod.ModState)) {
                var tag = Entity.Info?.m_zoneTag;
                if (QuestLeftovers.ActiveUsageNames(wizard, tag?.ToString()) || CharacterOfferedByQuest(wizard)) {
                    continue;
                }
                _playerIgnoreBecauseDynamod[suspect] = wizard;
                LogMajid($"hidden by dynamod {mod.ModState} from", suspect);
                RemoveClientCopy(suspect);

                return;
            }

            if (HasStates || !mod.ModState.Equals(SPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase)) {
                persistedState = mod.ModState;
            }
        }

        // A quest-only object stays away until a mod shows it or the player's quest calls for it.
        if (IsQuestOnly && relevantDynaMods.Count == 0 && !QuestCallsFor(wizard)) {
            _hiddenUntilQuest[suspect] = wizard;
            _questCheckedAt[suspect] = System.DateTime.UtcNow;
            LogMajid("held back as quest-only from", suspect);
            RemoveClientCopy(suspect);

            return;
        }

        // Determine if this player meets the requirements to see the object.
        var requirementsMet = true;
        if (Entity.Info is not null && Entity.Info.m_spawnRequirements is not null) {
            var requirements = Entity.Info.m_spawnRequirements;
            requirementsMet = RequirementDispatcher.EvaluateRequirements(
                requirements,
                new ZoneRequirementContext(requirements, suspect, null, wizard, Entity.ZoneRef)
            );

            // Which NPC shows for whom and why, so an NPC that should be gone (or not here yet) can be traced to its needs.
            if (Entity.Template is GameObjectTemplate npcTemplate
                && npcTemplate.m_behaviors?.All(b => b is not DuelistBehaviorTemplate) != false) {
                Logger.Information("Object {0} in {1}: {2} for {3}; needs {4}.",
                    Logger.Args(Entity.Info.m_zoneTag, Entity.Zone?.ZonePath, requirementsMet ? "shown" : "hidden", wizard?.CharId,
                        Imlight.CoreLib.Game.Sigils.SigilRequirements.Describe(requirements)));
            }
        }

        if (requirementsMet) {
            _playersWithRequirementsMet[wizard] = suspect;

            // Always send MSG_NEWOBJECT so the client registers this object,
            // even if the player is outside the render distance. Without this,
            // the client will ignore subsequent MSG_ADDOBJECT messages.
            // See: "You cannot send MSG_ADDOBJECT in regards to an object if
            // the client has not been told about it with MSG_NEWOBJECT."
            CreateObjectForPlayer(suspect);

            // A dynamod state such as "IdleOpen" is only ever sent as a state change, so a player
            // arriving in the zone has to be told again or the object reverts to its default.
            if (persistedState is not null) {
                Entity.ChangeStateExclusiveSender(persistedState, suspect);
            }

            // Always add the player to the in-range list so the next
            // OnPlayerMove tick can correctly evaluate distance and send
            // MSG_REMOVEOBJECT if the player is outside the render radius.
            // The client needs the ~250ms gap between MSG_NEWOBJECT and
            // any MSG_REMOVEOBJECT to register the object properly.
            _playersInRange.Add(suspect);

            return;
        }

        // If the player doesn't meet spawn requirements, nothing to do until they do.
        LogMajid("hidden by spawn requirements from", suspect);
        RemoveClientCopy(suspect);
        if (wizard is not null) {
            _waitingOnRequirements[suspect] = wizard;
            _questCheckedAt[suspect] = System.DateTime.UtcNow;
        }

        if (!_doesDistanceCheck) {
            return;
        }

        if (!IsInRadius(player, _renderDistance)) {
            DespawnObjectForPlayer(suspect);
        }
        else {
            _playersInRange.Add(suspect);
        }
    }

    public override void OnPlayerLeave(IActorRef suspect, ulong id) {
        _joinedPlayers.Remove(suspect);
        var wizard = _playersWithRequirementsMet.FirstOrDefault(x => x.Value == suspect).Key;
        if (wizard != null) {
            _playersWithRequirementsMet.Remove(wizard);
        }

        // Remove the player from the list of players in range.
        _playersInRange.Remove(suspect);
        _questCheckedAt.Remove(suspect);
        _lastSeen.Remove(suspect);
        _sentTo.Remove(suspect);

        _waitingOnRequirements.Remove(suspect);
        var hidden = _playerIgnoreBecauseDynamod.Remove(suspect) | _hiddenUntilQuest.Remove(suspect);
        if (!hidden) {
            DespawnObjectForPlayer(suspect);
        }

        // A game that leaves the zone loads the next one from scratch: nothing it is sent later has to wait.
        _removedAt.Remove(suspect);
        CancelPendingShow(suspect);
    }

    public override void OnPlayerMove(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        _lastSeen[playerActor] = (playerObj, playerWizard ?? _lastSeen.GetValueOrDefault(playerActor).Wizard);
        SyncSpot(playerActor);
        if (playerWizard is not null && Entity.Info?.m_spawnRequirements is null && _joinedPlayers.Add(playerActor)) {
            if (IsQuestOnly) {
                // This player was in the zone before the object was made, so OnStart did not send it to them.
                _hiddenUntilQuest[playerActor] = playerWizard;
                _questCheckedAt[playerActor] = System.DateTime.MinValue;
            }
            else {
                _playersWithRequirementsMet[playerWizard] = playerActor;
                _playersInRange.Add(playerActor);
                // OnStart sent it to everyone in the zone, this player too (unless the object was taken away since).
                if (!_removedByScript && !_offForZone && IsEnabled) {
                    _sentTo.Add(playerActor);
                }
            }
        }

        if (_hiddenUntilQuest.ContainsKey(playerActor)) {
            ShowIfQuestCallsFor(playerActor, playerWizard);

            return;
        }

        if (_waitingOnRequirements.ContainsKey(playerActor)) {
            ShowIfRequirementsMet(playerActor, playerObj, playerWizard);

            return;
        }

        if (!_doesDistanceCheck) {
            return;
        }

        // If this player is ignoring the object due to a dynamod, do nothing.
        if (_playerIgnoreBecauseDynamod.ContainsKey(playerActor)) {
            return;
        }

        // Check if the player is now in range of the object.
        if (IsInRadius(playerObj, _renderDistance) && !_playersInRange.Contains(playerActor)) {
            // Respawn the object if the player is in range and we've determined they meet the requirements.
            if (playerWizard is not null && _playersWithRequirementsMet.ContainsKey(playerWizard)) {
                CreateObjectForPlayer(playerActor);
            }

            _playersInRange.Add(playerActor);
        }
        // A creature in a battle stays with everyone who has it, however far they go (the battle's wizards must keep it).
        // It is still sent to a player who comes near: before, a player who walked or teleported up to a battle that
        // started while they were away saw an empty enemy circle until the creature died.
        else if (!_heldByDuel && !IsInRadius(playerObj, _renderDistance) && _playersInRange.Contains(playerActor)) {
            // If the player is out of range, despawn the object for them.
            DespawnObjectForPlayer(playerActor);
            _playersInRange.Remove(playerActor);
        }
    }

    // An object from spiraldb-extra/ZoneObjects that the Customs tab moved, turned or resized while the zone runs: it takes
    // its new placement, is taken away from the players and is sent again at the new place. A battle circle is left
    // until the zone loads again (its supervisor keeps it by its old place).
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEOBJECTSCHANGED))]
    private void ReceiveZoneObjectsChanged(ZONE_102_PROTOCOL.MSG_ZONEOBJECTSCHANGED message) {
        var obj = Entity.ActiveGameObject;
        if (obj is null || Entity.Info is CombatSigilObjectInfo
            || !message.Moved.TryGetValue(obj.m_globalID.Full, out var moved)) {
            return;
        }

        // A sigil pad stands a little higher than its file says, as when the zone loads (ZoneSigilSupervisor).
        var lift = Entity.Info is MinigameSigilInfo ? 5 : 0;
        obj.m_location = new Imcodec.Math.Vector3(moved.m_location.X, moved.m_location.Y, moved.m_location.Z + lift);
        obj.m_orientation = moved.m_orientation;
        obj.m_fScale = moved.m_fScale;
        if (Entity.Info is { } info) {
            info.m_location = moved.m_location;
            info.m_orientation = moved.m_orientation;
            info.m_fScale = moved.m_fScale;
            if (info is MinigameSigilInfo pad && moved is MinigameSigilInfo movedPad) {
                pad.m_radius = movedPad.m_radius;
                pad.m_sigilType = movedPad.m_sigilType;
                pad.m_zoneTag2 = movedPad.m_zoneTag2;
            }

            Core.ZoneObjects.Rebind(info, moved);
        }

        OnDisabled();
        Timers.StartSingleTimer(SHOW_AGAIN_TIMER, new ZONE_102_PROTOCOL.MSG_ZONEOBJECTSHOWAGAIN(),
            System.TimeSpan.FromMilliseconds(SHOW_AGAIN_DELAY_IN_MS));
    }

    // A wizard came into the battle this creature is in: their game must have the creature, or the circle stays empty.
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SHOWDUELPARTICIPANT))]
    private void ReceiveShowDuelParticipant(ZONE_102_PROTOCOL.MSG_SHOWDUELPARTICIPANT message) {
        _heldByDuel = true;
        var player = message.PlayerActor;
        if (player is null || Entity.ActiveGameObject is null) {
            return;
        }

        // Neither a dynamod nor the spawn requirements hide a creature the wizard is fighting.
        if ((_playerIgnoreBecauseDynamod.Remove(player, out var hiddenWizard) | _hiddenUntilQuest.Remove(player, out var questWizard))
            && (hiddenWizard ?? questWizard) is { } fighter) {
            _playersWithRequirementsMet[fighter] = player;
        }

        CreateObjectForPlayer(player, evenIfOff: true);
        _playersInRange.Add(player);
        _joinedPlayers.Add(player);

        // Once more a moment later: a game still loading the battle can let the first copy go, and one that has it
        // already ignores the second.
        Timers.StartSingleTimer($"EnemyResend_{player.Path}", new ZONE_102_PROTOCOL.MSG_ENEMYRESEND { PlayerActor = player },
            DUEL_RESEND_DELAY);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SHOWAFTERREMOVE))]
    private void ReceiveShowAfterRemove(ZONE_102_PROTOCOL.MSG_SHOWAFTERREMOVE message) {
        var player = message.PlayerActor;

        if (player is null || !_showPending.Remove(player) || !IsEnabled || _offForZone || Entity.ActiveGameObject is null
            || _playerIgnoreBecauseDynamod.ContainsKey(player)) {
            return;
        }

        SendObjectTo(player);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ENEMYRESEND))]
    private void ReceiveEnemyResend(ZONE_102_PROTOCOL.MSG_ENEMYRESEND message) {
        if (message.PlayerActor is null || !IsEnabled || _removedByScript || _offForZone || Entity.ActiveGameObject is null
            || !_sentTo.Contains(message.PlayerActor)) {
            return;
        }

        CreateObjectForPlayer(message.PlayerActor);
    }

    // The constant check. Each player near this enemy who should see it (not hidden from them by a dynamod, a quest or
    // its spawn requirements) and whose game was never sent it, or was last told to take it away, is sent it now.
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ENEMYSHOWCHECK))]
    private void ReceiveEnemyShowCheck() {
        var interval = ShowCheckSeconds;
        if (interval <= 0 || !IsEnabled || _removedByScript || _offForZone || Entity.ActiveGameObject is null || _lastSeen.Count == 0) {
            return;
        }

        var now = System.DateTime.UtcNow;
        if ((now - _lastShowCheck).TotalSeconds < interval) {
            return;
        }

        _lastShowCheck = now;
        foreach (var (player, (playerObj, wizard)) in _lastSeen.ToList()) {
            if (_sentTo.Contains(player) || !ShouldSee(player, playerObj, wizard)) {
                continue;
            }

            Logger.Information("Enemy show check | {0} ({1}) was missing from {2}'s game; sent it again.",
                Logger.Args((Entity.Template as GameObjectTemplate)?.m_objectName, Entity.ActiveGameObject.m_globalID.Full,
                    wizard?.CharId.ToString() ?? player.Path.Name));
            CreateObjectForPlayer(player);
            _playersInRange.Add(player);
            if (wizard is not null) {
                _playersWithRequirementsMet[wizard] = player;
            }
        }
    }

    private System.DateTime _lastShowCheck = System.DateTime.MinValue;

    private bool ShouldSee(IActorRef player, CoreObject playerObj, Wizard wizard) {
        if (_playerIgnoreBecauseDynamod.ContainsKey(player) || _hiddenUntilQuest.ContainsKey(player)) {
            return false;
        }

        // Spawn requirements (or a quest) decide it: only a player already found to meet them.
        if ((Entity.Info?.m_spawnRequirements is not null || IsQuestOnly)
            && (wizard is null || !_playersWithRequirementsMet.ContainsKey(wizard))) {
            return false;
        }

        return !_doesDistanceCheck || playerObj is null || IsInRadius(playerObj, _renderDistance);
    }

    // A creature that fights (a monster or boss), as the AI component is given to.
    private bool IsEnemy
        => Entity.Template is GameObjectTemplate goT
           && goT.m_behaviors.Any(b => b is NPCBehaviorTemplate)
           && goT.m_behaviors.Any(b => b is DuelistBehaviorTemplate);

    // A trigger result or an animation took the object away from everyone (AnimationComponent.ReceiveRemoveObject, with
    // the same match); the check must not bring it back.
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_REMOVEOBJECT))]
    private void ReceiveRemovedByScript(ZONE_102_PROTOCOL.MSG_REMOVEOBJECT msg) {
        if (Entity.Template is GameObjectTemplate goTemplate
            && (msg.ObjectName == goTemplate.m_objectName || msg.TemplateID == goTemplate.m_templateID)) {
            _removedByScript = true;
            _sentTo.Clear();
            foreach (var player in _joinedPlayers.Concat(_lastSeen.Keys).Distinct().ToList()) {
                DespawnObjectForPlayer(player);
            }
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEOBJECTSHOWAGAIN))]
    private void ReceiveShowAgain() => OnEnabled();

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_POSTEVENT))]
    private void ReceiveQuestStatePostEvent(ZONE_102_PROTOCOL.MSG_POSTEVENT msg) {
        if (!string.Equals(msg.EventName, "QuestStateChanged", System.StringComparison.OrdinalIgnoreCase)
            || Entity.Info?.m_spawnRequirements is null) {
            return;
        }

        foreach (var (wizard, player) in _playersWithRequirementsMet.ToList()) {
            if (wizard is null || player is null) continue;
            var met = RequirementDispatcher.EvaluateRequirements(
                Entity.Info.m_spawnRequirements,
                new ZoneRequirementContext(Entity.Info.m_spawnRequirements, player, null, wizard, Entity.ZoneRef));
            if (!met) {
                Logger.Debug("Object {0} in {1}: hidden for {2}, its needs no longer met after a quest change.",
                    Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, wizard.CharId));
                _playersWithRequirementsMet.Remove(wizard);
                _playersInRange.Remove(player);
                DespawnObjectForPlayer(player);
            }
        }

        foreach (var (player, seen) in _lastSeen.ToList()) {
            var wizard = seen.Wizard;
            if (wizard is null) continue;
            if (_playersWithRequirementsMet.ContainsKey(wizard)) continue;
            var met = RequirementDispatcher.EvaluateRequirements(
                Entity.Info.m_spawnRequirements,
                new ZoneRequirementContext(Entity.Info.m_spawnRequirements, player, null, wizard, Entity.ZoneRef));
            if (met) {
                Logger.Debug("Object {0} in {1}: shown for {2}, its needs met after a quest change.",
                    Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, wizard.CharId));
                _playersWithRequirementsMet[wizard] = player;
                _playersInRange.Add(player);
                CreateObjectForPlayer(player);
            }
        }
    }

    /// <summary>
    /// Whether a state change or dynamod for <paramref name="name"/> is meant for this object: its zone tag, else (when no
    /// placed object carries that tag) its debug or template name, " instance" or not. Quests do not always name an object
    /// exactly as its zone places it.
    /// </summary>
    private bool NamedBy(string name) {
        if (string.IsNullOrEmpty(name)) {
            return false;
        }

        if (string.Equals(Entity.Info?.m_zoneTag, name, System.StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        var wanted = WithoutInstance(name);
        if (string.Equals(WithoutInstance(Entity.Info?.m_zoneTag), wanted, System.StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        // Another object placed under that very tag takes it, not this one.
        var zonePath = Entity.Zone?.ZonePath;
        if (!string.IsNullOrEmpty(zonePath) && Imlight.CoreLib.Game.Zone.Core.ZoneObjectTags.IsPlaced(zonePath, name)) {
            return false;
        }

        return string.Equals(WithoutInstance(Entity.ActiveGameObject?.m_debugName.ToString()), wanted, System.StringComparison.OrdinalIgnoreCase)
            || string.Equals(WithoutInstance((Entity.Template as GameObjectTemplate)?.m_objectName.ToString()), wanted, System.StringComparison.OrdinalIgnoreCase);
    }

    private static string WithoutInstance(string name)
        => name?.EndsWith(" instance", System.StringComparison.OrdinalIgnoreCase) == true ? name[..^" instance".Length] : name;

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ENTERSTATE))]
    public void ReceiveEnterState(ZONE_102_PROTOCOL.MSG_ENTERSTATE msg) {
        var isDespawn = IsDespawnState(msg.StateName);
        var isSpawn = string.Equals(msg.StateName, SPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase);

        // If the tag matches, spawn or despawn the object for the sender.
        var zoneTag = msg.ObjectName;
        if (Entity.Info is not null && NamedBy(zoneTag)) {
            // A state for the whole zone (a trigger result) reaches every player, not just one.
            if (!msg.ExclusiveToSender && msg.Sender is null) {
                if (string.Equals(msg.StateName, DESPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase)) {
                    Entity.ChangeState(msg.StateName);
                    TakeAwayForZoneOff();

                    return;
                }

                // Turned on again after the zone had it off: every game gets it back (unless a script removed it).
                if (_offForZone) {
                    _offForZone = false;
                    if (IsEnabled && !_removedByScript) {
                        OnEnabled();
                    }
                }

                Entity.ChangeState(msg.StateName);

                // The zone's script brought a quest-only object out: everyone in the zone gets it now.
                if (IsQuestOnly && !isDespawn) {
                    foreach (var (hiddenPlayer, hiddenWizard) in _hiddenUntilQuest.ToList()) {
                        Reveal(hiddenPlayer, hiddenWizard);
                    }
                }

                return;
            }

            var player = msg.Sender;
            if (player is null) {
                return;
            }

            // Any other state names an object state such as "IdleOpen". Only the client can act
            // on it, and it never affects whether the object is spawned.
            if (!isDespawn && !isSpawn) {
                Entity.ChangeStateExclusiveSender(msg.StateName, player);

                return;
            }

            if (isDespawn) {
                var wizard = _playersWithRequirementsMet.FirstOrDefault(x => x.Value == player).Key;
                if (_hiddenUntilQuest.Remove(player, out var questWizard)) {
                    wizard ??= questWizard;
                }

                Logger.Debug("Object {0} in {1}: hidden for {2} by a dynamod.",
                    Logger.Args(zoneTag, Entity.Zone?.ZonePath, player.Path.Name));
                DespawnObjectForPlayer(player);
                _playerIgnoreBecauseDynamod[player] = wizard;
            }
            else if (isSpawn) {
                // Respawn the object for the sender. This must also work for
                // players who joined while a dynamod hid the object: they
                // never received MSG_NEWOBJECT and are not in
                // _playersWithRequirementsMet, only in the ignore list.
                var wizard = _playersWithRequirementsMet.FirstOrDefault(x => x.Value == player).Key;
                if (wizard is null && _playerIgnoreBecauseDynamod.TryGetValue(player, out var hiddenWizard)) {
                    wizard = hiddenWizard;
                }

                if (wizard is null && _hiddenUntilQuest.TryGetValue(player, out var questWizard)) {
                    wizard = questWizard;
                }

                _playerIgnoreBecauseDynamod.Remove(player);
                _hiddenUntilQuest.Remove(player);

                // Mirror the join-time spawn requirements check.
                var requirementsMet = true;
                if (wizard is not null && Entity.Info is not null && Entity.Info.m_spawnRequirements is not null) {
                    requirementsMet = RequirementDispatcher.EvaluateRequirements(
                        Entity.Info.m_spawnRequirements,
                        new ZoneRequirementContext(Entity.Info.m_spawnRequirements, player, null, wizard, Entity.ZoneRef)
                    );
                }

                if (!requirementsMet) {
                    return;
                }

                if (wizard is not null) {
                    _playersWithRequirementsMet[wizard] = player;
                }

                // The player's own quest turns it on for them: that wins over the zone having it off.
                CreateObjectForPlayer(player, evenIfOff: true);

                // "On" may also be a state of the object's own (a teleporter's "ON" look), so it plays that as well.
                if (HasStates) {
                    Entity.ChangeStateExclusiveSender(msg.StateName, player);
                }
            }
        }
    }

    /// <summary>
    /// An object the game placed as undetectable (m_bUndetectable, such as the Commons' Primal Magic Book): the live server
    /// shows it only to players whose quest calls for it, through a dynamod that shows it, a zone script, or as the NPC of
    /// the player's quest step or of a quest it offers them. An object with spawn requirements is decided by those instead.
    /// Only characters (NPC behavior) are held back: teleporters and doors placed the same way are opened on live by quest
    /// data we do not have, and hiding them would cut players off. A character with a service of its own (a shop, a trainer,
    /// the stitcher Eloise Merryweather) is placed the same way yet always stands there, so it is never held back. Quest
    /// objects stood in the world for everyone; then "Where did the stitcher go?".
    /// </summary>
    /// <summary>
    /// Whether this wizard's game is shown the object now: not held back for a quest, not hidden by a dynamod, its spawn
    /// requirements met, and the object turned on. For the overlay's minimap, read from another thread, so a best guess.
    /// </summary>
    internal bool ShownTo(Wizard wizard) {
        if (wizard is null) {
            return true;
        }

        try {
            if (!IsEnabled) {
                return false;
            }

            bool Same(Wizard other) => other is not null && other.CharId == wizard.CharId;
            if (_hiddenUntilQuest.Values.Any(Same) || _playerIgnoreBecauseDynamod.Values.Any(Same)) {
                return false;
            }

            return !(IsQuestOnly || Entity.Info?.m_spawnRequirements is not null) || _playersWithRequirementsMet.Keys.Any(Same);
        }
        catch (System.Exception ex) when (ex is System.InvalidOperationException or System.ArgumentException or System.NullReferenceException) {
            // Changed while read: asked again on the next map.
            return true;
        }
    }

    private bool IsQuestOnly
        => _isQuestOnly ??= Entity.Info is { m_spawnRequirements: null } info
           && (info.m_bUndetectable || IsDungeonStepNpc())
           && info.GetType() == typeof(CoreObjectInfo)
           && !IsAlwaysShown(info)
           && Entity.ActiveGameObject is not WizClientPet
           && !Entity.Template.m_behaviors.Any(b => b is WizShoppingBehaviorTemplate)
           && Entity.GetComponentsOfType<IServiceComponent>().All(IsQuestService)
           && (Entity.Template.m_behaviors.Any(b => b is NPCBehaviorTemplate) || IsQuestObject());

    /// <summary>
    /// A hidden-placed thing that is no character (a crate, book, sparkle, rope, blocker or puzzle piece of a side
    /// quest) waits for its quest too, when something can bring it out: a quest step that uses it, a quest's dynamod or
    /// a dynamod of the zone's own triggers. They stood in the world for everyone. One nothing brings out (a
    /// teleporter, Azteca's floating mountain teleport) stays, as before.
    /// </summary>
    private bool IsQuestObject()
        => Entity.GetComponentOfType<InteractQuestSelectComponent>() is not null
           || Imlight.CoreLib.Game.Quests.QuestShownObjects.Contains(Entity.Info?.m_zoneTag)
           || ZoneTriggersShowIt();

    /// <summary>
    /// Characters placed undetectable that always stand where they are, whatever the player's quests. Abby K. Doodle in
    /// the headmaster's office: Merle Ambrose introduces her as the player first walks in, and the camera turns to her
    /// spot, but the City Tour she offers needs the enrollment the intro gives, so she was held back and the camera
    /// showed an empty floor (Mitsu, 2026-10-28: "Abby isn't in Merle's office and so the camera just points to
    /// nothing").
    /// </summary>
    private static readonly HashSet<(string Zone, string ZoneTag)> s_alwaysShown = [
        ("WizardCity/Interiors/WC_Headmistress_House", "WC-HUB-NPC16 instance"),
    ];

    private bool IsAlwaysShown(CoreObjectInfo info)
        => s_alwaysShown.Any(s => string.Equals(s.ZoneTag, info.m_zoneTag, System.StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(s.Zone, Entity.Zone?.ZonePath, System.StringComparison.OrdinalIgnoreCase));

    // The services a quest character offers; any other (a shop, a trainer, a bank) means the character always stands there.
    private static bool IsQuestService(IServiceComponent service)
        => service is InteractPersonaGoalComponent or InteractQuestOfferComponent or InteractQuestUnderwayComponent
           or InteractQuestSelectComponent;

    // A dungeon's NPC who only takes part in quest steps (a talk step, no quest of its own to give) shows only to the
    // wizards whose quest needs it, as in the game's dungeons and some towers (MoMisGrand, #1747).
    private bool IsDungeonStepNpc() {
        var step = Entity.Zone?.IsInstance == true
           && Entity.GetComponentOfType<InteractPersonaGoalComponent>() is not null
           && Entity.GetComponentOfType<InteractQuestOfferComponent>() is null;
        if (step) {
            Logger.Debug("Object {0} in {1}: a dungeon step NPC, shown only to wizards whose quest needs it.",
                Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath));
        }

        return step;
    }

    private bool CharacterOfferedByQuest(Wizard wizard) {
        if (!Entity.Template.m_behaviors.Any(b => b is NPCBehaviorTemplate)) return false;
        return InteractPersonaGoalComponent.HasPendingGoalFor(Entity, wizard)
            || Entity.GetComponentOfType<InteractQuestOfferComponent>()?.GetServiceOptions(wizard).Any() == true;
    }

    private bool? _isQuestOnly;

    // The log says whether Majid reached the player's game.
    private void LogMajid(string what, IActorRef player) {
        if (Loyalty.LoyaltyStore.IsMajid(Entity.Template)) {
            Logger.Information("Loyalty Store | Majid {0} {1} (at {2}).", Logger.Args(what, player?.Path.Name, Entity.ActiveGameObject?.m_location));
        }
    }

    private bool QuestCallsFor(Wizard wizard) {
        // A zone script put the object in another state than it was placed in (shown it).
        var state = Entity.Zone.ScriptState.GetObjectState(Entity.Info?.m_zoneTag);
        if (!string.IsNullOrEmpty(state) && !IsDespawnState(state)
            && !string.Equals(state, Entity.Info?.m_startState, System.StringComparison.OrdinalIgnoreCase)) {
            return true;
        }

        if (wizard is null) {
            return false;
        }

        // A dynamod of the player's shows it (only the ones that do not hide it reach here).
        var tag = Entity.Info?.m_zoneTag;
        if (wizard.DynamodSet?.Dynamods?.Any(d => !IsDespawnState(d.ModState)
                && string.Equals(d.ClientTag, tag, System.StringComparison.OrdinalIgnoreCase)) == true) {
            return true;
        }

        // A character the zone's own triggers bring out with a dynamod (the old Gretta Darkkettle, WC-ST05-NPC02, shown in
        // her house only while a player holds one of her old quests) is shown by that dynamod alone: the quests she offers
        // are retired ones, and offering them put a second Gretta next to the new one.
        if (ZoneTriggersShowIt()) {
            return InteractPersonaGoalComponent.HasPendingGoalFor(Entity, wizard);
        }

        return InteractPersonaGoalComponent.HasPendingGoalFor(Entity, wizard)
            || Entity.GetComponentOfType<InteractQuestOfferComponent>()?.GetServiceOptions(wizard).Any() == true
            // A quest step of the player's uses this object now.
            || Entity.GetComponentOfType<InteractQuestSelectComponent>()?.GetServiceOptions(wizard).Any() == true
            || SpeaksInQuestTalkFor(wizard);
    }

    private System.Tuple<int, List<QuestTemplate>> _talksHere;

    /// <summary>
    /// The character has a line in the talk of a quest another character here offers the player or the player holds:
    /// the game turns the camera to it as it speaks, so it must stand there. Mitsu, 2026-10-28: Duncan Grimwater speaks
    /// up while Suzie's brother offers The Shadow of Death Magic, and the camera showed an empty wall.
    /// </summary>
    private bool SpeaksInQuestTalkFor(Wizard wizard) {
        foreach (var quest in TalksHere()) {
            string name = quest.m_questName;
            if (Imlight.CoreLib.Game.Quests.QuestOptions.IsOff(name)) {
                continue;
            }

            if (wizard.HasQuest(name)) {
                return true;
            }

            if (wizard.HasCompletedQuest(name) && !Imlight.CoreLib.Game.Quests.QuestOptions.IsRepeatable(name)) {
                continue;
            }

            if (Imlight.CoreLib.Game.Madlibs.QuestMadlibs.GiverTemplateOf(quest) != 0
                && (quest.m_requirements is null || RequirementDispatcher.EvaluateRequirements(quest.m_requirements,
                    new QuestRequirementContext(quest.m_requirements, null, null, wizard, name)))) {
                return true;
            }
        }

        return false;
    }

    // The quests this character speaks in whose giver or another speaker is placed in this zone (not this character
    // alone: its own offers and steps are found above).
    private List<QuestTemplate> TalksHere() {
        var known = _talksHere;
        if (known is not null && known.Item1 == Imlight.CoreLib.Game.Quests.QuestOptions.Version) {
            return known.Item2;
        }

        var version = Imlight.CoreLib.Game.Quests.QuestOptions.Version;
        var self = (ulong) ((Entity.Template as GameObjectTemplate)?.m_templateID ?? 0);
        var placed = (Entity.Zone?.ZoneData?.m_objectList ?? [])
            .Where(o => o is not null)
            .Select(o => o.m_templateID.Full)
            .Where(id => id != self)
            .ToHashSet();
        var quests = Imlight.CoreLib.Game.Quests.QuestDialogSpeakers.QuestsSpokenIn(self)
            .Where(q => placed.Contains(Imlight.CoreLib.Game.Madlibs.QuestMadlibs.GiverTemplateOf(q))
                        || Imlight.CoreLib.Game.Quests.QuestDialogSpeakers.SpeakersOf(q).Overlaps(placed))
            .ToList();
        _talksHere = System.Tuple.Create(version, quests);

        return quests;
    }

    private bool? _zoneTriggersShowIt;

    // Whether a trigger of this zone has a dynamod that shows this object (by its zone tag).
    private bool ZoneTriggersShowIt() {
        if (_zoneTriggersShowIt is { } known) {
            return known;
        }

        var tag = Entity.Info?.m_zoneTag;
        var triggers = Entity.Zone?.TriggersByName;
        if (string.IsNullOrEmpty(tag) || triggers is null || triggers.Count == 0) {
            return false;
        }

        _zoneTriggersShowIt = triggers.Values.Any(t => t?.m_results?.m_results?.OfType<ResAddDynaMod>().Any(d => d.m_bShowsObject
            && string.Equals(d.m_dynaModClientTag, tag, System.StringComparison.OrdinalIgnoreCase)) == true);

        return _zoneTriggersShowIt.Value;
    }

    // Looked at again every few seconds while the player moves, so a quest step that starts brings its NPC out.
    private void ShowIfQuestCallsFor(IActorRef player, Wizard wizard) {
        var now = System.DateTime.UtcNow;
        if (_questCheckedAt.TryGetValue(player, out var last) && now - last < QUEST_CHECK_INTERVAL) {
            return;
        }

        _questCheckedAt[player] = now;
        wizard ??= _hiddenUntilQuest[player];
        if (QuestCallsFor(wizard)) {
            Reveal(player, wizard);
        }
    }

    // Looked at again every few seconds while the player moves, as for a quest-only object.
    private void ShowIfRequirementsMet(IActorRef player, CoreObject playerObj, Wizard wizard) {
        var now = System.DateTime.UtcNow;
        if (_questCheckedAt.TryGetValue(player, out var last) && now - last < QUEST_CHECK_INTERVAL) {
            return;
        }

        _questCheckedAt[player] = now;
        wizard ??= _waitingOnRequirements[player];
        var requirements = Entity.Info?.m_spawnRequirements;
        if (wizard is null || requirements is null || !IsEnabled
            || !RequirementDispatcher.EvaluateRequirements(requirements,
                new ZoneRequirementContext(requirements, player, null, wizard, Entity.ZoneRef))) {
            return;
        }

        _waitingOnRequirements.Remove(player);
        _questCheckedAt.Remove(player);
        _playersWithRequirementsMet[wizard] = player;
        // Out of reach, the move check sends it once the player comes near (they count as met now).
        _playersInRange.Remove(player);
        if (!_doesDistanceCheck || playerObj is null || IsInRadius(playerObj, _renderDistance)) {
            CreateObjectForPlayer(player);
            _playersInRange.Add(player);
        }
    }

    private void Reveal(IActorRef player, Wizard wizard) {
        _hiddenUntilQuest.Remove(player);
        _questCheckedAt.Remove(player);
        _joinedPlayers.Add(player);
        if (wizard is not null) {
            _playersWithRequirementsMet[wizard] = player;
        }

        CreateObjectForPlayer(player);
        _playersInRange.Add(player);
    }

    // The zone's script holds the object Off, and it was not placed that way.
    private bool TurnedOffByZone() {
        var tag = Entity.Info?.m_zoneTag;
        if (string.IsNullOrEmpty(tag) || Entity.Zone?.ScriptState is not { } script) {
            return false;
        }

        var state = script.GetObjectState(tag);

        return string.Equals(state, DESPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase)
               && !string.Equals(state, Entity.Info.m_startState, System.StringComparison.OrdinalIgnoreCase);
    }

    // The zone turned the object Off for everyone: every game lets it go, its collision with it, and nobody is sent it
    // again (joining, walking back into range, the enemy show check) until the zone turns it on.
    private void TakeAwayForZoneOff() {
        if (_offForZone) {
            return;
        }

        _offForZone = true;
        Timers.Cancel(SHOW_AGAIN_TIMER);
        if (Entity.ActiveGameObject is null) {
            return;
        }

        PlayerBroadcast(new GAME_5_PROTOCOL.MSG_REMOVEOBJECT {
            GameObjectID = Entity.ActiveGameObject.m_globalID
        });
        _playersInRange.Clear();
        _sentTo.Clear();
        _removedFromAllAt = System.DateTime.UtcNow;
        CancelPendingShows();
        Logger.Debug("Zone {0}: {1} turned off for the whole zone; taken from every game, collision and all.",
            Logger.Args(Entity.Zone?.ZonePath, Entity.Info?.m_zoneTag));
    }

    // An object with a state set (ObjectStateBehavior) has states of its own, and "On" may be one of them, in any case: the
    // World Tree's teleporter to the Altar Chamber is placed "Off" and a quest turns it "ON". Taken only as "show it",
    // the object was sent in its placed look and never drawn.
    private bool HasStates => Entity.Template?.m_behaviors?.Any(b => b is ObjectStateBehaviorTemplate) == true;

    private static bool IsDespawnState(string stateName) {
        // A dynamod with no state hides its object for the player, as "Off" does (client triggers use both).
        return string.IsNullOrEmpty(stateName)
            || stateName.Equals(DESPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase);
    }

    private void CreateObjectForPlayer(IActorRef player, bool evenIfOff = false) {
        if (player is null || (_offForZone && !evenIfOff)) {
            return;
        }

        // A dynamod took it from this wizard: nothing sends it back but a mod that shows it again (which takes the wizard
        // off that list first).
        if (_playerIgnoreBecauseDynamod.ContainsKey(player)) {
            Logger.Debug("Object {0} in {1}: not sent again to {2}, a dynamod hides it.",
                Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, player.Path.Name));
            return;
        }

        // A dynamod took it from this wizard: nothing sends it back but a mod that shows it again (which takes the wizard
        // off that list first).
        if (_playerIgnoreBecauseDynamod.ContainsKey(player)) {
            Logger.Debug("Object {0} in {1}: not sent again to {2}, a dynamod hides it.",
                Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, player.Path.Name));
            return;
        }

        // Taken from this game a moment ago: sent now, the game would drop it while it still lets the old copy go.
        var removed = _removedAt.TryGetValue(player, out var at) ? at : System.DateTime.MinValue;
        if (_removedFromAllAt > removed) {
            removed = _removedFromAllAt;
        }

        var wait = SHOW_AFTER_REMOVE_DELAY - (System.DateTime.UtcNow - removed);
        if (wait > System.TimeSpan.Zero) {
            _showPending.Add(player);
            // Counted as sent, so the enemy show check does not send it as well in the meantime.
            _sentTo.Add(player);
            Timers.StartSingleTimer($"{SHOW_AFTER_REMOVE_TIMER}{player.Path}",
                new ZONE_102_PROTOCOL.MSG_SHOWAFTERREMOVE { PlayerActor = player }, wait);

            return;
        }

        CancelPendingShow(player);
        SendObjectTo(player);
    }

    private void CancelPendingShow(IActorRef player) {
        if (player is not null && _showPending.Remove(player)) {
            Timers.Cancel($"{SHOW_AFTER_REMOVE_TIMER}{player.Path}");
        }
    }

    private void CancelPendingShows() {
        foreach (var player in _showPending.ToList()) {
            CancelPendingShow(player);
        }
    }

    private Vector3? UpdateSpot(IActorRef player) {
        if (!_lastSeen.TryGetValue(player, out var seen) || seen.Wizard is null) return null;
        var spot = InteractPersonaGoalComponent.ActiveGoalSpot(Entity, seen.Wizard);
        if (!spot.HasValue
            && QuestArrowGoals.GetExactActiveSpot(seen.Wizard) is { } exact
            && string.Equals(exact.Zone, Entity.Zone?.ZonePath, System.StringComparison.OrdinalIgnoreCase)
            && Entity.Info is not null
            && !string.IsNullOrEmpty(Entity.Info.m_zoneTag)
            && string.Equals(Entity.Info.m_zoneTag, exact.Tag, System.StringComparison.OrdinalIgnoreCase)) {
            spot = exact.Spot;
        }

        // A spot where the object already stands is no move. Zigi's House's EM-SecretEntrance stands at 0,0,0 and its step's
        // spot was its own placement: the server took it away and sent it again for nothing, right after the wizard
        // opened it, and the passage showed shut again.
        if (spot is { } wanted && Entity.ActiveGameObject is { } self
            && System.MathF.Abs(wanted.X - self.m_location.X) < 1f && System.MathF.Abs(wanted.Y - self.m_location.Y) < 1f) {
            spot = null;
        }

        var fullId = seen.Object?.m_globalID.Full;
        if (fullId is not null && spot.HasValue) Entity.PlayerSpots[fullId.Value] = spot.Value;
        else if (fullId is not null) Entity.PlayerSpots.TryRemove(fullId.Value, out _);
        return spot;
    }

    private void SyncSpot(IActorRef player) {
        var utcNow = System.DateTime.UtcNow;
        if (!_sentTo.Contains(player)
            || (_spotCheckedAt.TryGetValue(player, out var last) && utcNow - last < System.TimeSpan.FromSeconds(2))
            || !_lastSeen.TryGetValue(player, out var seen)
            || seen.Object is null) return;
        _spotCheckedAt[player] = utcNow;
        var hadSpot = Entity.PlayerSpots.ContainsKey(seen.Object.m_globalID.Full);
        if (UpdateSpot(player) is var moved && moved.HasValue != hadSpot) {
            Logger.Information("Object {0} in {1}: {2} for {3}, where the game's quest arrow puts it for their step.",
                Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, moved.HasValue ? $"moved to {moved.Value}" : "back at its own spot",
                    seen.Wizard?.CharId));
            DespawnObjectForPlayer(player);
            CreateObjectForPlayer(player);
        }
    }

    private void SendObjectTo(IActorRef player) {
        // Every path that sends this object one player at a time ends here: none sends it to a wizard a dynamod hides it from.
        if (player is null || _playerIgnoreBecauseDynamod.ContainsKey(player)) {
            if (player is not null) {
                Logger.Debug("Object {0} in {1}: not sent again to {2}, a dynamod hides it.",
                    Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, player.Path.Name));
            }

            return;
        }

        // Serialize the client object.
        var clientObj = Entity.GetClientObject();
        if (UpdateSpot(player) is { } spot) clientObj.m_location = spot;
        if (!_serializer.Serialize(clientObj, _propertyFlags, out var serializedData)) {
            Logger.Error("Failed to serialize object data.");

            return;
        }

        // Send object data to the player, unless the game built this object itself from its zone file and still has it: it
        // carries the game's own id, so a second copy would be one id twice (ClientCopies).
        var id = Entity.ActiveGameObject.m_globalID.Full;
        if (ClientCopies.Holds(player, id)) {
            Logger.Debug("Object {0} in {1}: {2}'s game built it itself ({3}); not sent again.",
                Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, player.Path.Name, id));
        }
        else {
            player.Tell(new GAME_5_PROTOCOL.MSG_NEWOBJECT { Data = serializedData });
            ClientCopies.Sent(player, id);
        }

        _sentTo.Add(player);
        LogMajid("sent to", player);

        foreach (var stateMsg in CreateCurrentStateMessages()) {
            player.Tell(stateMsg);
        }
    }

    private void CreateObjectForAllPlayers() {
        if (_offForZone) {
            return;
        }

        // Taken from everyone a moment ago (turned off and straight back on): each game gets it once it let the old go.
        if (System.DateTime.UtcNow - _removedFromAllAt < SHOW_AFTER_REMOVE_DELAY) {
            foreach (var player in _lastSeen.Keys.ToList()) {
                CreateObjectForPlayer(player);
            }

            return;
        }

        // Serialize the client object.
        var clientObj = Entity.GetClientObject();
        if (!_serializer.Serialize(clientObj, _propertyFlags, out var serializedData)) {
            Logger.Error("Failed to serialize object data.");

            return;
        }

        // A wizard a dynamod hides it from is left out: a broadcast to the whole zone would bring an object straight back
        // for a wizard whose quest took it away.
        // One the game builds itself goes player by player too: each game may or may not still have its own (ClientCopies).
        if (_playerIgnoreBecauseDynamod.Count > 0 || ClientBuiltObjects.IsClientBuiltId(Entity.ActiveGameObject.m_globalID.Full)) {
            foreach (var player in _lastSeen.Keys.Where(p => !_playerIgnoreBecauseDynamod.ContainsKey(p)).ToList()) {
                SendObjectTo(player);
            }

            return;
        }

        // Send object data to all players.
        PlayerBroadcast(new GAME_5_PROTOCOL.MSG_NEWOBJECT {
            Data = serializedData
        });
        _sentTo.UnionWith(_lastSeen.Keys);

        foreach (var stateMsg in CreateCurrentStateMessages()) {
            PlayerBroadcast(stateMsg);
        }
    }

    // The client builds an object in its template's default state, so the state the zone holds for it
    // (the placement's start state, or what a player or trigger changed since) is sent right after it. A dungeon sigil
    // pad from spiraldb-extra/ZoneObjects is sent its file's look as it is now (the Customs tab can change it while the
    // zone runs), through Glowy for the red Advanced Mode look: the client's new pad is Off, and Red is reached only
    // from Glowy.
    private List<GAME_5_PROTOCOL.MSG_ENTERSTATE> CreateCurrentStateMessages() {
        var look = Entity.Info is MinigameSigilInfo ? Core.ZoneObjects.LitStateOf(Entity.Info) : null;
        var state = look ?? Entity.Zone.ScriptState.GetObjectState(Entity.Info?.m_zoneTag);
        // A duel circle (a PvP battle circle, such as a house's) is built Off, so the game shows nothing on the floor;
        // with no state of its own it is sent lit, the same blue glow as a sigil pad.
        if (string.IsNullOrEmpty(state) && IsDuelCircle()) {
            state = Core.ZoneObjects.SIGIL_LIT_STATE;
        }

        if (IsDespawnState(state)) {
            return [];
        }

        string[] states = look is null ? [state] : Core.ZoneObjects.SigilStatePath(look);
        if (look is not null) {
            Logger.Debug("Dungeon sigil {0} (gid {1}): sent with state {2}.",
                Logger.Args(Entity.Info.m_zoneTag, Entity.ActiveGameObject.m_globalID.Full, string.Join(" then ", states)));
        }

        return [.. states.Select(s => new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = Entity.ActiveGameObject.m_globalID,
            State = StringHash.Compute(s),
            Data = new ByteString(),
        })];
    }

    private bool IsDuelCircle()
        => Entity.Info is CombatSigilObjectInfo circle
           && Sigils.SigilFactory.GetSigilTemplate(circle.m_sigilType) is PvPCombatSigilTemplate;

    // A player who is not to see an object the game built itself from its zone file: the game is told to remove its own copy.
    private void RemoveClientCopy(IActorRef player) {
        var id = Entity.ActiveGameObject.m_globalID.Full;
        if (!ClientCopies.Holds(player, id)) {
            return;
        }

        player.Tell(new GAME_5_PROTOCOL.MSG_REMOVEOBJECT { GameObjectID = id });
        Logger.Debug("Object {0} in {1}: {2}'s game built it itself ({3}); removed, as they are not to see it.",
            Logger.Args(Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, player.Path.Name, id));
    }

    private void DespawnObjectForPlayer(IActorRef player) {
        // Send object data to the player
        var despawnObjectMsg = new GAME_5_PROTOCOL.MSG_REMOVEOBJECT {
            GameObjectID = Entity.ActiveGameObject.m_globalID
        };
        player.Tell(despawnObjectMsg);
        _sentTo.Remove(player);
        _removedAt[player] = System.DateTime.UtcNow;
        CancelPendingShow(player);
    }

}