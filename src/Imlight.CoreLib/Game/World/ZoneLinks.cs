/*
 * Imlight
 * Copyright (C) 2025 Revive101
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
/// Which zones each zone is connected to in the live game (spiraldb-extra/Zones/zone-links.json, from Wizard404's zone
/// data, "connected_to"). Many doors name no destination in the game's files, because KingsIsle's server knows where they
/// lead; the connections say which places a zone's doors can lead to at all, so a door with no destination is not
/// guessed: a zone with one connection has one answer (the Chronocle Chamber's only way leads to the Timeless Tower),
/// and with more the door's own name chooses among those few (Zruvan Grotto: "ToScrollkeeper" is the House of Scrolls,
/// "CaterwaulCanyons" is Caterwaul Canyon) (2026-11-28).
/// </summary>
internal static class ZoneLinks {

    private static Dictionary<string, string[]> s_links;
    private static readonly object s_lock = new();

    private static string FilePath => Path.Combine(SpiralDB.ExtraPath, "Zones", "zone-links.json");

    /// <summary>The zones this zone is connected to (empty when the file does not know the zone).</summary>
    internal static IReadOnlyList<string> Of(string zone) {
        if (string.IsNullOrEmpty(zone)) {
            return [];
        }

        return Links().TryGetValue(zone, out var links) ? links : [];
    }

    /// <summary>Whether the file knows this zone's connections.</summary>
    internal static bool Knows(string zone) => !string.IsNullOrEmpty(zone) && Links().ContainsKey(zone);

    private static Dictionary<string, string[]> Links() {
        lock (s_lock) {
            if (s_links is not null) {
                return s_links;
            }

            var links = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            try {
                if (File.Exists(FilePath)) {
                    using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                    if (doc.RootElement.TryGetProperty("Links", out var all)) {
                        foreach (var zone in all.EnumerateObject()) {
                            links[zone.Name] = [.. zone.Value.EnumerateArray().Select(v => v.GetString()).Where(v => !string.IsNullOrEmpty(v))];
                        }
                    }
                }

                Logger.Information("Zone links: {0} zones with their connections.", Logger.Args(links.Count));
            }
            catch (Exception ex) {
                Logger.Warning("Zone links: {0} could not be read: {1}", Logger.Args(FilePath, ex.Message));
            }

            return s_links = links;
        }
    }
}
