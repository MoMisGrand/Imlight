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
using System.IO;
using System.Text.Json;
using Imlight.Common;

namespace Imlight.CoreLib.Game.Ultimus;

/// <summary>
/// What the game server and Ultimus's mini server (UltimusBrain) say to each other over 127.0.0.1: one line of JSON each
/// way per question, a fork of the Quest Team's (Game/QuestTeam/QuestTeamWire). Also where Ultimus keeps its files, which
/// Ahziael reads.
/// </summary>
internal sealed class UltimusRequest {
    public string Op { get; set; }
    // "note": who (Ultimus) and what happened.
    public string Who { get; set; }
    public string Text { get; set; }
    // "quest": "start", "step" or "done"; the quest's code, title, world and what it asks.
    public string Event { get; set; }
    public string Quest { get; set; }
    public string Title { get; set; }
    public string World { get; set; }
    public int Steps { get; set; }
    public int Fights { get; set; }
    public double Seconds { get; set; }
    // "issue": "quest" (the quest is broken) or "team" (Ultimus itself got stuck), or "slow".
    public string Kind { get; set; }
    // "issue": what a player would do and see at that step, and where each wizard was and what it held.
    public string Expected { get; set; }
    public List<string> Seen { get; set; }
    // "issue": the debug facts (quest code, step code, goal type, zone, spot, NPC/creature template, last server text...),
    // one "Name: value" per line, so a quest can be debugged from the report alone.
    public List<string> Debug { get; set; }
    // "issue": the step's code (goal name).
    public string Step { get; set; }
    // "status": the whole status as JSON, written as it is for Ahziael.
    public string Json { get; set; }
}

internal sealed class UltimusReply {
    public bool Ok { get; set; }
    public double Expected { get; set; }
    public bool Learned { get; set; }
    public string Error { get; set; }
}

internal static class UltimusWire {

    // The folder of the Ultimus's logs, issues and status, inside the server's logs folder (like logs/bot-players).
    internal const string FOLDER = "logs/ultimus";
    internal const string LOG_FILE = "ultimus.txt";
    internal const string STATUS_FILE = "status.txt";
    internal const string TEAM_FILE = "team.json";
    internal const string QUEST_LOG_FILE = "quest-log.txt";
    internal const string QUEST_TIMES_FILE = "quest-times.json";
    internal const string ISSUES_FILE = "issues.json";
    // Ahziael writes the number of the last issue it showed here, so the banner only shows new ones.
    internal const string ISSUES_SEEN_FILE = "issues-seen.txt";
    // Ahziael writes this file to make a new level 1 Ultimus (its Restart button); the server deletes it when done.
    internal const string RESTART_FILE = "restart-request.txt";
    // Ahziael's Pause: there while Ultimus stands still.
    internal const string PAUSE_FILE = "paused.txt";
    // Ahziael's "Pause and explain": the server pauses Ultimus and writes his whole plan to explain.txt.
    internal const string EXPLAIN_FILE = "explain-request.txt";

    /// <summary>Ahziael's "Back to story" (the guardrails): side trips dropped, a fresh plan toward the story.</summary>
    internal const string BACK_TO_STORY_FILE = "back-to-story-request.txt";
    // One plain-text debug report per issue (debug/issue-0001.txt), made to be read by a person or handed to Claude.
    internal const string DEBUG_FOLDER = "debug";
    // What Ultimus learned from its own mistakes, one JSON line each (learned.jsonl), for future bots.
    internal const string LEARNED_FILE = "learned.jsonl";

    /// <summary>The folder of the seat the code works for now (Ultimus: logs/ultimus; a TCO7 member: logs/tco7/&lt;name&gt;).</summary>
    internal static string Folder => UltimusSeat.Current.Folder;

    /// <summary>
    /// Ultimus's own folder, where the knowledge of the world every seat reads and adds to is kept (his maps, teleporters,
    /// doors, stuck solutions, quest tree, creatures, step memory): one book for all, so the TCO7 learn from everything he did
    /// and he from them.
    /// </summary>
    internal static string SharedFolder => UltimusSeat.Ultimus.Folder;

    internal static bool Enabled => UltimusSeat.Current.Enabled;

    internal static int Port => UltimusSeat.Current.Port;

    /// <summary>How many times longer than expected a quest may take before Ahziael is told (2 = twice as long).</summary>
    internal static double SlowFactor => System.Math.Clamp(UltimusSeat.Current.Setting("SlowFactor", 2.0), 1.2, 20);

    /// <summary>How many times Ultimus may lose the same fight before it is an issue.</summary>
    internal static int QuestMinutes => System.Math.Clamp(UltimusSeat.Current.Setting("QuestMinutes", 45), 0, 100000);

    internal static int LossesBeforeIssue => System.Math.Clamp(UltimusSeat.Current.Setting("LossesBeforeIssue", 3), 1, 20);

    /// <summary>How many minutes without any progress before Ultimus counts as stuck.</summary>
    /// <summary>Whether Ultimus joins a real player's battle when the creature it needs is in it.</summary>
    internal static bool JoinPlayers => UltimusSeat.Current.Setting("JoinPlayers", true);

    /// <summary>
    /// Party mode: Ultimus takes a real player's group invitation and goes along with them (teleports to them as a group
    /// mate does, joins their battles, does the quest steps they both have) until the group ends; then back to his story.
    /// Off: every invitation is turned down, as before.
    /// </summary>
    internal static bool PartyMode => UltimusSeat.Current.IsScout
        // The scouts (Zoom, Savitar) go alone: no groups unless [Zoom] / [Savitar] PartyMode is turned on.
        ? ConfigurationManager.GetValue(UltimusSeat.Current.Section + ".PartyMode", false)
        : UltimusSeat.Current.Setting("PartyMode", true);

    /// <summary>Emotes: he waves at players who greet him, cheers after a tough win, sits when idle.</summary>
    internal static bool Emotes => UltimusSeat.Current.Setting("Emotes", true);

    // 8 was the old default; his logs (2026-11-13/14) showed the long stucks were the ones that waited this long to act, so 8
    // (never changed by hand) now means the new default of 5.
    internal static int StuckMinutes => System.Math.Clamp(UltimusSeat.Current.Setting("StuckMinutes", 5) is var m && m == 8 ? 5 : m, 2, 120);

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.General);

    internal static string Write<T>(T value) => JsonSerializer.Serialize(value, s_json);

    internal static T Read<T>(string line) => JsonSerializer.Deserialize<T>(line, s_json);

}
