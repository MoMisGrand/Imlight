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
using System.Text;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.World;

/// <summary>
/// A world's zone gate: Empyrea's EmpyreaTeleportGate, and the gates of Arcanum, Darkmoor, Karamelle, Lemuria and Wallaru.
/// One object lists the places of its world it reaches: for each its zone, the spot one lands on, its name and map, and
/// the entry a quest gives to open it (none for places open from the start). The server's types have no class for the
/// game's ZoneGateBehavior, so the list is read straight from the object's file, field by field (each field is its
/// 4-byte name hash, then a length byte of twice the length, then the text).
/// </summary>
internal static class ZoneGates {

    internal sealed record Destination(string Zone, string Entry, string NameKey, string Spot, string Map);

    internal sealed record Gate(string Name, IReadOnlyList<Destination> Destinations, string Map, string TitleKey, string TextKey);

    private static readonly byte[] ZONE = [0xf8, 0x63, 0x69, 0x81];
    private static readonly byte[] ENTRY = [0xe7, 0xeb, 0x4b, 0x6e];
    private static readonly byte[] NAME = [0xdb, 0x7e, 0x2d, 0xb3];
    private static readonly byte[] SPOT = [0xa2, 0xc9, 0xf1, 0x59];
    private static readonly byte[] MAP = [0xde, 0xe3, 0x63, 0x6e];
    private static readonly byte[] WORLD_MAP = [0x28, 0xf6, 0xa7, 0x6d];
    private static readonly byte[] TEXT = [0xda, 0x11, 0x65, 0x7c];
    private static readonly byte[] TITLE = [0xb7, 0xd4, 0x39, 0x71];

    private static readonly ConcurrentDictionary<string, Gate> s_byName = new(StringComparer.OrdinalIgnoreCase);
    // Every destination of a gate read so far, by its zone (a gate's choice names the zone).
    private static readonly ConcurrentDictionary<string, Destination> s_byZone = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The gate this object is, or null.</summary>
    internal static Gate For(GameObjectTemplate template) {
        if (template is null || template.m_behaviors?.Any(b => b is null) != true || template.m_objectName.IsEmpty) {
            return null;
        }

        return s_byName.GetOrAdd(template.m_objectName.ToString(), Read);
    }

    /// <summary>
    /// A destination of a gate read so far, by what the game sends back for it: the place's name key as the menu lists
    /// it (GUI2_00000392 for the Aeriel hub), or its zone.
    /// </summary>
    internal static Destination ByZone(string zoneOrKey)
        => string.IsNullOrEmpty(zoneOrKey) ? null
            : s_byZone.TryGetValue(zoneOrKey, out var destination) ? destination
            : s_byZone.Values.FirstOrDefault(d => string.Equals(d.NameKey, zoneOrKey, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the wizard's quests have opened the place (places with no entry are open from the start).</summary>
    internal static bool IsOpen(Wizard wizard, Destination destination)
        => destination is not null && (string.IsNullOrEmpty(destination.Entry) || wizard?.HasRegistryValue(destination.Entry) == true);

    private static Gate Read(string name) {
        try {
            var path = RootArchiveLoader.GetRootWad()?.Files.Keys
                .FirstOrDefault(k => k.StartsWith("ObjectData/", StringComparison.Ordinal)
                                     && k.EndsWith("/" + name + ".xml", StringComparison.OrdinalIgnoreCase));
            if (path is null || RootArchiveLoader.GetRawFile(path) is not { } data
                || IndexOf(data, Encoding.ASCII.GetBytes("ZoneGateBehavior"), 0) < 0) {
                return null;
            }

            var zones = new List<int>();
            for (var at = IndexOf(data, ZONE, 0); at >= 0; at = IndexOf(data, ZONE, at + 4)) {
                zones.Add(at);
            }

            var destinations = new List<Destination>();
            for (var i = 0; i < zones.Count; i++) {
                var end = i + 1 < zones.Count ? zones[i + 1] : data.Length;
                var zone = Text(data, zones[i]);
                if (string.IsNullOrEmpty(zone)) {
                    continue;
                }

                var destination = new Destination(zone, Field(data, ENTRY, zones[i], end), Field(data, NAME, zones[i], end),
                    Field(data, SPOT, zones[i], end), Field(data, MAP, zones[i], end));
                destinations.Add(destination);
                s_byZone.TryAdd(zone, destination);
            }

            var gate = new Gate(name, destinations, Field(data, WORLD_MAP, 0, data.Length), Field(data, TITLE, 0, data.Length),
                Field(data, TEXT, 0, data.Length));
            Logger.Information("Zone gate {0}: {1} places ({2}).",
                Logger.Args(name, destinations.Count, string.Join(", ", destinations.Select(d => d.Zone + (string.IsNullOrEmpty(d.Entry) ? "" : " [" + d.Entry + "]")))));

            return gate;
        }
        catch (Exception e) {
            Logger.Warning("Zone gate {0} could not be read: {1}", Logger.Args(name, e.Message));

            return null;
        }
    }

    // The text of the field whose name hash is at the given place.
    private static string Text(byte[] data, int at) {
        var lengthAt = at + 4;
        if (lengthAt >= data.Length) {
            return "";
        }

        var length = data[lengthAt] >> 1;
        return lengthAt + 1 + length <= data.Length ? Encoding.Latin1.GetString(data, lengthAt + 1, length) : "";
    }

    private static string Field(byte[] data, byte[] hash, int from, int to) {
        var at = IndexOf(data, hash, from);
        return at >= 0 && at < to ? Text(data, at) : "";
    }

    private static int IndexOf(byte[] data, byte[] what, int from) {
        for (var i = Math.Max(0, from); i <= data.Length - what.Length; i++) {
            var hit = true;
            for (var j = 0; j < what.Length; j++) {
                if (data[i + j] != what[j]) {
                    hit = false;
                    break;
                }
            }

            if (hit) {
                return i;
            }
        }

        return -1;
    }

}
