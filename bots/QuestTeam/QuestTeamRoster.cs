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
using System.Security.Cryptography;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.BotPlayers;
using Imlight.CoreLib.Game.Randomization;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.QuestTeam;

/// <summary>
/// The four wizards of the Quest Team, always in that order: each on an account of its own (QuestTeam-Ice and so on, no
/// password anyone knows), made at level 1 the way the character maker makes a wizard. They keep their progress;
/// Ahziael's Restart makes four new ones.
/// </summary>
internal static class QuestTeamRoster {

    /// <summary>One wizard of the team.</summary>
    internal sealed class Member {
        public string Role { get; set; } = "";
        public string Username { get; set; } = "";
        public ulong AccountId { get; set; }
        public ulong CharId { get; set; }
        public string Name { get; set; } = "";
    }

    private sealed class Saved {
        public int Generation { get; set; }
        public DateTime Made { get; set; }
        public List<Member> Members { get; set; } = [];
    }

    /// <summary>The roles, in the team's order: who goes first.</summary>
    internal static readonly string[] Roles = ["Ice", "Life", "Death", "Storm"];

    internal static MagicSchool SchoolOf(string role) => role switch {
        "Ice" => MagicSchool.Ice,
        "Life" => MagicSchool.Life,
        "Death" => MagicSchool.Death,
        _ => MagicSchool.Storm,
    };

    /// <summary>
    /// Each role's name and gender, locked: set on every load, so wizards made before get renamed and, when needed, their
    /// gender and looks changed to match. Not a setting.
    /// </summary>
    internal static (string Name, eGender Gender) Locked(string role) => role switch {
        "Ice" => ("Freya", eGender.Female),
        "Life" => ("Terra", eGender.Female),
        "Death" => ("Anubis", eGender.Male),
        _ => ("Chaac", eGender.Male),
    };

    /// <summary>The wizard gets its role's locked name and gender (a custom name over its name keys, as Ultimus's).</summary>
    internal static string LockNameAndGender(Wizard wizard, string role) {
        var (name, gender) = Locked(role);
        try {
            if (wizard?.PlayerNameBehavior is not { } names) {
                return name;
            }

            if (wizard.WizardAvatar is { } avatar && avatar.m_eGender != gender) {
                // New looks for the other gender (hair, face and so on are per gender); still human.
                avatar.m_eGender = gender;
                if (MagicMirror.RandomLook(gender, new Random(RandomNumberGenerator.GetInt32(int.MaxValue))) is { } look) {
                    MagicMirror.WriteToAvatar(avatar, look);
                }

                avatar.m_eRace = eRace.Human;
                WizardCollection.UpdateCharacterRace(wizard);
                Logger.Information("Quest Team: the {0} wizard is made {1}.", Logger.Args(role, gender));
            }

            if (names.NameOverride != name || names.Gender != gender) {
                names.Gender = gender;
                wizard.Rename(names.NameIndices, name);
                Logger.Information("Quest Team: the {0} wizard is named {1}.", Logger.Args(role, name));
            }
        }
        catch (Exception e) {
            Logger.Warning("Quest Team: could not set the {0} wizard's name and gender: {1}", Logger.Args(role, e.Message));
        }

        return name;
    }

    private const string USERNAME_PREFIX = "QuestTeam-";

    private static string FilePath => Path.Combine(QuestTeamWire.Folder, QuestTeamWire.TEAM_FILE);

    /// <summary>The team's four wizards, made when they don't exist yet; null when they could not be made.</summary>
    internal static List<Member> Load() {
        var saved = Read();
        var members = new List<Member>();
        foreach (var role in Roles) {
            var member = saved?.Members.FirstOrDefault(m => m.Role == role);
            if (member is not null && AccountCollection.GetAccountForCharacterList(member.AccountId) is { } known
                && known.CharacterIds.Contains(member.CharId)) {
                var wizard = known.Characters?.FirstOrDefault(c => c.CharId == member.CharId);
                MakeHuman(wizard);
                member.Name = LockNameAndGender(wizard, role);
            }

            if (member is null || AccountCollection.GetAccountForCharacterList(member.AccountId) is not { } account
                || !account.CharacterIds.Contains(member.CharId)) {
                member = Make(role);
                if (member is null) {
                    return null;
                }
            }

            members.Add(member);
        }

        Write(new Saved { Generation = saved?.Generation ?? 1, Made = saved?.Made ?? DateTime.UtcNow, Members = members });
        MakeFriends(members);

        return members;
    }

