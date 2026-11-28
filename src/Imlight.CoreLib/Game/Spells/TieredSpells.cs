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
 *
 * ========================================================================
 * SPELL UPGRADES (TIERED SPELLS)
 * ========================================================================
 *
 * PURPOSE:
 * Spell upgrades as the game has them: a tiered spell (Fire Cat, Daybreaker, ...) is upgraded tier by tier with
 * that spell's own Spellement (a ReagentShard reagent), and from tier 2 the wizard picks a path (A, B, C, D).
 *
 * USAGE EXAMPLE:
 * var visibility = TieredSpells.Visibility(wizard);
 * var result = TieredSpells.TryUpgrade(playerActor, wizard, fromId, toId, out var message);
 *
 * NOTE:
 * - Root.wad's TieredSpells.xml (TieredSpellConfig) lists the 283 spell groups in the order the game counts them;
 *   each names its tier one spell and its Spellement (m_shardType). TieredSpellsGroupInfo.xml says which group
 *   every upgraded spell is in. The spells themselves are TieredSpellTemplate: m_nextTierSpells are the choices,
 *   m_newShardCost (or the older m_shardCost) is what the upgrade into that spell costs.
 * - The game asks with MSG_CANSEETIEREDSPELLGROUPS and reads Visibility as a binary TieredSpellGroupVisibility
 *   (ClientTieredSpellManager::MSG_CanSeeTieredSpellGroups, one entry per group, 1 = shown). Read from the game
 *   program, 2026-10-24.
 * Like the game, every tier unlocked on every path stays known ([SpellUpgrades] KeepEveryTier); copies of the spell
 *   upgraded from in the decks become the new tier. The game sends SpellID 0 when it thinks the spell before is not
 *   known, so the tiers before every known tier are put back for free (v0.10.250 took the old tier away).
 *
 * TODO:
 * - The Spellements 2.0 "multiple paths" messages (prep, reset, refund all) are not answered.
 *
 * Created by: Jay
 * Version: KALI 1.0
 * Last Updated: 10/24/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Spells;

/// <summary>
/// Spell upgrades: the game's tiered spells, upgraded with Spellements.
/// </summary>
internal static class TieredSpells {

    private const string CONFIG_FILE = "TieredSpells.xml";
    private const string GROUP_INFO_FILE = "TieredSpellsGroupInfo.xml";
    private const string RETIRED_FILE = "TieredSpellsRetired.xml";

    // The game reads the visibility with this property mask (Save | Public).
    private const PropertyFlags VISIBILITY_MASK = PropertyFlags.Prop_Save | PropertyFlags.Prop_Public;

    // [SpellUpgrades]
    private static bool s_enabled => ConfigurationManager.GetValue("SpellUpgrades.Enabled", true);
    private static bool s_oldCosts => ConfigurationManager.GetValue("SpellUpgrades.UseOldCosts", false);
    private static int s_costPercent => ConfigurationManager.GetValue("SpellUpgrades.CostPercent", 100);
    private static bool s_showAll => ConfigurationManager.GetValue("SpellUpgrades.ShowAllGroups", false);
    private static bool s_keepEveryTier => ConfigurationManager.GetValue("SpellUpgrades.KeepEveryTier", true);
    private static bool s_showHeldSpellements => ConfigurationManager.GetValue("SpellUpgrades.ShowGroupsOfHeldSpellements", true);

    private static readonly object s_lock = new();
    private static bool s_loaded;
    private static List<TieredSpellGroup> s_groups = [];
    private static readonly Dictionary<string, int> s_groupOfSpell = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, TieredSpellRetiredSpellData> s_retired = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, uint> s_templateIds = new(StringComparer.OrdinalIgnoreCase);
    // Spell name -> the spells whose next tiers name it.
    private static readonly Dictionary<string, List<string>> s_previous = new(StringComparer.OrdinalIgnoreCase);

    internal static bool Enabled => s_enabled;

    /// <summary>The spell groups in the game's order (the index is the game's group number).</summary>
    internal static IReadOnlyList<TieredSpellGroup> Groups {
        get {
            Load();

            return s_groups;
        }
    }

