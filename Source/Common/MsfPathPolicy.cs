using System;
using System.Collections.Generic;
using System.Linq;

namespace Multiplayer.Common;

/// <summary>
/// Pure-BCL ModSettingsFramework owner resolution and read/compare path selection (Fold 5a, rows 294 &amp; 449, M4).
/// Shared by Multiplayer.Client and pure-.NET NUnit tests.
/// </summary>
public static class MsfPathPolicy
{
    public const string MsfSettingsFile = "ModSettingsFrameworkMod_Settings";
    public const string FallbackOwnerModId = "ludeon.rimworld";

    /// <summary>
    /// Fixed deterministic owner priority (M4): ensures host and joiner agree on the MSF owner ModId
    /// regardless of whether VEF or ReGrowth loaded its copy of 0ModSettingsFramework.dll first.
    /// </summary>
    public static readonly string[] MsfOwnerPreference =
    {
        "oskarpotocki.vanillafactionsexpanded.core",
        "regrowth.botr.core",
    };

    /// <summary>
    /// Chooses the ModId under which MSF's ModSettingsFrameworkMod_Settings.xml is attached in JoinData.
    /// Order (M4): fixed MsfOwnerPreference (when active and not ignored) -> assemblyOwnerModId (when not ignored) -> "ludeon.rimworld".
    /// </summary>
    public static string ResolveOwnerModId(
        IEnumerable<string>? activeModIds,
        string? assemblyOwnerModId,
        ICollection<string>? ignoredModIds)
    {
        var ignored = ignoredModIds != null && ignoredModIds.Count > 0
            ? new HashSet<string>(ignoredModIds, StringComparer.OrdinalIgnoreCase)
            : null;

        var active = activeModIds != null
            ? new HashSet<string>(activeModIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.OrdinalIgnoreCase)
            : null;

        if (active != null)
        {
            for (int i = 0; i < MsfOwnerPreference.Length; i++)
            {
                var preferred = MsfOwnerPreference[i];
                if (active.Contains(preferred) && (ignored == null || !ignored.Contains(preferred)))
                    return preferred;
            }
        }

        if (!string.IsNullOrEmpty(assemblyOwnerModId)
            && (ignored == null || !ignored.Contains(assemblyOwnerModId)))
        {
            return assemblyOwnerModId;
        }

        return FallbackOwnerModId;
    }

    /// <summary>
    /// Resolves the path returned by ModSettingsFrameworkMod.GetSettingsFilename() when reading settings (rows 294/449).
    /// </summary>
    public static string ResolveReadPath(
        bool applicable,
        bool labOff294,
        string tempPath,
        string localPath)
    {
        if (labOff294 || !applicable)
            return localPath;
        return tempPath;
    }

    /// <summary>
    /// Resolves the honest path compared against the host (row 449):
    /// - If labOff294: localPath (old pre-294 behavior).
    /// - If !labOff449: uses the exact readPath observed during ReadModSettings; if ReadModSettings was never
    ///   observed yet MSF already loaded its settings (late hook), honestly reports localPath so an unread temp
    ///   file never causes a false match.
    /// - If labOff449: restores pre-449 behavior (applicable ? tempPath : localPath).
    /// </summary>
    public static string ResolveComparePath(
        bool applicable,
        bool readSeen,
        string? readPath,
        bool msfSettingsLoaded,
        bool labOff294,
        bool labOff449,
        string tempPath,
        string localPath)
    {
        if (labOff294)
            return localPath;

        if (!labOff449)
        {
            if (readSeen && !string.IsNullOrEmpty(readPath))
                return readPath!;
            if (!readSeen && msfSettingsLoaded)
                return localPath;
        }

        return applicable ? tempPath : localPath;
    }
}
