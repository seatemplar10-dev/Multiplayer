using System;
using System.Collections.Generic;
using System.Linq;

namespace Multiplayer.Common;

public sealed record ConfigJoinEvaluation(
    bool ConfigsMatch,
    List<ConfigFileDiff> FileDiffs,
    string? ConnectAnywayDisabledReason,
    bool HostSentNoMsfRecordWhenConfigsOff);

/// <summary>
/// Pure-BCL join config comparison &amp; "Connect anyway" block policy (Fold 5a, row 486, M5).
/// - ConfigsMatch stays fileDiffs.Count == 0 (when remoteHasConfigs) or MSF match (when !remoteHasConfigs &amp;&amp; blockOnMsfDiff).
/// - ConnectAnywayDisabledReason is set ONLY when the MSF file differs and blockOnMsfDiff is true (M5: blocking on
///   arbitrary non-MSF config diffs stays deferred out of Wave 1).
/// </summary>
public static class ConfigJoinPolicy
{
    public static ConfigJoinEvaluation Evaluate(
        bool remoteHasConfigs,
        IEnumerable<ConfigEntry>? remoteConfigs,
        IEnumerable<ConfigEntry>? localConfigs,
        ICollection<string>? ignoredModIds,
        bool msfLoadedLocally,
        string? localMsfContents,
        string? localMsfPath,
        bool blockOnMsfDiff)
    {
        var remoteList = remoteConfigs?.ToList() ?? new List<ConfigEntry>();

        if (remoteHasConfigs)
        {
            var fileDiffs = ConfigDiffEngine.DiffConfigSets(
                remoteList,
                localConfigs ?? Array.Empty<ConfigEntry>(),
                ignoredModIds);

            bool configsMatch = fileDiffs.Count == 0;
            string? disabledReason = null;

            if (blockOnMsfDiff)
            {
                var msfDiffs = fileDiffs
                    .Where(d => string.Equals(d.FileName, MsfPathPolicy.MsfSettingsFile, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (msfDiffs.Count > 0)
                    disabledReason = BuildMsfBlockMessage(msfDiffs, localMsfPath, remoteHasConfigs: true);
            }

            return new ConfigJoinEvaluation(
                ConfigsMatch: configsMatch,
                FileDiffs: fileDiffs,
                ConnectAnywayDisabledReason: disabledReason,
                HostSentNoMsfRecordWhenConfigsOff: false);
        }

        // Case B: host has "Sync configs" OFF.
        if (!blockOnMsfDiff)
        {
            return new ConfigJoinEvaluation(
                ConfigsMatch: true,
                FileDiffs: new List<ConfigFileDiff>(),
                ConnectAnywayDisabledReason: null,
                HostSentNoMsfRecordWhenConfigsOff: false);
        }

        var remoteMsf = remoteList.FirstOrDefault(c =>
            string.Equals(c.FileName, MsfPathPolicy.MsfSettingsFile, StringComparison.OrdinalIgnoreCase));

        // Older host without row 486 or host without MSF: nothing to compare against -> no false block.
        if (string.IsNullOrEmpty(remoteMsf.FileName))
        {
            return new ConfigJoinEvaluation(
                ConfigsMatch: true,
                FileDiffs: new List<ConfigFileDiff>(),
                ConnectAnywayDisabledReason: null,
                HostSentNoMsfRecordWhenConfigsOff: msfLoadedLocally);
        }

        string? hostMsf = string.IsNullOrEmpty(remoteMsf.Contents) ? null : remoteMsf.Contents;
        string? localMsf = string.IsNullOrEmpty(localMsfContents) ? null : localMsfContents;

        if (hostMsf == null && localMsf == null)
        {
            return new ConfigJoinEvaluation(
                ConfigsMatch: true,
                FileDiffs: new List<ConfigFileDiff>(),
                ConnectAnywayDisabledReason: null,
                HostSentNoMsfRecordWhenConfigsOff: false);
        }

        var offFileDiffs = new List<ConfigFileDiff>();
        if (hostMsf != null && localMsf == null)
        {
            offFileDiffs.Add(new ConfigFileDiff(
                remoteMsf.ModId,
                MsfPathPolicy.MsfSettingsFile,
                ConfigDiffKind.HostOnly,
                new List<ConfigKeyDiff>()));
        }
        else if (hostMsf == null && localMsf != null)
        {
            offFileDiffs.Add(new ConfigFileDiff(
                remoteMsf.ModId,
                MsfPathPolicy.MsfSettingsFile,
                ConfigDiffKind.LocalOnly,
                new List<ConfigKeyDiff>()));
        }
        else
        {
            var keyDiffs = ConfigDiffEngine.DiffConfig(
                remoteMsf.ModId,
                MsfPathPolicy.MsfSettingsFile,
                hostMsf,
                localMsf);
            if (keyDiffs.Count > 0)
            {
                offFileDiffs.Add(new ConfigFileDiff(
                    remoteMsf.ModId,
                    MsfPathPolicy.MsfSettingsFile,
                    ConfigDiffKind.Modified,
                    keyDiffs));
            }
        }

        if (offFileDiffs.Count == 0)
        {
            return new ConfigJoinEvaluation(
                ConfigsMatch: true,
                FileDiffs: offFileDiffs,
                ConnectAnywayDisabledReason: null,
                HostSentNoMsfRecordWhenConfigsOff: false);
        }

        return new ConfigJoinEvaluation(
            ConfigsMatch: false,
            FileDiffs: offFileDiffs,
            ConnectAnywayDisabledReason: BuildMsfBlockMessage(offFileDiffs, localMsfPath, remoteHasConfigs: false),
            HostSentNoMsfRecordWhenConfigsOff: false);
    }

    private static string BuildMsfBlockMessage(
        List<ConfigFileDiff> msfDiffs,
        string? localMsfPath,
        bool remoteHasConfigs)
    {
        static string Clip(string? v) =>
            v == null ? "<missing>" : (v.Length > 60 ? v.Substring(0, 60) + "..." : v);

        var summaryParts = new List<string>();
        foreach (var d in msfDiffs)
        {
            if (d.Status == ConfigDiffKind.HostOnly)
                summaryParts.Add("host has MSF settings file, this PC has none (all defaults)");
            else if (d.Status == ConfigDiffKind.LocalOnly)
                summaryParts.Add("host has no MSF settings file (all defaults), this PC has one");
            else
            {
                var keys = d.KeyDiffs
                    .Take(5)
                    .Select(k => $"{k.KeyPath} (host=\"{Clip(k.HostValue)}\", local=\"{Clip(k.LocalValue)}\")")
                    .ToList();
                summaryParts.Add(keys.Count > 0
                    ? $"differing keys: [{string.Join(", ", keys)}]"
                    : "contents differ");
            }
        }

        var pathSuffix = string.IsNullOrEmpty(localMsfPath) ? "" : $" ({localMsfPath})";
        var actionText = remoteHasConfigs
            ? "Use 'Fix and restart' with 'Apply configs' to take the host's settings."
            : "The host has 'Sync configs' off: the host must turn it on (then use 'Fix and restart' with 'Apply configs'), or both PCs must use the same file.";

        return $"Mod Settings Framework settings (Config/{MsfPathPolicy.MsfSettingsFile}.xml: ReGrowth, Vanilla Expanded options) differ from the host's: "
            + $"{string.Join("; ", summaryParts)}{pathSuffix}. "
            + $"They change the game simulation, so joining with them would desync. {actionText}";
    }
}
