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
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Imlight.Setup;

/// <summary>
/// What the installed Imlight.exe does from its shortcuts: start the server, play, and uninstall.
/// </summary>
internal static class InstalledCommands {

    internal const string INSTALLED_EXE = "Imlight.exe";
    internal const string SHORTCUT_FOLDER = Edition.NAME;
    internal const string APP_SHORTCUT = Edition.NAME + ".lnk";
    internal const string START_SHORTCUT = "Start " + Edition.NAME + ".lnk";
    internal const string PLAY_SHORTCUT = "Play Wizard101 on " + Edition.NAME + ".lnk";
    internal const string PANEL_SHORTCUT = Edition.NAME + " Control Panel.lnk";
    private const string UNINSTALL_KEY = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Edition.REGISTRY_KEY;
    private const string DEFAULT_PATCH_URL = "http://127.0.0.1:12369";

    // The install's own Server folder, or a built server elsewhere on this PC when the Server source card says so.
    // While Ahziael manages a server on another PC, the pages work on its copy of that server's files (RemoteSession).
    internal static string ServerFolder(string installFolder)
        => RemoteSession.Current?.MirrorFolder ?? ServerSource.Load(installFolder).ServerFolder(installFolder);

    /// <summary>How the server was built: "patchable" (Live patches on), "fast", or "" for a build from before live patches.</summary>
    internal static string LivePatchBuild(string installFolder) {
        try {
            var path = Path.Combine(ServerFolder(installFolder), "live-patches", "build.txt");

            return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return "";
        }
    }

