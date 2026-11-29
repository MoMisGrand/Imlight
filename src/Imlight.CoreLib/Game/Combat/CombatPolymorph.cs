/*
 * Polymorph: a kPolymorph effect turns its target into another creature, such as Malistaire the Undying into Haunted
 * Malistaire ("Afterlife - Malistaire 02", polymorph template 1336084, creature 1336037).
 *
 * The game works the spell out on its own from the cast: its CombatResolver has a kPolymorph handler that calls
 * CombatParticipant::ApplyPolymorphStatChanges and gives kResult_Polymorphed, and the spell's cinematic ("Shadow
 * Malistaire") has a PolymorphCinematicAction that swaps the model in place and keeps the same share of health.
 * A game that comes into the battle later reads the polymorph from the participant: ClientCinematic::HandleNewCombat
 * looks at m_nPolymorphTurnLength, m_polymorphSpellTemplateID and m_polymorphEffect. So the server keeps those three,
 * and gives the participant the new creature's health and deck; its cheats come from the new creature's file
 * (CombatResolver.BossCheats.cs). The participant keeps its own template, so drops and quests stay with it.
 *
 * Only a polymorph that lasts the rest of the battle (m_numRounds below 0) on a creature is kept by the server; the
 * game still shows any other, but the server does not turn it back or change a wizard's deck.
 */

using System;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Combat;

internal static class CombatPolymorph {

    // The hand a creature draws, as CombatDuelSubCircle deals it.
    private const byte HAND_SIZE = 7;

    /// <summary>The creature a polymorph template turns into, or 0.</summary>
    internal static ulong MobOf(int polymorphTemplateId)
        => polymorphTemplateId > 0 && CoreObjectFactory.GetCoreTemplate((ulong) polymorphTemplateId) is WizPolymorphTemplate polymorph
            ? polymorph.m_mobTemplateID
            : 0;

    /// <summary>The creature a participant has been turned into, or 0.</summary>
    internal static ulong FormOf(CombatDuelSubCircle circle)
        => circle?.CombatParticipant is { m_nPolymorphTurnLength: not 0, m_polymorphEffect: { } effect } ? MobOf(effect.m_effectParam) : 0;

    // Creatures turned into another for some rounds: that form's stats and the last round it lasts.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CombatDuelSubCircle, Tuple<Imlight.CoreLib.Shared.Behaviors.ServerWizGameStats, int>> s_timedForms = new();

    /// <summary>
    /// The stats a creature takes hits with while a polymorph of some rounds lasts, or null. The Temple of Light's Bat
    /// hides as a Bat Bot with 200% resist to everything; "The Bat" turns him into his own form (EM_Shadow_Bat_A_01) for
    /// three rounds so he can be hurt, but the server kept the bot's resists and he could not be killed (EM-INNER-MAIN-010).
    /// </summary>
    internal static Imlight.CoreLib.Shared.Behaviors.ServerWizGameStats TimedForm(CombatDuelSubCircle circle) {
        if (circle is null || !s_timedForms.TryGetValue(circle, out var form)) {
            return null;
        }

        var round = (int) (circle._duelActor?.Duel?.m_roundNum ?? 0);
        if (round > form.Item2) {
            s_timedForms.Remove(circle);
            return null;
        }

        return form.Item1;
    }

