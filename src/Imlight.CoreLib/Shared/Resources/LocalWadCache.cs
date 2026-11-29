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
 * LOCAL WAD CACHE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages local caching and retrieval of game resource files (WAD files) 
 * using a LiteDB database, supporting file versioning and patch management.
 * 
 * USAGE EXAMPLE:
 * // Get a cached WAD file
 * Archive cachedWad = LocalWadCache.GetCachedWad("SomeResourceFile");
 * 
 * // Cache a new WAD file
 * LocalWadCache.CacheWad(fileName, wadArchive);
 * 
 * NOTE:
 * 
 * TODO:
 * - Implement functional CRC32 hash calculation
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 3/18/2025
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB;
using Imcodec.Wad;
using Imlight.Common;
using Imlight.CoreLib.Patch;

namespace Imlight.CoreLib.Shared.Resources;

internal class FileDefinition {

    public string Filename { get; set; }
    public uint Size { get; set; }
    public uint Crc { get; set; }

}

/// <summary>
/// The LocalWadCache is a local database that stores KIWAD files.
/// It is not recommended to source files from here. Instead, use <see cref="ResourceManager"/>,
/// which will automatically source files from the cache or the patch server, whichever is available.
/// </summary>
internal static class LocalWadCache {

    private static string s_path => ConfigurationManager.Settings["Patch Server.LocalWadCachePath"];
    private static bool s_hasInitialized;

    // LiteDB opens the cache file for itself alone, so two zones (or the quest guide and a recipe shop) reading at
    // the same time failed with "being used by another process" and the zone did not load (Niduus's log of
    // 2026-10-25). Every use of the file goes one at a time.
    private static readonly object s_fileLock = new();

    static LocalWadCache() => Initialize();

    /// <summary>
    /// Opens the cache file. The Bazaar bot (a second copy of the server) reads it too, and LiteDB lets one program in
    /// at a time, so the other waits its turn (up to a minute) instead of failing.
    /// </summary>
    private static LiteDatabase OpenDatabase() {
        for (var attempt = 0; ; attempt++) {
            try {
                return new LiteDatabase(s_path);
            }
            catch (Exception e) when ((e is IOException || e.InnerException is IOException) && attempt < 240) {
                if (attempt == 0) {
                    Logger.Debug("The local cache is in use by another program; waiting for it.");
                }

                System.Threading.Thread.Sleep(250);
            }
        }
    }

    public static void Initialize() {
        if (s_hasInitialized) {
            return;
        }
        s_hasInitialized = true;

        // Create the cache file if it doesn't exist.
        if (!File.Exists(s_path)) {
            File.Create(s_path).Dispose();
            Logger.Information("Created local cache file at {Path}", Logger.Args(s_path));
        }

        // If the patch server is available, we'll update the cache.
        if (PatchServer.EndpointReached) {
            Logger.Information("Begin updating local cache..");
            UpdateCache();
            Logger.Information("Local cache updated!");
        }
        else {
            Logger.Information("Local cache will not be updated because the patch server is not available.");
        }
    }

    internal static Archive GetCachedWad(string wadName) {
        wadName = SanitizeWadName(wadName);

        // The LiteDB stream is file IO and very slow, so the archive is read into memory, but only its list of files
        // and its data files: the models, pictures and sounds only the game draws stay in the cache file and are read
        // from there in the rare case they are asked for (SlimWadStream). Reading an area's archive whole kept 50 times
        // what the server uses, and Root.wad sat in a 512 MB buffer.
        SlimWadStream slim;
        lock (s_fileLock) {
            using var db = OpenDatabase();
            var fs = db.GetStorage<FileDefinition>();

            var file = fs.Find(f => f.Filename == wadName)
                .FirstOrDefault();

            if (file is null) {
                Logger.Warning("LocalCache does not contain a file definition for {FileName}!",
                    Logger.Args(wadName));

                return null;
            }

            using var liteDbStream = fs.OpenRead(file.Id);
            var id = file.Id;
            slim = SlimWadStream.Read(liteDbStream, liteDbStream.Length, (offset, count) => ReadPart(id, offset, count));
        }

        return ArchiveParser.Parse(slim);
    }

    /// <summary>Reads <paramref name="count"/> bytes at <paramref name="offset"/> of a cached file (a part of an
    /// archive the server did not keep in memory).</summary>
    private static byte[] ReadPart(FileDefinition fileId, long offset, int count) {
        lock (s_fileLock) {
            using var db = OpenDatabase();
            var fs = db.GetStorage<FileDefinition>();
            using var stream = fs.OpenRead(fileId);
            if (stream.CanSeek) {
                stream.Seek(offset, SeekOrigin.Begin);
            }
            else {
                var skip = new byte[81920];
                for (long at = 0; at < offset;) {
                    var read = stream.Read(skip, 0, (int) Math.Min(skip.Length, offset - at));
                    if (read <= 0) {
                        return null;
                    }

                    at += read;
                }
            }

            var data = new byte[count];
            stream.ReadExactly(data);

            return data;
        }
    }

    internal static List<FileDefinition> GetAllCachedFiles() {
        lock (s_fileLock) {
            using var db = OpenDatabase();
            var fs = db.GetStorage<FileDefinition>();

            var allFiles = fs.FindAll();

            return [.. allFiles.Select(file => file.Id)];
        }
    }

    internal static void CacheWad(string fileName, Archive wad) {
        lock (s_fileLock) {
            CacheWadUnlocked(fileName, wad);
        }
    }