    private static void Load() {
        if (s_loaded) {
            return;
        }

        lock (s_lock) {
            if (s_loaded) {
                return;
            }

            try {
                var config = RootArchiveLoader.GetFile<TieredSpellConfig>(CONFIG_FILE);
                s_groups = config?.m_tieredSpellGroupList?.Where(g => g is not null).ToList() ?? [];
                if (config?.m_tieredSpellGroupList is not null && s_groups.Count != config.m_tieredSpellGroupList.Count) {
                    // An empty entry would shift every group number after it.
                    s_groups = [.. config.m_tieredSpellGroupList];
                }

                for (var i = 0; i < s_groups.Count; i++) {
                    string tierOne = s_groups[i]?.m_tierOneSpell;
                    if (!string.IsNullOrEmpty(tierOne)) {
                        s_groupOfSpell[tierOne] = i;
                    }
                }

                var info = RootArchiveLoader.GetFile<TieredSpellGroupInfoList>(GROUP_INFO_FILE);
                foreach (var entry in info?.m_tieredSpellGroupInfoList ?? []) {
                    string name = entry?.m_spellName;
                    var data = entry?.m_theTieredSpellGroupInfoData;
                    if (string.IsNullOrEmpty(name) || data is null || data.m_tsGroupIndex < 0 || data.m_tsGroupIndex >= s_groups.Count) {
                        continue;
                    }

                    s_groupOfSpell[name] = data.m_tsGroupIndex;
                }

                var retired = RootArchiveLoader.GetFile<TieredSpellRetired>(RETIRED_FILE);
                foreach (var entry in retired?.m_tieredSpellRetiredList ?? []) {
                    string name = entry?.m_spellName;
                    if (!string.IsNullOrEmpty(name)) {
                        s_retired[name] = entry;
                    }
                }

                foreach (var (_, template) in SpellFactory.AllSpellTemplates()) {
                    if (template is not TieredSpellTemplate tiered) {
                        continue;
                    }

                    foreach (var next in tiered.m_nextTierSpells ?? []) {
                        string nextName = next;
                        if (string.IsNullOrEmpty(nextName)) {
                            continue;
                        }

                        if (!s_previous.TryGetValue(nextName, out var list)) {
                            s_previous[nextName] = list = [];
                        }

                        list.Add(tiered.m_name);
                    }
                }

                Logger.Information("Spell upgrades | {0} spell groups, {1} upgradable spells, {2} retired.",
                    Logger.Args(s_groups.Count, s_groupOfSpell.Count, s_retired.Count));
            }
            catch (Exception ex) {
                Logger.Error("Spell upgrades | The game's spell upgrade files could not be read. {0}", Logger.Args(ex.Message));
            }

            s_loaded = true;
        }
    }

    /// <summary>The group number a spell is in, or -1.</summary>
    internal static int GroupOf(string spellName) {
        Load();

        return !string.IsNullOrEmpty(spellName) && s_groupOfSpell.TryGetValue(spellName, out var group) ? group : -1;
    }

    /// <summary>
    /// The spell group of a spell template, or -1: what the game's spellbook list (SpellIDTracker
    /// m_tieredSpellGroupIndex) needs to know which upgrade tiers a wizard has unlocked.
    /// </summary>
    internal static int GroupOfTemplate(uint templateId)
        => CoreObjectFactory.GetCoreTemplate(templateId) is TieredSpellTemplate template ? GroupOf(template.m_name) : -1;

    /// <summary>
    /// The upgradable spells to leave out of the spellbook the game is told about: every one the wizard has gone past,
    /// so only the latest tier of each path is there, as on the real servers, where an upgrade takes the place of the
    /// spell before it. The game's upgrade window needs this to unlock tier two of a path, to put its white box only on
    /// the latest tier, and to offer only the latest tier for decks. The server still keeps every tier.
    /// </summary>
    internal static HashSet<uint> SpellsHiddenFromGame(IEnumerable<uint> learned) {
        var hidden = new HashSet<uint>();
        if (!s_enabled || !s_keepEveryTier || learned is null) {
            return hidden;
        }

        var known = learned.ToHashSet();
        foreach (var templateId in known) {
            if (CoreObjectFactory.GetCoreTemplate(templateId) is not TieredSpellTemplate template) {
                continue;
            }

            var group = GroupOf(template.m_name);
            if (group < 0) {
                continue;
            }

            // Any upgrade of a group goes past its tier one spell, even when the tiers between are missing.
            var tierOneId = TemplateIdOf(Groups[group].m_tierOneSpell);
            if (tierOneId != 0 && tierOneId != templateId) {
                hidden.Add(tierOneId);
            }

            if (template.m_nextTierSpells?.Any(n => known.Contains(TemplateIdOf((string) n))) == true) {
                hidden.Add(templateId);
            }
        }

        return hidden;
    }

