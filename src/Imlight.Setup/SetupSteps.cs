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
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Imcodec.Wad;

namespace Imlight.Setup;

/// <summary>
/// Thrown when a step cannot continue. The message is written for the person running setup.
/// </summary>
internal sealed class SetupException(string message) : Exception(message);

/// <summary>
/// The individual setup steps. Each one is safe to run again, so re-running setup updates an install.
/// </summary>
internal sealed class SetupSteps : IDisposable {

    private const string DOTNET_CHANNEL = "10.0";

    private readonly SetupOptions _options;
    private readonly HttpClient _http;

    internal SetupSteps(SetupOptions options) {
        _options = options;
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ImlightSetup", SelfUpdate.CurrentVersion.ToString()));
    }

    // Source, or Source-2 while Source is held by the running server (see KeepPreviousSource).
    private string? _sourceFolder;
    internal string SourceFolder => _sourceFolder ?? Path.Combine(_options.InstallFolder, "Source");
    internal string ServerFolder => _options.ServerFolder;

    /// <summary>True when the Server source is a server already built elsewhere: there is nothing to download or build.</summary>
    internal bool RunsInPlace => _options.BuiltServer is not null;
    internal string ConfigFile => Path.Combine(ServerFolder, "Config", "Imlight.ini");
    internal string PendingFolder => Path.Combine(_options.InstallFolder, "Pending");
    internal string PendingServerFolder => Path.Combine(PendingFolder, "Server");
    private string ImcodecFolder => Path.Combine(SourceFolder, "submodule", "Imcodec");

    // ---------------------------------------------------------------------
    // 1. Game client
    // ---------------------------------------------------------------------

    /// <summary>
    /// Finds Root.wad in the person's Wizard101 install, asking when it is not in a usual place,
    /// and remembers it so starting the server and the game needs no questions.
    /// </summary>
    internal string FindRootWad() {
        var info = InstallInfo.Load(_options.InstallFolder);
        if (_options.GameFolder is null && info.RootWad is { } saved && File.Exists(saved) && !GameLocator.IsDownloadCopy(saved)) {
            SetupLog.Info($"Using Wizard101 at {info.GameFolder ?? info.GameDataFolder}.");

            return saved;
        }

        if (_options.GameFolder is null && info.RootWad is { } gone) {
            SetupLog.Info($"Wizard101 is no longer at {gone}, so setup looks for it.");
        }

        if (_options.GameFolder is null && GameLocator.Search(info.RootWad) is { } found) {
            SetupLog.Info($"Found Wizard101 at {Path.GetDirectoryName(found)}.");
            info.RootWad = found;
            info.Save(_options.InstallFolder);

            return found;
        }

        // The background update has no window to ask in: a copy Imlight already has is enough to build with, and
        // the place the game was saved at stays as it is (Play needs the real game).
        if (_options.GameFolder is null && _options.Unattended && GameLocator.BuildOnlyCopy(_options.InstallFolder) is { } copy) {
            SetupLog.Info($"Wizard101 was not found, so the update uses the copy of its game files in {Path.GetDirectoryName(copy)}.");

            return copy;
        }

        info.RootWad = Path.GetFullPath(LocateRootWad());
        info.Save(_options.InstallFolder);

        return info.RootWad;
    }

    private string LocateRootWad() {
        if (_options.GameFolder is { } given) {
            var rootWad = ResolveRootWad(given) ?? throw new SetupException($"Root.wad was not found in {given}.");
            if (GameLocator.IsDownloadCopy(rootWad)) {
                throw new SetupException(GameLocator.DOWNLOAD_COPY_MESSAGE);
            }

            SetupLog.Info($"Using Wizard101 at {given}.");

            return rootWad;
        }

        if (_options.Unattended) {
            throw new SetupException("Wizard101 was not found on this computer. In Ahziael, click \"Update Ahziael\" at the top " +
                $"and pick your Wizard101 folder when it asks (the one with Bin and Data inside). Or close Ahziael, open the newest " +
                $"{Edition.RELEASE_ASSET} from the Releases page and paste your Wizard101 folder when it asks.");
        }

        while (true) {
            var answer = Prompt.Ask("Wizard101 was not found. Paste the folder it is installed in (the one with Data inside)");
            if (ResolveRootWad(answer.Trim('"', ' ')) is { } typed) {
                if (!GameLocator.IsDownloadCopy(typed)) {
                    return typed;
                }

                SetupLog.Info(GameLocator.DOWNLOAD_COPY_MESSAGE);
                continue;
            }

            SetupLog.Info("Root.wad is not in that folder. It should be at <folder>\\Data\\GameData\\Root.wad.");
        }
    }

    private static string? ResolveRootWad(string path) => GameLocator.ResolveRootWad(path);

    // ---------------------------------------------------------------------
    // 2. .NET SDK
    // ---------------------------------------------------------------------

    /// <summary>
    /// Returns a dotnet that has the .NET 10 SDK, installing a private copy when the computer has none.
    /// </summary>
    internal async Task<string> EnsureDotnetAsync() {
        var privateDotnet = Path.Combine(_options.InstallFolder, "dotnet",
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "dotnet.exe" : "dotnet");

        foreach (var dotnet in new[] { "dotnet", privateDotnet }) {
            if (HasSdk(dotnet)) {
                SetupLog.Info($"The .NET {DOTNET_CHANNEL} SDK is installed.");

                return dotnet;
            }
        }

        SetupLog.Info($"Installing the .NET {DOTNET_CHANNEL} SDK for Imlight only. This does not change the rest of your computer.");
        var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        var script = Path.Combine(Path.GetTempPath(), isWindows ? "dotnet-install.ps1" : "dotnet-install.sh");
        await DownloadFileAsync(isWindows ? "https://dot.net/v1/dotnet-install.ps1" : "https://dot.net/v1/dotnet-install.sh", script);

        var installDir = Path.GetDirectoryName(privateDotnet)!;
        var exitCode = isWindows
            ? await ProcessRunner.RunAsync("powershell", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                "-Channel", DOTNET_CHANNEL, "-InstallDir", installDir])
            : await ProcessRunner.RunAsync("bash", [script, "--channel", DOTNET_CHANNEL, "--install-dir", installDir]);
        if (exitCode != 0 || !HasSdk(privateDotnet)) {
            throw new SetupException($"The .NET {DOTNET_CHANNEL} SDK could not be installed. Install it yourself from https://dotnet.microsoft.com/download and run setup again.");
        }

