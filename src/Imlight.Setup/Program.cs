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
 * IMLIGHT SETUP
 * ========================================================================
 *
 * PURPOSE:
 * Installs a working Imlight server for someone with no development tools:
 * it finds their Wizard101 install, installs the .NET SDK if needed,
 * downloads the latest Imlight source from GitHub, reads the files Imcodec
 * needs out of their own game client, builds the server and adds shortcuts.
 * Running it again updates the server and keeps its settings and data.
 *
 * The installed copy, Imlight.exe, is the app: it runs the server with the
 * game files from the person's own Wizard101 folder (so no separate patch
 * server is needed), plays Wizard101 on it or on another private server
 * (never the live game), lists every command and ID, and uninstalls.
 *
 * NOTE:
 * Nothing copyrighted is downloaded or shipped: the game files come from
 * the person's own Wizard101 install. Everything is logged to setup-log.txt.
 */

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Imlight.Setup;

internal static class Program {

    private const int STEPS = 7;

    /// <summary>
    /// Opens Ahziael (or its overlay) with a last safety net: anything that still goes wrong is written to the Logs
    /// folder and shown in a message box, instead of the app closing in a split second with nothing to go on.
    /// </summary>
    private static int SafelyOpen(string installFolder, Func<int> open) {
        try {
            return open();
        }
        catch (Exception ex) {
            AppLogs.Start(installFolder);
            StartupSafety.CouldNotOpen(installFolder, ex, ManagerApp.WindowShown);

            return 1;
        }
    }

    /// <summary>
    /// A new install on a PC that has a backup (an uninstall, a broken install, or a new copy of Windows with the same
    /// Documents folder): offers the newest one back, so settings, customs and characters are not lost.
    /// </summary>
    private static void OfferBackBackup(SetupOptions options, bool isNewConfig) {
        if (!isNewConfig || options.Unattended) {
            return;
        }

        try {
            if (ServerBackup.List(options.InstallFolder).FirstOrDefault() is not { } newest) {
                return;
            }

            SetupLog.Info($"Found a backup from {newest.Made:yyyy-MM-dd HH:mm} ({newest.Kind}) in {ServerBackup.Folder(options.InstallFolder)}.");
            if (!Prompt.YesNo("Bring back your settings, customs, overlay and add-ons" + (newest.HasDatabase ? ", accounts and characters" : "") + " from it?", true)) {
                return;
            }

            var count = ServerBackup.Restore(options.InstallFolder, newest.Path);
            SetupLog.Info($"Brought back {count} files from the backup.");
        }
        catch (Exception ex) {
            SetupLog.Error($"The backup could not be brought back: {ex.Message}. It is still there; restore it later in Ahziael under Server > Ahziael > Backups.");
        }
    }

    private static async Task<int> Main(string[] args) {
#if HELLHOUND
        // Hellhound.exe: the bots' own app, never the setup (HellhoundStart.cs).
        await Task.CompletedTask;
        return HellhoundStart.Run(args);
#else
        return await SetupMainAsync(args);
#endif
    }

