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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Imlight.CoreLib.Auth;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Commands.Protocols;

/// <summary>
/// Spell upgrades by chat, the same as the game's upgrade window (see <see cref="TieredSpells"/>): `.upgrades` lists
/// the upgradable spells you know, their next tiers and costs; `.upgrade Fire Cat B` upgrades Fire Cat along path B
/// (path A when none is given). `.spellements 200` sets your Spellements to 200 for every upgradable spell you know (QA);
/// `.spellements full` gives what maxing every spell tree on your upgrade page still costs.
/// </summary>
internal class CommandUpgradeProtocol : CommandProtocol {

    internal override string Group { get; set; } = "";

    // The most Spellements .spellements sets per spell (the upgrade window shows "999+" above this).
    private const int MAX_SHARDS = 999;

    [Command("upgrades")]
    [Alias("tiers")]
    private void UpgradesCommand() {
        var wizard = Context.Character;
        var known = TieredSpells.KnownTieredSpells(wizard);
        if (known.Count == 0) {
            InformSenderClient("You know no upgradable spells yet. Fire Cat, Thunder Snake, Frost Beetle and the other first spells of each school can be upgraded, and more from level 50 on.");

            return;
        }

        var text = new StringBuilder("Your upgradable spells:");
        foreach (var (_, template, group) in known.OrderBy(k => (string) k.Template.m_name)) {
            var shard = TieredSpells.ShardOf(group);
            var have = TieredSpells.ShardCount(wizard, shard);
            var next = TieredSpells.NextTiers(template);
            text.Append($"\n{Shown(template)} ({(string) template.m_name}), {have} Spellements: ");
            text.Append(next.Count == 0
                ? "top tier"
                : string.Join(", ", next.Select(n => $"path {PathOf(n.Name)} {n.Cost}")));
        }

        text.Append("\nUpgrade with .upgrade <spell> <path>, such as .upgrade Fire Cat B.");
        InformSenderClient(text.ToString(), true);
    }

    [Command("upgrade")]
    private void UpgradeCommand([Remainder] string text = "") {
        text = (text ?? "").Trim();
        if (text.Length == 0) {
            InformSenderClient("Type .upgrade <spell> <path>, such as .upgrade Fire Cat B. .upgrades lists your spells.");

            return;
        }

        // .upgrade reset Mortality: back to the plain spell, for upgrades that came from somewhere else.
        if (text.StartsWith("reset ", StringComparison.OrdinalIgnoreCase)) {
            var name = text[6..].Trim();
            var spell = TieredSpells.KnownTieredSpells(Context.Character).FirstOrDefault(k => Matches(k.Template, name));
            if (spell.Template is null) {
                InformSenderClient($"You know no upgradable spell called {name}. .upgrades lists yours.");

                return;
            }

            var removed = TieredSpells.ResetGroup(Context.SessionActor, Context.Character, spell.Group);
            InformSenderClient(removed == 0
                ? $"{name} has no upgrades to take away."
                : $"Took away {removed} upgraded tier(s) of {name}. You keep the plain spell; Spellements are not given back.");

            return;
        }

        // The last word is the path when it is one or two letters (A, B, C, D, AB, BA).
        var path = "";
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 1 && words[^1].Length <= 2 && words[^1].All(char.IsLetter)) {
            path = words[^1].ToUpperInvariant();
            text = string.Join(' ', words[..^1]);
        }

        var wizard = Context.Character;
        var known = TieredSpells.KnownTieredSpells(wizard);
        var match = known.FirstOrDefault(k => Matches(k.Template, text));
        if (match.Template is null) {
            InformSenderClient($"You know no upgradable spell called {text}. .upgrades lists yours.");

            return;
        }

        var next = TieredSpells.NextTiers(match.Template);
        if (next.Count == 0) {
            InformSenderClient($"{Shown(match.Template)} is at its top tier.");

            return;
        }

        var choice = path.Length == 0
            ? next.OrderBy(n => PathOf(n.Name)).First()
            : next.FirstOrDefault(n => PathOf(n.Name) == path);
        if (choice.Template is null) {
            InformSenderClient($"{Shown(match.Template)} has no path {path}. It has: {string.Join(", ", next.Select(n => PathOf(n.Name)))}.");

            return;
        }

