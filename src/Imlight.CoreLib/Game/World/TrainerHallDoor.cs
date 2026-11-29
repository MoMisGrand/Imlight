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
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.World;

/// <summary>
/// The trainer hall door: walking up to one spot sends the wizard to their own copy of the Open Space house, the test
/// area for spell trainers. The house zone can only be loaded as a house, so the wizard is given that house first.
/// </summary>
internal static class TrainerHallDoor {

    private static bool s_enabled => ConfigurationManager.GetValue("TrainerHall.Enabled", true);
    private static string s_doorZone => ConfigurationManager.GetValue("TrainerHall.DoorArea", "WizardCity/WC_Hub");
    private static float s_doorX => ConfigurationManager.GetValue("TrainerHall.DoorX", 560f);
    private static float s_doorY => ConfigurationManager.GetValue("TrainerHall.DoorY", 548f);
    private static float s_doorZ => ConfigurationManager.GetValue("TrainerHall.DoorZ", 0f);
    private static float s_radius => ConfigurationManager.GetValue("TrainerHall.Radius", 60f);
    private static uint s_houseTemplateId => ConfigurationManager.GetValue("TrainerHall.HallHouseId", 1520349u);

    // A spot inside the hall that sends the wizard to the QA test area (GM island).
    private static string s_qaArea => ConfigurationManager.GetValue("TrainerHall.QaArea", "WizardCity/QA_SpawnRate");
    private static float s_qaX => ConfigurationManager.GetValue("TrainerHall.QaSpotX", -2808f);
    private static float s_qaY => ConfigurationManager.GetValue("TrainerHall.QaSpotY", -4244f);
    private static float s_qaZ => ConfigurationManager.GetValue("TrainerHall.QaSpotZ", 0f);

    /// <summary>Whether the trainer hall is turned on.</summary>
    internal static bool Enabled => s_enabled;

    /// <summary>The house the trainer hall is a copy of.</summary>
    internal static uint HouseTemplateId => s_houseTemplateId;

    // How tall the door spot is: a wizard standing on the step above or below still counts.
    private const float HEIGHT_TOLERANCE = 120f;

    // Wizards who stepped off the spot since they arrived in the door's area. Someone who arrives on the spot (the
    // World Gate in the hall sends them there) has to step off before it sends them again.
    private static readonly ConcurrentDictionary<ulong, bool> s_armed = new();
    private static readonly ConcurrentDictionary<ulong, bool> s_qaArmed = new();

    /// <summary>
    /// Finds where the World Gate in the trainer hall leads: back to the door, in the door's area.
    /// </summary>
    /// <returns><c>false</c> when the zone is not the trainer hall.</returns>
    internal static bool TryGetExit(string houseZone, out string zone, out string location) {
        zone = null;
        location = null;
        if (!s_enabled || !HouseTemplates.TryGet(s_houseTemplateId, out var hall)
            || !string.Equals(houseZone, hall.LotZone, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        zone = s_doorZone;
        location = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{s_doorX},{s_doorY},{s_doorZ},0");

        return true;
    }

    /// <summary>
    /// Checks a move and sends the wizard to the trainer hall when they walked onto the door spot.
    /// </summary>
    /// <param name="session">The wizard's SessionActor.</param>
    /// <param name="wizard">The wizard that moved.</param>
    /// <param name="x">The new X.</param>
    /// <param name="y">The new Y.</param>
    /// <param name="z">The new Z.</param>
    internal static void OnMove(IActorRef session, Wizard wizard, float x, float y, float z) {
        // The bots walk over the door spot on their way to the Shopping District, and their game client cannot load a
        // house it was just given: each one waited 90 seconds for "The house could not be prepared" (43 times on
        // 2026-11-21). The trainer hall is for people only.
        if (!s_enabled || wizard is null || Imlight.CoreLib.Game.Tools.OnlineList.IsBotWizard(wizard.CharId)) {
            return;
        }

        if (!string.Equals(wizard.Zone, s_doorZone, StringComparison.OrdinalIgnoreCase)) {
            s_armed.TryRemove(wizard.CharId, out _);
            OnMoveInHall(session, wizard, x, y, z);

            return;
        }

        var dx = x - s_doorX;
        var dy = y - s_doorY;
        var onSpot = dx * dx + dy * dy <= s_radius * s_radius && Math.Abs(z - s_doorZ) <= HEIGHT_TOLERANCE;
        if (!onSpot) {
            s_armed[wizard.CharId] = true;

            return;
        }

        // Walking onto the spot sends them once; they have to step off before it sends them again.
        if (!s_armed.TryUpdate(wizard.CharId, false, true)) {
            return;
        }

        // The wizard needs the house as their own before the game can load its zone, and enters it like Home does.
        if (!HouseDeeds.TryPrepareHouse(wizard, s_houseTemplateId, out var entry, out var failure)) {
            Logger.Information("{0} could not be given the trainer hall house: {1}.",
                Logger.Args(wizard.PlayerNameBehavior?.GetWizardName(), failure));
            session.Tell(new GAME_5_PROTOCOL.MSG_CLIENTNOTIFYTEXT {
                NotifyText = failure == HouseGrantFailure.BackpackFull
                    ? "Make room in your backpack to enter the trainer hall."
                    : "The trainer hall could not be opened.",
                Type = 0,
            });

            return;
        }

        Logger.Information("{0} walked through the trainer hall door.", Logger.Args(wizard.PlayerNameBehavior?.GetWizardName()));
        session.Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.Zone,
            DestinationLocation = HouseDeeds.EntryLocation,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = entry.OwnerCharId,
            HouseEntry = entry,
        });
    }

    // Inside the hall: walking onto the QA spot sends the wizard to the QA test area.
    private static void OnMoveInHall(IActorRef session, Wizard wizard, float x, float y, float z) {
        if (string.IsNullOrWhiteSpace(s_qaArea) || !HouseTemplates.TryGet(s_houseTemplateId, out var hall)
            || !string.Equals(wizard.Zone, hall.LotZone, StringComparison.OrdinalIgnoreCase)) {
            s_qaArmed.TryRemove(wizard.CharId, out _);

            return;
        }

        var dx = x - s_qaX;
        var dy = y - s_qaY;
        if (dx * dx + dy * dy > s_radius * s_radius || Math.Abs(z - s_qaZ) > HEIGHT_TOLERANCE) {
            s_qaArmed[wizard.CharId] = true;

            return;
        }

        if (!s_qaArmed.TryUpdate(wizard.CharId, false, true)) {
            return;
        }

        Logger.Information("{0} walked onto the trainer hall's QA spot.", Logger.Args(wizard.PlayerNameBehavior?.GetWizardName()));
        session.Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = s_qaArea,
            DestinationLocation = "Start",
            SendToClient = true,
            OwnerCharId = wizard.CharId,
        });
    }

}
