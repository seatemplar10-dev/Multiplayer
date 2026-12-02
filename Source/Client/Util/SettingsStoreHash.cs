using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Multiplayer.Common;

namespace Multiplayer.Client.Util;

// FIXES row 512. Pure part of the settings check (System only, so Tests link this file): one line per settings store file,
// "<path relative to the save data folder, with />\t<sha256 hex>", sorted by path. Stores:
//   Config/Mod_*.xml                          (Mod classes with ModSettings; the game's own settings files)
//   HugsLib/ModSettings.xml                   (HugsLib handles)
//   Config/ModSettingsFramework*.xml          (MSF: one file for all its mods)
//   OwnFileStores                             (mods that keep settings in their own file; checker A lists them as unverified, so only MSF so far)
// Files of mods Multiplayer ignores (SyncConfigs.ignoredConfigsModIds) are skipped: ignoredFolders holds those mods' FOLDER names,
// because Mod_<folder>_<Class>.xml is named by the mod folder (LoadedModManager.GetSettingsFilename).
public static class SettingsStoreHash
{
    public const string ErrorHash = "ERROR";
    public const string HugsLibModId = "unlimitedhugs.hugslib";
    public static readonly string[] OwnFileStores = [];   // extra relative paths (stage 2: fill from checker A once the files are verified)