    private static async Task<int> SetupMainAsync(string[] args) {
        SetupOptions options;
        try {
            options = SetupOptions.Parse(args);
        }
        catch (SetupException ex) {
            Console.WriteLine(ex.Message);

            return 2;
        }

        switch (options.Mode) {
            case SetupMode.Start:
                return await InstalledCommands.StartAsync(options.InstallFolder, options.NoWait);
            case SetupMode.Panel:
                return SafelyOpen(options.InstallFolder, () => ManagerApp.Run(options.InstallFolder, options.StartServer));
            case SetupMode.Overlay:
                return SafelyOpen(options.InstallFolder, () => OverlayStandalone.Run(options.InstallFolder));
#if !HELLHOUND
            case SetupMode.Mcp:
                return ClaudeBridge.Run(options.InstallFolder);
#endif
            case SetupMode.PrepareUpdate:
                return await PrepareUpdateAsync(options);
            case SetupMode.ApplyUpdate:
                return await ApplyUpdateAsync(options);
            case SetupMode.Play:
                return InstalledCommands.Play(options.InstallFolder);
            case SetupMode.Uninstall:
                return InstalledCommands.Uninstall(options.InstallFolder, options.Unattended);
        }

        Console.Title = Edition.NAME + " Setup";
        if (await SelfUpdate.TryRunNewerAsync(args)) {
            return 0;
        }

        Console.WriteLine(Edition.NAME + " Setup");
        if (!options.Unattended && !options.InstallFolderGiven && !File.Exists(Path.Combine(options.InstallFolder, InstallInfo.FILE_NAME))) {
            AskInstallFolder(options);
        }

        Console.WriteLine($"This installs an Imlight server from {options.SourceName} into {options.InstallFolder}.");
        Console.WriteLine("If Imlight is already there, it is updated and your settings and characters are kept.");
        if (!options.Unattended && !Prompt.YesNo("Continue?", true)) {
            return 0;
        }

        if (InstalledCommands.IsServerRunning(options.InstallFolder)) {
            Console.WriteLine("The Imlight server is running. Close its window, then run setup again.");
            WaitForKey(options);

            return 1;
        }

        if (!SetupLog.Open(options.InstallFolder)) {
            Console.WriteLine("Another Imlight setup window is still open. Close every Imlight Setup window, then run setup again.");
            WaitForKey(options);

            return 1;
        }

        using var updateLock = UpdateLock.TryTake(options.InstallFolder, $"Installing Imlight {SelfUpdate.CurrentVersion}");
        if (updateLock is null) {
            SetupLog.Info("Another Ahziael update is still running. Wait for it to finish (a few minutes), then run setup again.");
            SetupLog.Close();
            WaitForKey(options);

            return 1;
        }

        SetupLog.Detail($"Setup {SelfUpdate.CurrentVersion}. Options: repo={options.Repository} branch={options.Branch} dir={options.InstallFolder}");
        using var steps = new SetupSteps(options);

        try {
            SetupLog.Step(1, STEPS, "Finding Wizard101");
            var rootWad = steps.FindRootWad();

            SetupLog.Step(2, STEPS, "Checking for the .NET SDK");
            var dotnet = await steps.EnsureDotnetAsync();

            var isNewConfig = !File.Exists(steps.ConfigFile);
            if (steps.RunsInPlace) {
                // A server that is already built (the Server source card): it runs where it is, with its own settings.
                SetupLog.Step(3, STEPS, "Using the server that is already built");
                SetupLog.Info($"The server in {steps.ServerFolder} runs where it is, so there is nothing to download or build.");
                isNewConfig = false;
            }
            else {
                SetupLog.Step(3, STEPS, "Downloading the latest Imlight");
                await steps.DownloadSourceAsync();

                SetupLog.Step(4, STEPS, "Reading game files from your Wizard101 install");
                steps.PrepareGeneratorInputs(rootWad);

                SetupLog.Step(5, STEPS, "Building the server");
                await steps.BuildServerAsync(dotnet);
            }

            SetupLog.Step(6, STEPS, "Setting up the server");
            steps.Configure(isNewConfig);
            OfferBackBackup(options, isNewConfig);

            SetupLog.Step(7, STEPS, "Adding shortcuts");
            await steps.CreateShortcutsAsync();
        }
        catch (Exception ex) {
            SetupLog.Info("");
            SetupLog.Error(ex is SetupException ? ex.Message : $"Setup stopped because of an unexpected problem: {ex.Message}");
            SetupLog.Detail(ex.ToString());
            SetupLog.Info($"The full log is at {SetupLog.FilePath}. Share it when asking for help.");
            SetupLog.Close();
            WaitForKey(options);

            return 1;
        }

        SetupLog.Info("");
        SetupLog.Info("Imlight is installed. Everything it needs is set up, including the game files from your Wizard101.");
        SetupLog.Info($"Open \"{Edition.NAME}\" on your desktop any time. From there you can start the server, play Wizard101 on it");
        SetupLog.Info("or on another private server, look up commands and IDs, change settings and manage accounts.");
        SetupLog.Info("To update or uninstall later, use the Ahziael tab (Server page) in the app. You can also uninstall");
        SetupLog.Info($"\"{Edition.NAME}\" from Settings > Apps.");
        if (!options.Unattended && OperatingSystem.IsWindows()) {
            OpenApp(options.InstallFolder);
            SetupLog.Info($"{Edition.NAME} is opening now.");
        }

        SetupLog.Close();
        WaitForKey(options);

        return 0;
    }

