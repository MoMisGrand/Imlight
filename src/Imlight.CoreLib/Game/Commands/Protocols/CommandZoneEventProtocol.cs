/*
 * Imlight
 * Copyright (C) 2026 Revive101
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

using Akka.Actor;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Commands.Protocols;

/// <summary>
/// "zone event &lt;name&gt;": posts a zone event where the wizard stands, as the live game's server or a scene would. For
/// testers when a scene's event never came (Zanadu's Dance Hall waits for "KhanDanceSuccess" from a dance the server
/// cannot run, so Alyvia never came back; MoMi, 2026-11-29).
/// </summary>
internal class CommandZoneEvent : CommandProtocol {

    internal override string Group { get; set; } = "zone";

    [Command("event")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void PostZoneEventCommand([Remainder] string eventName) {
        if (string.IsNullOrWhiteSpace(eventName) || Context.ZoneActor is null) {
            InformSenderClient("Usage: zone event <event name>");
            return;
        }

        Context.ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = eventName.Trim(),
            PlayerActor = Context.SessionActor,
            PlayerGameObject = Context.CharacterObject,
        });
        InformSenderClient($"Posted zone event '{eventName.Trim()}'.");
    }

}