    public static bool IsIgnored(string fileName, ICollection<string> ignoredFolders)
    {
        if (ignoredFolders == null || !fileName.StartsWith("Mod_", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var f in ignoredFolders)
            if (!string.IsNullOrEmpty(f) && fileName.StartsWith("Mod_" + f + "_", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    public static bool IsActive(string fileName, ICollection<string> activeFolders)
    {
        if (activeFolders == null || !fileName.StartsWith("Mod_", StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var f in activeFolders)
            if (!string.IsNullOrEmpty(f) && fileName.StartsWith("Mod_" + f + "_", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    // Relative store paths that exist under root, sorted ordinal.
    public static List<string> ListStoreFiles(string root, ICollection<string> ignoredFolders) =>
        ListStoreFiles(root, ignoredFolders, null!);

    public static List<string> ListStoreFiles(string root, ICollection<string> ignoredFolders, ICollection<string> activeFolders)
    {
        var list = new List<string>();
        var config = Path.Combine(root, "Config");
        if (Directory.Exists(config))
        {
            foreach (var path in Directory.GetFiles(config, "*.xml", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith("Mod_", StringComparison.OrdinalIgnoreCase)
                    && !IsIgnored(name, ignoredFolders)
                    && IsActive(name, activeFolders))
                    list.Add("Config/" + name);
                else if (name.StartsWith("ModSettingsFramework", StringComparison.OrdinalIgnoreCase))
                    list.Add("Config/" + name);
            }
        }

        var hugs = Path.Combine(root, "HugsLib", "ModSettings.xml");
        if (File.Exists(hugs)) list.Add("HugsLib/ModSettings.xml");

        foreach (var rel in OwnFileStores)
            if (File.Exists(Path.Combine(root, rel))) list.Add(rel);

        return list.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    public static string ResolveModId(string path) =>
        ResolveModId(path, null!);

    public static string ResolveModId(string path, IReadOnlyDictionary<string, string> folderToModId)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        var normalized = path.Replace('\\', '/');
        if (normalized.Equals("HugsLib/ModSettings.xml", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/HugsLib/ModSettings.xml", StringComparison.OrdinalIgnoreCase))
            return HugsLibModId;

        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName))
            return string.Empty;

        if (fileName.StartsWith("Mod_", StringComparison.OrdinalIgnoreCase))
        {
            if (folderToModId != null)
            {
                string bestModId = string.Empty;
                int bestLen = -1;
                foreach (var kv in folderToModId)
                {
                    if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value))
                        continue;
                    if (kv.Key.Length > bestLen
                        && fileName.StartsWith("Mod_" + kv.Key + "_", StringComparison.OrdinalIgnoreCase))
                    {
                        bestLen = kv.Key.Length;
                        bestModId = kv.Value;
                    }
                }
                if (bestLen >= 0)
                    return bestModId;
            }

            var stem = Path.GetFileNameWithoutExtension(fileName).Substring(4);
            var sep = stem.LastIndexOf('_');
            if (sep > 0)
                return stem.Substring(0, sep);
            if (stem.Length > 0)
                return stem;
        }

        return Path.GetFileNameWithoutExtension(fileName);
    }

    public static string[] ComputeLines(string root, ICollection<string> ignoredFolders) =>
        ComputeLines(root, ignoredFolders, null!, null!);

    public static string[] ComputeLines(string root, ICollection<string> ignoredFolders, ICollection<string> activeFolders) =>
        ComputeLines(root, ignoredFolders, activeFolders, null!);

    public static string[] ComputeLines(
        string root,
        ICollection<string> ignoredFolders,
        ICollection<string> activeFolders,
        IReadOnlyDictionary<string, string> folderToModId)
    {
        var lines = new List<string>();
        foreach (var rel in ListStoreFiles(root, ignoredFolders, activeFolders))
            lines.Add(rel + "\t" + HashFile(Path.Combine(root, rel), ResolveModId(rel, folderToModId)));
        return lines.ToArray();
    }

    // FIXES row 594: forward config overlay for sessions with SyncConfigs.Applicable (temp host configs).
    // Keys are canonical relative store paths; missing/empty actualPath drops the line without falling back to local Config/.
    public static string[] ComputeLines(
        string root,
        ICollection<string> ignoredFolders,
        ICollection<string> activeFolders,
        IReadOnlyDictionary<string, string> folderToModId,
        IReadOnlyDictionary<string, string> overlay)
    {
        if (overlay == null || overlay.Count == 0)
            return ComputeLines(root, ignoredFolders, activeFolders, folderToModId);

        // Case-insensitive lookup for Windows NTFS local scan matching; preserves canonical key casing for overlay-only entries.
        var overlayLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in overlay)
        {
            if (!string.IsNullOrEmpty(kv.Key))
                overlayLookup[kv.Key] = kv.Value;
        }

        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var rel in ListStoreFiles(root, ignoredFolders, activeFolders))
        {
            if (overlayLookup.TryGetValue(rel, out var actualPath))
            {
                consumed.Add(rel);
                if (!string.IsNullOrEmpty(actualPath) && File.Exists(actualPath))
                    entries[rel] = HashFile(actualPath, ResolveModId(rel, folderToModId));
            }
            else
            {
                entries[rel] = HashFile(Path.Combine(root, rel), ResolveModId(rel, folderToModId));
            }
        }

        foreach (var kv in overlayLookup)
        {
            if (consumed.Contains(kv.Key))
                continue;
            if (!string.IsNullOrEmpty(kv.Value) && File.Exists(kv.Value))
                entries[kv.Key] = HashFile(kv.Value, ResolveModId(kv.Key, folderToModId));
        }

        return entries
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + "\t" + kv.Value)
            .ToArray();
    }

    public static string HashFile(string path) =>
        HashFile(path, ResolveModId(path));

    public static string HashFile(string path, string modId)
    {
        try
        {
            byte[] rawBytes;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                rawBytes = ms.ToArray();
            }

            byte[] toHash = rawBytes;
            if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                string rawText;
                using (var reader = new StreamReader(new MemoryStream(rawBytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    rawText = reader.ReadToEnd();

                var effectiveModId = string.IsNullOrEmpty(modId) ? ResolveModId(path) : modId;
                var canonical = ConfigDiffEngine.TryCanonicalize(effectiveModId, Path.GetFileName(path), rawText);
                if (canonical != null)
                    toHash = Encoding.UTF8.GetBytes(canonical);
            }

            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(toHash)).ToLowerInvariant();
        }
        catch (Exception)
        {
            return ErrorHash;
        }
    }

    // Paths whose hash differs, or that only one list has (a missing file), sorted.
    public static List<string> Diff(IEnumerable<string> mine, IEnumerable<string> theirs)
    {
        var a = ToMap(mine);
        var b = ToMap(theirs);
        var differ = new List<string>();
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out var other) || other != kv.Value) differ.Add(kv.Key);
        foreach (var kv in b)
            if (!a.ContainsKey(kv.Key)) differ.Add(kv.Key);
        return differ.OrderBy(s => s, StringComparer.Ordinal).ToList();
    }

    static Dictionary<string, string> ToMap(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (lines == null) return map;
        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line)) continue;
            var tab = line.IndexOf('\t');
            if (tab < 0) map[line] = ""; else map[line.Substring(0, tab)] = line.Substring(tab + 1);
        }
        return map;
    }

    public const int ChunkSize = 32768;

    public static string Pack(string[] lines) => string.Join("\n", lines);
    public static string[] Unpack(string payload) =>
        string.IsNullOrEmpty(payload) ? [] : payload.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Computes the 32-byte SHA-256 digest of the sorted settings lines.
    /// </summary>
    public static byte[] ComputeDigest(string[] lines)
    {
        var sorted = lines == null || lines.Length == 0
            ? []
            : lines.OrderBy(s => s, StringComparer.Ordinal).ToArray();
        using var sha = SHA256.Create();
        return sha.ComputeHash(Encoding.UTF8.GetBytes(Pack(sorted)));
    }

    public static bool DigestsEqual(byte[] a, byte[] b) =>
        a != null && b != null && a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);

    /// <summary>
    /// Compresses packed settings lines with GZip for mismatch diagnostics.
    /// </summary>
    public static byte[] PackGzip(string[] lines)
    {
        var raw = Encoding.UTF8.GetBytes(Pack(lines ?? []));
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(raw, 0, raw.Length);
        return output.ToArray();
    }

    public static string[] UnpackGzip(byte[] compressed)
    {
        if (compressed == null || compressed.Length == 0) return [];
        using var input = new MemoryStream(compressed);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return Unpack(Encoding.UTF8.GetString(output.ToArray()));
    }

    public static List<byte[]> SplitChunks(byte[] data, int chunkSize = ChunkSize)
    {
        if (data == null || data.Length == 0)
            return [[]];

        var count = (data.Length + chunkSize - 1) / chunkSize;
        var chunks = new List<byte[]>(count);
        for (int i = 0; i < count; i++)
        {
            int start = i * chunkSize;
            int len = Math.Min(chunkSize, data.Length - start);
            var chunk = new byte[len];
            Buffer.BlockCopy(data, start, chunk, 0, len);
            chunks.Add(chunk);
        }
        return chunks;
    }

    public static byte[] CombineChunks(IReadOnlyList<byte[]> chunks)
    {
        int total = 0;
        for (int i = 0; i < chunks.Count; i++)
            total += chunks[i].Length;

        var combined = new byte[total];
        int offset = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            var part = chunks[i];
            Buffer.BlockCopy(part, 0, combined, offset, part.Length);
            offset += part.Length;
        }
        return combined;
    }

    // "Config/Mod_*.xml", "HugsLib", "MSF", "own" for the report
    public static string Kind(string rel) =>
        rel.StartsWith("HugsLib/", StringComparison.Ordinal) ? "HugsLib"
        : rel.StartsWith("Config/Mod_", StringComparison.OrdinalIgnoreCase) ? "Mod_*.xml"
        : rel.StartsWith("Config/ModSettingsFramework", StringComparison.OrdinalIgnoreCase) ? "MSF"
        : "own";
}
