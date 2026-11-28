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
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Imlight.Common;
using Imlight.CoreLib.Game.Bank;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Shared.Behaviors;

[Serializable]
public class ServerWizInventoryBehavior : IClientBehaviorProvider<ClientWizInventoryBehavior> {

    [JsonIgnore] public bool NoTransfer { get; set; } = false;

    // Read on every use, so a change in Imlight.ini applies live. 80 is the game's backpack without the elixir.
    private static int s_maxItemsAllowed => ConfigurationManager.GetValue("Character.MaxInventoryItems", s_maxItemsAllowedDefault);
    private const int s_maxItemsAllowedDefault = 80;
    private static int s_maxJewelsAllowed => ConfigurationManager.Settings["Character.MaxJewelsAllowed"].AsInt();

    private static int s_numEmotesAllowed => ConfigurationManager.Settings["Character.MaxEmotesAllowed"].AsInt();
    private static int s_numTeleportsAllowed => ConfigurationManager.Settings["Character.MaxTeleportsAllowed"].AsInt();

    public List<ulong> InventoryItemIds { get; set; }

    /// <summary>
    /// This character's own backpack size, set with the .backpack command; 0 uses [Character] MaxInventoryItems.
    /// </summary>
    public int ItemLimit { get; set; }

    /// <summary>
    /// The backpack slots Expand Backpack Elixirs added when they were last used or counted. Saves from before
    /// <see cref="ElixirsUsed"/> only have this (10 slots per elixir back then). The live size is <see cref="ElixirSlots"/>.
    /// </summary>
    public int ExtraSlots { get; set; }

    /// <summary>
    /// How many Expand Backpack Elixirs this wizard has used. 0 on an older save: <see cref="ElixirsCounted"/> works it
    /// out from <see cref="ExtraSlots"/>.
    /// </summary>
    public int ElixirsUsed { get; set; }

    /// <summary>
    /// The Expand Backpack Elixirs used, also for saves from before <see cref="ElixirsUsed"/>, when one elixir gave
    /// 10 slots.
    /// </summary>
    [JsonIgnore] public int ElixirsCounted
        => ElixirsUsed > 0 ? ElixirsUsed : (Math.Max(0, ExtraSlots) + BackpackElixirs.OldAmount - 1) / BackpackElixirs.OldAmount;

    /// <summary>
    /// The slots the used elixirs add now: [Character] ExpandBackpackElixirAmount each, up to [Character]
    /// MaxBackpackItems. Read live, so a changed setting applies at once.
    /// </summary>
    [JsonIgnore] public int ElixirSlots
        => BackpackElixirs.SlotsFor(ElixirsCounted, BaseLimit);

    /// <summary>
    /// The smallest backpack any wizard has. A lower
    /// [Character] MaxInventoryItems or .backpack size gives this.
    /// </summary>
    public const int MinimumLimit = s_maxItemsAllowedDefault;

    /// <summary>
    /// The backpack size before elixirs: the .backpack size, else [Character] MaxInventoryItems, never under
    /// <see cref="MinimumLimit"/>.
    /// </summary>
    [JsonIgnore] public int BaseLimit
        => Math.Max(BotBackpack.SizeFor(Owner), Math.Max(MinimumLimit, ItemLimit > 0 ? ItemLimit : s_maxItemsAllowed));

    /// <summary>
    /// The wizard this backpack belongs to, set by <see cref="Imlight.CoreLib.WizardData.Models.Player.Wizard"/> when
    /// it takes the backpack. Used to give the server's own bots their bigger backpack (<see cref="BotBackpack"/>).
    /// </summary>
    [JsonIgnore] public Imlight.CoreLib.WizardData.Models.Player.Wizard Owner { get; set; }

    /// <summary>
    /// How many items the backpack holds: the base size and the elixir slots.
    /// </summary>
    [JsonIgnore] public int Limit
        => BaseLimit + ElixirSlots;

    [JsonIgnore] public List<WizClientObjectItem> Items { get; set; }

    /// <summary>
    /// The number of backpack items that take a slot: jewels go in the jewel pouch, and reagents, pet snacks and
    /// emotes are not counted either, see <see cref="BankRules.TakesBackpackSlot"/>. An item the game is not sent
    /// does not show in its count, so it takes no slot here either.
    /// </summary>
    [JsonIgnore] public int UsedSlots
        => Items.Count(item => BankRules.TakesBackpackSlot(item) && CanSendToGame(item, report: false));

    /// <summary>
    /// The number of items that still fit in the inventory. Equipped items are not counted, as in
    /// <see cref="AddItem"/>; a new item is checked against Wizard.BackpackFreeSlots, which counts them.
    /// </summary>
    [JsonIgnore] public int FreeSlots
        => Math.Max(0, Limit - UsedSlots);

