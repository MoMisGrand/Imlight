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
using System.IO;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.BotShared;
using Imlight.CoreLib.Game.ItemSafety;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Game.Seamstress;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// Makes True Form, before he logs in: the server's top level, Myth, Shadow Magic open (for the shadow spells), the title
/// "True Form", and per slot the best piece of gear a Myth wizard of his level can get in the real game, by its stats
/// (BotGear: every hat, robe, boots, wand, athame, amulet, ring and deck a shop, quest or boss gives; never Crowns-only,
/// retired, dev or test gear). His gear is scored for a wizard who hits, blades and keeps the team up (the Blading set's
/// weights: damage, pierce and resist all count). Done again whenever the top level changes or a better piece appears.
/// </summary>
internal static class TrueFormMaker {

    /// <summary>The title shown under his name.</summary>
    internal const string TITLE = "True Form";

    private const string DRESSED_FILE = "dressed.txt";

    /// <summary>
    /// One maker at a time: True Form and Zoom are both made at server start, and the gear picks share BotGear's settings
    /// for the one being dressed (its weave, its pushes, its socket worth).
    /// </summary>
    internal static readonly object Gate = new();

    // The folder of the bot being dressed now: Zoom's when it is his turn (ZoomMaker), else True Form's.
    internal static string MakerFolder => (UltimusSeat.Current.IsScout ? UltimusSeat.Current : UltimusSeat.TrueForm).Folder;

    /// <summary>Makes him ready (he must be logged out); writes what it did to the server log.</summary>
    internal static void Prepare(ulong charId) {
        lock (Gate) {
            PrepareNow(charId);
        }
    }

    private static void PrepareNow(ulong charId) {
        var wizard = WizardCollection.GetCharacter(charId);
        if (wizard is null) {
            Logger.Warning("True Form: his wizard {0} was not found to make ready.", Logger.Args(charId));
            return;
        }

        TrueFormKiosk.Withdraw(wizard);

        try {
            // Myth, or the school his group asked for (TrueForm.School; back to Myth when the group ends).
            var school = TrueForm.School;
            var style = TrueForm.StyleNow(school);
            if (wizard.MagicSchoolBehavior.MagicSchool != school) {
                wizard.SetSchool(school);
                Logger.Information("True Form: now a {0} wizard ({1}).", Logger.Args(school, style));
            }

            var top = (byte) Math.Clamp(MagicLevelsConfig.MaxLevel, 1, 255);
            if (wizard.MagicSchoolBehavior.Level != top) {
                wizard.SetLevel(top);
                wizard.FitExperienceToLevel();
                Logger.Information("True Form: made level {0}.", Logger.Args(top));
            }

            if (wizard.GameStats is { } stats) {
                if (!stats.m_shadowMagicUnlocked || stats.m_shadowPipSlots < 3) {
                    wizard.UnlockShadowMagic(3);
                }

                // Full health and mana to start with.
                wizard.UpdateHealth(Math.Max(1, stats.m_baseHitpoints + stats.m_bonusHitpoints));
                wizard.UpdateMana(Math.Max(1, stats.m_baseMana + stats.m_bonusMana));
            }

            if ((string) wizard.PlayerNameBehavior?.BadgeTitle != TITLE) {
                wizard.SetBadgeOverride(TITLE);
            }

            MakeMale(wizard);
            // His universal setup scores every piece, jewel and pet on what helps every school ("" = every school only).
            var statSchool = TrueForm.Universal ? "" : school.ToString();
            // His weave school and the stats his commander asked for count in every pick below (TrueFormBuild).
            BotGear.WeaveSchool = TrueFormBuild.Weave?.ToString();
            BotGear.Pushes = [.. TrueFormBuild.Pushes.Select(p => (p.Kind, p.School))];
            if (BotGear.WeaveSchool is { } weaving) {
                Logger.Information("True Form: weaving {0} on top of {1}.", Logger.Args(weaving, school));
            }

            if (BotGear.Pushes.Count > 0) {
                Logger.Information("True Form: asked for more {0}.", Logger.Args(string.Join(", ", TrueFormBuild.Pushes.Select(p => p.Words))));
            }

            Dress(wizard, top, school.ToString(), style, statSchool);
            Stitch(wizard);
            // Universal Immunity: every lever after his gear (pet talents, mount, jewels, pins) goes to the schools still short
            // of 100% resist.
            if (style == BotStyle.Immunity) {
                BotGear.ImmunityGap = ImmunityGaps(WornResist(wizard, withPetTalents: false, withJewels: false));
            }

            GivePet(wizard, statSchool, style);
            if (style == BotStyle.Immunity) {
                BotGear.ImmunityGap = ImmunityGaps(WornResist(wizard, withJewels: false));
            }

            DropWeakMount(wizard, null);
            EnsureMount(wizard, statSchool, style);
            // The jewels are picked again from empty sockets: each one closes what is still short (BotJewelPicker).
            if (style == BotStyle.Immunity) {
                BotGear.ImmunityGap = ImmunityGaps(WornResist(wizard, withJewels: false));
            }

            TrueFormJewels.Fill(wizard, statSchool, style);
            if (style == BotStyle.Immunity) {
                var final = WornResist(wizard);
                var immune = final.Where(x => x.Value >= 100).Select(x => x.Key).ToList();
                var shortOf = final.Where(x => x.Value < 100).Select(x => $"{x.Key} {x.Value:0}%").ToList();
                ImmunityReport = shortOf.Count == 0
                    ? $"I'm immune to every school now: 100% or more resist to all seven ({string.Join(", ", final.Select(x => $"{x.Key} {x.Value:0}%"))})."
                    : $"Immune to {(immune.Count == 0 ? "no school yet" : string.Join(", ", immune))}. Still short: {string.Join(", ", shortOf)}. That's the most my gear, sets, jewels, pins, pet talents and mount can reach.";
                Logger.Information("True Form: Universal Immunity reached: {0}.", Logger.Args(string.Join(", ", final.Select(x => $"{x.Key} {x.Value:0}%"))));
            }
            // A short wait only: his kept list makes this instant; if it is not read yet he logs in now and gets his
            // spells from the 30-second retry in the world, instead of everyone waiting 2 minutes for nothing.
            TrueForm.SpellsPending = !TrueFormSpells.Give(wizard, top, school.ToString(), style, waitSeconds: 15);
            TrueForm.CardPush = true;
        }
        catch (Exception e) {
            Logger.Warning("True Form: could not make him ready: {0}", Logger.Args(e));
        }
        finally {
            BotGear.WeaveSchool = null;
            BotGear.Pushes = null;
            BotGear.ImmunityGap = null;
        }
    }

    private const string LOOK_FILE = "look.txt";
    private const string BASE_LOOK = "male base";