    private static void NoteTimedForm(CombatDuelSubCircle target, SpellEffect effect) {
        var mobId = MobOf(effect.m_effectParam);
        if (mobId == 0 || CoreObjectFactory.GetCoreTemplate(mobId) is not GameObjectTemplate mob
            || mob.m_behaviors?.OfType<NPCBehaviorTemplate>().FirstOrDefault() is not { } npc) {
            return;
        }

        if (!Enum.TryParse<Imlight.CoreLib.Shared.Behaviors.MagicSchool>((string) npc.m_schoolOfFocus, out var school)) {
            school = Imlight.CoreLib.Shared.Behaviors.MagicSchool.Balance;
        }

        var stats = new Imlight.CoreLib.Shared.Behaviors.ServerWizGameStats(school, npc.m_nLevel);
        foreach (var itemId in mob.m_behaviors.OfType<EquipmentBehaviorTemplate>().FirstOrDefault()?.m_itemList ?? []) {
            if (CoreObjectFactory.GetCoreTemplate(itemId) is WizItemTemplate item) {
                Imlight.CoreLib.Game.Effects.CharacterEffectHelper.AddEffectsToGameStats(stats, item);
            }
        }

        var until = (int) (target._duelActor?.Duel?.m_roundNum ?? 0) + effect.m_numRounds;
        s_timedForms.AddOrUpdate(target, Tuple.Create(stats, until));
        Logger.Information("Slot {0} | Polymorphed into {1} ({2}) until round {3}: it takes hits as that creature (resist all {4:0}%).",
            Logger.Args(target.SlotIndex, mobId, mob.m_objectName, until, stats.m_dmgReducePercentAll * 100));
    }

    /// <summary>
    /// Turns a creature into the polymorph's creature until the battle ends: its health (the same share of the new
    /// most health), its deck and the participant's polymorph fields.
    /// </summary>
    /// <returns>Whether the server keeps the polymorph.</returns>
    internal static bool Apply(CombatDuelSubCircle target, SpellEffect effect, uint spellTemplateId) {
        if (target?.CombatParticipant is not { } participant || target.ParticipantGameStats is not { } stats
            || target.IsHumanPlayer || !target.IsAlive) {
            return false;
        }

        // A polymorph for some rounds: the new form takes hits with its own resists while it lasts (TimedForm).
        if (effect.m_numRounds > 0) {
            NoteTimedForm(target, effect);
            return false;
        }

        if (effect.m_numRounds >= 0) {
            return false;
        }

        var mobId = MobOf(effect.m_effectParam);
        if (mobId == 0 || CoreObjectFactory.GetCoreTemplate(mobId) is not GameObjectTemplate mob) {
            Logger.Warning("Slot {0} | Polymorph {1} names no creature.", Logger.Args(target.SlotIndex, effect.m_effectParam));

            return false;
        }

        participant.m_polymorphSpellTemplateID = spellTemplateId;
        participant.m_polymorphEffect = effect;
        participant.m_nPolymorphTurnLength = effect.m_numRounds;

        // A boss changed in the app's Bosses tab keeps its changes in its new form too; a custom's form is the custom
        // its Forms names (Customs.cs), if any.
        var changes = BossOverrides.For(Customs.FormKey(target.ParticipantObject, mobId));
        var npc = mob.m_behaviors?.OfType<NPCBehaviorTemplate>().FirstOrDefault();
        var most = changes?.Health ?? npc?.m_nStartingHealth ?? 0;
        if (most > 0) {
            var before = participant.m_maxPlayerHealth > 0 ? participant.m_maxPlayerHealth : stats.m_baseHitpoints + stats.m_bonusHitpoints;
            var share = before > 0 ? Math.Clamp(stats.m_currentHitpoints / (float) before, 0f, 1f) : 1f;
            var now = Math.Max(1, (int) (most * share));
            stats.m_baseHitpoints = Math.Max(1, most - stats.m_bonusHitpoints);
            stats.m_currentHitpoints = now;
            participant.m_maxPlayerHealth = most;
            participant.m_playerHealth = now;
        }

        var deck = (changes is null ? null : BossOverrides.DeckOf(changes))
                   ?? [.. CombatCreatureDeckComponent.GameSpellIds(mob)
                       .Select(id => new CombatDeckSpellData { TemplateId = id, Quantity = BossOverrides.UNLIMITED })];
        if (deck.Count > 0) {
            target._combatDeck = new CombatDeck(deck, [], HAND_SIZE);
        }

        Logger.Information("Slot {0} | Polymorphed into {1} ({2}): {3} health, {4} cards.",
            Logger.Args(target.SlotIndex, mobId, mob.m_objectName, stats.m_currentHitpoints, deck.Count));

        return true;
    }

}