    private static void CacheWadUnlocked(string fileName, Archive wad) {
        fileName = SanitizeWadName(fileName);
        using var db = OpenDatabase();
        var fs = db.GetStorage<FileDefinition>();

        // Search to see if this file exists. If it does, we'll warn the user
        // but we will overwrite the file regardless.
        var file = fs.Find(f => f.Filename == fileName)
            .FirstOrDefault();
        if (file is not null) {
            Logger.Warning("LocalCache already contains a file definition for {FileName}! " +
                        $"File will be overwritten.", Logger.Args(fileName));
        }

        // Create a new FileDefinition. Create a new byte array from the content stream.
        var wadCrc = GetWadCrc(wad);
        var def = new FileDefinition {
            Filename = fileName,
            Size = wad.Size(),
            Crc = wadCrc,
        };

        var contentStream = wad.GetData();
        try {
            fs.Upload(def, fileName, contentStream);
        }
        catch (LiteException ex) when (ex.ErrorCode == LiteException.INDEX_DUPLICATE_KEY) {
            // A server stopped while saving this file leaves its pieces behind without the file entry, and then
            // saving it again fails forever (and the file is downloaded again for everything read from it).
            // Clear the leftover pieces and save it again.
            var removed = db.GetCollection("_chunks")
                .DeleteMany(BsonExpression.Create("$._id.f = @0", db.Mapper.Serialize(typeof(FileDefinition), def)));
            Logger.Warning("LocalCache removed {Count} leftover pieces of {FileName} and is saving it again.",
                Logger.Args(removed, fileName));
            contentStream.Seek(0, SeekOrigin.Begin);
            fs.Upload(def, fileName, contentStream);
        }
    }

    internal static void DeleteWad(string fileName) {
        lock (s_fileLock) {
            DeleteWadUnlocked(fileName);
        }
    }

    private static void DeleteWadUnlocked(string fileName) {
        fileName = SanitizeWadName(fileName);
        using var db = OpenDatabase();
        var fs = db.GetStorage<FileDefinition>();

        var file = fs.Find(f => f.Filename == fileName)
            .FirstOrDefault();

        if (file is not null) {
            fs.Delete(file.Id);

            return;
        }

        Logger.Warning("LocalCache tried to delete a file {FileName} it did not contain!", Logger.Args(fileName));
    }

    private static void UpdateCache() {
        if (!PatchServer.EndpointReached) {
            Logger.Warning($"Tried to update the local cache while the patch server was not available.");

            return;
        }

        // To check for new files, Imlight will always download the LatestFileList from the patch server. It will
        // use the file sizes to determine which cached files are outdated.
        var latestFileList = PatchServerFascade.GetLatestFileList();

        // Iterate through every cached file and check to see if its size matches the latest.
        var cachedFiles = GetAllCachedFiles();
        foreach (var file in cachedFiles) {
            // Imlight's cache removes the '/' character to match zone transfer data. There's also a naming
            // inconsistency. The game client uses a path while Imlight does not.
            var internalFileName = SanitizeWadName(file.Filename);          // Filename for Imlight.
            var documentFileName = $"Data/GameData/{internalFileName}.wad"; // Filename for game client.

            // Search for this file in the LatestFileList.
            var latestFile = latestFileList.Files
                .Find(f => f.SourceFileName == documentFileName);
            if (latestFile is null) {
                Logger.Warning("Cached file {FileName} does not exist in the LatestFileList!",
                    Logger.Args(internalFileName));

                continue;
            }

            // If the file size matches, we don't need to update it.
            if (latestFile.Size == file.Size) {
                Logger.Verbose("Cached file {FileName} did not require update", 
                    Logger.Args(latestFile.SourceFileName));

                continue;
            }

            Logger.Debug("Cached file {FileName} needed update", Logger.Args(file.Filename));
            UpdateCachedFile(file);
        }
    }

    private static void UpdateCachedFile(FileDefinition file) {
        DeleteWad(file.Filename);

        if (!PatchServerFascade.DownloadWadFromPatchServer(file.Filename, out var stream)) {
            Logger.Error("Failed to update wad {WadName}.", Logger.Args(file.Filename));

            return;
        }

        // If we successfully downloaded it, we'll also cache it so we don't have to do that again.
        stream.Seek(0, SeekOrigin.Begin);
        var wad = ArchiveParser.Parse(stream);
        var betterWadName = SanitizeWadName(file.Filename);
        CacheWad(betterWadName, wad);
    }

    private static string SanitizeWadName(string originalName) {
        var betterWadName = originalName.Replace('/', '-');
        // Remove the `.wad` extension if one exists.
        if (originalName.EndsWith(".wad", StringComparison.OrdinalIgnoreCase)) {
            betterWadName = originalName[..^4];
        }
        // Scope down to the wad name.
        betterWadName = betterWadName.Split('/')[^1];

        return betterWadName;
    }

    private static uint GetWadCrc(Archive wad) {
        // todo: this is not working
        // TEST: Marleybone-MB_Station-MB_Station_Hub.wad has a CRC32 hash of 2084731962.
        //                                           The header CRC32 hash is 3169958109.
        /*
        var data = wad.GetData();
        var wadHeaderSize = (int) wad.HeaderSize;
        var segmentSize = data.Length - wadHeaderSize;

        var wadMeatSegment = new byte[segmentSize];
        Buffer.BlockCopy(data, wadHeaderSize, wadMeatSegment, 0, segmentSize);
        var crc = Crc32.GetHash(uint.MaxValue, wadMeatSegment) ^ uint.MaxValue;
        return crc;
        */
        return 0;
    }

}
