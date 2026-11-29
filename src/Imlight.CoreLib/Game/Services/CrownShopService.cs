/*
 * Imlight
 * Copyright (C) 2025 Revive101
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
 *
 * ========================================================================
 * CROWNSHOP SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Handles the functionality of the crown shop
 * 
 * 
 * USAGE EXAMPLE:
 *
 * 
 * NOTE:
 * 
 * 
 * TODO:
 * - Removing from wishlist (& Wishlist privacy)
 * - Daily Spiral quests
 * 
 * Created by: Phill030
 * Version: KALI 1.0
 * Last Updated: 19.10.2026
 */

using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.Cryptography;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.CrownShop;
using Imlight.CoreLib.Game.Effects;
using Imlight.CoreLib.Game.Packs;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Game.Results;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Imlight.CoreLib.Game.Bank;

namespace Imlight.CoreLib.Game.Services;

internal class CrownShopService(SessionActor sessionActor) : MessageService(sessionActor) {
    private static uint s_maxEmotes => ConfigurationManager.Settings["Character.MaxEmotesAllowed"].AsUInt();
    private static uint s_maxTeleportEffects => ConfigurationManager.Settings["Character.MaxTeleportsAllowed"].AsUInt();

    private const uint ReagentPropertyFlags =
        (uint) (PropertyFlags.Prop_Save | PropertyFlags.Prop_Copy | PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit); // 27

    private const uint GiftPropertyFlags =
        (uint) (PropertyFlags.Prop_Save | PropertyFlags.Prop_Copy | PropertyFlags.Prop_Public | PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit); // 31

    private static readonly CoreObjectSerializer s_coreObjectSerializer = new(behaviors: SerializerFlags.None);
    private static readonly ObjectSerializer s_nonVersionableSerializer = new(Versionable: false, Behaviors: SerializerFlags.None);
    private static readonly ObjectSerializer s_versionableSerializer = new(Versionable: true, Behaviors: SerializerFlags.None);

