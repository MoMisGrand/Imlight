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

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

/// <summary>
/// A world's zone gate (ZoneGates): Press X offers its map, which lists the places of the world the wizard's quests have
/// opened, as the Spiral Door does for worlds; the game answers with the place chosen (ZoneService, MSG_WORLDTELEPORTREQUEST
/// naming the zone). Empyrea's gate by the Bat's ship offered nothing at all.
/// </summary>
internal sealed class ZoneGateComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory {

    private ZoneGates.Gate Gate => ZoneGates.For(Entity.Template as GameObjectTemplate);

    public string ServiceName     => "ZoneGate";
    public string NpcIcon         => "";
    public string NpcNameKey      => (Entity.Template as GameObjectTemplate)?.m_displayName;
    public string NpcTextKey      => Gate?.TextKey is { Length: > 0 } text ? text : "GUI_ObjectInteract";
    public WizBangs WizBang       => WizBangs.None;
    public string StateName       => null;
    public string InteractWizBang => null;
    public string DisplayKey      => NpcTextKey;

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate gameObject && ZoneGates.For(gameObject) is not null;

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard _)
        => [
            new ZoneGateOption {
                m_displayKey = DisplayKey,
                m_iconKey = NpcIcon,
                m_serviceName = ServiceName,
            }
        ];

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        if (Gate is not { } gate) {
            return;
        }

        var open = gate.Destinations.Where(d => ZoneGates.IsOpen(playerCharacter, d)).ToList();
        var options = new WorldTeleportOptions {
            // The menu shows each entry as a text key: the place's name (GUI2_00000392, "Aeriel Shore"). With zone paths
            // the buttons stayed blank. The game sends the chosen key back (ZoneGates.ByZone).
            m_worldList = [.. open.Select(d => (ByteString) (string.IsNullOrEmpty(d.NameKey) ? d.Zone : d.NameKey))],
            m_imageList = [.. open.Select(d => (ByteString) d.Map)],
            m_initialImage = gate.Map,
            m_titleKey = gate.TitleKey,
        };

        var serializer = new ObjectSerializer(Versionable: false, Behaviors: SerializerFlags.None);
        if (!serializer.Serialize(options, 4, out var data)) {
            Logger.Error("Zone gate {0}: its list could not be made.", Logger.Args(gate.Name));

            return;
        }

        Logger.Information("Zone gate {0} in {1}: offers {2} of {3} places to {4} ({5}).",
            Logger.Args(gate.Name, Entity.Zone?.ZonePath, open.Count, gate.Destinations.Count, playerCharacter?.CharId,
                string.Join(", ", open.Select(d => d.Zone))));
        playerActor.Tell(new WIZARD2_53_PROTOCOL.MSG_ZONEGATELIST {
            GlobalID = Entity.ActiveGameObject.m_globalID,
            Data = data,
        });
    }

}