    internal static string ServerExe(string installFolder) => Path.Combine(ServerFolder(installFolder),
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Imlight.Director.exe" : "Imlight.Director");

    internal static string ConfigFile(string installFolder) {
        var path = Path.Combine(ServerFolder(installFolder), "Config", "Imlight.ini");
        // A setting newer than this PC's file (a new bot family, a new switch) is added with its shipped default the
        // first time anything reads the file, so no page says "not a setting" while the server update still waits.
        IniFile.FillFromShipped(path);

        return path;
    }

    // ---------------------------------------------------------------------
    // Start
    // ---------------------------------------------------------------------

    /// <summary>
    /// Serves the game files from the player's Wizard101 folder, then runs the server until it closes.
    /// </summary>
    internal static async Task<int> StartAsync(string installFolder, bool noWait = false) {
        Console.Title = Edition.NAME;
        AppLogs.Start(installFolder);
        var serverExe = ServerExe(installFolder);
        if (!File.Exists(serverExe)) {
            return Fail($"Imlight is not installed in this folder yet. Run {Edition.RELEASE_ASSET} first.");
        }

        if (IsServerRunning(installFolder)) {
            return Fail("The Imlight server is already running in another window.");
        }

        InstallWaitingServer(installFolder);
        using var gameFiles = StartGameDataServer(installFolder);
        // Ahziael's own kill switch for the bots (AhziaelKillSwitch): on means the server starts without any bots.
        var botsOff = AhziaelKillSwitch.BotsOff(ServerFolder(installFolder));
        if (botsOff) {
            Console.WriteLine("Ahziael's bot kill switch is on: the server starts without bots.");
        }

        // The Ahziael signal: the bots run only while this Ahziael answers them on this PC (AhziaelSignal).
        var signalPort = int.TryParse(IniFile.Get(ConfigFile(installFolder), "Bots", "AhziaelSignalPort"), out var signalSetting) && signalSetting > 0 ? signalSetting : AhziaelSignal.DEFAULT_PORT;
        using var signal = botsOff ? null : AhziaelSignal.TryStart(signalPort);
        if (signal is null && !botsOff) {
            Console.WriteLine($"Port {signalPort} is taken, so the bots will not hear Ahziael's signal this run.");
        }

        var startInfo = new ProcessStartInfo(serverExe) {
            WorkingDirectory = ServerFolder(installFolder),
            UseShellExecute = false,
        };
        // A server built for live patches is started so .NET lets fixes into it while it runs (Game/LivePatches).
        if (signal is not null) {
            startInfo.Environment[AhziaelSignal.TOKEN_VARIABLE] = signal.Token;
        }
        if (botsOff) {
            startInfo.Environment[AhziaelKillSwitch.BOTS_OFF_VARIABLE] = "1";
        }
        if (LivePatchBuild(installFolder) == "patchable") {
            startInfo.Environment["DOTNET_MODIFIABLE_ASSEMBLIES"] = "debug";
        }
        using var server = Process.Start(startInfo);
        if (server is null) {
            return Fail("The server could not be started.");
        }

        // Ctrl+C reaches the server too; wait for it to shut down instead of leaving it behind.
        Console.CancelKeyPress += (_, e) => e.Cancel = true;
        await server.WaitForExitAsync();

        Console.WriteLine();
        if (server.ExitCode != 0) {
            ShowLastErrors(installFolder);
            if (AppLogs.ServerStopped(installFolder, server.ExitCode, Path.Combine(ServerFolder(installFolder), "logs")) is { } report) {
                Console.WriteLine($"A crash report was saved in {report}.");
            }
        }

        Console.WriteLine($"The server stopped (exit code {server.ExitCode}). Its log is in {Path.Combine(ServerFolder(installFolder), "logs")}.");
        if (!noWait) {
            WaitForKey();
        }

        return server.ExitCode;
    }

    /// <summary>
    /// Puts in the server an update left waiting for a restart (it changed the server's program while the server ran),
    /// now that the server is stopped. If it can't go in, the server starts as it was and the update keeps waiting.
    /// </summary>
    private static void InstallWaitingServer(string installFolder) {
        if (!SetupSteps.ServerWaits(installFolder) && !SetupSteps.InstallWasInterrupted(installFolder)) {
            return;
        }

        // Never while another update step is busy with the Pending folder (one update at a time, Niduus 2026-11-13).
        using var updateLock = UpdateLock.TryTake(installFolder, "Starting the server");
        if (updateLock is null) {
            Console.WriteLine("An Ahziael update is still being prepared, so the server starts as it was. The update goes in after.");

            return;
        }

        try {
            if (SetupSteps.FinishInterruptedInstall(installFolder) is { } repaired) {
                Console.WriteLine(repaired);
            }

            if (!SetupSteps.ServerWaits(installFolder)) {
                return;
            }

            using var steps = new SetupSteps(SetupOptions.Parse(["--dir", installFolder]));
            steps.InstallPendingServer();
            Console.WriteLine("Installed the server update that waited for a restart.");
        }
        catch (Exception ex) when (ex is SetupException or IOException or UnauthorizedAccessException) {
            Console.WriteLine($"The server update that waits for a restart could not go in yet: {ex.Message}");
        }
    }

    /// <summary>
    /// Prints the end of the newest server log after a crash, so the reason is on screen for a screenshot.
    /// </summary>
    private static void ShowLastErrors(string installFolder) {
        var logs = Path.Combine(ServerFolder(installFolder), "logs");
        var file = Directory.Exists(logs)
            ? new DirectoryInfo(logs).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
            : null;
        if (file is null) {
            return;
        }

        try {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().ReplaceLineEndings("\n").TrimEnd().Split('\n');
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("The last lines the server wrote before it stopped:");
            Console.ResetColor();
            foreach (var line in lines.TakeLast(25)) {
                Console.WriteLine(line);
            }

            Console.WriteLine();
        }
        catch (IOException) {
            // The log could not be read; its folder is printed below.
        }
    }

    private static GameDataServer? StartGameDataServer(string installFolder) {
        var info = InstallInfo.Load(installFolder);
        var url = IniFile.Get(ConfigFile(installFolder), "Patch Server", "PatchServerInternalUrl") ?? DEFAULT_PATCH_URL;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsLoopback) {
            Console.WriteLine($"Using the patch server at {url}.");

            return null;
        }

        var wizard101 = info.GameDataFolder is { } found && Directory.Exists(found) ? found : null;
        if (AuroriumFolders(installFolder) is { } aurorium) {
            var fromAurorium = GameDataServer.TryStart([.. aurorium.Folders, .. wizard101 is null ? Array.Empty<string>() : [wizard101]], uri.Port,
                "is not in Aurorium's game files yet. Leave Aurorium running until it finishes downloading.");
            Console.WriteLine(fromAurorium is null
                ? $"Another patch server is already using port {uri.Port}, so Imlight will use it instead of Aurorium's files."
                : $"Giving the server game files from Aurorium in {aurorium.Folder}" + (wizard101 is null ? "." : ", and from Wizard101 for any it doesn't have yet."));

            return fromAurorium;
        }

        if (wizard101 is not { } gameData) {
            Console.WriteLine("Imlight does not know where Wizard101 is. Click \"Update Ahziael\" at the top of the app once to fix that.");

            return null;
        }

        var server = GameDataServer.TryStart(gameData, uri.Port);
        Console.WriteLine(server is null
            ? $"Another patch server (such as Aurorium) is already using port {uri.Port}, so Imlight will use it."
            : $"Giving the server game files from {gameData}.");

        return server;
    }