    /// <summary>
    /// Lets a new install go into another folder, for players whose main drive is too small (a player asked, 2026-11-28).
    /// Updates, shortcuts and the app all keep using the folder picked here.
    /// </summary>
    private static void AskInstallFolder(SetupOptions options) {
        Console.WriteLine();
        Console.WriteLine($"{Edition.NAME} will be installed in {options.InstallFolder}{FreeSpaceText(options.InstallFolder)}.");
        Console.WriteLine("It takes a few GB. To put it on another drive, type a folder (for example D:\\Ahziael) and press Enter.");
        Console.WriteLine("To keep the folder above, just press Enter.");
        while (true) {
            Console.Write("Install folder: ");
            var answer = (Console.ReadLine() ?? "").Trim().Trim('"').Trim();
            if (answer.Length == 0) {
                return;
            }

            if (!Path.IsPathFullyQualified(answer)) {
                Console.WriteLine("Type the whole folder, starting with the drive letter, for example D:\\Ahziael.");
                continue;
            }

            try {
                var folder = Path.GetFullPath(answer);
                if (Path.GetPathRoot(folder) is { } root && string.Equals(folder.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) {
                    folder = Path.Combine(folder, "Ahziael");
                }

                Directory.CreateDirectory(folder);
                options.ChangeInstallFolder(folder);
                Console.WriteLine($"{Edition.NAME} will be installed in {folder}{FreeSpaceText(folder)}.");

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
                Console.WriteLine($"That folder can't be used ({ex.Message}). Try another one.");
            }
        }
    }

    // ", with 120 GB free on D:\" for the setup question, or nothing when the drive can't be read.
    private static string FreeSpaceText(string folder) {
        try {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!);

            return $", with {drive.AvailableFreeSpace / (1024.0 * 1024 * 1024):0.#} GB free on {drive.Name}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) {
            return "";
        }
    }

