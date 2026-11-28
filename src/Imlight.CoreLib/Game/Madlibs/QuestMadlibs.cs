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
 *
 * ========================================================================
 * QUEST MADLIBS
 * ========================================================================
 * 
 * PURPOSE:
 * Manages "Madlibs" for quests and goals, providing dynamic text
 * generation based on quest and goal templates and player progress.
 * 
 * USAGE EXAMPLE:
 * var questMadlib = QuestMadlibs.GetMadLibForQuest(questTemplate);
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 08/21/2026
 */

using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.WizardData.Collections;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Imlight.CoreLib.Game.Madlibs;

internal static class QuestMadlibs {

    internal static MadlibBlock GetMadLibForQuest(QuestTemplate quest)
        => new() {
            m_madlibs = [
        new MadlibArgT_ByteString {
                        m_madlibToken = "NAME",
                        m_madlibArgument = quest.m_questTitle
                    },
                    new MadlibArgT_ByteString {
                        m_madlibToken = "LEVEL",
                        m_madlibArgument = quest.m_questLevel.ToString()
                    },
        ],
            m_blockToken = "QUEST"
        };

    /// <summary>
    /// How many kills, items or uses a tallied goal needs. A defeat goal keeps its count in m_bountyTotal:
    /// its tally counter's m_count is 0 in most quests ("Pesky Pirates" needs 3 Skeletal Pirates, not 0).
    /// A goal that names no count needs one.
    /// </summary>
    internal static int GetGoalTotal(GoalTemplate gTemplate) {
        var total = gTemplate is BountyGoalTemplate { m_bountyTotal: > 0 } bounty
            ? bounty.m_bountyTotal
            : gTemplate.m_tallyCounter?.m_count ?? 0;

        return Math.Max(total, 1);
    }

    internal static MadlibBlock GetAppropriateMadlibBlockForGoal(GoalTemplate gTemplate, GoalInstance gInstance)
        => gTemplate.m_goalType switch {
            GOAL_TYPE.GOAL_TYPE_WAYPOINT => GetMadlibBlockForWaypointGoal(gTemplate),
            GOAL_TYPE.GOAL_TYPE_PERSONA => GetMadlibBlockForPersonaGoal(gTemplate),
            GOAL_TYPE.GOAL_TYPE_BOUNTY 
                or GOAL_TYPE.GOAL_TYPE_BOUNTYCOLLECT 
                or GOAL_TYPE.GOAL_TYPE_USAGE 
                    => GetMadlibBlockForTalliedGoal(gTemplate, gInstance),
            _ => new MadlibBlock()
        };

    private static MadlibBlock GetMadlibBlockForWaypointGoal(GoalTemplate gTemplate)
        => new() {
            m_madlibs = [
                new MadlibArgT_ByteString {
                    m_madlibToken = "NAME",
                    m_madlibArgument = gTemplate.m_goalTitle
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "LOCATION",
                    m_madlibArgument = gTemplate.m_locationName
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "TALLYTEXT",
                    m_madlibArgument = gTemplate.m_tallyCounter?.m_descriptor ?? string.Empty
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "TALLYTEXT2",
                    m_madlibArgument = gTemplate.m_tallyCounter?.m_descriptor2 ?? string.Empty
                },
            ],
            m_blockToken = "GOAL"
        };

