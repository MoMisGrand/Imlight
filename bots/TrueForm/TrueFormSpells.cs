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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.BotShared;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// True Form's spellbook, deck and treasure cards. In battle he picks from every spell anyway (TrueFormBattle), but now he
/// owns them too, as a player would:
/// <list type="bullet">
/// <item>Trained: every spell of his pool a trainer or quest teaches (TrueFormPool, one per family, every school).</item>
/// <item>Treasure cards: one of each spell that only comes as a treasure card.</item>
/// <item>Deck: one copy each, his own school's spells first (Myth, or the school his group asked for), then the Sun, Moon, Star and Shadow ones, then the other schools',
/// strongest (most pips) first, as many as the deck holds and its rank rules allow; its treasure card slots filled too.</item>
/// </list>
/// Done when he is made ready, after he is dressed (the deck he wears sets how many cards it holds). Kept to his own top level.
/// </summary>
internal static class TrueFormSpells {

    private const string SPELLS_FILE = "spells.txt";

    private static readonly string[] s_astral = ["Sun", "Moon", "Star", "Shadow"];

    /// <summary>
    /// Gives his spells, waiting at most <paramref name="waitSeconds"/> for his spell list to be read. False when it was not
    /// read yet: the caller sets <see cref="TrueForm.SpellsPending"/> and he tries again every 30 seconds once in the world
    /// (Zoom's fix, PR #1635; before, he gave up for good after 2 minutes and kept an old or empty spellbook).
    /// </summary>
    internal static bool Give(Wizard wizard, int level, string school, BotStyle style = BotStyle.Backup, int waitSeconds = 120) {
        try {
            for (var i = 0; i < waitSeconds * 2 && !TrueFormPool.Ready; i++) {
                System.Threading.Thread.Sleep(500);
            }

            if (!TrueFormPool.Ready) {
                Logger.Information("True Form: his spell list is still being read; he tries again every 30 seconds.");
                return false;
            }

            var pool = TrueFormPool.At(level, dev: false);
            var trained = pool.Where(e => !e.Treasure && SpellFactory.GetSpell(e.Id) is not null).ToList();
            var treasure = pool.Where(e => e.Treasure && SpellFactory.GetSpell(e.Id) is not null).ToList();
            var book = wizard.SpellbookBehavior;

            // Monster and boss versions he got before are taken away.
            var badLearned = (book.LearnedSpellTemplateIds ?? []).Where(TrueFormPool.NotForPlayers).ToHashSet();
            var badCards = (book.TreasureCardTemplateIds ?? []).Where(TrueFormPool.NotForPlayers).ToHashSet();
            if (badLearned.Count > 0 || badCards.Count > 0) {
                book.LearnedSpellTemplateIds?.RemoveAll(badLearned.Contains);
                book.TreasureCardTemplateIds?.RemoveAll(badCards.Contains);
                WizardCollection.UpdateCharacter(wizard.CharId, saved => {
                    saved.SpellbookBehavior.LearnedSpellTemplateIds?.RemoveAll(TrueFormPool.NotForPlayers);
                    saved.SpellbookBehavior.TreasureCardTemplateIds?.RemoveAll(TrueFormPool.NotForPlayers);
                });
                Logger.Information("True Form: took away {0} monster or boss spells and {1} such treasure cards.", Logger.Args(badLearned.Count, badCards.Count));
            }

            // Trained spells.
            var learned = (book.LearnedSpellTemplateIds ?? []).ToHashSet();
            var newSpells = trained.Select(e => e.Id).Where(id => !learned.Contains(id)).Distinct().ToList();
            // Treasure cards he has none of (in his book or deck).
            var inDeckNow = DeckBehaviorOf(wizard)?.m_spellList ?? [];
            var ownedCards = (book.TreasureCardTemplateIds ?? []).Concat(inDeckNow.Select(s => s.m_templateID)).ToHashSet();
            var newCards = treasure.Select(e => e.Id).Where(id => !ownedCards.Contains(id)).Distinct().ToList();
            if (newSpells.Count > 0 || newCards.Count > 0) {
                book.LearnedSpellTemplateIds ??= [];
                book.LearnedSpellTemplateIds.AddRange(newSpells);
                book.TreasureCardTemplateIds ??= [];
                book.TreasureCardTemplateIds.AddRange(newCards);
                WizardCollection.UpdateCharacter(wizard.CharId, saved => {
                    var known = (saved.SpellbookBehavior.LearnedSpellTemplateIds ??= []).ToHashSet();
                    saved.SpellbookBehavior.LearnedSpellTemplateIds.AddRange(newSpells.Where(known.Add));
                    (saved.SpellbookBehavior.TreasureCardTemplateIds ??= []).AddRange(newCards);
                });
                Logger.Information("True Form: learned {0} spells and got {1} treasure cards.", Logger.Args(newSpells.Count, newCards.Count));
            }

            FillDeck(wizard, trained, treasure, school, style);
            WriteList(wizard, trained, treasure);
        }
        catch (Exception e) {
            Logger.Warning("True Form: could not give him his spells: {0}", Logger.Args(e.Message));
        }
        return true;
    }