    // (after his first test): "Base MALE Character". The character maker's first choice of every part (index 0), no face
    // paint or accessory; eyebrow and lip colors as they are. Done once (look.txt), so a look Niduus gives him later at
    // the Magic Mirror stays.
    private static void MakeMale(Wizard wizard) {
        var marker = Path.Combine(MakerFolder, LOOK_FILE);
        if (wizard.WizardAvatar is not { } avatar || (File.Exists(marker) && File.ReadAllText(marker).Trim() == BASE_LOOK)) {
            return;
        }

        avatar.m_eGender = eGender.Male;
        MagicMirror.WriteToAvatar(avatar, [0, 0, 0, 0, 0, 0, 0, 0, 0, -1, -1]);
        wizard.MirrorLook = null;
        wizard.MirrorStartLook = null;
        WizardCollection.UpdateCharacterMirrorLook(wizard);
        try {
            Directory.CreateDirectory(MakerFolder);
            File.WriteAllText(marker, BASE_LOOK);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Logger.Debug("True Form: could not note his look: {0}", Logger.Args(e.Message));
        }

        Logger.Information("True Form: made a male wizard with the base look.");
    }

    // His pet's talents, picked by what each really gives him (the game's talent effects at 260 pet stats: BotPetTalentStats),
    // best first for his school and setup: Dealer, Giver, Pain-Giver, Spell-Proof... For a hitter, healing may-casts and
    // resist for a healer, resist and health for a tank, only damage, pierce and accuracy for full glass. Picking by the shown
    // name (the old way) missed talents whose names the game spells differently, and the pet's own hatched talents filled the
    // gaps. The rest, best first, are for his pet jewel (TrueFormJewels).
    internal static System.Collections.Generic.List<BotPetTalentStats.Info> PetTalents(Wizard wizard, string school, BotStyle style) {
        // Universal Immunity: talents picked for the goal itself, every school to 100% resist (ImmunityTalents).
        if (style == BotStyle.Immunity) {
            return ImmunityTalents(wizard);
        }

        // Accuracy or pips already too high from his gear: school accuracy and pip talents count for nothing.
        var need = BotJewelPicker.For(wizard, school, style);
        return BotPetTalentStats.Best(school, style, 15, need.AccuracyFull, need.PipsFull);
    }

    private const int PET_TALENTS = 5;