    // Takes the spells of a group the wizard has now gone past out of the game's spellbook list (see
    // SpellsHiddenFromGame). Only the game's list changes; the server keeps the spells.
    private static void HideOlderTiersFromGame(IActorRef playerActor, Wizard wizard, int group) {
        if (!s_keepEveryTier || playerActor is null || group < 0) {
            return;
        }

        var learned = wizard.SpellbookBehavior.LearnedSpellTemplateIds?.ToList() ?? [];
        foreach (var templateId in SpellsHiddenFromGame(learned)) {
            if (learned.Contains(templateId) && GroupOfTemplate(templateId) == group) {
                playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMBOOK { SpellID = (int) templateId });
            }
        }
    }

    /// <summary>The spell template with this template ID or name hash (the game uses both), or null.</summary>
    internal static SpellTemplate ResolveTemplate(uint id, out uint templateId) {
        templateId = 0;
        if (id == 0) {
            return null;
        }

        if (CoreObjectFactory.GetCoreTemplate(id) is SpellTemplate byId) {
            templateId = id;

            return byId;
        }

        _ = SpellFactory.Exists("");
        var fromHash = SpellFactory.GetTemplateIdByHash(id);
        if (fromHash != 0 && CoreObjectFactory.GetCoreTemplate(fromHash) is SpellTemplate byHash) {
            templateId = fromHash;

            return byHash;
        }

        return null;
    }

    /// <summary>The template ID of the spell with this name, or 0.</summary>
    internal static uint TemplateIdOf(string spellName) {
        if (string.IsNullOrEmpty(spellName)) {
            return 0;
        }

        lock (s_templateIds) {
            if (s_templateIds.TryGetValue(spellName, out var cached)) {
                return cached;
            }
        }

        uint id = 0;
        if (SpellFactory.Exists(spellName)) {
            id = SpellFactory.GetTemplateIdByHash(StringHash.Compute(spellName));
        }

        lock (s_templateIds) {
            s_templateIds[spellName] = id;
        }

        return id;
    }

    /// <summary>What upgrading into this spell costs in Spellements.</summary>
    internal static int CostOf(TieredSpellTemplate target) {
        if (target is null) {
            return 0;
        }

        var cost = s_oldCosts || target.m_newShardCost <= 0 ? target.m_shardCost : target.m_newShardCost;

        return Math.Max(0, (int) Math.Ceiling(cost * Math.Max(0, s_costPercent) / 100.0));
    }

    /// <summary>The Spellement of a spell group (a reagent template ID), or 0.</summary>
    internal static ulong ShardOf(int group)
        => group >= 0 && group < Groups.Count && s_groups[group] is not null ? s_groups[group].m_shardType.Full : 0;

    /// <summary>How many of this Spellement the wizard has.</summary>
    internal static int ShardCount(Wizard wizard, ulong shardTemplateId) {
        if (shardTemplateId == 0) {
            return 0;
        }

        return wizard?.AlchemyBehavior?.Reagents?
            .Where(r => r is not null && (ulong) r.m_templateID == shardTemplateId)
            .Sum(r => Math.Max(0, r.m_quantity)) ?? 0;
    }

    /// <summary>The upgradable spells the wizard knows: template ID, template and group number.</summary>
    internal static List<(uint TemplateId, TieredSpellTemplate Template, int Group)> KnownTieredSpells(Wizard wizard) {
        var known = new List<(uint, TieredSpellTemplate, int)>();
        foreach (var templateId in wizard?.SpellbookBehavior?.LearnedSpellTemplateIds?.ToList() ?? []) {
            if (CoreObjectFactory.GetCoreTemplate(templateId) is not TieredSpellTemplate template) {
                continue;
            }

            var group = GroupOf(template.m_name);
            if (group >= 0) {
                known.Add((templateId, template, group));
            }
        }

        return known;
    }

    /// <summary>The upgrades this spell can take next, with what each costs.</summary>
    internal static List<(string Name, uint TemplateId, TieredSpellTemplate Template, int Cost)> NextTiers(TieredSpellTemplate spell) {
        var next = new List<(string, uint, TieredSpellTemplate, int)>();
        foreach (var nameString in spell?.m_nextTierSpells ?? []) {
            string name = nameString;
            var id = TemplateIdOf(name);
            if (id == 0 || CoreObjectFactory.GetCoreTemplate(id) is not TieredSpellTemplate template || template.m_retired) {
                continue;
            }

            next.Add((name, id, template, CostOf(template)));
        }

        return next;
    }

    /// <summary>
    /// The game's TieredSpellGroupVisibility for this wizard: a group shows when the wizard knows one of its spells or
    /// holds its Spellement ([SpellUpgrades] ShowGroupsOfHeldSpellements), and can upgrade when a known spell of it has
    /// a next tier the wizard has the Spellements for.
    /// </summary>
    internal static TieredSpellGroupVisibility Visibility(Wizard wizard) {
        var groups = Groups;
        var visible = new byte[groups.Count];
        var canUpgrade = new int[groups.Count];
        if (s_showAll) {
            Array.Fill(visible, (byte) 1);
        }

        if (s_showHeldSpellements) {
            var held = wizard?.AlchemyBehavior?.Reagents?
                .Where(r => r is not null && r.m_quantity > 0)
                .Select(r => (ulong) r.m_templateID)
                .ToHashSet() ?? [];
            for (var group = 0; group < groups.Count; group++) {
                var shard = ShardOf(group);
                if (shard != 0 && held.Contains(shard)) {
                    visible[group] = 1;
                }
            }
        }

        foreach (var (_, template, group) in KnownTieredSpells(wizard)) {
            visible[group] = 1;
            var shards = ShardCount(wizard, ShardOf(group));
            if (NextTiers(template).Any(n => n.Cost <= shards)) {
                canUpgrade[group] = 1;
            }
        }

        return new TieredSpellGroupVisibility {
            m_visibilityList = [.. visible],
            m_canUpgradeList = [.. canUpgrade],
            m_doPrepTieredSpellForMPList = [.. new byte[groups.Count]],
        };
    }

    /// <summary>The visibility answer for the game, or null when it cannot be made.</summary>
    internal static WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS VisibilityMessage(Wizard wizard) {
        try {
            var serializer = new ObjectSerializer(Versionable: false);
            var visibility = Visibility(wizard);
            Logger.Debug("Spell upgrades | {0} of {1} spell groups show, {2} can be upgraded.", Logger.Args(
                visibility.m_visibilityList.Count(v => v != 0), visibility.m_visibilityList.Count(),
                visibility.m_canUpgradeList.Count(v => v != 0)));
            if (!serializer.Serialize(visibility, VISIBILITY_MASK, out var data)) {
                Logger.Error("Spell upgrades | The spell group list could not be serialized.");

                return null;
            }

            return new WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS {
                Visibility = data,
                CheckTieredSpellNotifications = 0,
                ShardType = 0,
            };
        }
        catch (Exception ex) {
            Logger.Error("Spell upgrades | The spell group list could not be made. {0}", Logger.Args(ex.Message));

            return null;
        }
    }

    /// <summary>
    /// Upgrades a spell the wizard knows into one of its next tiers, paying that tier's Spellements, and tells the
    /// game. A tier one spell that costs Spellements itself (Daybreaker - T01 - Base) can be bought with from 0.
    /// </summary>
    /// <returns>True when upgraded; <paramref name="message"/> says what happened in plain words.</returns>
    internal static bool TryUpgrade(IActorRef playerActor, Wizard wizard, uint fromId, uint toId, out string message) {
        message = "";
        if (!s_enabled) {
            message = "Spell upgrades are turned off on this server ([SpellUpgrades] Enabled).";

            return false;
        }

        if (wizard is null) {
            message = "No wizard.";

            return false;
        }

        if (ResolveTemplate(toId, out var toTemplateId) is not TieredSpellTemplate target) {
            message = $"The spell to upgrade into ({toId}) is not an upgradable spell.";

            return false;
        }

        string targetName = target.m_name;
        if (target.m_retired) {
            message = $"{targetName} is retired in the game and cannot be learned any more.";

            return false;
        }

        var group = GroupOf(targetName);
        if (group < 0) {
            message = $"{targetName} is in no spell group.";

            return false;
        }

        if (wizard.SpellbookBehavior.HasSpell(toTemplateId)) {
            message = $"You already know {targetName}.";

            return false;
        }

        // The spell being upgraded: the one the game named, else the known spell of the group that leads to it.
        uint fromTemplateId = 0;
        TieredSpellTemplate from = null;
        if (ResolveTemplate(fromId, out var namedId) is TieredSpellTemplate named && wizard.SpellbookBehavior.HasSpell(namedId)) {
            fromTemplateId = namedId;
            from = named;
        }

        if ((from is null || !LeadsTo(from, targetName)) && RestoreEarlierTiers(playerActor, wizard) > 0) {
            Logger.Information("Spell upgrades | Put back the earlier tiers of {0}'s upgraded spells.",
                Logger.Args(wizard.PlayerNameBehavior?.GetWizardName()));
        }

        // The tiers to unlock: the game's multiple paths window can pick a tier further along a path (tier 5 when
        // tier 3 is the last one known), and then pays for every tier up to it at once (Mortality T4 + T5 = 350).
        var chain = new List<string> { targetName };
        if (from is null || !LeadsTo(from, targetName)) {
            chain = ChainFromKnown(wizard, targetName, out var startName);
            from = startName is null ? null : CoreObjectFactory.GetCoreTemplate(TemplateIdOf(startName)) as TieredSpellTemplate;
            fromTemplateId = from is null ? 0 : TemplateIdOf(startName);
            chain ??= [targetName];
        }

        var chainIds = chain.Select(TemplateIdOf).ToList();
        var chainTemplates = chainIds.Select(id => CoreObjectFactory.GetCoreTemplate(id) as TieredSpellTemplate).ToList();
        var cost = chainTemplates.Sum(t => t is null ? 0 : CostOf(t));
        var isTierOne = string.Equals((string) Groups[group].m_tierOneSpell, targetName, StringComparison.OrdinalIgnoreCase);
        if (chainIds.Any(id => id == 0) || chainTemplates.Any(t => t is null) || (from is null && !(isTierOne && cost > 0))) {
            message = $"You need the spell before {chain[0]} first.";

            return false;
        }

        var shard = ShardOf(group);
        var have = ShardCount(wizard, shard);
        if (have < cost) {
            message = $"{targetName} needs {cost} {ShardName(shard)} Spellements. You have {have}.";

            return false;
        }

        if (!TakeShards(playerActor, wizard, shard, cost)) {
            message = "The Spellements could not be taken.";

            return false;
        }

        var learned = new List<uint>();
        foreach (var id in chainIds) {
            var spell = SpellFactory.GetSpell(id);
            if (spell is null || !wizard.LearnSpell(spell)) {
                // Give back what was paid for the tiers that could not be learned, and keep the ones that were.
                var unpaid = chainTemplates.Skip(learned.Count).Sum(CostOf);
                LootGranter.GrantReagent(playerActor, wizard, shard, unpaid);
                foreach (var done in learned) {
                    playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK { SpellID = (int) done });
                }

                message = $"{(string) chainTemplates[learned.Count].m_name} could not be learned.";

                return false;
            }

            learned.Add(id);
        }

        if (!s_keepEveryTier && from is not null && wizard.UnlearnSpell(fromTemplateId)) {
            playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMBOOK { SpellID = (int) fromTemplateId });
        }

        foreach (var id in learned) {
            playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK { SpellID = (int) id });
        }

        HideOlderTiersFromGame(playerActor, wizard, group);
        var swapped = from is null ? 0 : SwapInDecks(playerActor, wizard, fromTemplateId, toTemplateId);

        message = from is null
            ? $"You learned {targetName} for {cost} Spellements."
            : $"{(string) from.m_name} {(s_keepEveryTier ? "unlocked" : "became")} {string.Join(", ", chain)} for {cost} Spellements" + (swapped > 0 ? $"; {swapped} card(s) in your decks changed too." : ".");
        Logger.Information("Spell upgrades | {0}: {1}", Logger.Args(wizard.PlayerNameBehavior?.GetWizardName(), message));

        return true;
    }

    /// <summary>
    /// Takes a retired upgrade back: the wizard gets the Spellements it cost (times the group's return rate) and
    /// the spell it came from (or the group's tier one spell).
    /// </summary>
    internal static bool TryRefund(IActorRef playerActor, Wizard wizard, uint spellId, uint oldSpellId, out string message) {
        message = "";
        if (!s_enabled || wizard is null) {
            message = "Spell upgrades are turned off.";

            return false;
        }

        Load();
        uint retiredId = 0;
        SpellTemplate retired = null;
        TieredSpellRetiredSpellData data = null;
        foreach (var id in new[] { spellId, oldSpellId }) {
            if (ResolveTemplate(id, out var templateId) is SpellTemplate template && wizard.SpellbookBehavior.HasSpell(templateId)
                && s_retired.TryGetValue((string) template.m_name, out var entry)) {
                retiredId = templateId;
                retired = template;
                data = entry;

                break;
            }
        }

        if (retired is null) {
            message = "You know no retired upgrade to refund.";

            return false;
        }

        string retiredName = retired.m_name;
        var group = GroupOf(retiredName);
        if (group < 0) {
            group = GroupOf(TierOneNameOf(retiredName));
        }

        if (group < 0) {
            message = $"{retiredName} is in no spell group.";

            return false;
        }

        // Back to the spell the game named, else to the tier one spell.
        var backId = 0u;
        foreach (var id in new[] { oldSpellId, spellId }) {
            if (ResolveTemplate(id, out var templateId) is SpellTemplate template && templateId != retiredId
                && !s_retired.ContainsKey((string) template.m_name)) {
                backId = templateId;

                break;
            }
        }

        if (backId == 0) {
            backId = TemplateIdOf(Groups[group].m_tierOneSpell);
        }

        var spent = s_oldCosts || data.m_totalShardsToUpgradeNew <= 0 ? data.m_totalShardsToUpgrade : data.m_totalShardsToUpgradeNew;
        var refund = (int) Math.Floor(Math.Max(0, spent) * (Groups[group].m_returnRate == 0 ? 100 : Groups[group].m_returnRate) / 100.0);

        if (wizard.UnlearnSpell(retiredId)) {
            playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMBOOK { SpellID = (int) retiredId });
        }

        var back = backId == 0 ? null : SpellFactory.GetSpell(backId);
        if (back is not null && !wizard.SpellbookBehavior.HasSpell(backId) && wizard.LearnSpell(back)) {
            playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK { SpellID = (int) backId });
        }

        if (backId != 0) {
            SwapInDecks(playerActor, wizard, retiredId, backId);
        }

        var shard = ShardOf(group);
        var given = refund > 0 ? LootGranter.GrantReagent(playerActor, wizard, shard, refund) : 0;
        message = $"{retiredName} was refunded: {given} Spellements back.";
        Logger.Information("Spell upgrades | {0}: {1}", Logger.Args(wizard.PlayerNameBehavior?.GetWizardName(), message));

        return true;
    }

    /// <summary>
    /// The unknown tiers leading to <paramref name="targetName"/>, nearest first and ending with it, from the closest
    /// spell the wizard knows (<paramref name="startName"/>), or null when no known spell leads there.
    /// </summary>
    private static List<string> ChainFromKnown(Wizard wizard, string targetName, out string startName) {
        startName = null;
        var towardTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [targetName] = null };
        var queue = new Queue<string>([targetName]);
        while (queue.Count > 0) {
            var name = queue.Dequeue();
            if (!s_previous.TryGetValue(name, out var earlier)) {
                continue;
            }

            foreach (var previous in earlier) {
                var id = TemplateIdOf(previous);
                if (id != 0 && wizard.SpellbookBehavior.HasSpell(id)) {
                    startName = previous;
                    var chain = new List<string>();
                    for (var step = name; step is not null; step = towardTarget[step]) {
                        chain.Add(step);
                    }

                    return chain;
                }

                if (id == 0 || towardTarget.ContainsKey(previous)
                    || CoreObjectFactory.GetCoreTemplate(id) is TieredSpellTemplate { m_retired: true }) {
                    continue;
                }

                towardTarget[previous] = name;
                queue.Enqueue(previous);
            }
        }

        return null;
    }

    /// <summary>
    /// With [SpellUpgrades] KeepEveryTier, teaches for free every tier before a tier the wizard knows (back to the
    /// tier one spell), so all paths stay open. Returns how many spells were put back.
    /// </summary>
    internal static int RestoreEarlierTiers(IActorRef playerActor, Wizard wizard) {
        if (!s_keepEveryTier || wizard is null) {
            return 0;
        }

        Load();
        var known = new HashSet<string>(KnownTieredSpells(wizard).Select(k => (string) k.Template.m_name), StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(known);
        var restored = 0;
        while (queue.Count > 0) {
            var name = queue.Dequeue();
            if (!s_previous.TryGetValue(name, out var earlier)) {
                continue;
            }

            foreach (var previous in earlier) {
                if (known.Contains(previous)) {
                    continue;
                }

                var id = TemplateIdOf(previous);
                if (id == 0 || CoreObjectFactory.GetCoreTemplate(id) is TieredSpellTemplate { m_retired: true }
                    || GroupOf(previous) < 0) {
                    continue;
                }

                known.Add(previous);
                queue.Enqueue(previous);
                if (wizard.SpellbookBehavior.HasSpell(id)) {
                    continue;
                }

                // Earlier tiers stay hidden from the game (SpellsHiddenFromGame), so the game is not told.
                var spell = SpellFactory.GetSpell(id);
                if (spell is not null && wizard.LearnSpell(spell)) {
                    restored++;
                }
            }
        }

        return restored;
    }

    // "Fire Cat - T03 - A" -> "Fire Cat".
    private static string TierOneNameOf(string name) {
        var cut = name.IndexOf(" - T", StringComparison.Ordinal);

        return cut > 0 ? name[..cut] : name;
    }

    private static bool LeadsTo(TieredSpellTemplate from, string targetName)
        => from?.m_nextTierSpells?.Any(n => string.Equals((string) n, targetName, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The name the game shows for a Spellement (the reagent's display name), or its template ID.</summary>
    internal static string ShardName(ulong shardTemplateId) {
        var template = CoreObjectFactory.GetCoreTemplate(shardTemplateId) as WizItemTemplate;
        string display = template?.m_displayName;
        var shown = string.IsNullOrEmpty(display) ? null : Locale.GetEnglishName(display);

        return !string.IsNullOrEmpty(shown) ? shown : shardTemplateId.ToString();
    }

    private static bool TakeShards(IActorRef playerActor, Wizard wizard, ulong shardTemplateId, int count) {
        if (count <= 0) {
            return true;
        }

        var stacks = wizard.AlchemyBehavior?.Reagents?
            .Where(r => r is not null && (ulong) r.m_templateID == shardTemplateId && r.m_quantity > 0)
            .ToList() ?? [];
        var left = count;
        foreach (var stack in stacks) {
            if (left <= 0) {
                break;
            }

            var reagentId = stack.m_globalID.Full;
            var take = Math.Min(left, stack.m_quantity);

            // All but one straight off the stack, then the last through the bag so it saves once.
            stack.m_quantity -= take - 1;
            if (!wizard.RemoveReagent(reagentId, out var after)) {
                stack.m_quantity += take - 1;

                return false;
            }

            left -= take;
            if (after is not null && after.m_quantity > 0) {
                playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_REAGENTUPDATE { GlobalID = wizard.GameObjectID, ItemID = after.m_globalID, Quantity = after.m_quantity });
            }
            else {
                playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_REAGENTREMOVE { GlobalID = wizard.GameObjectID, ItemID = reagentId });
            }
        }

        return left <= 0;
    }

    /// <summary>Changes every copy of a spell in the wizard's decks into another spell. Returns how many changed.</summary>
    /// <summary>
    /// Takes every upgraded tier of a spell group out of the spellbook, leaving the tier one spell (taught if missing),
    /// for upgrades that came from somewhere else, such as a top tier learned with .sb learn. Deck copies go back to tier
    /// one. Spellements are not given back. Returns how many tiers were removed.
    /// </summary>
    internal static int ResetGroup(IActorRef playerActor, Wizard wizard, int group) {
        if (wizard is null || group < 0 || group >= Groups.Count) {
            return 0;
        }

        string tierOneName = Groups[group].m_tierOneSpell;
        var tierOneId = TemplateIdOf(tierOneName);
        if (tierOneId == 0) {
            return 0;
        }

        if (!wizard.SpellbookBehavior.HasSpell(tierOneId) && SpellFactory.GetSpell(tierOneId) is { } tierOne) {
            wizard.LearnSpell(tierOne);
        }

        var removed = 0;
        foreach (var (templateId, _, known) in KnownTieredSpells(wizard)) {
            if (known != group || templateId == tierOneId) {
                continue;
            }

            SwapInDecks(playerActor, wizard, templateId, tierOneId);
            if (wizard.UnlearnSpell(templateId)) {
                playerActor?.Tell(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMBOOK { SpellID = (int) templateId });
                removed++;
            }
        }

        // With no upgrades left, the game shows the tier one spell again.
        if (wizard.SpellbookBehavior.HasSpell(tierOneId)) {
            playerActor?.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK { SpellID = (int) tierOneId });
        }

        return removed;
    }

    private static int SwapInDecks(IActorRef playerActor, Wizard wizard, uint fromTemplateId, uint toTemplateId) {
        var swapped = 0;
        try {
            var decks = (wizard.InventoryBehavior?.Items ?? []).Concat(wizard.EquipmentBehavior?.EquippedItems ?? [])
                .Where(item => item is not null)
                .GroupBy(item => item.m_globalID.Full)
                .Select(g => g.First())
                .ToList();
            foreach (var deck in decks) {
                if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deck, out var deckBehavior)) {
                    continue;
                }

                var copies = (int) (deckBehavior.m_spellList?.Where(s => s.m_templateID == fromTemplateId).Sum(s => (long) s.m_quantity) ?? 0);
                var deckId = deck.m_globalID.Full;
                for (var i = 0; i < copies; i++) {
                    if (!wizard.RemoveSpellFromDeck(fromTemplateId, deckId)) {
                        break;
                    }

                    playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMDECK { SpellID = (int) fromTemplateId, DeckID = deckId, Success = 1 });
                    if (wizard.AddSpellToDeck(toTemplateId, deckId)) {
                        playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTODECK { SpellID = (int) toTemplateId, DeckID = deckId, Success = 1 });
                        swapped++;
                    }
                }
            }
        }
        catch (Exception ex) {
            Logger.Error("Spell upgrades | Changing the cards in the decks failed. {0}", Logger.Args(ex.Message));
        }

        return swapped;
    }

    /// <summary>Gives the wizard this many Spellements of every spell group it knows a spell of. Returns the total.</summary>
    internal static int GiveShardsForKnownSpells(IActorRef playerActor, Wizard wizard, int each) {
        var total = 0;
        foreach (var group in KnownTieredSpells(wizard).Select(k => k.Group).Distinct()) {
            var shard = ShardOf(group);
            if (shard == 0) {
                continue;
            }

            // Sets the count to exactly this many: the window shows "999+" above 999, so more is trimmed too.
            var have = ShardCount(wizard, shard);
            if (have > each) {
                TakeShards(playerActor, wizard, shard, have - each);
            }
            else if (have < each) {
                total += LootGranter.GrantReagent(playerActor, wizard, shard, each - have);
            }
        }

        return total;
    }

    /// <summary>
    /// Ahziael's Spells page "Max Spellements" and `.maxspellements`: for every upgradable spell group the wizard
    /// already knows a spell of, teaches every tier of every path for free (no Spellements taken). Retired tiers are
    /// skipped. The game is told about the new spells, then only the latest tier of each path stays in its list, as
    /// after an upgrade. Deck copies of a tier that was passed change into the top tier along the first path (A), like
    /// `.upgrade` does.
    /// </summary>
    /// <returns>How many groups got new tiers and how many tiers were taught.</returns>
    internal static (int Groups, int Tiers, List<string> Names) MaxKnownGroups(IActorRef playerActor, Wizard wizard) {
        var names = new List<string>();
        if (!s_enabled || wizard is null) {
            return (0, 0, names);
        }

        Load();
        var groupsDone = 0;
        var tiers = 0;
        foreach (var group in KnownTieredSpells(wizard).Select(k => k.Group).Distinct().OrderBy(g => g).ToList()) {
            string tierOne = Groups[group]?.m_tierOneSpell;
            if (string.IsNullOrEmpty(tierOne)) {
                continue;
            }

            var before = wizard.SpellbookBehavior.LearnedSpellTemplateIds?.ToHashSet() ?? [];
            var learned = new List<uint>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>([tierOne]);
            while (queue.Count > 0) {
                var name = queue.Dequeue();
                var id = TemplateIdOf(name);
                if (!seen.Add(name) || id == 0 || CoreObjectFactory.GetCoreTemplate(id) is not TieredSpellTemplate template || template.m_retired) {
                    continue;
                }

                if (!wizard.SpellbookBehavior.HasSpell(id) && SpellFactory.GetSpell(id) is { } spell && wizard.LearnSpell(spell)) {
                    learned.Add(id);
                }

                foreach (var next in template.m_nextTierSpells ?? []) {
                    queue.Enqueue((string) next);
                }
            }

            if (learned.Count == 0) {
                continue;
            }

            groupsDone++;
            tiers += learned.Count;
            names.Add(TierOneNameOf(tierOne));
            if (playerActor is not null) {
                foreach (var id in learned) {
                    playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK { SpellID = (int) id });
                }

                HideOlderTiersFromGame(playerActor, wizard, group);

                // Deck cards of a tier that is now passed become the top tier of path A.
                var top = TopOfFirstPath(tierOne);
                var hidden = SpellsHiddenFromGame(wizard.SpellbookBehavior.LearnedSpellTemplateIds?.ToList() ?? []);
                if (top != 0) {
                    foreach (var id in before.Where(id => id != top && hidden.Contains(id) && GroupOfTemplate(id) == group)) {
                        SwapInDecks(playerActor, wizard, id, top);
                    }
                }
            }
        }

        if (tiers > 0) {
            Logger.Information("Spell upgrades | {0}: Max Spellements taught {1} tiers in {2} spells.",
                Logger.Args(wizard.PlayerNameBehavior?.GetWizardName(), tiers, groupsDone));
        }

        return (groupsDone, tiers, names);
    }

    // The last tier along the first path (A) from a tier one spell, or 0.
    private static uint TopOfFirstPath(string tierOne) {
        var name = tierOne;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (seen.Add(name)) {
            if (CoreObjectFactory.GetCoreTemplate(TemplateIdOf(name)) is not TieredSpellTemplate template) {
                break;
            }

            var next = NextTiers(template).OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
            if (next.Template is null) {
                break;
            }

            name = next.Name;
        }

        return TemplateIdOf(name);
    }

    /// <summary>
    /// What it still costs to max every spell tree on the wizard's upgrade page (`.spellements full`): every tier of
    /// every path of each group that shows, less the tiers already known (and the tiers before them). Groups that use
    /// the same Spellement are added together. Returns Spellement -> (Spellements still needed, groups counted).
    /// </summary>
    internal static Dictionary<ulong, (int Cost, int Groups)> CostToMaxShownGroups(Wizard wizard) {
        var needs = new Dictionary<ulong, (int Cost, int Groups)>();
        if (wizard is null) {
            return needs;
        }

        var shown = Visibility(wizard).m_visibilityList.Select((v, i) => (v, i)).Where(x => x.v != 0).Select(x => x.i).ToList();
        foreach (var group in shown) {
            var shard = ShardOf(group);
            string tierOne = Groups[group]?.m_tierOneSpell;
            if (shard == 0 || string.IsNullOrEmpty(tierOne)) {
                continue;
            }

            var done = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var cost = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>([tierOne]);
            while (queue.Count > 0) {
                var name = queue.Dequeue();
                if (!seen.Add(name) || CoreObjectFactory.GetCoreTemplate(TemplateIdOf(name)) is not TieredSpellTemplate template || template.m_retired) {
                    continue;
                }

                if (!KnownOrPassed(wizard, template, done, [])) {
                    cost += CostOf(template);
                }

                foreach (var next in template.m_nextTierSpells ?? []) {
                    queue.Enqueue((string) next);
                }
            }

            needs.TryGetValue(shard, out var sum);
            needs[shard] = (sum.Cost + cost, sum.Groups + 1);
        }

        return needs;
    }

    // A tier counts as had when the wizard knows it or any tier after it (with KeepEveryTier off, upgrading takes the
    // earlier tier away).
    private static bool KnownOrPassed(Wizard wizard, TieredSpellTemplate template, Dictionary<string, bool> done, HashSet<string> visiting) {
        string name = template.m_name;
        if (done.TryGetValue(name, out var cached)) {
            return cached;
        }

        if (!visiting.Add(name)) {
            return false;
        }

        var had = wizard.SpellbookBehavior.HasSpell(TemplateIdOf(name));
        foreach (var next in template.m_nextTierSpells ?? []) {
            if (had) {
                break;
            }

            had = CoreObjectFactory.GetCoreTemplate(TemplateIdOf((string) next)) is TieredSpellTemplate after && KnownOrPassed(wizard, after, done, visiting);
        }

        done[name] = had;

        return had;
    }

    /// <summary>
    /// The game's Spellements 2.0 list of spells "done prep for multiple paths". A spell not on it uses the old upgrade
    /// window, which shows only one path as unlocked (Poison path A looked locked after path B, though known). Every
    /// upgradable spell is on it, so all paths show what the wizard knows. Group numbers are added too, in case the
    /// game keys the list by group; they never clash with template IDs.
    /// </summary>
    internal static WIZARD3_56_PROTOCOL.MSG_UPDATETSDONEPREPFORMP DonePrepMessage() {
        Load();
        if (s_donePrepData is null) {
            var ids = new List<uint>();
            for (var group = 0; group < s_groups.Count; group++) {
                ids.Add((uint) group);
            }

            ids.AddRange(s_groupOfSpell.Keys.Select(TemplateIdOf).Where(id => id != 0).Distinct());
            s_donePrepData = Serialize(new TSDonePrepForMPList { m_spellIDList = ids });
        }

        return s_donePrepData is null ? null : new WIZARD3_56_PROTOCOL.MSG_UPDATETSDONEPREPFORMP { Data = s_donePrepData };
    }

    /// <summary>The game's list of tiered spells marked as untrained: always empty here.</summary>
    internal static WIZARD3_56_PROTOCOL.MSG_UPDATETSMARKEDASUNTRAINED MarkedAsUntrainedMessage() {
        var data = Serialize(new TSMarkedAsUntrainedList { m_spellIDList = [] });

        return data is null ? null : new WIZARD3_56_PROTOCOL.MSG_UPDATETSMARKEDASUNTRAINED { Data = data };
    }

    private static byte[] s_donePrepData;

    private static byte[] Serialize(PropertyClass value) {
        var serializer = new ObjectSerializer(Versionable: false);
        if (!serializer.Serialize(value, VISIBILITY_MASK, out var data)) {
            Logger.Error("Spell upgrades | {0} could not be serialized.", Logger.Args(value.GetType().Name));

            return null;
        }

        return (byte[]) data;
    }

}