    /// <summary>
    /// Aurorium's game file folders when the Aurorium card says the server takes them, or null to use Wizard101's.
    /// </summary>
    private static (string Folder, List<string> Folders)? AuroriumFolders(string installFolder) {
        var settings = Aurorium.Load(installFolder);
        if (!settings.UseForServer || settings.Folder is not { } folder) {
            return null;
        }

        var folders = Aurorium.GameDataFolders(folder);
        if (folders.Count == 0) {
            Console.WriteLine($"Aurorium in {folder} has no game files yet, so the server uses your Wizard101 folder this time. " +
                "Start Aurorium on the Game Files tab of the app (Server page) and leave it running until it finishes downloading.");

            return null;
        }

        return (folder, folders);
    }

    // ---------------------------------------------------------------------
    // Play
    // ---------------------------------------------------------------------

    /// <summary>
    /// Starts the player's Wizard101 connected to the Imlight server on this computer.
    /// </summary>
    internal static int Play(string installFolder) {
        // Saved somewhere the game can't run from (a downloaded copy such as Aurorium's) or moved: look for the real one.
        var client = GameClient.ClientExe(installFolder)
            ?? (GameLocator.FindAndRemember(installFolder) is not null ? GameClient.ClientExe(installFolder) : null);
        if (client is null) {
            return Fail("Wizard101 could not be found. Click \"Update Ahziael\" at the top of the app once, then try again.");
        }

        var portText = IniFile.Get(ConfigFile(installFolder), "Login Server", "LoginServerPort");
        var port = int.TryParse(portText, out var parsed) ? parsed : 12000;
        if (!IsListening(port)) {
            return Fail($"The Imlight server is not running yet. Open \"Start {Edition.NAME}\", wait until it says " +
                "\"Imlight may now be connected to.\", then try again.");
        }

        var startInfo = new ProcessStartInfo(client) {
            WorkingDirectory = Path.GetDirectoryName(client)!,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-L");
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add(port.ToString());
        Process.Start(startInfo)?.Dispose();
        Console.WriteLine("Starting Wizard101. Log in with the admin account you made during setup.");

        return 0;
    }

    private static bool IsListening(int port) {
        return PortCheck.IsListening(port, TimeSpan.FromSeconds(2));
    }

    // ---------------------------------------------------------------------
    // Uninstall
    // ---------------------------------------------------------------------

    /// <summary>
    /// Removes Imlight, its shortcuts and its Apps entry. Accounts and characters are kept unless the person says otherwise.
    /// </summary>
    internal static int Uninstall(string installFolder, bool unattended) {
        Console.Title = "Uninstall " + Edition.NAME;
        Console.WriteLine($"This removes the Imlight server from {installFolder}.");
        Console.WriteLine("Wizard101 itself is not touched.");
        if (!unattended && !Prompt.YesNo("Uninstall Imlight?", false)) {
            return 0;
        }

        if (IsServerRunning(installFolder)) {
            return Fail("Close the Imlight server window first, then run Uninstall again.");
        }

        // Everything made on this PC goes into a backup outside this folder first (Niduus, 2026-11-12: "preserve a
        // servers custom data to avoid a total wipe"), so reinstalling can bring it all back.
        try {
            var backup = ServerBackup.Make(installFolder, ServerBackup.BEFORE_UNINSTALL);
            Console.WriteLine($"Saved a backup of your settings, customs, overlay, add-ons, accounts and characters to {backup}.");
            Console.WriteLine("Installing again offers it back.");
        }
        catch (Exception ex) {
            Console.WriteLine($"The backup could not be made: {ex.Message}");
            if (unattended || !Prompt.YesNo("Uninstall anyway, without a backup?", false)) {
                return 1;
            }
        }

        var database = DatabaseFolder(installFolder);
        var keepData = database is not null && Directory.Exists(database)
            && (unattended || !Prompt.YesNo("Also delete every account and character on this server?", false));

        RemoveShortcuts();
        if (OperatingSystem.IsWindows()) {
            Registry.CurrentUser.DeleteSubKeyTree(UNINSTALL_KEY, throwOnMissingSubKey: false);
        }

        // Nothing of Ahziael's stays behind outside its folder either: its temp downloads, and the router ports and
        // firewall rule "Let friends connect" made (Windows asks once to remove the rule).
        PrivacyCleanup.Remove([new PrivacyCleanup.Leftovers("temp", PrivacyCleanup.TempLeftovers())]);
        if (FriendAccess.WasTurnedOn(installFolder) || FriendAccess.HasFirewallRule()) {
            foreach (var line in FriendAccess.TurnOffAsync(installFolder).GetAwaiter().GetResult()) {
                Console.WriteLine(line);
            }
        }

        var self = Environment.ProcessPath is { } path ? Path.GetFullPath(path) : null;
        var failed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(installFolder)) {
            var full = Path.GetFullPath(entry);
            if (string.Equals(full, self, StringComparison.OrdinalIgnoreCase)
                || (keepData && string.Equals(full, database, StringComparison.OrdinalIgnoreCase))) {
                continue;
            }

            try {
                if (Directory.Exists(full)) {
                    Directory.Delete(full, recursive: true);
                }
                else {
                    File.Delete(full);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Console.WriteLine($"Could not remove {full}: {ex.Message}");
                failed++;
            }
        }

        // A running program cannot delete itself; a short-lived command removes it once this window closes.
        if (self is not null && Path.GetDirectoryName(self) is { } selfFolder
            && string.Equals(selfFolder, Path.GetFullPath(installFolder).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            && OperatingSystem.IsWindows()) {
            var cleanup = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
            cleanup.ArgumentList.Add("/c");
            cleanup.ArgumentList.Add($"ping -n 3 127.0.0.1 >nul & del /f /q \"{self}\" & rmdir \"{selfFolder}\"");
            Process.Start(cleanup)?.Dispose();
        }

        Console.WriteLine();
        Console.WriteLine(failed == 0 ? "Imlight was uninstalled." : $"Imlight was uninstalled, but {failed} item(s) could not be removed. They are listed above.");
        if (keepData) {
            Console.WriteLine($"Your accounts and characters were kept in {database}. Installing again picks them up.");
        }

        WaitForKey();

        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// The embedded player database folder, when it lives inside the install folder.
    /// </summary>
    internal static string? DatabaseFolder(string installFolder) {
        var setting = IniFile.Get(ConfigFile(installFolder), "Database", "EmbeddedDatabaseDataDirectory") ?? "../ImlightEmbeddedDatabase/";
        var full = Path.GetFullPath(Path.Combine(ServerFolder(installFolder), setting)).TrimEnd(Path.DirectorySeparatorChar, '/');
        var root = Path.GetFullPath(installFolder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static void RemoveShortcuts() {
        if (!OperatingSystem.IsWindows()) {
            return;
        }

        var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), SHORTCUT_FOLDER);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        try {
            if (Directory.Exists(startMenu)) {
                Directory.Delete(startMenu, recursive: true);
            }

            foreach (var name in new[] { APP_SHORTCUT, START_SHORTCUT, PLAY_SHORTCUT, PANEL_SHORTCUT }.Concat(Edition.OLD_NAMES.Select(n => n + ".lnk"))) {
                File.Delete(Path.Combine(desktop, name));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Console.WriteLine($"Some shortcuts could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// Lists Imlight under Settings, Apps so it can be uninstalled from there too. Per user, so no admin rights are needed.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void RegisterUninstaller(string installFolder, string version) {
        var exe = Path.Combine(installFolder, INSTALLED_EXE);
        using var key = Registry.CurrentUser.CreateSubKey(UNINSTALL_KEY);
        key.SetValue("DisplayName", Edition.NAME);
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "Imlight");
        key.SetValue("InstallLocation", installFolder);
        key.SetValue("DisplayIcon", exe);
        key.SetValue("UninstallString", $"\"{exe}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>
    /// The folder Ahziael was installed in, as listed under Settings, Apps, when that install is still there.
    /// Running the setup download again then updates it, even when it was put on another drive.
    /// </summary>
    internal static string? RegisteredInstallFolder() {
        if (!OperatingSystem.IsWindows()) {
            return null;
        }

        try {
            using var key = Registry.CurrentUser.OpenSubKey(UNINSTALL_KEY);
            var folder = key?.GetValue("InstallLocation") as string;

            return folder is not null && File.Exists(Path.Combine(folder, InstallInfo.FILE_NAME)) ? folder : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Shared
    // ---------------------------------------------------------------------

    internal static bool IsServerRunning(string installFolder) {
        if (RemoteSession.Current is { } remote) {
            return remote.Connected;
        }

        var exe = Path.GetFullPath(ServerExe(installFolder));

        return Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Any(p => {
            try {
                return string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) {
                // Another user's process; it cannot be ours.
                return false;
            }
            finally {
                p.Dispose();
            }
        });
    }

    private static int Fail(string message) {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(message);
        Console.ResetColor();
        WaitForKey();

        return 1;
    }

    private static void WaitForKey() {
        if (Console.IsInputRedirected) {
            return;
        }

        Console.WriteLine("Press any key to close this window.");
        Console.ReadKey(true);
    }

}