    /// <summary>
    /// The four are friends with each other, so their friends lists show the team and one left alone can try to go to
    /// the others.
    /// </summary>
    internal static void MakeFriends(List<Member> members) {
        foreach (var member in members) {
            try {
                if (WizardCollection.GetCharacter(member.CharId) is not { FriendsBehavior: not null } wizard) {
                    continue;
                }

                var added = false;
                foreach (var other in members.Where(o => o.CharId != member.CharId)) {
                    if (!wizard.FriendsBehavior.HasRelationshipWith(other.CharId)) {
                        added |= wizard.AddOrRepairRelationship(other.CharId);
                    }
                }

                if (added) {
                    WizardCollection.UpdateCharacterFriendBehavior(wizard);
                }
            }
            catch (Exception ex) {
                Logger.Warning("Quest Team: could not friend {0} with the team: {1}", Logger.Args(member.Name, ex.Message));
            }
        }
    }

    /// <summary>A team wizard made before v0.10.819 had no race, so the game showed pet names over it: made human.</summary>
    internal static void MakeHuman(Wizard wizard) {
        try {
            if (wizard?.WizardAvatar is not { } avatar || (avatar.m_eRace == eRace.Human && wizard.PlayerNameBehavior?.Race == eRace.Human)) {
                return;
            }

            avatar.m_eRace = eRace.Human;
            if (wizard.PlayerNameBehavior is { } name) {
                name.Race = eRace.Human;
            }

            WizardCollection.UpdateCharacterRace(wizard);
            Logger.Information("Quest Team: {0} is made human, so its name shows right.", Logger.Args(wizard.PlayerNameBehavior?.GetWizardName()));
        }
        catch (Exception e) {
            Logger.Warning("Quest Team: could not fix a wizard's race: {0}", Logger.Args(e.Message));
        }
    }

    /// <summary>Four new level 1 wizards in place of the old ones (Ahziael's Restart). The team must be logged out.</summary>
    internal static List<Member> Restart() {
        var saved = Read();
        // The old wizards were just logged out: a moment for their last saves before they are deleted.
        System.Threading.Thread.Sleep(3000);
        foreach (var role in Roles) {
            DeleteAccount(USERNAME_PREFIX + role);
        }

        // The database finds accounts by name through an index that catches up a moment after a delete. Asking for a new
        // account before then found the deleted one still there, so the new one was never made. Wait until the old names
        // are gone.
        foreach (var role in Roles) {
            var username = USERNAME_PREFIX + role;
            if (!WaitFor(() => AccountCollection.GetAccountForCharacterList(username) is null)) {
                Logger.Warning("Quest Team: the old account {0} still shows after 20 seconds; making the new one anyway.", Logger.Args(username));
            }
        }

        var members = new List<Member>();
        foreach (var role in Roles) {
            var member = Make(role);
            if (member is null) {
                return null;
            }

            members.Add(member);
        }

        Write(new Saved { Generation = (saved?.Generation ?? 0) + 1, Made = DateTime.UtcNow, Members = members });
        QuestTeamLink.Note("Team", "Restart: four new level 1 wizards were made.");

        return members;
    }

    /// <summary>Whether a character is one of the Quest Team's.</summary>
    internal static bool IsMember(ulong charId) => s_charIds.Contains(charId);

    private static volatile HashSet<ulong> s_charIds = [];

    internal static void Remember(IEnumerable<Member> members) => s_charIds = [.. members.Select(m => m.CharId)];