    /// <summary>
    /// His resist to each school from everything he wears now: gear, set bonuses, the jewels in his sockets, his mount and his
    /// pet's talents. Immunity to a school is 100% or more.
    /// </summary>
    internal static System.Collections.Generic.Dictionary<string, float> WornResist(Wizard wizard, bool withPetTalents = true, bool withJewels = true) {
        var stats = new System.Collections.Generic.List<BotGear.Stat>();
        var items = (wizard?.EquipmentBehavior?.EquippedItems ?? []).ToList();
        var jewels = BotJewels.All.ToDictionary(j => j.Id, j => j);
        foreach (var item in items) {
            var id = (uint) Math.Min((ulong) item.m_templateID, uint.MaxValue);
            if (CoreObjectFactory.GetCoreTemplate(id) is WizItemTemplate template) {
                stats.AddRange(BotGear.StatsOf(template));
            }

            foreach (var pair in JewelSockets.GetPairs(item).Where(p => withJewels && p is not null && p.m_jewelTemplateID != 0)) {
                if (jewels.TryGetValue((uint) pair.m_jewelTemplateID, out var jewel)) {
                    stats.AddRange(jewel.Stats);
                }
            }

            if (withPetTalents && PetProgress.GetBehavior(item) is { } pet) {
                foreach (var talentId in pet.m_expressedTalents ?? []) {
                    if (PetData.GetTalent(talentId) is { } talent && BotPetTalentStats.Of(talent.m_talentName) is { } info) {
                        stats.AddRange(info.Stats);
                    }
                }
            }
        }

        foreach (var (_, _, tier) in TrueFormSetBonus.Reached(items.Select(ItemHelper.GetItemTemplate))) {
            stats.AddRange(BotGear.StatsOfEffects(tier.m_equipEffectsGranted));
        }

        var every = stats.Where(st => st.Kind == "ReduceDamage" && st.School.Length == 0).Sum(st => st.Value);
        return ImmunitySchools.ToDictionary(sc => sc, sc => every + stats.Where(st => st.Kind == "ReduceDamage" && st.School.Equals(sc, StringComparison.OrdinalIgnoreCase)).Sum(st => st.Value),
            StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How far each school is short of 100% resist (0 when immune).</summary>
    internal static System.Collections.Generic.Dictionary<string, float> ImmunityGaps(System.Collections.Generic.Dictionary<string, float> resist)
        => resist.ToDictionary(x => x.Key, x => Math.Max(0, 100 - x.Value), StringComparer.OrdinalIgnoreCase);

    // Pet talents for Universal Immunity: from his gear's resist to each school, each pick is the talent that brings the
    // most schools closest to 100% (an every-school resist talent, or one school's own resist where that school is short);
    // once every school is at 100%, the rest go to health and what keeps him up. Fifteen, best first: five on the pet, the
    // rest for its jewel.
    private static System.Collections.Generic.List<BotPetTalentStats.Info> ImmunityTalents(Wizard wizard) {
        var resist = WornResist(wizard, withPetTalents: false, withJewels: false);
        var picked = new System.Collections.Generic.List<BotPetTalentStats.Info>();
        var left = BotPetTalentStats.Real.ToList();
        static float Covered(System.Collections.Generic.Dictionary<string, float> r) => r.Values.Sum(v => Math.Min(100, v));
        System.Collections.Generic.Dictionary<string, float> With(System.Collections.Generic.Dictionary<string, float> r, BotPetTalentStats.Info t) {
            var every = t.Stats.Where(st => st.Kind == "ReduceDamage" && st.School.Length == 0).Sum(st => st.Value);
            return r.ToDictionary(x => x.Key, x => x.Value + every + t.Stats.Where(st => st.Kind == "ReduceDamage" && st.School.Equals(x.Key, StringComparison.OrdinalIgnoreCase)).Sum(st => st.Value),
                StringComparer.OrdinalIgnoreCase);
        }

        while (picked.Count < 15 && left.Count > 0) {
            var before = Covered(resist);
            var next = left.Select(t => (Talent: t, Gain: Covered(With(resist, t)) - before, Other: BotPetTalentStats.Score(t, "", BotStyle.Immunity)))
                .Where(x => x.Gain > 0 || x.Other > 0)
                .OrderByDescending(x => x.Gain).ThenByDescending(x => x.Other).ThenBy(x => x.Talent.Key, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Talent).FirstOrDefault();
            if (next is null) {
                break;
            }

            left.RemoveAll(t => t.Shown == next.Shown);
            picked.Add(next);
            resist = With(resist, next);
        }

        // What the five on his pet give (the log once showed all fifteen picks, 103% everywhere, while he reached 93%).
        var onPet = WornResist(wizard, withPetTalents: false, withJewels: false);
        foreach (var t in picked.Take(PET_TALENTS)) {
            onPet = With(onPet, t);
        }

        Logger.Information("True Form: Universal Immunity pet talents: {0}; resist from gear and these five (before jewels): {1}.",
            Logger.Args(string.Join(", ", picked.Take(PET_TALENTS).Select(t => t.Shown)), string.Join(", ", onPet.Select(x => $"{x.Key} {x.Value:0}%"))));
        return picked;
    }

    // A Myth pet (the one with the highest stats a player can get, not Crowns-only or retired), Ultra, its stats and
    // happiness at their maximum, with his role's talents. Put on when he has none, or when his is not at Ultra yet.
    private static void GivePet(Wizard wizard, string school, BotStyle style) {
        try {
            var talents = PetTalents(wizard, school, style);
            // The pet body (and a mount of its set) that fits how he plays.
            var pick = BestPetBody(school, style);
            if (pick?.Mount is { } mount) {
                GiveMount(wizard, mount);
            }

            bool Fits(WizClientObjectItem i) => pick is not null ? (uint) i.m_templateID == pick.Pet : IsSchool((uint) i.m_templateID, school);
            if (wizard.EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.Pet) is { } worn && PetProgress.GetBehavior(worn) is { } had
                && had.m_level >= PetProgress.MAX_LEVEL && Fits(worn)) {
                ShapeTalents(wizard, worn, talents, school, style);
                return;
            }

            // That pet from his backpack (each loadout's pet is kept there), else a new one.
            var kept = wizard.InventoryBehavior?.Items?.FirstOrDefault(i => PetProgress.GetBehavior(i) is { } b && b.m_level >= PetProgress.MAX_LEVEL
                                                                             && Fits(i));
            if (kept is not null) {
                ShapeTalents(wizard, kept, talents, school, style);
                if (wizard.InventoryToEquipmentTransfer(kept.m_globalID.Full, out _, out _)) {
                    Logger.Information("True Form: wears his {0} pet again.", Logger.Args(school));
                }

                return;
            }

            if ((pick?.Pet ?? BestPet(school.Length == 0 ? TrueForm.School.ToString() : school)) is not { } template) {
                Logger.Warning("True Form: no {0} pet was found to give him.", Logger.Args(school));
                return;
            }

            if (!wizard.TryCreateItem(template, out var pet) || !wizard.AddInitializedItemToInventory(pet, ignoreLimit: true)) {
                Logger.Warning("True Form: could not make his pet ({0}).", Logger.Args(template));
                return;
            }

            PetProgress.EnsureInitialized(pet);
            PetProgress.SetLevel(pet, PetProgress.MAX_LEVEL);
            PetProgress.MaxStats(pet);
            PetProgress.SetStat(pet, "happiness", "max", out _);
            var names = ShapeTalents(wizard, pet, talents, school, style);
            var shown = Locale.GetEnglishName((string) (CoreObjectFactory.GetCoreTemplate(template) as WizItemTemplate)?.m_displayName ?? "");
            if (wizard.InventoryToEquipmentTransfer(pet.m_globalID.Full, out _, out _)) {
                Logger.Information("True Form: wears his pet {0} (Ultra, talents: {1}).", Logger.Args(shown, names.Count > 0 ? string.Join(", ", names) : "none found"));
            }
            else {
                Logger.Warning("True Form: his pet {0} is in his backpack but could not be put on.", Logger.Args(shown));
            }
        }
        catch (Exception e) {
            Logger.Warning("True Form: could not give him his pet: {0}", Logger.Args(e.Message));
        }
    }

    // A real pet has five talents, and its jewel is the sixth: the talents a pet is hatched with (his showed Maycast Disarm
    // and Maycast Mythspear on top of his five) are taken off, so he has exactly his role's five, the first of PetTalents the
    // game has. His jewel adds the sixth (TrueFormJewels).
    private static System.Collections.Generic.List<string> ShapeTalents(Wizard wizard, WizClientObjectItem pet,
        System.Collections.Generic.List<BotPetTalentStats.Info> petTalents, string school, BotStyle style) {
        var names = new System.Collections.Generic.List<string>();
        var behavior = PetProgress.GetBehavior(pet);
        if (behavior is null) {
            return names;
        }

        var wanted = new System.Collections.Generic.List<PetTalentBaseTemplate>();
        foreach (var info in petTalents) {
            if (wanted.Count >= PET_TALENTS) {
                break;
            }

            if (PetData.GetTalent(info.Key) is { } talent && wanted.All(w => w.m_talentName != talent.m_talentName)) {
                wanted.Add(talent);
                names.Add($"{info.Words} [{info.Key}]");
            }
        }

        if (wanted.Count < PET_TALENTS) {
            Logger.Warning("True Form: only {0} pet talents fit his {1} {2} setup.", Logger.Args(wanted.Count, school.Length == 0 ? "universal" : school, style));
        }

        var wantedIds = wanted.Select(t => PetData.TalentId(t.m_talentName)).ToHashSet();
        // His pet's genes are his five too: the game fills a pet up to five talents from its genes (its hatched talents,
        // Myth ones on a Myth pet body), so with its old genes a missing talent came back as a Myth one.
        var genesChanged = behavior.m_allTalents is null || behavior.m_allTalents.Count != wantedIds.Count || !behavior.m_allTalents.All(wantedIds.Contains);
        if (genesChanged) {
            behavior.m_allTalents = [.. wanted.Select(t => PetData.TalentId(t.m_talentName))];
        }

        var had = behavior.m_expressedTalents.ToList();
        if (had.Count == wantedIds.Count && had.All(wantedIds.Contains)) {
            if (SetStats(pet) | genesChanged) {
                PetCare.Finish(wizard, pet, null, _ => { });
            }

            if (genesChanged) {
                Logger.Information("True Form: his pet's talents: {0}.", Logger.Args(string.Join(", ", names)));
            }

            return names;
        }

        foreach (var id in had.Where(id => !wantedIds.Contains(id))) {
            if (PetData.GetTalent(id) is { } extra && PetProgress.RemoveTalent(pet, extra)) {
                Logger.Information("True Form: his pet's talent {0} is taken off (five talents, the jewel is the sixth).",
                    Logger.Args(Locale.GetEnglishName(extra.m_displayName)));
            }
            else {
                behavior.m_expressedTalents.Remove(id);
            }
        }

        foreach (var talent in wanted) {
            PetProgress.AddTalent(pet, talent);
        }

        PetProgress.MaxStats(pet);
        SetStats(pet);
        PetCare.Finish(wizard, pet, null, _ => { });
        Logger.Information("True Form: his pet's talents: {0}.", Logger.Args(string.Join(", ", names)));
        return names;
    }

    // Every stat at 260; true when one changed.
    private static bool SetStats(WizClientObjectItem pet) {
        var behavior = PetProgress.GetBehavior(pet);
        var changed = false;
        foreach (var name in BotPetTalents.Stats) {
            var now = behavior?.m_currentStats?.FirstOrDefault(s => string.Equals((string) s.m_name, name, StringComparison.OrdinalIgnoreCase))?.m_value;
            if (now == BotPetTalents.PET_STAT) {
                continue;
            }

            if (PetProgress.SetStat(pet, name, BotPetTalents.PET_STAT.ToString(), out var shown) is { } why) {
                Logger.Debug("True Form: his pet's {0} could not be set: {1}", Logger.Args(name, why));
                continue;
            }

            changed = true;
            Logger.Information("True Form: his pet's {0}.", Logger.Args(shown));
        }

        return changed;
    }

    private static bool IsSchool(uint template, string school)
        => string.Equals((string) (CoreObjectFactory.GetCoreTemplate(template) as WizItemTemplate)?.m_school, school, StringComparison.OrdinalIgnoreCase);

    // The least a pet and mount set must add (in BotGear score: about +3 damage for a hitter, +1.5 resist for a full tank).
    private const double SET_WORTH = 12;

    private static bool IsRental(WizItemTemplate item) {
        try {
            return ItemHelper.IsRental(item);
        }
        catch (Exception) {
            return false;
        }
    }

    // A mount he should not keep riding: a rental, or a set mount whose set his pet is not part of.
    private static void DropWeakMount(Wizard wizard, uint? keep) {
        try {
            if (wizard.EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.Mount) is not { } worn || (uint) worn.m_templateID == keep) {
                return;
            }

            var template = ItemHelper.GetItemTemplate(worn);
            var pet = wizard.EquipmentBehavior.GetItemInSlot(EquipmentSlotType.Pet) is { } p ? ItemHelper.GetItemTemplate(p) : null;
            var setMount = template is not null && template.m_itemSetBonusTemplateID != 0;
            var pairs = setMount && pet is not null && pet.m_itemSetBonusTemplateID == template.m_itemSetBonusTemplateID;
            // A set mount with no set to make stays only if its own stats are the best he has (EnsureMount decides).
            if (template is not null && (IsRental(template) || (setMount && !pairs && MountWorth(template, "", BotStyle.UniversalHitter) <= 0 && BotGear.StatsOf(template).Count == 0))
                && wizard.EquipmentToInventoryTransfer(worn.m_globalID.Full, out _)) {
                Logger.Information("True Form: took off the mount {0} (a rental or a set mount with no set to make).",
                    Logger.Args(Locale.GetEnglishName((string) template.m_displayName ?? "")));
            }
        }
        catch (Exception e) {
            Logger.Debug("True Form: could not check his mount: {0}", Logger.Args(e.Message));
        }
    }

