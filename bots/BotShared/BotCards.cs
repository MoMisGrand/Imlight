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
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;
using Card = Imlight.CoreLib.Game.Combat.RewrittenAI.Card;

namespace Imlight.CoreLib.Game.BotShared;

/// <summary>
/// Decks and discards for the server's own wizards, the Quest Team and Bot Players. A deck is built from the spells the
/// wizard knows, in the mix its job wants (a hitter mostly hits, a healer mostly heals), and changed before a fight for
/// what is coming: more heals and shields for a boss, hits on everyone for a crowd, shields of the enemy's school and
/// fewer hits of the school the enemy resists. In a battle it throws away the cards it will not use, as players do, to
/// make room for better ones next round.
/// </summary>
internal static class BotCards {

    /// <summary>What the next fight looks like, as far as the wizard knows: the enemy's school, a boss, how many.</summary>
    internal sealed record Situation(string EnemySchool, bool Boss, int Enemies) {

        internal static readonly Situation Unknown = new("", false, 0);

        /// <summary>The schools the enemies' decks can hit with, most first (Ultimus reads them: UltimusScout); empty when not known.</summary>
        internal IReadOnlyList<string> HitSchools { get; init; } = [];

        /// <summary>
        /// How often this wizard's fights lately had two or more enemies (0 to 1, BotCards.CrowdShare), for a deck made before
        /// the enemies are counted: a crowd is likely, so a hit on all enemies goes in.
        /// </summary>
        internal double CrowdShare { get; init; }

        /// <summary>
        /// The kinds of cards this creature's cheats punish (Blade, Heal, Trap...; BotBossPlaybook), read from its cheat file:
        /// the deck brings fewer of them, as a player who has read up on the boss does. Empty for most creatures.
        /// </summary>
        internal IReadOnlyList<string> Punished { get; init; } = [];

        /// <summary>Its name, when its cheats change the deck (for the words).</summary>
        internal string CheaterName { get; init; } = "";

        /// <summary>A boss whose cheats bring help into the fight (BotBossPlaybook.Plan.BringsHelp).</summary>
        internal bool BringsHelp { get; init; }

        /// <summary>
        /// A boss met alone, its cheats bringing no help: no hit on every enemy in the deck.
        /// </summary>
        internal bool LoneBoss => Boss && !BringsHelp && Enemies <= 1;

        /// <summary>A creature that keeps beating this wizard (his own results): more shields and heals in the deck.</summary>
        internal bool Rival { get; init; }

        /// <summary>
        /// A rival whose fights run long (he runs out of good cards before it falls): the deck brings more hits and blades
        /// instead of more shields and heals. Ultimus lost to the Sanzoku Outlaws 34 of 35 times in MooShu (2026-11-18), most
        /// "the fight ran 6 minutes, so I ran out of good cards", with a rival deck of 6 hits in 18.
        /// </summary>
        internal bool LongFights { get; init; }

        /// <summary>
        /// The share of a solo wizard's main deck that goes to hits, learned from its own fights (UltimusDeckMix); 0 = the
        /// starting share.
        /// </summary>
        internal double MainHits { get; init; }

        /// <summary>Two or more enemies now, or (not counted yet) most of its recent fights had that many.</summary>
        internal bool CrowdLikely => Enemies >= 2 || (Enemies == 0 && !LoneBoss && CrowdShare >= CROWD_MOSTLY);

        /// <summary>A hit on all enemies earns a place: a crowd now, or often enough lately.</summary>
        internal bool WantsAllHit => Enemies >= 2 || (Enemies == 0 && !LoneBoss && CrowdShare >= CROWD_SOMETIMES);

        internal string Describe() {
            var foe = HitSchools.Count > 0 ? $"{DescribeFoe()}, hitting with {string.Join(", ", HitSchools.Take(3))}" : DescribeFoe();
            if (Punished.Count > 0) {
                foe += $"; its cheats punish {string.Join(", ", Punished.Select(p => p.ToLowerInvariant() + "s"))}, so fewer of those";
            }

            if (LoneBoss) {
                foe += "; alone, so single hits only";
            }

            if (Rival && LongFights) {
                foe += LoneBoss ? "; a rival that outlasts me, so more blades and traps under each big hit"
                    : "; a rival that outlasts me, so more hits and blades to end it sooner";
            }
            else if (Rival) {
                foe += "; a rival that keeps beating me, so more shields and heals";
            }

            if (MainHits > 0) {
                foe += $"; my own {(LoneBoss ? "boss " : "")}fights say about {MainHits:P0} hits in my main deck";
            }

            return Enemies == 0 && !LoneBoss && CrowdShare >= CROWD_SOMETIMES
                ? $"{foe} ({(CrowdShare >= CROWD_MOSTLY ? "most" : "many")} of my fights lately had 2+ enemies)" : foe;
        }

