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
using System.Text.Json;
using Imlight.Common;
using Imlight.CoreLib.WizardData;

namespace Imlight.CoreLib.Game.World;

/// <summary>
/// The encounters each zone names as its own (WizZoneData.m_encounterNames in the zone's gamedata.bin), read by
/// tools\teleport-check "encounters" into spiraldb-extra/Zones/zone-encounters.json. A dungeon room such as Nimbus'
/// Training Grounds names its encounter (EM-NIMB-ENC-001); one whose first step is the room itself starts as the
/// wizard comes in, as in the game.
/// </summary>
internal static class ZoneEncounters {

    private static Dictionary<string, string[]> s_encounters;
    private static readonly object s_lock = new();

    private static string FilePath => Path.Combine(SpiralDB.ExtraPath, "Zones", "zone-encounters.json");

    /// <summary>The encounters the zone names (empty when it names none).</summary>
    internal static IReadOnlyList<string> Of(string zone) {
        if (string.IsNullOrEmpty(zone)) {
            return [];
        }

        return All().TryGetValue(zone, out var names) ? names : [];
    }

    /// <summary>Whether some zone names this quest as its encounter.</summary>
    internal static bool IsEncounter(string questName)
        => !string.IsNullOrEmpty(questName) && All().Values.Any(names => names.Contains(questName, StringComparer.OrdinalIgnoreCase));

    private static Dictionary<string, string[]> All() {
        lock (s_lock) {
            if (s_encounters is not null) {
                return s_encounters;
            }

            var encounters = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            try {
                if (File.Exists(FilePath)) {
                    using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                    foreach (var zone in doc.RootElement.EnumerateObject()) {
                        encounters[zone.Name] = [.. zone.Value.EnumerateArray().Select(v => v.GetString()).Where(v => !string.IsNullOrEmpty(v))];
                    }
                }

                Logger.Information("Zone encounters: {0} zones name their own encounters.", Logger.Args(encounters.Count));
            }
            catch (Exception ex) {
                Logger.Warning("Zone encounters: {0} could not be read: {1}", Logger.Args(FilePath, ex.Message));
            }

            return s_encounters = encounters;
        }
    }

}