    private static MadlibBlock GetMadlibBlockForPersonaGoal(GoalTemplate gTemplate) {
        string firstName = string.Empty;
        string lastName = string.Empty;
        string title = string.Empty;
        string nickname = string.Empty;
        string nameFormat = null;

        if (gTemplate.m_dialogList is ActorDialogList dialogList) {
            var completionDialogEntry = dialogList.m_dialogs
                .FirstOrDefault(de => de.m_dialogTag == "Completion");

            // Retail sends the Completion dialog's own NPC madlib block keys;
            // the blocks are ordered to match the entries.
            var npcBlock = completionDialogEntry?.m_madlibs?.FirstOrDefault()?.m_madlibBlock;
            if (npcBlock is not null) {
                firstName = GetStringArgument(npcBlock, "FIRSTNAME") ?? firstName;
                lastName = GetStringArgument(npcBlock, "LASTNAME") ?? lastName;
                title = GetStringArgument(npcBlock, "TITLE") ?? title;
                nickname = GetStringArgument(npcBlock, "NICKNAME") ?? nickname;
                nameFormat = GetStringArgument(npcBlock, "FULLNAME");
            }
            else {
                // Fallback: resolve the display name from the entry's actor template.
                var templateId = completionDialogEntry?.m_dialogEntries
                    ?.FirstOrDefault()?.m_actorTemplateID ?? 0;

                (firstName, lastName) = NameKeysOfTemplate(templateId);
            }
        }

        // No Completion dialog names the NPC ("I'm With the Band" has none, so its "Talk To" showed no
        // name): take the NPC the goal itself names, else one of the goal's other dialogs.
        if (string.IsNullOrEmpty(firstName) && nameFormat is null) {
            (firstName, lastName) = NameKeysOfTemplate(TemplateOfPersona((gTemplate as PersonaGoalTemplate)?.m_personaName));
        }

        if (string.IsNullOrEmpty(firstName) && nameFormat is null && gTemplate.m_dialogList is ActorDialogList otherDialogs) {
            var templateId = otherDialogs.m_dialogs
                .SelectMany(d => d.m_dialogEntries ?? [])
                .Select(e => e?.m_actorTemplateID ?? 0)
                .FirstOrDefault(id => id != 0);
            (firstName, lastName) = NameKeysOfTemplate(templateId);
        }

        var madLibs = new MadlibBlock() {
            m_madlibs = [
                new MadlibArgT_ByteString {
                    m_madlibToken = "NAME",
                    m_madlibArgument = gTemplate.m_goalTitle
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "LOCATION",
                    m_madlibArgument = gTemplate.m_locationName
                },
                ..GetTallyArguments(gTemplate),
                new MadlibArgT_ByteString {
                    m_madlibToken = "FIRSTNAME",
                    m_madlibArgument = firstName
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "LASTNAME",
                    m_madlibArgument = lastName
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "TITLE",
                    m_madlibArgument = title
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "NICKNAME",
                    m_madlibArgument = nickname
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "FULLNAME",
                    m_madlibArgument = GetGoalNameFormat(nameFormat, lastName)
                }
            ],
            m_blockToken = "GOAL"
        };

        return madLibs;
    }

    /// <summary>
    /// The first and last name keys of an NPC template's display name. A name the game does not split into a first and
    /// a last name (one word, or parts the name table lacks) is all first name, which the quest book shows whole.
    /// </summary>
    private static (string First, string Last) NameKeysOfTemplate(ulong templateId) {
        if (templateId == 0 || CoreObjectFactory.GetCoreTemplate(templateId) is not GameObjectTemplate npcTemplate) {
            return (string.Empty, string.Empty);
        }

        string fullName = npcTemplate.m_displayName;
        if (string.IsNullOrEmpty(fullName)) {
            return StandInNameKeys(npcTemplate);
        }

        var (first, last) = Locale.GetEnglishNameKeys(fullName);

        return string.IsNullOrEmpty(first) ? (fullName ?? string.Empty, string.Empty) : (first, last);
    }

    private static readonly System.Text.RegularExpressions.Regex s_standInMark
        = new(@"[-_]?Stand-?In(?=$|[-_])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly ConcurrentDictionary<ulong, (string First, string Last)> s_standInNames = new();

    /// <summary>
    /// The name keys of the character a nameless stand-in plays. The game gives stand-ins (1,100 of them) no name of
    /// their own: AZ-Raptor-Warrior-F_StandIn is AZ-Raptor-Warrior-F, AZ-Standin-YacateFarwalker is the line "Yacate
    /// Farwalker" (Yacate's lines in "This Is the Way the World Ends" showed no name).
    /// </summary>
    private static (string First, string Last) StandInNameKeys(GameObjectTemplate template) {
        ulong templateId = template.m_templateID;
        string objectName = template.m_objectName;
        if (string.IsNullOrEmpty(objectName)) {
            return (string.Empty, string.Empty);
        }

        if (!s_standInMark.IsMatch(objectName)) {
            return s_standInNames.GetOrAdd(templateId, _ => StandInOfNamelessKeys(templateId, objectName));
        }

        return s_standInNames.GetOrAdd(templateId, _ => {
            // The stand-in of an object, named for it.
            var played = s_standInMark.Replace(objectName, "");
            if (TemplatesByFileName().GetValueOrDefault(played) is var playedId and not 0 && playedId != templateId) {
                var keys = NameKeysOfTemplate(playedId);
                if (!string.IsNullOrEmpty(keys.First)) {
                    return keys;
                }
            }

            // A stand-in named for a character: its words (the world's code and single letters left out) are the name.
            var words = played.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length > 1 && w.Any(char.IsLower))
                .Select(w => System.Text.RegularExpressions.Regex.Replace(w, "(?<=[a-z])(?=[A-Z])", " "));
            var key = Locale.KeyOf(string.Join(' ', words));
            if (key is null) {
                return (string.Empty, string.Empty);
            }

            var (first, last) = Locale.GetEnglishNameKeys(key);
            return string.IsNullOrEmpty(first) ? (key, string.Empty) : (first, last);
        });
    }

