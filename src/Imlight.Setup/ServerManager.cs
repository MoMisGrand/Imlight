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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Imlight.Setup;

/// <summary>What the app shows about the server.</summary>
internal sealed record ServerStatus(bool Running, bool Ready, bool? Randomizer, bool? DieDelete, bool ClientFound);

/// <summary>One setting in Imlight.ini, with the comment above it as help.</summary>
internal sealed record Setting(string Section, string Key, string Value, string Help);

/// <summary>One line of the server log; Count is how many times in a row it was written.</summary>
internal sealed record LogLine(string Text, string Message, string Level, int Count);

/// <summary>
/// Everything the app does with an installed server: start and stop it, read its log and settings,
/// manage accounts and play Wizard101. Problems are reported as
/// <see cref="PanelException"/> with a message written for the person using the app.
/// </summary>
internal sealed partial class ServerManager(string installFolder) {

    private const int LOG_TAIL_BYTES = 512 * 1024;

    internal string InstallFolder { get; } = Path.GetFullPath(installFolder);

    internal string ConfigFile => InstalledCommands.ConfigFile(InstallFolder);

    internal string ServerFolder => InstalledCommands.ServerFolder(InstallFolder);

    private int LoginPort => int.TryParse(IniFile.Get(ConfigFile, "Login Server", "LoginServerPort"), out var port) ? port : 12000;

    internal bool IsInstalled => File.Exists(ConfigFile);

    // ---------------------------------------------------------------------
    // Server
    // ---------------------------------------------------------------------

    // A running server keeps listening until it stops, so the login port is tried only until it answers once. Trying
    // it every refresh put four lines in the server log every two seconds (Niduus's log of 2026-10-25).
    private bool _sawListening;

    internal ServerStatus Status() {
        if (RemoteSession.Current is { } remote) {
            var on = remote.Connected;

            return new ServerStatus(on, on, Switch("Randomizer", "Enabled"), Switch("Die Delete", "Enabled"), GameClient.ClientExe(InstallFolder) is not null);
        }

        var running = InstalledCommands.IsServerRunning(InstallFolder);
        var randomizer = IniFile.Get(ConfigFile, "Randomizer", "Enabled");
        var dieDelete = IniFile.Get(ConfigFile, "Die Delete", "Enabled");
        _sawListening = running && (_sawListening || IsListening(LoginPort));

        return new ServerStatus(
            running,
            _sawListening,
            randomizer is null ? null : randomizer.Equals("true", StringComparison.OrdinalIgnoreCase),
            dieDelete is null ? null : dieDelete.Equals("true", StringComparison.OrdinalIgnoreCase),
            GameClient.ClientExe(InstallFolder) is not null);
    }

    /// <summary>
    /// Whether an on/off setting in Imlight.ini is on. A missing setting counts as off.
    /// </summary>
    private bool? Switch(string section, string key)
        => IniFile.Get(ConfigFile, section, key) is { } value ? value.Equals("true", StringComparison.OrdinalIgnoreCase) : null;

    internal bool GetSwitch(string section, string key)
        => IniFile.Get(ConfigFile, section, key)?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;

    internal bool HasSetting(string section, string key) => IniFile.Get(ConfigFile, section, key) is not null;

    internal string? GetSetting(string section, string key) => IniFile.Get(ConfigFile, section, key);

    internal string StartServer() {
        if (RemoteSession.Current is not null) {
            throw new PanelException(RemoteSession.LOCAL_ONLY);
        }

        if (InstalledCommands.IsServerRunning(InstallFolder)) {
            return "The server is already running.";
        }

        var self = Environment.ProcessPath ?? throw new PanelException("The app cannot find its own program.");

        // No window of its own: the app shows the server's log.
        var startInfo = new ProcessStartInfo(self) {
            WorkingDirectory = InstallFolder,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // A framework-dependent build runs through dotnet; pass the program file along.
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) {
            startInfo.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        }

        foreach (var arg in new[] { "--start", "--no-wait", "--dir", InstallFolder }) {
            startInfo.ArgumentList.Add(arg);
        }

        Process.Start(startInfo)?.Dispose();

        // Routers forget opened ports when they restart, so ask again each start once friends were let in.
        if (FriendAccess.WasTurnedOn(InstallFolder)) {
            _ = Task.Run(() => FriendAccess.RefreshRouterAsync(InstallFolder));
        }

        return "The server is starting. It is ready for players when the dot turns green.";
    }