        private string DescribeFoe()
            => Boss ? $"a boss{(EnemySchool.Length > 0 ? $" ({EnemySchool})" : "")}"
                : Enemies >= 2 ? $"{Enemies} enemies{(EnemySchool.Length > 0 ? $" ({EnemySchool})" : "")}"
                : EnemySchool.Length > 0 ? $"{EnemySchool} enemies" : "any fight";

    }

    /// <summary>What a fight against this creature (by template) looks like: its school, and whether it is a boss.</summary>
    internal static Situation SituationOf(ulong creatureTemplate) {
        if (CoreObjectFactory.GetCoreTemplate(creatureTemplate) is not GameObjectTemplate template
            || template.m_behaviors?.OfType<NPCBehaviorTemplate>().FirstOrDefault() is not { } npc) {
            return Situation.Unknown;
        }

        var situation = new Situation((string) npc.m_schoolOfFocus ?? "", npc.IsBoss(), 0);
        // Its boss playbook (its cheat file): the kinds of cards it punishes go in the deck less.
        var plan = BotBossPlaybook.For(creatureTemplate);
        situation = situation with { BringsHelp = plan.BringsHelp };
        return plan.Punished.Count == 0 ? situation : situation with { Punished = plan.Punished, CheaterName = plan.Name };
    }

    private enum Kind { Hit, Heal, Shield, Blade, Trap, Other }

    // ---------------------------------------------------------------------
    // How big its fights are: a player who keeps meeting two or three enemies at once packs a hit on all of them, before
    // they see the next group. Each wizard's last fights are counted, and the deck follows what it actually meets in the
    // areas it is in.
    // ---------------------------------------------------------------------

    private const int FIGHTS_REMEMBERED = 12;
    private const int FIGHTS_TO_TRUST = 3;
    // Not enough fights seen yet: most quest fights in the game send two or more enemies.
    private const double CROWD_UNKNOWN = 0.5;
    internal const double CROWD_SOMETIMES = 0.25;
    internal const double CROWD_MOSTLY = 0.6;
    private static readonly ConcurrentDictionary<ulong, List<(ulong Duel, int Enemies)>> s_fightSizes = new();

    /// <summary>A fight it is in (by battle id) has this many enemies; the most seen in that fight is kept.</summary>
    internal static void FightSeen(ulong wizard, ulong duel, int enemies) {
        if (wizard == 0 || enemies <= 0) {
            return;
        }

        var fights = s_fightSizes.GetOrAdd(wizard, _ => []);
        lock (fights) {
            var at = fights.FindIndex(f => f.Duel == duel);
            if (at >= 0) {
                fights[at] = (duel, Math.Max(fights[at].Enemies, enemies));
                return;
            }

            fights.Add((duel, enemies));
            if (fights.Count > FIGHTS_REMEMBERED) {
                fights.RemoveAt(0);
            }
        }
    }

    /// <summary>The share of its recent fights with two or more enemies (a guess of one in two until it has seen a few).</summary>
    internal static double CrowdShare(ulong wizard) {
        if (!s_fightSizes.TryGetValue(wizard, out var fights)) {
            return CROWD_UNKNOWN;
        }

        lock (fights) {
            if (fights.Count < FIGHTS_TO_TRUST) {
                return (CROWD_UNKNOWN * (FIGHTS_TO_TRUST - fights.Count) + fights.Count(f => f.Enemies >= 2)) / FIGHTS_TO_TRUST;
            }

            return fights.Count(f => f.Enemies >= 2) / (double) fights.Count;
        }
    }

    /// <summary>The situation with how often this wizard meets a crowd, for a deck made before the enemies are counted.</summary>
    internal static Situation WithCrowd(Situation situation, ulong wizard)
        => (situation ?? Situation.Unknown) with { CrowdShare = CrowdShare(wizard) };

    // A solo wizard's main deck: mostly hits, a little support; the rest of its support rides in its treasure cards
    // (UltimusDirector.CardPlan.cs). The hit share moves with its own results (UltimusDeckMix), never past these.
    internal const double SOLO_HITS = 0.6, SOLO_HITS_MIN = 0.5, SOLO_HITS_MAX = 0.75;

