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
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace Imlight.Setup;

/// <summary>
/// Before updating, fetches a newer ImlightSetup.exe from the releases of the repository it came from,
/// so fixes to setup itself reach existing installs.
/// </summary>
internal static class SelfUpdate {

    /// <summary>Where ImlightSetup.exe is released.</summary>
    internal const string RELEASE_REPOSITORY = "Niduus/Imlight";

    private const string ASSET = Edition.RELEASE_ASSET;

    internal static Version CurrentVersion { get; } = ParseVersion(typeof(SelfUpdate).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion) ?? new Version(0, 0, 0);

    /// <summary>
    /// The exact commit this release was built from (the part after '+' in its informational version), or null for a
    /// local build or an older release. The update builds the server from this commit, never from whatever the branch
    /// has by then: with releases coming out minutes apart, the branch often already held the next release's changes,
    /// so one update put two versions together.
    /// </summary>
    internal static string? SourceCommit { get; } = CommitOf(typeof(SelfUpdate).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string? CommitOf(string? informational) {
        var plus = informational?.IndexOf('+') ?? -1;
        if (plus < 0) {
            return null;
        }

        var commit = informational![(plus + 1)..].Trim();
        if (commit.Length > 40) {
            commit = commit[..40];
        }

        return commit.Length == 40 && commit.All(Uri.IsHexDigit) ? commit.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Returns true when a newer setup was started and this one should exit.
    /// </summary>
    internal static async Task<bool> TryRunNewerAsync(string[] args) {
        // 0.0.0 is a local build; never replace it.
        if (CurrentVersion == new Version(0, 0, 0) || !OperatingSystem.IsWindows()) {
            return false;
        }

        try {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ImlightSetup", CurrentVersion.ToString()));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var document = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{RELEASE_REPOSITORY}/releases/latest"));
            var release = document.RootElement;
            var version = ParseVersion(release.GetProperty("tag_name").GetString());
            var asset = release.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), ASSET, StringComparison.OrdinalIgnoreCase));
            if (version is null || version <= CurrentVersion || asset.ValueKind != JsonValueKind.Object) {
                return false;
            }

            Console.WriteLine($"Getting the newer Imlight Setup {version}..");
            var path = Path.Combine(Path.GetTempPath(), $"{Path.GetFileNameWithoutExtension(ASSET)}-{version}.exe");
            var bytes = await http.GetByteArrayAsync(asset.GetProperty("browser_download_url").GetString());
            if (!IsWholeDownload(bytes, asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var s) ? s : 0, null,
                    asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null)) {
                Console.WriteLine("The download was not whole or did not match its checksum, so this version carries on.");

                return false;
            }

            await File.WriteAllBytesAsync(path + ".part", bytes);
            File.Move(path + ".part", path, overwrite: true);
            var startInfo = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var arg in args) {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo);
            if (process is null) {
                return false;
            }

            // Stay open until the new setup finishes, so the window does not vanish.
            await process.WaitForExitAsync();

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or KeyNotFoundException or IOException or InvalidOperationException) {
            // Offline or GitHub is busy: this version can still do the update.
            return false;
        }
    }

    /// <summary>
    /// Downloads the newest release into a folder when it is newer than this one, checking its checksum. Older
    /// downloads in the folder are removed.
    /// </summary>
    /// <returns>The version and the downloaded program, or null when there is nothing newer or the download failed.</returns>
    internal static async Task<(Version Version, string Path)?> DownloadNewerAsync(string folder, IProgress<int>? percent = null) {
        if (CurrentVersion == new Version(0, 0, 0) || !OperatingSystem.IsWindows()) {
            return null;
        }

        try {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ImlightSetup", CurrentVersion.ToString()));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var document = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{RELEASE_REPOSITORY}/releases/latest"));
            var release = document.RootElement;
            var version = ParseVersion(release.GetProperty("tag_name").GetString());
            var asset = release.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), ASSET, StringComparison.OrdinalIgnoreCase));
            if (version is null || version <= CurrentVersion || asset.ValueKind != JsonValueKind.Object) {
                return null;
            }

            // A release whose file is still uploading is skipped until it is whole (GitHub lists it while it uploads).
            if (asset.TryGetProperty("state", out var state) && state.GetString() is { } uploadState
                && !uploadState.Equals("uploaded", StringComparison.OrdinalIgnoreCase)) {
                return null;
            }

            var expectedSize = asset.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytesSize) ? bytesSize : 0;

            // Read in pieces so the app can show how far along the download is.
            using var response = await http.GetAsync(asset.GetProperty("browser_download_url").GetString(), HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? expectedSize;
            using var buffer = new MemoryStream();
            await using (var stream = await response.Content.ReadAsStreamAsync()) {
                var chunk = new byte[81920];
                int read;
                var lastShown = -1;
                while ((read = await stream.ReadAsync(chunk)) > 0) {
                    buffer.Write(chunk, 0, read);
                    var shown = total > 0 ? (int) Math.Min(100, buffer.Length * 100 / total) : -1;
                    if (shown != lastShown) {
                        lastShown = shown;
                        percent?.Report(shown);
                    }
                }
            }

            var bytes = buffer.ToArray();
            if (!IsWholeDownload(bytes, expectedSize, response.Content.Headers.ContentLength,
                    asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null)) {
                return null;
            }

            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(ASSET)}-{version}.exe");
            foreach (var old in Directory.EnumerateFiles(folder, "*.exe")) {
                if (Path.GetFullPath(old).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                try {
                    File.Delete(old);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    // Still running from the last update; removed next time.
                }
            }

            // Written beside it first and then renamed, so a half-written program is never there to be run.
            var partial = path + ".part";
            await File.WriteAllBytesAsync(partial, bytes);
            File.Move(partial, path, overwrite: true);

            return (version, path);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or KeyNotFoundException or IOException or InvalidOperationException
                                       or UnauthorizedAccessException) {
            return null;
        }
    }

    /// <summary>
    /// The newest released version if it is newer than this one, else null (also when offline or on a local build).
    /// </summary>
    internal static async Task<Version?> NewerReleaseAsync() {
        if (CurrentVersion == new Version(0, 0, 0)) {
            return null;
        }

        try {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ImlightSetup", CurrentVersion.ToString()));
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var document = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{RELEASE_REPOSITORY}/releases/latest"));
            var release = document.RootElement;
            var version = ParseVersion(release.GetProperty("tag_name").GetString());
            var hasAsset = release.GetProperty("assets").EnumerateArray()
                .Any(a => string.Equals(a.GetProperty("name").GetString(), ASSET, StringComparison.OrdinalIgnoreCase));

            return version is not null && version > CurrentVersion && hasAsset ? version : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                                       or KeyNotFoundException or InvalidOperationException) {
            return null;
        }
    }

    /// <summary>
    /// Whether a download is the whole file: as long as GitHub and the server said, and matching its checksum when
    /// GitHub gives one. A download cut short (a release still uploading, a dropped connection) is never installed.
    /// </summary>
    internal static bool IsWholeDownload(byte[] bytes, long expectedSize, long? contentLength, string? digest) {
        if (bytes.Length == 0 || (expectedSize > 0 && bytes.Length != expectedSize) || (contentLength is > 0 && bytes.Length != contentLength)) {
            return false;
        }

        return digest is null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            || Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest["sha256:".Length..], StringComparison.OrdinalIgnoreCase);
    }

    internal static Version? ParseVersion(string? text) {
        if (string.IsNullOrWhiteSpace(text)) {
            return null;
        }

        text = text.Trim().TrimStart('v', 'V');
        var end = text.IndexOfAny(['-', '+']);
        if (end >= 0) {
            text = text[..end];
        }

        if (!Version.TryParse(text.Contains('.') ? text : text + ".0", out var version)) {
            return null;
        }

        return new Version(version.Major, version.Minor, Math.Max(0, version.Build));
    }

}