    // What everyone playing is told before the app stops the server; an update sets its own.
    internal static string StopNotice { get; set; }

    private const string ANNOUNCEMENTS_FILE = "server-announcements.txt";

    /// <summary>
    /// Tells everyone playing, then gives the server a moment to send it before it stops.
    /// </summary>
    private void AnnounceBeforeStop(string notice) {
        try {
            if (!InstalledCommands.IsServerRunning(InstallFolder)) {
                return;
            }

            File.AppendAllText(Path.Combine(ServerFolder, ANNOUNCEMENTS_FILE), notice.ReplaceLineEndings(" ") + Environment.NewLine);
            System.Threading.Thread.Sleep(2500);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Nobody is told; the server still stops.
        }
    }

    /// <summary>
    /// Sends an announcement to everyone playing on the server: a box in the middle of the screen, a chat line, or
    /// both.
    /// </summary>
    internal void Announce(string text, bool box, bool chat) {
        text = (text ?? "").ReplaceLineEndings(" ").Trim();
        if (text.Length == 0) {
            throw new PanelException("Type the announcement first.");
        }

        if (!box && !chat) {
            throw new PanelException("Pick where it shows: the box on screen, the chat, or both.");
        }

        if (!InstalledCommands.IsServerRunning(InstallFolder)) {
            throw new PanelException("Start the server first. Only players who are online see an announcement.");
        }

        // The server reads "box|", "chat|" or "both|" in front; a line without one is a box (the stop notices).
        var where = box && chat ? "both" : box ? "box" : "chat";
        File.AppendAllText(Path.Combine(ServerFolder, ANNOUNCEMENTS_FILE), $"{where}|{text}" + Environment.NewLine);
    }

