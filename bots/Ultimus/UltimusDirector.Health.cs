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
using System.Threading.Tasks;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Services;
using Imlight.CoreLib.Game.Tools;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// Healing before anything else. The game gives health back no other way than a player gets it: a potion; a health or
/// mana wisp; or a potion bought at a potion shop (any world's PotionShopkeeper), walking to the one in the area or
/// travelling to the nearest area of the world that has one. Hurt and with nothing to heal from, it still talks and
/// travels (walking round creatures), but it does not start a fight; after a long wait with no way at all to heal it is
/// written up pink and fights on, as it would otherwise never move again.
/// </summary>
internal sealed partial class UltimusDirectorActor {

    private static readonly TimeSpan s_noHealGiveUp = TimeSpan.FromMinutes(10);
    private const float WISP_REACH = 5000f;
    private const float WISP_SAFE_FROM_MOBS = 500f;
    private const float SHOP_REACH = 220f;

    // From each area: the areas of its world with a potion shop, or with health or mana wisps, nearest first, found in the
    // background from the areas' files (null while still being read, empty when there are none).
    private static readonly ConcurrentDictionary<string, List<(string Zone, int Hops, bool ViaHub)>> s_healZones = new(StringComparer.OrdinalIgnoreCase);

    // Areas whose wisps were all taken when he got there: not tried again for a while (wisps come back).
    private static readonly TimeSpan s_wispsBackIn = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, DateTime> _wispsTaken = new(StringComparer.OrdinalIgnoreCase);

    private DateTime _hurtSince = DateTime.MaxValue;
    private DateTime _hurtNoted = DateTime.MinValue;
    private int _hurtNotedAt = -1;
    private bool _toldNoHeal;

    // Standing still on purpose until it can heal: not "stuck".
    private bool _healWaiting;

    // A heal trip for a rival (a creature that beat him twice) holds until he is at his tough-foe health or this time.
    // Away from the rival's area his next move was only a walk back, so the rival rule went quiet, the 25% hunt rule said "go
    // on", and back by the rival it sent him for wisps again: Crimes Against Kitharas went between Knight's Court and Scotland
    // Yard Roof 8 times in 2 minutes, Ultimus between The Atheneum and Plaza of Conquests (2026-11-21 18:27-18:31).
    private DateTime _rivalTripUntil = DateTime.MinValue;
    private static readonly TimeSpan s_rivalTrip = TimeSpan.FromMinutes(10);

    private static bool Hurt(UltimusMember.Status member, out bool lowHealth, out bool lowMana, bool tough = false) {
        lowHealth = lowMana = false;
        if (member.Wizard?.GameStats is not { } stats) {
            return false;
        }

        // A creature that beat it before, or that takes most of its health, is met at full health (UltimusFoes).
        // Bold (a winning streak), he rests a little less before a step (UltimusMood).
        var ready = tough ? UltimusPlaybook.Value("Quest.ToughFoeHealth")
            : UltimusPlaybook.Value("Quest.ReadyHealth") - (UltimusMood.Now == UltimusMood.Level.Bold ? UltimusPlaybook.Value("Mood.BoldHealShift") * 2 : 0);
        lowHealth = stats.m_currentHitpoints < Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints) * ready;
        lowMana = stats.m_currentMana < Math.Max(1, stats.m_baseMana + stats.m_bonusMana) * UltimusPlaybook.Value(tough ? "Quest.ToughFoeMana" : "Quest.ReadyMana");