    private static readonly int s_errorNotEnoughCrowns = (int) StringHash.Compute("Error_NotEnoughCrowns");
    private static readonly int s_errorCantAfford = (int) StringHash.Compute("Error_BuyerCantAffordItem");
    private static readonly int s_errorInvFull = (int) StringHash.Compute("Error_CantHoldItemInventoryFull");
    private static readonly int s_errorInvBankFull = (int) StringHash.Compute("Error_CantHoldItemInventoryFullAndReachedBankCap");
    private static readonly int s_errorMaxGold = (int) StringHash.Compute("Error_CantHoldItemMaxGold");
    private static readonly int s_errorMaxLunari = (int) StringHash.Compute("CantHoldItemMaxLunari");
    private static readonly int s_errorMaxEmotes = (int) StringHash.Compute("CantHoldItemMaxEmotes");
    private static readonly int s_errorMaxTeleportEffects = (int) StringHash.Compute("CantHoldItemMaxTeleportEffects");
    private static readonly int s_errorInCombat = (int) StringHash.Compute("Error_InCombat");
    private static readonly int s_errorNotInCombat = (int) StringHash.Compute("Error_NotInCombat");
    private static readonly int s_errorLevelTooLow = (int) StringHash.Compute("Error_LevelTooLow");
    private static readonly int s_errorOneCastle = (int) StringHash.Compute("Error_OnlyOneOfEachIsland");
    private static readonly int s_errorMaxElixirs = (int) StringHash.Compute("Error_MaxElixirs");
    private static readonly int s_errorCSDisabled = (int) StringHash.Compute("Error_CrownShopDisabled");
    private static readonly int s_errorPurchase = (int) StringHash.Compute("Error_PriceLockMismatch");
    private static readonly int s_errorNoGiftThisItem = (int) StringHash.Compute("Error_NoGiftThisItem");
    private static readonly int s_errorFailedToSendGift = (int) StringHash.Compute("Error_FailedToSendGift");
    private static readonly int s_errorNoPriceForType = (int) StringHash.Compute("Error_PriceLockNoPriceForType");

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new CrownShopService(parentActor));

    private static ulong GenerateRandomUlong() {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        Random.Shared.NextBytes(bytes);
        return BitConverter.ToUInt64(bytes);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PCS_SEGDATA_REQUEST))]
    private void ReceiveCrownShopSegDataRequest(WIZARD_12_PROTOCOL.MSG_PCS_SEGDATA_REQUEST message) {
        var wizard = GetActiveWizard();
        // An item window left open asks again while the game is still reconnecting, before a wizard is
        // in; it asks again once the wizard is back.
        if (wizard?.MagicSchoolBehavior is null || wizard.Account is null) {
            return;
        }

        var schoolStr = wizard.MagicSchoolBehavior.MagicSchool.ToString();
        var schoolCode = schoolStr.Length >= 2 ? schoolStr[..2] : schoolStr;

        var segmentationInputData = new SegmentationInputData {
            m_bIsValidSegmentationData = true,
            m_playerLevel = wizard.MagicSchoolBehavior.Level,
            m_playerSchoolOfFocus = schoolCode,
            m_accountNDaysAged = (int) (DateTime.Now - wizard.Account.CreationTime).TotalDays,
            m_accountNDaysSinceLastLogin = 0,
            m_accountNDaysSinceLastPurchase = 0,
            m_accountNDaysLastCrownsPurchase = 0,
            m_accountIsMember = 0,
            m_accountIsCSR = wizard.Account.AuthLevel > AuthLevel.None ? 1 : 0, // todo: Change this back before prod!
            m_accountNCrownsSpent = 0,
            m_accountNCrownsInWallet = wizard.Account.Crowns,
            m_accountNDaysSinceItemPurchased = [],
            m_numOfParticularItemInInventory = [],
            m_numItemsOfCategoryInInventory = [],
            m_playerHasBadge = [], // Used for calculating Requirements
            m_accountNHighestWorld = 0
        };

        if (!s_nonVersionableSerializer.Serialize(segmentationInputData, PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit, out var serializedData)) {
            Logger.Error("Failed to serialize SegmentationInputData.");
            return;
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_SEGDATA_RESPONSE {
            Success = 1,
            Data = serializedData
        });

        // Sync the CrownShop Crown-Balance so it does not display 0.
        SyncCrownBalance(wizard);

        // Once per login, a wizard opening the shop during Crowns Rewards is told where they stand.
        if (!_toldCrownsRewards && CrownShopConfig.ActiveRewards is { } rewards) {
            _toldCrownsRewards = true;
            TellCrownsRewards(wizard, rewards);
        }
    }

    private bool _toldCrownsRewards;

    /// <summary>
    /// Crowns Rewards (the Manager's Crown Shop card): crowns spent count toward the event's tiers, and each tier
    /// reached gives its reward, as if bought.
    /// </summary>
    private void GiveCrownsRewards(Wizard wizard, int crowns) {
        if (CrownShopConfig.ActiveRewards is not { } rewards) {
            return;
        }

        foreach (var tier in CrownShopConfig.AddSpent(wizard.Account.AccountId, crowns)) {
            var error = TryGrantPurchasedItem(wizard, new WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST {
                Item = tier.TemplateId,
                Count = Math.Max(1, tier.Count)
            });
            var name = ItemName(tier.TemplateId);
            Logger.Information("Crowns Rewards: {0} reached the {1} crowns tier and got {2} ({3}), result {4}.",
                Logger.Args(wizard.Account.AccountId, tier.Crowns, name, tier.TemplateId, error));
            ServerMessage(error == 0
                ? Tools.Announcements.Text("crowns.got", ("event", rewards.Name), ("crowns", tier.Crowns), ("item", $"{name}{(tier.Count > 1 ? $" x{tier.Count}" : "")}"))
                : Tools.Announcements.Text("crowns.full", ("event", rewards.Name), ("crowns", tier.Crowns), ("item", name)));
        }

        TellCrownsRewards(wizard, rewards);
    }

    private void TellCrownsRewards(Wizard wizard, CrownShopConfig.Rewards rewards) {
        var (spent, next) = CrownShopConfig.Standing(wizard.Account.AccountId);
        var ends = rewards.Until is { } until ? $" Ends in {Left(until - DateTime.UtcNow)}." : "";
        ServerMessage(next is null
            ? Tools.Announcements.Text("crowns.all", ("event", rewards.Name), ("spent", spent), ("ends", ends))
            : Tools.Announcements.Text("crowns.next", ("event", rewards.Name), ("spent", spent), ("more", next.Crowns - spent), ("item", ItemName(next.TemplateId)), ("ends", ends)));
    }

    private static string Left(TimeSpan left)
        => left.TotalDays >= 1 ? $"{(int) left.TotalDays}d {left.Hours}h"
            : left.TotalHours >= 1 ? $"{left.Hours}h {left.Minutes}m"
            : $"{Math.Max(1, (int) Math.Ceiling(left.TotalMinutes))}m";

    private static string ItemName(ulong templateId) {
        var template = CoreObjectFactory.GetCoreTemplate(templateId);
        string key = template is ItemTemplate item ? (string) item.m_displayName : null;
        var shown = string.IsNullOrEmpty(key) ? null : Locale.GetEnglishName(key);

        return string.IsNullOrWhiteSpace(shown) ? $"item {templateId}" : shown;
    }

    private void ServerMessage(string text) {
        if (text is null) {
            // Turned off in the Manager's Announcements tab.
            return;
        }

        SendToSocket(new EXTENDEDBASE_2_PROTOCOL.MSG_SERVERMESSAGE { Message = text, Modal = 0 });
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PCS_LIST_REQUEST))]
    private void ReceiveCrownShopListRequest(WIZARD_12_PROTOCOL.MSG_PCS_LIST_REQUEST message) {
        var nextUpdateId = message.UpdateID == 0 ? 1u : message.UpdateID + 1;
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_LIST_RESPONSE {
            Data = CrownShopHandler.GetCrownShopData(GetActiveWizard().MagicSchoolBehavior.Level),
            Updates = string.Empty,
            UpdateID = nextUpdateId,
            Error = 0
        });
    }

    // Is this saleID still valid and actively running?
    // Does this saleID grant the price the client is asking to lock
    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PCS_PRICE_LOCK_REQUEST))]
    private void ReceivePriceLockReq(WIZARD_12_PROTOCOL.MSG_PCS_PRICE_LOCK_REQUEST message) {
        Logger.Information("Received MSG_PCS_PRICE_LOCK_REQUEST for item {0}", Logger.Args(message.Item));

        if (message.SaleID != 0) {
            Logger.Warning("SaleID {0} is not supported. Ignoring.", Logger.Args(message.SaleID));
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_PRICE_LOCK_RESPONSE {
                Error = s_errorPurchase
            });
            return;
        }

        if (!CrownShopHandler.TryGetCrownShopItem(message.Item, out var item)) {
            Logger.Warning("Item {0} not found in CrownShop.", Logger.Args(message.Item));
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_PRICE_LOCK_RESPONSE {
                Error = s_errorPurchase
            });
            return;
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_PRICE_LOCK_RESPONSE {
            CostCrowns = item.m_crownsCost,
            CostGold = item.m_goldCost,
            CostTickets = 0,
            Error = 0,
            Item = message.Item
        });
    }

    // The client requests to buy [N amount] of this item (and possibly gift it to another player),
    // which will be removed(?) from the list of things they can buy (if enabled).
    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST))]
    private void ReceivePurchaseRequest(WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST message) {
        var wizard = GetActiveWizard();

        if (message.Count < 1 || message.Count > CrownShopHandler.s_maxBuyCount || message.SaleID != 0) {
            Logger.Warning("Rejected purchase request for item {0}.", Logger.Args(message.Item));
            SendPurchaseError(s_errorPurchase);
            return;
        }

        // Authoritative cost lookup from catalog
        if (!CrownShopHandler.TryGetCrownShopItem(message.Item, out var catalogItem)) {
            Logger.Warning("Item {0} not found in CrownShop.", Logger.Args(message.Item));
            SendPurchaseError(s_errorPurchase);
            return;
        }

        if (wizard.IsInDuel && !catalogItem.m_combatOnly) {
            SendPurchaseError(s_errorInCombat);
            return;
        }

        if (!wizard.IsInDuel && catalogItem.m_combatOnly) {
            SendPurchaseError(s_errorNotInCombat);
            return;
        }

        var isGift = message.Recipient != 0;
        if (isGift && catalogItem.m_noGift) {
            SendPurchaseError(s_errorNoGiftThisItem);
            return;
        }

        // An item priced only in one currency can't be bought with the other one for nothing.
        var price = message.Type switch { 0 => catalogItem.m_goldCost, 1 => catalogItem.m_crownsCost, _ => -1 };
        if (price == 0 && catalogItem.m_goldCost + catalogItem.m_crownsCost > 0) {
            SendPurchaseError(s_errorNoPriceForType);
            return;
        }

        int amountToPay;
        switch (message.Type) {
            // Gold
            case 0:
                amountToPay = (int) message.Count * catalogItem.m_goldCost;
                if (wizard.GameStats.m_currentGold < amountToPay) {
                    SendPurchaseError(s_errorCantAfford);
                    return;
                }
                break;

            // Crowns
            case 1:
                amountToPay = (int) message.Count * catalogItem.m_crownsCost;
                if (wizard.Account.Crowns < amountToPay) {
                    SendPurchaseError(s_errorNotEnoughCrowns);
                    return;
                }
                break;

            default:
                Logger.Warning("Invalid currency type {0} for item {1}.", Logger.Args(message.Type, message.Item));
                SendPurchaseError(s_errorNoPriceForType);
                return;
        }

        // Grant items or deliver gift before deducting currency so failed deliveries do not charge the player.
        var deliveryError = isGift
            ? TryDeliverGift(wizard, message)
            : TryGrantPurchasedItem(wizard, message);

        if (deliveryError != 0) {
            SendPurchaseError(deliveryError);
            return;
        }

        if (message.Type == 0) {
            wizard.RemoveGold(amountToPay);
            SyncGoldBalance(wizard);
        }
        else if(message.Type == 1) {
            wizard.Account.SetCrowns(wizard.Account.Crowns - amountToPay);
            SyncCrownBalance(wizard);
        }else {
            Logger.Error("Invalid currency type {0} for item {1}.", Logger.Args(message.Type, message.Item));
            return;
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_RESPONSE {
            Item = message.Item,
            Error = 0,
            Cost = amountToPay,
            Count = message.Count,
            Gifted = isGift ? (byte) 1 : (byte) 0,
            Type = message.Type
        });

        if (message.Type == 1) {
            GiveCrownsRewards(wizard, amountToPay);
        }

        if (!isGift && WishlistData.TryRemoveItem(wizard.CrownShopWishlist, (uint) message.Item, out var updatedWishlist)) {
            ApplyLocalWishlistUpdate(wizard, updatedWishlist, message.Item.ToString(), sendToSelf: true);
        }
    }

    private int TryGrantPurchasedItem(Wizard wizard, WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST message) {
        var itemTemplate = CoreObjectFactory.GetCoreTemplate(message.Item);

        switch (itemTemplate) {
            case BoosterPackTemplate:
                // A pack that would not fit in the backpack and bank stays unbought.
                for (var i = 0; i < message.Count; i++) {
                    if (!PackManager.OpenPack(SessionActor.ActorRef, wizard, message.Item)) {
                        return s_errorInvFull;
                    }
                }
                return 0;

            case GoldAmountTemplate goldItem:
                // Reject, if money >= maxMoney
                if (wizard.GameStats.m_currentGold + (goldItem.m_goldAmount * message.Count) >= wizard.GameStats.m_baseGoldPouch) {
                    return s_errorMaxGold;
                }

                wizard.AddGold(goldItem.m_goldAmount * message.Count);
                SyncGoldBalance(wizard);
                return 0;

            case LunariAmountTemplate lunariTemplate:
                if(wizard.GameStats.m_currentEventCurrency1 + (lunariTemplate.m_lunariAmount * message.Count) >= wizard.GameStats.m_baseEventCurrency1Pouch) {
                    return s_errorMaxLunari;
                }

                wizard.AddLunari(lunariTemplate.m_lunariAmount * message.Count);
                SendToSocket(new WIZARD2_53_PROTOCOL.MSG_UPDATEEVENTCURRENCY1 {
                    EventCurrency1 = wizard.GameStats.m_currentEventCurrency1,
                    MaxEventCurrency1 = wizard.GameStats.m_baseEventCurrency1Pouch
                });
                return 0;

            case ReagentItemTemplate reagentTemplate:
                return TryGrantReagent(wizard, reagentTemplate.m_templateID, message.Count);

            case PetSnackItemTemplate petSnackTemplate:
                return TryGrantPetSnack(wizard, petSnackTemplate.m_templateID, message.Count);

            case TourneyTokensAmountTemplate:
                // TODO
                return 0;

            case ItemBundleTemplate itemBundle:
                for (var i = 0; i < message.Count; i++) {
                    foreach (var templateId in BundleContents(wizard, itemBundle, message.ItemLocator)) {
                        // Each piece is given as if bought on its own: a pack opens, a pet hatches, a reagent goes to the bag.
                        var error = TryGrantPurchasedItem(wizard, new WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST {
                            Item = templateId,
                            Count = 1,
                            Texture = message.Texture,
                            Decal = message.Decal,
                            PetName = message.PetName
                        });
                        if (error != 0) {
                            return error;
                        }
                    }
                }
                return 0;

            case WizItemTemplate wizItemTemplate:
                return TryGrantWizItem(wizard, message, wizItemTemplate);

            default:
                Logger.Warning("Unhandled TemplateID: {0}", Logger.Args(message.Item));
                return s_errorPurchase;
        }
    }

    /// <summary>
    /// What a bundle gives: its items and its free items. A choose-one bundle (Prestigious Attire) gives the piece the
    /// game picked, else the one for the wizard's school, else its first.
    /// </summary>
    private static List<ulong> BundleContents(Wizard wizard, ItemBundleTemplate bundle, uint chosen) {
        var items = (bundle.m_bundleItems ?? []).Select(id => (ulong) id).ToList();
        if (bundle.m_acquireCondition == AcquireConditionType.kChooseOne && items.Count > 1) {
            var school = wizard.MagicSchoolBehavior.MagicSchool.ToString();
            var pick = items.FirstOrDefault(id => (uint) id == chosen && chosen != 0);
            if (pick == 0) {
                pick = items.FirstOrDefault(id => CoreObjectFactory.GetCoreTemplate(id) is WizItemTemplate item
                    && string.Equals((string) item.m_school, school, StringComparison.OrdinalIgnoreCase));
            }
            items = [pick != 0 ? pick : items[0]];
        }

        items.AddRange((bundle.m_bundleFreeItems ?? []).Select(id => (ulong) id));

        return items;
    }

    private int TryGrantReagent(Wizard wizard, ulong reagentTemplateId, int count) {
        ClientReagentItem reagentObj = null;
        for (var i = 0; i < count; i++) {
            if (!wizard.AddReagent(reagentTemplateId, out reagentObj)) {
                Logger.Warning("Could not add reagent {0} to inventory.", Logger.Args(reagentTemplateId));
                return s_errorInvFull;
            }
        }

        if (reagentObj is null || !s_coreObjectSerializer.Serialize(reagentObj, ReagentPropertyFlags, out var serializedReagentObj)) {
            Logger.Warning("Failed to serialize reagent core object {0}.", Logger.Args(reagentTemplateId));
            return s_errorPurchase;
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_REAGENTADD {
            GlobalID = wizard.GameObjectID,
            Data = serializedReagentObj
        });

        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_ITEMACQUISITION {
            ItemGlobalID = reagentObj.m_globalID,
            ItemTemplateID = (uint) reagentObj.m_templateID,
            ItemLocation = 1
        });

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_REAGENTUPDATE {
            GlobalID = wizard.GameObjectID,
            ItemID = reagentObj.m_globalID,
            Quantity = reagentObj.m_quantity
        });

        return 0;
    }

    private int TryGrantPetSnack(Wizard wizard, ulong snackTemplateId, int count) {
        ClientPetSnackItem snackObj = null;
        for (var i = 0; i < count; i++) {
            if (!wizard.AddSnack(snackTemplateId, out snackObj)) {
                Logger.Warning("Could not add pet snack {0} to snack bag.", Logger.Args(snackTemplateId));
                return s_errorInvFull;
            }
        }

        if (snackObj is null || !s_coreObjectSerializer.Serialize(snackObj, 24, out var serializedSnackObj)) {
            Logger.Warning("Failed to serialize pet snack core object {0}.", Logger.Args(snackTemplateId));
            return s_errorPurchase;
        }

        SendToSocket(new PET_9_PROTOCOL.MSG_PETSNACKADD {
            GlobalID = wizard.GameObjectID,
            Data = serializedSnackObj
        });

        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_ITEMACQUISITION {
            ItemGlobalID = snackObj.m_globalID,
            ItemTemplateID = (uint) snackObj.m_templateID,
            ItemLocation = 1
        });

        SendToSocket(new PET_9_PROTOCOL.MSG_PETSNACKUPDATE {
            GlobalID = wizard.GameObjectID,
            ItemID = snackObj.m_globalID,
            Quantity = snackObj.m_quantity
        });

        return 0;
    }

    private int TryGrantWizItem(Wizard wizard, WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST message, WizItemTemplate wizItemTemplate) {
        var behaviors = wizItemTemplate.m_behaviors;

        // Bought to use now, the Expand Backpack Elixir makes the backpack bigger right away; past the largest size it
        // is not bought.
        if (message.PurchaseElixirEquipNow > 0 && BackpackElixirs.Is(wizItemTemplate)) {
            for (var i = 0; i < Math.Max(1, message.Count); i++) {
                if (!BackpackElixirs.TryUse(SessionActor.ActorRef, wizard, out var failure)) {
                    InformGameClient(failure);

                    return i == 0 ? s_errorPurchase : 0;
                }
            }

            return 0;
        }

        var useFromBackpack = false;
        if (behaviors is not null) {
            if (message.PurchaseElixirEquipNow > 0) {
                var elixirBehavior = behaviors.OfType<ElixirBehaviorTemplate>().FirstOrDefault();
                if (elixirBehavior is not null) {
                    if (TryEquipElixir(wizard, message.Item, wizItemTemplate, elixirBehavior)) {
                        return 0;
                    }

                    // One of the same type is active: the elixir goes to the backpack and is used from there, where it
                    // replaces the active one as in the game. With no room it just stays in the backpack.
                    useFromBackpack = wizard.EquipmentBehavior.HasElixirRoom(elixirBehavior);
                    if (!useFromBackpack) {
                        InformGameClient($"You can only have {Imlight.CoreLib.Shared.Behaviors.ServerWizEquipmentBehavior.MaxActiveElixirs} elixirs active at once, so this one went to your backpack.");
                    }
                }

                if (behaviors.OfType<LevelUpElixirBehaviorTemplate>().Any()
                    || behaviors.OfType<WorldElixirBehaviorTemplate>().Any()) {
                    return 0;
                }
            }

            // Check if the item is an emote or teleport effect
            var customEmote = behaviors.OfType<CustomEmoteBehaviorTemplate>().FirstOrDefault();
            if (customEmote is { m_bitFieldNumber: >= 0 }) {
                if (customEmote.m_emoteType == CustomEmoteType.CE_Teleport) {
                    if(wizard.CountTeleportEffectsUnlocked() >= s_maxTeleportEffects) {
                        return s_errorMaxTeleportEffects;
                    }

                    wizard.UnlockCustomTeleportEffect(customEmote.m_bitFieldNumber);
                }
                else if (customEmote.m_emoteType is CustomEmoteType.CE_Emote or CustomEmoteType.CE_Dance) {
                    if (wizard.CountEmotesUnlocked() >= s_maxEmotes) {
                        return s_errorMaxEmotes;
                    }

                    wizard.UnlockCustomEmote(customEmote.m_bitFieldNumber);
                }else {
                    Logger.Error($"Unknown CustomEmoteType: {0}", Logger.Args(customEmote.m_emoteType));
                }
            }
        }

        // Pets need a hatched pet object with talents and stats, which AddItemToInventory does not build.
        if (PetFactory.IsPetTemplate((uint) message.Item)) {
            return GivePets(wizard, message);
        }

        for (var i = 0; i < message.Count; i++) {
            if (!TryAddItemToInventory(wizard, message.Item, message.Texture, message.Decal)) {
                return s_errorInvFull;
            }
        }

        if (useFromBackpack) {
            TellOtherServices(new CHARACTER_103_PROTOCOL.MSG_USEELIXIR { TemplateId = message.Item });
        }

        return 0;
    }

    private int TryDeliverGift(Wizard sender, WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST message) {
        var targetCharacter = WizardCollection.GetCharacterUnloaded(message.Recipient);
        if (targetCharacter is null && Wizard.TryGetCharacterId(message.Recipient, out var resolvedCharId)) {
            targetCharacter = WizardCollection.GetCharacterUnloaded(resolvedCharId);
        }

        if (targetCharacter is null) {
            Logger.Error("Recipient with CharacterId {0} was not found.", Logger.Args(message.Recipient));
            return s_errorFailedToSendGift;
        }

        var recipientAccountId = targetCharacter.AccountId;
        var targetAccount = AccountCollection.GetAccount(recipientAccountId);
        if (targetAccount is null) {
            Logger.Error("Account {0} for character was not found.", Logger.Args(recipientAccountId));
            return s_errorFailedToSendGift;
        }

        var giftRedemption = new CrownShopGiftRedemption {
            m_giverAccountID = sender.AccountId,
            m_itemCount = message.Count,
            m_itemId = message.Item,
            m_itemTransactionId = Guid.NewGuid().ToString("N")
        };

        if (!s_versionableSerializer.Serialize(giftRedemption, GiftPropertyFlags, out var serializedItem)) {
            Logger.Error("Failed to serialize CrownShopGiftRedemption.");
            return s_errorFailedToSendGift;
        }

        var mail = new Mail {
            m_recipientId = recipientAccountId,
            m_senderId = (GID) sender.CharId,
            m_messageData = Encoding.Latin1.GetString((byte[]) serializedItem),
            m_expireDuration = 0,
            m_messageType = 2,
            m_timeStamp = (ulong) DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            m_mailId = GenerateRandomUlong()
        };

        targetAccount.AddMail(mail);

        var itemTemplateId = (uint) message.Item;
        var removedFromWishlist = WishlistData.TryRemoveItem(targetCharacter.CrownShopWishlist, itemTemplateId, out var updatedWishlist);
        var removedItemStr = itemTemplateId.ToString();
        if (removedFromWishlist) {
            targetCharacter.CrownShopWishlist = updatedWishlist;
            WizardCollection.UpdateCharacterCSWishlist(targetCharacter);

            SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_UPDATEUSERWISHLIST {
                GlobalID = targetCharacter.GameObjectID,
                Data = updatedWishlist,
                WLItemsRemAftPur = removedItemStr
            });
            SendBuddyWishlistUpdate(SessionActor.ActorRef, targetCharacter, updatedWishlist);
        }

        // Notify the recipient if they are online
        if (TryGetOnlinePlayer(targetCharacter.CharId, out var onlinePlayer)) {
            var recipientActor = Context.ActorSelection(onlinePlayer.ActorPath);
            recipientActor.Tell(new SERVICE_101_PROTOCOL.MSG_DELIVER_GIFT {
                Mail = mail
            });

            if (removedFromWishlist) {
                recipientActor.Tell(new CHARACTER_103_PROTOCOL.MSG_UPDATE_WISHLIST {
                    CharId = targetCharacter.CharId,
                    WishlistData = updatedWishlist,
                    RemovedTemplateId = itemTemplateId
                });
            }
        }
        else if (removedFromWishlist) {
            NotifyBuddiesOfWishlistUpdate(targetCharacter, updatedWishlist, removedItemStr);
        }

        return 0;
    }

    private bool TryAddItemToInventory(Wizard wizard, ulong itemTemplateId, int texture, int decal) {
        if (!wizard.TryCreateItem(itemTemplateId, out var itemCoreObject)) {
            Logger.Warning("Could not create item {0}.", Logger.Args(itemTemplateId));
            return false;
        }

        itemCoreObject.m_primaryColor = texture;
        itemCoreObject.m_secondaryColor = decal;

        // A Crown Shop item goes in the backpack even past its limit, as in the game. Snacks and reagents go in their
        // bags.
        if (Wizard.IsBagStack(itemCoreObject)) {
            return ItemPlacement.Give(SessionActor.ActorRef, wizard, itemCoreObject) != Placement.Lost;
        }

        if (!wizard.AddInitializedItemToInventory(itemCoreObject, ignoreLimit: true)) {
            Logger.Warning("Could not add item {0} to the backpack.", Logger.Args(itemTemplateId));
            return false;
        }

        ItemSync.SendAdded(SessionActor.ActorRef, wizard, itemCoreObject);

        // Adds the item to 'REVIEW MY ORDER'
        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_ITEMACQUISITION {
            ItemGlobalID = itemCoreObject.m_globalID,
            ItemLocation = 1,
            ItemTemplateID = (uint) itemTemplateId
        });

        return true;
    }

    private int GivePets(Wizard wizard, WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_REQUEST message) {
        var templateId = (uint) message.Item;
        for (uint i = 0; i < Math.Max(message.Count, 1u); i++) {
            var pet = PetFactory.CreateHatchedPet(wizard.CharId, templateId);
            if (pet is not null && message.PetName != 0 && WizardNameBank.IsValidPetName(message.PetName)) {
                PetFactory.TrySetPetName(pet, message.PetName);
            }

            // A Crown Shop pet goes in the backpack even past its limit, as in the game.
            if (pet is null || !wizard.AddPetToInventory(pet, ignoreLimit: true)) {
                Logger.Warning("Could not add crown shop pet {0} to the backpack of {1}.",
                    Logger.Args(templateId, wizard.CharId));

                return s_errorInvFull;
            }

            ItemSync.SendAdded(SessionActor.ActorRef, wizard, pet);

            SendToSocket(new WIZARD2_53_PROTOCOL.MSG_ITEMACQUISITION {
                ItemGlobalID = pet.m_globalID,
                ItemLocation = 1,
                ItemTemplateID = templateId
            });
        }

        return 0;
    }

    private bool TryEquipElixir(Wizard wizard,
                                ulong templateId,
                                WizItemTemplate itemTemplate,
                                ElixirBehaviorTemplate elixirTemplate) {
        var durationSeconds = 0u;
        if (!string.IsNullOrEmpty(elixirTemplate.m_expireTime)) {
            _ = uint.TryParse((string) elixirTemplate.m_expireTime, out durationSeconds);
        }

        // Case 1: Instant refill (duration == 0).
        if (durationSeconds == 0) {
            if (elixirTemplate.m_equipActionList?.m_results?.Count > 0) {
                ResultDispatcher.ExecuteResults(
                    Context,
                    elixirTemplate.m_equipActionList,
                    SessionActor.ActorRef,
                    wizard.GetInitializedGameObject());
            }

            PlaySound(elixirTemplate.m_equipSound);
            return true;
        }

        // Case 2: Timed elixir (duration > 0).
        var equipBehavior = wizard.EquipmentBehavior;
        if (!equipBehavior.CanEquipElixir(elixirTemplate)) {
            return false; // Can't equip right now; caller falls back to inventory.
        }

        var elixirItem = (WizClientObjectItem) CoreObjectFactory.FinalizeCoreObject(templateId);
        elixirItem.m_characterId = (GID) wizard.CharId;
        CoreObjectFactory.InitializeCoreObjectBehaviors(elixirItem, templateId);

        if (CoreObjectFactory.FindBehaviorInstance<ClientElixirBehavior>(elixirItem, out var clientElixir)) {
            clientElixir.m_expireTime = durationSeconds;
            clientElixir.m_statsApplied = true;
        }

        if (!equipBehavior.EquipElixir(elixirItem, durationSeconds)) {
            return false;
        }

        var addedEffects = CharacterEffectHelper.AddEffectsToWizard(wizard, itemTemplate);

        WizardItemCollection.AddItem(elixirItem);
        WizardCollection.UpdateCharacterItems(wizard);

        if (s_coreObjectSerializer.Serialize(elixirItem, 24, out var serializedItem)) {
            SendToSocket(new GAME_5_PROTOCOL.MSG_INVENTORYBEHAVIOR_ADDITEM {
                GlobalID = wizard.GameObjectID,
                SerializedItem = serializedItem
            });
        }

        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_ITEMACQUISITION {
            ItemGlobalID = elixirItem.m_globalID,
            ItemLocation = 1,
            ItemTemplateID = (uint) templateId
        });

        SendToSocket(new GAME_5_PROTOCOL.MSG_EQUIPITEM {
            ItemID = elixirItem.m_globalID,
            SlotName = "Elixir",
            IsEquip = 1
        });

        SendAddEffects(wizard, addedEffects);

        // Start HUD countdown timer and enable HUD icon.
        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_SETELIXIRTIMER {
            GlobalID = elixirItem.m_globalID,
            TimerTime = durationSeconds
        });

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_ELIXIRSTATECHANGE {
            parentID = elixirItem.m_globalID,
            EffectEnabled = 1
        });

        PlaySound(elixirTemplate.m_equipSound);

        // Update health and mana display with new maximums.
        var clientStats = wizard.GameStats.GetClientTypeAlternative();
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEHEALTH {
            CharacterID = wizard.GameObjectID,
            NewHealth = wizard.GameStats.m_currentHitpoints,
            NewHealthMax = clientStats.m_baseHitpoints,
            DisplayDiff = 1
        });
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEMANA {
            Mana = wizard.GameStats.m_currentMana,
            MaxMana = clientStats.m_baseMana,
            DisplayDiff = 1
        });

        return true;
    }

    private void SendAddEffects(Wizard wizard, List<GameEffectBase> effects) {
        if (effects is not { Count: > 0 }) {
            return;
        }

        foreach (var effect in effects) {
            if (!s_coreObjectSerializer.Serialize(effect, PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit, out var effectData)) {
                continue;
            }

            SendToSocket(new GAME_5_PROTOCOL.MSG_ADDEFFECT {
                GameObjectID = wizard.GameObjectID,
                EffectData = effectData
            });
        }
    }

    private void SendPurchaseError(int errorCode)
        => SendToSocket(new WIZARD_12_PROTOCOL.MSG_PCS_PURCHASE_RESPONSE {
            Error = errorCode
        });

    private void SyncCrownBalance(Wizard wizard)
        => SendToSocket(new WIZARD_12_PROTOCOL.MSG_CROWNBALANCE {
            Failure = 0,
            TotalCrowns = wizard.Account.Crowns,
            CharacterID = wizard.CharId,
            CacheBalanceForCSSegmentation = 1
        });

    private void SyncGoldBalance(Wizard wizard)
        => SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEGOLD {
            Gold = wizard.GameStats.m_currentGold,
            MaxGold = wizard.GameStats.m_baseGoldPouch
        });

    // This message is fired when the PCS UI is closed.
    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PCS_UPDATEUSERWISHLIST))]
    private void ReceiveWishlistUpdate(WIZARD_12_PROTOCOL.MSG_PCS_UPDATEUSERWISHLIST message) {
        if (!WishlistData.TryFromByteString(message.Data, out _)) {
            Logger.Warning("Received invalid crown shop wishlist data.");
            return;
        }

        var wizard = GetActiveWizard();
        ApplyLocalWishlistUpdate(wizard, message.Data, message.WLItemsRemAftPur, sendToSelf: false);

        Logger.Information("Saved updated crown shop wishlist data for character {Id}",
            Logger.Args(wizard.CharId));
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_UPDATE_WISHLIST))]
    private void ReceiveWishlistUpdateInternal(CHARACTER_103_PROTOCOL.MSG_UPDATE_WISHLIST message) {
        var wizard = GetActiveWizard();
        if (wizard is null || wizard.CharId != message.CharId) {
            return;
        }

        ApplyLocalWishlistUpdate(wizard, message.WishlistData, message.RemovedTemplateId.ToString(), sendToSelf: true);
    }

    private void ApplyLocalWishlistUpdate(Wizard wizard, ByteString wishlistData, string removedItems, bool sendToSelf) {
        wizard.CrownShopWishlist = wishlistData;
        WizardCollection.UpdateCharacterCSWishlist(wizard);

        if (wizard.GameObject is not null) {
            if (CoreObjectFactory.FindBehaviorInstance<WishlistBehavior>(wizard.GameObject, out var wishlistBehavior)) {
                wishlistBehavior.m_wishlistData = wishlistData;
            }
            else {
                wizard.GameObject.m_inactiveBehaviors.Add(new WishlistBehavior {
                    m_behaviorTemplateNameID = 0x174F46F4,
                    m_wishlistData = wishlistData
                });
            }
        }

        var updateMsg = new WIZARD_12_PROTOCOL.MSG_PCS_UPDATEUSERWISHLIST {
            GlobalID = wizard.GameObjectID,
            Data = wishlistData,
            WLItemsRemAftPur = removedItems ?? string.Empty
        };

        if (sendToSelf) {
            SendToSocket(updateMsg);
        }

        ZoneBroadcast(updateMsg, isSelfless: true, targets: ZoneBroadcastTarget.Players);
        NotifyBuddiesOfWishlistUpdate(wizard, wishlistData, removedItems);
    }

    private void NotifyBuddiesOfWishlistUpdate(Wizard owner, ByteString wishlistData, string removedItems) {
        var updateMsg = new WIZARD_12_PROTOCOL.MSG_PCS_UPDATEUSERWISHLIST {
            GlobalID = owner.GameObjectID,
            Data = wishlistData,
            WLItemsRemAftPur = removedItems ?? string.Empty
        };

        var buddies = BuddyRelationshipCollection.GetBuddiesForWizard(owner.CharId);
        foreach (var buddy in buddies.Where(b => b is not null)) {
            if (!TryGetOnlinePlayer(buddy.CharId, out var onlineBuddy)) {
                continue;
            }

            var buddyActor = Context.ActorSelection(onlineBuddy.ActorPath);
            buddyActor.Tell(updateMsg);
            SendBuddyWishlistUpdate(buddyActor, owner, wishlistData);
        }
    }

    private static void SendBuddyWishlistUpdate(ICanTell targetActor, Wizard owner, ByteString wishlistData) {
        var hasEquippedPet = owner.EquipmentBehavior?.SlotList?.Any(
            s => s.SlotType == EquipmentSlotType.Pet && s.ItemId != 0) == true;
        var showPvpOption = owner.GameStats?.m_showPVPOption is > 0 and var opt ? opt : 1u;

        targetActor.Tell(new GAME_5_PROTOCOL.MSG_BUDDYSTATS {
            BuddyID = owner.GameObjectID,
            Level = (uint) (owner.MagicSchoolBehavior?.Level ?? 1),
            School = (uint) (owner.MagicSchoolBehavior?.MagicSchool ?? 0),
            Gender = (sbyte) (owner.WizardAvatar?.m_eGender ?? 0),
            ShowPVPOption = showPvpOption,
            PetStatBlockCRC = hasEquippedPet ? 1u : 0u,
            WishlistBlock = wishlistData.IsEmpty ? WishlistData.Empty : wishlistData,
            WishlistBlockCRC = 1
        }, ActorRefs.NoSender);
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_CrownShopLogging))]
    private void ReceiveCrownShopLogging(WIZARD2_53_PROTOCOL.MSG_CrownShopLogging message) {
        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_CrownShopLogging {
            Enabled = 0
        });
    }

    // The item window of an identified house item asks where the item can be had (Game/World/ItemSources).
    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_GETITEMINFO))]
    private void ReceiveGetItemInfo(WIZARD2_53_PROTOCOL.MSG_GETITEMINFO message)
        => SendToSocket(Game.World.ItemSources.InfoFor(message.ItemID));

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PCS_PATCH))]
    private void ReceivePCsPatch(WIZARD_12_PROTOCOL.MSG_PCS_PATCH message) {
        Logger.Warning("What is MSG_PCS_PATCH for? This is called when someone opens player gifts");
    }
}