    // The share of the deck each kind of card gets, by job.
    private static Dictionary<Kind, double> Shares(BotStyle style, Situation situation) {
        if (style == BotStyle.Solo) {
            return SoloShares(situation);
        }

        var shares = style switch {
            BotStyle.Hitter => new Dictionary<Kind, double> { [Kind.Hit] = 0.65, [Kind.Blade] = 0.2, [Kind.Trap] = 0.1, [Kind.Heal] = 0.05, [Kind.Shield] = 0, [Kind.Other] = 0 },
            BotStyle.Backup or BotStyle.Solo => new Dictionary<Kind, double> { [Kind.Hit] = 0.45, [Kind.Trap] = 0.15, [Kind.Blade] = 0.15, [Kind.Heal] = 0.1, [Kind.Shield] = 0.1, [Kind.Other] = 0.05 },
            BotStyle.Tank => new Dictionary<Kind, double> { [Kind.Shield] = 0.3, [Kind.Hit] = 0.25, [Kind.Trap] = 0.15, [Kind.Blade] = 0.15, [Kind.Heal] = 0.15, [Kind.Other] = 0 },
            _ => new Dictionary<Kind, double> { [Kind.Heal] = 0.45, [Kind.Shield] = 0.15, [Kind.Blade] = 0.15, [Kind.Hit] = 0.2, [Kind.Trap] = 0.05, [Kind.Other] = 0 },
        };

        // A boss: the helpers bring more heals and shields, the hitter more blades.
        if (situation.Boss) {
            if (style == BotStyle.Hitter) {
                shares[Kind.Blade] += 0.05;
                shares[Kind.Hit] -= 0.05;
            }
            else {
                shares[Kind.Heal] += 0.05;
                shares[Kind.Shield] += 0.05;
                shares[Kind.Hit] = Math.Max(0.1, shares[Kind.Hit] - 0.1);
            }
        }

        // A rival, a creature that beat this wizard at least as often as it lost to him (UltimusFoes, by its exact template):
        // the deck stands up longer, as a player brings more shields and heals to a fight they keep losing.
        if (situation.Rival && situation.LongFights) {
            shares[Kind.Hit] += 0.05;
            shares[Kind.Blade] += 0.05;
            shares[Kind.Other] = 0;
        }
        else if (situation.Rival && style != BotStyle.Hitter) {
            shares[Kind.Shield] += 0.05;
            shares[Kind.Heal] += 0.05;
            shares[Kind.Hit] = Math.Max(0.1, shares[Kind.Hit] - 0.1);
        }

        Punish(shares, situation);

        return shares;
    }

    /// <summary>The share of a solo wizard's main deck that goes to hits, and to heals and shields, for this fight (replay pack).</summary>
    internal static (double Hits, double HealsAndShields) SoloMix(Situation situation) {
        var shares = SoloShares(situation ?? Situation.Unknown);
        return (shares[Kind.Hit], shares[Kind.Heal] + shares[Kind.Shield]);
    }

    // A solo wizard (Ultimus and the TCO7): hits first in every fight. Its rival deck against the Sea Lord had 12 hits in 30
    // cards (boss and rival each took a tenth of the hits for shields and heals) and it lost 12 fights out of 13. A boss or
    // a rival now moves a little support from shields to heals, but the hits keep their share; a rival that outlasts him
    // gets more.
    private static Dictionary<Kind, double> SoloShares(Situation situation) {
        var hit = Math.Clamp(situation.MainHits > 0 ? situation.MainHits : SOLO_HITS, SOLO_HITS_MIN, SOLO_HITS_MAX);
        var support = 1 - hit;
        var shares = new Dictionary<Kind, double> {
            // The rest mostly blades and traps to stack for one big hit, then heals for when it is time to survive, and few
            // shields.
            [Kind.Hit] = hit, [Kind.Blade] = support * 0.30, [Kind.Trap] = support * 0.25, [Kind.Heal] = support * 0.30,
            [Kind.Shield] = support * 0.15, [Kind.Other] = 0,
        };
        if (situation.Boss || (situation.Rival && !situation.LongFights)) {
            var move = Math.Min(shares[Kind.Shield], 0.025);
            shares[Kind.Shield] -= move;
            shares[Kind.Heal] += move;
        }

        if (situation.Rival && situation.LongFights) {
            // A boss met alone that outlasts him: the move goes to blades and traps (a bigger stacked hit), not more plain hits.
            var move = Math.Min(shares[Kind.Shield], 0.05);
            shares[Kind.Shield] -= move;
            if (situation.LoneBoss) {
                shares[Kind.Blade] += move / 2;
                shares[Kind.Trap] += move / 2;
            }
            else {
                shares[Kind.Hit] += move;
            }
        }

        Punish(shares, situation);

        return shares;
    }

    // Its cheats punish some kinds of cards: those get few places (never none for heals, which can save a life), and the
    // places go to hits.
    private static void Punish(Dictionary<Kind, double> shares, Situation situation) {
        foreach (var punished in situation.Punished) {
            var kinds = punished switch {
                "Blade" or "Charm" => new[] { Kind.Blade },
                "Trap" => [Kind.Trap],
                "Ward" => [Kind.Trap, Kind.Shield],
                "Shield" => [Kind.Shield],
                "Heal" => [Kind.Heal],
                _ => [],
            };
            foreach (var kind in kinds) {
                var keep = kind == Kind.Heal ? Math.Min(shares[kind], 0.05) : 0;
                shares[Kind.Hit] += shares[kind] - keep;
                shares[kind] = keep;
            }
        }
    }