    private static void DeleteAccount(string username) {
        try {
            if (AccountCollection.GetAccountForCharacterList(username) is not null) {
                AccountCollection.DeleteAccount(username);
            }
        }
        catch (Exception e) {
            Logger.Warning("Quest Team: could not delete the old account {0}: {1}", Logger.Args(username, e.Message));
        }
    }

    private static Member Make(string role) {
        var username = USERNAME_PREFIX + role;
        try {
            var account = AccountCollection.GetAccountForCharacterList(username);
            if (account is null) {
                var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
                if (!AccountCollection.CreateAccount(new Account(username, "", DatabaseUtilities.CreateHashedPassword(secret)) {
                        AuthLevel = AuthLevel.None,
                    })) {
                    Logger.Warning("Quest Team: the database still had an account named {0}; waiting for it.", Logger.Args(username));
                }

                // The new account shows in the name index a moment after it is saved.
                WaitFor(() => AccountCollection.GetAccountForCharacterList(username) is not null);
                account = AccountCollection.GetAccountForCharacterList(username);
            }

            if (account is null) {
                Logger.Error("Quest Team: the account {0} could not be made.", Logger.Args(username));

                return null;
            }

            // A wizard the team made before (a crash before team.json was written) is used again.
            var existing = account.Characters?.FirstOrDefault();
            if (existing is not null) {
                MakeHuman(existing);
                return new Member { Role = role, Username = username, AccountId = account.AccountId, CharId = existing.CharId,
                    Name = LockNameAndGender(existing, role) };
            }

            var random = new Random(RandomNumberGenerator.GetInt32(int.MaxValue));
            var gender = Locked(role).Gender;
            var (firsts, middles, lasts) = WizardNameBank.WizardNameListSizes(gender);
            var first = random.Next(Math.Clamp(firsts, 1, 256));
            var middle = middles > 1 ? random.Next(1, Math.Min(middles, 256)) : 0;
            var last = lasts > 1 ? random.Next(1, Math.Min(lasts, 256)) : 0;
            var nameKeys = (uint) ((first << 16) | (middle << 8) | last);

            var avatar = BotLooks.NewAvatar(new WizardCharacterBehavior(), gender, random);
            // A new avatar has no race; the game reads a wizard's name keys from the human name lists only for a human
            // (without it the name plates showed pet names: "Baby Millie", "Sparky").
            avatar.m_eRace = eRace.Human;
            var wizard = new Wizard(SchoolOf(role), avatar, nameKeys);
            Randomizer.GiveStartingSpells(wizard);
            if (!account.AddCharacter(wizard)) {
                Logger.Error("Quest Team: the {0} wizard could not be added to {1}.", Logger.Args(role, username));

                return null;
            }

            var name = LockNameAndGender(wizard, role);
            Logger.Information("Quest Team: made the {0} wizard {1} (account {2}).", Logger.Args(role, name, username));

            return new Member { Role = role, Username = username, AccountId = account.AccountId, CharId = wizard.CharId, Name = name };
        }
        catch (Exception e) {
            Logger.Error("Quest Team: could not make the {0} wizard: {1}", Logger.Args(role, e));

            return null;
        }
    }

    // Up to 20 seconds for the database to show a change.
    private static bool WaitFor(Func<bool> done) {
        for (var i = 0; i < 40; i++) {
            try {
                if (done()) {
                    return true;
                }
            }
            catch (Exception e) {
                Logger.Debug("Quest Team: waiting for the database: {0}", Logger.Args(e.Message));
            }

            System.Threading.Thread.Sleep(500);
        }

        return false;
    }

    private static Saved Read() {
        try {
            return File.Exists(FilePath) ? QuestTeamWire.Read<Saved>(File.ReadAllText(FilePath)) : null;
        }
        catch (Exception) {
            return null;
        }
    }

    private static void Write(Saved saved) {
        try {
            Directory.CreateDirectory(QuestTeamWire.Folder);
            File.WriteAllText(FilePath, QuestTeamWire.Write(saved));
        }
        catch (Exception e) {
            Logger.Warning("Quest Team: could not write {0}: {1}", Logger.Args(FilePath, e.Message));
        }
    }

}