    // He always rides a mount that helps his build: his pet's set mount when that set is worth it (BestPetBody), else the
    // permanent mount whose own stats help his setup most. A mount with only speed never counts. Never a rental, a Book
    // mount, a retired or dev one (Crowns-only mounts may be picked: most mounts with stats are). A worn mount is only
    // kept when nothing helps more.
    private static void EnsureMount(Wizard wizard, string school, BotStyle style) {
        try {
            var worn = wizard.EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.Mount);
            var wornTemplate = worn is null ? null : ItemHelper.GetItemTemplate(worn);
            var pet = wizard.EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.Pet) is { } p ? ItemHelper.GetItemTemplate(p) : null;
            if (wornTemplate is not null && wornTemplate.m_itemSetBonusTemplateID != 0 && pet is not null
                && pet.m_itemSetBonusTemplateID == wornTemplate.m_itemSetBonusTemplateID) {
                // His pet's set mount: kept (BestPetBody found the set worth it).
                return;
            }

            if (TrueFormTopGear.MountIds is not { Count: > 0 } ids) {
                if (worn is null) {
                    Logger.Information("True Form: the game's mounts are still being read; he gets his mount on his next change.");
                }

                return;
            }

            var ranked = RankMounts(ids, school, style);
            if (ranked.Count == 0) {
                Logger.Warning("True Form: no mount with stats for his {0} setup was found; he rides none rather than one for looks.", Logger.Args(style));
                if (worn is not null && wizard.EquipmentToInventoryTransfer(worn.m_globalID.Full, out _)) {
                    Logger.Information("True Form: took off the mount {0} (no stats for his setup).", Logger.Args(MountName((uint) worn.m_templateID)));
                }

                return;
            }

            var best = ranked[0];
            if (wornTemplate is not null && !IsRental(wornTemplate) && Math.Round(MountWorth(wornTemplate, school, style), 1) >= Math.Round(best.Worth, 1)) {
                return;
            }