    /// <summary>
    /// Adds an item to the player's inventory.
    /// </summary>
    /// <param name="item">The item to be added.</param>
    /// <param name="ignoreLimit">True for a Crown Shop item, which the game lets past a full backpack.</param>
    /// <returns>True if the item was successfully added, false otherwise.</returns>
    public bool AddItem(WizClientObjectItem item, bool ignoreLimit = false) {
        if (!ignoreLimit && BankRules.TakesBackpackSlot(item) && UsedSlots >= Limit) {
            Logger.Debug("Player inventory is full. Cannot add item with global id {0}.", Logger.Args(item.m_globalID));

            return false;
        }

        if (HasItem(item.m_globalID)) {
            Logger.Error("Item with same global id {0} already exists in player inventory.", Logger.Args(item.m_globalID));

            return false;
        }

        InventoryItemIds.Add(item.m_globalID);
        Items.Add(item);
        
        return true;
    }

    /// <summary>
    /// Puts an item the wizard already owns back in the backpack, such as one taken off or one whose move failed. The
    /// limit is not checked: it was the wizard's before, and refusing it here would lose it.
    /// </summary>
    /// <param name="item">The item to put back.</param>
    /// <returns>False only when the backpack already holds it.</returns>
    public bool ReturnItem(WizClientObjectItem item) => AddItem(item, ignoreLimit: true);

    /// <summary>
    /// Removes an item from the player's inventory based on its unique identifier.
    /// </summary>
    /// <param name="itemId">The unique identifier of the item to be removed.</param>
    /// <returns><c>true</c> if the item was successfully removed; otherwise, <c>false</c>.</returns>
    public bool RemoveItem(ulong itemId, out WizClientObjectItem removedItem) {
        removedItem = null;

        // Get the actual item from the inventory.
        removedItem = Items.Find(i => i.m_globalID == itemId);
        if (removedItem is null) {
            Logger.Debug("Tried to remove item with global id {0} that does not exist in player inventory.",
                Logger.Args(itemId));

            return false;
        }

        return RemoveItem(removedItem);
    }

    /// <summary>
    /// Removes an item from the player's inventory.
    /// </summary>
    /// <param name="item">The item to be removed.</param>
    /// <returns><c>true</c> if the item was successfully removed; otherwise, <c>false</c>.</returns>
    public bool RemoveItem(WizClientObjectItem item) {
        if (item is null) {
            throw new NullReferenceException("Item cannot be null.");
        }
        if (!Items.Remove(item)) {
            Logger.Debug("Tried to remove item with global id {0} that does not exist in player inventory.",
                Logger.Args(item.m_globalID));

            return false;
        }

        if (!InventoryItemIds.Remove(item.m_globalID)) {
            Logger.Debug("Tried to remove item with global id {0} that does not exist in player inventory.",
                Logger.Args(item.m_globalID));

            return false;
        }

        return true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> s_notSentReported = new();

    /// <summary>
    /// An item the game cannot make (no such template, or a bundle, which is only ever claimed, never held) makes it
    /// drop the whole backpack and the connection at login. Such items are left out of what the game is sent.
    /// </summary>
    private static bool CanSendToGame(WizClientObjectItem item) => CanSendToGame(item, report: true);

    /// <summary>
    /// Whether the game is sent this item, so it shows in the backpack. See CanSendToGame.
    /// </summary>
    internal static bool IsShownInGame(WizClientObjectItem item) => CanSendToGame(item, report: false);

    private static bool CanSendToGame(WizClientObjectItem item, bool report) {
        var template = CoreObjectFactory.GetCoreTemplate(item.m_templateID);
        // Bundles, booster packs and currency amounts are not backpack objects to the game: one in the list stops the
        // whole backpack from loading ("Unable to instantiate object of type: 107"), so the character never loads in
        // (Walter Blanco, 2026-10-21: the Witch Hut bundle's Mega-Snack Pack).
        if (template is WizItemTemplate and not (ItemBundleTemplate or BoosterPackTemplate or GoldAmountTemplate
            or LunariAmountTemplate or CurrencyTemplate or TourneyTokensAmountTemplate)) {
            return true;
        }

        // Once per item and server run: the backpack is sent on every load and zone change.
        if (report && s_notSentReported.TryAdd(item.m_globalID.Full, 0)) {
            Logger.Warning("Inventory: item {0} (template {1}, {2}) is not sent to the game; it cannot show it.",
                Logger.Args(item.m_globalID.Full, item.m_templateID.Full, template?.GetType().Name ?? "no template"));
        }

        return false;
    }

    /// <summary>
    /// Checks if the inventory contains an item with the specified global ID.
    /// </summary>
    /// <param name="globalId">The global ID of the item to check.</param>
    /// <returns>True if the inventory contains an item with the specified global ID, otherwise false.</returns>
    public bool HasItem(ulong globalId) 
        => Items.Any(item => item.m_globalID == globalId);

    /// <summary>
    /// Represents an item in the wizard's inventory.
    /// </summary>
    public WizClientObjectItem GetItem(ulong globalId) => Items.FirstOrDefault(item => item.m_globalID == globalId);

    public ClientWizInventoryBehavior GetClientBehaviorInstance() => new() {
        m_numItemsAllowed = Limit,
        m_numJewelsAllowed = s_maxJewelsAllowed,
        m_itemList = Items.Where(CanSendToGame).Select(item =>
            (item as IClientBehaviorProvider<CoreObject>)?.GetClientBehaviorInstance() ?? item).ToList(),
        m_numCEEmotesAllowed = s_numEmotesAllowed,
        m_numCETeleportsAllowed = s_numTeleportsAllowed
    };

}
