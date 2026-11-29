/*
 * Many quest steps rely on the real game's server sending a zone a signal when the step starts or ends: "spawn the
 * Jade Oni" when you reach the obelisk in Rematch, open a door, start a fight. The zone scripts in the game files wait
 * for those signals, but the quests we have (captured from the live game, or rebuilt from guides) do not carry them,
 * so the boss never appears. spiraldb-extra/QuestGoalEvents.json lists, per quest step, the zone events to send; at
 * boot each one is added to that step's start or completion results.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;

namespace Imlight.CoreLib.WizardData;

public static class QuestGoalEvents {

    internal const string FILE_NAME = "QuestGoalEvents.json";

    // Teleport: where the live server sends the wizard at that point ("zone" and optional "loc"), for a ride the game's
    // files leave to the server: the Temple of Light's Bat Wing flies the wizard to Outer Athanor's Great Hall
    // (EM-INNER-MAIN-010), and did nothing.
    private sealed record Place(string Zone, string Loc);
    private sealed record Entry(string Quest, string Goal, string When, List<string> Events, Place Teleport = null);

    private static readonly JsonSerializerOptions s_options = new() {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Adds the listed zone events to their quest steps. Runs once after SpiralDB loads.</summary>
    public static void ApplyAll(IReadOnlyList<QuestTemplate> quests, string extraPath) {
        try {
            var path = Path.Combine(extraPath, FILE_NAME);
            if (!File.Exists(path)) {
                return;
            }

            var entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), s_options) ?? [];
            var byName = quests.Where(q => q?.m_questName is not null)
                .GroupBy(q => (string) q.m_questName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var added = 0;
            foreach (var entry in entries) {
                if (entry?.Quest is null || (entry.Events is not { Count: > 0 } && string.IsNullOrEmpty(entry.Teleport?.Zone))
                    || !byName.TryGetValue(entry.Quest, out var quest)) {
                    continue;
                }

                var onStart = string.Equals(entry.When, "start", StringComparison.OrdinalIgnoreCase);
                ResultList results;
                if (string.IsNullOrEmpty(entry.Goal)) {
                    // No step named: the event goes with the quest itself.
                    results = onStart ? quest.m_startResults ??= new ResultList() : quest.m_endResults ??= new ResultList();
                } else {
                    var goal = quest.m_goals?.FirstOrDefault(g => string.Equals(g.m_goalName, entry.Goal, StringComparison.OrdinalIgnoreCase));
                    if (goal is null) {
                        Logger.Warning("Quest step events: quest '{0}' has no step '{1}'.", Logger.Args(entry.Quest, entry.Goal));
                        continue;
                    }

                    results = onStart ? goal.m_activateResults ??= new ResultList() : goal.m_completeResults ??= new ResultList();
                }

                results.m_results ??= [];
                if (!string.IsNullOrEmpty(entry.Teleport?.Zone)
                    && !results.m_results.OfType<ResTeleport>().Any(r => r.m_destinationZone == entry.Teleport.Zone)) {
                    results.m_results.Add(new ResTeleport { m_destinationZone = entry.Teleport.Zone, m_destinationLoc = entry.Teleport.Loc ?? "" });
                    added++;
                }

                foreach (var name in (entry.Events ?? []).Where(e => !string.IsNullOrWhiteSpace(e))) {
                    if (results.m_results.OfType<ResPostEvent>().Any(r => r.m_eventName == name)) {
                        continue;
                    }

                    results.m_results.Add(new ResPostEvent { m_eventName = name });
                    added++;
                }
            }

            Logger.Information("Quest step events: added {0} zone events to quest steps.", Logger.Args(added));
        } catch (Exception ex) {
            Logger.Warning("Quest step events could not be added: {0}", Logger.Args(ex.Message));
        }
    }

}