    private static Kind KindOf(Card card)
        => card.Hit ? Kind.Hit : card.Heal ? Kind.Heal : card.Shield ? Kind.Shield : card.Blade ? Kind.Blade : card.Trap ? Kind.Trap : Kind.Other;

    /// <summary>A card of a spell, or null when it is not one that goes in a deck to fight with.</summary>
    internal static Card CardOf(uint spellId) {
        if (spellId == 0 || !SpellFactory.CanGoInDeck(spellId) || CoreObjectFactory.GetCoreTemplate(spellId) is not SpellTemplate template
            || template.m_Treasure || CombatEnchantments.IsEnchantment(template) || DivideCards.IsPickCard(template) || IsDevSpell(spellId)
            || BrokenCards.Skip(spellId)) {
            return null;
        }

        var card = RewrittenAI.Read(SpellFactory.GetSpell(template, spellId));

        return card is null || card.Natural || NotVanilla(card) ? null : card;
    }

    /// <summary>
    /// A card that is in the game's files but that no player can get by vanilla means: the bots never plan around it.
    /// </summary>
    internal static bool NotVanilla(Card card) => card?.Shown?.Contains("Balance Prism", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// A spell the developers made for testing (the Dev trainer's list: a Test folder, or named Dev, Debug, GM or Admin).
    /// The server's wizards never put one in a deck.
    /// </summary>
    internal static bool IsDevSpell(uint spellId) {
        try {
            return BossDevSpells.KindOf(spellId) == "Dev";
        }
        catch (Exception) {
            return false;
        }
    }

    /// <summary>
    /// The deck a wizard wants for a fight: spell to copies, from the spells it knows. A compact deck, as a good player
    /// builds it: about 16 cards (more for a boss or a crowd), never the whole deck just because it holds more; the main
    /// hits get the most copies, a shield or charm only a copy or two, shields only for schools the enemies can hit with,
    /// and nothing in just to fill space. Never more than its deck holds or allows of a spell.
    /// </summary>
    internal static Dictionary<uint, int> Plan(IEnumerable<uint> known, string school, BotStyle style, Situation situation,
                                              int maxSpells, int schoolMaxCopies, int otherMaxCopies) {
        situation ??= Situation.Unknown;
        var cards = known.Distinct().Select(CardOf).Where(c => c is not null).ToList();
        var deck = new Dictionary<uint, int>();
        if (cards.Count == 0 || maxSpells <= 0) {
            return deck;
        }

        // Shields only for a school that can hit it, when the enemies' decks are known.
        if (situation.HitSchools.Count > 0) {
            cards.RemoveAll(c => KindOf(c) == Kind.Shield && !Covers(c, situation.HitSchools));
        }

        // A boss met alone: single hits only, while it knows any.
        if (situation.LoneBoss && cards.Any(c => KindOf(c) == Kind.Hit && !c.HitsAll)) {
            cards.RemoveAll(c => KindOf(c) == Kind.Hit && c.HitsAll);
        }

        var size = Math.Min(maxSpells, CompactSize(style, situation));
        int DeckCap(Card card) => Math.Max(1, string.Equals(card.School, school, StringComparison.OrdinalIgnoreCase) ? schoolMaxCopies : otherMaxCopies);
        int Cap(Card card) => Math.Min(DeckCap(card), CopiesOf(KindOf(card), style));

        var shares = Shares(style, situation);
        var byKind = cards.GroupBy(KindOf).ToDictionary(g => g.Key, g => Order(g.Key, g.ToList(), school, style, situation)
            .Take(MostOfKind(g.Key, style)).ToList());
        // A crowd (now, or often lately): the best hit on all enemies it knows goes in, next to its single hits, never left
        // out because newer single hits filled the few places (Sandstorm behind Scarab, Scorpion and Locust Swarm).
        if (situation.WantsAllHit && byKind.TryGetValue(Kind.Hit, out var hitsTaken) && !hitsTaken.Any(c => c.HitsAll)
            && cards.Where(c => KindOf(c) == Kind.Hit && c.HitsAll).OrderBy(c => RewrittenAI.Same(c.DamageSchool, situation.EnemySchool ?? "") ? 1 : 0)
                .ThenByDescending(c => c.Rank).ThenByDescending(c => c.BaseDamage).FirstOrDefault() is { } allHit) {
            hitsTaken.Insert(situation.CrowdLikely ? 0 : hitsTaken.Count, allHit);
        }
        var left = size;
        foreach (var (kind, share) in shares.OrderByDescending(s => s.Value)) {
            if (!byKind.TryGetValue(kind, out var ofKind) || share <= 0) {
                continue;
            }

            var slots = Math.Min(left, (int) Math.Round(share * size));
            left -= Fill(deck, ofKind, slots, kind == Kind.Heal ? HealCap(ofKind.Count, slots) : Cap);
        }

        // Heals: the deck gets its share of them even when it knows only one or two heals, as a player brings three or four
        // of their one heal to a boss. The copy cap of two per heal left Ultimus with 2 Satyrs in a 28-card deck against the
        // Sea Lord, whose biggest hit took 90% of his health; he lost to it 8 times (2026-11-21), passing rounds at 5-10%
        // health with no heal in hand.
        Func<Card, int> HealCap(int spells, int slots)
            => card => Math.Max(Cap(card), Math.Min(DeckCap(card), Math.Min(MAX_HEAL_COPIES, (slots + spells - 1) / Math.Max(1, spells))));

        // What is left goes to hits (a deck runs on them), then to blades and traps; never shields, heals or charms just to
        // fill it: a smaller deck draws its best cards more often.
        foreach (var kind in new[] { Kind.Hit, Kind.Blade, Kind.Trap }) {
            if (left <= 0) {
                break;
            }

            // Never a kind its cheats punish, just to fill the deck.
            if (kind != Kind.Hit && situation.Punished.Count > 0 && shares.GetValueOrDefault(kind) <= 0) {
                continue;
            }

            if (byKind.TryGetValue(kind, out var ofKind)) {
                left -= Fill(deck, ofKind, left, Cap);
            }
        }

        return deck;
    }

    // How big a compact deck is: a hand is 7 cards, and a few rounds' worth of draws past that.
    private static int CompactSize(BotStyle style, Situation situation) {
        var size = style is BotStyle.Tank or BotStyle.Healer ? 18 : 16;
        if (situation.Boss) {
            size += 4;
        }
        else if (situation.CrowdLikely) {
            size += 2;
        }

        // A rival whose fights run long empties a compact deck before it falls: Ultimus drew his last card around round 20
        // against the Jade Oni (6,000 health, 14-18 minute fights) and passed seven rounds with pips while it healed back
        // up, losing twice (2026-11-20). Room for more rounds of draws.
        if (situation.Rival && situation.LongFights) {
            size += 8;
        }

        return size;
    }

    // The most copies of one heal a deck gets to meet its heal share (BotCards.Plan).
    private const int MAX_HEAL_COPIES = 4;

    // The copies of one spell a good player takes, by kind: the main hits most, a shield or charm a copy or two.
    private static int CopiesOf(Kind kind, BotStyle style) => kind switch {
        Kind.Hit => 5,
        Kind.Heal => style == BotStyle.Healer ? 4 : 2,
        Kind.Shield => style == BotStyle.Tank ? 3 : 2,
        Kind.Blade or Kind.Trap => 3,
        _ => 2,
    };

    // How many different spells of a kind: a few hits, one or two of the rest.
    private static int MostOfKind(Kind kind, BotStyle style) => kind switch {
        Kind.Hit => 3,
        Kind.Heal => style == BotStyle.Healer ? 3 : 1,
        Kind.Shield => 2,
        Kind.Blade or Kind.Trap => 2,
        _ => 1,
    };

    private static bool Covers(Card card, IReadOnlyList<string> hitSchools)
        => card.ShieldSchools.Length == 0 && string.IsNullOrEmpty(card.ShieldSchool)
           || card.ShieldSchools.Any(x => x.Length == 0 || x.Equals("All", StringComparison.OrdinalIgnoreCase) || hitSchools.Contains(x, StringComparer.OrdinalIgnoreCase))
           || hitSchools.Contains(card.ShieldSchool ?? "", StringComparer.OrdinalIgnoreCase)
           || string.Equals(card.ShieldSchool, "All", StringComparison.OrdinalIgnoreCase);

    // The best few of a kind get the most copies: round after round over them until the slots are used.
    private static int Fill(Dictionary<uint, int> deck, List<Card> ofKind, int slots, Func<Card, int> cap) {
        var used = 0;
        var progress = true;
        while (used < slots && progress) {
            progress = false;
            foreach (var card in ofKind) {
                if (used >= slots) {
                    break;
                }

                var have = deck.GetValueOrDefault(card.Id);
                if (have >= cap(card)) {
                    continue;
                }

                deck[card.Id] = have + 1;
                used++;
                progress = true;
            }
        }

        return used;
    }

    private static List<Card> Order(Kind kind, List<Card> cards, string school, BotStyle style, Situation situation) {
        var enemy = situation.EnemySchool ?? "";
        return kind switch {
            // Hits: on everyone first against a crowd (two or more, or most fights lately); the enemy's own school (which it resists) last; newest first, but
            // the cheapest one stays for the first rounds.
            Kind.Hit => [.. cards.OrderByDescending(c => situation.CrowdLikely && c.HitsAll ? 1 : 0)
                .ThenBy(c => enemy.Length > 0 && RewrittenAI.Same(c.DamageSchool, enemy) ? 1 : 0)
                .ThenByDescending(c => c == cards.MinBy(x => x.Rank) ? 1 : 0)
                .ThenByDescending(c => c.Rank).ThenByDescending(c => c.BaseDamage)],
            Kind.Heal => [.. cards.OrderByDescending(c => (situation.Boss || style == BotStyle.Healer) && c.HealWholeTeam ? 1 : 0)
                .ThenByDescending(c => c.HealForTeammate || c.HealWholeTeam ? 1 : 0).ThenByDescending(c => c.HealAmount)],
            // Shields: the ones for schools the enemies' decks hit with first, when those are known; else the enemy's school.
            Kind.Shield => [.. cards.OrderByDescending(c => situation.HitSchools.Count > 0
                    ? (c.ShieldSchools.Length == 0 || c.ShieldSchools.Any(x => x.Length == 0 || x.Equals("All", StringComparison.OrdinalIgnoreCase)
                                                                     || situation.HitSchools.Contains(x, StringComparer.OrdinalIgnoreCase)) ? 3 : 0)
                    : 0)
                .ThenByDescending(c => enemy.Length > 0 && RewrittenAI.Same(c.ShieldSchool, enemy) ? 2 : 0)
                .ThenByDescending(c => string.IsNullOrEmpty(c.ShieldSchool) || c.ShieldSchool.Equals("All", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(c => c.ShieldWholeTeam || c.ShieldForTeammate ? 1 : 0)],
            Kind.Blade => [.. cards.OrderByDescending(c => RewrittenAI.Same(c.BladeSchool, school) || string.IsNullOrEmpty(c.BladeSchool) ? 1 : 0)
                .ThenByDescending(c => c.BladeWholeTeam ? 1 : 0).ThenByDescending(c => c.BladePercent)],
            Kind.Trap => [.. cards.OrderByDescending(c => RewrittenAI.Same(c.TrapSchool, school) || string.IsNullOrEmpty(c.TrapSchool) ? 1 : 0)
                .ThenByDescending(c => c.TrapAll ? 1 : 0)],
            _ => [.. cards.OrderByDescending(c => c.Weakness ? 1 : 0)],
        };
    }

    /// <summary>
    /// Why a wizard turns an item card (one its gear gives) off, or null to keep it on. A player turns them off by clicking
    /// them in the deck window (a red X); the server's wizards do the same for the ones they never play, so those do not
    /// fill their hand: enchantments and pick cards (their battle plans skip them), cards they cannot read, developers'
    /// cards, and a hitter's plain heals and shields.
    /// </summary>
    internal static string ItemCardOff(uint spellId, BotStyle style) {
        if (CoreObjectFactory.GetCoreTemplate(spellId) is not SpellTemplate template) {
            return "not a spell it knows";
        }

        if (CombatEnchantments.IsEnchantment(template)) {
            return "an enchantment, which it does not use";
        }

        if (DivideCards.IsPickCard(template)) {
            return "a pick card, which it does not use";
        }

        if (IsDevSpell(spellId)) {
            return "a developers' card";
        }

        if (RewrittenAI.Read(SpellFactory.GetSpell(template, spellId)) is not { } card) {
            return "a card it cannot plan with";
        }

        if (style == BotStyle.Hitter && ((card.Heal && !card.Hit && !card.HealTakesFromEnemy) || (card.Shield && !card.Hit))) {
            return card.Heal ? "a heal, and it hits" : "a shield, and it hits";
        }

        return null;
    }

    /// <summary>
    /// The item cards to turn off or back on for the deck worn, one entry per copy (one click in the deck window each),
    /// with the reason; the deck's global id (0 when no deck is worn).
    /// </summary>
    /// <paramref name="rarely"/>: why a card it is not ruled to turn off goes off anyway, from how seldom it plays it (Ultimus's
    /// card use counts, UltimusCardUse), or null.
    internal static (ulong DeckId, List<(uint Id, bool Off, string Why)> Clicks) ItemCardClicks(Wizard wizard, BotStyle style,
                                                                                               Func<uint, string> rarely = null) {
        var clicks = new List<(uint Id, bool Off, string Why)>();
        var book = wizard?.SpellbookBehavior;
        // The deck's id as the battle reads the crossed-out cards (CombatDuelSubCircle: the Deck slot's item).
        var worn = wizard?.EquipmentBehavior?.SlotList?.FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck)?.ItemId;
        if (book is null || worn is not { } wornId || wornId.Full == 0) {
            return (0, clicks);
        }

        ulong deckId = wornId.Full;
        foreach (var group in (book.TemporarySpells ?? []).Where(t => t is not null).GroupBy(t => (uint) t.m_templateID)) {
            var copies = group.Count();
            var why = ItemCardOff(group.Key, style) ?? rarely?.Invoke(group.Key);
            var want = why is null ? 0 : copies;
            var now = book.ExcludedItemSpellCount(deckId, group.Key);
            for (var i = now; i < want; i++) {
                clicks.Add((group.Key, true, why));
            }

            for (var i = want; i < now; i++) {
                clicks.Add((group.Key, false, "a card it plays"));
            }
        }

        return (deckId, clicks);
    }

    /// <summary>The id the game's deck window sends for a spell (the hash of its name), as MSG_UPDATEITEMSPELLEXCLUSIONLIST carries it.</summary>
    internal static int SpellHash(uint spellId)
        => CoreObjectFactory.GetCoreTemplate(spellId) is SpellTemplate t ? (int) Imcodec.Cryptography.StringHash.Compute((string) t.m_name ?? "") : 0;

    /// <summary>What changes from one deck to another: the spells to take out (one per copy) and to put in (one per copy).</summary>
    internal static (List<uint> Out, List<uint> In) Changes(IReadOnlyDictionary<uint, int> now, IReadOnlyDictionary<uint, int> wanted) {
        var take = new List<uint>();
        var put = new List<uint>();
        foreach (var (id, count) in now) {
            take.AddRange(Enumerable.Repeat(id, Math.Max(0, count - wanted.GetValueOrDefault(id))));
        }

        foreach (var (id, count) in wanted) {
            put.AddRange(Enumerable.Repeat(id, Math.Max(0, count - now.GetValueOrDefault(id))));
        }

        return (take, put);
    }

    /// <summary>A deck in words for the Quest Team page: "Frost Beetle x4, Ice Blade x2".</summary>
    internal static string Describe(IEnumerable<(uint Id, int Count)> deck)
        => string.Join(", ", deck.Where(d => d.Count > 0).OrderByDescending(d => d.Count)
            .Select(d => $"{CardOf(d.Id)?.Shown ?? SpellName(d.Id)} x{d.Count}"));

    private static string SpellName(uint id)
        => CoreObjectFactory.GetCoreTemplate(id) is SpellTemplate t ? (string) t.m_name ?? id.ToString() : id.ToString();

    // ---------------------------------------------------------------------
    // Bot Players' decks
    // ---------------------------------------------------------------------

    private sealed record BotKnown(WeakReference<Wizard> Wizard, uint[] Spells, int Size);

    private static readonly ConcurrentDictionary<ulong, BotKnown> s_bots = new();

    /// <summary>
    /// A Bot Player's deck from the spells a wizard of its school has at its level (BotDeck.For), in the mix of its job, for
    /// any fight; the bot is remembered (by its object's global id) so a battle can change its deck before it sits down.
    /// </summary>
    internal static List<SpellData> BotDeck(Wizard bot, IReadOnlyList<SpellData> knownSpells) {
        var known = knownSpells.Select(s => (uint) s.m_templateID).Distinct().ToArray();
        var size = Math.Clamp(knownSpells.Sum(s => (int) s.m_quantity), 20, 60);
        s_bots[bot.GameObjectID] = new BotKnown(new WeakReference<Wizard>(bot), known, size);

        return ToSpellData(PlanForBot(bot, known, size, Situation.Unknown));
    }

    /// <summary>A Bot Player about to sit down in a battle: its deck for these enemies. False when it is not a known bot.</summary>
    internal static bool PrepareBot(ulong globalId, Situation situation) {
        if (!s_bots.TryGetValue(globalId, out var known) || !known.Wizard.TryGetTarget(out var bot) || bot.SpellbookBehavior is null) {
            return false;
        }

        bot.SpellbookBehavior.SpellList = ToSpellData(PlanForBot(bot, known.Spells, known.Size, situation));

        return true;
    }

    /// <summary>A Bot Player left: forgotten.</summary>
    internal static void ForgetBot(ulong globalId) => s_bots.TryRemove(globalId, out _);

    private static Dictionary<uint, int> PlanForBot(Wizard bot, uint[] known, int size, Situation situation) {
        var school = BotGear.SchoolOf(bot);

        return Plan(known, school, BotGear.StyleOf(school), situation, size, 4, 3);
    }

    private static List<SpellData> ToSpellData(Dictionary<uint, int> deck)
        => [.. deck.Select(d => new SpellData { m_templateID = d.Key, m_quantity = (byte) Math.Clamp(d.Value, 1, 255) })];

    /// <summary>What a battle's enemies look like.</summary>
    internal static Situation SituationOf(IEnumerable<CombatDuelSubCircle> enemyCircles) {
        var enemies = enemyCircles.Where(c => c is { Occupied: true, IsAlive: true }).ToList();
        var school = enemies.Select(RewrittenAI.SchoolOf).Where(s => !string.IsNullOrEmpty(s)).GroupBy(s => s)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault() ?? "";

        return new Situation(school, enemies.Any(RewrittenAI.IsBoss), enemies.Count);
    }

    // ---------------------------------------------------------------------
    // Discarding in a battle
    // ---------------------------------------------------------------------

    /// <summary>
    /// The cards of its hand (by hand slot) a wizard throws away this round, at most two: cards its job never plays (a
    /// hitter's heals and shields), a second copy of a charm already on everyone it can go on, and spare heals while the
    /// whole team is healthy and the hand is full.
    /// </summary>
    internal static List<int> Discards(CombatDuelSubCircle me, IReadOnlyList<CombatDuelSubCircle> circles, BotStyle style,
                                       Func<Card, bool> uselessHere = null) {
        var hand = new List<(int Index, Card Card)>();
        for (byte i = 0; i < 24; i++) {
            if (me.GetSpellFromLastHand(i) is not { } spell || CoreObjectFactory.GetCoreTemplate(spell.m_templateID) is not SpellTemplate template
                || CombatEnchantments.IsEnchantment(template) || DivideCards.IsPickCard(template) || RewrittenAI.Read(spell) is not { } card) {
                continue;
            }

            hand.Add((i, card));
        }

        var throwAway = new List<int>();
        if (hand.Count < 4) {
            return throwAway;
        }

        var allies = circles.Where(c => c.OccupiedTeam == me.OccupiedTeam && c.IsAlive).ToList();
        var healthy = allies.All(a => RewrittenAI.HealthShare(a) >= 0.85f);

        // Cards that do nothing in this fight (Ultimus: a shield for schools no enemy here can hit with).
        if (uselessHere is not null) {
            throwAway.AddRange(hand.Where(h => uselessHere(h.Card)).Select(h => h.Index));
        }

        // Cards its job never plays.
        if (style == BotStyle.Hitter) {
            throwAway.AddRange(hand.Where(h => (h.Card.Heal && !h.Card.Hit && !h.Card.HealTakesFromEnemy) || (h.Card.Shield && !h.Card.Hit))
                .Select(h => h.Index));
        }

        // A charm or ward already on every circle it can go on: one copy stays for when it is used up.
        // Copies from different sources (deck, treasure card, item card) or enchantments are different cards: they stack.
        foreach (var group in hand.Where(h => (h.Card.Blade || h.Card.Shield) && !h.Card.Hit)
                     .GroupBy(h => (h.Card.Id, BotCore.SourceOf(h.Card.Spell), h.Card.Spell?.m_enchantment ?? 0))) {
            var targets = group.First().Card switch {
                { Blade: true, BladeForTeammate: false, BladeWholeTeam: false } or { Shield: true, ShieldForTeammate: false, ShieldWholeTeam: false } => [me],
                _ => allies,
            };
            if (targets.All(t => !BotCore.Stacks(t, group.First().Card))) {
                throwAway.AddRange(group.Skip(1).Select(h => h.Index));
            }
        }

        // No hit in the whole hand: the spare charms, wards and heals go so hits come, as a player digs (the best heal and
        // one of each other kind stay). Ultimus passed four rounds in a row "saving pips for a bigger hit" with a hand of
        // Hex, Bladestorm, shields and heals and no hit at all (MooShu, 2026-11-18).
        if (!hand.Any(h => h.Card.Hit) && hand.Count >= 5) {
            var keep = new HashSet<int>();
            if (hand.Where(h => h.Card.Heal).OrderByDescending(h => h.Card.HealAmount).FirstOrDefault() is { Card: not null } heal) {
                keep.Add(heal.Index);
            }

            foreach (var group in hand.Where(h => !h.Card.Heal).GroupBy(h => h.Card.Kind)) {
                keep.Add(group.First().Index);
            }

            throwAway.AddRange(hand.Where(h => !keep.Contains(h.Index)).Select(h => h.Index));
        }

        // Spare heals while everyone is healthy and the hand is full: the best one stays.
        if (healthy && hand.Count >= 7) {
            throwAway.AddRange(hand.Where(h => h.Card.Heal && !h.Card.Hit).OrderByDescending(h => h.Card.HealAmount).Skip(1).Select(h => h.Index));
        }

        return [.. throwAway.Distinct().Take(2)];
    }

}