    /// <summary>
    /// Downloads and builds this version of Imlight into the Pending folder while the app and the server keep running.
    /// The app runs this hidden, then offers to restart into the update (--apply-update).
    /// </summary>
    private static async Task<int> PrepareUpdateAsync(SetupOptions options) {
        // One update at a time: exit code 3 tells the app another update is still going, so this one waits its turn.
        using var updateLock = UpdateLock.TryTake(options.InstallFolder, $"Building Imlight {SelfUpdate.CurrentVersion}");
        if (updateLock is null || !SetupLog.Open(options.InstallFolder)) {
            return 3;
        }

        SetupLog.Detail($"Preparing the update to {SelfUpdate.CurrentVersion} in the background" +
                        (SelfUpdate.SourceCommit is { } commit ? $" (commit {commit})." : "."));
        using var steps = new SetupSteps(options);
        try {
            var rootWad = steps.FindRootWad();
            if (steps.RunsInPlace) {
                // A server built elsewhere runs where it is; only the app itself updates.
                SetupLog.Info($"The server in {steps.ServerFolder} runs where it is, so there is nothing to build.");

                return 0;
            }

            var dotnet = await steps.EnsureDotnetAsync();
            await steps.DownloadSourceAsync();
            steps.PrepareGeneratorInputs(rootWad);
            // Live patches on and only the server's own code changed: the fixes go into the running server now, before the
            // build, so nobody waits for it (LiveUpdate). The build below is then only for the server's files at its next start.
            var version = SelfUpdate.CurrentVersion.ToString();
            var whyNotNow = LiveUpdate.EarlyWhyNot(options.InstallFolder, steps.SourceFolder, steps.ServerFolder);
            if (whyNotNow is null) {
                var refused = await LiveUpdate.PutInNowAsync(steps.SourceFolder, steps.ServerFolder, version, SetupLog.Info);
                SetupLog.Info(refused is null
                    ? $"Imlight {version}'s fixes are in the running server; nobody was disconnected. The rest is built in the background."
                    : $"Imlight {version} couldn't go into the running server before it was built ({refused}); it is built first.");
            }
            else if (File.Exists(Path.Combine(options.InstallFolder, ServerManager.LIVE_PATCHES_ON_FILE))) {
                SetupLog.Detail($"Imlight {version} is built before it goes in: {whyNotNow}.");
            }

            await steps.BuildServerAsync(dotnet, toPending: true);
            SetupLog.Info($"Imlight {SelfUpdate.CurrentVersion} is ready to install.");

            return 0;
        }
        catch (Exception ex) {
            SetupLog.Error(ex is SetupException ? ex.Message : $"The update stopped because of an unexpected problem: {ex.Message}");
            SetupLog.Detail(ex.ToString());

            return 1;
        }
        finally {
            SetupLog.Close();
        }
    }

    /// <summary>
    /// Installs what --prepare-update built, once the app has closed (which stops the server), then opens the app again.
    /// </summary>
    private static async Task<int> ApplyUpdateAsync(SetupOptions options) {
        if (options.WaitForProcess is { } pid) {
            try {
                using var app = Process.GetProcessById(pid);
                await app.WaitForExitAsync(new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(1)).Token);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OperationCanceledException) {
                // Already closed.
            }
        }

        // Another update step may still be finishing (a build the app started for a game patch, say): wait for it
        // rather than put two updates in at once. If it never finishes, the app opens as it was.
        var updateLock = UpdateLock.TryTake(options.InstallFolder, $"Installing Imlight {SelfUpdate.CurrentVersion}");
        for (var waited = 0; updateLock is null && waited < 600; waited += 5) {
            await Task.Delay(TimeSpan.FromSeconds(5));
            updateLock = UpdateLock.TryTake(options.InstallFolder, $"Installing Imlight {SelfUpdate.CurrentVersion}");
        }

        if (updateLock is null || !SetupLog.Open(options.InstallFolder)) {
            updateLock?.Dispose();
            OpenApp(options.InstallFolder, options.StartServer);

            return 3;
        }