            Logger.Information("True Form: best mounts for his {0} setup: {1}.", Logger.Args(style,
                string.Join("; ", ranked.Take(3).Select(m => $"{MountName(m.Id)} ({MountWords(m.Item)}, worth {m.Worth:0.#})"))));
            GiveMount(wizard, best.Id);
        }
        catch (Exception e) {
            Logger.Warning("True Form: could not give him a mount: {0}", Logger.Args(e.Message));
        }
    }

    private static double MountWorth(WizItemTemplate mount, string school, BotStyle style)
        => BotGear.ScoreStats(BotGear.StatsOf(mount), school, style);

    // The mounts with stats that help a setup, best first (speed alone is not a stat: it scores 0 and is left out).
    private static System.Collections.Generic.List<(uint Id, WizItemTemplate Item, double Worth)> RankMounts(
        System.Collections.Generic.IEnumerable<uint> ids, string school, BotStyle style) {
        var obtainable = ItemSources.ObtainableIds();
        return ids.Distinct()
            .Select(id => (Id: id, Item: CoreObjectFactory.GetCoreTemplate(id) as WizItemTemplate))
            .Where(m => m.Item is not null && Allowed(m.Id, out var name, crownsOnly: true) && !name.Contains("Book", StringComparison.OrdinalIgnoreCase))
            .Select(m => (m.Id, m.Item, Worth: MountWorth(m.Item, school, style), Got: obtainable.Contains(m.Id)))
            .Where(m => m.Worth > 0)
            .OrderByDescending(m => Math.Round(m.Worth, 1)).ThenByDescending(m => m.Got).ThenBy(m => m.Id)
            .Select(m => (m.Id, m.Item, m.Worth))
            .ToList();
    }

    private static string MountName(uint id) => Locale.GetEnglishName((string) (CoreObjectFactory.GetCoreTemplate(id) as WizItemTemplate)?.m_displayName ?? "") ?? id.ToString();

    private static string MountWords(WizItemTemplate mount)
        => string.Join(", ", BotGear.StatsOf(mount).Select(st => $"+{st.Value:0.#} {(st.School.Length == 0 ? "all" : st.School)} {st.Kind}"));

    internal sealed record PetPick(uint Pet, uint? Mount, double Score, string Why);

    // Every pet body worth having, scored for his school and play style: the body's own stats, plus, when a
    // mount of the same set exists, the set bonus tiers that pet and mount reach together (the fossil pet and mount's
    // damage; TrueFormSetBonus puts them on). Ties: his own school's pet, one players can get, the highest stats.
    internal static PetPick BestPetBody(string school, BotStyle style) {
        try {
            var obtainable = ItemSources.ObtainableIds();
            var mounts = (TrueFormTopGear.SetPieces ?? []).Where(p => p.Mount && Allowed(p.Id, out var name)
                                                                       && !name.Contains("Book", StringComparison.OrdinalIgnoreCase))
                .GroupBy(p => p.Set).ToDictionary(g => g.Key, g => g.Select(p => p.Id).ToList());
            var best = PetFactory.AllPetTemplates.Keys
                .Select(id => (Id: id, Item: CoreObjectFactory.GetCoreTemplate(id) as WizItemTemplate, Pet: PetFactory.GetPetItemBehaviorTemplate(id)))
                .Where(p => p.Item is not null && p.Pet is not null && Allowed(p.Id, out _))
                .Select(p => {
                    // (A pet's cards do not count: his hand comes from his own spells, TrueFormPool.)
                    var body = BotGear.ScoreStats(BotGear.StatsOf(p.Item), school, style);
                    uint? mount = null;
                    var set = 0.0;
                    var why = "";
                    if (p.Item.m_itemSetBonusTemplateID != 0 && mounts.TryGetValue((uint) p.Item.m_itemSetBonusTemplateID, out var ids)) {
                        foreach (var m in ids) {
                            var mountItem = CoreObjectFactory.GetCoreTemplate(m) as WizItemTemplate;
                            var together = TrueFormSetBonus.Reached([p.Item, mountItem]).Sum(r => BotGear.ScoreStats(BotGear.StatsOfEffects(r.Tier.m_equipEffectsGranted), school, style))
                                           + BotGear.ScoreStats(BotGear.StatsOf(mountItem), school, style);
                            if (together > set) {
                                set = together;
                                mount = m;
                            }
                        }

                        // A set is only worth wearing for a real gain: at least about 3% of his main stat. A +1
                        // damage set is not.
                        if (set < SET_WORTH) {
                            mount = null;
                            set = 0;
                        }

                        if (mount is not null) {
                            why = $" with its set mount {Locale.GetEnglishName((string) (CoreObjectFactory.GetCoreTemplate(mount.Value) as WizItemTemplate)?.m_displayName ?? "")}";
                        }
                    }

                    return new {
                        p.Id, Mount = mount, Score = body + set, Why = why,
                        Own = IsSchool(p.Id, school), Got = obtainable.Contains(p.Id),
                        Stats = (p.Pet.m_maxStats ?? []).Sum(s => (long) s.m_value),
                    };
                })
                .OrderByDescending(p => Math.Round(p.Score, 1)).ThenByDescending(p => p.Own).ThenByDescending(p => p.Got)
                .ThenByDescending(p => p.Stats).ThenBy(p => p.Id)
                .FirstOrDefault();
            if (best is null) {
                return null;
            }

            var shown = Locale.GetEnglishName((string) (CoreObjectFactory.GetCoreTemplate(best.Id) as WizItemTemplate)?.m_displayName ?? "");
            Logger.Information("True Form: pet body for {0} {1}: {2}{3} (worth {4:0.#}).", Logger.Args(school, style, shown, best.Why, best.Score));
            return new PetPick(best.Id, best.Mount, best.Score, best.Why);
        }
        catch (Exception e) {
            Logger.Warning("True Form: could not pick his pet body: {0}", Logger.Args(e.Message));
            return null;
        }
    }

    // A pet or mount he may have: not retired, not a dev item, not Crowns-only, with a shown name.
    private static bool Allowed(uint id, out string name, bool crownsOnly = false) {
        var item = CoreObjectFactory.GetCoreTemplate(id) as WizItemTemplate;
        name = Locale.GetEnglishName((string) item?.m_displayName ?? "") ?? "";
        // Never a rental.
        return item is not null && !string.IsNullOrWhiteSpace(name) && !IsRental(item)
               && !(item.m_adjectiveList ?? []).Any(a => (string) a is "FLAG_Retired" or "FLAG_DevItem" || (!crownsOnly && (string) a == "FLAG_CrownsOnly"));
    }

    // The set mount for his pet: worn already, from his backpack, or made.
    private static void GiveMount(Wizard wizard, uint mount) {
        try {
            if (wizard.EquipmentBehavior?.GetItemInSlot(EquipmentSlotType.Mount) is { } worn && (uint) worn.m_templateID == mount) {
                return;
            }

            var kept = wizard.InventoryBehavior?.Items?.FirstOrDefault(i => (uint) i.m_templateID == mount);
            if (kept is null && (!wizard.TryCreateItem(mount, out kept) || !wizard.AddInitializedItemToInventory(kept, ignoreLimit: true))) {
                Logger.Warning("True Form: could not make his mount ({0}).", Logger.Args(mount));
                return;
            }

            if (wizard.InventoryToEquipmentTransfer(kept.m_globalID.Full, out _, out _)) {
                Logger.Information("True Form: rides his mount {0}.",
                    Logger.Args(Locale.GetEnglishName((string) (CoreObjectFactory.GetCoreTemplate(mount) as WizItemTemplate)?.m_displayName ?? "")));
            }
        }
        catch (Exception e) {
            Logger.Warning("True Form: could not give him his mount: {0}", Logger.Args(e.Message));
        }
    }

    private static uint? BestPet(string school) {
        var obtainable = ItemSources.ObtainableIds();
        var myth = PetFactory.AllPetTemplates.Keys
            .Select(id => (Id: id, Item: CoreObjectFactory.GetCoreTemplate(id) as WizItemTemplate, Pet: PetFactory.GetPetItemBehaviorTemplate(id)))
            .Where(p => p.Item is not null && p.Pet is not null && IsSchool(p.Id, school)
                        && !(p.Item.m_adjectiveList ?? []).Any(a => (string) a is "FLAG_CrownsOnly" or "FLAG_Retired" or "FLAG_DevItem")
                        && !string.IsNullOrWhiteSpace(Locale.GetEnglishName((string) p.Item.m_displayName ?? "")))
            .Select(p => (p.Id, Got: obtainable.Contains(p.Id), Stats: (p.Pet.m_maxStats ?? []).Sum(s => (long) s.m_value)))
            .OrderByDescending(p => p.Got).ThenByDescending(p => p.Stats).ThenBy(p => p.Id)
            .ToList();
        return myth.Count > 0 ? myth[0].Id : null;
    }

    // Myth Stitch" that characters Hat, Robe, Boots and Wand for gear stitch". His worn hat, robe, boots and wand take the
    // look (and dyes) of what that character wears, by the Seamstress's own rules, and keep their 190 stats and jewels. That
    // character is only read, never changed.
    // [TrueForm] StitchAccount / StitchCharacter name it (live). Done again whenever he is dressed in a new piece or the
    // look changes.
    private static readonly EquipmentSlotType[] s_stitchSlots = [
        EquipmentSlotType.Hat, EquipmentSlotType.Robe, EquipmentSlotType.Shoes, EquipmentSlotType.Weapon,
    ];

    private static void Stitch(Wizard wizard) {
        try {
            var accountName = ConfigurationManager.GetValue("TrueForm.StitchAccount", "1234");
            var characterName = ConfigurationManager.GetValue("TrueForm.StitchCharacter", "Myth Stitch");
            if (string.IsNullOrWhiteSpace(accountName) || string.IsNullOrWhiteSpace(characterName)) {
                return;
            }

            var account = AccountCollection.GetAccount(accountName);
            var model = account?.CharacterIds.Select(WizardCollection.GetCharacter)
                .FirstOrDefault(c => c is not null && string.Equals(c.PlayerNameBehavior?.GetWizardName()?.Trim(), characterName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (model is null) {
                Logger.Warning("True Form: the stitch character \"{0}\" was not found on account {1}; he keeps his own look.", Logger.Args(characterName, accountName));
                return;
            }

            var done = 0;
            foreach (var slot in s_stitchSlots) {
                var look = model.EquipmentBehavior?.GetItemInSlot(slot);
                var mine = wizard.EquipmentBehavior?.GetItemInSlot(slot);
                if (look is null || mine is null) {
                    continue;
                }

                var lookId = ItemHelper.GetDisplayTemplateId(look);
                if (ItemHelper.GetDisplayTemplateId(mine) == lookId && mine.m_primaryColor == look.m_primaryColor && mine.m_secondaryColor == look.m_secondaryColor) {
                    continue;
                }

                if (!StitchRules.TryPlanStitch(look, mine, out var plan, out var reason)) {
                    Logger.Warning("True Form: his {0} could not take the look of {1}'s: {2}.", Logger.Args(slot, characterName, reason));
                    continue;
                }

                if (!StitchedItemFactory.TryCreateStitched(wizard, plan, out var stitched)) {
                    Logger.Warning("True Form: his stitched {0} could not be made.", Logger.Args(slot));
                    continue;
                }

                StitchedItemFactory.CopySockets(mine, stitched);
                if (!wizard.AddInitializedItemToInventory(stitched, ignoreLimit: true)) {
                    Logger.Warning("True Form: his stitched {0} could not go in his backpack.", Logger.Args(slot));
                    continue;
                }

                var old = mine.m_globalID.Full;
                if (!wizard.InventoryToEquipmentTransfer(stitched.m_globalID.Full, out _, out _)) {
                    wizard.RemoveItemFromInventory(stitched.m_globalID.Full, ItemRecordKind.Removed, "True Form stitch not worn");
                    Logger.Warning("True Form: his stitched {0} could not be put on.", Logger.Args(slot));
                    continue;
                }

                // The plain piece the stitch used up.
                wizard.RemoveItemFromInventory(old, ItemRecordKind.Removed, "used up by True Form's stitch");
                done++;
                Logger.Information("True Form: his {0} now looks like {1}'s ({2}).", Logger.Args(slot, characterName,
                    BotJewels.NameOf(CoreObjectFactory.GetCoreTemplate(lookId) as WizItemTemplate)));
            }

            if (done > 0) {
                Logger.Information("True Form: {0} pieces stitched to {1}'s look.", Logger.Args(done, characterName));
            }
        }
        catch (Exception e) {
            Logger.Warning("True Form: could not stitch his look: {0}", Logger.Args(e.Message));
        }
    }

    // The best gear per slot for a Myth wizard of his level; put on when what he wears differs.
    internal static void Dress(Wizard wizard, int level, string school, BotStyle style, string statSchool) {
        // The gear list is read on the first ask, in the background: up to a minute for it.
        for (var i = 0; i < 120 && BotGear.Catalog.Count == 0; i++) {
            System.Threading.Thread.Sleep(500);
        }

        if (BotGear.Catalog.Count == 0) {
            Logger.Warning("True Form: the gear list could not be read; he keeps what he wears.");
            return;
        }

        // Only the top level's gear in each slot: a lower piece with bigger stats than a level 190 one used to win, as the
        // 190 piece's sockets were empty. Now the 190 piece is worn and its sockets are filled (TrueFormJewels). A slot with
        // no piece at his level wears the highest level there is. A full setup (healing, tank, glass, universal) takes crowns
        // pieces too: the best for one stat is often one.
        var full = statSchool.Length == 0 || style is BotStyle.FullHealer or BotStyle.FullTank or BotStyle.GlassCannon or BotStyle.UniversalHitter or BotStyle.Immunity;
        bool Allowed(BotGear.Piece p) => (full || !p.CrownsOnly) && !p.Retired && !BotGear.Forbidden(p.Id) && !BotGear.PartlyRead(p.Id)
                                                && !IsRental(CoreObjectFactory.GetCoreTemplate(p.Id) as WizItemTemplate);
        // The server's drop and shop lists have no Ahmarra gear yet, so the level 190 pieces come from the game's own files
        // (TrueFormTopGear). Read once, up to a few minutes the first time.
        var top = TrueFormTopGear.Pieces;
        for (var i = 0; i < 480 && top is null; i++) {
            System.Threading.Thread.Sleep(500);
            top = TrueFormTopGear.Pieces;
        }

        // A piece counts with its sockets filled: each socket adds the best jewel of its shape for this setup.
        var bestJewel = BotJewels.All.Where(j => j.Shape != JewelSocketType.SOCKETTYPE_PET).GroupBy(j => j.Shape)
            .ToDictionary(g => g.Key, g => g.Max(j => Math.Max(0, BotGear.ScoreStats(j.Stats.Where(st => st.Kind != "FlatDamage"), statSchool, style))));
        var socketWorth = new System.Collections.Generic.Dictionary<uint, double>();
        BotGear.SocketWorth = p => {
            if (!socketWorth.TryGetValue(p.Id, out var worth)) {
                worth = JewelSockets.GetSockets(CoreObjectFactory.GetCoreTemplate(p.Id) as WizItemTemplate)
                    .Sum(sk => sk is not null && bestJewel.TryGetValue(sk.m_socketType, out var w) ? w : 0);
                socketWorth[p.Id] = worth;
            }

            return worth;
        };
        try {
            DressWith(wizard, level, school, style, statSchool, top, Allowed);
        }
        finally {
            BotGear.SocketWorth = null;
        }
    }

    // Universal Immunity: 100% resist to every school, from pieces and their set bonuses (Ice reaches it with the Road
    // Warrior set). Each set his school can wear is tried in its own slots, the best set bonus counted; the outfit nearest
    // 100% (past it is no better), then the most health, wins.
    private static readonly string[] ImmunitySchools = ["Fire", "Ice", "Storm", "Myth", "Life", "Death", "Balance"];

    /// <summary>After a Universal Immunity setup: which schools his gear makes him immune to (said to his group head).</summary>
    internal static volatile string ImmunityReport;

    private static System.Collections.Generic.Dictionary<EquipmentSlotType, BotGear.Piece> ImmunityOutfit(
        System.Collections.Generic.Dictionary<EquipmentSlotType, BotGear.Piece> best, System.Collections.Generic.List<BotGear.Piece> pool) {
        // Immunity to a school is 100% resist or more to it (its own resist plus every-school resist); Universal Immunity is
        // that for every school. An outfit is worth the schools it makes him immune to first, then how close the rest come,
        // then health.
        static float Every(System.Collections.Generic.IEnumerable<BotGear.Stat> stats, string kind) => stats.Where(s => s.Kind == kind && s.School.Length == 0).Sum(s => s.Value);
        // The most every-school resist a (non-pet) jewel of each socket shape gives: his sockets are filled after his gear.
        var bestJewel = BotJewels.All.Where(j => j.Shape != JewelSocketType.SOCKETTYPE_PET).GroupBy(j => j.Shape)
            .ToDictionary(g => g.Key, g => g.Max(j => j.Stats.Where(st => st.Kind == "ReduceDamage" && st.School.Length == 0).Sum(st => st.Value)));
        float SocketResist(BotGear.Piece p) {
            var sockets = JewelSockets.GetSockets(CoreObjectFactory.GetCoreTemplate(p.Id) as WizItemTemplate);
            return sockets.Where(x => x is not null).Sum(x => bestJewel.TryGetValue(x.m_socketType, out var r) ? r : 0);
        }

        static uint SetOf(BotGear.Piece p) => CoreObjectFactory.GetCoreTemplate(p.Id) is WizItemTemplate t ? (uint) t.m_itemSetBonusTemplateID : 0;
        (float Resist, float Health, System.Collections.Generic.Dictionary<string, float> Schools) Totals(System.Collections.Generic.Dictionary<EquipmentSlotType, BotGear.Piece> outfit) {
            var stats = outfit.Values.SelectMany(p => p.Stats).ToList();
            foreach (var (_, _, tier) in TrueFormSetBonus.Reached(outfit.Values.Select(p => CoreObjectFactory.GetCoreTemplate(p.Id) as WizItemTemplate))) {
                stats.AddRange(BotGear.StatsOfEffects(tier.m_equipEffectsGranted));
            }

            // His sockets count too: each one takes the most every-school resist a jewel of its shape gives (jewels go in after).
            var every = Every(stats, "ReduceDamage") + outfit.Values.Sum(SocketResist);
            var schools = ImmunitySchools.ToDictionary(sc => sc, sc => every + stats.Where(st => st.Kind == "ReduceDamage" && st.School.Equals(sc, StringComparison.OrdinalIgnoreCase)).Sum(st => st.Value));
            return (schools.Values.Min(), Every(stats, "MaxHealth"), schools);
        }

        static double Worth((float Resist, float Health, System.Collections.Generic.Dictionary<string, float> Schools) t)
            => t.Schools.Values.Count(v => v >= 100) * 1e9 + t.Schools.Values.Sum(v => Math.Min(100, v)) * 100000 + t.Health;
        var chosen = best;
        var chosenTotals = Totals(best);
        var setName = "";
        foreach (var set in pool.Select(p => (Piece: p, Set: SetOf(p))).Where(x => x.Set != 0).GroupBy(x => x.Set)) {
            var outfit = new System.Collections.Generic.Dictionary<EquipmentSlotType, BotGear.Piece>(best);
            foreach (var slot in set.GroupBy(x => x.Piece.Slot)) {
                if (Enum.TryParse<EquipmentSlotType>(slot.Key, out var s)) {
                    outfit[s] = slot.MaxBy(x => BotGear.Score(x.Piece, "", BotStyle.Immunity)).Piece;
                }
            }

            var totals = Totals(outfit);
            if (Worth(totals) > Worth(chosenTotals)) {
                chosen = outfit;
                chosenTotals = totals;
                setName = Locale.GetEnglishName((string) (CoreObjectFactory.GetCoreTemplate(set.Key) as ItemSetBonusTemplate)?.m_displayName ?? "") ?? set.Key.ToString();
            }
        }

        // Then every slot is tried with every piece that has resist, keeping a swap whenever more schools reach 100% (or come
        // closer), even at the cost of health or damage.
        var candidates = pool.Where(p => Enum.TryParse<EquipmentSlotType>(p.Slot, out _))
            .Select(p => (Piece: p, Resist: p.Stats.Where(st => st.Kind == "ReduceDamage").Sum(st => st.School.Length == 0 ? st.Value * 7 : st.Value) + SocketResist(p) * 7))
            .Where(x => x.Resist > 0 || SetOf(x.Piece) != 0)
            .GroupBy(x => x.Piece.Slot)
            .ToDictionary(g => Enum.Parse<EquipmentSlotType>(g.Key), g => g.OrderByDescending(x => x.Resist).Take(80).Select(x => x.Piece).ToList());
        var swaps = 0;
        for (var pass = 0; pass < 4; pass++) {
            var better = false;
            foreach (var (slot, pieces) in candidates) {
                foreach (var piece in pieces) {
                    if (chosen.TryGetValue(slot, out var on) && on.Id == piece.Id) {
                        continue;
                    }

                    var tryOn = new System.Collections.Generic.Dictionary<EquipmentSlotType, BotGear.Piece>(chosen) { [slot] = piece };
                    var totals = Totals(tryOn);
                    if (Worth(totals) > Worth(chosenTotals)) {
                        chosen = tryOn;
                        chosenTotals = totals;
                        better = true;
                        swaps++;
                    }
                }
            }

            if (!better) {
                break;
            }
        }

        if (swaps > 0) {
            Logger.Information("True Form: Universal Immunity traded {0} gear pieces for more resist: {1}.",
                Logger.Args(swaps, string.Join(", ", chosen.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value.Name}"))));
        }

        var immune = chosenTotals.Schools.Where(x => x.Value >= 100).Select(x => x.Key).ToList();
        var short_ = chosenTotals.Schools.Where(x => x.Value < 100).Select(x => $"{x.Key} {x.Value:0}%").ToList();
        ImmunityReport = immune.Count == ImmunitySchools.Length
            ? $"From my gear alone I'm immune to every school: 100% or more resist to all seven (lowest {chosenTotals.Resist:0}%)."
            : $"From my gear I'm immune to {(immune.Count == 0 ? "no school yet" : string.Join(", ", immune))}; not yet {string.Join(", ", short_)}. My jewels and pet add more resist.";
        Logger.Information("True Form: Universal Immunity outfit: {0} ({1:0} health from gear{2}).",
            Logger.Args(string.Join(", ", chosenTotals.Schools.Select(x => $"{x.Key} {x.Value:0}%")), chosenTotals.Health, setName.Length > 0 ? $", with the {setName} set" : ""));
        return chosen;
    }

    private static void DressWith(Wizard wizard, int level, string school, BotStyle style, string statSchool,
        System.Collections.Generic.IReadOnlyList<BotGear.Piece> top, Func<BotGear.Piece, bool> Allowed) {
        var pool = BotGear.Catalog.Concat(top ?? []).DistinctBy(p => p.Id).ToList();
        var topOf = pool.Where(p => Allowed(p) && BotGear.CanWear(p, school, level) && BotGear.Score(p, statSchool, style) > 0)
            .GroupBy(p => p.Slot).ToDictionary(g => g.Key, g => g.Max(p => p.Level));
        // The universal setup takes the piece with the most every-school damage at any level: the level 190 pieces are each
        // school's own. The same for his full healing, full tank and full glass setups: the piece with the most of that one
        // stat can be from any level.
        var anyLevel = statSchool.Length == 0 || style is BotStyle.FullHealer or BotStyle.FullTank or BotStyle.GlassCannon or BotStyle.UniversalHitter or BotStyle.Immunity;
        var best = BotGear.BestFor(school, level, style, p => Allowed(p) && (anyLevel || !topOf.TryGetValue(p.Slot, out var least) || p.Level >= least),
            extra: top, scoreSchool: statSchool);
        // Power pip chance past 100% does nothing: when the pieces already reach 100% without anything for pips, they are
        // picked again with pips counting for nothing.
        double Pips(System.Collections.Generic.Dictionary<EquipmentSlotType, BotGear.Piece> outfit) => outfit.Values.SelectMany(p => p.Stats)
            .Where(s => s.Kind == "PowerPips" && (s.School.Length == 0 || s.School.Equals(school, StringComparison.OrdinalIgnoreCase))).Sum(s => s.Value);
        if (Pips(best) > 100) {
            BotGear.NoPips = true;
            try {
                var noPips = BotGear.BestFor(school, level, style, p => Allowed(p) && (anyLevel || !topOf.TryGetValue(p.Slot, out var least) || p.Level >= least),
                    extra: top, scoreSchool: statSchool);
                if (Pips(noPips) >= 100) {
                    best = noPips;
                }
            }
            finally {
                BotGear.NoPips = false;
            }
        }

        if (style == BotStyle.Immunity) {
            best = ImmunityOutfit(best, pool.Where(p => Allowed(p) && BotGear.CanWear(p, school, level)).ToList());
        }

        var outfit = string.Join(",", best.OrderBy(b => b.Key).Select(b => b.Value.Id));
        var marker = Path.Combine(MakerFolder, DRESSED_FILE);
        outfit = $"{school}{(statSchool.Length == 0 ? " universal" : "")} {style}: {outfit}";
        var worn = BotGear.Slots.Select(s => (Slot: s, Item: wizard.EquipmentBehavior?.GetItemInSlot(s))).ToList();
        var wearsIt = best.All(b => worn.FirstOrDefault(w => w.Slot == b.Key).Item is { } item && (uint) Math.Min((ulong) item.m_templateID, uint.MaxValue) == b.Value.Id);
        if (wearsIt && BotGear.ForbiddenWorn(wizard).Count == 0 && File.Exists(marker) && File.ReadAllText(marker).Trim() == outfit) {
            return;
        }

        var put = 0;
        foreach (var (slot, piece) in best) {
            try {
                if (wizard.EquipmentBehavior?.GetItemInSlot(slot) is { } on && (uint) Math.Min((ulong) on.m_templateID, uint.MaxValue) == piece.Id) {
                    continue;
                }

                // The piece from his backpack when he has it (another school's loadout, already stitched and jeweled), else a new one.
                var item = wizard.InventoryBehavior?.Items?.Where(i => (uint) Math.Min((ulong) i.m_templateID, uint.MaxValue) == piece.Id)
                    .OrderByDescending(i => i.m_displayID != 0).FirstOrDefault();
                if (item is null && (!wizard.TryCreateItem(piece.Id, out item) || !wizard.AddInitializedItemToInventory(item, ignoreLimit: true))) {
                    Logger.Warning("True Form: could not get {0} ({1}).", Logger.Args(piece.Name, slot));
                    continue;
                }

                if (wizard.InventoryToEquipmentTransfer(item.m_globalID.Full, out _, out _)) {
                    put++;
                    Logger.Information("True Form: wears {0} ({1}, level {2}).", Logger.Args(piece.Name, slot, piece.Level));
                }
            }
            catch (Exception e) {
                Logger.Warning("True Form: could not put on {0}: {1}", Logger.Args(piece.Name, e.Message));
            }
        }

        // A banned piece left in a slot his new outfit has nothing for comes off and out of his backpack.
        foreach (var banned in BotGear.ForbiddenWorn(wizard)) {
            try {
                if (wizard.EquipmentToInventoryTransfer(banned.Item.m_globalID.Full, out _)) {
                    wizard.RemoveItemFromInventory(banned.Item.m_globalID.Full, ItemRecordKind.Removed, "banned gear taken off True Form");
                    Logger.Information("True Form: took off banned gear {0} ({1}).", Logger.Args(banned.Name, banned.Slot));
                }
            }
            catch (Exception e) {
                Logger.Warning("True Form: could not take off {0}: {1}", Logger.Args(banned.Name, e.Message));
            }
        }

        // And none kept in his backpack for later.
        foreach (var kept in (wizard.InventoryBehavior?.Items ?? []).Where(i => BotGear.Forbidden((uint) Math.Min((ulong) i.m_templateID, uint.MaxValue))).ToList()) {
            try {
                wizard.RemoveItemFromInventory(kept.m_globalID.Full, ItemRecordKind.Removed, "banned gear out of True Form's backpack");
            }
            catch (Exception e) {
                Logger.Debug("True Form: could not drop banned item {0}: {1}", Logger.Args(kept.m_templateID, e.Message));
            }
        }

        try {
            Directory.CreateDirectory(MakerFolder);
            File.WriteAllText(marker, outfit);
            File.WriteAllLines(Path.Combine(MakerFolder, "gear.txt"), BotGear.Describe(wizard));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Logger.Debug("True Form: could not write his gear list: {0}", Logger.Args(e.Message));
        }

        Logger.Information("True Form: dressed in the best level {0} {1} gear for a {2} ({3} pieces put on).", Logger.Args(level, school, style, put));
    }

}
