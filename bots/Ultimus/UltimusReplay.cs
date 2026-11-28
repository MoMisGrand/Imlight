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
using Imlight.CoreLib.Game.BotShared;
using Imlight.CoreLib.Game.Tools;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// The replay pack (approved 2026-11-14): every bug in a screenshot, as a check of the decision behind it, run by
/// Ultimus's self-test after each update. A failing check is written up pink and listed in replay-pack.txt, so a fixed
/// bug that comes back is seen at once. Add a line here for each new screenshot bug.
/// </summary>
internal static class UltimusReplay {

    private sealed record Case(string Bug, Func<string> Check);

    private static readonly Case[] s_cases = [
        new("Waited to heal at 875 of 1,099 health (2026-11-14)", () =>
            UltimusDirectorActor.HealChoice(onlyPrep: true, potion: false, wispHere: false, shopHops: 3, wispHops: 2) == "go-on" ? null : "he would still stop to heal"),
        new("Stood waiting to heal with wisps a few areas away (2026-11-14)", () =>
            UltimusDirectorActor.HealChoice(false, false, false, shopHops: -1, wispHops: 2) == "wisp-area" ? null : "he would not go for the wisps"),
        new("Potions closer than wisps: he buys bottles (2026-11-14)", () =>
            UltimusDirectorActor.HealChoice(false, false, false, shopHops: 1, wispHops: 3) == "shop" ? null : "he would not go to the closer shop"),
        new("Wisps and shop the same distance: free wisps first (2026-11-14)", () =>
            UltimusDirectorActor.HealChoice(false, false, false, shopHops: 2, wispHops: 2) == "wisp-area" ? null : "he would pay instead of free wisps"),
        new("Waited for wisps at 63% health (2026-11-14 \"oh boy\")", () =>
            !UltimusDirectorActor.HuntsAt(0.63) && UltimusDirectorActor.HuntsAt(0.2) ? null : "he would still hunt or wait above 25%"),
        new("Farmed Desert Golems for XP instead of questing (2026-11-14)", () =>
            UltimusPlaybook.Value("Push.SeekFights") < 0.5 && UltimusMission.HardLimit("Push.SeekFights") ? null : "seeking fights for XP is on or tunable"),
        new("Menu Chat \"Hi\" answered \"Hello?\" (2026-11-14)", () =>
            Enumerable.Range(0, 20).Select(i => MenuChatBook.Exact(new Random(i), "Hello", "Hi", "Hey", "Greetings")).Any(p => p?.Text.TrimEnd().EndsWith('?') == true)
                ? "a puzzled \"Hello?\" can still be picked" : null),
        new("\"Follow me\" answered \"Sorry, I am hatching with someone else\" (2026-11-14)", () =>
            Enumerable.Range(0, 20).Select(i => MenuChatBook.Exact(new Random(i), "No thanks", "No, thank you", "Sorry", "Not now", "No"))
                .Any(p => p is not null && (MenuChatBook.Says(p.Text, "hatching") || MenuChatBook.Says(p.Text, "busy"))) ? "an untrue Menu Chat line can still be picked" : null),
        new("Ironworks <-> Nail's Hideout 221 times in an hour: two rules took turns (2026-11-15)", () => {
            var t = DateTime.UtcNow.AddMinutes(-2);
            UltimusDirectorActor.GoalPick P(int s, string id, string src) => new(t.AddSeconds(s * 11), id, src, "", "", "", id);
            var loop = new[] { P(0, "q|Gate Crashers|g1", "dungeon-first"), P(1, "q|Internal Investigation|g2", "story"), P(2, "q|Gate Crashers|g1", "dungeon-first"),
                               P(3, "q|Internal Investigation|g2", "story"), P(4, "q|Gate Crashers|g1", "dungeon-first") };
            if (UltimusDirectorActor.FlipFlopIn(loop, DateTime.UtcNow, DateTime.MinValue, TimeSpan.FromMinutes(10), 4) is not var (a, b, _)) {
                return "the flip-flop would not be seen";
            }

            return UltimusDirectorActor.Winner(a, b).Win.Source == "dungeon-first" ? null : "he would hold to the story step, not the dungeon's quest that opens the way";
        }),
        new("Real progress between turns is not a flip-flop (2026-11-15)", () => {
            var t = DateTime.UtcNow.AddMinutes(-2);
            UltimusDirectorActor.GoalPick P(int s, string id) => new(t.AddSeconds(s * 11), id, "story", "", "", "", id);
            var picks = new[] { P(0, "a"), P(1, "b"), P(2, "a"), P(3, "b"), P(4, "a") };
            return UltimusDirectorActor.FlipFlopIn(picks, DateTime.UtcNow, t.AddSeconds(25), TimeSpan.FromMinutes(10), 4) is null
                ? null : "turns before his last step done would still count";
        }),
        new("Three different goals in a row are not a flip-flop (2026-11-15)", () => {
            var t = DateTime.UtcNow.AddMinutes(-2);
            UltimusDirectorActor.GoalPick P(int s, string id) => new(t.AddSeconds(s * 11), id, "story", "", "", "", id);
            var picks = new[] { P(0, "a"), P(1, "b"), P(2, "c"), P(3, "a"), P(4, "b") };
            return UltimusDirectorActor.FlipFlopIn(picks, DateTime.UtcNow, DateTime.MinValue, TimeSpan.FromMinutes(10), 4) is null
                ? null : "an ordinary run of steps would be taken for a flip-flop";
        }),
        new("A side trip never wins over a quest step in a flip-flop (2026-11-15)", () => {
            var t = DateTime.UtcNow;
            var side = new UltimusDirectorActor.GoalPick(t, "k|shop", "shopping", "", "", "", "shop");
            var step = new UltimusDirectorActor.GoalPick(t.AddSeconds(5), "q|Q|g", "story", "", "Q", "g", "step");
            return UltimusDirectorActor.Winner(side, step).Win.Source == "story" ? null : "he would hold to the shopping trip";
        }),
        new("A door leg and its step are one goal (2026-11-15)", () =>
            UltimusDirectorActor.GoalId(new UltimusPlanner.Target(UltimusPlanner.DOOR, 0, 0, "", Key: "Q|g|door|MB/x"))
            == UltimusDirectorActor.GoalId(new UltimusPlanner.Target(UltimusPlanner.EXIT, 0, 0, "", Key: "Q|g|exit|MB/y")) ? null : "each door on the way would look like a new goal"),
        new("The same line twice a second for minutes (2026-11-15, potion trip)", () => {
            var line = "replay check " + Guid.NewGuid();
            var said = Enumerable.Range(0, 9).Select(_ => UltimusLink.Repeats("check", line)).ToList();
            return said.Take(6).All(s => s.Count == 1 && s[0] == line) && said[6].Count == 1 && said[6][0].Contains("REPEAT", StringComparison.Ordinal)
                   && said.Skip(7).All(s => s.Count == 0) ? null : "a repeated line would still flood the log";
        }),
        new("A dropped ring trip came back by its next leg four times (2026-11-15)", () =>
            UltimusDirectorActor.TripPurpose("to Scotland Yard Roof (shopping for Ultimus's Ring of the Black Mantle)")
            == UltimusDirectorActor.TripPurpose("to Jack Russell Jewelers (shopping for Ultimus's Ring of the Black Mantle)")
            && UltimusDirectorActor.TripPurpose("to Regent's Square").Length == 0 ? null : "each leg of a trip still looks like a new trip"),
        new("\"Out of Control\" named The Ironworks; Ms. Marphely stands only in Chelsea Court: half an hour lost (2026-11-15)", () => {
            var (zone, _) = UltimusAtlas.RealZone("Marleybone/MB_Station/MB_Ironworks", "Ms. Marphely", ["Marleybone/MB_ChelseaCourt"]);
            var (same, _) = UltimusAtlas.RealZone("Marleybone/MB_Station/MB_Ironworks", "Baxter", ["Marleybone/MB_Station/MB_Ironworks", "Marleybone/MB_Hub"]);
            var (several, _) = UltimusAtlas.RealZone("Marleybone/MB_Station/MB_Ironworks", "Baxter", ["Marleybone/MB_A", "Marleybone/MB_B"]);
            var (unread, _) = UltimusAtlas.RealZone("Marleybone/MB_Interiors/MB_Shop", "Ms. Marphely", ["Marleybone/MB_ChelseaCourt"], stepZoneRead: false);
            return zone == "Marleybone/MB_ChelseaCourt" && same.Length == 0 && several.Length == 0 && unread.Length == 0
                ? null : "the Atlas would not send him where the person really stands, or would move a step on a guess";
        }),
        new("Hand-set battle rules needed tuning each update (2026-11-15): he plays the style his own results say wins", () => {
            UltimusFightStyles.Score S(int fights, int wins, int rounds, double lost) => new() { Fights = fights, Wins = wins, Rounds = rounds, HealthLost = lost };
            var hitWins = new Dictionary<string, UltimusFightStyles.Score> { [UltimusFightStyles.BUILD_UP] = S(10, 6, 50, 4), [UltimusFightStyles.HIT_NOW] = S(8, 8, 24, 1.6) };
            var tooFew = new Dictionary<string, UltimusFightStyles.Score> { [UltimusFightStyles.BUILD_UP] = S(10, 6, 50, 4), [UltimusFightStyles.HIT_NOW] = S(3, 3, 6, 0.3) };
            var even = new Dictionary<string, UltimusFightStyles.Score> { [UltimusFightStyles.BUILD_UP] = S(10, 10, 40, 2), [UltimusFightStyles.HIT_NOW] = S(10, 10, 40, 2) };
            if (UltimusFightStyles.Best(hitWins) != UltimusFightStyles.HIT_NOW) {
                return "a style that clearly wins more is not picked";
            }

            if (UltimusFightStyles.Best(tooFew) is not null || UltimusFightStyles.Best(even) is not null) {
                return "a style is picked from too few fights or with no real difference";
            }

            // Stacking is weighed like the others once it has its fights, and a style with no rival that has enough fights
            // is not called best.
            var stackWins = new Dictionary<string, UltimusFightStyles.Score> {
                [UltimusFightStyles.BUILD_UP] = S(30, 1, 300, 28), [UltimusFightStyles.STACK_UP] = S(6, 3, 48, 4),
            };
            var stackOnly = new Dictionary<string, UltimusFightStyles.Score> { [UltimusFightStyles.STACK_UP] = S(9, 2, 70, 7) };
            if (UltimusFightStyles.Best(stackWins) != UltimusFightStyles.STACK_UP || UltimusFightStyles.Best(stackOnly) is not null) {
                return "\"stack up\" is not weighed against the other styles";
            }

            return UltimusFightStyles.KindOf(1, 300, 1000) == "1 enemy, weaker" && UltimusFightStyles.KindOf(4, 5000, 1000) == "3+ enemies, stronger"
                ? null : "fight kinds are sorted wrong";
        }),
        new("Self-test said 8 of 8 passed while he looped for an hour (2026-11-15): lost time has a cause", () => {
            UltimusDirectorActor.CauseFacts F(bool hold = false, bool unstuck = false, double still = 0, double noProgress = 0, bool battle = false) =>
                new(battle, false, false, unstuck, hold, false, false, false, false, still, noProgress);
            var walkingInCircles = UltimusDirectorActor.CauseOf(F(noProgress: 45));
            var holding = UltimusDirectorActor.CauseOf(F(hold: true, noProgress: 45));
            var questing = UltimusDirectorActor.CauseOf(F(noProgress: 2));
            var fight = UltimusDirectorActor.CauseOf(F(battle: true, unstuck: true));
            if (!UltimusDirectorActor.IsLost(walkingInCircles) || !UltimusDirectorActor.IsLost(holding) || UltimusDirectorActor.IsLost(questing) || UltimusDirectorActor.IsLost(fight)) {
                return "an hour of looping would still count as questing";
            }

            var day = new UltimusDirectorActor.CauseDay { Seconds = { [walkingInCircles] = 3600, [questing] = 600 } };
            var report = UltimusDirectorActor.CauseReport(new() { ["2026-11-15"] = day }, DateTime.Now);
            return report.Contains("lost 1.0 h", StringComparison.Ordinal) && report.Contains(walkingInCircles, StringComparison.Ordinal) ? null : "the report does not name the lost hour";
        }),
        new("Bazaar trip and Watson's step took turns every half second for an hour (2026-11-15)", () => {
            var now = DateTime.UtcNow;
            return UltimusDirectorActor.KeepsBazaarTrip(atBazaar: false, inInstance: false, now, now.AddMinutes(10))
                   && !UltimusDirectorActor.KeepsBazaarTrip(atBazaar: true, inInstance: false, now, now.AddMinutes(10))
                   && !UltimusDirectorActor.KeepsBazaarTrip(atBazaar: false, inInstance: false, now, now.AddMinutes(-1))
                ? null : "between looks he would drop the way to the Bazaar again, or keep it after arriving or after its time";
        }),
        new("Freya stood on a Skeletal Pirate for two hours and no battle started (2026-11-15)", () => {
            var ghost = (ulong) Random.Shared.NextInt64(1L << 40, 1L << 50);
            var other = ghost + 1;
            DudCreatures.Mark(ghost);
            return DudCreatures.IsDud(ghost) && !DudCreatures.Fightable(ghost) && DudCreatures.Fightable(other) && !DudCreatures.IsDud(0)
                ? null : "a creature that starts no battle would still be picked, or others would be skipped too";
        }),
        new("Paused by the watchdog at 9:26 and still paused after the 1:16 PM update that fixed it (2026-11-15)", () =>
            WatchdogPause.FromOtherBuild("Watchdog: Stopped at 2026-11-15 09:26: no step done.", "1.0 now")
            && WatchdogPause.FromOtherBuild("Watchdog: Stopped.\nBuild: 1.0 then", "1.0 now")
            && !WatchdogPause.FromOtherBuild("Watchdog: Stopped.\nBuild: 1.0 now", "1.0 now")
            && !WatchdogPause.FromOtherBuild("Pause and explain", "1.0 now")
            // A stop written while the stamp could not be read (bots loaded from memory) is lifted by the next build.
            && WatchdogPause.FromOtherBuild("Watchdog: Stopped.\nBuild: unknown", "1.0 abc")
            && !WatchdogPause.Stamp().EndsWith("unknown", StringComparison.Ordinal)
                ? null : "an old watchdog pause would not lift after an update, or a pause by hand would"),
        new("Spiral Door to The Commons landed in The World Tree; he backed out, then tried the door to his own world 3 times (2026-11-15)", () =>
            OverlayQuestRoute.Landing("WizardCity/WC_Hub") == "WizardCity/WC_Ravenwood_Teleporter"
            && OverlayQuestRoute.SameWorld("WizardCity/WC_Ravenwood_Teleporter", "WizardCity/WC_Hub")
            && !OverlayQuestRoute.SameWorld("Marleybone/MB_Z01_RegentsSquare", "WizardCity/WC_Hub")
            && OverlayQuestRoute.NoteSpiralLanding("Marleybone/MB_Z01_RegentsSquare", "ReplayCheckWorld/Landing", "ReplayCheckWorld/Hub")
            && OverlayQuestRoute.Landing("ReplayCheckWorld/Hub") == "ReplayCheckWorld/Landing"
            && !OverlayQuestRoute.NoteSpiralLanding("ReplayCheckWorld/Landing", "ReplayCheckWorld/Other", "ReplayCheckWorld/Hub")
                ? null : "the Spiral Door would still be planned to its own world, or to a world's main area instead of where its door stands"),
        new("At level 26 he dug for Tough and Giant (level 52 cards) and threw away Balanceblade for them (2026-11-17)", () =>
            !BotEnchants.Playable(new Imcodec.ObjectProperty.TypeCache.SpellTemplate { m_levelRestriction = 52 }, 26)
            && BotEnchants.Playable(new Imcodec.ObjectProperty.TypeCache.SpellTemplate { m_levelRestriction = 0 }, 26)
            && BotEnchants.Playable(new Imcodec.ObjectProperty.TypeCache.SpellTemplate { m_levelRestriction = 52 }, 52)
                ? null : "an enchantment card above his level would still count as one he can play"),
        new("He saved his pips for Celestial Intervention (an Ice pip card) round after round and never cast it (2026-11-22)", () =>
            BotShared.BotPips.OutOfReach(new Imcodec.ObjectProperty.TypeCache.SpellRank { m_spellRank = 2, m_icePips = 1 }, 38)
            && !BotShared.BotPips.OutOfReach(new Imcodec.ObjectProperty.TypeCache.SpellRank { m_spellRank = 4 }, 38)
            && (!Combat.Archmastery.FromLevel
                || !BotShared.BotPips.OutOfReach(new Imcodec.ObjectProperty.TypeCache.SpellRank { m_spellRank = 2, m_icePips = 1 }, 50))
                ? null : "a school pip card would still count as castable with no Power Orb, or as out of reach once the orb can be turned to its school"),
        new("Cleanse Charm sat in his hand fight after fight and was never cast (2026-11-18): rarely played cards go", () => {
            var folder = Path.Combine(Path.GetTempPath(), "ultimus-card-use-check-" + Guid.NewGuid().ToString("N"));
            try {
                const uint never = 4_000_000_001, often = 4_000_000_002;
                for (ulong fight = 1; fight <= UltimusCardUse.MIN_FIGHTS; fight++) {
                    for (var round = 1; round <= 3; round++) {
                        UltimusCardUse.Round(folder, fight, round, 26, [never, often], often);
                    }
                }

                UltimusCardUse.Round(folder, 999, 1, 26, [], 0);
                return UltimusCardUse.Rarely(folder, never, 26) is null ? "a card held in 5 fights and never cast is still kept"
                    : UltimusCardUse.Rarely(folder, often, 26) is not null ? "a card he casts every fight counts as rarely played"
                    : UltimusCardUse.Rarely(folder, never, 26 + UltimusCardUse.RETRY_LEVELS) is not null ? "a rarely played card never gets a new try"
                    : null;
            }
            finally {
                try {
                    Directory.Delete(folder, true);
                }
                catch (Exception) {
                    // A temporary folder.
                }
            }
        }),
        new("Temple of Storms moon puzzle: Moon4 turned Moon1 off again after it was set, for over an hour (2026-11-19)", () => {
            var sets = new Dictionary<string, List<(string Object, string State)>>(StringComparer.OrdinalIgnoreCase) {
                ["Part2Moon1"] = [("Part2Sun1", "Idle_Off"), ("Part2Sun2", "Idle_Off")],
                ["Part2Moon3"] = [("Part2Sun3", "Idle_Off"), ("Part2Sun4", "Idle_Off")],
                ["Part2Moon4"] = [("Part2Moon1", "Idle_Off"), ("Part2Moon3", "Idle_Off")],
                ["Part2Moon2"] = [("Part2Moon1", "Idle_Off"), ("Part2Moon3", "Idle_Off")],
            };
            var order = BotFloors.UndoFirst(
                [("Part2Moon2", "Idle_On"), ("Part2Moon1", "Idle_On"), ("Part2Moon4", "Idle_On"), ("Part2Moon3", "Idle_On"),
                 ("Part2Sun1", "Idle_Off"), ("Part2Sun2", "Idle_Off"), ("Part2Sun4", "Idle_Off"), ("Part2Sun3", "Idle_Off")],
                (piece, _) => sets.GetValueOrDefault(piece) ?? []);
            var at = order.Select((p, i) => (p.Object, i)).ToDictionary(p => p.Object, p => p.i);
            return at["Part2Moon4"] < at["Part2Moon1"] && at["Part2Moon2"] < at["Part2Moon1"] && at["Part2Moon4"] < at["Part2Moon3"]
                   && order.Count == 8 && order[0].Object == "Part2Moon2"
                ? null : "a piece that turns another back off still comes after it: " + string.Join(", ", order.Select(p => p.Object));
        }),
        new("Rival boss deck of 12 hits in 30 cards against the Sea Lord, lost 12 of 13 (2026-11-21)", () => {
            var seaLord = new BotCards.Situation("Storm", true, 1) { Rival = true };
            var (hits, support) = BotCards.SoloMix(seaLord);
            var (longHits, _) = BotCards.SoloMix(seaLord with { LongFights = true });
            // Heals and shields keep at least a sixth of the deck; since (2026-11-21) blades and traps take the larger part
            // of the support. A rival that outlasts him gets more hits; a boss met alone gets the blades and traps instead
            // (2026-11-22, Vladimir Darkflame: one blade under each Judgement), so its hits do not grow.
            var outlaws = new BotCards.Situation("Myth", false, 2) { Rival = true };
            var (rivalHits, _) = BotCards.SoloMix(outlaws);
            var (rivalLongHits, _) = BotCards.SoloMix(outlaws with { LongFights = true });
            return hits >= BotCards.SOLO_HITS && support >= 0.16 && longHits == hits && rivalLongHits > rivalHits ? null
                : $"his main deck is not mostly hits: {hits:P0} hits, {support:P0} heals and shields, {longHits:P0} hits when a lone boss outlasts him, " +
                  $"{rivalLongHits:P0} (from {rivalHits:P0}) when a crowd rival does";
        }),
        new("Bazaar treasure cards were all hits and a trap, no shield or heal (2026-11-21)", () =>
            UltimusDeckMix.SupportSlots(16, UltimusDeckMix.TC_SUPPORT) >= 10 && UltimusDeckMix.SupportSlots(8, 0.99) <= 8
                && UltimusDeckMix.SupportSlots(8, 0.1) >= 4
                ? null : "his treasure cards are not mostly support, or the support share left its bounds"),
        new("A boss that outlasts him moves his boss deck to blades and traps, not more hits (Vladimir Darkflame, 2026-11-22)", () => {
            var (h1, _, w1) = UltimusDeckMix.Step("Vladimir Darkflame", false, 19, 1, 660, 0.61, BotCards.SOLO_HITS_MAX, UltimusDeckMix.TC_SUPPORT, boss: true);
            var (h2, _, _) = UltimusDeckMix.Step("Vladimir Darkflame", false, 19, 1, 660, 0.61, BotCards.SOLO_HITS_MIN, UltimusDeckMix.TC_SUPPORT, boss: true);
            var (h3, _, _) = UltimusDeckMix.Step("Vladimir Darkflame", false, 19, 1, 660, 0.61, BotCards.SOLO_HITS, UltimusDeckMix.TC_SUPPORT);
            return w1 is not null && h1 < BotCards.SOLO_HITS_MAX && h2 >= BotCards.SOLO_HITS_MIN && h3 > BotCards.SOLO_HITS
                ? null : $"boss loss moved hits to {h1:P0} (from {BotCards.SOLO_HITS_MAX:P0}), floor {h2:P0}, crowd loss {h3:P0}";
        }),
        new("Card mix learns from his fights, inside its bounds (2026-11-21)", () => {
            var (h1, s1, w1) = UltimusDeckMix.Step("Sea Lord", false, 30, 1, 900, 0.9, BotCards.SOLO_HITS, UltimusDeckMix.TC_SUPPORT);
            var (h2, s2, w2) = UltimusDeckMix.Step("Sea Lord", false, 4, 1, 120, 0.9, BotCards.SOLO_HITS, UltimusDeckMix.TC_SUPPORT);
            var (h3, s3, _) = UltimusDeckMix.Step("Sea Lord", false, 30, 1, 900, 0.9, BotCards.SOLO_HITS_MAX, UltimusDeckMix.TC_SUPPORT_MAX);
            var (h4, s4, w4) = UltimusDeckMix.Step("Imp", true, 3, 0.1, 40, 0.1, BotCards.SOLO_HITS, UltimusDeckMix.TC_SUPPORT);
            return w1 is not null && h1 > BotCards.SOLO_HITS && w2 is not null && s2 > UltimusDeckMix.TC_SUPPORT && h2 < BotCards.SOLO_HITS
                   && h3 <= BotCards.SOLO_HITS_MAX && s3 <= UltimusDeckMix.TC_SUPPORT_MAX && w4 is not null && s4 < UltimusDeckMix.TC_SUPPORT
                   && h4 == BotCards.SOLO_HITS && s1 > UltimusDeckMix.TC_SUPPORT
                ? null : $"the mix did not move as his fights say: long loss {h1:P0}/{s1:P0}, big hit {h2:P0}/{s2:P0}, clean win {h4:P0}/{s4:P0}";
        }),
    ];