        using var heldLock = updateLock;
        using var steps = new SetupSteps(options);
        var exitCode = 0;
        try {
            // Never a server built by another version (Niduus, 2026-11-13: two updates at once broke Ahziael). Nothing is
            // changed; the app opens as it was and builds the right one.
            if (steps.PendingServerBuiltBy() is { } builtBy && builtBy != SelfUpdate.CurrentVersion && SelfUpdate.CurrentVersion != new Version(0, 0, 0)) {
                throw new SetupException($"The prepared server is Imlight {builtBy}, not {SelfUpdate.CurrentVersion}, so nothing was changed. " +
                    "Ahziael builds the right one again.");
            }

            // The server keeps running whenever the update allows it (Niduus, 2026-10-28): only a change to its program
            // needs a restart, and Ahziael does that when it is safe. An older app stopped the server before this runs.
            var running = InstalledCommands.IsServerRunning(options.InstallFolder);
            if (!running && SetupSteps.FinishInterruptedInstall(options.InstallFolder) is { } repaired) {
                SetupLog.Info(repaired);
            }

            // A backup of everything made on this PC before anything is replaced (Documents\Ahziael backups).
            SetupLog.Info($"Installing Imlight {SelfUpdate.CurrentVersion}: making a backup first (Documents\\Ahziael backups).");
            try {
                SetupLog.Detail("Backup before the update: " + ServerBackup.Make(options.InstallFolder, ServerBackup.BEFORE_UPDATE));
            }
            catch (Exception ex) {
                SetupLog.Detail("The backup before the update could not be made: " + ex.Message);
            }

            var sort = running ? steps.SortPendingServer() : null;
            if (sort is { NeedsRestart: true }) {
                steps.LeavePendingServerForRestart();
                SetupLog.Detail("Changed server program files: " + string.Join(", ", sort.Program.Take(20)));
                // Live patches on: the update's server code goes into the running server instead (LiveUpdate).
                var whyNotLive = LiveUpdate.WhyNot(options.InstallFolder, steps.PendingServerFolder, steps.ServerFolder, sort);
                if (whyNotLive is null) {
                    try {
                        steps.InstallDataNow(sort);
                        LiveUpdate.Ask(options.InstallFolder, steps.SourceFolder, steps.ServerFolder, SelfUpdate.CurrentVersion.ToString(), sort.LiveData.Count > 0);
                        SetupLog.Info("The server keeps running: Live patches are on, so the update's server code goes into the running " +
                            "server and nobody is disconnected. If the server can't take it, Ahziael restarts it when it is safe, as before.");
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                        whyNotLive = $"its code could not be handed to the server ({ex.Message})";
                    }
                }

                if (whyNotLive is not null) {
                    SetupLog.Info($"The server keeps running for now: {sort.Describe()}. Ahziael restarts it when it is safe.");
                    if (File.Exists(Path.Combine(options.InstallFolder, ServerManager.LIVE_PATCHES_ON_FILE))) {
                        SetupLog.Info($"This update can't go in as a live patch: {whyNotLive}.");
                    }
                }
            }
            else {
                steps.InstallPendingServer();
                if (sort is not null) {
                    SetupLog.Info($"The server keeps running: {sort.Describe()}.");
                    if (sort.LiveData.Count > 0) {
                        ServerUpdate.RequestReload(steps.ServerFolder);
                    }
                }
            }

            await steps.CreateShortcutsAsync();
            SetupLog.Info($"Updated to Imlight {SelfUpdate.CurrentVersion}.");
        }
        catch (Exception ex) {
            SetupLog.Error(ex is SetupException ? ex.Message : $"The update could not be installed: {ex.Message}");
            SetupLog.Detail(ex.ToString());
            exitCode = 1;
        }
        finally {
            SetupLog.Close();
        }

        // The app opens again either way; a failed update leaves the old server in place.
        heldLock.Dispose();

        return OpenApp(options.InstallFolder, options.StartServer) ? exitCode : 1;
    }

    private static bool OpenApp(string installFolder, bool startServer) {
        try {
            var exe = Path.Combine(installFolder, InstalledCommands.INSTALLED_EXE);
            Process.Start(new ProcessStartInfo(exe) {
                Arguments = startServer ? "--start-server" : "",
                WorkingDirectory = installFolder,
                UseShellExecute = true,
            })?.Dispose();

            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) {
            return false;
        }
    }

    private static void OpenApp(string installFolder) {
        try {
            var exe = Path.Combine(installFolder, InstalledCommands.INSTALLED_EXE);
            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = installFolder, UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) {
            SetupLog.Detail($"The app could not be opened: {ex.Message}");
        }
    }

    private static void WaitForKey(SetupOptions options) {
        if (options.Unattended || Console.IsInputRedirected) {
            return;
        }

        Console.WriteLine("Press any key to close this window.");
        Console.ReadKey(true);
    }

}
