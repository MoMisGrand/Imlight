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
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

/// <summary>
/// Decides when a wizard has walked into a health, mana or gold wisp. Moves are checked every quarter second, so a
/// wizard running or on a mount could step right past a wisp between two checks and never touch it. This checks the
/// whole line walked since the last check, on the ground ([World] WispPickupRadius, read live), with some room for
/// height.
/// </summary>
internal sealed class WispPickup {

    // Farther than this between two checks is a teleport, not a walk: only where the wizard landed counts.
    private const float MAX_STEP = 1500f;

    internal static float Radius => Math.Clamp(ConfigurationManager.GetValue("World.WispPickupRadius", 175f), 25f, 1000f);

    private readonly Dictionary<ulong, (float X, float Y, float Z)> _lastLocations = [];
    private readonly HashSet<ulong> _nearMisses = [];
    private readonly HashSet<ulong> _inReach = [];

    /// <summary>
    /// True when the wizard is in reach of the wisp at <paramref name="wisp"/> now or passed through it since the last
    /// check. A wizard in a battle never takes a wisp.
    /// </summary>
    internal bool Reached(CoreObject player, Wizard wizard, CoreObject wisp) {
        var radius = Radius;
        var now = (player.m_location.X, player.m_location.Y, player.m_location.Z);
        var key = player.m_globalID.Full;
        var from = _lastLocations.TryGetValue(key, out var last) ? last : now;
        _lastLocations[key] = now;

        // In a battle (PvE or PvP) the wizard stands in a duel circle, and a wisp floating by is not theirs to take.
        if (wizard is { IsInDuel: true }) {
            return false;
        }

        // A battle wisp that is another wizard's share ([Battle] BattleWispsPerPlayer) is not this wizard's to take.
        var owner = BattleDrops.OwnerOf(wisp.m_globalID.Full);
        if (owner != 0 && owner != key) {
            return false;
        }

        var stepX = now.X - from.X;
        var stepY = now.Y - from.Y;
        var stepZ = now.Z - from.Z;
        var stepLengthSquared = (stepX * stepX) + (stepY * stepY);
        if (stepLengthSquared > MAX_STEP * MAX_STEP) {
            from = now;
            stepX = stepY = stepZ = 0;
            stepLengthSquared = 0;
        }

        // The point of the walked line closest to the wisp, on the ground.
        var target = wisp.m_location;
        var t = stepLengthSquared > 0
            ? Math.Clamp((((target.X - from.X) * stepX) + ((target.Y - from.Y) * stepY)) / stepLengthSquared, 0f, 1f)
            : 1f;
        var closestX = from.X + (stepX * t);
        var closestY = from.Y + (stepY * t);
        var closestZ = from.Z + (stepZ * t);

        var dx = target.X - closestX;
        var dy = target.Y - closestY;
        var dz = target.Z - closestZ;
        var ground = MathF.Sqrt((dx * dx) + (dy * dy));

        // Wisps float a little above the ground, and slopes and stairs move the wizard up and down.
        // (A health or mana wisp still stays when that wizard's health or mana is full.) Logged once per wizard.
        if (ground <= radius && Math.Abs(dz) <= radius * 1.5f) {
            if (_inReach.Add(key)) {
                Logger.Debug("Wisp {0} in reach of {1}: {2} away on the ground, {3} in height (reach {4}).",
                    Logger.Args(wisp.m_debugName, key, (int) ground, (int) dz, (int) radius));
            }

            return true;
        }

        // A wizard who came close but not close enough, once per wisp, so a missed pickup shows in the log.
        if (ground <= radius * 2 && !_inReach.Contains(key) && _nearMisses.Add(key)) {
            Logger.Debug("Wisp {0} not picked up by {1}: {2} away on the ground, {3} in height (reach {4}).",
                Logger.Args(wisp.m_debugName, key, (int) ground, (int) dz, (int) radius));
        }

        return false;
    }

    /// <summary>
    /// Forgets a wizard who left the zone, so their next walk in starts fresh.
    /// </summary>
    internal void Forget(ulong playerId) => _lastLocations.Remove(playerId);

}
