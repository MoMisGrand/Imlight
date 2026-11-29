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
 * COMBAT SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages player combat interactions, including duel mechanics, 
 * mount equipment, and post-combat state management.
 * 
 * USAGE EXAMPLE:
 * Internal service handling combat-related messages and player 
 * state transitions during battles.
 * 
 * NOTE:
 * - Handles duel entry, combat moves, and victory/defeat scenarios
 * - Manages mount equipment and unequipment during combat
 * - Implements no-aggro grace period after combat
 * 
 * TODO:
 * - Improve error handling for equipment transfers
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/14/2026
 */

using System;
using System.Collections.Generic;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.Cryptography;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class CombatService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const uint NO_AGGRO_EFFECT_STRINGID = 1618528611;

    // [Battle] NoAggroSeconds (live): how long monsters leave a wizard alone after a won battle. 0 = no wait. From 0
    // to 120.
    private static uint NoAggroSeconds => (uint) Math.Clamp(ConfigurationManager.GetValue("Battle.NoAggroSeconds", 12), 0, 120);

    /// <summary>
    /// Die = Delete mode: a character that is still dead when its battle ends is deleted.
    /// </summary>
    private static bool s_dieDelete => ConfigurationManager.GetValue("Die Delete.Enabled", false);

    private readonly CoreObjectSerializer _effectSerializer = new(
        behaviors: SerializerFlags.None
    );
    private readonly CoreObjectSerializer _itemSerializer = new(
        behaviors: SerializerFlags.None
    );

    private IActorRef _currentDuelActor;
    private bool _cheatInstantCinematics;
    private bool _cheatNoFizzle;
    private ulong _cachedMountId;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new CombatService(parentActor));

    protected override void OnDispose() {
        var message = new GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT();
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL))]
    private void RecieveDuelAdd(COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL message) {
        _currentDuelActor = message.DuelActor;

        if (_cheatInstantCinematics) {
            _currentDuelActor.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATINSTANTCINEMATICS {
                Enabled = true
            });
        }

        if (_cheatNoFizzle) {
            _currentDuelActor.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATNOFIZZLE {
                Enabled = true,
                Actor = SessionActor.ActorRef
            });
        }

        // Unequip mounts if the player has one equipped
        UnEquipMount();

        // A battle is fought in the wizard's own look: Play as Pet ends, and the pet comes back beside them.
        var wasPet = Commands.Protocols.CommandPetFormProtocol.End(GetActiveWizard(), SessionActor.ActorRef,
            SessionActor.GetZoneActor(), text => InformGameClient(text));
        if (wasPet) {
            HoldAtCircleAfterPetForm(message);
        }

        // Set the persistent location and orientation of the wizard
        var wizard = GetActiveWizard();
        wizard.IsInDuel = true;
        wizard.SetPersistentLocation(message.SlotPosition);

        // Orientation is given in radians. It must be converted to degrees and then to a byte.
        var orientationRadians = message.SlotOrientation;
        var orientationDegrees = (float) (orientationRadians * (180 / Math.PI));
        var orientation = (byte) (orientationDegrees / 360 * 256);
        wizard.SetPersistentOrientation(orientation);
    }

    // Turning back from the pet look resets the game's own walking state, which let a wizard who came into a battle as
    // their pet walk off their circle. The game is told again to walk to the circle and stand there, after the switch.
    private void HoldAtCircleAfterPetForm(COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL message) {
        var wizard = GetActiveWizard();
        var session = SessionActor.ActorRef;
        if (wizard is null || message.Duel is not { } duel) {
            return;
        }

        var gameObjectId = wizard.GameObjectID;
        var sigilId = duel.SigilId;
        var position = message.SlotPosition;
        var yaw = message.SlotOrientation;
        _ = System.Threading.Tasks.Task.Run(async () => {
            await System.Threading.Tasks.Task.Delay(400);
            session.Tell(new GAME_5_PROTOCOL.MSG_ENTERSTATE { GameObjectID = gameObjectId, State = StringHash.Compute("Sigil") });
            session.Tell(new WIZARD_12_PROTOCOL.MSG_AGGRO {
                GlobalID = gameObjectId,
                LocX = position.X,
                LocY = position.Y,
                LocZ = position.Z,
                Yaw = yaw,
                SigilGID = sigilId,
            });
            await System.Threading.Tasks.Task.Delay(900);
            session.Tell(new GAME_5_PROTOCOL.MSG_ENTERSTATE { GameObjectID = gameObjectId, State = StringHash.Compute("Stationary") });
        });
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_COMBATDEFEAT))]
    private void ReceiveCombatDefeat(COMBAT_106_PROTOCOL.MSG_COMBATDEFEAT message) {
        var wizard = GetActiveWizard();
        wizard.IsInDuel = false;
        _currentDuelActor = null;

        if (s_dieDelete && message.DiedInDuel && GetActiveAccount() is { } account) {
            var name = wizard.PlayerNameBehavior?.GetWizardName() ?? wizard.CharId.ToString();
            Logger.Information("Die = Delete: {Name} died in battle and will be deleted.", Logger.Args(name));
            SessionActor.ServerRef.Tell(new SERVER_100_PROTOCOL.MSG_DIEDELETE {
                AccountID = account.AccountId,
                CharacterID = wizard.CharId,
                CharacterName = name,
            });

            return;
        }

        EquipMountSubtle();
        Imlight.CoreLib.Game.Events.Deckathalon.OnDefeat(SessionActor.ActorRef, wizard);

        // In a Beastmoon arena the beast goes back to its team's base instead (Game/Battlegrounds/BeastCombat.cs).
        if (Imlight.CoreLib.Game.Battlegrounds.BeastCombat.HandleDefeat(wizard, SessionActor.ActorRef, SessionActor.GetZoneActor(),
                message.DiedInDuel)) {
            return;
        }

        // We've fled or have been defeated in this duel. Send us back to the world hub.
        var hubMsg = new ZONE_102_PROTOCOL.MSG_SENDTOHUB {
            DestinationZone = message.ExitZone,
            DestinationLocation = message.ExitLocation
        };
        TellOtherServices(hubMsg);
    }

    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATVICTORY))]
    private void ReceiveVictorySceneDone(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATVICTORY message) {
        // The client sends this when its victory scene is over; a PvP duel waits for it before it lets everyone go.
        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_PVPVICTORYSEEN { Actor = SessionActor.ActorRef });
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_PVPDUELENDED))]
    private void ReceivePvPDuelEnded(COMBAT_106_PROTOCOL.MSG_PVPDUELENDED message) {
        // A PvP duel grants no experience or loot and sends nobody to a hub; the director sends the players back.
        GetActiveWizard().IsInDuel = false;
        _currentDuelActor = null;
        EquipMount();
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_COMBATWIN))]
    private void ReceiveCombatVictory(COMBAT_106_PROTOCOL.MSG_COMBATWIN message) {
        GetActiveWizard().IsInDuel = false;
        _currentDuelActor = null;
        EquipMount();
        // A Beastmoon beast's health globe shows what the beast has left (Game/Battlegrounds/BeastCombat.cs).
        Imlight.CoreLib.Game.Battlegrounds.BeastCombat.ShowHealth(GetActiveWizard(), SessionActor.ActorRef);
        // Creatures leave a wizard alone for [Battle] NoAggroSeconds (default 12) after a won battle; one touched then
        // starts the next battle the moment it ends.
        var noAggroSeconds = NoAggroSeconds;
        if (noAggroSeconds > 0) {
            RemoveNoAggroEffect();
            SetNoAggroGrace(noAggroSeconds);

            // Send a message to ourselves to end the no aggro grace period.
            var noAggroGraceOverMsg = new COMBAT_106_PROTOCOL.MSG_NOAGGROGRACEOVER();
            Timers.StartSingleTimer(
                "NoAggroGraceOver",
                noAggroGraceOverMsg,
                TimeSpan.FromSeconds(noAggroSeconds));
        }

        // Gain 3 XP per pip used in the duel.
        var usedPips = message.UsedPips;
        var xpGained = usedPips * 3;

        var msg = new CHARACTER_103_PROTOCOL.MSG_GAINXP {
            XP = xpGained,
        };
        TellOtherServices(msg);

        PetCombatXp.Award(SessionActor.ActorRef, GetActiveGameObject(), GetActiveWizard());

        GrantMobLoot(message.MobLootKeys ?? message.MobTemplateIds, Math.Max(1, message.AllyCharIds?.Length ?? 1), message.CountedRounds);
        // A pet worn that is Ancient or older can find a Pet Talent Token.
        Imlight.CoreLib.Game.Pet.PetTokens.GrantBattleDrop(SessionActor.ActorRef, GetActiveWizard());
        TeachSpellAfterBattle();
        Imlight.CoreLib.Game.Events.Deckathalon.OnWin(SessionActor.ActorRef, GetActiveWizard(), message.MobLootKeys ?? message.MobTemplateIds,
            message.CountedRounds);
        // The Scroll of Fortune and the other events count each creature beaten (ClassProjects.cs).
        Imlight.CoreLib.Game.Events.ClassProjects.CreaturesBeaten(SessionActor.ActorRef, GetActiveWizard(), message.MobTemplateIds);
        // Monsters beaten in a Beastmoon arena give Battle Coins, Lunari and Hunter's Moonstones (Game/Battlegrounds).
        Imlight.CoreLib.Game.Battlegrounds.BeastRewards.BattleWon(SessionActor.ActorRef, GetActiveWizard(), message.MobTemplateIds,
            SessionActor.GetZoneActor(), Math.Max(1, message.AllyCharIds?.Length ?? 1));
        MarkDungeonCompleted(message.MobTemplateIds);
    }

    // A boss beaten in a dungeon, raid or private copy finishes that room of it: leaving gives no Dungeon Recall.
    private void MarkDungeonCompleted(ulong[] mobTemplateIds) {
        var wizard = GetActiveWizard();
        if (wizard is null || string.IsNullOrEmpty(wizard.Zone) || mobTemplateIds is null
            || !Imlight.CoreLib.Game.World.DungeonRecall.IsInDungeon(wizard.CharId)
            || !System.Linq.Enumerable.Any(mobTemplateIds, TamedDrops.IsBoss)) {
            return;
        }

        var owner = Imlight.CoreLib.Game.World.ZoneInstanceOwners.TryGetOwner(wizard.CharId, wizard.Zone, out var assigned)
            ? assigned
            : wizard.CharId;
        Imlight.CoreLib.Game.World.DungeonRecall.MarkCompleted(owner, wizard.Zone);
    }

    private void TeachSpellAfterBattle() {
        // Randomizer mode: a win can teach a random battle spell from anywhere in the game.
        var wizard = GetActiveWizard();
        if (Randomization.Randomizer.PickSpellAfterBattle(wizard) is not { } pick) {
            return;
        }

        var result = Imlight.CoreLib.Game.Spells.SpellTeacher.TryTeach(SessionActor.ActorRef, wizard, pick.TemplateId, randomize: false);
        if (result == Imlight.CoreLib.Game.Spells.SpellTeachResult.Learned) {
            InformGameClient($"Randomizer: you learned {pick.Name} from that battle!");
        }
    }

    private void GrantMobLoot(ulong[] defeatedMobTemplateIds, int wizards, int rounds) {
        // Rolls and grants drop-table loot for the defeated mobs (raw template ids). Each mob's tables
        // come from NpcDropTableCollection; a single roll across all of a mob's tables yields one combined
        // loot popup for that mob.
        if (defeatedMobTemplateIds is not { Length: > 0 }) {
            return;
        }

        var wizard = GetActiveWizard();
        var playerRef = SessionActor.ActorRef;
        var playerObj = GetActiveGameObject();

        // Every creature Wizard404 lists drops for has its tables (2026-10-30, tools/mob-drops/make_mob_drops.py): the
        // gold of each of its game loot tables, and per table and kind of drop (gear, treasure cards, reagents...) one item
        // at DropOdds.json's chance for its rank. Before, only the gauntlet creatures and a few bosses had any, so most
        // creatures dropped gold alone. Malistaire the Undying's are from Wizard101 Central (spiraldb-extra/NpcDropTable).
        foreach (var key in defeatedMobTemplateIds) {
            // A custom (Customs.cs) drops its own Drops when it names any, else its creature's.
            // A boss of the Bosses tab (BossOverrides) can name its own Drops too.
            var templateId = Imlight.CoreLib.Game.Combat.Customs.BaseOf(key);
            var changes = Imlight.CoreLib.Game.Combat.BossOverrides.For(key);
            var customDrops = changes?.Drops;
            string[] tables = customDrops is { Count: > 0 } ? [.. customDrops]
                : NpcDropTableCollection.TryGetDropTable(templateId, out var npcDropTable) ? npcDropTable.DropTableNames.ToArray()
                // An Advanced Mode copy (Adv_...) with no table of its own drops like its normal creature.
                : NpcDropTableCollection.TryGetDropTable(Imlight.CoreLib.Game.World.AdvancedMode.NormalCreatureOf(templateId), out var normalDropTable)
                    ? normalDropTable.DropTableNames.ToArray()
                : [];

            // Tamed Drops: a boss's loot follows how many rounds the battle took, with account-wide pity.
            Imlight.CoreLib.WizardData.Models.World.DropTableResult loot = null;
            if (tables.Length > 0 && TamedDrops.AppliesTo(templateId, customDrops is { Count: > 0 })) {
                try {
                    loot = TamedDrops.Roll(tables, key, rounds, playerRef, playerObj, wizard, out var note);
                    if (note is not null) {
                        InformGameClient(note);
                    }
                }
                catch (Exception e) {
                    Logger.Error("Tamed Drops failed for {0}, rolling normally: {1}", Logger.Args(key, e));
                }
            }

            if (loot is null) {
                loot = tables.Length > 0
                    ? DropTableRoller.Roll(tables, playerRef, playerObj, wizard)
                    : new Imlight.CoreLib.WizardData.Models.World.DropTableResult();
            }

            // Every defeated monster drops some gold, more for higher levels and bosses.
            if (loot.GoldAmount <= 0) {
                loot.GoldAmount = BattleGold(templateId);
            }

            CreatureRewards(key, changes, loot, wizards, wizard);

            if (loot.HasRewards) {
                LootGranter.GrantAndDisplay(playerRef, wizard, loot);
            }
        }
    }

    /// <summary>
    /// The XP and gold the app set for a creature or custom (BossOverrides XP, GoldMin, GoldMax, RewardShared): they
    /// replace what its drop tables and the game give, each only when it is set.
    /// </summary>
    private static void CreatureRewards(ulong key, Imlight.CoreLib.Game.Combat.BossOverrides.BossOverride changes,
        Imlight.CoreLib.WizardData.Models.World.DropTableResult loot, int wizards, Wizard wizard) {
        if (changes is null || (changes.XP is null && changes.GoldMin is null && changes.GoldMax is null)) {
            return;
        }

        var split = changes.RewardShared == true ? Math.Max(1, wizards) : 1;
        if (changes.XP is { } xp) {
            loot.ExperienceAmount = Math.Max(0, xp) / split;
        }

        if (changes.GoldMin is not null || changes.GoldMax is not null) {
            var min = Math.Max(0, changes.GoldMin ?? changes.GoldMax ?? 0);
            var max = Math.Max(min, changes.GoldMax ?? min);
            loot.GoldAmount = Random.Shared.Next(min, max + 1) / split;
        }

        var name = Imlight.CoreLib.Game.Combat.Customs.IsCustom(key)
            ? $"custom {Imlight.CoreLib.Game.Combat.Customs.IdOf(key)}"
            : $"creature {key}";
        Logger.Information("Custom reward | {0} gives {1}: {2} XP, {3} gold{4}.", Logger.Args(
            name, wizard.PlayerNameBehavior?.GetWizardName() ?? wizard.CharId.ToString(), loot.ExperienceAmount, loot.GoldAmount,
            split > 1 ? $" (shared by {split} wizards)" : ""));
    }

    private static int BattleGold(ulong mobTemplateId) {
        var npc = System.Linq.Enumerable.FirstOrDefault(System.Linq.Enumerable.OfType<NPCBehaviorTemplate>(
            (Imlight.CoreLib.Shared.Resources.CoreObjectFactory.GetCoreTemplate(mobTemplateId) as GameObjectTemplate)?.m_behaviors
            ?? []));
        var level = Math.Max(1, npc?.m_nLevel ?? 1);
        var gold = Random.Shared.Next(level * 3, level * 6 + 1) + 5;

        return npc?.IsBoss() == true ? gold * 3 : gold;
    }

    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATDRAW))]
    private void ReceiveCombatDraw(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATDRAW message) {
        if (_currentDuelActor == null) {
            return;
        }

        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATDRAW {
            Actor = SessionActor.ActorRef
        };
        _currentDuelActor.Tell(msg);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATINSTAWIN))]
    private void ReceiveCheatInstaWin(COMBAT_106_PROTOCOL.MSG_CHEATINSTAWIN message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a duel.");

            return;
        }

        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATDRAWCARDS))]
    private void ReceiveCheatDrawCards(COMBAT_106_PROTOCOL.MSG_CHEATDRAWCARDS message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a battle.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATDELAYCAST))]
    private void ReceiveCheatDelayCast(COMBAT_106_PROTOCOL.MSG_CHEATDELAYCAST message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a battle.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATANNOUNCE))]
    private void ReceiveCheatAnnounce(COMBAT_106_PROTOCOL.MSG_CHEATANNOUNCE message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a battle.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATTURNORDER))]
    private void ReceiveCheatTurnOrder(COMBAT_106_PROTOCOL.MSG_CHEATTURNORDER message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a battle.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATJOINME))]
    private void ReceiveCheatJoinMe(COMBAT_106_PROTOCOL.MSG_CHEATJOINME message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a battle.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATGIVEPIPS))]
    private void ReceiveCheatGivePips(COMBAT_106_PROTOCOL.MSG_CHEATGIVEPIPS message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a battle.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    // The game's pet Will Cast button. PetCastingSpell's layout is not in the game files, so it is logged in full.
    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_PETWILLCAST))]
    private void ReceivePetWillCast(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_PETWILLCAST message) {
        byte[] data = message.PetCastingSpell;
        Logger.Information("Session {0} | Pet Will Cast button: Target {1}, PetCastingSpell ({2} bytes) {3}",
            Logger.Args(SessionActor.SessionID, message.Target, data?.Length ?? 0, data is null ? "" : Convert.ToHexString(data)));
        if (_currentDuelActor is null) {
            return;
        }

        _currentDuelActor.Tell(new COMBAT_106_PROTOCOL.MSG_PETWILLCASTREQUEST {
            GameData = data, Target = message.Target, Actor = SessionActor.ActorRef,
        });
    }

    // The game's Dismiss button on the wizard's minion.
    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_DISMISS_SUMMON))]
    private void ReceiveDismissSummon(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_DISMISS_SUMMON message) {
        Logger.Information("Session {0} | Dismiss button on the minion in circle {1}.",
            Logger.Args(SessionActor.SessionID, message.Subcircle));
        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_DISMISSMINION {
            Subcircle = message.Subcircle, Actor = SessionActor.ActorRef,
        });
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_PETWILLCASTREQUEST))]
    private void ReceivePetWillCastRequest(COMBAT_106_PROTOCOL.MSG_PETWILLCASTREQUEST message) {
        if (_currentDuelActor is null) {
            InformGameClient("Will Casts work in a battle. Out of one, .willcast lists your pet's Will Casts and .willcast unlock unlocks them.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_SETARCHMASTERYSCHOOL))]
    private void ReceiveSetArchmasterySchool(COMBAT_106_PROTOCOL.MSG_SETARCHMASTERYSCHOOL message) {
        // Out of battle the deck keeps it for the next one (SpellBookService saved it).
        if (_currentDuelActor is null) {
            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATMASTERY))]
    private void ReceiveCheatMastery(COMBAT_106_PROTOCOL.MSG_CHEATMASTERY message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a battle.");

            return;
        }

        message.Actor = SessionActor.ActorRef;
        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLECINEMATICS))]
    private void ReceiveCheatToggleCinematics(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLECINEMATICS message) {
        _cheatInstantCinematics = !_cheatInstantCinematics;

        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATINSTANTCINEMATICS {
            Enabled = _cheatInstantCinematics
        });

        InformGameClient(_cheatInstantCinematics
            ? "Instant spell cinematics enabled for your duels."
            : "Instant spell cinematics disabled for your duels.");
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLENOFIZZLE))]
    private void ReceiveCheatToggleNoFizzle(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLENOFIZZLE message) {
        _cheatNoFizzle = !_cheatNoFizzle;

        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATNOFIZZLE {
            Enabled = _cheatNoFizzle,
            Actor = SessionActor.ActorRef
        });

        InformGameClient(_cheatNoFizzle
            ? "Spell fizzling disabled for your duels."
            : "Spell fizzling enabled for your duels.");
    }

    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATMOVE))]
    private void ReceiveCombatMove(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATMOVE message) {
        if (_currentDuelActor == null) {
            // A move can arrive after the duel has ended (e.g. COMBATWIN or COMBATDEFEAT already cleared it).
            Logger.Debug("Session {SessionId} sent a combat move with no active duel; dropping it.",
                Logger.Args(SessionActor.SessionID));

            return;
        }

        // The spell target given by the client is logarithmic. We need to convert it to a linear scale.
        // If it's a single-bit power of 2, convert to 0-based circle slot. Otherwise keep raw value.
        // Check SpellTarget before Log2, because Log2(0) results in -Infinity!
        uint actualSelection;
        if (message.SpellTarget > 0 && (message.SpellTarget & (message.SpellTarget - 1)) == 0) {
            actualSelection = (uint) Math.Log2(message.SpellTarget);
        }
        else {
            actualSelection = message.SpellTarget;
        }

        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE {
            Actor = SessionActor.ActorRef,
            MoveType = message.MoveType,
            SpellSelection = message.SpellSelection,
            SpellTarget = actualSelection,
            RawSpellTarget = message.SpellTarget,
            TimeLeft = message.TimeLeft,
            ShadowPactTarget = message.ShadowPactTarget, // -1 (If not used(?))
            SelectedTieredSpellID = message.SelectedTieredSpellID
        };

        _currentDuelActor.Tell(msg);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_NOAGGROGRACEOVER))]
    private void ReceiveNoAggroGraceOver()
        => RemoveNoAggroEffect();

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT))]
    private void ReceiveClientDisconnect(GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT message) {
        if (_currentDuelActor != null) {
            GetActiveWizard().IsInDuel = false;
        }
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_QUERY_LOGOUT))]
    private void ReceiveQueryLogout(GAME_5_PROTOCOL.MSG_QUERY_LOGOUT message) {
        if (_currentDuelActor != null) {
            GetActiveWizard().IsInDuel = false;
        }
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    [MessageHandler(typeof(TUTORIAL_108_PROTOCOL.MSG_TUTORIALREBUILDDUELHAND))]
    private void ReceiveTutorialRebuildDuelHand(TUTORIAL_108_PROTOCOL.MSG_TUTORIALREBUILDDUELHAND message) {
        // Sender is forced to SessionActor.ActorRef so the duel matches it to this player's sub-circle; null out
        // of combat is a harmless no-op.
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    [MessageHandler(typeof(TUTORIAL_108_PROTOCOL.MSG_TUTORIALGRANTPIPS))]
    private void ReceiveTutorialGrantPips(TUTORIAL_108_PROTOCOL.MSG_TUTORIALGRANTPIPS message) {
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    private void EquipMount() {
        if (_cachedMountId == 0) {
            // We don't have a cached mount.
            return;
        }

        var wizard = GetActiveWizard();
        if (!wizard.InventoryBehavior.HasItem(_cachedMountId)) {
            _cachedMountId = 0;

            return;
        }

        var wizEquipmentBehavior = wizard.EquipmentBehavior;
        var slot = wizEquipmentBehavior.GetSlotOfItem(_cachedMountId);

        // We can discard the removed effects because we know for sure they are not present.
        if (!wizard.InventoryToEquipmentTransfer(_cachedMountId, out var addedEffects, out var _)) {
            // If this fails, there is perhaps desync between the server and the client.
            // Send a message to the client to assure them that the server does not have the item equipped.
            SendUnequipItem("Mount", slot, _cachedMountId);

            Logger.Warning("Equip failed on item {0}", Logger.Args(_cachedMountId));
            return;
        }

        var item = wizEquipmentBehavior.GetItemInSlot(EquipmentSlotType.Mount);

        SendAddEffects(addedEffects);
        BroadcastEquipItem(item);
        _cachedMountId = 0;
        SyncPetForMount();
    }

    private void EquipMountSubtle() {
        // If we have a cached mount, equip it.
        // Don't inform the client of it.
        if (_cachedMountId == 0) {
            return;
        }

        var wizard = GetActiveWizard();
        if (!wizard.InventoryBehavior.HasItem(_cachedMountId)) {
            _cachedMountId = 0;

            return;
        }

        if (!wizard.InventoryToEquipmentTransfer(_cachedMountId, out var addedEffects, out var _)) {
            Logger.Warning("Equip failed on item {0}", Logger.Args(_cachedMountId));
            return;
        }

        var item = wizard.EquipmentBehavior.GetItemInSlot(EquipmentSlotType.Mount);

        SendAddEffects(addedEffects);
        if (item != null) {
            BroadcastEquipItem(item);
        }

        _cachedMountId = 0;
        SyncPetForMount();
    }

    private void SyncPetForMount() {
        if (EquipmentService.HidePetWhileMounted) {
            SessionActor.ActorRef.Tell(new SERVICE_101_PROTOCOL.MSG_SYNC_PET_FOR_MOUNT());
        }
    }

    private void UnEquipMount() {
        var wizard = GetActiveWizard();
        var wizEquipmentBehavior = wizard.EquipmentBehavior;

        var item = wizEquipmentBehavior.GetItemInSlot(EquipmentSlotType.Mount);
        if (item == null) {
            // We don't have a mount equipped.
            return;
        }

        _cachedMountId = item.m_globalID;
        var slot = wizEquipmentBehavior.GetSlotOfItem(_cachedMountId);

        if (!wizard.EquipmentToInventoryTransfer(_cachedMountId, out var removedEffects)) {
            // If this fails, there is perhaps desync between the server and the client.
            // Send a message to the client to assure them that the server does not have the item equipped.
            SendUnequipItem("Mount", slot, _cachedMountId);

            Logger.Warning("Unequip failed on item {0}", Logger.Args(_cachedMountId));
            return;
        }

        SendRemoveEffects(removedEffects);
        BroadcastUnequipItem(slot);
        SyncPetForMount();
    }

    private void BroadcastEquipItem(WizClientObjectItem item) {
        // Confirm the server-side equip to this player so its local equipment state is restored too.
        SendToSocket(new GAME_5_PROTOCOL.MSG_EQUIPITEM() {
            ItemID = item.m_globalID,
            SlotName = "Mount",
            IsEquip = 1
        });

        // Serialize item and broadcast equip action using the same mask as normal equipment changes.
        var pubItem = ItemHelper.GetPublicItem(item);

        if (!_itemSerializer.Serialize(pubItem, 1, out var data)) {
            Logger.Error("Failed to serialize item {0}", Logger.Args(item.m_globalID));

            return;
        }
        ZoneBroadcast(new GAME_5_PROTOCOL.MSG_EQUIPMENTBEHAVIOR_PUBLICEQUIPITEM() {
            GlobalID = GetActiveGameObject().m_globalID,
            SerializedInfo = data
        }, false);
    }

    private void SendUnequipItem(ByteString slotName, byte slot, ulong itemId) {
        SendToSocket(new GAME_5_PROTOCOL.MSG_EQUIPITEM() {
            ItemID = itemId,
            SlotName = slotName,
            IsEquip = 0
        });

        BroadcastUnequipItem(slot);
    }

    private void BroadcastUnequipItem(byte slot) {
        ZoneBroadcast(new GAME_5_PROTOCOL.MSG_EQUIPMENTBEHAVIOR_PUBLICUNEQUIPITEM() {
            GlobalID = GetActiveGameObject().m_globalID,
            IndexToRemove = slot
        }, false);
    }

    private void SendAddEffects(List<GameEffectBase> effects) {
        if (effects is null || effects.Count == 0) {
            return;
        }

        // This may fail since it is accessed immediately after attach. This means the CharacterService
        // hasn't had enough time to set its Wizard reference yet.
        var wizardObj = GetActiveGameObject();
        if (wizardObj is null) {
            wizardObj = GetActiveWizard()?.GetInitializedGameObject();

            if (wizardObj is null) {
                Logger.Error("Failed to get wizard object for adding effects.");
                return;
            }
        }

        var charObjId = wizardObj.m_globalID;

        foreach (var effect in effects) {
            var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
            if (!_effectSerializer.Serialize(effect, flags, out var effectSerializedData)) {
                Logger.Error("Failed to serialize effect {0}", Logger.Args(effect.m_effectNameID));

                continue;
            }

            SendToSocket(new GAME_5_PROTOCOL.MSG_ADDEFFECT() {
                GameObjectID = charObjId,
                EffectData = effectSerializedData
            });
        }
    }

    private void SendRemoveEffects(List<GameEffectBase> effects) {
        var charObjId = GetActiveGameObject().m_globalID;

        foreach (var effect in effects) {
            SendToSocket(new GAME_5_PROTOCOL.MSG_REMOVEEFFECT() {
                GameObjectID = charObjId,
                EffectNameID = effect.m_effectNameID,
                InternalID = effect.m_internalID,
            });
        }
    }

    private void SetNoAggroGrace(uint seconds) {
        var wizard = GetActiveWizard();
        var charObjId = GetActiveGameObject().m_globalID;
        var effectInternalId = wizard.NextEffectId();

        var epoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var endTime = epoch + seconds;

        var effect = new NamedEffect {
            m_effectNameID = NO_AGGRO_EFFECT_STRINGID,
            m_internalID = effectInternalId,
            m_endTime = (uint) endTime,
            m_overrideName = "NoAggro"
        };

        wizard.GameEffects.Add(effect);
        wizard.IsInCombatGrace = true;

        if (!_effectSerializer.Serialize(effect, PropertyFlags.Prop_Transmit, out var effectSerializedData)) {
            Logger.Error("Failed to serialize effect {0}", Logger.Args(effect.m_effectNameID));

            return;
        }

        SendToSocket(new GAME_5_PROTOCOL.MSG_ADDEFFECT() {
            GameObjectID = charObjId,
            EffectData = effectSerializedData
        });
    }

    private void RemoveNoAggroEffect() {
        var wizard = GetActiveWizard();
        var charObjId = GetActiveGameObject().m_globalID;

        var effect = wizard.GameEffects.Find(e => e.m_effectNameID == NO_AGGRO_EFFECT_STRINGID);
        if (effect is null) {
            return;
        }

        wizard.GameEffects.Remove(effect);
        wizard.IsInCombatGrace = false;

        SendToSocket(new GAME_5_PROTOCOL.MSG_REMOVEEFFECT() {
            GameObjectID = charObjId,
            EffectNameID = effect.m_effectNameID,
            InternalID = effect.m_internalID,
        });
    }

}