    // One run at a time: the chat checks share the chat brain's memory of the last lines heard. After the 2026-11-18 7:24 PM
    // update all eight seats (Ultimus and the Calling of 7) ran their self-test in the same second, and their chat checks
    // read each other's lines: Cyndr failed 32 of 192 ("Hi" read as nothing), Mythis 22, Garm 7, while Ultimus and Kurrent,
    // a moment apart, passed them all.
    private static readonly object s_runLock = new();

    /// <summary>The failed checks (plain words), chat answers included; written to replay-pack.txt.</summary>
    internal static List<string> Run() {
        lock (s_runLock) {
            return RunOnce();
        }
    }

    private static List<string> RunOnce() {
        var failed = new List<string>();
        foreach (var c in s_cases) {
            try {
                if (c.Check() is { } why) {
                    failed.Add($"{c.Bug}: {why}");
                }
            }
            catch (Exception e) {
                failed.Add($"{c.Bug}: the check broke ({e.Message})");
            }
        }

        failed.AddRange(BotSocialChecks.Run().Select(f => "Chat: " + f));
        failed.AddRange(BotAiGuardChecks.Run());
        try {
            var total = Count;
            File.WriteAllLines(Path.Combine(UltimusWire.Folder, "replay-pack.txt"),
                [$"Replay pack {DateTime.Now:yyyy-MM-dd HH:mm}: {total - failed.Count} of {total} screenshot bugs stay fixed.", .. failed.Select(f => "FAILED " + f)]);
        }
        catch (IOException) {
            // The self-test still says it.
        }

        return failed;
    }

    internal static int Count => s_cases.Length + BotSocialChecks.All.Length + BotAiGuardChecks.Count;

}