        TieredSpells.TryUpgrade(Context.SessionActor, wizard, match.TemplateId, choice.TemplateId, out var message);
        InformSenderClient(message);
    }

    [Command("spellements")]
    [Alias("spellement")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void SpellementsCommand(string amount = "200") {
        if (string.Equals(amount, "full", StringComparison.OrdinalIgnoreCase) || string.Equals(amount, "max", StringComparison.OrdinalIgnoreCase)) {
            SpellementsFull();

            return;
        }

        if (!int.TryParse(amount, out var each) || each < 1) {
            InformSenderClient("Type .spellements 200 for 200 of each, or .spellements full for what it takes to max every spell on your upgrade page.");

            return;
        }

        each = Math.Min(each, MAX_SHARDS);
        var given = TieredSpells.GiveShardsForKnownSpells(Context.SessionActor, Context.Character, each);
        InformSenderClient(given == 0
            ? $"Your Spellements are now {each} for each upgradable spell you know (or you know none)."
            : $"Your Spellements are now {each} for each upgradable spell you know ({given} given).");
    }

    // Ahziael's Spells page "Max Spellements": every tier of every path of each upgradable spell you know, free.
    [Command("maxspellements")]
    [Alias("maxspellement")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void MaxSpellementsCommand() {
        var wizard = Context.Character;
        var (groups, tiers, names) = TieredSpells.MaxKnownGroups(Context.SessionActor, wizard);
        string message;
        if (!TieredSpells.Enabled) {
            message = "Spell upgrades are turned off on this server ([SpellUpgrades] Enabled).";
        }
        else if (TieredSpells.KnownTieredSpells(wizard).Count == 0) {
            message = "You know no upgradable spells yet. Train Fire Cat, Thunder Snake, Frost Beetle or another upgradable spell first.";
        }
        else if (tiers == 0) {
            message = "Every path of every upgradable spell you know is already unlocked.";
        }
        else {
            // No giant list of spell names on screen, just how many.
            message = $"Unlocked every path of {groups} spell(s), {tiers} new tier(s). No Spellements were taken.";
        }

        WriteMaxResult(wizard, groups, tiers, names, message);
        InformSenderClient(message);
    }

    private static void WriteMaxResult(Wizard wizard, int groups, int tiers, System.Collections.Generic.List<string> names, string message) {
        if (wizard is null) {
            return;
        }

        try {
            var text = new StringBuilder()
                .Append("written\t").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n')
                .Append("groups\t").Append(groups.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append("tiers\t").Append(tiers.ToString(CultureInfo.InvariantCulture)).Append('\n')
                .Append("message\t").Append(message.Replace('\t', ' ').Replace('\n', ' ')).Append('\n');
            foreach (var name in names) {
                text.Append("spell\t").Append(name.Replace('\t', ' ')).Append('\n');
            }

            Directory.CreateDirectory("fast-forward");
            var path = Path.Combine("fast-forward", wizard.CharId.ToString(CultureInfo.InvariantCulture) + "-maxspellements-result.txt");
            File.WriteAllText(path + ".tmp", text.ToString());
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
        }
    }

    // .spellements full: tops each Spellement up to what maxing every tree on the upgrade page still costs. Nothing is
    // taken away, and a stack holds at most 999, so a bigger need fills to 999 (upgrade, then type it again).
    private void SpellementsFull() {
        var wizard = Context.Character;
        var needs = TieredSpells.CostToMaxShownGroups(wizard);
        if (needs.Count == 0) {
            InformSenderClient("Your upgrade page shows no spells yet, so there is nothing to max.");

            return;
        }

        var text = new StringBuilder();
        var given = 0;
        var capped = false;
        foreach (var (shard, (cost, groups)) in needs.OrderBy(n => TieredSpells.ShardName(n.Key))) {
            var have = TieredSpells.ShardCount(wizard, shard);
            var want = Math.Min(cost, ServerAlchemyBehavior.MaxStack);
            var add = want > have ? LootGranter.GrantReagent(Context.SessionActor, wizard, shard, want - have) : 0;
            given += add;
            if (cost == 0) {
                continue;
            }

            text.Append($"\n{TieredSpells.ShardName(shard)}: {cost} needed for {groups} spell(s), gave {add}, you have {have + add}");
            if (cost > ServerAlchemyBehavior.MaxStack) {
                text.Append(" (stack holds 999)");
                capped = true;
            }
        }

        if (text.Length == 0) {
            InformSenderClient("Every spell on your upgrade page is already maxed.");

            return;
        }

        text.Insert(0, $"Spellements to max your upgrade page ({given} given):");
        if (capped) {
            text.Append("\nSome need more than one stack holds: upgrade with what you have, then type .spellements full again.");
        }

        InformSenderClient(text.ToString(), true);
    }

    // "Fire Cat - T03 - A" -> "A"; "Fire Cat - T02" -> "A" (the game's only path there).
    private static string PathOf(string spellName) {
        var parts = spellName.Split(" - ", StringSplitOptions.TrimEntries);
        var last = parts[^1];

        return parts.Length >= 3 && last.Length <= 2 ? last.ToUpperInvariant() : "A";
    }

    private static string Shown(Imcodec.ObjectProperty.TypeCache.SpellTemplate template) {
        string display = template.m_displayName;
        var shown = string.IsNullOrEmpty(display) ? null : Locale.GetEnglishName(display);

        return string.IsNullOrEmpty(shown) ? (string) template.m_name : shown;
    }

    private static bool Matches(Imcodec.ObjectProperty.TypeCache.SpellTemplate template, string text)
        => string.Equals(Shown(template), text, StringComparison.OrdinalIgnoreCase)
            || string.Equals((string) template.m_name, text, StringComparison.OrdinalIgnoreCase);

}