        return privateDotnet;
    }

    private static bool HasSdk(string dotnet) {
        try {
            var output = ProcessRunner.Capture(dotnet, ["--list-sdks"]);

            return output.Split('\n').Any(line => line.TrimStart().StartsWith(DOTNET_CHANNEL.Split('.')[0] + ".", StringComparison.Ordinal));
        }
        catch (Exception) {
            // Not installed, or not on the PATH.
            return false;
        }
    }

    // ---------------------------------------------------------------------
    // 3. Source code
    // ---------------------------------------------------------------------

    // What the server is built from (repository, branch and commit, or the folder), written next to it (ServerSource.STAMP_FILE).
    private string? _sourceStamp;

    // The fingerprint of the game's message files the server is built with (GamePatch.STAMP_FILE).
    private string? _gameMessages;

    // The type dump the server is built with (GamePatch.TYPE_DUMP_STAMP_FILE).
    private string? _typeDumpName;

    /// <summary>
    /// Downloads the latest Imlight source and the exact Imcodec version it uses. Git is not needed. With a source
    /// folder on this PC (the Server source card), that folder is copied instead and left as it is.
    /// </summary>
    internal async Task DownloadSourceAsync() {
        if (_options.SourceProblem is { } problem) {
            throw new SetupException(problem + " Change the Server source on the Server tab of the app, then update again.");
        }

        if (_options.LocalCheckout is { } checkout) {
            await CopyCheckoutAsync(checkout);

            return;
        }

        var repo = _options.Repository;
        var branch = _options.Branch;

        // A release builds the server from the exact commit it was made from, so the app and the server are always the
        // same version even when the branch already has the next release's changes. Another GitHub copy (the Server
        // source card) and older releases follow the branch as before.
        var pinned = PinnedCommit(repo, branch);
        SetupLog.Info(pinned is not null
            ? $"Downloading Imlight {SelfUpdate.CurrentVersion} from github.com/{repo} (commit {pinned[..7]}).."
            : $"Downloading Imlight from github.com/{repo} ({branch})..");
        // Only remembered so the app can tell when the branch has something newer; the build does not need it.
        var commit = pinned ?? await ServerSource.LatestCommitAsync(repo, branch);
        _sourceStamp = commit is not null ? ServerSource.Stamp(repo, branch, commit) : null;
        var (imcodecRepo, imcodecCommit) = await ImcodecVersionAsync(repo, pinned ?? branch);

        KeepPreviousSource();
        await DownloadAndExtractAsync(pinned is not null
            ? $"https://codeload.github.com/{repo}/zip/{pinned}"
            : $"https://codeload.github.com/{repo}/zip/refs/heads/{branch}", SourceFolder);
        SetupLog.Info("Downloading Imcodec..");
        await DownloadAndExtractAsync($"https://codeload.github.com/{imcodecRepo}/zip/{imcodecCommit}", ImcodecFolder);
    }

    /// <summary>The commit this release was made from, when the server comes from the release's own repository and branch.</summary>
    internal static string? PinnedCommit(string repo, string branch)
        => SelfUpdate.SourceCommit is { } commit
           && repo.Equals(SelfUpdate.RELEASE_REPOSITORY, StringComparison.OrdinalIgnoreCase)
           && branch.Equals(ServerSource.DEFAULT_BRANCH, StringComparison.Ordinal)
            ? commit
            : null;

    /// <summary>Which Imcodec repository and commit a branch (or commit) of Imlight uses, read from GitHub.</summary>
    private async Task<(string Repository, string Commit)> ImcodecVersionAsync(string repo, string branch) {
        var submodule = await GetJsonAsync($"https://api.github.com/repos/{repo}/contents/submodule/Imcodec?ref={Uri.EscapeDataString(branch)}");
        var imcodecCommit = submodule.GetProperty("sha").GetString()
            ?? throw new SetupException("Could not tell which Imcodec version Imlight uses.");
        var imcodecRepo = RepositoryFromUrl(submodule.TryGetProperty("submodule_git_url", out var url) ? url.GetString() : null)
            ?? "Jooty/Imcodec";
        SetupLog.Detail($"Imcodec: {imcodecRepo} at {imcodecCommit}");

        return (imcodecRepo, imcodecCommit);
    }

    /// <summary>
    /// Copies an Imlight source folder on this PC into the Source folder, so the build and the game files it needs never
    /// touch the person's own folder. Its own Imcodec is used when it has one; otherwise the version it names is downloaded.
    /// </summary>
    private async Task CopyCheckoutAsync(string checkout) {
        var from = Path.GetFullPath(checkout).TrimEnd(Path.DirectorySeparatorChar, '/');
        var source = Path.GetFullPath(SourceFolder).TrimEnd(Path.DirectorySeparatorChar);
        if (IsSameOrInside(from, source) || IsSameOrInside(source, from)) {
            throw new SetupException($"{from} is the app's own working folder. Pick your own Imlight folder under Server source on the Server tab of the app.");
        }

        SetupLog.Info($"Copying Imlight from {from}. Your folder is not changed..");
        _sourceStamp = $"folder {from}";
        KeepPreviousSource();
        CopySourceTree(from, SourceFolder);
        if (Directory.Exists(Path.Combine(ImcodecFolder, "src"))) {
            SetupLog.Detail("Using the Imcodec in the folder's submodule\\Imcodec.");

            return;
        }

        // The submodule was never checked out: git knows the exact version, otherwise GitHub does for the folder's repository.
        var (repo, branch) = GitRemote(from) ?? (Edition.DEFAULT_REPOSITORY, ServerSource.DEFAULT_BRANCH);
        var commit = GitCapture(from, "rev-parse", "HEAD:submodule/Imcodec");
        var (imcodecRepo, imcodecCommit) = commit is { Length: 40 }
            ? (RepositoryFromUrl(GitModulesUrl(from)) ?? "Jooty/Imcodec", commit)
            : await ImcodecVersionAsync(repo, branch);
        SetupLog.Info("Downloading Imcodec..");
        if (Directory.Exists(ImcodecFolder)) {
            Directory.Delete(ImcodecFolder, recursive: true);
        }

        await DownloadAndExtractAsync($"https://codeload.github.com/{imcodecRepo}/zip/{imcodecCommit}", ImcodecFolder);
    }

    private static bool IsSameOrInside(string path, string folder)
        => path.Equals(folder, StringComparison.OrdinalIgnoreCase)
           || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // Build output, git's own data and editor folders are left behind; only the source is needed.
    private static readonly string[] SKIPPED_FOLDERS = [".git", "bin", "obj", ".vs", ".idea"];

    private static void CopySourceTree(string from, string to) {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from)) {
            // A submodule's .git is a file pointing into the parent's .git folder.
            if (!Path.GetFileName(file).Equals(".git", StringComparison.OrdinalIgnoreCase)) {
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
            }
        }

        foreach (var folder in Directory.EnumerateDirectories(from)) {
            if (!SKIPPED_FOLDERS.Contains(Path.GetFileName(folder), StringComparer.OrdinalIgnoreCase)) {
                CopySourceTree(folder, Path.Combine(to, Path.GetFileName(folder)));
            }
        }
    }

    /// <summary>The GitHub repository and branch a git folder came from, or null without git or a GitHub remote.</summary>
    private static (string Repository, string Branch)? GitRemote(string folder) {
        var repo = RepositoryFromUrl(GitCapture(folder, "remote", "get-url", "origin"));
        var branch = GitCapture(folder, "rev-parse", "--abbrev-ref", "HEAD");

        return repo is null ? null : (repo, branch is null or "HEAD" ? ServerSource.DEFAULT_BRANCH : branch);
    }

    private static string? GitCapture(string folder, params string[] arguments) {
        // Only the folder's own git: a folder without one would answer for whatever repository it sits inside.
        var own = Path.Combine(folder, ".git");
        if (!Directory.Exists(own) && !File.Exists(own)) {
            return null;
        }

        try {
            var output = ProcessRunner.Capture("git", ["-C", folder, .. arguments]).Trim();

            return output.Length > 0 ? output : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) {
            // Git is not installed.
            return null;
        }
    }

    /// <summary>The Imcodec address in a folder's .gitmodules, read without git.</summary>
    private static string? GitModulesUrl(string folder) {
        var file = Path.Combine(folder, ".gitmodules");

        return File.Exists(file)
            ? File.ReadLines(file).Select(line => line.Trim())
                .Where(line => line.StartsWith("url", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
                .Select(line => line[(line.IndexOf('=') + 1)..].Trim())
                .FirstOrDefault(url => url.Contains("Imcodec", StringComparison.OrdinalIgnoreCase))
            : null;
    }

    private static string? RepositoryFromUrl(string? gitUrl) {
        // https://github.com/Jooty/Imcodec.git -> Jooty/Imcodec
        if (gitUrl is null || !gitUrl.Contains("github.com", StringComparison.OrdinalIgnoreCase)) {
            return null;
        }

        var path = gitUrl[(gitUrl.IndexOf("github.com", StringComparison.OrdinalIgnoreCase) + "github.com".Length)..]
            .Trim('/', ':');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) {
            path = path[..^4];
        }

        return path.Count(c => c == '/') == 1 ? path : null;
    }

    private async Task DownloadAndExtractAsync(string url, string targetFolder) {
        var zipPath = Path.Combine(Path.GetTempPath(), $"imlight-setup-{Guid.NewGuid():N}.zip");
        try {
            await DownloadFileAsync(url, zipPath);
            Directory.CreateDirectory(targetFolder);
            var root = Path.GetFullPath(targetFolder) + Path.DirectorySeparatorChar;

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries) {
                // GitHub puts everything in one top folder (Imlight-quality-assurance/); drop it.
                var slash = entry.FullName.IndexOf('/');
                var relative = slash < 0 ? "" : entry.FullName[(slash + 1)..];
                if (relative.Length == 0) {
                    continue;
                }

                var target = Path.GetFullPath(Path.Combine(root, relative));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                if (relative.EndsWith('/')) {
                    Directory.CreateDirectory(target);

                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
        }
        finally {
            File.Delete(zipPath);
        }
    }

    // ---------------------------------------------------------------------
    // 4. Generator inputs
    // ---------------------------------------------------------------------

    /// <summary>
    /// Puts the two files Imcodec needs in place: the type dump and the message definitions, which come
    /// from the person's own game client, so nothing copyrighted is ever downloaded or shared.
    /// </summary>
    /// <summary>
    /// The type dump of the newest game version in <paramref name="folders"/>, going by the revision number its name
    /// starts with (r813697_Wizard_1_620.json beats r806919_Wizard_1_610.json), or null when there is none.
    /// </summary>
    internal static string? NewestTypeDump(params string[] folders)
        => folders.Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*.json"))
            .OrderByDescending(TypeDumpRevision)
            .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    private static long TypeDumpRevision(string path) {
        var match = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(path), @"^r(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success && long.TryParse(match.Groups[1].Value, out var revision) ? revision : -1;
    }

    internal void PrepareGeneratorInputs(string rootWadPath) {
        var typeInput = Path.Combine(ImcodecFolder, "src", "Imcodec.ObjectProperty", "GeneratorInput");
        var messageInput = Path.Combine(ImcodecFolder, "src", "Imcodec.MessageLayer", "GeneratorInput");
        Directory.CreateDirectory(typeInput);
        Directory.CreateDirectory(messageInput);

        // The type dump: the person's own, else the newest game version's of the ones this repository ships
        // (data/typedump, read from each new Wizard101 program: the Ahmarra update of 2026-11-12 changed the layout
        // of players, creatures and battles, so a server built on an older dump can't talk to the patched game)
        // and, for an older Imcodec, the one it used to ship for its tests (gone since its 2026-10-27 update).
        var typeDump = _options.TypeDump
            ?? NewestTypeDump(Path.Combine(SourceFolder, "data", "typedump"), Path.Combine(ImcodecFolder, "test", "CodeGen", "Inputs"))
            ?? throw new SetupException("No type dump was found. Make one with wiztype and run setup again with --type-dump \"<file>\".");
        if (!File.Exists(typeDump)) {
            throw new SetupException($"The type dump {typeDump} does not exist.");
        }

        // Only one dump may sit there: a dump from an older game version next to it would be built in as well.
        foreach (var stale in Directory.EnumerateFiles(typeInput, "*.json")) {
            if (!string.Equals(Path.GetFileName(stale), Path.GetFileName(typeDump), StringComparison.OrdinalIgnoreCase)) {
                File.Delete(stale);
            }
        }

        File.Copy(typeDump, Path.Combine(typeInput, Path.GetFileName(typeDump)), overwrite: true);
        SetupLog.Info($"Using type dump {Path.GetFileName(typeDump)}.");
        _typeDumpName = Path.GetFileName(typeDump);

        // The message definitions, read straight out of the game's Root.wad.
        using var stream = File.OpenRead(rootWadPath);
        var archive = ArchiveParser.Parse(stream)
            ?? throw new SetupException($"{rootWadPath} could not be read. Make sure the game is fully installed and patched.");

        // Message files from an older game version would be built in next to these ones.
        foreach (var stale in Directory.EnumerateFiles(messageInput, "*.xml")) {
            File.Delete(stale);
        }

        var count = 0;
        var read = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in archive.Files.Keys) {
            if (!GamePatch.IsMessageFile(name)) {
                continue;
            }

            var fileName = Path.GetFileName(name.Replace('\\', '/'));
            var data = archive.OpenFile(name)
                ?? throw new SetupException($"{name} could not be read from Root.wad.");
            var bytes = data.ToArray();
            File.WriteAllBytes(Path.Combine(messageInput, fileName), bytes);
            read[fileName] = bytes;
            SetupLog.Detail($"Extracted {name}");
            count++;
        }

        // Written next to the server, so the app can tell when Wizard101 patches its messages (GamePatch).
        _gameMessages = GamePatch.Fingerprint(read);

        if (count == 0) {
            throw new SetupException("No message files were found in Root.wad. Make sure the game is fully installed and patched.");
        }

        SetupLog.Info($"Read {count} message files from your game.");
    }

    // ---------------------------------------------------------------------
    // 5. Build
    // ---------------------------------------------------------------------

    // ---------------------------------------------------------------------
    // Quicker builds
    // ---------------------------------------------------------------------
    // Every update used to download the source into an empty folder and build all of it, Imcodec's generated game types
    // included (about 2 minutes on a fast PC, more on most). The last update's Source folder is now kept beside the new
    // one, its build folders (obj, bin) are moved over, and every file that did not change gets its old time back, so
    // the build only does the projects whose files changed (a server change: about 40% quicker; Imcodec and the game
    // types are skipped when the game did not change). A quick build that fails is done again from nothing.

    private string PreviousSourceFolder => SourceFolder + ".previous";

    /// <summary>Moves the last update's Source folder aside (Source.previous) instead of deleting it.</summary>
    private void KeepPreviousSource() {
        try {
            if (Directory.Exists(PreviousSourceFolder)) {
                Directory.Delete(PreviousSourceFolder, recursive: true);
            }

            if (Directory.Exists(SourceFolder)) {
                Directory.Move(SourceFolder, PreviousSourceFolder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            SetupLog.Detail("The last build could not be kept for a quicker build: " + ex.Message);
            try {
                if (Directory.Exists(SourceFolder)) {
                    Directory.Delete(SourceFolder, recursive: true);
                }
            }
            catch (Exception held) when (held is IOException or UnauthorizedAccessException && _sourceFolder is null) {
                // A server that took a live patch held a file of the Source folder open. The update is built in Source-2
                // instead, which nothing holds; Source is used again once the server has restarted.
                SetupLog.Detail("The Source folder is held by the running server (" + held.Message + "), so this update is built in Source-2.");
                _sourceFolder = Path.Combine(_options.InstallFolder, "Source-2");
                KeepPreviousSource();
            }
        }

        // A Source-2 left by an earlier update is not needed once Source is free again.
        if (_sourceFolder is null) {
            try {
                var spare = Path.Combine(_options.InstallFolder, "Source-2");
                if (Directory.Exists(spare)) {
                    Directory.Delete(spare, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                SetupLog.Detail("An old Source-2 folder could not be removed yet: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Takes the last build's obj and bin folders into the new Source folder and gives unchanged files their old times.
    /// True when there was a last build to reuse. Source.previous is removed either way.
    /// </summary>
    private bool ReusePreviousBuild() {
        var previous = PreviousSourceFolder;
        if (!Directory.Exists(previous)) {
            return false;
        }

        var moved = 0;
        var kept = 0;
        var unchanged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try {
            var pending = new Stack<string>();
            pending.Push(previous);
            while (pending.Count > 0) {
                var folder = pending.Pop();
                var relative = Path.GetRelativePath(previous, folder);
                var newFolder = relative == "." ? SourceFolder : Path.Combine(SourceFolder, relative);
                if (!Directory.Exists(newFolder)) {
                    continue;
                }

                foreach (var sub in Directory.EnumerateDirectories(folder)) {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("obj", StringComparison.OrdinalIgnoreCase) || name.Equals("bin", StringComparison.OrdinalIgnoreCase)) {
                        var target = Path.Combine(newFolder, name);
                        if (!Directory.Exists(target)) {
                            Directory.Move(sub, target);
                            moved++;
                        }
                    }
                    else if (!name.StartsWith('.')) {
                        pending.Push(sub);
                    }
                }

                foreach (var file in Directory.EnumerateFiles(folder)) {
                    var newFile = Path.Combine(newFolder, Path.GetFileName(file));
                    if (File.Exists(newFile) && SameBytes(file, newFile)) {
                        File.SetLastWriteTimeUtc(newFile, File.GetLastWriteTimeUtc(file));
                        unchanged.Add(Path.GetFullPath(newFile));
                        kept++;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            // Whatever was not carried over is simply built again.
            SetupLog.Detail("Part of the last build could not be reused: " + ex.Message);
        }

        // Every new or changed file is newer than the last build, whatever time the download gave it (a file's time in
        // GitHub's zip is its commit's, which can be older than the last build): it is built again for sure.
        if (moved > 0) {
            var now = DateTime.UtcNow;
            foreach (var file in Directory.EnumerateFiles(SourceFolder, "*", SearchOption.AllDirectories)) {
                var full = Path.GetFullPath(file);
                if (unchanged.Contains(full) || IsBuildOutput(Path.GetRelativePath(SourceFolder, full))) {
                    continue;
                }

                try {
                    File.SetLastWriteTimeUtc(full, now);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    // A file that cannot be marked new means the build cannot be trusted to see it: build everything.
                    SetupLog.Detail($"Could not mark {full} as new ({ex.Message}), so the whole server is built.");
                    RemoveBuildOutput(SourceFolder);
                    moved = 0;
                    break;
                }
            }
        }

        try {
            Directory.Delete(previous, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            SetupLog.Detail("The last build's folder could not be removed yet: " + ex.Message);
        }

        SetupLog.Detail($"Quicker build: reused {moved} build folders and {kept} unchanged files from the last build.");

        return moved > 0;
    }

    private static bool IsBuildOutput(string relative)
        => relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("obj", StringComparison.OrdinalIgnoreCase) || part.Equals("bin", StringComparison.OrdinalIgnoreCase));

    private static bool SameBytes(string a, string b) {
        var infoA = new FileInfo(a);
        var infoB = new FileInfo(b);
        if (infoA.Length != infoB.Length) {
            return false;
        }

        using var streamA = infoA.OpenRead();
        using var streamB = infoB.OpenRead();
        var bufferA = new byte[81920];
        var bufferB = new byte[81920];
        int read;
        while ((read = streamA.Read(bufferA, 0, bufferA.Length)) > 0) {
            var readB = 0;
            while (readB < read) {
                var got = streamB.Read(bufferB, readB, read - readB);
                if (got == 0) {
                    return false;
                }

                readB += got;
            }

            if (!bufferA.AsSpan(0, read).SequenceEqual(bufferB.AsSpan(0, read))) {
                return false;
            }
        }

        return true;
    }

    /// <summary>Removes every obj and bin folder in the Source folder, for a build from nothing.</summary>
    private static void RemoveBuildOutput(string sourceFolder) {
        foreach (var folder in Directory.EnumerateDirectories(sourceFolder, "*", SearchOption.AllDirectories)
                     .Where(f => Path.GetFileName(f) is "obj" or "bin").OrderByDescending(f => f.Length).ToList()) {
            try {
                if (Directory.Exists(folder)) {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                SetupLog.Detail($"Could not remove {folder}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Builds the server into the server folder, keeping the configuration, logs and database already there.
    /// </summary>
    /// <param name="dotnet">The dotnet to build with.</param>
    /// <param name="toPending">If true, the build is kept in the Pending folder and the running server is not touched.</param>
    internal async Task BuildServerAsync(string dotnet, bool toPending = false) {
        var project = Path.Combine(SourceFolder, "src", "Imlight.Director", "Imlight.Director.csproj");
        var staging = Path.Combine(_options.InstallFolder, "Build");
        if (Directory.Exists(staging)) {
            Directory.Delete(staging, recursive: true);
        }

        var reused = ReusePreviousBuild();
        SetupLog.Info(reused
            ? "Building the server. Only what changed since the last build is built again."
            : "Building the server. The first build downloads its packages and can take several minutes.");
        // Run from the source folder so its global.json picks the .NET 10 SDK even when a newer one is installed:
        // Imcodec builds an MSBuild task against the running SDK's own MSBuild, which only compiles on .NET 10.
        string[] publish = ["publish", project, "-c", "Release", "-r", RuntimeIdentifier(), "--self-contained", "true", "-o", staging, "-nologo"];
        // Ahziael's Live patches switch (off by default): the server part is built so fixes can go into it while it runs.
        // The other program parts this server is built from, so the next update can tell before it builds whether it can go
        // straight into the running server (LiveUpdate.EarlyWhyNot).
        string? sourceParts = null;
        if (File.Exists(Path.Combine(_options.InstallFolder, ServerManager.LIVE_PATCHES_ON_FILE))) {
            sourceParts = SourceParts.Hash(SourceFolder);
            SetupLog.Info("Live patches are on, so the server is built ready for fixes that go in without a restart.");
            // Without the repository's commit stamped in, a part whose code didn't change builds to the same file, so an
            // update that only changes the server's own code can go into the running server (LiveUpdate).
            publish = [.. publish, "-p:LivePatches=true", "-p:IncludeSourceRevisionInInformationalVersion=false", "-p:EnableSourceLink=false",
                "-p:EnableSourceControlManagerQueries=false"];
        }
        var exitCode = await ProcessRunner.RunAsync(dotnet, publish, showProgress: true, workingDirectory: SourceFolder, lowPriority: toPending);
        if (exitCode != 0 && reused) {
            // The last build's leftovers are never a reason for an update to fail: the whole server is built again.
            SetupLog.Info("The quick build did not work, so the whole server is built again (a few minutes).");
            RemoveBuildOutput(SourceFolder);
            if (Directory.Exists(staging)) {
                Directory.Delete(staging, recursive: true);
            }

            exitCode = await ProcessRunner.RunAsync(dotnet, publish, showProgress: true, workingDirectory: SourceFolder, lowPriority: toPending);
        }

        if (exitCode != 0) {
            throw new SetupException("The server could not be built. The errors are in the setup log.");
        }

        if (_sourceStamp is not null) {
            File.WriteAllText(Path.Combine(staging, ServerSource.STAMP_FILE), _sourceStamp);
        }

        if (sourceParts is not null && Directory.Exists(Path.Combine(staging, "live-patches"))) {
            File.WriteAllText(Path.Combine(staging, "live-patches", LiveUpdate.SOURCE_PARTS), sourceParts);
        }

        if (_gameMessages is not null) {
            File.WriteAllText(Path.Combine(staging, GamePatch.STAMP_FILE), _gameMessages);
        }

        if (_typeDumpName is not null) {
            File.WriteAllText(Path.Combine(staging, GamePatch.TYPE_DUMP_STAMP_FILE), _typeDumpName);
        }

        // The app's own version, for the server's .ver command.
        File.WriteAllText(Path.Combine(staging, "ahziael-version.txt"), SelfUpdate.CurrentVersion.ToString());

        if (toPending) {
            // An older update still waiting for a server restart is replaced by this one; its mark goes first, so the
            // server never starts with a half-replaced folder. --apply-update marks this one if it has to wait.
            var waiting = Path.Combine(PendingFolder, ServerUpdate.WAITING_FILE);
            if (File.Exists(waiting)) {
                File.Delete(waiting);
            }

            if (Directory.Exists(PendingServerFolder)) {
                Directory.Delete(PendingServerFolder, recursive: true);
            }

            Directory.CreateDirectory(PendingFolder);
            Directory.Move(staging, PendingServerFolder);

            return;
        }

        InstallServer(staging);
        ClearUnfinishedMark(_options.InstallFolder);
        Directory.Delete(staging, recursive: true);

        // An older update left waiting for a restart would put the older server back the next time it starts.
        if (Directory.Exists(PendingServerFolder)) {
            Directory.Delete(PendingServerFolder, recursive: true);
        }

        if (File.Exists(Path.Combine(PendingFolder, ServerUpdate.WAITING_FILE))) {
            File.Delete(Path.Combine(PendingFolder, ServerUpdate.WAITING_FILE));
        }
    }

    /// <summary>
    /// Puts the server that --prepare-update built in place. The server must not be running.
    /// </summary>
    internal void InstallPendingServer() {
        if (RunsInPlace) {
            return;
        }

        if (!Directory.Exists(PendingServerFolder)) {
            throw new SetupException("There is no prepared update to install.");
        }

        // Never a server built by another version: with releases minutes apart, a newer one's build could be sitting
        // here. It is rebuilt for this version instead.
        var builtBy = BuiltBy(PendingServerFolder);
        if (SelfUpdate.CurrentVersion != new Version(0, 0, 0) && builtBy is not null && builtBy != SelfUpdate.CurrentVersion) {
            Directory.Delete(PendingServerFolder, recursive: true);
            File.Delete(Path.Combine(PendingFolder, ServerUpdate.WAITING_FILE));
            throw new SetupException($"The prepared server is Imlight {builtBy}, not {SelfUpdate.CurrentVersion}, so it is not put in. " +
                "Click Update Ahziael to build the right one.");
        }

        InstallServer(PendingServerFolder);
        ClearUnfinishedMark(_options.InstallFolder);
        Directory.Delete(PendingServerFolder, recursive: true);
        File.Delete(Path.Combine(PendingFolder, ServerUpdate.WAITING_FILE));
    }

    /// <summary>
    /// Copies in the game data of the server waiting in the Pending folder while the server runs (its program waits, or
    /// goes in live: LiveUpdate). The same files are kept and skipped as at a full install.
    /// </summary>
    internal void InstallDataNow(ServerUpdateSort sort) {
        var data = new HashSet<string>(sort.LiveData.Concat(sort.LaterData), StringComparer.OrdinalIgnoreCase);
        if (RunsInPlace || data.Count == 0 || !Directory.Exists(PendingServerFolder)) {
            return;
        }

        var shipped = ShippedExtraFiles.Load(ServerFolder);
        CopyFolder(PendingServerFolder, ServerFolder, keepIfPresent: ["spiraldb-extra/DropOdds.json"], shipped, data.Contains);
        shipped.Save(ServerFolder);
    }

    /// <summary>The version of Ahziael that built the server waiting in the Pending folder, or null when there is none.</summary>
    internal Version? PendingServerBuiltBy() => Directory.Exists(PendingServerFolder) ? BuiltBy(PendingServerFolder) : null;

    /// <summary>The version of Ahziael that built a server folder (its ahziael-version.txt), or null when it doesn't say.</summary>
    internal static Version? BuiltBy(string serverFolder) {
        try {
            var file = Path.Combine(serverFolder, "ahziael-version.txt");

            return File.Exists(file) ? SelfUpdate.ParseVersion(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Interrupted updates
    // ---------------------------------------------------------------------

    /// <summary>
    /// Left in the Pending folder while a server build is being copied over the Server folder, naming the build. If the
    /// copy is cut off (the PC turned off, the program closed), the Server folder holds a mix of two versions; this mark
    /// says so, and <see cref="FinishInterruptedInstall"/> copies the same build again to make it whole.
    /// </summary>
    internal const string UNFINISHED_FILE = "install-not-finished.txt";

    private static string UnfinishedMark(string installFolder) => Path.Combine(installFolder, "Pending", UNFINISHED_FILE);

    private static void ClearUnfinishedMark(string installFolder) {
        if (File.Exists(UnfinishedMark(installFolder))) {
            File.Delete(UnfinishedMark(installFolder));
        }
    }

    /// <summary>Whether an earlier update stopped halfway through putting the server in.</summary>
    internal static bool InstallWasInterrupted(string installFolder) => File.Exists(UnfinishedMark(installFolder));

    /// <summary>
    /// Finishes an update that stopped halfway through putting the server in, by copying the same build in again. The
    /// server must not be running. Call it while holding the <see cref="UpdateLock"/>.
    /// </summary>
    /// <returns>What happened, for the log, or null when nothing was interrupted.</returns>
    internal static string? FinishInterruptedInstall(string installFolder) {
        var mark = UnfinishedMark(installFolder);
        if (!File.Exists(mark)) {
            return null;
        }

        var build = File.ReadAllText(mark).Trim();
        if (build.Length == 0 || !Directory.Exists(build) || !Directory.EnumerateFileSystemEntries(build).Any()) {
            // The build it came from is gone: a rebuild (Update Ahziael) is the only way to make the server whole.
            return "An earlier update stopped halfway and its files are gone. Click Update Ahziael to repair the server.";
        }

        using var steps = new SetupSteps(SetupOptions.Parse(["--dir", installFolder]));
        steps.InstallServer(build);
        File.Delete(mark);
        Directory.Delete(build, recursive: true);
        File.Delete(Path.Combine(installFolder, "Pending", ServerUpdate.WAITING_FILE));

        return $"Finished an earlier update that had stopped halfway (Imlight {BuiltBy(steps.ServerFolder)?.ToString() ?? "unknown version"}).";
    }

    /// <summary>
    /// What installing the server --prepare-update built would change, or null when there is none to install (a server
    /// that runs where it is, or nothing prepared).
    /// </summary>
    internal ServerUpdateSort? SortPendingServer()
        => RunsInPlace || !Directory.Exists(PendingServerFolder) ? null : ServerUpdate.Sort(PendingServerFolder, ServerFolder);

    /// <summary>
    /// Leaves the server --prepare-update built in the Pending folder, marked to go in when the server next starts or
    /// when Ahziael restarts it for the update.
    /// </summary>
    internal void LeavePendingServerForRestart()
        => File.WriteAllText(Path.Combine(PendingFolder, ServerUpdate.WAITING_FILE), SelfUpdate.CurrentVersion.ToString());

    /// <summary>Whether a prepared server waits for the server to restart (<see cref="LeavePendingServerForRestart"/>).</summary>
    internal static bool ServerWaits(string installFolder)
        => File.Exists(Path.Combine(installFolder, "Pending", ServerUpdate.WAITING_FILE))
           && Directory.Exists(Path.Combine(installFolder, "Pending", "Server"));

    private void InstallServer(string build) {
        Directory.CreateDirectory(PendingFolder);
        File.WriteAllText(UnfinishedMark(_options.InstallFolder), Path.GetFullPath(build));
        var existingConfig = File.Exists(ConfigFile);
        // DropOdds.json is tuned by hand on this PC (the drop chances of every Wizard404 drop table), so an update keeps it.
        // Any other spiraldb-extra file changed or deleted on this PC is kept as it is too (ShippedExtraFiles).
        var shipped = ShippedExtraFiles.Load(ServerFolder);
        CopyFolder(build, ServerFolder, keepIfPresent: ["Config/Imlight.ini", "spiraldb-extra/DropOdds.json"], shipped);
        shipped.Save(ServerFolder);
        if (!File.Exists(Path.Combine(build, ServerSource.STAMP_FILE))) {
            // An older build's stamp would say the server is still that version.
            File.Delete(Path.Combine(ServerFolder, ServerSource.STAMP_FILE));
        }

        // A kept configuration gets the settings this version added, so they show up in the app.
        var defaults = Path.Combine(build, "Config", "Imlight.ini");
        if (existingConfig && File.Exists(defaults)) {
            var lines = File.ReadAllLines(ConfigFile).ToList();
            var added = IniFile.AddMissing(lines, File.ReadAllLines(defaults));
            var updated = IniFile.UpdateChangedDefaults(lines);
            if (added > 0 || updated > 0) {
                File.WriteAllLines(ConfigFile, lines);
                SetupLog.Detail($"Added {added} new settings to Config\\Imlight.ini and moved {updated} to their new defaults.");
            }
        }
    }

    private static string RuntimeIdentifier() {
        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
            : "linux";
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

        return $"{os}-{arch}";
    }

    /// <summary>
    /// A custom area file (spiraldb-extra/ZoneObjects) the Manager's Customs tab saved: it has "EditedInManager", and
    /// an update keeps it, so the changes made in the app are not replaced by the shipped file.
    /// </summary>
    internal static bool IsEditedArea(string relative, string target) {
        if (!relative.StartsWith("spiraldb-extra/ZoneObjects/", StringComparison.OrdinalIgnoreCase)
            || !relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        try {
            return File.ReadAllText(target).Contains("\"EditedInManager\"", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    private static void CopyFolder(string from, string to, string[] keepIfPresent, ShippedExtraFiles shipped, Func<string, bool>? only = null) {
        var kept = 0;
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) {
            var relative = Path.GetRelativePath(from, file).Replace('\\', '/');
            if (only is not null && !only(relative)) {
                continue;
            }

            var target = Path.Combine(to, relative);
            var covered = ShippedExtraFiles.Covers(relative);
            var keep = File.Exists(target) && keepIfPresent.Contains(relative, StringComparer.OrdinalIgnoreCase);
            if (!keep && File.Exists(target) && IsEditedArea(relative, target)) {
                SetupLog.Detail($"Kept {relative}: it was changed in the Customs tab.");
                keep = true;
            }

            if (!keep && covered && shipped.KeepReason(relative, target) is { } reason) {
                SetupLog.Detail($"Kept {relative}: {reason}.");
                kept++;
                keep = true;
            }

            if (covered) {
                shipped.Add(relative, file);
            }

            if (keep) {
                continue;
            }

            // A file the update did not change is left alone, so a running server's files are only touched when they changed.
            if (ServerUpdate.SameFile(file, target)) {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }

        if (kept > 0) {
            SetupLog.Info($"Kept {kept} spiraldb-extra {(kept == 1 ? "file" : "files")} you changed or deleted on this PC.");
        }
    }

    // ---------------------------------------------------------------------
    // 6. Configuration
    // ---------------------------------------------------------------------

    /// <summary>
    /// Asks for the admin account on a first install. An existing configuration is left alone.
    /// </summary>
    internal void Configure(bool isNewConfig) {
        if (!isNewConfig) {
            SetupLog.Info("Kept your existing settings in Config\\Imlight.ini.");

            return;
        }

        var username = _options.Unattended ? "admin" : Prompt.Ask("Admin account username", "admin");
        var password = _options.AdminPassword
            ?? (_options.Unattended ? throw new SetupException("Pass --admin-password when running setup unattended.")
                                    : Prompt.AskSecret("Admin account password"));
        var lines = File.ReadAllLines(ConfigFile).ToList();
        IniFile.Set(lines, "Database", "AdminAccountUsername", username);
        IniFile.Set(lines, "Database", "AdminAccountPassword", password);
        // Imlight.exe serves the game files from the player's own Wizard101 at this address when the server starts.
        IniFile.Set(lines, "Patch Server", "PatchServerInternalUrl", "http://127.0.0.1:12369");
        File.WriteAllLines(ConfigFile, lines);
        SetupLog.Info("Saved your settings to Config\\Imlight.ini.");
    }

    // ---------------------------------------------------------------------
    // 7. Shortcuts
    // ---------------------------------------------------------------------

    /// <summary>
    /// Installs Imlight.exe (this program, which starts, plays, updates and uninstalls), adds its desktop
    /// shortcut, and lists Imlight under Settings, Apps.
    /// </summary>
    internal async Task CreateShortcutsAsync() {
        var exe = Path.Combine(_options.InstallFolder, InstalledCommands.INSTALLED_EXE);
        InstallSelf(exe);

        // Left behind by the first version of setup.
        foreach (var old in new[] { "Start Imlight Server.cmd", "Update Imlight.exe" }) {
            File.Delete(Path.Combine(_options.InstallFolder, old));
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
            return;
        }

        InstalledCommands.RegisterUninstaller(_options.InstallFolder, SelfUpdate.CurrentVersion.ToString());

        var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), InstalledCommands.SHORTCUT_FOLDER);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        Directory.CreateDirectory(Path.Combine(ServerFolder, "logs"));

        // The app holds everything, so its desktop shortcut is the only one. Earlier versions added a
        // Start menu folder and more shortcuts; they are removed.
        foreach (var old in new[] { InstalledCommands.PANEL_SHORTCUT, InstalledCommands.START_SHORTCUT, InstalledCommands.PLAY_SHORTCUT }) {
            File.Delete(Path.Combine(desktop, old));
        }

        // The shortcut under the app's old name; the new one is made below.
        foreach (var oldName in Edition.OLD_NAMES) {
            File.Delete(Path.Combine(desktop, oldName + ".lnk"));
        }

        try {
            if (Directory.Exists(startMenu)) {
                Directory.Delete(startMenu, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            SetupLog.Detail($"The old Start menu folder could not be removed: {ex.Message}");
        }

        var shortcuts = new List<(string Path, string Target, string Arguments)> {
            (Path.Combine(desktop, InstalledCommands.APP_SHORTCUT), exe, ""),
        };

        // Windows has no .NET API for shortcuts; the shell's scripting object makes them.
        var script = string.Join("\n", shortcuts.Select(s =>
            $"$s = $shell.CreateShortcut('{Escape(s.Path)}'); $s.TargetPath = '{Escape(s.Target)}'; " +
            $"$s.Arguments = '{Escape(s.Arguments)}'; $s.WorkingDirectory = '{Escape(_options.InstallFolder)}'; " +
            // The app opens its own window, so its console starts minimized.
            (s.Target == exe && s.Arguments.Length == 0 ? "$s.WindowStyle = 7; " : "") + "$s.Save()"));
        var exitCode = await ProcessRunner.RunAsync("powershell",
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", "$shell = New-Object -ComObject WScript.Shell\n" + script]);
        if (exitCode != 0) {
            SetupLog.Info($"The desktop shortcut could not be created. Open \"{exe}\" instead.");
        }

        static string Escape(string value) => value.Replace("'", "''");
    }

    /// <summary>
    /// Copies this program into the install folder as Imlight.exe. A running copy is moved aside first,
    /// which Windows allows, and removed the next time.
    /// </summary>
    private static void InstallSelf(string target) {
        var self = Environment.ProcessPath;
        // A server setup or setup-only build must never replace Ahziael. InstallSelf belongs to
        // ImlightManager/Imlight.exe; ImlightSetup has no manager window and must remain a setup
        // program. A setup-only --source-folder build copied over Imlight.exe previously, leaving
        // a launcher-sized executable that exits and breaks every desktop/start-menu shortcut.
        var editionAssembly = typeof(SetupSteps).Assembly.GetName().Name;
        if (!string.Equals(editionAssembly, "ImlightManager", StringComparison.OrdinalIgnoreCase)) {
            SetupLog.Detail($"The setup edition '{editionAssembly}' was not installed as the Ahziael executable.");
            return;
        }

        var aside = target + ".old";
        foreach (var old in Directory.EnumerateFiles(Path.GetDirectoryName(target)!, Path.GetFileName(target) + ".old*")) {
            try {
                File.Delete(old);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                // Still running from an earlier update (the program that serves the game files to a server left
                // running through an update); removed next time.
            }
        }

        if (File.Exists(aside)) {
            aside = $"{target}.old{DateTime.Now:yyyyMMddHHmmss}";
        }

        if (self is null || Path.GetFullPath(self).Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase)) {
            return;
        }

        // Copied beside it first and then swapped in by renaming, so a copy cut off halfway never leaves a broken
        // Ahziael: the old one stays until the new one is whole.
        var copy = target + ".new";
        File.Copy(self, copy, overwrite: true);
        try {
            File.Move(copy, target, overwrite: true);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(target) && !File.Exists(aside)) {
            // Ahziael is still running from it: Windows lets a running program be renamed, not replaced.
            File.Move(target, aside);
            File.Move(copy, target);
        }
    }

    // ---------------------------------------------------------------------
    // Downloads
    // ---------------------------------------------------------------------

    private async Task DownloadFileAsync(string url, string path) {
        SetupLog.Detail($"GET {url}");
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (!response.IsSuccessStatusCode) {
            throw new SetupException($"Could not download {url} ({(int) response.StatusCode} {response.ReasonPhrase}). Check your internet connection and try again.");
        }

        await using var source = await response.Content.ReadAsStreamAsync();
        await using var target = File.Create(path);
        await source.CopyToAsync(target);
    }

    private async Task<JsonElement> GetJsonAsync(string url) {
        SetupLog.Detail($"GET {url}");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode) {
            throw new SetupException($"GitHub answered {(int) response.StatusCode} {response.ReasonPhrase} for {url}. Check your internet connection and try again later.");
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return document.RootElement.Clone();
    }

    public void Dispose()
        => _http.Dispose();

}