        return lowHealth || lowMana;
    }

    /// <summary>
    /// True when healing comes first this moment (the leader walks to a wisp or a potion shop, drinks, or waits instead of
    /// starting a fight); false when it may go on with <paramref name="target"/>.
    /// </summary>
    // A player asked him to get potions (and he said yes): he goes to fill them until this time (UltimusDirector.Voice.cs).
    private DateTime _potionRunUntil = DateTime.MinValue;

    private bool HealFirst(List<UltimusMember.Status> group, UltimusPlanner.Target target) {
        var leader = group[0];
        _healWaiting = false;
        PotionsBeforeDungeon(leader, target);
        if (PotionRun(leader)) {
            return true;
        }
        // Potions are kept for right before a boss: the boss is next and he is not full, so he drinks now.
        if (PotionBeforeBoss(leader, target)) {
            return true;
        }

        // In a dungeon, under a quarter of his health before any fight, he drinks one, even his last.
        if (PotionBeforeDungeonFight(leader, target)) {
            return true;
        }

        // Before walking into a dungeon he wants more (UltimusDirector.Sense.cs: a dungeon is done in one go).
        var hurt = Hurt(leader, out var lowHealth, out var lowMana, ToughFoeNow(target));
        if (!hurt && DungeonPrep(leader, target, out var dungeonHealth, out var dungeonMana)) {
            (hurt, lowHealth, lowMana) = (true, dungeonHealth, dungeonMana);
        }

        var onRivalTrip = DateTime.UtcNow < _rivalTripUntil && leader.Wizard?.GameStats is { } tripStats
                          && tripStats.m_currentHitpoints < Math.Max(1, tripStats.m_baseHitpoints + tripStats.m_bonusHitpoints)
                          * UltimusPlaybook.Value("Quest.ToughFoeHealth");
        if (!onRivalTrip) {
            _rivalTripUntil = DateTime.MinValue;
        }
        else if (!hurt) {
            (hurt, lowHealth) = (true, true);
        }

        if (CombatDuelComponent.IsInBattle(leader.GlobalId) || !hurt) {
            _hurtSince = DateTime.MaxValue;
            _toldNoHeal = false;

            return false;
        }

        // Only the extra care before a tough fight or a dungeon asks for more; by his normal rule he is ready.
        var onlyPrep = !Hurt(leader, out _, out _);
        var stats = leader.Wizard.GameStats;
        var maxHealth = Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints);
        if (_hurtSince == DateTime.MaxValue) {
            _hurtSince = DateTime.UtcNow;
            // Once a minute at most (his PC log, 2026-11-14: the same line twice a second for minutes while he walked on hurt).
            // Said again only when his health changed or 5 minutes went by, and without "heals before going on": with nothing to
            // heal from he goes on (the rules below), and the line said it every minute at the same 934 health for half an
            // hour while he went on (his log, 2026-11-16, Big Ben).
            if (stats.m_currentHitpoints != _hurtNotedAt || DateTime.UtcNow - _hurtNoted > TimeSpan.FromMinutes(5)) {
                _hurtNoted = DateTime.UtcNow;
                _hurtNotedAt = stats.m_currentHitpoints;
                Note("Ultimus", $"{leader.Name} {(onlyPrep ? "wants more before a hard fight" : "is hurt")} ({stats.m_currentHitpoints} of {maxHealth} health, " +
                                $"{stats.m_currentMana} of {stats.m_baseMana + stats.m_bonusMana} mana): looks for a way to heal, or goes on if there is none.");
            }
        }

        _lastProgress = DateTime.UtcNow;

        // 1. A potion: only right before a boss (above) or when he is close to falling; otherwise he saves it and heals the
        // other ways.
        var healthShare = stats.m_currentHitpoints / (double) maxHealth;
        if (stats.m_potionCharge >= 1 && healthShare < POTION_ONLY_BELOW) {
            if (CanClick("potion|heal")) {
                Clicked("potion|heal");
                Note("Ultimus", $"{leader.Name} drinks a potion to heal.");
                _actors[0].Tell(new UltimusMember.UsePotion());
            }

            _doing = "drinking a potion";

            return true;
        }

        // 1b. A healing radiance from his Cantrips tab, as players heal between fights: his best one he has the energy for,
        // once its last one is used up. It heals over a minute while he goes on, so it does not hold him here.
        HealingCantrip(leader);

        // 2. A wisp in the area, one not among creatures.
        if (Wisp(leader, lowHealth, lowMana) is { } wisp) {
            _doing = $"picking up {wisp.What}";
            WalkTo(0, wisp);

            return true;
        }

        // Above it, with no potion and no wisp right here, he goes on: no trips for wisps or potions and no waiting. The
        // exception is a fight he lost from going in hurt (his "full" remedy, UltimusDirector.Losses.cs).
        var share = stats.m_currentHitpoints / (double) maxHealth;
        var huntBelow = UltimusPlaybook.Value("Quest.HuntHealBelow");
        // A boss is never started at low health: under half health, he heals first before a boss, whatever the 25% hunt rule says for ordinary steps.
        // A creature that beat him twice or more is met like a boss, at his tough-foe health: after a bots update his own "full health first" remedy
        // is forgotten, and he walked into Earth Elemental at 54% after three losses to it (2026-11-21 10:34; the game's map does not mark it as a
        // boss). The door or exit whose step is that rival counts the same (it names the step): past it, in a dungeon, side trips are closed and he
        // goes on at whatever health he walked in with. After a bots update cut his fifth Vasek Ashweaver fight he walked back into Vault 1933 at 41%
        // ("I only go looking for wisps or potions under 25%, so I go on") and started it there (his log, 2026-11-22 01:40-01:44, "One Good Deed").
        var rivalHere = (target?.Kind == UltimusPlanner.FIGHT && target.Template != 0
                         && UltimusFoes.Of((uint) Math.Min(target.Template, uint.MaxValue)) is { Lost: >= 2 }
                         || target?.Kind is UltimusPlanner.EXIT or UltimusPlanner.DOOR && UltimusFoes.RivalNamedIn(target.What) is not null)
                        && share < UltimusPlaybook.Value("Quest.ToughFoeHealth");
        var rival = rivalHere || onRivalTrip;
        var bossNext = (BossNext(leader, target) && share < 0.5) || rival;
        if (bossNext && !InDungeon(leader)) {
            Think(rival
                    ? $"I'm at {share:P0} health and my next fight is one that has beaten me before. I meet it at full health, so I heal first."
                    : $"I'm at {share:P0} health and my next fight is a boss. I don't start a boss under half health, so I heal first.",
                "boss-heal|" + (target?.Key ?? ""));
        }

        if (!bossNext && !onlyPrep && !HuntsAt(share) && RemedyFor(target?.Key) != "full") {
            Think($"I'm at {share:P0} health with no potion or wisp right here. I only go looking for wisps or potions under {huntBelow:P0} " +
                  $"({UltimusPlaybook.Cite("Quest.HuntHealBelow")}), so I go on and heal as I go.", "hunt-no|" + (int) (share * 10));
            _hurtSince = DateTime.MaxValue;

            return false;
        }

        // ("he's not low??" at 875 of 1099): with nothing right here, the extra care is not worth a trip or a wait. He
        // is over his normal ready health, so he goes on.
        if (onlyPrep && !rival && RemedyFor(target?.Key) != "full") {
            Think($"I'd like full health for this, but I have {stats.m_currentHitpoints * 100 / maxHealth}% and nothing to heal from right here, " +
                  "which is enough by my normal rule. I go on instead of travelling or waiting.", "prepgo|" + leader.Zone);
            _hurtSince = DateTime.MaxValue;

            return false;
        }

        // In a dungeon he never walks out to heal: leaving closes it, and the boss he came for is gone with it (his PC log,
        // 2026-11-15: at 35% in The Vault of Ice he left for wisps before Keeper of the Fang, then searched the Entrance Hall
        // for the boss). With no potion or wisp in here, he goes on as a player does; Dungeon Recall brings him back if he falls.
        // A boss next in a dungeon under half health with his healing radiance still running: he waits for it to finish
        // first, out of the creatures' way, instead of going in hurt (his log, 2026-11-15: Jacques the Scratcher, lost at 47%
        // and 52% health, then beaten at 82%).
        if (InDungeon(leader) && bossNext && DateTime.UtcNow < _radianceUntil) {
            Think($"I'm at {share:P0} health and the boss is next. My healing radiance is still healing me, so I let it finish " +
                  "before I go in.", "dungeon-radiance|" + leader.Zone);
            _doing = "letting his healing radiance finish before the boss";
            if (SafeSpot(leader) is { } calm) {
                WalkTo(0, calm);
            }
            else {
                StopWalking(0);
            }

            return true;
        }

        // A rival next in a dungeon, hurt, and nothing in here to heal from: he steps out by the Commons button, heals, and
        // Dungeon Recall (it holds the copy 10 minutes) brings him back to this same copy at his tough-foe health
        // (UltimusDirector.Comeback.cs). After a bots update he was back inside The Labyrinth at 69%, then 48%, and met
        // Vladimir Darkflame like that (2026-11-22 10:40, 11:15): 14 tries, 14 losses.
        // The same for a fight that beat him once right here, or the dungeon's boss, under half health: in Pyromancer's Tomb
        // he lost to Drusilla Morningbane, said "I don't start it until full health", and went straight back in at 36%
        // (2026-11-22 12:36-12:41; she counted as a rival only after two losses). Just under his tough-foe health a trip
        // gains almost nothing, so a rival alone needs a real gap (Lamia stepped out of Crimson Fields at 93%, 12:3x).
        var beatHere = target?.Kind == UltimusPlanner.FIGHT && target.Template != 0
                       && UltimusFoes.Of((uint) Math.Min(target.Template, uint.MaxValue)) is { Lost: >= 1 };
        var stepOut = (rival && share < UltimusPlaybook.Value("Quest.ToughFoeHealth") - 0.1)
                      || ((beatHere || BossNext(leader, target)) && share < 0.5);
        if (InDungeon(leader) && stepOut && !IsSideDungeon(leader.Zone) && StepOutForRival(leader, share)) {
            _doing = "stepping out of the dungeon to heal before a rival";
            return true;
        }

        if (InDungeon(leader) && !IsSideDungeon(leader.Zone)) {
            Think($"I'm at {share:P0} health in a dungeon with no potion or wisp in here. Walking out would cost the floors done, so I go on " +
                  "and fight; if I fall, I heal and Dungeon Recall brings me back to this same copy.", "dungeon-noheal|" + leader.Zone);
            _hurtSince = DateTime.MaxValue;

            return false;
        }

        // Said only now that he really goes to heal, and in true words: health or mana, whichever is low (it was said at
        // full health, then he went on without healing).
        if (bossNext || onlyPrep) {
            Announce(SAY_TOUGH, lowHealth ? "This one's tough, healing up first." : "This one's tough, getting my mana up first.");
        }

        // 3. Wisps in a nearby area or potions from a potion shop, whichever is fewer areas away (wisps win a tie: free).
        // No wisp left here: this area is not a wisp area to come back to for a while (no going back and forth).
        if (!string.IsNullOrEmpty(leader.Zone)) {
            _wispsTaken[leader.Zone] = DateTime.UtcNow + s_wispsBackIn;
        }

        var shop = PotionShopTarget(leader, out var shopHops);
        var wispArea = WispAreaTarget(leader, lowHealth, lowMana, out var wispHops);
        var pick = HealChoice(false, false, false, shop is null ? -1 : shopHops, wispArea is null ? -1 : wispHops) switch {
            "wisp-area" => wispArea,
            "shop" => shop,
            _ => null,
        };
        // Nothing in this world: the potion shop of Wizard City, however far. He marks his spot and Recalls back after.
        if (pick is null && FarPotionShop(leader) is { } far) {
            pick = far;
            // The trip holds until his potions are full (PotionRun), not only while he reads as hurt: in Hametsu Village the
            // next step was a fight with a rival (full health wanted) and in Jade Palace it was only a walk (his normal rule:
            // go on), so he turned back at Jade Palace and went in and out of Hametsu Village 17 times in 6 minutes (his log,
            // 2026-11-19 00:58-01:04, "Never Again").
            if (stats.m_potionCharge < stats.m_potionMax && DateTime.UtcNow >= _potionRunUntil) {
                _potionFar = true;
                _potionAsked = false;
                _potionPrepFor = HEAL_TRIP;
                _potionRunUntil = DateTime.UtcNow.AddMinutes(15);
            }
        }
        // No gold (or no bottles) for potions: the hub areas' wisps, this world's hub first, then Wizard City's.
        pick ??= HubWisps(leader, lowHealth, lowMana);
        if (pick is not null) {
            if (rivalHere && !onRivalTrip) {
                _rivalTripUntil = DateTime.UtcNow + s_rivalTrip;
            }

            // The trip is not cut short by the Recall back to his marked spot until he is healed.
            HoldRecall(20);
            _doing = pick.What;
            // Off on a heal trip, not the way his last guess was about: that guess is dropped, so the trip's first area is not
            // taken for a wrong door and backed out of (his log, 2026-11-15, Wolfminster Abbey on the way to Wizard City).
            _prediction = null;
            if (pick.Key?.StartsWith(HUB_KEY, StringComparison.Ordinal) == true) {
                if (!PressHubButton(leader, pick.What)) {
                    // The button can't be pressed here: walk the normal way.
                    GoBy(leader, UltimusPlanner.Travel(leader, pick.Key[HUB_KEY.Length..], pick.What, "heal|" + pick.Key) ?? pick);
                }
            }
            else if (pick.Kind == UltimusPlanner.SHOP && UltimusPlanner.Far(leader.X, leader.Y, pick.X, pick.Y) < SHOP_REACH) {
                StopWalking(0);
                if (CanClick("potion|buy")) {
                    Clicked("potion|buy");
                    Note("Ultimus", $"{leader.Name} fills its potions at the potion shop.");
                    _actors[0].Tell(new UltimusMember.Interact(pick.GlobalId, "PotionShopService", 0, "the potion shop"));
                    _actors[0].Tell(PotionsToBuy(leader));
                    HoldRecall(6);
                }
            }
            else {
                if (pick == wispArea && shop is not null) {
                    Think($"I need to heal: wisps in {UltimusText.Zone(pick.Key.Split('|')[1])} are {wispHops} area(s) away and the potion shop is " +
                          $"{shopHops}, so I go for the wisps (they're free).", "healpick|" + pick.Key);
                }
                else if (pick == shop && wispArea is not null) {
                    Think($"I need to heal: the potion shop is {shopHops} area(s) away and the nearest wisps are {wispHops}, so I buy potions.",
                        "healpick|" + pick.Key);
                }

                GoBy(leader, pick);
            }

            return true;
        }

        // 4. Nothing to heal from (no potion bottles, or no gold for potions, and no wisps): talking and travelling go on, a fight waits.
        if (target?.Kind != UltimusPlanner.FIGHT && !IntoDungeon(leader, target)) {
            return false;
        }

        if (DateTime.UtcNow - _hurtSince > s_noHealGiveUp) {
            if (!_toldNoHeal) {
                _toldNoHeal = true;
                Issue("team", target.Quest, $"{leader.Name} could not heal for {(int) s_noHealGiveUp.TotalMinutes} minutes: no potions, no wisps in " +
                                            $"{UltimusText.Zone(leader.Zone)} or nearby areas and no potion shop it can reach or afford. It fights on hurt.",
                    key: "noheal|" + leader.Zone, broken: false, level: UltimusLink.ABNORMAL);
            }

            return false;
        }

        _doing = "waiting for wisps to come back before the fight (no potions, wisps or potion shop near)";
        _healWaiting = true;
        if (SafeSpot(leader) is { } safe) {
            WalkTo(0, safe);
        } else {
            StopWalking(0);
        }

        return true;
    }

    private DateTime _radianceUntil = DateTime.MinValue;
    private string _potionPrepFor;
    private bool _potionAsked;
    // The potion run before a dungeon goes to Wizard City's shop (none near in this world).
    private bool _potionFar;

    // _potionPrepFor of a far potion trip to heal (HealFirst), not before a dungeon.
    private const string HEAL_TRIP = "heal|far";

    // Before walking into a dungeon, potions filled at a potion shop in this area or the next one, as a player stocks up before
    // a dungeon. Once per dungeon door; PotionRun takes him there and stops when they are full. Below this share of health a
    // potion is drunk even away from a boss: falling costs more than the potion.
    private const double POTION_ONLY_BELOW = 0.25;
    // In a dungeon the last potion is drunk away from the boss only under this share: nearly down.
    private const double POTION_LAST_BELOW = 0.1;
    // How near the boss he must be for his "right before the boss" potion.
    private const float POTION_BOSS_NEAR = 1500f;
    // Before a dungeon with no shop near, a trip to Wizard City's shop when he has under this share of his potions.
    private const double POTION_FAR_BELOW = 0.5;
    private ulong _potionBossDrank;

    // The boss of the next fight, a potion in hand, and health or mana short of full: he drinks right before it.
    private bool PotionBeforeBoss(UltimusMember.Status leader, UltimusPlanner.Target target) {
        if (target?.Kind != UltimusPlanner.FIGHT || SideFight(target) || !UltimusGameData.IsBoss(target.Template) || leader.Wizard?.GameStats is not { } stats
            || stats.m_potionCharge < 1 || CombatDuelComponent.IsInBattle(leader.GlobalId)) {
            return false;
        }

        // Right before means at the boss: the quest's fight step stays his target the whole way up a dungeon, so on Big
        // Ben's floor 9 he drank his saved potion by Gearhead, ten floors short of Meowiarty (his log, 2026-11-17 17:10).
        if (UltimusPlanner.Far(leader.X, leader.Y, target.X, target.Y) > POTION_BOSS_NEAR
            || (!float.IsNaN(target.Z) && Math.Abs(leader.Z - target.Z) > 300)) {
            return false;
        }

        var maxHealth = Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints);
        var maxMana = Math.Max(1, stats.m_baseMana + stats.m_bonusMana);
        // Nearly full (a potion would be wasted), or already drunk for this boss and the second one would be too.
        if (stats.m_currentHitpoints >= maxHealth * 0.9 && stats.m_currentMana >= maxMana * 0.8
            || _potionBossDrank == target.Template && stats.m_currentHitpoints >= maxHealth * 0.6) {
            return false;
        }

        if (CanClick("potion|boss")) {
            Clicked("potion|boss");
            _potionBossDrank = target.Template;
            Note("Ultimus", $"{leader.Name} drinks a potion right before the boss fight ({target.What}): {stats.m_currentHitpoints} of {maxHealth} health, " +
                            $"{stats.m_currentMana} of {maxMana} mana.");
            Think($"The boss is next ({target.What}), so this is when a potion counts: I drink it now and go in full. I saved it for this.",
                "potion-boss|" + target.Template);
            _actors[0].Tell(new UltimusMember.UsePotion());
            UltimusEffort.Note(UltimusEffort.Kind.PotionUsedWell, $"drank a saved potion right before {target.What}");
        }

        _doing = "drinking a potion before the boss";

        return true;
    }

    /// <summary>
    /// In a dungeon, a fight next and under a quarter of his health: he drinks a potion first, even the last one he kept for the
    /// boss. Going into a dungeon fight that low loses it, and a loss there means Dungeon Recall or a new copy, which costs far
    /// more than a potion (97 of 291 losses on 2026-11-20 came from going in hurt). Above a quarter his potions stay for the
    /// boss. This on 2026-11-21 ("Yes, under a quarter").
    /// </summary>
    private bool PotionBeforeDungeonFight(UltimusMember.Status leader, UltimusPlanner.Target target) {
        if (target?.Kind != UltimusPlanner.FIGHT || !InDungeon(leader) || leader.Wizard?.GameStats is not { } stats
            || stats.m_potionCharge < 1 || CombatDuelComponent.IsInBattle(leader.GlobalId)) {
            return false;
        }

        var maxHealth = Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints);
        if (stats.m_currentHitpoints >= maxHealth * POTION_ONLY_BELOW) {
            return false;
        }

        if (CanClick("potion|dungeon-fight")) {
            Clicked("potion|dungeon-fight");
            Note("Ultimus", $"{leader.Name} drinks a potion before the next dungeon fight ({target.What}): {stats.m_currentHitpoints} of {maxHealth} health.");
            Think($"I am under a quarter of my health with a fight next in this dungeon ({target.What}). Going in this low loses it and costs me the dungeon, so I drink a potion now, even one I kept for the boss.",
                "potion-dungeon-fight|" + target.Template);
            _actors[0].Tell(new UltimusMember.UsePotion());
        }

        _doing = "drinking a potion before a dungeon fight";

        return true;
    }

    /// <summary>
    /// A fight that is not his quest step's own: one by the spot where he was stuck, a room's floor fight, one while a step
    /// waits, or a group mate's. The game marks some room creatures a boss too (Big Ben's Gearhead), so a saved potion went
    /// on one of those instead of Meowiarty (his log, 2026-11-16): it is kept for the boss his step names.
    /// </summary>
    private static bool SideFight(UltimusPlanner.Target target)
        => target.Key is { Length: > 0 } key && (key.StartsWith("clear|", StringComparison.Ordinal) || key.StartsWith("floor|", StringComparison.Ordinal)
                                                 || key.StartsWith("aside|", StringComparison.Ordinal) || key.StartsWith("help|", StringComparison.Ordinal)
                                                 || key.StartsWith(PARTY_KEY, StringComparison.Ordinal));

    private void PotionsBeforeDungeon(UltimusMember.Status leader, UltimusPlanner.Target target) {
        if (!IntoDungeon(leader, target) || leader.Wizard?.GameStats is not { } stats || stats.m_potionMax < 1
            || stats.m_potionCharge >= stats.m_potionMax || DateTime.UtcNow < _potionRunUntil || _potionPrepFor == target.To) {
            return;
        }

        _potionPrepFor = target.To;
        // No potion shop near (Marleybone has none he can reach): Wizard City's, as for a heal. A long dungeon done without
        // potions cost him fights on every floor (his log, 2026-11-16: Big Ben's floors at 32% and 15% health with "no potion
        // or wisp in here", lost to Gearhead, Filcher and O'Leary Rowdy).
        _potionFar = PotionShopTarget(leader, out var hops) is null || hops > 1;
        if (_potionFar && stats.m_potionCharge >= stats.m_potionMax * POTION_FAR_BELOW) {
            _potionFar = false;
            return;
        }

        if (_potionFar && FarPotionShop(leader) is null) {
            // Not known yet (the way is found in the background) or no gold: looked at again next time.
            _potionFar = false;
            _potionPrepFor = null;
            return;
        }

        _potionRunUntil = DateTime.UtcNow.AddMinutes(_potionFar ? 15 : 5);
        _potionAsked = false;
        if (_potionFar) {
            Think($"\"{target.What}\" takes me into a dungeon ({UltimusText.Zone(target.To)}) and I have {stats.m_potionCharge:0.#} of {stats.m_potionMax:0} potions. This world has no potion shop " +
                  "I can reach, so I fill them in Wizard City first and Recall back: a dungeon is done in one go.", "dungeon-potions-far|" + target.To);
            Note("Ultimus", $"{leader.Name} fills its potions in Wizard City before the dungeon {UltimusText.Zone(target.To)}.");
            return;
        }

        Think($"\"{target.What}\" takes me into a dungeon ({UltimusText.Zone(target.To)}). I have {stats.m_potionCharge:0.#} of {stats.m_potionMax:0} potions and a " +
              $"potion shop is {(hops == 0 ? "right here" : "one area away")}, so I fill them first.", "dungeon-potions|" + target.To);
        Note("Ultimus", $"{leader.Name} fills its potions before the dungeon {UltimusText.Zone(target.To)}.");
    }

    /// <summary>
    /// Put out of a dungeon with no potions and its boss still to beat: a potion fill first, at a shop near or in Wizard
    /// City, when the Dungeon Recall has time enough left for the trip. True while that fill runs.
    /// </summary>
    private bool PotionsBeforeComeback(UltimusMember.Status leader, string dungeon, uint secondsLeft) {
        if (leader.Wizard?.GameStats is not { } stats || stats.m_potionMax < 1 || stats.m_potionCharge >= 1) {
            return false;
        }

        if (DateTime.UtcNow < _potionRunUntil) {
            return true;
        }

        if (_potionPrepFor == "comeback|" + dungeon || secondsLeft < COMEBACK_POTION_SECONDS) {
            return false;
        }

        _potionPrepFor = "comeback|" + dungeon;
        _potionFar = PotionShopTarget(leader, out var hops) is null || hops > 1;
        if (_potionFar && FarPotionShop(leader) is null) {
            _potionFar = false;
            return false;
        }

        _potionRunUntil = DateTime.UtcNow.AddSeconds(Math.Max(60, secondsLeft - 90));
        _potionAsked = false;
        Think($"I fell in {UltimusText.Zone(dungeon)} with no potions left, and its boss is still ahead. My Dungeon Recall holds the copy for " +
              $"{secondsLeft / 60} more minutes, so I fill my potions first{(_potionFar ? " in Wizard City" : "")} and go back in by it: " +
              "a potion right before the boss is what I lacked.", "comeback-potions|" + dungeon);
        Note("Ultimus", $"{leader.Name} fills its potions before going back into {UltimusText.Zone(dungeon)} by Dungeon Recall.", UltimusLink.NOTABLE);

        return true;
    }

    private void HealingCantrip(UltimusMember.Status leader) {
        var wizard = leader.Wizard;
        if (wizard?.SpellbookBehavior is null || DateTime.UtcNow < _radianceUntil || CombatDuelComponent.IsInBattle(leader.GlobalId)) {
            return;
        }

        try {
            var energy = wizard.PetOwnerBehavior?.Energy ?? 0;
            var best = Imlight.CoreLib.Game.Cantrips.CantripFactory.PlayerCantrips()
                .Select(c => (c.Id, c.Template, Radiance: Services.CantripService.Radiance.Of(c.Template)))
                .Where(c => c.Radiance is { Health: true } && c.Template.m_energyCost <= energy && wizard.SpellbookBehavior.HasSpell(c.Id))
                .OrderByDescending(c => c.Radiance.Share).ThenByDescending(c => c.Radiance.Mana).FirstOrDefault();
            if (best.Radiance is null) {
                return;
            }

            _radianceUntil = DateTime.UtcNow + best.Radiance.For;
            Note("Ultimus", $"{leader.Name} casts a healing radiance from his Cantrips tab ({best.Template.m_energyCost} energy): " +
                            $"{best.Radiance.Share:P0} health back over {(int) best.Radiance.For.TotalSeconds} seconds.");
            Think($"I'm hurt and out of battle, so I cast a healing radiance, as players do between fights: it heals me while I go on.",
                "radiance|" + (int) DateTime.UtcNow.TimeOfDay.TotalMinutes);
            _actors[0].Tell(new UltimusMember.CastCantrip(best.Id));
        }
        catch (Exception ex) {
            Imlight.Common.Logger.Debug("Ultimus: the healing cantrip could not be cast: {0}", Imlight.Common.Logger.Args(ex.Message));
        }
    }

    /// <summary>
    /// What healing comes to, from what there is (-1 = none of it): "potion", "wisp-here", "go-on" (only the extra care
    /// before a hard fight wants more, and nothing is right here), "wisp-area" or "shop" (fewer areas away wins; wisps win
    /// a tie, being free) or "wait". Kept apart so the replay checks can test it.
    /// </summary>
    internal static string HealChoice(bool onlyPrep, bool potion, bool wispHere, int shopHops, int wispHops) {
        if (potion) {
            return "potion";
        }

        if (wispHere) {
            return "wisp-here";
        }

        if (onlyPrep) {
            return "go-on";
        }

        if (wispHops >= 0 && (shopHops < 0 || wispHops <= shopHops)) {
            return "wisp-area";
        }

        return shopHops >= 0 ? "shop" : "wait";
    }

    // The nearest health (or mana) wisp in the area that no creature stands by.
    private static UltimusPlanner.Target Wisp(UltimusMember.Status leader, bool health, bool mana, float safeFromMobs = WISP_SAFE_FROM_MOBS) {
        if (leader.ZoneActor is not { } zone) {
            return null;
        }

        var all = MinimapIndex.In(zone);
        var mobs = all.Where(m => m.Kind is MinimapIndex.MOB or MinimapIndex.BOSS && !CombatDuelComponent.IsInBattle(m.Object.m_globalID.Full))
            .Select(m => (m.Object.m_location.X, m.Object.m_location.Y)).ToList();
        var best = all.Where(m => (health && m.Kind == MinimapIndex.WISP_HEALTH) || (mana && m.Kind == MinimapIndex.WISP_MANA))
            // A battle's wisp that is another player's (BattleWispsPerPlayer) is not his to take.
            .Where(m => Combat.BattleDrops.OwnerOf(m.Object.m_globalID.Full) is var owner && (owner == 0 || owner == leader.GlobalId))
            .Where(m => m.Entity?.GetComponentOfType<WispHealthComponent>() is not { Collected: true }
                        && m.Entity?.GetComponentOfType<WispManaComponent>() is not { Collected: true })
            .Select(m => (Mark: m, Far: UltimusPlanner.Far(leader.X, leader.Y, m.Object.m_location.X, m.Object.m_location.Y)))
            .Where(m => m.Far < WISP_REACH && mobs.All(c => UltimusPlanner.Far(c.X, c.Y, m.Mark.Object.m_location.X, m.Mark.Object.m_location.Y) > safeFromMobs))
            .OrderBy(m => m.Far)
            .Select(m => m.Mark)
            .FirstOrDefault();

        return best is null ? null
            : new UltimusPlanner.Target(UltimusPlanner.SPOT, best.Object.m_location.X, best.Object.m_location.Y,
                best.Kind == MinimapIndex.WISP_HEALTH ? "a health wisp" : "a mana wisp", GlobalId: best.Object.m_globalID.Full,
                Key: "wisp|" + best.Object.m_globalID.Full);
    }

    // The potion shop: the shopkeeper here, or the way to the nearest area of this world with one. Null when its potions
    // can't be filled (no bottles, or not the gold for one). Hops: areas away (0 here).
    private UltimusPlanner.Target PotionShopTarget(UltimusMember.Status leader, out int hops) {
        hops = int.MaxValue;
        var stats = leader.Wizard.GameStats;
        if (stats.m_potionMax < 1 || stats.m_currentGold < PotionService.PotionCostPerBottle(Math.Max(1, stats.Level))) {
            return null;
        }

        var keeper = MinimapIndex.In(leader.ZoneActor).Where(m => m.Entity?.GetComponentOfType<InteractPotionShopComponent>() is not null)
            .OrderBy(m => UltimusPlanner.Far(leader.X, leader.Y, m.Object.m_location.X, m.Object.m_location.Y)).FirstOrDefault();
        if (keeper is not null) {
            hops = 0;

            return new UltimusPlanner.Target(UltimusPlanner.SHOP, keeper.Object.m_location.X, keeper.Object.m_location.Y,
                "filling potions at the potion shop", GlobalId: keeper.Object.m_globalID.Full, Key: "potionshop|" + keeper.Object.m_globalID.Full);
        }

        var areas = HealZones("shop|" + leader.Zone, leader.Zone, name => name.Contains("PotionShopkeeper", StringComparison.Ordinal));
        if (areas?.FirstOrDefault(a => a.Hops > 0) is not { Zone: not null } best) {
            return null;
        }

        hops = best.Hops;

        return best.ViaHub ? HubButton(leader, best.Zone, "to fill potions at the potion shop")
            : UltimusPlanner.Travel(leader, best.Zone, "to fill potions at the potion shop", "potionshop|" + best.Zone);
    }

    /// <summary>Whether at this share of health he goes looking for wisps or potions (Quest.HuntHealBelow, 25%).</summary>
    // The step's fight is against a boss (its creature is marked a boss on the area's map).
    private static bool BossNext(UltimusMember.Status leader, UltimusPlanner.Target target) {
        if (target?.Kind != UltimusPlanner.FIGHT || leader.ZoneActor is not { } zone) {
            return false;
        }

        try {
            return MinimapIndex.In(zone).Any(m => m.Kind == MinimapIndex.BOSS
                && (target.GlobalId != 0 ? m.Object.m_globalID.Full == target.GlobalId : target.Template != 0 && m.Template == target.Template));
        }
        catch {
            return false;
        }
    }

    internal static bool HuntsAt(double share) => share < UltimusPlaybook.Value("Quest.HuntHealBelow");

    /// <summary>
    /// A heal or potion trip's way on: a door or the Spiral Door is clicked once he is by it, an exit walked into, as on the
    /// story's own way; anything else is walked to. A trip only walked to its door before, so he stood by Wolfminster Abbey's
    /// Spiral Door for 40 minutes and 7 stuck alarms on the way to Wizard City's potion shop, never pressing it (his log,
    /// 2026-11-15, v0.10.873).
    /// </summary>
    private void GoBy(UltimusMember.Status leader, UltimusPlanner.Target target) {
        var distance = UltimusPlanner.Far(leader.X, leader.Y, target.X, target.Y);
        // In the game's range (it offers the click) counts as there, as on the story's way.
        var there = distance <= 140 || (distance <= 300 && target.GlobalId != 0 && leader.Options.ContainsKey(target.GlobalId));
        switch (target.Kind) {
            case UltimusPlanner.SPIRAL when there:
                if (CanClick(target.Key + "|0")) {
                    Clicked(target.Key + "|0");
                    Note(leader.Role, $"{leader.Name} uses the Spiral Door to {UltimusText.Zone(target.To)}.");
                    _actors[0].Tell(new UltimusMember.WorldTeleport(target.GlobalId, target.To));
                    _leaderLastTarget = target;
                }

                return;
            case UltimusPlanner.DOOR when there:
                if (leader.Options.ContainsKey(target.GlobalId)) {
                    _doorWait = null;
                    ClickOnce(0, target, ["Interact"], "opens the door " + target.What);
                }
                else {
                    DoorWithoutOptions(leader, target);
                }

                return;
            case UltimusPlanner.EXIT when distance <= 25:
                IntoExit(leader, target);

                return;
        }

        WalkTo(0, target);
    }

    /// <summary>A player's "go get potions" he agreed to: off to the nearest potion shop until his potions are full.</summary>
    private bool PotionRun(UltimusMember.Status leader) {
        if (DateTime.UtcNow >= _potionRunUntil || leader.Wizard?.GameStats is not { } stats || CombatDuelComponent.IsInBattle(leader.GlobalId)) {
            return false;
        }

        if (stats.m_potionCharge >= stats.m_potionMax) {
            _potionRunUntil = DateTime.MinValue;
            _potionFar = false;
            Note("Ultimus", $"{leader.Name} has full potions again{(_potionAsked ? ", as asked" : "")}.");
            return false;
        }

        if ((PotionShopTarget(leader, out var near) is { } nearShop && (!_potionFar || near <= 1) ? nearShop : _potionFar ? FarPotionShop(leader) : null)
            is not { } shop) {
            return false;
        }

        _doing = _potionAsked ? "getting potions, as a player asked"
            : _potionPrepFor == HEAL_TRIP ? "getting potions in Wizard City to heal up" : "filling potions before a dungeon";
        if (shop.Key?.StartsWith(HUB_KEY, StringComparison.Ordinal) == true) {
            PressHubButton(leader, shop.What);
        }
        else if (shop.Kind == UltimusPlanner.SHOP && UltimusPlanner.Far(leader.X, leader.Y, shop.X, shop.Y) < SHOP_REACH) {
            StopWalking(0);
            if (CanClick("potion|buy")) {
                Clicked("potion|buy");
                _actors[0].Tell(new UltimusMember.Interact(shop.GlobalId, "PotionShopService", 0, "the potion shop"));
                _actors[0].Tell(PotionsToBuy(leader));
                HoldRecall(6);
            }
        }
        else {
            GoBy(leader, shop);
        }

        return true;
    }

    /// <summary>
    /// A player asked him to get potions: what he says back, and whether he goes (true) — only when he can really do it.
    /// </summary>
    private (string Line, bool Doing) AskedForPotions(UltimusMember.Status me) {
        if (me.Wizard?.GameStats is not { } stats) {
            return ("Can't right now, sorry!", false);
        }

        if (stats.m_potionMax < 1) {
            return ("I don't have any potion bottles yet, so I can't.", false);
        }

        if (stats.m_potionCharge >= stats.m_potionMax) {
            return ($"My potions are already full ({stats.m_potionCharge} of {stats.m_potionMax})!", false);
        }

        if (stats.m_currentGold < PotionService.PotionCostPerBottle(Math.Max(1, stats.Level))) {
            return ("I don't have the gold for potions right now.", false);
        }

        if (PotionShopTarget(me, out var hops) is null) {
            return ("I don't know a potion shop I can reach from here yet, sorry.", false);
        }

        _potionRunUntil = DateTime.UtcNow.AddMinutes(10);
        _potionAsked = true;
        Think("A player asked me to get potions. I can, so I go now: the nearest potion shop" + (hops > 0 ? $", {hops} area(s) away." : ", right here."), "potionrun");

        return (hops > 0 ? $"Good idea, heading to the potion shop now ({hops} area{(hops == 1 ? "" : "s")} away)!" : "Good idea, getting potions right here!", true);
    }

    // Kept per seat (Ultimus and each TCO7 member has its own; UltimusSeat).
    private static readonly SeatLocal<string> s_farPotionZoneSeat = new();
    private static string s_farPotionZone { get => s_farPotionZoneSeat.Value; set => s_farPotionZoneSeat.Value = value; }
    // Kept per seat (Ultimus and each TCO7 member has its own; UltimusSeat).
    private static readonly SeatLocal<bool> s_farPotionLookedSeat = new();
    private static bool s_farPotionLooked { get => s_farPotionLookedSeat.Value; set => s_farPotionLookedSeat.Value = value; }

    /// <summary>
    /// The potion shop in Wizard City, for when the world he is in has none he can reach and no wisps can be found: he
    /// marks his spot, goes there (the Commons button to this world's hub, then the Spiral Door), fills his potions and
    /// Recalls back. Null when he has no bottles or gold for potions, or no way is known.
    /// </summary>
    private UltimusPlanner.Target FarPotionShop(UltimusMember.Status leader) {
        var stats = leader.Wizard?.GameStats;
        // Full potions: a trip to fill them gives nothing.
        if (stats is null || stats.m_potionMax < 1 || stats.m_potionCharge >= stats.m_potionMax
            || stats.m_currentGold < PotionService.PotionCostPerBottle(Math.Max(1, stats.Level))) {
            return null;
        }

        if (!s_farPotionLooked) {
            s_farPotionLooked = true;
            Task.Run(() => s_farPotionZone = NearestZonesWith("WizardCity/WC_Hub", n => n.Contains("PotionShopkeeper", StringComparison.Ordinal))
                .Select(z => z.Zone).FirstOrDefault());
        }

        if (s_farPotionZone is not { } zone) {
            return null;
        }

        var why = "to fill potions at the potion shop in Wizard City";
        // Already in Wizard City on the way (The World Tree, Ravenwood, the Commons): on to the shop, no new mark. It gave
        // nothing here before, so at The World Tree his story sent him back through the Spiral Door to Wolfminster Abbey and
        // the trip there sent him to The World Tree again, 20 times in 3 minutes (his log, 2026-11-16 17:17).
        if (leader.Zone?.StartsWith("WizardCity/", StringComparison.OrdinalIgnoreCase) == true) {
            return OverlayQuestTracker.SameZone(zone, leader.Zone) ? null : UltimusPlanner.Travel(leader, zone, why, "potionshop|" + zone);
        }

        if (_markedZone is null && leader.Wizard?.ZoneIsInstance != true && (stats.m_currentMana >= 10)) {
            _markedZone = leader.Zone;
            _markLeft = false;
            _markedAt = DateTime.UtcNow;
            _actors[0].Tell(new UltimusMember.MarkSpot());
            Note("Ultimus", $"{leader.Name} found no wisps and no potion shop in this world: marks his spot and goes to Wizard City's potion shop.");
            Announce(SAY_TRIP, "Heading to Wizard City for potions, back soon!");
            Think("I'm too hurt to fight, there are no wisps I can get safely and this world has no potion shop I can reach. So I mark " +
                  "my spot, go to the potion shop in Wizard City, fill my potions and Recall back. Waiting gets me nowhere.", "farpotion|" + leader.Zone);
        }

        // The trip is on until his potions are full: no Recall before that (his log, 2026-11-16: the first hop from
        // Regent's Square to the Museum's Regent's Square read as "left the marked area", he recalled back at once and
        // marked and recalled again 7 times a minute).
        _farPotionTripUntil = DateTime.UtcNow.AddMinutes(15);
        return UltimusPlanner.Travel(leader, zone, why, "potionshop|" + zone) ?? HubButton(leader, zone, why);
    }

    private DateTime _farPotionTripUntil = DateTime.MinValue;

    // On the far potion trip, his potions not yet full: the Recall back waits.
    private bool OnFarPotionTrip(UltimusMember.Status leader) {
        if (DateTime.UtcNow >= _farPotionTripUntil) {
            return false;
        }

        var stats = leader.Wizard?.GameStats;
        if (stats is null || stats.m_potionCharge >= stats.m_potionMax) {
            _farPotionTripUntil = DateTime.MinValue;
            return false;
        }

        return true;
    }

    private const string HUB_KEY = "hubbutton|";
    private DateTime _hubPressedAt = DateTime.MinValue;

    /// <summary>
    /// The Commons button goes to the hub of the world he is in: pressed in that hub it only moves him to its arrival spot,
    /// so it is no way on from there. Idunn in Jade Palace pressed it 6 times in 90 seconds toward Catmandu's wisps, each
    /// time landing at (0, 0) of Jade Palace again (her log, 2026-11-22 01:35-01:37, "For the Emperor!").
    /// </summary>
    private static bool ButtonLandsHere(UltimusMember.Status leader) {
        if (string.IsNullOrEmpty(leader.Zone)) {
            return false;
        }

        ZoneService.ResolveWorldHub(leader.Zone, out var hub, out _);

        return !string.IsNullOrEmpty(hub) && OverlayQuestTracker.SameZone(hub, leader.Zone);
    }

    // The Commons button press toward <paramref name="zone"/> (its hub first): a target at his own feet, pressed in HealFirst.
    private static UltimusPlanner.Target HubButton(UltimusMember.Status leader, string zone, string why) =>
        new(UltimusPlanner.SPOT, leader.X, leader.Y, $"pressing the Commons button, then on {why} in {UltimusText.Zone(zone)}", Key: HUB_KEY + zone);

    /// <summary>
    /// Presses the game's Commons button (to this world's hub) after marking his spot, so Recall brings him back after
    /// the trip, as a player does. Only out of instances, out of battle, and from level 2 (the game locks it before).
    /// False when he can't press it now.
    /// </summary>
    // When he last stepped out of a dungeon to heal before a rival: once in 30 minutes, so a recall that brought him back
    // still hurt (it was running out) does not send him out again and again.
    private DateTime _rivalStepOutAt = DateTime.MinValue;

    /// <summary>
    /// Out of the dungeon by the Commons button to heal before a rival, with the copy held by Dungeon Recall and marked as
    /// the one to go back to. True while that runs.
    /// </summary>
    private bool StepOutForRival(UltimusMember.Status leader, double share) {
        var now = DateTime.UtcNow;
        if (now - _rivalStepOutAt < TimeSpan.FromMinutes(30)) {
            return now - _rivalStepOutAt < TimeSpan.FromSeconds(30);
        }

        if (!World.DungeonRecall.Enabled || _partyMate != 0 || leader.Wizard is not { } wizard || string.IsNullOrEmpty(leader.Zone)
            || CombatDuelComponent.IsInBattle(leader.GlobalId) || (wizard.MagicSchoolBehavior?.Level ?? 1) < 2
            || now - _hubPressedAt < TimeSpan.FromSeconds(20)) {
            return false;
        }

        _rivalStepOutAt = now;
        _hubPressedAt = now;
        _buttonFromZone = leader.Zone;
        _fellIn = (leader.Zone, now);
        _fellToRival = true;
        _comebackTries = 0;
        StopWalking(0);
        Note("Ultimus", $"{leader.Name} steps out of {UltimusText.Zone(leader.Zone)} by the Commons button at {share:P0} health to heal before " +
                        "a fight that has beaten him, and comes back to the same copy by Dungeon Recall.", UltimusLink.NOTABLE);
        Think($"I'm at {share:P0} health and what comes next in {UltimusText.Zone(leader.Zone)} is a boss or has beaten me before. Nothing in here heals me, " +
              "so I step out, heal up, and my Dungeon Recall brings me back to this same copy, as a player does.", "rival-stepout|" + leader.Zone);
        Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(1.5), _actors[0], new UltimusMember.PressCommons(), Self);

        return true;
    }

    private bool PressHubButton(UltimusMember.Status leader, string why) {
        if (leader.Wizard is not { } wizard || wizard.ZoneIsInstance || CombatDuelComponent.IsInBattle(leader.GlobalId)
            || (wizard.MagicSchoolBehavior?.Level ?? 1) < 2) {
            return false;
        }

        if (DateTime.UtcNow - _hubPressedAt < TimeSpan.FromSeconds(20)) {
            return true;
        }

        StopWalking(0);
        if (_markedZone is null && (wizard.GameStats?.m_currentMana ?? 0) >= 10) {
            _markedZone = leader.Zone;
            _markLeft = false;
            _markedAt = DateTime.UtcNow;
            _actors[0].Tell(new UltimusMember.MarkSpot());
        }

        _hubPressedAt = DateTime.UtcNow;
        _buttonFromZone = leader.Zone;
        Note("Ultimus", $"{leader.Name} presses the Commons button ({why}); his spot is marked to Recall back after.");
        Announce(SAY_TRIP, $"Popping out {UltimusText.Short(why, 70)}, back soon!");
        Think($"The Commons button is quicker than walking: I mark my spot, press it, go {why}, then Recall back.", "hub|" + leader.Zone);
        Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromSeconds(1.5), _actors[0], new UltimusMember.PressCommons(), Self);

        return true;
    }

    // How far from a hub an area still counts as one of the hub areas (the hub and the areas next to it).
    private const int HUB_AREA_HOPS = 1;

    /// <summary>
    /// Wisps in the hub areas (a world's hub and the areas next to it), for when he can't buy potions: this world's hub
    /// first, then Wizard City's. Never a dungeon (NearestZonesWith). Null when none is known yet, or every one was
    /// searched a little while ago.
    /// </summary>
    private UltimusPlanner.Target HubWisps(UltimusMember.Status leader, bool health, bool mana) {
        if (string.IsNullOrEmpty(leader.Zone)) {
            return null;
        }

        ZoneService.ResolveWorldHub(leader.Zone, out var hub, out _);
        var hubs = new List<string>();
        if (!string.IsNullOrEmpty(hub)) {
            hubs.Add(hub);
        }

        hubs.Add("WizardCity/WC_Hub");
        foreach (var from in hubs) {
            var areas = HealZones("hub" + WispKey(from, health, mana), from, name => name.Contains("Wisp", StringComparison.OrdinalIgnoreCase)
                && (health && name.Contains("Health", StringComparison.OrdinalIgnoreCase) || mana && name.Contains("Mana", StringComparison.OrdinalIgnoreCase)));
            foreach (var (zone, away, _) in areas ?? []) {
                if (away > HUB_AREA_HOPS || OverlayQuestTracker.SameZone(zone, leader.Zone)
                    || _wispsTaken.TryGetValue(zone, out var until) && DateTime.UtcNow < until) {
                    continue;
                }

                var why = $"to pick up {(health ? "health" : "mana")} wisps in the hub areas (no gold for potions)";
                Think($"I can't buy potions (no gold or no bottles) and found no wisps nearby, so I search the hub areas for wisps: " +
                      $"{UltimusText.Zone(zone)}.", "hubwisp|" + zone);

                if (UltimusPlanner.Travel(leader, zone, why, "wispzone|" + zone) is { } walk) {
                    return walk;
                }

                if (!ButtonLandsHere(leader)) {
                    return HubButton(leader, zone, why);
                }
            }
        }

        return null;
    }

    private static string WispKey(string zone, bool health, bool mana) => $"wisp|{(health ? "h" : "")}{(mana ? "m" : "")}|{zone}";

    // The nearest other area of this world (on the story's ways) whose file places the wisps it needs, skipping areas
    // whose wisps were all taken a little while ago. Hops: areas away.
    private UltimusPlanner.Target WispAreaTarget(UltimusMember.Status leader, bool health, bool mana, out int hops) {
        hops = int.MaxValue;
        var areas = HealZones(WispKey(leader.Zone, health, mana), leader.Zone, name => name.Contains("Wisp", StringComparison.OrdinalIgnoreCase)
            && (health && name.Contains("Health", StringComparison.OrdinalIgnoreCase) || mana && name.Contains("Mana", StringComparison.OrdinalIgnoreCase)));
        if (areas is null) {
            return null;
        }

        foreach (var (zone, away, viaHub) in areas) {
            if (away == 0 || _wispsTaken.TryGetValue(zone, out var until) && DateTime.UtcNow < until) {
                continue;
            }

            var why = $"to pick up {(health ? "health" : "mana")} wisps";
            var go = viaHub && !ButtonLandsHere(leader) ? HubButton(leader, zone, why) : UltimusPlanner.Travel(leader, zone, why, "wispzone|" + zone);
            if (go is not null) {
                hops = away;
                return go;
            }
        }

        return null;
    }

    // The areas of this world that hold an object named like <paramref name="has"/>, fewest areas away first (0 = this
    // area). Read once per area in the background; null until then.
    private static List<(string Zone, int Hops, bool ViaHub)> HealZones(string key, string from, Func<string, bool> has) {
        if (string.IsNullOrEmpty(from)) {
            return null;
        }

        if (s_healZones.TryGetValue(key, out var found)) {
            return found;
        }

        if (s_healZones.TryAdd(key, null)) {
            Task.Run(() => s_healZones[key] = NearestZonesWith(from, has));
        }

        return null;
    }

    private static List<(string Zone, int Hops, bool ViaHub)> NearestZonesWith(string from, Func<string, bool> has) {
        var list = new List<(string Zone, int Hops, bool ViaHub)>();
        try {
            var world = from.Split('/')[0];
            // The Commons button (allowed): one press to this world's hub, then on from there.
            ZoneService.ResolveWorldHub(from, out var hub, out _);
            var hubHere = string.IsNullOrEmpty(hub) || OverlayQuestTracker.SameZone(hub, from);
            var candidates = SpiralDB.GetAllZoneData().Select(z => z?.ZoneName)
                .Where(z => !string.IsNullOrEmpty(z) && z.StartsWith(world + "/", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var zone in candidates) {
                // Placed objects, and what the area's spawners put on its paths: Krokotopia's wisps all come on paths, so
                // without these he found no wisps in the whole world and stood waiting at 18% health.
                var info = QuestStepSpots.Zone(zone);
                bool Has(ulong template) => CoreObjectFactory.GetCoreTemplate(template) is GameObjectTemplate t && !t.m_objectName.IsEmpty
                                            && has(t.m_objectName.ToString());
                if (!info.Objects.Any(o => Has(o.Template)) && !info.Spawned.Any(Has)) {
                    continue;
                }

                if (OverlayQuestTracker.SameZone(zone, from)) {
                    list.Add((zone, 0, false));
                    continue;
                }

                // Never a dungeon for a heal: going in starts its own quest and floors, holds him there (he never walks
                // out of a dungeon) and takes the place of the copy his Dungeon Recall held. His log, 2026-11-16 07:01: at
                // 2% health after falling in Big Ben he went into Counterweight East for its health wisps, its quest
                // "Metal Madness" started, and he stayed in there for three hours instead of going back to Big Ben.
                if (OverlayQuestRoute.IsDungeon(zone)) {
                    continue;
                }

                // The story's own ways only (stays in bounds: no side areas just for a heal).
                var hops = OverlayQuestRoute.Way(from, zone, false, storyOnly: true).Count;
                var viaHub = hubHere ? 0
                    : OverlayQuestTracker.SameZone(hub, zone) ? 1
                    : OverlayQuestRoute.Way(hub, zone, false, storyOnly: true).Count is > 0 and var fromHub ? 1 + fromHub : 0;
                // The button only when it saves at least two areas of walking.
                if (viaHub > 0 && (hops <= 0 || viaHub + 2 <= hops)) {
                    list.Add((zone, viaHub, true));
                }
                else if (hops > 0) {
                    list.Add((zone, hops, false));
                }
            }
        }
        catch (Exception) {
            // Nothing found is fine: he falls back to waiting.
        }

        return list.OrderBy(a => a.Hops).ToList();
    }


    /// <summary>
    /// What he buys at the potion shop: "Fill All" when his gold covers every missing potion, else one at a time as many as
    /// he can pay for. The shop turns down a Fill All he can't pay for in full, and nothing is bought. Kurrent, The Commons,
    /// 2026-11-20 21:53-21:58: 4 potions missing at 390 each, 1115 gold, "can't afford 4 potion(s)" every 12 seconds and
    /// flagged stuck 37 times at the shop's counter (Tulkar the same at 02:15).
    /// </summary>
    private static UltimusMember.BuyPotions PotionsToBuy(UltimusMember.Status leader) {
        if (leader.Wizard?.GameStats is not { } stats) {
            return new UltimusMember.BuyPotions();
        }

        var missing = (int) Math.Ceiling(stats.m_potionMax - stats.m_potionCharge);
        var each = PotionService.PotionCostPerBottle(Math.Max(1, stats.Level));
        if (missing <= 0 || each <= 0 || stats.m_currentGold >= (long) each * missing) {
            return new UltimusMember.BuyPotions();
        }

        return new UltimusMember.BuyPotions(Math.Max(1, (int) (stats.m_currentGold / each)));
    }
}