    private static DeckBehavior DeckBehaviorOf(Wizard wizard)
        => wizard.EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.Deck) is { } deck && CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deck, out var behavior)
            ? behavior : null;

    // His deck: one of each, best first, as many as it holds; the treasure card slots from his book.
    private static void FillDeck(Wizard wizard, List<TrueFormPool.Entry> trained, List<TrueFormPool.Entry> treasure, string school, BotStyle style) {
        if (wizard.EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.Deck) is not { } deckItem
            || !CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deckItem, out var deck)
            || ItemHelper.GetItemTemplate(deckItem)?.m_behaviors?.OfType<DeckBehaviorTemplate>().FirstOrDefault() is not { } rules) {
            Logger.Warning("True Form: he wears no deck to fill.");
            return;
        }

        // His school pips go to his weave school (the deck's Archmastery school; 0 = his own).
        var pipSchool = TrueFormBuild.Weave is { } weaveSchool ? (uint) weaveSchool : 0u;
        if (deck.m_archmasterySchool != pipSchool) {
            deck.m_archmasterySchool = pipSchool;
            WizardItemCollection.SaveItemBehaviors(deckItem);
            Logger.Information("True Form: his school pips go to {0}.", Logger.Args(pipSchool == 0 ? "his own school" : TrueFormBuild.Weave.ToString()));
        }

        var weave = TrueFormBuild.Weave?.ToString() ?? "";
        var myth = string.Equals((string) rules.m_primarySchoolName, school, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty((string) rules.m_primarySchoolName);
        bool Fits(TrueFormPool.Entry e) {
            var own = e.School.Equals(school, StringComparison.OrdinalIgnoreCase);
            var most = own && myth ? rules.m_schoolMaxRank : rules.m_genericMaxRank;
            return most <= 0 || Rank(e.Id) <= most;
        }

        // His own and his weave school's spells first.
        int Order(TrueFormPool.Entry e) => e.School.Equals(school, StringComparison.OrdinalIgnoreCase)
                                           || (weave.Length > 0 && e.School.Equals(weave, StringComparison.OrdinalIgnoreCase)) ? 0 : s_astral.Contains(e.School, StringComparer.OrdinalIgnoreCase) ? 1 : 2;

        // His commander's deck plan (TrueFormDeckPlan): spells named go in first, as many copies as asked (up to the deck's
        // rule); kinds left out or "only" kinds hold for the rest, for treasure cards too.
        int MostCopies(uint id) {
            var own = TrueFormPool.Of(id)?.School?.Equals(school, StringComparison.OrdinalIgnoreCase) == true && myth;
            var most = own ? rules.m_schoolMaxInstances : rules.m_genericMaxInstances;
            return most <= 0 ? 4 : most;
        }

        var book = wizard.SpellbookBehavior;
        var room = Math.Max(0, (int) rules.m_maxSpells);
        var cardRoom = Math.Max(0, (int) rules.m_maxTreasureCards);
        var copies = new Dictionary<uint, int>();
        var namedSpells = new List<uint>();
        var namedCards = new List<uint>();
        foreach (var named in TrueFormDeckPlan.Added) {
            var entry = TrueFormPool.Of(named.Id) ?? trained.Concat(treasure).FirstOrDefault(e => e.Id == named.Id);
            if (entry is null || SpellFactory.GetSpell(named.Id) is null) {
                Logger.Information("True Form: {0} from his deck plan is not a spell he can have.", Logger.Args(named.Shown));
                continue;
            }

            if (!Fits(entry)) {
                Logger.Information("True Form: {0} is above what his deck {1} allows.", Logger.Args(named.Shown, (string) rules.m_primarySchoolName));
                continue;
            }

            var n = Math.Clamp(named.Count, 1, MostCopies(named.Id));
            if (entry.Treasure) {
                var used = namedCards.Sum(id => copies[id]);
                n = Math.Min(n, cardRoom - used);
                if (n <= 0) {
                    continue;
                }

                namedCards.Add(named.Id);
                // A treasure card asked for by name is given to him if he has none (as he got one of each).
                var have = book.TreasureCardTemplateIds?.Count(id => id == named.Id) ?? 0;
                if (have < n) {
                    book.TreasureCardTemplateIds ??= [];
                    book.TreasureCardTemplateIds.AddRange(Enumerable.Repeat(named.Id, n - have));
                }
            }
            else {
                var used = namedSpells.Sum(id => copies[id]);
                n = Math.Min(n, room - used);
                if (n <= 0) {
                    continue;
                }

                namedSpells.Add(named.Id);
            }

            copies[named.Id] = n;
        }

        var spellRoom = Math.Max(0, room - namedSpells.Sum(id => copies[id]));
        var spells = namedSpells.Concat(Mixed(trained.Where(e => Fits(e) && !copies.ContainsKey(e.Id) && TrueFormDeckPlan.Allows(e.Id))
                .OrderBy(Order).ThenByDescending(e => Rank(e.Id)).ThenBy(e => e.Shown, StringComparer.OrdinalIgnoreCase).ToList(), spellRoom, style)).ToList();
        var oldCards = (deck.m_spellList ?? []).Where(s => IsTreasure(s.m_templateID)).ToList();
        var cardsLeft = Math.Max(0, cardRoom - namedCards.Sum(id => copies[id]));
        var cards = namedCards.Concat(treasure.Where(e => !copies.ContainsKey(e.Id) && TrueFormDeckPlan.Allows(e.Id)).OrderBy(Order).ThenByDescending(e => Rank(e.Id)).Select(e => e.Id).Distinct()
            .Where(id => oldCards.Any(s => s.m_templateID == id) || (book.TreasureCardTemplateIds?.Contains(id) ?? false)).Take(cardsLeft)).ToList();
        int CopiesOf(uint id) => copies.TryGetValue(id, out var c) ? c : 1;

        var want = spells.Concat(cards).ToList();
        var now = (deck.m_spellList ?? []).Select(s => (s.m_templateID, s.m_quantity)).OrderBy(s => s.m_templateID).ToList();
        if (now.Count == want.Count && now.All(s => s.m_quantity == CopiesOf(s.m_templateID)) && now.Select(s => s.m_templateID).ToHashSet().SetEquals(want)) {
            return;
        }

        // Treasure cards taken out of the deck go back to his book; the ones put in leave it.
        var leaving = oldCards.Where(s => !TrueFormPool.NotForPlayers(s.m_templateID))
            .SelectMany(s => Enumerable.Repeat(s.m_templateID, Math.Max(0, (int) s.m_quantity - (cards.Contains(s.m_templateID) ? CopiesOf(s.m_templateID) : 0)))).ToList();
        var coming = cards.SelectMany(id => Enumerable.Repeat(id, Math.Max(0, CopiesOf(id) - (int) (oldCards.FirstOrDefault(s => s.m_templateID == id)?.m_quantity ?? 0)))).ToList();
        book.TreasureCardTemplateIds ??= [];
        book.TreasureCardTemplateIds.AddRange(leaving);
        foreach (var id in coming) {
            book.TreasureCardTemplateIds.Remove(id);
        }

        WizardCollection.UpdateCharacter(wizard.CharId, saved => {
            var list = saved.SpellbookBehavior.TreasureCardTemplateIds ??= [];
            list.AddRange(leaving);
            foreach (var id in coming) {
                list.Remove(id);
            }
        });

        deck.m_spellList = [.. want.Select(id => new SpellData { m_templateID = id, m_enchantment = 0, m_quantity = (uint) CopiesOf(id) })];
        if (book is Imlight.CoreLib.Shared.Behaviors.ServerWizSpellbookBehavior wiz) {
            wiz.EquipDeck(ItemHelper.GetItemTemplate(deckItem), deck);
        }

        WizardItemCollection.SaveItemBehaviors(deckItem);
        Logger.Information("True Form: his deck holds {0} spells and {1} treasure cards{2}.", Logger.Args(spells.Sum(CopiesOf), cards.Sum(CopiesOf),
            TrueFormDeckPlan.Any ? $" (deck plan: {TrueFormDeckPlan.Words()})" : ""));
    }

    // Hits and utility mixed by his role: hits take their share (half for a hitter, less for backup, tank and healer), the
    // rest goes round the utility kinds in his role's order (blades, traps, shields, heals, weakness, charm removal, stun,
    // the rest: prisms, globals, auras, pips), the best of each first. Room left over is filled in the old order.
    private static List<uint> Mixed(List<TrueFormPool.Entry> ordered, int room, BotStyle style) {
        var focus = TrueForm.Focus;
        double hitShare = focus == TrueForm.DeckFocus.Heals ? 0 : focus == TrueForm.DeckFocus.Hits ? 0.8 : focus == TrueForm.DeckFocus.Shields ? 0.15 : style switch { BotStyle.GlassCannon => 0.6, BotStyle.Hitter or BotStyle.UniversalHitter => 0.5, BotStyle.Backup => 0.4, BotStyle.Tank => 0.3, BotStyle.FullTank or BotStyle.Immunity => 0.25, BotStyle.FullHealer => 0.15, BotStyle.Balanced => 0.45, BotStyle.Defensive => 0.3, _ => 0.25 };
        // A heals-only deck: heals and blades for the team first, then what keeps it up; no hits.
        string[] kinds = focus == TrueForm.DeckFocus.Heals ? ["heal", "blade", "shield"]
            : focus == TrueForm.DeckFocus.Shields ? ["shield", "heal", "weakness", "stun", "charm removal", "other", "trap", "blade"]
            : style switch {
            BotStyle.Healer or BotStyle.FullHealer => ["heal", "shield", "charm removal", "blade", "other", "stun", "trap", "weakness"],
            BotStyle.Tank or BotStyle.FullTank or BotStyle.Immunity => ["shield", "weakness", "stun", "heal", "trap", "other", "blade", "charm removal"],
            _ => ["blade", "trap", "other", "shield", "heal", "weakness", "charm removal", "stun"],
        };
        string KindOf(TrueFormPool.Entry e) => e.Card?.Kind ?? "other";
        // "Only" kinds from his commander (TrueFormDeckPlan): those take turns, in the order said, and nothing else goes in.
        if (TrueFormDeckPlan.Only is { Count: > 0 } only) {
            var onlyPicked = new List<uint>();
            var onlyQueues = only.Select(k => new Queue<TrueFormPool.Entry>(ordered.Where(e => TrueFormDeckPlan.Tags(e.Id).Contains(k)))).ToList();
            var onlySeen = new HashSet<uint>();
            while (onlyPicked.Count < room && onlyQueues.Any(q => q.Count > 0)) {
                foreach (var queue in onlyQueues.Where(q => q.Count > 0)) {
                    var e = queue.Dequeue();
                    if (onlyPicked.Count < room && onlySeen.Add(e.Id)) {
                        onlyPicked.Add(e.Id);
                    }
                }
            }

            return onlyPicked;
        }

        var picked = new List<uint>();
        var seen = new HashSet<uint>();
        void Take(TrueFormPool.Entry e) {
            if (picked.Count < room && seen.Add(e.Id)) {
                picked.Add(e.Id);
            }
        }

        foreach (var hit in ordered.Where(e => KindOf(e) == "attack").Take((int) Math.Round(room * hitShare))) {
            Take(hit);
        }

        var queues = kinds.Select(k => new Queue<TrueFormPool.Entry>(ordered.Where(e => KindOf(e) == k))).ToList();
        while (picked.Count < room && queues.Any(q => q.Count > 0)) {
            foreach (var queue in queues.Where(q => q.Count > 0)) {
                Take(queue.Dequeue());
            }
        }

        foreach (var rest in ordered.Where(e => focus != TrueForm.DeckFocus.Heals || (kinds.Contains(KindOf(e)) && !TrueFormDeckPlan.Tags(e.Id).Overlaps(["attack", "minion", "polymorph"])))) {
            Take(rest);
        }

        return picked;
    }

    private static bool IsTreasure(uint id) => CoreObjectFactory.GetCoreTemplate(id) is SpellTemplate t && t.m_Treasure;

    private static int Rank(uint id) {
        try {
            return CoreObjectFactory.GetCoreTemplate(id) is SpellTemplate t ? Math.Max(0, (int) t.m_spellRank.m_spellRank) : 0;
        }
        catch (Exception) {
            return 0;
        }
    }

    private static void WriteList(Wizard wizard, List<TrueFormPool.Entry> trained, List<TrueFormPool.Entry> treasure) {
        try {
            var deck = DeckBehaviorOf(wizard)?.m_spellList?.Select(s => s.m_templateID).ToHashSet() ?? [];
            var lines = new List<string> { $"{trained.Count} trained spells, {treasure.Count} treasure cards, {deck.Count} cards in his deck", "" };
            foreach (var school in trained.Concat(treasure).GroupBy(e => e.School).OrderBy(g => g.Key)) {
                lines.Add($"{school.Key} ({school.Count()}):");
                lines.AddRange(school.OrderBy(e => e.Shown).Select(e => $"  {e.Shown}{(e.Treasure ? " (treasure card)" : "")}{(deck.Contains(e.Id) ? " [in deck]" : "")}"));
            }

            Directory.CreateDirectory(UltimusSeat.TrueForm.Folder);
            File.WriteAllLines(Path.Combine(UltimusSeat.TrueForm.Folder, SPELLS_FILE), lines);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Logger.Debug("True Form: could not write his spell list: {0}", Logger.Args(e.Message));
        }
    }

}
