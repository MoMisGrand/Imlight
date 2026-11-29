/*
 * Imlight
 * Copyright (C) 2026 Niduus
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
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Tools;

/// <summary>
/// What the overlay's minimap can show in each running zone: every creature, boss, NPC, sigil, door and chest, noted
/// when its entity loads and dropped when it stops. Positions are read live from the objects, so a walking mob moves on
/// the map. Read by <see cref="OverlayMinimap"/>; nothing here changes the game.
/// </summary>
internal static class MinimapIndex {

    internal const string MOB = "mob";
    internal const string BOSS = "boss";
    internal const string NPC = "npc";
    internal const string SIGIL = "sigil";
    internal const string DOOR = "door";
    internal const string CHEST = "chest";
    // Health and mana wisps: for a server-played wizard that needs to heal, and on the overlay's map.
    internal const string WISP_HEALTH = "wisp-health";
    internal const string WISP_MANA = "wisp-mana";
    // A battle circle: on the map only while a battle runs on it.
    internal const string BATTLE = "battle";

    /// <summary>One thing on the map: what kind it is, its name, and the live object whose spot it shows.</summary>
    internal sealed record Mark(string Kind, string Name, ulong Template, string[] Adjectives, CoreObject Object, int Level) {

        /// <summary>The entity, to ask whether a wizard's game is shown it (RenderComponent.ShownTo).</summary>
        internal ZoneEntity Entity { get; init; }

        /// <summary>A door's destination zone (empty for anything else), for the Quest Tracker's way.</summary>
        internal string To { get; init; } = "";

        /// <summary>
        /// Where a door lands in its destination zone: a named spot of that zone or "x,y,z,yaw" (empty when unknown), so a
        /// door within the same area (Triton Avenue's "To Triton Avenue" pads) is a teleporter the way finders can use.
        /// </summary>
        internal string ToLoc { get; init; } = "";

        /// <summary>
        /// What an NPC does for players (shop, trainer, potions, bank, Bazaar...), empty for anyone else: so the minimap
        /// can show where each shop and trainer is.
        /// </summary>
        internal string Job { get; init; } = "";

    }

    private static readonly ConcurrentDictionary<IActorRef, ConcurrentDictionary<ZoneEntity, Mark>> s_zones = new();

    // Battle circles, kept apart from the marks above so the server's own wizards never mistake one for a thing to walk to:
    // only the overlay's minimap reads them (Battles).
    private static readonly ConcurrentDictionary<IActorRef, ConcurrentDictionary<ZoneEntity, CombatDuelComponent>> s_battles = new();

    /// <summary>The battle circles in the zone run by <paramref name="zone"/> with a battle going on now, and where each is.</summary>
    internal static List<(ZoneEntity Entity, CoreObject Object)> Battles(IActorRef zone)
        => zone is not null && s_battles.TryGetValue(zone, out var circles)
            ? [.. circles.Where(c => c.Value.IsDuelActive && c.Key.ActiveGameObject is not null).Select(c => (c.Key, c.Key.ActiveGameObject))]
            : [];

    /// <summary>The marks in the zone run by <paramref name="zone"/> (a copy, safe to walk).</summary>
    internal static List<Mark> In(IActorRef zone)
        => zone is not null && s_zones.TryGetValue(zone, out var marks) ? [.. marks.Values] : [];

    /// <summary>An entity finished loading (on its own thread): noted when it is something a map shows.</summary>
    internal static void Loaded(ZoneEntity entity) {
        try {
            if (entity?.ActiveGameObject is null || entity.ZoneRef is null) {
                return;
            }

            if (entity.GetComponentOfType<CombatDuelComponent>() is { } duel) {
                s_battles.GetOrAdd(entity.ZoneRef, _ => new ConcurrentDictionary<ZoneEntity, CombatDuelComponent>(ReferenceEqualityComparer.Instance))[entity] = duel;
                return;
            }

            if (Describe(entity) is not { } described) {
                return;
            }

            s_zones.GetOrAdd(entity.ZoneRef, _ => new ConcurrentDictionary<ZoneEntity, Mark>(ReferenceEqualityComparer.Instance))[entity] = described with { Entity = entity };
        }
        catch (Exception ex) {
            Logger.Debug("Minimap: could not note an object: {0}", Logger.Args(ex.Message));
        }
    }

    /// <summary>An entity stopped: it leaves the map.</summary>
    internal static void Stopped(ZoneEntity entity) {
        if (entity?.ZoneRef is { } at && s_battles.TryGetValue(at, out var circles)) {
            circles.TryRemove(entity, out _);
            if (circles.IsEmpty) {
                s_battles.TryRemove(new KeyValuePair<IActorRef, ConcurrentDictionary<ZoneEntity, CombatDuelComponent>>(at, circles));
            }
        }

        if (entity?.ZoneRef is { } zone && s_zones.TryGetValue(zone, out var marks)) {
            marks.TryRemove(entity, out _);
            if (marks.IsEmpty) {
                s_zones.TryRemove(new KeyValuePair<IActorRef, ConcurrentDictionary<ZoneEntity, Mark>>(zone, marks));
            }
        }
    }

    private static Mark Describe(ZoneEntity entity) {
        if (entity.Template is not GameObjectTemplate template) {
            return null;
        }

        var adjectives = (template.m_adjectiveList ?? []).Select(a => (string) a).Where(a => !string.IsNullOrEmpty(a)).ToArray();
        var id = (ulong) template.m_templateID;
        if (entity.GetComponentOfType<NpcComponent>() is { } npc) {
            var name = npc.NameOverride ?? NameOf(template);
            if (npc.IsMonster) {
                return new Mark(npc.IsBossMonster ? BOSS : MOB, name, id, adjectives, entity.ActiveGameObject, npc.Level);
            }

            return name.Length == 0 ? null : new Mark(NPC, name, id, adjectives, entity.ActiveGameObject, 0) { Job = JobOf(entity) };
        }

        if (entity.GetComponentOfType<InteractDungeonSigilComponent>() is { } sigil) {
            var key = sigil.NpcNameKey;
            var where = string.IsNullOrEmpty(key) ? "" : Locale.GetEnglishName(key);

            return new Mark(SIGIL, string.IsNullOrWhiteSpace(where) ? "Sigil" : where.Trim(), id, adjectives, entity.ActiveGameObject, 0) { To = sigil.DestinationZoneName };
        }

        if (entity.GetComponentOfType<InteractDoorTeleportComponent>() is { } door) {
            var to = door.DestinationZone();

            return new Mark(DOOR, to.Length == 0 ? "Door" : "To " + World.ZoneNames.Shown(to), id, adjectives, entity.ActiveGameObject, 0) {
                To = to, ToLoc = door.DestinationLoc(),
            };
        }

        if (entity.GetComponentOfType<StreetTeleporterComponent>() is not null || entity.GetComponentOfType<WorldTeleportDoorComponent>() is not null
            || entity.GetComponentOfType<CustomTeleporterComponent>() is not null) {
            var name = NameOf(template);

            return new Mark(DOOR, name.Length == 0 ? "Teleporter" : name, id, adjectives, entity.ActiveGameObject, 0);
        }

        // A clickable thing whose teleport the game leaves blank, with its landing stored under its name (spiraldb-extra
        // DungeonTeleports, as ResTeleportHandler reads it): a door like any other, so the way finders know it. The Tower
        // Archives' Crystal Vortex is the only way onto the Tower 11 platform, and no bot knew it was a way at all
        // (2026-11-20).
        if (entity.GetComponentOfType<InteractObjectStateComponent>() is not null && StoredTeleport(entity) is { } stored) {
            var to = ((string) stored.m_destinationZone).Trim();

            return new Mark(DOOR, "To " + World.ZoneNames.Shown(to), id, adjectives, entity.ActiveGameObject, 0) {
                To = to, ToLoc = ((string) stored.m_destinationLoc ?? "").Trim(),
            };
        }

        if (entity.GetComponentOfType<WispHealthComponent>() is not null) {
            return new Mark(WISP_HEALTH, "Health wisp", id, adjectives, entity.ActiveGameObject, 0);
        }

        if (entity.GetComponentOfType<WispManaComponent>() is not null) {
            return new Mark(WISP_MANA, "Mana wisp", id, adjectives, entity.ActiveGameObject, 0);
        }

        if (entity.GetComponentOfType<SilverChestComponent>() is not null) {
            return new Mark(CHEST, "Silver chest", id, adjectives, entity.ActiveGameObject, 0);
        }

        if (entity.GetComponentOfType<WoodenChestComponent>() is not null) {
            return new Mark(CHEST, "Wooden chest", id, adjectives, entity.ActiveGameObject, 0);
        }

        return null;
    }

    // The stored teleport named like the entity (its zone tag, else its object name), when it names where it goes.
    private static ResTeleport StoredTeleport(ZoneEntity entity) {
        string name = entity.Info?.m_zoneTag is { Length: > 0 } tag ? tag : (entity.Template as GameObjectTemplate)?.m_objectName.ToString();
        if (string.IsNullOrEmpty(name) || entity.Zone?.ZonePath is not { Length: > 0 } zone) {
            return null;
        }

        var stored = WizardData.Collections.ZoneDataCollection.GetZoneData(zone)?.Teleports?
            .FirstOrDefault(t => string.Equals(t?.TriggerName, name, StringComparison.Ordinal))?.Teleport;

        return string.IsNullOrWhiteSpace(stored?.m_destinationZone) ? null : stored;
    }

    /// <summary>What an NPC does for players, from the service it offers when talked to (empty when nothing).</summary>
    private static string JobOf(ZoneEntity entity) {
        bool Has<T>() where T : class => entity.GetComponentOfType<T>() is not null;

        return Has<InteractTrainerComponent>() ? "trainer"
            : Has<InteractPotionShopComponent>() ? "potions"
            : Has<InteractAuctionHouseComponent>() ? "bazaar"
            : Has<InteractBankComponent>() ? "bank"
            : Has<BattleCardVendorComponent>() || Has<InteractTreasureVendorComponent>() ? "cards"
            : Has<InteractReagentComponent>() ? "reagents"
            : Has<InteractCraftingStationComponent>() ? "crafting"
            : Has<InteractSeamstressComponent>() || Has<InteractDyeShopComponent>() ? "tailor"
            : Has<InteractFishSellingComponent>() ? "fish"
            : Has<InteractPetGameKioskComponent>() ? "pets"
            : Has<InteractRespecComponent>() ? "respec"
            : Has<InteractVendorComponent>() || Has<InteractLoyaltyStoreComponent>() ? "shop"
            : "";
    }

    /// <summary>The name players see for a template, or empty.</summary>
    internal static string NameOf(GameObjectTemplate template) {
        string key = template?.m_displayName;
        var name = string.IsNullOrEmpty(key) ? "" : key.Contains(' ') ? key : Locale.GetEnglishName(key);

        return (name ?? "").Replace('\n', ' ').Trim();
    }

}
