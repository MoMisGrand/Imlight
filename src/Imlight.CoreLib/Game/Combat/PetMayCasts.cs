/*
 * Pet May Cast talents, set in [PetCasting] of Imlight.ini.
 *
 * A talent such as Guardian Wall ("Maycast [Tower Shield]") casts the game's pet copy of its card ("Pet - Tower
 * Shield"), for free and on the pet's owner. Each May Cast can go off when the
 * owner or a teammate casts a spell, takes damage, is healed or passes, each with its own chance: the key named after
 * the card ("TowerShield = 10/25/5/10"), else OnCast, OnDamage, OnHeal and OnPass.
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Combat;

internal static class PetMayCasts {

    /// <summary>A May Cast talent and the card it casts.</summary>
    internal sealed record MayCast(string Talent, string Key, string SpellName, uint SpellTemplateId);

    internal static bool Enabled => ConfigurationManager.GetValue("PetCasting.Enabled", true);
    internal static int MaxPerRound => Math.Max(0, ConfigurationManager.GetValue("PetCasting.MaxPerRound", 1));
    // Flagged as the pet's, the game looked for the card in the owner's hand and skipped it ("does not spell in
    // hand"), so casts show as the owner's unless this test switch is on.
    internal static bool ShowAsPetCast => ConfigurationManager.GetValue("PetCasting.ShowAsPetCastTest", false);
    internal static bool ForceSpell => ConfigurationManager.GetValue("PetCasting.ForceSpellTest", false);
    internal static bool Chain => ConfigurationManager.GetValue("PetCasting.Chain", true);
    // The most seconds the next round waits for each May Cast's animation. The cinematic timings ran ~1 s long per
    // pet cast.
    internal static float CastSeconds => Math.Max(1f, ConfigurationManager.GetValue("PetCasting.CastSeconds", 4f));
    internal static int MaxChain => Math.Max(0, ConfigurationManager.GetValue("PetCasting.MaxChain", 10));
    internal static bool AsItemCard => ConfigurationManager.GetValue("PetCasting.AsItemCard", false);
    // The game takes a card's pips from its template rank plus m_regularAdjust (m_pipCost is never sent), so the pet's
    // copy goes out with the rank taken off.
    internal static bool ZeroCost => ConfigurationManager.GetValue("PetCasting.ZeroCost", true);
    // Pet casts (May Casts and Will Casts) go to the game as interrupts, out of the turn order: sent as plain casts of
    // the owner, the game took each for the owner's turn and played their over-time ticks again. The server ticks them
    // once, on the owner's own turn.
    internal static bool CastsAsInterrupt => ConfigurationManager.GetValue("PetCasting.CastsAsInterrupt", true);
    /// <summary>
    /// `.petcasttest` ways of sending the cast, to find the one the game plays (it skipped plain, forced, item card and
    /// pet-flagged casts of the pet copy: "does not spell in hand"). Null uses the [PetCasting] switches.
    /// </summary>
    internal static readonly string[] TestModes = [
        "plain pet copy (Pet - Tower Shield)",
        "plain normal card (Tower Shield)",
        "pet flags, pet copy",
        "pet flags, normal card",
        "pet flags and forced, pet copy",
        "pet flags and forced, normal card",
        "forced, normal card",
    ];

    internal static int? TestMode;

    internal static bool TestNormalCard => TestMode is 1 or 3 or 5 or 6;
    internal static bool TestPetFlags => TestMode is 2 or 3 or 4 or 5;
    internal static bool TestForced => TestMode is 4 or 5 or 6;

    /// <summary>The normal card a pet copy is made from ("Pet - Tower Shield" is Tower Shield), or null.</summary>
    internal static string NormalCard(MayCast mayCast) {
        var plain = Unpet(mayCast.SpellName);

        return plain != mayCast.SpellName && SpellFactory.Exists(plain) ? plain : null;
    }

    private static int s_onCast => ConfigurationManager.GetValue("PetCasting.OnCast", 10);
    private static int s_onDamage => ConfigurationManager.GetValue("PetCasting.OnDamage", 10);
    private static int s_onHeal => ConfigurationManager.GetValue("PetCasting.OnHeal", 10);
    private static int s_onPass => ConfigurationManager.GetValue("PetCasting.OnPass", 10);
    // Read each time, so a change in the Manager's Settings applies without a server restart.
    private static string s_deckathalon => ConfigurationManager.GetSetting("PetCasting.Deckathalon") ?? "";

    // Talent name to its May Cast; null for a talent that is not one or whose card was not found.
    private static readonly ConcurrentDictionary<string, MayCast> s_byTalent = new(StringComparer.OrdinalIgnoreCase);

    // English card name to spell template names, built the first time a talent's card is not found by its own name.
    private static readonly Lazy<Dictionary<string, List<string>>> s_byShownName = new(BuildShownNames);

    private static readonly Regex s_bracket = new(@"\[(.+?)\]", RegexOptions.Compiled);

    /// <summary>The May Casts of the pet a wizard wears, its jewel's talents included.</summary>
    internal static List<MayCast> ForWizard(Wizard wizard) {
        var pet = wizard?.EquipmentBehavior?.EquippedItems?.FirstOrDefault(item => PetProgress.GetBehavior(item) is not null);
        if (pet is null) {
            return [];
        }

        var behavior = PetProgress.GetBehavior(pet);
        var talents = (behavior.m_expressedTalents ?? []).Select(PetData.GetTalent)
            .Concat(JewelSockets.GetPetJewelTalents(pet).Select(PetData.GetTalent))
            .OfType<PetTalentTemplate>()
            .Where(talent => talent.m_effectList?.Any(effect => effect is ProvideCombatTriggerInfo) == true);

        return [.. talents.Select(talent => s_byTalent.GetOrAdd((string) talent.m_talentName, _ => Resolve(talent)))
            .Where(mayCast => mayCast is not null)];
    }

    /// <summary>The chances in percent for a May Cast: when a spell is cast, damage is taken, healing is had, and a turn is passed.</summary>
    /// <param name="mayCast">The May Cast.</param>
    /// <param name="inDeckathalon">Whether the battle is a Deckathalon floor: the [PetCasting] Deckathalon chances,
    /// when set, are used there instead of every other chance. Each May Cast can also have its own Deckathalon
    /// chances,
    /// [PetCastingDeckathalon] &lt;card&gt;, which come before those.</param>
    internal static (int Cast, int Damage, int Heal, int Pass) Chances(MayCast mayCast, bool inDeckathalon = false) {
        var own = inDeckathalon ? ConfigurationManager.GetSetting($"PetCastingDeckathalon.{mayCast.Key}") : null;
        var text = (!string.IsNullOrWhiteSpace(own) ? own
            : inDeckathalon && !string.IsNullOrWhiteSpace(s_deckathalon) ? s_deckathalon
            : ConfigurationManager.GetSetting($"PetCasting.{mayCast.Key}"))?.Trim();
        if (string.IsNullOrEmpty(text)) {
            return (s_onCast, s_onDamage, s_onHeal, s_onPass);
        }

        var parts = text.Split('/', StringSplitOptions.TrimEntries);
        int Part(int index, int fallback)
            => int.TryParse(parts[Math.Min(index, parts.Length - 1)].TrimEnd('%'), out var value) ? value : fallback;

        return (Part(0, s_onCast), Part(1, s_onDamage), Part(2, s_onHeal), Part(3, s_onPass));
    }

    internal static bool Roll(int percent)
        => percent > 0 && (percent >= 100 || Random.Shared.Next(100) < percent);

    private static MayCast Resolve(PetTalentTemplate talent) {
        try {
            string talentName = talent.m_talentName;
            var cardName = CardNameOf(talent);
            var spellName = FindCard(cardName, talent);
            var spell = spellName is null ? null : SpellFactory.GetSpell(spellName);
            if (spell is null) {
                Logger.Warning("Pet May Cast {0}: no card found for {1}.", Logger.Args(talentName, cardName));

                return null;
            }

            var mayCast = new MayCast(talentName, Key(cardName), spellName, spell.m_templateID);
            Logger.Information("Pet May Cast {0} casts {1} ({2}); setting PetCasting.{3}.",
                Logger.Args(talentName, spellName, spell.m_templateID, mayCast.Key));

            return mayCast;
        }
        catch (Exception e) {
            Logger.Error("Pet May Cast {0} could not be read: {1}", Logger.Args((string) talent.m_talentName, e));

            return null;
        }
    }

    /// <summary>The card a May Cast talent names: the one in [brackets] in its description, else its shown name.</summary>
    private static string CardNameOf(PetTalentTemplate talent) {
        string descriptionKey = talent.m_description;
        var description = string.IsNullOrEmpty(descriptionKey) ? "" : Locale.GetEnglishName(descriptionKey);
        var match = s_bracket.Match(description ?? "");
        string displayKey = talent.m_displayName;
        var shownName = (string.IsNullOrEmpty(displayKey) ? "" : Locale.GetEnglishName(displayKey)).Trim().TrimEnd('.');
        var cardName = match.Success ? match.Groups[1].Value.Trim() : shownName;

        return cardName.Length > 0 ? cardName : (string) talent.m_talentName;
    }

    /// <summary>
    /// The spell a May Cast talent casts, without writing to the log (the Manager's pet talent list), or null when the
    /// talent is not a May Cast or its card was not found.
    /// </summary>
    internal static string SpellOf(PetTalentTemplate talent) {
        try {
            return talent?.m_effectList?.Any(effect => effect is ProvideCombatTriggerInfo) == true
                ? FindCard(CardNameOf(talent), talent)
                : null;
        }
        catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// The card for a May Cast: the game's pet copy of it ("Pet - Tower Shield", from
    /// PetTalentsTriggeredSpells.xml), else the card named in the talent's description, else that pet spell without
    /// its "Pet - " name, else a card shown with the description's name.
    /// </summary>
    private static string FindCard(string cardName, PetTalentTemplate talent) {
        var triggers = talent.m_effectList.OfType<ProvideCombatTriggerInfo>()
            .Select(info => (string) info.m_triggerName)
            .Append((string) talent.m_talentName)
            .SelectMany(Imlight.CoreLib.Game.Pet.PetTalentsTriggeredSpells.GetSpellNames)
            .ToList();
        if (triggers.FirstOrDefault(SpellFactory.Exists) is { } petCopy) {
            return petCopy;
        }

        if (SpellFactory.Exists(cardName)) {
            return cardName;
        }

        foreach (var petSpell in triggers) {
            var plain = Unpet(petSpell);
            if (plain != petSpell && !Unusual(plain) && SpellFactory.Exists(plain)) {
                return plain;
            }
        }

        if (s_byShownName.Value.TryGetValue(cardName, out var shown)) {
            var best = shown.Where(name => !Unusual(name))
                .OrderBy(name => name.Contains(" - ") ? (name.EndsWith(" - Amulet", StringComparison.OrdinalIgnoreCase) ? 1 : 2) : 0)
                .ThenBy(name => name.Length)
                .FirstOrDefault();
            if (best is not null) {
                return best;
            }
        }

        return triggers.FirstOrDefault(SpellFactory.Exists);
    }

    private static string Unpet(string name) {
        foreach (var prefix in new[] { "Pet - ", "PetPower-" }) {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                name = name[prefix.Length..];
            }
        }

        foreach (var suffix in new[] { " - Trigger", " - Pet", " - Amulet" }) {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) {
                name = name[..^suffix.Length];
            }
        }

        return name.StartsWith("1P ", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
    }

    // Copies of a card made for pets, monsters, treasure cards, items and tests.
    private static bool Unusual(string name) {
        var lower = name.ToLowerInvariant();

        return lower.StartsWith("pet") || lower.Contains("mob") || lower.Contains(" tc") || lower.Contains("test")
            || lower.Contains("item");
    }

    private static Dictionary<string, List<string>> BuildShownNames() {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, template) in SpellFactory.AllSpellTemplates()) {
            string key = template.m_displayName;
            var shown = string.IsNullOrEmpty(key) ? "" : Locale.GetEnglishName(key);
            if (string.IsNullOrWhiteSpace(shown)) {
                continue;
            }

            if (!result.TryGetValue(shown.Trim(), out var names)) {
                result[shown.Trim()] = names = [];
            }

            names.Add(template.m_name);
        }

        return result;
    }

    /// <summary>The setting name for a card: its words joined, letters and digits only ("Tower Shield" is TowerShield).</summary>
    internal static string Key(string cardName)
        => Regex.Replace(string.Concat(cardName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..])), "[^A-Za-z0-9]", "");

}
