/*
 * Every teleport trigger in the game's zone files, and where the server sends a player through it (2026-11-28).
 *
 * Players kept finding teleporters that sent them nowhere, outside, to a zone's start or back onto the pad they used.
 * This reads each zone's triggers.xml and gamedata.bin from the game folder, the server's stored teleports
 * (spiraldb-cache and spiraldb-extra ZoneTransfer), and sorts every teleport into:
 *
 *   ok            names a zone that exists and a spot that exists there (or coordinates, or nothing: its arrival spot)
 *   bad-zone      names a zone the game does not have
 *   bad-spot      names a spot its zone does not have (the player lands at the zone's start)
 *   self-landing  lands beside its own pad (LocationFrom<own name>): the player goes nowhere
 *   no-dest       names no destination anywhere; "covered" says which server rule takes over, or "NONE"
 *
 * Usage: dotnet run -c Release -- [--game <GameData folder>] [--server <Server folder>] [--out <folder>]
 * Writes teleports.csv and summary.txt; changes nothing.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;

internal static class Program {

    private const string DEFAULT_GAME = @"D:\Wizard101\Data\GameData";
    private const string DEFAULT_SERVER = @"C:\Users\samue\AppData\Local\ImlightManager\Server";

    private sealed record Spot(string Name, float X, float Y, float Z);
    private sealed record ZoneFiles(string Path, List<Trigger> Triggers, List<Spot> Spots, HashSet<string> Volumes);
    private sealed record Row(string Zone, string Trigger, string Source, string DestZone, string DestLoc, string Verdict, string Note);

    private static int Main(string[] args) {
        string Arg(string name, string fallback) {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        // "object <part of ObjectData path>": prints a template's interact options, to see why a door shows no Press X.
        if (args.Length == 2 && args[0] == "object") {
            var byId = ulong.TryParse(args[1], out var wantedId);
            foreach (var (n, d) in WadEntries(Path.Combine(DEFAULT_GAME, "Root.wad"),
                         n => n.StartsWith("ObjectData/") && (byId || n.Contains(args[1], StringComparison.OrdinalIgnoreCase)))) {
                var t = Read<GameObjectTemplate>(d);
                if (byId && (ulong) (t?.m_templateID ?? 0) != wantedId) continue;
                Console.WriteLine($"== {n} id {t?.m_templateID} name {t?.m_objectName}");
                foreach (var b in t?.m_behaviors ?? []) {
                    Console.WriteLine($"  behavior {b?.GetType().Name} '{b?.m_behaviorName}'");
                    if (b is ObjectStateBehaviorTemplate osb) {
                        foreach (var pr in osb.GetType().GetProperties().Where(x => x.Name.StartsWith("m_"))) {
                            Console.WriteLine($"    {pr.Name} = {pr.GetValue(osb)}");
                        }
                    }
                    if (b is AnimationBehaviorTemplate ab) {
                        foreach (var pr in ab.GetType().GetProperties().Where(x => x.Name.StartsWith("m_"))) {
                            Console.WriteLine($"    {pr.Name} = {pr.GetValue(ab)}");
                        }
                    }
                    if (b is CollisionBehaviorTemplate cb) {
                        Console.WriteLine($"    collision clickable='{cb.m_clickableCollisionFilename}' solid='{cb.m_solidCollisionFilename}' disabled={cb.m_bDisableCollision}");
                    }
                    if (b is InteractableBehaviorTemplate ib) {
                        foreach (var o in ib.m_interactOptions ?? []) {
                            Console.WriteLine($"    option {o?.GetType().Name} event='{o?.m_questEvent}' tags={o?.m_goalTags?.Count}");
                            if (o is InteractStateOptionTemplate so) {
                                Console.WriteLine($"      enterState='{so.m_enterState}' results={so.m_results?.m_results?.Count} reqs={string.Join(" ", so.m_requirements?.m_requirements?.Select(r => r?.GetType().Name) ?? [])}");
                            }
                        }
                    }
                }
            }

            return 0;
        }

        // "zone <wad name part>": prints a zone's triggers (events, needs, teleports) and spots.
        // "encounters <out.json>": every zone's own list of its encounters (WizZoneData.m_encounterNames), for the server.
        if (args.Length is 2 or 3 && args[0] == "encounters") {
            var map = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            // A 3rd argument names another game folder (a patch folder holding the dungeons this PC never downloaded).
            foreach (var wad in Directory.GetFiles(DEFAULT_GAME, "*.wad").Concat(args.Length == 3 ? Directory.GetFiles(args[2], "*.wad") : [])) {
                try {
                    var gd = WadEntries(wad, n => n is "gamedata.bin" or "gamedata.xml").Select(e => e.Data).FirstOrDefault();
                    if (gd is null) continue;
                    var z = Read<WizZoneData>(gd);
                    var names = z?.m_encounterNames?.Select(n => n.ToString()).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
                    if (names is { Count: > 0 } && !string.IsNullOrEmpty(z.m_zoneName)) map[z.m_zoneName] = names;
                }
                catch { }
            }
            File.WriteAllText(args[1], System.Text.Json.JsonSerializer.Serialize(map, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{map.Count} zones, {map.Values.Sum(v => v.Count)} encounters");
            return 0;
        }

        // "zonevolumes <zone-encounters.json> <out.json>": the volume names of each zone that names an encounter.
        if (args.Length == 3 && args[0] == "zonevolumes") {
            var encZones = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(args[1]));
            var wanted = new HashSet<string>(encZones.Keys.Select(z => z.Replace('/', '-')), StringComparer.OrdinalIgnoreCase);
            var map = new SortedDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var wad in Directory.GetFiles(DEFAULT_GAME, "*.wad").Where(w => wanted.Contains(Path.GetFileNameWithoutExtension(w)))) {
                var vx = WadEntries(wad, n => n is "volumes.xml").Select(e => e.Data).FirstOrDefault();
                var names = vx is null ? [] : (Read<WizZoneVolumes>(vx)?.m_volumes?.Where(v => v is not null).Select(v => v.m_volumeName.ToString()).ToList() ?? []);
                map[Path.GetFileNameWithoutExtension(wad)] = names;
            }
            File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(map));
            Console.WriteLine($"{map.Count} zones");
            return 0;
        }

        // "standins <zone-encounters.json> <out.json>": each zone's spots and editor stand-ins (name, template, x, y, z),
        // which the game's scenes frame; for tools\quest-scenes.
        if (args.Length is 3 or 4 && args[0] == "standins") {
            var standZones = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(args[1]));
            // Filed under the zone path asked for: the name inside a zone file can differ from its path.
            var zoneOfWad = standZones.Keys.GroupBy(z => z.Replace('/', '-'), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var wantedWads = new HashSet<string>(zoneOfWad.Keys, StringComparer.OrdinalIgnoreCase);
            var outMap = new SortedDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            // A 4th argument names another game folder (a patch folder holding the dungeons this PC never downloaded).
            var standWads = Directory.GetFiles(DEFAULT_GAME, "*.wad")
                .Concat(args.Length == 4 ? Directory.GetFiles(args[3], "*.wad") : [])
                .Where(w => wantedWads.Contains(Path.GetFileNameWithoutExtension(w)));
            foreach (var wad in standWads) {
                var gd = WadEntries(wad, n => n is "gamedata.bin" or "gamedata.xml").Select(e => e.Data).FirstOrDefault();
                var z = gd is null ? null : Read<WizZoneData>(gd);
                var zonePath = zoneOfWad[Path.GetFileNameWithoutExtension(wad)];
                if (z is null || outMap.ContainsKey(zonePath)) continue;
                if (z is null) continue;
                outMap[zonePath] = new {
                    Spots = z.m_locationList?.Where(l => l is not null).Select(l => new { Name = l.m_locName.ToString(), l.m_location.X, l.m_location.Y, l.m_location.Z }).ToList(),
                    StandIns = z.m_objectList?.Where(o => o is not null && o.m_zoneTag.ToString().Contains("StandIn", StringComparison.OrdinalIgnoreCase))
                        .Select(o => new { Name = o.m_zoneTag.ToString(), Template = o.m_templateID.Full, o.m_location.X, o.m_location.Y, o.m_location.Z }).ToList(),
                    // The combat circles: where the fights' creatures stand.
                    Circles = z.m_objectList?.Where(o => o is CombatSigilObjectInfo)
                        .Select(o => new { Name = o.m_zoneTag.ToString(), o.m_location.X, o.m_location.Y, o.m_location.Z }).ToList(),
                    // Gates (fences, doors, bridges) and the walls that keep them shut: what a fight's end opens.
                    Ways = z.m_objectList?.Where(o => o is not null && o is not CombatSigilObjectInfo
                            && System.Text.RegularExpressions.Regex.IsMatch(o.m_zoneTag.ToString(), "fence|gate|door|bridge|portcullis|barrier|blocker|collision", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        .Select(o => new { Name = o.m_zoneTag.ToString(), Template = o.m_templateID.Full, Start = o.m_startState.ToString(), o.m_location.X, o.m_location.Y, o.m_location.Z }).ToList(),
                };
            }
            File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(outMap, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{outMap.Count} zones");
            return 0;
        }

        // "templates <zone-standins.json> <out.json>": each stand-in template's object name and display-name key, from the
        // game's object files (Root.wad and the worlds' WorldData wads): who a scene's stand-in is.
        if (args.Length == 3 && args[0] == "templates") {
            var want = new HashSet<ulong>();
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(args[1]))) {
                foreach (var zone in doc.RootElement.EnumerateObject()) {
                    if (zone.Value.TryGetProperty("StandIns", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array) {
                        foreach (var st in list.EnumerateArray()) want.Add(st.GetProperty("Template").GetUInt64());
                    }
                }
            }
            var found = new SortedDictionary<string, object>();
            var wads = new[] { Path.Combine(DEFAULT_GAME, "Root.wad") }.Concat(Directory.GetFiles(DEFAULT_GAME, "*-WorldData.wad"));
            foreach (var wad in wads) {
                foreach (var (n, d) in WadEntries(wad, n => n.StartsWith("ObjectData/") && n.EndsWith(".xml"))) {
                    GameObjectTemplate t;
                    try { t = Read<GameObjectTemplate>(d); } catch { continue; }
                    if (t is null || !want.Contains((ulong) t.m_templateID)) continue;
                    found[((ulong) t.m_templateID).ToString()] = new { Object = t.m_objectName.ToString(), Display = t.m_displayName.ToString() };
                }
            }
            File.WriteAllText(args[2], System.Text.Json.JsonSerializer.Serialize(found, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{found.Count} of {want.Count} stand-in templates found");
            return 0;
        }

        // "questrefs <out.json> [<more GameData folders>...]": every reference a zone file makes to a quest step (trigger and
        // object-spawn requirements, volumes named "<QUEST>Goal<N>Volume"), with the events triggers answer. A later
        // folder's copy of a wad wins (Aurorium's revisions, newest last). What the rebuilt quests must match.
        if (args.Length >= 2 && args[0] == "questrefs") {
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in new[] { DEFAULT_GAME }.Concat(args.Skip(2))) {
                foreach (var w in Directory.GetFiles(dir, "*.wad")) byName[Path.GetFileName(w)] = w;
            }
            var refs = new List<object>();
            void Reqs(string zone, string where, RequirementList list) {
                foreach (var r in list?.m_requirements ?? []) {
                    if (r is ReqHasGoal g) refs.Add(new { Zone = zone, Where = where, Kind = "goal", Quest = g.m_questName.ToString(), Goal = g.m_goalName.ToString(), Status = g.m_requiredStatus.ToString(), Not = g.m_applyNOT });
                    else if (r is ReqHasQuest q) refs.Add(new { Zone = zone, Where = where, Kind = "quest", Quest = q.m_questName.ToString(), Goal = "", Status = "", Not = q.m_applyNOT });
                    else if (r is RequirementList sub) Reqs(zone, where, sub);
                }
            }
            foreach (var wad in byName.Values) {
                Dictionary<string, byte[]> parts;
                try { parts = WadEntries(wad, n => n is "triggers.xml" or "gamedata.bin" or "volumes.xml").ToDictionary(e => e.Name, e => e.Data); }
                catch { continue; }
                if (!parts.TryGetValue("gamedata.bin", out var gd)) continue;
                WizZoneData z;
                try { z = Read<WizZoneData>(gd); } catch { continue; }
                var zone = z?.m_zoneName.ToString();
                if (string.IsNullOrEmpty(zone)) continue;
                foreach (var o in z.m_objectList?.Where(o => o is not null) ?? []) Reqs(zone, "object " + o.m_zoneTag, o.m_spawnRequirements);
                try {
                    if (parts.TryGetValue("triggers.xml", out var tx)) {
                        foreach (var t in Read<WizZoneTriggers>(tx)?.m_triggers?.Where(x => x is not null) ?? []) {
                            Reqs(zone, $"trigger {t.m_triggerName} on [{string.Join(",", t.m_activateEvents ?? [])}]", t.m_requirements);
                        }
                    }
                    if (parts.TryGetValue("volumes.xml", out var vx)) {
                        foreach (var v in Read<WizZoneVolumes>(vx)?.m_volumes?.Where(x => x is not null) ?? []) {
                            var m = Regex.Match(v.m_volumeName.ToString(), @"^(.+?)Goal(\d+)Volume$");
                            if (m.Success) refs.Add(new { Zone = zone, Where = "volume " + v.m_volumeName, Kind = "volume", Quest = m.Groups[1].Value, Goal = m.Groups[2].Value, Status = "", Not = false });
                        }
                    }
                }
                catch { }
            }
            File.WriteAllText(args[1], JsonSerializer.Serialize(refs, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{byName.Count} wads, {refs.Count} quest references");
            return 0;
        }

        if (args.Length == 2 && args[0] == "zonedata") {
            foreach (var wad in Directory.GetFiles(DEFAULT_GAME, "*.wad")
                         .Where(w => Path.GetFileName(w).Contains(args[1], StringComparison.OrdinalIgnoreCase))) {
                var parts = WadEntries(wad, n => n is "gamedata.bin" or "gamedata.xml").ToDictionary(e => e.Name, e => e.Data);
                if (!parts.TryGetValue("gamedata.bin", out var gd)) continue;
                var z = Read<WizZoneData>(gd);
                foreach (var pr in z.GetType().GetProperties().Where(x => x.Name.StartsWith("m_"))) {
                    var v = pr.GetValue(z);
                    var text = v is System.Collections.IEnumerable e && v is not string ? $"[{string.Join(", ", e.Cast<object>().Take(12))}]" : v?.ToString();
                    Console.WriteLine($"{pr.Name} = {text}");
                }
            }
            return 0;
        }

        if (args.Length == 2 && args[0] == "zone") {
            foreach (var wad in Directory.GetFiles(DEFAULT_GAME, "*.wad")
                         .Where(w => Path.GetFileName(w).Contains(args[1], StringComparison.OrdinalIgnoreCase))) {
                Console.WriteLine($"==== {Path.GetFileName(wad)}");
                var parts = WadEntries(wad, n => n is "triggers.xml" or "gamedata.bin" or "volumes.xml").ToDictionary(e => e.Name, e => e.Data);
                if (parts.TryGetValue("volumes.xml", out var vx)) {
                    foreach (var v in Read<WizZoneVolumes>(vx)?.m_volumes?.Where(x => x is not null) ?? []) {
                        Console.WriteLine("volume " + string.Join(" ", v.GetType().GetProperties().Where(pr => pr.Name.StartsWith("m_"))
                            .Select(pr => $"{pr.Name}={pr.GetValue(v)}")));
                    }
                }
                if (parts.TryGetValue("triggers.xml", out var tx)) {
                    foreach (var t in Read<WizZoneTriggers>(tx)?.m_triggers?.Where(x => x is not null) ?? []) {
                        Console.WriteLine($"trigger {t.GetType().Name} '{t.m_triggerName}' max={t.m_triggerMax} activate=[{string.Join(",", t.m_activateEvents ?? [])}] deactivate=[{string.Join(",", t.m_deactivateEvents ?? [])}] fire=[{string.Join(",", t.m_fireEvents ?? [])}]");
                        Console.WriteLine($"   needs: {string.Join(" ", t.m_requirements?.m_requirements?.Select(r => r is ReqHasGoal g ? $"ReqHasGoal({g.m_questName}/{g.m_goalName} {g.m_requiredStatus} not={g.m_applyNOT})" : r is ReqHasQuest hq ? $"ReqHasQuest({hq.m_questName} not={hq.m_applyNOT})" : r?.GetType().Name) ?? [])} op={t.m_requirements?.m_operator}");
                        foreach (var r in t.m_results?.m_results ?? []) {
                            Console.WriteLine(r is ResTeleport tp ? $"   teleport zone='{tp.m_destinationZone}' loc='{tp.m_destinationLoc}'"
                                : $"   result {r?.GetType().Name} " + string.Join(" ", r?.GetType().GetProperties().Where(pr => pr.Name.StartsWith("m_"))
                                    .Select(pr => (pr.Name, V: pr.GetValue(r))).Where(x => x.V is not null && x.V.ToString() is { Length: > 0 } t && t != "0" && t != "False")
                                    .Select(x => $"{x.Name}={x.V}") ?? []));
                        }
                    }
                }

                if (parts.TryGetValue("gamedata.bin", out var gd)) {
                    foreach (var l in Read<WizZoneData>(gd)?.m_locationList?.Where(l => l is not null) ?? []) {
                        Console.WriteLine($"spot '{l.m_locName}' {l.m_location.X:0},{l.m_location.Y:0},{l.m_location.Z:0}");
                    }

                    foreach (var o in Read<WizZoneData>(gd)?.m_objectList?.Where(o => o is not null) ?? []) {
                        Console.WriteLine($"object '{o.m_zoneTag}' template {o.m_templateID.Full} {o.m_location.X:0},{o.m_location.Y:0},{o.m_location.Z:0} start='{o.m_startState}' needs: {(o.m_spawnRequirements is null ? "-" : string.Join(" ", o.m_spawnRequirements.m_requirements?.Select(r => r is ReqHasGoal g ? $"ReqHasGoal({g.m_questName}/{g.m_goalName} {g.m_requiredStatus} not={g.m_applyNOT})" : r is ReqHasQuest hq ? $"ReqHasQuest({hq.m_questName} not={hq.m_applyNOT})" : r?.GetType().Name) ?? []))}");
                    }
                }
            }

            return 0;
        }

        // "copies": objects of one template placed within 15 of each other that carry spawn requirements, and whether the
        // copies' requirements differ (one copy per quest stage). The server kept only the first such copy.
        if (args.Length == 1 && args[0] == "copies") {
            static string Needs(RequirementList r) => r?.m_requirements is null ? "" : string.Join(" ", r.m_requirements.Select(x =>
                x is ReqHasGoal g ? $"goal({g.m_questName}/{g.m_goalName} {g.m_requiredStatus} not={g.m_applyNOT})"
                : x is ReqHasQuest q ? $"quest({q.m_questName} not={q.m_applyNOT})"
                : x is ReqHasEntry e ? $"entry({e.m_questName} not={e.m_applyNOT})"
                : x is RequirementList l ? $"[{Needs(l)}]" : x?.GetType().Name)) + $" {r.m_operator}";
            int pairs = 0, differing = 0, zonesHit = 0;
            foreach (var wad in Directory.GetFiles(DEFAULT_GAME, "*.wad").Where(w => Path.GetFileNameWithoutExtension(w).Contains('-'))) {
                try {
                    var gd = WadEntries(wad, n => n == "gamedata.bin").FirstOrDefault().Data;
                    var objs = Read<WizZoneData>(gd)?.m_objectList?.Where(o => o is not null).ToList() ?? [];
                    var kept = new List<CoreObjectInfo>();
                    var hit = false;
                    foreach (var o in objs) {
                        var twin = o.m_spawnRequirements is null ? null : kept.FirstOrDefault(p => p.m_templateID.Full == o.m_templateID.Full
                            && MathF.Sqrt(MathF.Pow(p.m_location.X - o.m_location.X, 2) + MathF.Pow(p.m_location.Y - o.m_location.Y, 2) + MathF.Pow(p.m_location.Z - o.m_location.Z, 2)) < 15f);
                        if (twin is null) { kept.Add(o); continue; }
                        pairs++;
                        if (Needs(twin.m_spawnRequirements) != Needs(o.m_spawnRequirements)) {
                            differing++; hit = true;
                            if (differing <= 12) {
                                Console.WriteLine($"{Path.GetFileNameWithoutExtension(wad)}  {twin.m_zoneTag} | {Needs(twin.m_spawnRequirements)}  ||  {o.m_zoneTag} | {Needs(o.m_spawnRequirements)}");
                            }
                        }
                    }
                    if (hit) zonesHit++;
                }
                catch {
                }
            }

            Console.WriteLine($"{pairs} second copies; {differing} with other requirements than the kept copy, in {zonesHit} zones.");
            return 0;
        }

        // "reqkinds": the requirement kinds placed objects' spawn requirements use, with counts.
        if (args.Length == 1 && args[0] == "reqkinds") {
            var kinds = new Dictionary<string, int>();
            void Walk(RequirementList r) {
                foreach (var x in r?.m_requirements ?? []) {
                    var n = x?.GetType().Name ?? "null";
                    kinds[n] = kinds.GetValueOrDefault(n) + 1;
                    if (x is RequirementList l) Walk(l);
                }
            }
            int objects = 0;
            foreach (var wad in Directory.GetFiles(DEFAULT_GAME, "*.wad").Where(w => Path.GetFileNameWithoutExtension(w).Contains('-'))) {
                try {
                    var gd = WadEntries(wad, n => n == "gamedata.bin").FirstOrDefault().Data;
                    foreach (var o in Read<WizZoneData>(gd)?.m_objectList?.Where(o => o?.m_spawnRequirements is not null) ?? []) {
                        objects++;
                        Walk(o.m_spawnRequirements);
                    }
                }
                catch {
                }
            }
            Console.WriteLine($"{objects} placed objects have spawn requirements.");
            foreach (var (k, v) in kinds.OrderByDescending(kv => kv.Value)) Console.WriteLine($"{v,7}  {k}");
            return 0;
        }

        // "spell <name part>": a spell file's effects (type, parameter), e.g. which creature a summon brings.
        if (args.Length == 2 && args[0] == "spell") {
            foreach (var (n, d) in WadEntries(Path.Combine(DEFAULT_GAME, "Root.wad"),
                         n => n.StartsWith("Spells/") && n.Contains(args[1], StringComparison.OrdinalIgnoreCase))) {
                var sp = Read<SpellTemplate>(d);
                Console.WriteLine($"== {n} name '{sp?.m_name}'");
                void Dump(IEnumerable<SpellEffect> effects, string pad) {
                    foreach (var e in effects ?? []) {
                        Console.WriteLine($"{pad}{e?.GetType().Name} {e?.m_effectType} param={e?.m_effectParam} target={e?.m_effectTarget}");
                        if (e is ConditionalSpellEffect c) foreach (var el in c.m_elements ?? []) Dump([el?.m_pEffect], pad + "  ");
                        if (e is RandomSpellEffect r) Dump(r.m_effectList, pad + "  ");
                    }
                }
                Dump(sp?.m_effects, "  ");
            }
            return 0;
        }

        // "later": stored dungeon teleports (DungeonTeleports/*.json) of triggers the zone turns on only partway through.
        if (args.Length == 1 && args[0] == "later") {
            var later = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var wad in Directory.GetFiles(DEFAULT_GAME, "*.wad").Where(w => Path.GetFileNameWithoutExtension(w).Contains('-'))) {
                try {
                    var tx = WadEntries(wad, n => n == "triggers.xml").FirstOrDefault().Data;
                    var names = Read<WizZoneTriggers>(tx)?.m_triggers?.Where(t => t is not null
                            && t.m_activateEvents is { Count: > 0 } on && !on.Any(e => (string) e == "StartZone"))
                        .Select(t => (string) t.m_triggerName).ToHashSet();
                    if (names is { Count: > 0 }) {
                        later[Path.GetFileNameWithoutExtension(wad).Replace('-', '/')] = names;
                    }
                }
                catch {
                }
            }

            foreach (var json in Directory.GetFiles(Path.Combine(DEFAULT_SERVER, "spiraldb-extra", "DungeonTeleports"), "*.json")) {
                using var doc = JsonDocument.Parse(File.ReadAllText(json));
                foreach (var z in doc.RootElement.EnumerateArray()) {
                    var zn = z.GetProperty("ZoneName").GetString();
                    foreach (var tp in z.GetProperty("Teleports").EnumerateArray()) {
                        var tn = tp.GetProperty("TriggerName").GetString();
                        if (later.TryGetValue(zn, out var set) && set.Contains(tn)) {
                            var t = tp.GetProperty("Teleport");
                            Console.WriteLine($"{Path.GetFileName(json)}\t{zn}\t{tn}\t{Str(t, "m_destinationZone")}\t{Str(t, "m_destinationLoc")}");
                        }
                    }
                }
            }

            return 0;
        }

        var game = Arg("--game", DEFAULT_GAME);
        var server = Arg("--server", DEFAULT_SERVER);
        var outDir = Arg("--out", Path.Combine(AppContext.BaseDirectory, "out"));
        Directory.CreateDirectory(outDir);

        var zones = new Dictionary<string, ZoneFiles>(StringComparer.OrdinalIgnoreCase);
        foreach (var wad in Directory.GetFiles(game, "*.wad")) {
            var file = Path.GetFileNameWithoutExtension(wad);
            if (!file.Contains('-')) {
                continue;
            }

            try {
                var parts = WadEntries(wad, n => n is "triggers.xml" or "gamedata.bin" or "volumes.xml").ToDictionary(e => e.Name, e => e.Data);
                if (!parts.ContainsKey("gamedata.bin")) {
                    continue;
                }

                var path = file.Replace('-', '/');
                var triggers = parts.TryGetValue("triggers.xml", out var t) ? Read<WizZoneTriggers>(t)?.m_triggers?.Where(x => x is not null).ToList() ?? [] : [];
                var data = Read<WizZoneData>(parts["gamedata.bin"]);
                var spots = data?.m_locationList?.Where(l => l is not null && !string.IsNullOrEmpty(l.m_locName))
                    .Select(l => new Spot((string) l.m_locName, l.m_location.X, l.m_location.Y, l.m_location.Z)).ToList() ?? [];
                var volumes = parts.TryGetValue("volumes.xml", out var v)
                    ? Read<WizZoneVolumes>(v)?.m_volumes?.Where(x => x is not null).Select(x => (string) x.m_volumeName).ToHashSet() ?? []
                    : [];
                zones[path] = new ZoneFiles(path, triggers, spots, volumes);
            }
            catch (Exception e) {
                Console.Error.WriteLine($"{file}: {e.Message}");
            }
        }

        Console.WriteLine($"{zones.Count} zones read.");

        // The server's stored teleports: zone -> trigger -> (zone, loc).
        var stored = new Dictionary<(string, string), (string Zone, string Loc)>();
        foreach (var dir in new[] { Path.Combine(server, "spiraldb-cache", "ZoneTransfer"), Path.Combine(server, "spiraldb-extra", "ZoneTransfer") }) {
            if (!Directory.Exists(dir)) {
                continue;
            }

            foreach (var json in Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories)) {
                try {
                    using var doc = JsonDocument.Parse(File.ReadAllText(json));
                    if (!doc.RootElement.TryGetProperty("ZoneName", out var zn) || !doc.RootElement.TryGetProperty("Teleports", out var tps)) {
                        continue;
                    }

                    foreach (var tp in tps.EnumerateArray()) {
                        var name = tp.GetProperty("TriggerName").GetString();
                        var tele = tp.GetProperty("Teleport");
                        stored[(zn.GetString().ToLowerInvariant(), name)] = (Str(tele, "m_destinationZone"), Str(tele, "m_destinationLoc"));
                    }
                }
                catch {
                    // Not a zone-transfer file.
                }
            }
        }

        // Names the server's own data files say something about (dungeon teleports, zone objects).
        var extraText = string.Join("\n", new[] { "DungeonTeleports", "ZoneObjects" }
            .Select(d => Path.Combine(server, "spiraldb-extra", d)).Where(Directory.Exists)
            .SelectMany(d => Directory.GetFiles(d, "*.json", SearchOption.AllDirectories)).Select(File.ReadAllText));

        var rows = new List<Row>();
        foreach (var zone in zones.Values.OrderBy(z => z.Path, StringComparer.OrdinalIgnoreCase)) {
            foreach (var trigger in zone.Triggers) {
                var teleports = trigger.m_results?.m_results?.OfType<ResTeleport>().ToList() ?? [];
                if (teleports.Count == 0) {
                    continue;
                }

                string name = trigger.m_triggerName;
                if (NamesQuest(trigger.m_requirements)) {
                    QuestLinked.Add((zone.Path, name));
                }

                var res = teleports[0];
                string destZone = res.m_destinationZone;
                string destLoc = res.m_destinationLoc;
                var source = "zone file";
                if (string.IsNullOrEmpty(destZone) && stored.TryGetValue((zone.Path.ToLowerInvariant(), name), out var s) && !string.IsNullOrEmpty(s.Zone)) {
                    (destZone, destLoc, source) = (s.Zone, s.Loc, "stored");
                }

                rows.Add(Judge(zone, name, source, destZone, destLoc, zones, extraText));
            }
        }

        rows.AddRange(CheckObjects(game, server, zones, stored, extraText));
        ExactLinks(rows, zones, outDir);

        using (var csv = new StreamWriter(Path.Combine(outDir, "teleports.csv"), false, new UTF8Encoding(true))) {
            csv.WriteLine("zone,trigger,source,destZone,destLoc,verdict,note");
            foreach (var r in rows) {
                csv.WriteLine(string.Join(",", new[] { r.Zone, r.Trigger, r.Source, r.DestZone, r.DestLoc, r.Verdict, r.Note }.Select(Csv)));
            }
        }

        var summary = new StringBuilder();
        summary.AppendLine($"{rows.Count} teleport triggers in {zones.Count} zones.");
        foreach (var g in rows.GroupBy(r => r.Verdict + (r.Verdict == "no-dest" ? " / " + r.Note : "")).OrderByDescending(g => g.Count())) {
            summary.AppendLine($"{g.Count(),6}  {g.Key}");
        }

        summary.AppendLine();
        summary.AppendLine("By world (not ok):");
        foreach (var g in rows.Where(r => r.Verdict != "ok" && !(r.Verdict == "no-dest" && r.Note != "NONE"))
                     .GroupBy(r => r.Zone.Split('/')[0]).OrderByDescending(g => g.Count())) {
            summary.AppendLine($"{g.Count(),6}  {g.Key}");
        }

        File.WriteAllText(Path.Combine(outDir, "summary.txt"), summary.ToString());
        Console.Write(summary);

        return 0;
    }

    private static Row Judge(ZoneFiles zone, string name, string source, string destZone, string destLoc,
                             Dictionary<string, ZoneFiles> zones, string extraText) {
        Row Make(string verdict, string note) => new(zone.Path, name, source, destZone ?? "", destLoc ?? "", verdict, note);

        if (string.IsNullOrEmpty(destZone)) {
            var inside = zone.Path.Contains("/Interiors/", StringComparison.OrdinalIgnoreCase);
            if (extraText.Contains(name, StringComparison.Ordinal) && extraText.Contains(Leaf(zone.Path), StringComparison.OrdinalIgnoreCase)) {
                return Make("no-dest", "server data file");
            }

            if (Regex.IsMatch(zone.Path, "Housing|/House|_House", RegexOptions.IgnoreCase)) {
                return Make("no-dest", "house exit");
            }

            if (Regex.IsMatch(zone.Path, "Battleground|BMH|Raid|Treasure", RegexOptions.IgnoreCase)) {
                return Make("no-dest", "raid/arena/tower rules");
            }

            if (inside) {
                return Make("no-dest", name.Contains("Exit", StringComparison.OrdinalIgnoreCase) ? "interior way out" : "interior: forward or way out");
            }

            // A teleport that belongs to a quest goes to the zone of that quest's step under way (ResTeleportHandler).
            if (QuestLinked.Contains((zone.Path, name)) || Regex.IsMatch(name, @"[A-Z]{2,4}(?:-[A-Za-z0-9]+){2,4}")) {
                return Make("no-dest", "quest step");
            }

            return Make("no-dest", "NONE");
        }

        if (!zones.TryGetValue(destZone, out var dest)) {
            return Make("bad-zone", "the game has no such zone");
        }

        if (string.IsNullOrEmpty(destLoc)) {
            return Make("ok", "arrival spot");
        }

        var coords = destLoc.Split(',');
        if (coords.Length >= 3 && float.TryParse(coords[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
            && float.TryParse(coords[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
            && float.TryParse(coords[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)) {
            // A pad in the same zone that lands beside its own pad ("TeleToMid03" at "LocationFromMid03").
            if (string.Equals(destZone, zone.Path, StringComparison.OrdinalIgnoreCase) && Key(name) is { } key
                && dest.Spots.FirstOrDefault(sp => FromKey(sp.Name) == key) is { } own
                && (own.X - x) * (own.X - x) + (own.Y - y) * (own.Y - y) + (own.Z - z) * (own.Z - z) < 100 * 100) {
                return Make("self-landing", $"lands at {own.Name}");
            }

            return Make("ok", "coordinates");
        }

        if (string.Equals(destLoc, "Start", StringComparison.OrdinalIgnoreCase) || dest.Spots.Any(sp => sp.Name == destLoc)) {
            return Make("ok", "named spot");
        }

        return Make("bad-spot", $"{destZone} has no spot {destLoc}");
    }

    /// <summary>
    /// The objects a player presses X at to travel: every placed object whose template has a teleport result, a teleport
    /// or portal name, or a teleporter icon. Each is resolved as InteractDoorTeleportComponent does: its own result,
    /// the stored teleports under its zone tag or name, the server's data files, the quest that shows it, or a "go to"
    /// step showing its icon. Rows have source "object".
    /// </summary>
    private static List<Row> CheckObjects(string game, string server, Dictionary<string, ZoneFiles> zones,
                                          Dictionary<(string, string), (string Zone, string Loc)> stored, string extraText) {
        // Which placed objects each zone has (template id, zone tag).
        var placed = new List<(string Zone, ulong Template, string Tag)>();
        foreach (var wad in Directory.GetFiles(game, "*.wad")) {
            var file = Path.GetFileNameWithoutExtension(wad);
            var path = file.Replace('-', '/');
            if (!zones.ContainsKey(path)) {
                continue;
            }

            foreach (var (_, d) in WadEntries(wad, n => n == "gamedata.bin")) {
                foreach (var o in Read<WizZoneData>(d)?.m_objectList ?? []) {
                    if (o is not null && o.m_templateID != 0) {
                        placed.Add((path, o.m_templateID.Full, (string) o.m_zoneTag));
                    }
                }
            }
        }

        var wanted = placed.Select(p => p.Template).ToHashSet();
        var templates = new Dictionary<ulong, GameObjectTemplate>();
        foreach (var (_, d) in WadEntries(Path.Combine(game, "Root.wad"), n => n.StartsWith("ObjectData/", StringComparison.Ordinal))) {
            try {
                if (Read<GameObjectTemplate>(d) is { } t && wanted.Contains((ulong) t.m_templateID)) {
                    templates[(ulong) t.m_templateID] = t;
                }
            }
            catch {
                // Not a game object template.
            }
        }

        // From the server's quests: pictures of "go to" steps, and the objects quests show when they start.
        var wayPictures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var shownByQuests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var json in Directory.GetFiles(Path.Combine(server, "spiraldb-extra", "QuestTemplates"), "*.json")) {
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(json));
                foreach (var goal in doc.RootElement.TryGetProperty("m_goals", out var gs) && gs.ValueKind == JsonValueKind.Array ? gs.EnumerateArray() : default) {
                    if (Str(goal, "m_goalType") == "GOAL_TYPE_WAYPOINT" && Str(goal, "m_displayImage1") is { Length: > 0 } pic) {
                        wayPictures.Add(pic);
                    }
                }

                if (doc.RootElement.TryGetProperty("m_startResults", out var sr) && sr.ValueKind == JsonValueKind.Object
                    && sr.TryGetProperty("m_results", out var list) && list.ValueKind == JsonValueKind.Array) {
                    foreach (var r in list.EnumerateArray()) {
                        if (Str(r, "m_dynaModClientTag") is { Length: > 0 } tag) {
                            shownByQuests.Add(tag.Replace(" instance", ""));
                        }
                    }
                }
            }
            catch {
                // Not a quest file.
            }
        }

        var rows = new List<Row>();
        foreach (var (zone, id, tag) in placed) {
            if (!templates.TryGetValue(id, out var t)) {
                continue;
            }

            string name = t.m_objectName;
            string icon = t.m_sIcon;
            var options = t.m_behaviors?.OfType<InteractableBehaviorTemplate>().SelectMany(b => b.m_interactOptions ?? []).Where(o => o is not null).ToList() ?? [];
            if (options.Count == 0) {
                continue;
            }

            var teleport = options.OfType<InteractStateOptionTemplate>().SelectMany(o => o.m_results?.m_results ?? []).OfType<ResTeleport>().FirstOrDefault();
            var looksLikeTravel = teleport is not null
                || Regex.IsMatch(name ?? "", "Teleport|Portal", RegexOptions.IgnoreCase)
                || Regex.IsMatch(icon ?? "", "Teleport|Portal", RegexOptions.IgnoreCase);
            var byPicture = !string.IsNullOrEmpty(icon) && wayPictures.Contains(icon);
            if (!looksLikeTravel && !byPicture) {
                continue;
            }

            var label = string.IsNullOrEmpty(tag) ? name : tag;
            string destZone = teleport?.m_destinationZone;
            string destLoc = teleport?.m_destinationLoc;
            var source = "object";
            if (string.IsNullOrEmpty(destZone)) {
                foreach (var candidate in new[] { tag, tag?.Replace(" instance", ""), name }.Where(c => !string.IsNullOrEmpty(c))) {
                    if (stored.TryGetValue((zone.ToLowerInvariant(), candidate), out var s) && !string.IsNullOrEmpty(s.Zone)) {
                        (destZone, destLoc, source) = (s.Zone, s.Loc, "object, stored");
                        break;
                    }
                }
            }

            if (!string.IsNullOrEmpty(destZone)) {
                var row = Judge(zones[zone], label, source, destZone, destLoc, zones, extraText);
                rows.Add(row);
                continue;
            }

            string how = extraText.Contains(name ?? "\u0000", StringComparison.Ordinal) ? "server data file"
                : shownByQuests.Contains((tag ?? "").Replace(" instance", "")) || shownByQuests.Contains(name ?? "") ? "quest shows it"
                : byPicture ? "quest step picture"
                : "NONE";
            rows.Add(new Row(zone, label, source, "", "", "no-dest", how));
        }

        Console.WriteLine($"{rows.Count} Press X travel objects checked.");
        return rows;
    }

    /// <summary>
    /// Where a destination-less way leads, from the game's own data only:
    ///   from-spot  another zone has an arrival spot named for this zone ("From_PrincessHovel" in Yakhal Mountain for the
    ///              Princess's Hovel), so a way out of this zone lands there;
    ///   way-in     another zone's way names this zone as its destination, so this zone's way is the way back to it.
    /// A way gets a place only when exactly one zone qualifies. Writes exact-links.csv and prints the counts.
    /// </summary>
    private static void ExactLinks(List<Row> rows, Dictionary<string, ZoneFiles> zones, string outDir) {
        // Zone -> the zones with a spot named for it.
        var fromSpots = new Dictionary<string, List<(string Zone, string Spot)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in zones.Values) {
            foreach (var spot in target.Spots) {
                if (FromKey(spot.Name) is not { Length: >= 4 } key) {
                    continue;
                }

                foreach (var source in zones.Values) {
                    if (source == target || !string.Equals(source.Path.Split('/')[0], target.Path.Split('/')[0], StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    var leaf = Norm(Regex.Replace(Leaf(source.Path), @"^[A-Za-z]{2,3}_Z\d+[A-Za-z]?\d*_?(I\d+_)?", ""));
                    if (leaf.Length >= 4 && (leaf == key || leaf == key + "s" || key == leaf + "s")) {
                        if (!fromSpots.TryGetValue(source.Path, out var list)) {
                            fromSpots[source.Path] = list = [];
                        }
                        list.Add((target.Path, spot.Name));
                    }
                }
            }
        }

        // Zone -> the zones whose ways lead into it.
        var waysIn = rows.Where(r => !string.IsNullOrEmpty(r.DestZone) && !string.Equals(r.DestZone, r.Zone, StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => r.DestZone, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Zone).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), StringComparer.OrdinalIgnoreCase);

        var noDest = rows.Where(r => r.Verdict == "no-dest").ToList();
        int byFrom = 0, byWayIn = 0;
        using var csv = new StreamWriter(Path.Combine(outDir, "exact-links.csv"), false, new UTF8Encoding(true));
        csv.WriteLine("zone,way,how,destZone,destSpot,ruleBefore");
        foreach (var r in noDest) {
            if (fromSpots.TryGetValue(r.Zone, out var spots) && spots.Select(s => s.Zone).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1) {
                byFrom++;
                csv.WriteLine(string.Join(",", new[] { r.Zone, r.Trigger, "from-spot", spots[0].Zone, spots[0].Spot, r.Note }.Select(Csv)));
            }
            else if (waysIn.TryGetValue(r.Zone, out var sources) && sources.Count == 1) {
                byWayIn++;
                csv.WriteLine(string.Join(",", new[] { r.Zone, r.Trigger, "way-in", sources[0], "", r.Note }.Select(Csv)));
            }
        }

        Console.WriteLine($"Exact links for {noDest.Count} destination-less ways: {byFrom} by a spot named for their zone, {byWayIn} by the one way into their zone.");
    }

    private static readonly HashSet<(string, string)> QuestLinked = [];

    private static bool NamesQuest(RequirementList list)
        => (list?.m_requirements ?? []).Any(r => r is ReqHasGoal or ReqHasQuest || r is ReqHasEntry e && !string.IsNullOrEmpty((string) e.m_questName)
            || r is RequirementList nested && NamesQuest(nested));

    private static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Norm(string s) => new([.. (s ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    private static string Key(string teleporter) {
        foreach (var p in new[] { "TeleportTo_", "TeleportTo", "TeleTo_", "TeleTo", "To_" }) {
            if (teleporter.StartsWith(p, StringComparison.OrdinalIgnoreCase) && Norm(teleporter[p.Length..]) is { Length: >= 3 } k) {
                return k;
            }
        }

        return null;
    }

    private static string FromKey(string spot) {
        foreach (var p in new[] { "Target location-From", "Target location From", "TargetLocation-From", "LocationFrom_", "LocationFrom", "From_", "From" }) {
            if (spot.StartsWith(p, StringComparison.OrdinalIgnoreCase)) {
                return Norm(spot[p.Length..]);
            }
        }

        return null;
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Csv(string s) => s is null ? "" : s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    private static T Read<T>(byte[] data) where T : PropertyClass
        => data is not null && new BindSerializer().Deserialize<T>(data, 1, out var r) ? r : null;

    private static IEnumerable<(string Name, byte[] Data)> WadEntries(string path, Func<string, bool> wanted) {
        using var f = File.OpenRead(path);
        using var r = new BinaryReader(f);
        if (Encoding.ASCII.GetString(r.ReadBytes(5)) != "KIWAD") {
            yield break;
        }

        var version = r.ReadUInt32();
        var count = r.ReadUInt32();
        if (version >= 2) {
            r.ReadByte();
        }

        var entries = new List<(string Name, uint Offset, uint Size, uint ZSize, bool Compressed)>();
        for (var i = 0; i < count; i++) {
            var offset = r.ReadUInt32();
            var size = r.ReadUInt32();
            var zsize = r.ReadUInt32();
            var compressed = r.ReadByte() != 0;
            r.ReadUInt32();
            var nameLength = r.ReadInt32();
            var name = Encoding.Latin1.GetString(r.ReadBytes(nameLength)).TrimEnd('\0');
            entries.Add((name, offset, size, zsize, compressed));
        }

        foreach (var e in entries.Where(e => wanted(e.Name))) {
            f.Position = e.Offset;
            var raw = r.ReadBytes((int) (e.Compressed ? e.ZSize : e.Size));
            if (e.Compressed) {
                using var z = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
                using var o = new MemoryStream();
                z.CopyTo(o);
                raw = o.ToArray();
            }

            yield return (e.Name, raw);
        }
    }
}