    internal string StopServer(string notice = null) {
        if (RemoteSession.Current is not null) {
            throw new PanelException(RemoteSession.LOCAL_ONLY);
        }

        AnnounceBeforeStop(notice ?? StopNotice ?? "The server is shutting down now. You will be disconnected.");
        AppLogs.ServerStopAsked(InstallFolder);
        var exe = Path.GetFullPath(InstalledCommands.ServerExe(InstallFolder));
        var stopped = 0;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe))) {
            using (process) {
                try {
                    if (!string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(15000);
                    stopped++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) {
                    // Already gone, or not ours to stop.
                }
            }
        }

        return stopped > 0 ? "The server was stopped." : "The server was not running.";
    }

    internal async Task<string> RestartServerAsync() {
        if (RemoteSession.Current is not null) {
            throw new PanelException(RemoteSession.LOCAL_ONLY);
        }

        await Task.Run(() => StopServer("The server is restarting now. You will be disconnected for a moment; log in again in about a minute."));
        await Task.Delay(1500);

        return StartServer();
    }

    private static bool IsListening(int port) {
        return PortCheck.IsListening(port, TimeSpan.FromMilliseconds(500));
    }

    // ---------------------------------------------------------------------
    // Play and commands
    // ---------------------------------------------------------------------

    /// <summary>
    /// Plays on the server on this computer, starting it first when it is not running.
    /// </summary>
    internal async Task<string> PlayHereAsync() {
        if (GameClient.ClientExe(InstallFolder) is null) {
            throw new PanelException("Wizard101 could not be found. Click \"Update Ahziael\" at the top of the app once, then try again.");
        }

        // On a remote server: its login port, at the address Ahziael connected to.
        if (RemoteSession.Current is { } remote) {
            await GameClient.LaunchAsync(InstallFolder, remote.Server.Host, LoginPort);

            return WithDownloadWarning($"Starting Wizard101 for {remote.Label}. Log in with your account on that server.");
        }

        // Away from the window: trying a port nothing listens on waits up to half a second.
        if (await Task.Run(() => IsListening(LoginPort))) {
            await GameClient.LaunchAsync(InstallFolder, "127.0.0.1", LoginPort);

            return WithDownloadWarning("Starting Wizard101. Log in with your account on this server.");
        }

        StartServer();
        _ = Task.Run(async () => {
            for (var waited = 0; waited < 300; waited += 2) {
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (IsListening(LoginPort)) {
                    await GameClient.LaunchAsync(InstallFolder, "127.0.0.1", LoginPort);

                    return;
                }
            }
        });

        return WithDownloadWarning("Starting the server first. Wizard101 opens by itself when the server is ready.");
    }

    /// <summary>
    /// Adds why wizards may show as a floating head and hands (the game can't download clothing and creatures from KingsIsle).
    /// </summary>
    private string WithDownloadWarning(string said)
        => GameDownloadCheck.PlayWarning(InstallFolder) is { } warning ? $"{said} {warning}" : said;

    // ---------------------------------------------------------------------
    // Log
    // ---------------------------------------------------------------------

    // The log file is written as "2026-11-15 00:00:00.572 -06:00 [INF] ..." (the file sink's own layout, with the time
    // zone and the level in brackets); [Logging] LogFormat's "2026-11-15 00:00:00.572 INF ..." (the console's) still
    // matches too. Before, only the second matched, so every file line folded into the first one.
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(\.\d+)?( [+-]\d{2}:\d{2})?\s+\[?(?<level>[A-Z]{3})\]?\s+")]
    private static partial Regex LogLinePrefix();

    /// <summary>
    /// The end of the newest log file, with runs of the same message folded into one line and a count.
    /// </summary>
    internal List<LogLine> ReadLog(FileInfo? file = null) {
        file ??= NewestLogFile();
        if (file is null) {
            return [];
        }

        string text;
        using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            var start = Math.Max(0, stream.Length - LOG_TAIL_BYTES);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text = reader.ReadToEnd();
            if (start > 0) {
                // Drop the partial first line.
                text = text[(text.IndexOf('\n') + 1)..];
            }
        }

        return FoldLines(text.Split('\n'));
    }

    internal static List<LogLine> FoldLines(IEnumerable<string> rawLines) {
        var lines = new List<LogLine>();
        foreach (var raw in rawLines) {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) {
                continue;
            }

            var match = LogLinePrefix().Match(line);
            if (!match.Success && lines.Count > 0) {
                // A continuation, such as a stack trace line.
                lines[^1] = lines[^1] with { Text = lines[^1].Text + "\n" + line };

                continue;
            }

            var level = match.Success ? match.Groups["level"].Value : "INF";
            var message = match.Success ? line[match.Length..] : line;
            if (lines.Count > 0 && lines[^1].Message == message) {
                lines[^1] = lines[^1] with { Count = lines[^1].Count + 1, Text = line };

                continue;
            }

            lines.Add(new LogLine(line, message, level, 1));
        }

        return lines.Count > 400 ? lines[^400..] : lines;
    }

    // ---------------------------------------------------------------------
    // Settings
    // ---------------------------------------------------------------------

    /// <summary>
    /// Every key in Imlight.ini by section, with the comment above each key as its help text.
    /// </summary>
    internal List<(string Section, List<Setting> Settings)> ReadSettings() {
        var sections = new List<(string, List<Setting>)>();
        List<Setting>? entries = null;
        string? section = null;
        var help = new List<string>();

        foreach (var raw in File.ReadLines(ConfigFile)) {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']')) {
                section = line[1..^1].Trim();
                entries = [];
                sections.Add((section, entries));
                help.Clear();

                continue;
            }

            if (line.StartsWith(';') || line.StartsWith('#')) {
                help.Add(line.TrimStart(';', '#').Trim());

                continue;
            }

            var equals = line.IndexOf('=');
            if (equals <= 0 || entries is null) {
                help.Clear();

                continue;
            }

            entries.Add(new Setting(section!, line[..equals].Trim(), line[(equals + 1)..].Trim(), string.Join(" ", help)));
            help.Clear();
        }

        return sections;
    }

    // Read only when the server starts: ports, addresses, paths, logging, the locale and the database.
    private static readonly HashSet<string> s_startupSections = new(StringComparer.OrdinalIgnoreCase) {
        "Logging", "Locale", "Patch Server", "ID Lookup", "Database", "Advanced", "Agent Bridge"
    };

    private static readonly HashSet<string> s_startupKeys = new(StringComparer.OrdinalIgnoreCase) {
        "Global Settings.GameRevision", "Login Server.LoginServerName", "Login Server.LoginServerPort",
        "Game Server.GameServerName", "Game Server.GameServerPort", "Game Server.GameServerIP", "Game Server.GameServerCount",
        "Game Server.MaxGameServersAllowed", "Game Server.RealmNames", "Game Server.SessionKeyValidityTime"
    };

    /// <summary>
    /// Whether the server reads Imlight.ini again by itself when it is saved (LiveSettings), found by its own words.
    /// </summary>
    internal bool ReloadsSettingsLive => ServerKnows("Imlight.ini changed; the new settings are in use now.");

    /// <summary>
    /// Whether a setting is only read when the server starts, so a change waits for a restart.
    /// </summary>
    internal static bool NeedsRestart(string section, string key)
        => s_startupSections.Contains(section) || s_startupKeys.Contains($"{section}.{key}");

    /// <summary>
    /// Saves changed values of keys already in Imlight.ini. True when the server is running and needs a restart: the
    /// server reads the file again by itself, so only startup settings (NeedsRestart) or an older server need one.
    /// </summary>
    internal bool SaveSettings(IReadOnlyCollection<Setting> changes) {
        var lines = File.ReadAllLines(ConfigFile).ToList();
        foreach (var change in changes) {
            // Only keys already in the file; the app never invents settings.
            if (IniFile.Get(ConfigFile, change.Section, change.Key) is null) {
                throw new PanelException($"{change.Section} > {change.Key} is not a setting in Imlight.ini.");
            }

            IniFile.Set(lines, change.Section, change.Key, change.Value.ReplaceLineEndings(" "));
        }

        File.WriteAllLines(ConfigFile, lines);

        return InstalledCommands.IsServerRunning(InstallFolder)
            && (!ReloadsSettingsLive || changes.Any(change => NeedsRestart(change.Section, change.Key)));
    }

    // ---------------------------------------------------------------------
    // Accounts
    // ---------------------------------------------------------------------

    internal PlayerAccounts Accounts()
        => RemoteSession.Current is { } remote
            ? new PlayerAccounts(new System.Net.Http.HttpClient(remote.DatabaseHandler()) { BaseAddress = new Uri("http://remote-admin/"), Timeout = TimeSpan.FromSeconds(30) }, "Playerdata")
            : PlayerAccounts.FromConfig(ConfigFile, out var reason) ?? throw new PanelException(reason!);

    /// <summary>The embedded player database of the server on this PC, as raw documents (Account Transfer).</summary>
    internal Imlight.RemoteAdmin.RavenHttp LocalPlayerDatabase(System.Net.Http.HttpClient http) {
        if (!string.IsNullOrWhiteSpace(IniFile.Get(ConfigFile, "Database", "PlayerDatabaseUrl"))) {
            throw new PanelException("This server uses a remote database, so Ahziael can't move accounts in or out of it.");
        }

        var port = IniFile.Get(ConfigFile, "Database", "EmbeddedDatabasePort") ?? "8080";

        return new Imlight.RemoteAdmin.RavenHttp(http, $"http://127.0.0.1:{port}", IniFile.Get(ConfigFile, "Database", "PlayerDatabaseName") ?? "Playerdata");
    }

    // ---------------------------------------------------------------------
    // Tools
    // ---------------------------------------------------------------------

    /// <summary>
    /// Where the server writes its lists of IDs, zones and quests.
    /// </summary>
    internal string IdLookupFolder
        => RemoteSession.Current?.IdLookupFolder ?? Path.GetFullPath(Path.Combine(ServerFolder, IniFile.Get(ConfigFile, "ID Lookup", "OutputPath") ?? "./id-lookup"));

    /// <summary>
    /// Where the Bosses tab saves its changes, one file per creature: the server's own additions folder
    /// (spiraldb-extra), which updates leave alone. The server reads a file again when it changes.
    /// </summary>
    internal string BossChangesFolder => Path.Combine(ExtraFolder, "BossOverrides");

    /// <summary>The server's own additions folder (spiraldb-extra).</summary>
    internal string ExtraFolder
        => RemoteSession.Current?.ExtraFolder ?? Path.GetFullPath(Path.Combine(ServerFolder, IniFile.Get(ConfigFile, "Database", "SpiralDBExtraPath") ?? "./spiraldb-extra"));

    /// <summary>Where the Customs tab keeps the customs, one file per custom number, and its rooms (Rooms.json).</summary>
    internal string CustomsFolder => Path.Combine(ExtraFolder, "Customs");

    // ---------------------------------------------------------------------
    // What this server copy has
    // ---------------------------------------------------------------------

    /// <summary>Where the server comes from (the Server source card on the Server tab).</summary>
    internal ServerSource Source => ServerSource.Load(InstallFolder);

    /// <summary>Whether the server runs the commands from the app (manager-commands.txt). Another Imlight copy may not.</summary>
    internal bool HasCommandBox => ServerKnows(COMMANDS_FILE);

    /// <summary>Whether the server has the .hat, .robe, .pet and other give-gear commands (CommandGearProtocol), found by its own words.</summary>
    internal bool HasGearCommands => ServerKnows(" is not an item that can be given.");

    /// <summary>Whether the server has the .furniture command (CommandGearProtocol), found by its own words.</summary>
    internal bool HasFurnitureCommand => ServerKnows("Type .furniture find <words>");

    /// <summary>Whether the server has crafting's .recipe and .craft commands (CommandCraftingProtocol), found by its own words.</summary>
    internal bool HasRecipeCommands => ServerKnows("No recipe is called ");

    /// <summary>Whether the server reads its own additions folder (spiraldb-extra), which Bosses, Customs and cheats save to.</summary>
    internal bool HasExtraFolder => ServerKnows("Database.SpiralDBExtraPath");

    /// <summary>Whether the server writes who is online for Home's "Who's online" card (OnlineList).</summary>
    internal bool HasWhosOnline => ServerKnows("online-players.json");

    /// <summary>Whether the server writes the quest list and each wizard's quests for the Quests tab.</summary>
    internal bool HasQuestGuide => ServerKnows("quest-guide.txt");

    internal bool HasQuestEditor => ServerKnows("quest-details.json");

    // The Quest Testing tab's "Check all quests": the server checks every main quest against the game's zone files
    // (QuestChecker) and writes quest-check.json in the ID lookup folder.
    private const string QUEST_CHECK_REQUEST_FILE = "quest-check-request.txt";

    internal bool HasQuestChecker => ServerKnows(QUEST_CHECK_REQUEST_FILE);

    internal void RequestQuestCheck() {
        if (!HasQuestChecker) {
            throw new PanelException("This server copy can't check quests yet. Update Imlight at the top of the window first.");
        }

        if (!InstalledCommands.IsServerRunning(InstallFolder)) {
            throw new PanelException("Start the server first. You don't need to log in to the game.");
        }

        File.WriteAllText(Path.Combine(ServerFolder, QUEST_CHECK_REQUEST_FILE), DateTime.UtcNow.ToString("o"));
    }

    /// <summary>Whether the server writes the ID lists (id-lookup) that Lookup, Bosses and Customs search.</summary>
    internal bool HasIdLookup => ServerKnows("ID Lookup.OutputPath");

    private string? _knownFile;
    private DateTime _knownWritten;
    private readonly Dictionary<string, bool> _known = [];

    /// <summary>
    /// Whether the server's code has a piece of text (a file name or setting it reads), looked for in Imlight.CoreLib.dll,
    /// where .NET keeps it as UTF-16. So a feature is known from the server copy itself, not from its folders, which the
    /// app may have made. Without the file (a single-file build), a server that has the ID Lookup settings counts as having it.
    /// </summary>
    private bool ServerKnows(string text) {
        // A remote server is one new enough for Remote Admin, so it has everything the pages look for.
        if (RemoteSession.Current is not null) {
            return true;
        }

        var dll = Path.Combine(ServerFolder, "Imlight.CoreLib.dll");
        try {
            if (!File.Exists(dll)) {
                return !IsInstalled || HasSetting("ID Lookup", "OutputPath");
            }

            lock (_known) {
                var written = File.GetLastWriteTimeUtc(dll);
                if (_knownFile != dll || _knownWritten != written) {
                    _known.Clear();
                    (_knownFile, _knownWritten) = (dll, written);
                }

                if (!_known.TryGetValue(text, out var has)) {
                    has = File.ReadAllBytes(dll).AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;
                    _known[text] = has;
                }

                return has;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Being replaced by an update: let the feature try, as before.
            return true;
        }
    }

    /// <summary>
    /// Stops the server and opens Imlight.exe in its own window to update (--update) or uninstall (--uninstall).
    /// The app closes afterwards, so the files it uses can be replaced or removed.
    /// </summary>
    internal void RunInstaller(string mode) {
        if (RemoteSession.Current is not null) {
            throw new PanelException(RemoteSession.LOCAL_ONLY);
        }

        var exe = Path.Combine(InstallFolder, InstalledCommands.INSTALLED_EXE);
        if (!File.Exists(exe)) {
            throw new PanelException($"{exe} is missing. Run {Edition.RELEASE_ASSET} again to repair Imlight.");
        }

        StopServer(mode == "--update"
            ? "The server is updating now. You will be disconnected; log in again in a few minutes."
            : null);
        Process.Start(new ProcessStartInfo(exe) {
            Arguments = $"{mode} --dir \"{InstallFolder}\"",
            WorkingDirectory = InstallFolder,
            UseShellExecute = true,
        })?.Dispose();
    }

    /// <summary>
    /// Whether the app updates Imlight by itself when it opens. Off on a fresh install; turning it on is saved on this
    /// PC in the install folder, so it is loaded on every launch and kept by updates (an update never deletes files it
    /// did not ship).
    /// </summary>
    internal bool AutoUpdate {
        get => File.Exists(Path.Combine(InstallFolder, AUTO_UPDATE_ON_FILE));
        set {
            // The old "off" marker from when updating by itself was on by default means nothing now.
            DeleteQuietly(Path.Combine(InstallFolder, OLD_AUTO_UPDATE_OFF_FILE));
            Remember(AUTO_UPDATE_ON_FILE, value,
                "Imlight updates by itself when the app opens while this file exists. The Ahziael tab in the app changes it.");
        }
    }

    private const string AUTO_UPDATE_ON_FILE = "auto-update-on.txt";
    private const string OLD_AUTO_UPDATE_OFF_FILE = "auto-update-off.txt";

    /// <summary>
    /// Whether the app looks for a new Imlight every 5 minutes while it is open and installs one straight away, without
    /// asking. Off unless turned on; saved on this PC like <see cref="AutoUpdate"/>.
    /// </summary>
    internal bool InstantUpdate {
        get => File.Exists(Path.Combine(InstallFolder, INSTANT_UPDATE_ON_FILE));
        set => Remember(INSTANT_UPDATE_ON_FILE, value,
            "Imlight looks for a new version every 5 minutes and installs it without asking while this file exists. " +
            "The Ahziael tab in the app changes it.");
    }

    private const string INSTANT_UPDATE_ON_FILE = "instant-update-on.txt";

    /// <summary>
    /// Whether the server is built for live patches. Saved on this PC like <see cref="AutoUpdate"/>; the build reads it
    /// (SetupSteps.BuildServerAsync) and the server reads [LivePatches] Enabled.
    /// </summary>
    internal bool LivePatches {
        get => File.Exists(Path.Combine(InstallFolder, LIVE_PATCHES_ON_FILE));
        set => Remember(LIVE_PATCHES_ON_FILE, value,
            "The server is built for live patches (fixes go in without a restart) while this file exists. " +
            "The Live patches switch at the top of Ahziael changes it.");
    }

    internal const string LIVE_PATCHES_ON_FILE = "live-patches-on.txt";

    /// <summary>How the installed server was built: "patchable" (live patches can go in), "fast", or "" when unknown.</summary>
    internal string ServerBuildKind => InstalledCommands.LivePatchBuild(InstallFolder);

    /// <summary>Saves an on/off choice as a marker file in the install folder: there means on.</summary>
    private void Remember(string file, bool on, string text) {
        var path = Path.Combine(InstallFolder, file);
        try {
            if (on) {
                File.WriteAllText(path, text);
            }
            else {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            throw new PanelException($"That choice could not be saved ({ex.Message}). It goes back to how it was the next time Ahziael opens.");
        }
    }

    private static void DeleteQuietly(string path) {
        try {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Only a leftover; it is ignored either way.
        }
    }

    /// <summary>
    /// Whether the Spells and Lookup tabs leave out the cards the server can't do ("Hide broken cards"). On unless the
    /// marker file says off.
    /// </summary>
    internal bool HideBrokenSpells {
        get => !File.Exists(Path.Combine(InstallFolder, SHOW_BROKEN_SPELLS_FILE));
        set {
            var path = Path.Combine(InstallFolder, SHOW_BROKEN_SPELLS_FILE);
            try {
                if (value) {
                    File.Delete(path);
                }
                else {
                    File.WriteAllText(path, "The app's spell lists show cards the server can't do while this file exists. " +
                        "The \"Hide broken cards\" box on the Spells tab changes it.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // Only remembered for next time; the box still works for now.
            }
        }
    }

    private const string SHOW_BROKEN_SPELLS_FILE = "show-broken-spells.txt";

    /// <summary>
    /// Whether a downloaded and built update installs straight away, without asking to restart first. Off unless the
    /// marker file says on.
    /// </summary>
    internal bool AutoInstallUpdates {
        get => File.Exists(Path.Combine(InstallFolder, AUTO_INSTALL_ON_FILE));
        set => Remember(AUTO_INSTALL_ON_FILE, value,
            "Imlight installs a new version as soon as it is ready, without asking, while this file exists. The Ahziael tab in the app changes it.");
    }

    private const string AUTO_INSTALL_ON_FILE = "auto-install-updates-on.txt";

    /// <summary>
    /// Whether an update restart leaves the server's own bots out (Ultimus, the TCO7, the Kitharas Family, the Quest Team
    /// and street bots): it does not wait for them to leave a dungeon or finish a battle, only for people. On unless the
    /// marker file says off.
    /// </summary>
    internal bool RestartIgnoresBots {
        get => !File.Exists(Path.Combine(InstallFolder, RESTART_WAITS_FOR_BOTS_FILE));
        set => Remember(RESTART_WAITS_FOR_BOTS_FILE, !value,
            "An update restart waits for the server's bots to leave dungeons and finish battles while this file exists. The Ahziael tab in the app changes it.");
    }

    private const string RESTART_WAITS_FOR_BOTS_FILE = "restart-waits-for-bots.txt";

    internal string LogFolder => RemoteSession.Current?.LogFolder ?? Path.Combine(ServerFolder, "logs");

    // The server runs each line of this file as a command of the wizard playing on this PC (ManagerCommands).
    private const string COMMANDS_FILE = "manager-commands.txt";

    /// <summary>
    /// Runs a command in the game on this PC only, as if typed in chat. Wizards on other PCs never run it.
    /// </summary>
    /// <param name="wizardId">When set, only that wizard runs it (the server reads the "@&lt;id&gt; " in front); else every
    /// wizard playing on this PC does.</param>
    internal void SendCommand(string command, string wizardId = null) {
        command = command.Trim();
        if (command.Length == 0) {
            throw new PanelException("Type a command first, such as .elixir50.");
        }

        // Playing on a server that isn't on this PC: Ahziael types the command into the game's chat (GameInput), so it
        // runs on any server for an account allowed to use it.
        if (TypesIntoGame) {
            GameInput.Send(command);
            RememberCommand(command);

            return;
        }

        if (!HasCommandBox) {
            throw new PanelException("This server copy doesn't have the app's command box. Type the command in the game's chat instead.");
        }

        var line = (wizardId is { Length: > 0 } ? $"@{wizardId} " : "") + command.ReplaceLineEndings(" ");
        File.AppendAllText(Path.Combine(ServerFolder, COMMANDS_FILE), line + Environment.NewLine);
        RememberCommand(command);
    }

    /// <summary>
    /// Whether commands go to the game by typing them into its chat: when the server on this PC is not running and Ahziael
    /// isn't managing another PC's server (Server > Remote), the game must be playing on someone else's server.
    /// </summary>
    internal bool TypesIntoGame
        => RemoteSession.Current is null && !InstalledCommands.IsServerRunning(InstallFolder);

    /// <summary>
    /// Runs one command several times in a row, for commands that give one at a time (.mod addreagent gives one reagent),
    /// and remembers it once in the previous commands.
    /// </summary>
    internal void SendCommand(string command, int times) {
        if (TypesIntoGame) {
            command = command.Trim();
            if (command.Length == 0) {
                throw new PanelException("Type a command first, such as .elixir50.");
            }

            GameInput.Send([.. Enumerable.Repeat(command, Math.Max(1, times))]);
            RememberCommand(command);

            return;
        }

        SendCommand(command);
        var line = command.Trim().ReplaceLineEndings(" ") + Environment.NewLine;
        if (times > 1) {
            File.AppendAllText(Path.Combine(ServerFolder, COMMANDS_FILE), string.Concat(Enumerable.Repeat(line, times - 1)));
        }
    }

    // The commands run from the app, newest first, for the "Previous commands" list.
    private const string COMMAND_HISTORY_FILE = "command-history.txt";
    private const int COMMAND_HISTORY_SIZE = 30;

    internal List<string> CommandHistory() {
        try {
            var file = Path.Combine(InstallFolder, COMMAND_HISTORY_FILE);

            return File.Exists(file) ? [.. File.ReadAllLines(file).Where(line => line.Trim().Length > 0)] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return [];
        }
    }

    private void RememberCommand(string command) {
        command = command.ReplaceLineEndings(" ");
        var history = CommandHistory();
        history.RemoveAll(line => line == command);
        history.Insert(0, command);
        try {
            File.WriteAllLines(Path.Combine(InstallFolder, COMMAND_HISTORY_FILE), history.Take(COMMAND_HISTORY_SIZE));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // The list is a convenience; the command itself was sent.
        }
    }

    // The server keeps where each wizard stands in the log folder too; it is not a log.
    internal const string POSITIONS_FILE = "positions.txt";

    /// <summary>
    /// The log file the server is writing now, or null before it has written one.
    /// </summary>
    internal FileInfo? NewestLogFile() => NewestLogFileNow().File;

    /// <summary>
    /// The log file the server is writing now, with its true size and last write time. Windows does not update a
    /// folder's list of sizes and times for a file another program still holds open (the running server holds its
    /// log open all day), so what a folder listing says can be hours old: the server log on the Logs tab then never
    /// saw a change and stopped updating. Each of the newest few files is opened to read what it really is.
    /// </summary>
    internal (FileInfo? File, long Length, DateTime Written) NewestLogFileNow() {
        var logs = LogFolder;
        if (!Directory.Exists(logs)) {
            return (null, 0, DateTime.MinValue);
        }

        (FileInfo? File, long Length, DateTime Written) best = (null, 0, DateTime.MinValue);
        foreach (var file in new DirectoryInfo(logs).EnumerateFiles()
                     .Where(f => f.Extension is ".txt" or ".log" && !f.Name.Equals(POSITIONS_FILE, StringComparison.OrdinalIgnoreCase))
                     // The daily log's name holds its date (log20261115.txt), so a newer day sorts first even when the
                     // folder's times are old.
                     .OrderByDescending(f => f.LastWriteTimeUtc).ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                     .Take(4)) {
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            try {
                using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                length = RandomAccess.GetLength(handle);
                written = File.GetLastWriteTimeUtc(handle);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // Being rolled over or deleted: the folder's own numbers will do until the next check.
            }

            if (best.File is null || written > best.Written) {
                best = (file, length, written);
            }
        }

        return best;
    }

    /// <summary>
    /// Copies the whole newest log to the desktop, ready to drag into a chat. Returns the copy's path.
    /// </summary>
    internal string SaveLogToDesktop() {
        var file = NewestLogFile() ?? throw new PanelException("There is no log yet. Start the server first.");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop)) {
            desktop = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        var target = Path.Combine(desktop, $"Imlight log {DateTime.Now:yyyy-MM-dd HH-mm-ss}.txt");
        using (var source = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var copy = File.Create(target)) {
            source.CopyTo(copy);
        }

        return target;
    }

    internal string ConfigFolder => Path.GetDirectoryName(ConfigFile)!;

    /// <summary>
    /// Opens a folder or file with the program Windows uses for it.
    /// </summary>
    internal static void Open(string path) {
        if (Directory.Exists(path) is false && File.Exists(path) is false) {
            Directory.CreateDirectory(path);
        }

        if (OperatingSystem.IsWindows()) {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
    }

}

/// <summary>
/// Something the app could not do. The message is written for the person using it.
/// </summary>
internal sealed class PanelException(string message) : Exception(message);