    /// <summary>
    /// The name keys of a nameless NPC that has a named stand-in of the same character: WC_Malistaire_NPC (the speaker
    /// in "Nightside", Death School) has no name, WC_StandIn_Malistaire is "Malistaire Drake". Without it his lines
    /// showed no name. Empty when no such stand-in has a name.
    /// </summary>
    private static (string First, string Last) StandInOfNamelessKeys(ulong templateId, string objectName) {
        var parts = objectName.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count < 2) {
            return (string.Empty, string.Empty);
        }

        // The world code first (WC, DS, KM), then the character; "NPC", "NPC01" and the like say nothing about who.
        var world = parts[0];
        var core = parts.Skip(1)
            .Where(p => !System.Text.RegularExpressions.Regex.IsMatch(p, @"^NPC\d*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .ToList();
        if (core.Count == 0 || !core.Any(p => p.Any(char.IsLower))) {
            return (string.Empty, string.Empty);
        }

        var byFile = TemplatesByFileName();
        // File names are matched ignoring case, so this also finds WC-Standin-... spellings.
        foreach (var sep in new[] { "_", "-" }) {
            var name = string.Join(sep, new[] { world, "StandIn" }.Concat(core));
            if (byFile.GetValueOrDefault(name) is var id and not 0 && id != templateId
                && CoreObjectFactory.GetCoreTemplate(id) is GameObjectTemplate standIn
                && !string.IsNullOrEmpty(standIn.m_displayName)) {
                return NameKeysOfTemplate(id);
            }
        }

        return (string.Empty, string.Empty);
    }

    private static readonly ConcurrentDictionary<string, uint> s_personaTemplates = new(StringComparer.Ordinal);

    /// <summary>
    /// The NPC who says a dialog line: its persona's NPC, or the line's actor template ID when it names no persona.
    /// The two can differ: Pesky Pirates' offer is Olivia Dawnwillow's persona with Ceren Nightchant's template.
    /// </summary>
    public static ulong SpeakerTemplateOf(string personaName, ulong actorTemplateId) {
        ulong personaTemplate = TemplateOfPersona(personaName);
        return personaTemplate != 0 ? personaTemplate : actorTemplateId;
    }

    /// <summary>The NPC who offers a quest: the speaker of its first "Prep" line, or 0.</summary>
    public static ulong GiverTemplateOf(QuestTemplate quest) {
        // The Manager's Quest Editor can name another giver, or none (the quest starts by itself).
        if (Imlight.CoreLib.Game.Quests.QuestOptions.StartsByItself(quest?.m_questName)) {
            return 0;
        }

        if (Imlight.CoreLib.Game.Quests.QuestOptions.GiverOf(quest?.m_questName) is > 0 and var giver) {
            return giver;
        }

        return PrepSpeakerOf(quest);
    }

    /// <summary>The speaker of a quest's first "Prep" line, or 0: the giver as the quest's own data has it.</summary>
    public static ulong PrepSpeakerOf(QuestTemplate quest) {
        var entry = (quest?.m_dialogList as ActorDialogList)?.m_dialogs?
            .FirstOrDefault(d => d.m_dialogTag == "Prep")?.m_dialogEntries?.FirstOrDefault();
        return entry switch {
            null => 0,
            NPCDialogEntry npcEntry => SpeakerTemplateOf(npcEntry.m_personaName, npcEntry.m_actorTemplateID),
            _ => entry.m_actorTemplateID,
        };
    }

    /// <summary>
    /// The template of the NPC a persona goal names: its object name, or the object name plus "_Persona"
    /// (GH-HERO-NPC01_Persona is ObjectData/GH/GH-HERO-NPC01.xml). 0 when no template has that name.
    /// </summary>
    private static uint TemplateOfPersona(string personaName) {
        if (string.IsNullOrEmpty(personaName)) {
            return 0;
        }

        return s_personaTemplates.GetOrAdd(personaName, name => {
            const string suffix = "_Persona";
            var objectName = name.EndsWith(suffix, StringComparison.Ordinal) ? name[..^suffix.Length] : name;

            if (TemplatesByFileName().GetValueOrDefault(objectName) is var id and not 0) {
                return id;
            }

            // Vassek Shadowspite's file is CL_STORM_NPC01.xml; his quests ask for CL-STORM-NPC01_Persona.
            var other = Imlight.CoreLib.Game.Quests.PersonaName.OtherSpelling(objectName);
            return other.Length > 0 && TemplatesByFileName().GetValueOrDefault(other) is var otherId and not 0
                ? otherId
                : TemplateOfObjectInFile(objectName);
        });
    }

    /// <summary>
    /// An NPC whose object name is longer than its file's: WC-ST05-NPC05-OK (Anna Flamewright, Oil Rush) is
    /// ObjectData/WC/WC-ST05-NPC05.xml. The longest file name the object name starts with, when that file's object
    /// has the name; 0 otherwise. Without it the quest book said "Talk to WC-ST05-NPC05-OK_Persona".
    /// </summary>
    private static uint TemplateOfObjectInFile(string objectName) {
        var byFile = TemplatesByFileName();
        for (var length = objectName.Length - 1; length >= 4; length--) {
            if (!byFile.TryGetValue(objectName[..length], out var id)) {
                continue;
            }

            return CoreObjectFactory.GetCoreTemplate(id) is GameObjectTemplate template
                && string.Equals((string) template.m_objectName, objectName, StringComparison.OrdinalIgnoreCase) ? id : 0;
        }

        return 0;
    }

    private static readonly object s_fileNamesLock = new();
    private static System.Collections.Generic.Dictionary<string, uint> s_templatesByFileName;

    // Every template by its file's name without the folder and ".xml", the first one in the manifest when two share a
    // name. Built once: a scan of all 137,000 templates for each persona held Ravenwood's NPCs ~4 s after a start.
    /// <summary>True when an object file of the game has this name (CL_STORM_NPC01, not CL-STORM-NPC01).</summary>
    internal static bool HasObjectFile(string name) => !string.IsNullOrEmpty(name) && TemplatesByFileName().ContainsKey(name);

    private static System.Collections.Generic.Dictionary<string, uint> TemplatesByFileName() {
        if (Volatile.Read(ref s_templatesByFileName) is { } known) {
            return known;
        }

        lock (s_fileNamesLock) {
            if (s_templatesByFileName is { } built) {
                return built;
            }

            var byName = new System.Collections.Generic.Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            var templates = CoreObjectFactory.TemplateManifest?.m_serializedTemplates;
            if (templates is null) {
                return byName;
            }

            foreach (var location in templates) {
                var path = (string) location?.m_filename;
                if (path is null || !path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                var name = path[(path.LastIndexOf('/') + 1)..^4];
                byName.TryAdd(name, location.m_id);
            }

            Volatile.Write(ref s_templatesByFileName, byName);

            return byName;
        }
    }

    private static readonly object s_speakerLock = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ActorDialog, object> s_namedDialogs = [];

    /// <summary>
    /// Gives the speakers of a dialog that names nobody (our built quests, and game quests copied without it) what the
    /// game's own dialogs carry: the NPC's name format, its portrait, and an NPC madlib block per persona, keyed by the
    /// persona name's hash. Without them the dialog showed no name and some other NPC's picture (Llewella Corey in "About
    /// the Astrals"; an Underway line of Olivia Dawnwillow's showed a guard).
    /// </summary>
    internal static void NameDialogSpeakers(ActorDialog dialog) {
        if (dialog?.m_dialogEntries is null || s_namedDialogs.TryGetValue(dialog, out _)) {
            return;
        }

        lock (s_speakerLock) {
            if (!s_namedDialogs.TryAdd(dialog, null)) {
                return;
            }

            if (dialog.m_madlibs is { Count: > 0 }) {
                return;
            }

            var madlibs = new System.Collections.Generic.List<ActorMadlib>();

            foreach (var entry in dialog.m_dialogEntries.OfType<NPCDialogEntry>().Where(e => e.m_nameSTKey.IsEmpty)) {
                // A line the game names itself (m_nameOverride, a key of its name tables: "Old Judd", "Gamma") keeps that
                // name; giving it a persona's name over it named Old Judd for whoever else shows his picture.
                if (HasGameName(entry.m_nameOverride)) {
                    continue;
                }

                // The persona says who speaks; the actor template ID can be another NPC's ("pesky Skeletal Pirates" is
                // Olivia Dawnwillow's persona with Ceren Nightchant's template).
                ulong templateId = SpeakerTemplateOf(entry.m_personaName, entry.m_actorTemplateID);

                // A line whose picture is another NPC's is that NPC's: "Quests marked with a star..." shows Gamma but
                // names Ceren Nightchant's persona. The picture's own persona speaks it instead.
                if (!string.IsNullOrEmpty(entry.m_picture)
                    && PersonaOfPicture(entry.m_picture) is { } pictured
                    && pictured != (string) entry.m_personaName
                    && (templateId == 0 || (CoreObjectFactory.GetCoreTemplate(templateId) as GameObjectTemplate)?.m_sIcon is { IsEmpty: false } icon
                        && (string) icon != (string) entry.m_picture)) {
                    entry.m_personaName = pictured;
                    templateId = TemplateOfPersona(pictured);
                }

                // The speaker's own portrait, named or not: a line with none kept the one before's on screen, so
                // Malistaire's lines in "Nightside" wore Dworgyn's face.
                if (string.IsNullOrEmpty(entry.m_picture)
                    && CoreObjectFactory.GetCoreTemplate(templateId) is GameObjectTemplate npc
                    && !string.IsNullOrEmpty(npc.m_sIcon)) {
                    entry.m_picture = npc.m_sIcon;
                }

                var (first, last) = NameKeysOfTemplate(templateId);
                if (string.IsNullOrEmpty(first)) {
                    continue;
                }

                string format = string.IsNullOrEmpty(last) ? "NPCFormats_First_Only" : "NPCFormats_First_Last";
                entry.m_nameSTKey = format;

                string persona = entry.m_personaName;
                if (string.IsNullOrEmpty(persona)) {
                    continue;
                }

                uint index = Imcodec.Cryptography.StringHash.Compute(persona);
                if (madlibs.Any(m => m?.m_index == index)) {
                    continue;
                }

                madlibs.Add(new ActorMadlib {
                    m_index = index,
                    m_madlibBlock = new MadlibBlock {
                        m_madlibs = [
                            new MadlibArgT_ByteString { m_madlibToken = "FIRSTNAME", m_madlibArgument = first },
                            new MadlibArgT_ByteString { m_madlibToken = "LASTNAME", m_madlibArgument = last },
                            new MadlibArgT_ByteString { m_madlibToken = "TITLE", m_madlibArgument = string.Empty },
                            new MadlibArgT_ByteString { m_madlibToken = "NICKNAME", m_madlibArgument = string.Empty },
                            new MadlibArgT_ByteString { m_madlibToken = "FULLNAME", m_madlibArgument = format },
                        ],
                        m_blockToken = "NPC"
                    }
                });
            }

            if (madlibs.Count > 0) {
                dialog.m_madlibs = madlibs;
            }
        }
    }

    private static bool HasGameName(string nameKey)
        => !string.IsNullOrEmpty(nameKey) && !string.IsNullOrEmpty(Locale.GetEnglishName(nameKey));

    private static Dictionary<string, string> s_picturePersonas;

    /// <summary>
    /// The persona whose lines show this picture most of the time across all quests (Art_Portrait_Gamma is
    /// WC-HUB-NPC07_Persona), or null when no line with a persona shows it.
    /// </summary>
    private static string PersonaOfPicture(string picture) {
        var map = LazyInitializer.EnsureInitialized(ref s_picturePersonas, () => {
            var counts = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            void Count(ActorDialogListBase list) {
                foreach (var entry in (list as ActorDialogList)?.m_dialogs?.SelectMany(d => d?.m_dialogEntries ?? []).OfType<NPCDialogEntry>() ?? []) {
                    string pic = entry.m_picture, persona = entry.m_personaName;
                    if (string.IsNullOrEmpty(pic) || string.IsNullOrEmpty(persona)) {
                        continue;
                    }

                    if (!counts.TryGetValue(pic, out var byPersona)) {
                        counts[pic] = byPersona = new Dictionary<string, int>(StringComparer.Ordinal);
                    }

                    byPersona[persona] = byPersona.GetValueOrDefault(persona) + 1;
                }
            }

            foreach (var quest in QuestTemplateCollection.GetAllQuests().Where(q => q is not null)) {
                Count(quest.m_dialogList);
                foreach (var goal in quest.m_goals ?? []) {
                    Count(goal?.m_dialogList);
                }
            }

            // A picture several NPCs share (a plain townsperson's) belongs to none of them: only one persona showing it
            // at least two times in three counts.
            return counts
                .Select(p => (Picture: p.Key, Top: p.Value.MaxBy(c => c.Value), Total: p.Value.Values.Sum()))
                .Where(p => p.Top.Value * 3 >= p.Total * 2)
                .ToDictionary(p => p.Picture, p => p.Top.Key, StringComparer.OrdinalIgnoreCase);
        });

        return map.GetValueOrDefault(picture);
    }

    private static MadlibArgT_ByteString[] GetTallyArguments(GoalTemplate gTemplate)
        => gTemplate.m_tallyCounter is null ? [] : [
            new MadlibArgT_ByteString {
                m_madlibToken = "TALLYTEXT",
                m_madlibArgument = gTemplate.m_tallyCounter.m_descriptor
            },
            new MadlibArgT_ByteString {
                m_madlibToken = "TALLYTEXT2",
                m_madlibArgument = gTemplate.m_tallyCounter.m_descriptor2
            },
        ];

    private static string GetGoalNameFormat(string npcNameFormat, string lastName) {
        // The goal variant of a name format is the NPC's own format with "Goal_" after the prefix.
        const string prefix = "NPCFormats_";
        if (npcNameFormat is not null && npcNameFormat.StartsWith(prefix, StringComparison.Ordinal)) {
            return string.Concat(prefix, "Goal_", npcNameFormat.AsSpan(prefix.Length));
        }

        return string.IsNullOrEmpty(lastName) ? "NPCFormats_Goal_First_Only" : "NPCFormats_Goal_First_Last";
    }

    private static string GetStringArgument(MadlibBlock block, string token)
        => block.m_madlibs?.OfType<MadlibArgT_ByteString>()
            .FirstOrDefault(arg => arg.m_madlibToken == token)?.m_madlibArgument;

    private static MadlibBlock GetMadlibBlockForTalliedGoal(GoalTemplate gTemplate, GoalInstance gInstance)
        => new() {
            m_madlibs = [
                new MadlibArgT_ByteString {
                    m_madlibToken = "NAME",
                    m_madlibArgument = gTemplate.m_goalTitle
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "LOCATION",
                    m_madlibArgument = gTemplate.m_locationName
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "TALLYTEXT",
                    m_madlibArgument = gTemplate.m_tallyCounter?.m_descriptor ?? string.Empty
                },
                new MadlibArgT_ByteString {
                    m_madlibToken = "TALLYTEXT2",
                    m_madlibArgument = gTemplate.m_tallyCounter?.m_descriptor2 ?? string.Empty
                },
                new MadlibArgT_int {
                    m_madlibToken = "COUNT",
                    m_madlibArgument = gInstance?.CurrentProgress ?? 0
                },
                new MadlibArgT_int {
                    m_madlibToken = "TOTAL",
                    m_madlibArgument = GetGoalTotal(gTemplate)
                },
                new MadlibArgT_int {
                    m_madlibToken = "SUBSCRIBER_TOTAL",
                    m_madlibArgument = GetGoalTotal(gTemplate)
                }
            ],
            m_blockToken = "GOAL"
        };

}