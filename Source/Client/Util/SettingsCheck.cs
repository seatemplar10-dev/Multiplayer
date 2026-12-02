using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using Multiplayer.Common;
using RimWorld;
using Verse;

namespace Multiplayer.Client.Util;

// FIXES row 512. Mod settings that differ between PCs (a mod settings window can rewrite Defs on one PC only), checked
// outside the join compare: after a mod settings window closes, and once after join. A PC first sends a 32-byte SHA-256
// digest of its sorted store hash list (SettingsStoreHash); only when a PC's digest mismatches does it request/send a
// gzipped chunked payload so every differing filename is logged and shown as one message. Never changes game state,
// never blocks the window. Gated by LabOff.Row(512) (true = old behaviour = off).
public static class SettingsCheck
{
    const int KindWindow = 0, KindJoin = 1, KindReply = 2;
    const int MaxChunks = 256;
    const long ResendCooldownMs = 10_000;

    static bool startLogged;
    static bool pendingJoin;
    static bool pendingReplyLines;
    static bool pendingSendLines;
    static int pendingSendKind = KindWindow;
    static int lastDigestKind = KindWindow;
    static int nextSendSeq;
    static byte[] lastSentLinesDigest;
    static long lastSentLinesAtMs;

    static readonly HashSet<string> pendingRequests = new();
    static readonly Dictionary<string, (int seq, List<byte[]> parts)> incomingChunks = new();

    static bool Enabled => !LabOff.Row(512) && Multiplayer.Client != null && !Multiplayer.arbiterInstance;

    static ICollection<string> IgnoredFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in LoadedModManager.RunningMods)
        {
            var id = mod.ModMetaData?.PackageIdNonUnique;
            if (id != null && SyncConfigs.ignoredConfigsModIds.Contains(id, StringComparer.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(mod.FolderName))
            {
                folders.Add(mod.FolderName);
                var sanitized = GenText.SanitizeFilename(mod.FolderName);
                if (!string.IsNullOrEmpty(sanitized))
                    folders.Add(sanitized);
            }
        }
        return folders;
    }

    static ICollection<string> ActiveFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in LoadedModManager.RunningMods)
        {
            var id = mod.ModMetaData?.PackageIdNonUnique;
            if (id != null && SyncConfigs.ignoredConfigsModIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(mod.FolderName))
            {
                folders.Add(mod.FolderName);
                var sanitized = GenText.SanitizeFilename(mod.FolderName);
                if (!string.IsNullOrEmpty(sanitized))
                    folders.Add(sanitized);
            }
        }
        return folders;
    }

    static IReadOnlyDictionary<string, string> ActiveFolderToModId()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in LoadedModManager.RunningMods)
        {
            var id = mod.ModMetaData?.PackageIdNonUnique;
            if (id != null && SyncConfigs.ignoredConfigsModIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                continue;
            if (!string.IsNullOrEmpty(mod.FolderName) && !string.IsNullOrEmpty(id))
            {
                map[mod.FolderName] = id;
                var sanitized = GenText.SanitizeFilename(mod.FolderName);
                if (!string.IsNullOrEmpty(sanitized))
                    map[sanitized] = id;
            }
        }
        return map;
    }

    static IReadOnlyDictionary<string, string> BuildApplicableOverlay()
    {
        var overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var modInstance in LoadedModManager.ModHandles)
        {
            var mod = modInstance?.Content;
            if (mod == null || string.IsNullOrEmpty(mod.FolderName))
                continue;

            var id = mod.ModMetaData?.PackageIdNonUnique ?? mod.PackageIdPlayerFacing;
            if (!string.IsNullOrEmpty(id) && SyncConfigs.ignoredConfigsModIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                continue;

            var instanceName = modInstance.GetType().Name;
            var actualPath = LoadedModManager.GetSettingsFilename(mod.FolderName, instanceName);

            // Skip only when settings were never materialized AND no overridden file exists (catches lazy GetSettings<T>()
            // while still dropping stale local Config/ files when modSettings != null and temp file is absent).
            if (modInstance.modSettings == null && !File.Exists(actualPath))
                continue;

            overlay["Config/" + GenText.SanitizeFilename($"Mod_{mod.FolderName}_{instanceName}.xml")] = actualPath;
        }

        // When HugsLib is not overridden it falls back to local HugsLib/ModSettings.xml, so omitting it keeps local.
        if (HugsLib_OverrideConfigsPatch.HugsLibConfigIsOverriden)
            overlay["HugsLib/ModSettings.xml"] = HugsLib_OverrideConfigsPatch.HugsLibConfigOverridePath;

        if (SyncConfigs.MsfLoaded)
            overlay["Config/" + GenText.SanitizeFilename(SyncConfigs.MsfSettingsFile + ".xml")] = Msf_OverrideConfigsPatch.CurrentPath();

        return overlay;
    }

    public static string[] LocalLines()
    {
        var ignored = IgnoredFolders();
        var active = ActiveFolders();
        var folderToModId = ActiveFolderToModId();
        if (!SyncConfigs.Applicable)
            return SettingsStoreHash.ComputeLines(GenFilePaths.SaveDataFolderPath, ignored, active, folderToModId);

        // FIXES row 594: hash the effective temp/overridden config paths when SyncConfigs.Applicable is active.
        return SettingsStoreHash.ComputeLines(GenFilePaths.SaveDataFolderPath, ignored, active, folderToModId, BuildApplicableOverlay());
    }

    // Once per process, at startup.
    public static void LogStart()
    {
        if (startLogged || LabOff.Row(512)) return;
        startLogged = true;
        try
        {
            var lines = LocalLines();
            var kinds = string.Join(", ", lines.GroupBy(l => SettingsStoreHash.Kind(l.Split('\t')[0]))
                .Select(g => g.Key + " " + g.Count()));
            Log.Message($"[Multiplayer] row 512: settings check on ({lines.Length} stores: {kinds})");
        }
        catch (Exception e)
        {
            Log.Error($"[Multiplayer] row 512: start log failed: {e}");
        }
    }

    // Called from the joiner's loading state once it is playing; the send waits for Update (no long event, not simulating).
    public static void OnJoined()
    {
        if (LabOff.Row(512)) return;
        pendingJoin = true;
        pendingReplyLines = false;
        pendingSendLines = false;
        pendingRequests.Clear();
        incomingChunks.Clear();
        lastSentLinesDigest = null;
        lastSentLinesAtMs = 0;
    }

    public static void OnSettingsWindowClosed()
    {
        if (!Enabled || TickPatch.Simulating) return;
        SendDigest(KindWindow);
    }

    // Per frame, from OnMainThread.Update (a synced call made while commands execute would only run locally).
    public static void Update()
    {
        if (!(pendingJoin || pendingReplyLines || pendingSendLines || pendingRequests.Count > 0)) return;
        if (!Enabled || TickPatch.Simulating || Multiplayer.session?.client?.State != ConnectionStateEnum.ClientPlaying
            || LongEventHandler.AnyEventNowOrWaiting || Find.CurrentMap == null || Multiplayer.ExecutingCmds)
            return;

        if (pendingJoin) { pendingJoin = false; SendDigest(KindJoin); }

        if (pendingRequests.Count > 0)
        {
            var targets = pendingRequests.ToArray();
            pendingRequests.Clear();
            foreach (var target in targets)
                RequestLinesSafe(target);
        }

        if (pendingReplyLines) { pendingReplyLines = false; SendLines(KindReply); }
        if (pendingSendLines) { pendingSendLines = false; SendLines(pendingSendKind); }
    }

    static void SendDigest(int kind)
    {
        try
        {
            var lines = LocalLines();
            lastDigestKind = kind;
            ReceiveDigest(Multiplayer.username, kind, lines.Length, SettingsStoreHash.ComputeDigest(lines));
        }
        catch (Exception e)
        {
            Log.Error($"[Multiplayer] row 512: send failed: {e}");
        }
    }

    static void RequestLinesSafe(string targetPlayer)
    {
        try
        {
            ReceiveLinesRequest(targetPlayer);
        }
        catch (Exception e)
        {
            Log.Error($"[Multiplayer] row 512: request failed: {e}");
        }
    }

    static void SendLines(int kind)
    {
        try
        {
            var lines = LocalLines();
            lastSentLinesDigest = SettingsStoreHash.ComputeDigest(lines);
            lastSentLinesAtMs = Utils.MillisNow;

            var compressed = SettingsStoreHash.PackGzip(lines);
            var chunks = SettingsStoreHash.SplitChunks(compressed);
            var seq = ++nextSendSeq;
            for (int i = 0; i < chunks.Count; i++)
                ReceiveLinesChunk(Multiplayer.username, kind, seq, i, chunks.Count, chunks[i]);
        }
        catch (Exception e)
        {
            Log.Error($"[Multiplayer] row 512: send lines failed: {e}");
        }
    }

    // Runs on every PC, the sender included (the sender skips itself).
    [SyncMethod]
    static void ReceiveDigest(string player, int kind, int storeCount, byte[] digest)
    {
        try
        {
            if (!Enabled || TickPatch.Simulating || player == Multiplayer.username) return;

            var localLines = LocalLines();
            var localDigest = SettingsStoreHash.ComputeDigest(localLines);
            if (localLines.Length == storeCount && SettingsStoreHash.DigestsEqual(digest, localDigest))
                return;

            pendingRequests.Add(player);

            // the host answers a joiner's mismatch with its own list, so the compare runs in both directions
            if (kind == KindJoin && Multiplayer.LocalServer != null) pendingReplyLines = true;
        }
        catch (Exception e)
        {
            Log.Error($"[Multiplayer] row 512: compare failed: {e}");
        }
    }

    [SyncMethod]
    static void ReceiveLinesRequest(string targetPlayer)
    {
        try
        {
            if (!Enabled || TickPatch.Simulating || targetPlayer != Multiplayer.username) return;
            if (pendingSendLines) return;

            var localDigest = SettingsStoreHash.ComputeDigest(LocalLines());
            if (lastSentLinesDigest != null
                && SettingsStoreHash.DigestsEqual(lastSentLinesDigest, localDigest)
                && Utils.MillisNow - lastSentLinesAtMs < ResendCooldownMs)
                return;

            pendingSendKind = lastDigestKind;
            pendingSendLines = true;
        }
        catch (Exception e)
        {
            Log.Error($"[Multiplayer] row 512: lines request failed: {e}");
        }
    }

    [SyncMethod]
    static void ReceiveLinesChunk(string player, int kind, int seq, int index, int count, byte[] chunk)
    {
        try
        {
            if (!Enabled || TickPatch.Simulating || player == Multiplayer.username) return;
            if (chunk == null || count < 1 || count > MaxChunks || index < 0 || index >= count)
            {
                incomingChunks.Remove(player);
                return;
            }

            if (index == 0)
                incomingChunks[player] = (seq, new List<byte[]>(count));

            if (!incomingChunks.TryGetValue(player, out var entry) || entry.seq != seq || entry.parts.Count != index)
            {
                incomingChunks.Remove(player);
                return;
            }

            entry.parts.Add(chunk);
            if (entry.parts.Count < count) return;

            incomingChunks.Remove(player);
            var theirs = SettingsStoreHash.UnpackGzip(SettingsStoreHash.CombineChunks(entry.parts));
            CompareAndNotify(player, theirs);
        }
        catch (Exception e)
        {
            incomingChunks.Remove(player);
            Log.Error($"[Multiplayer] row 512: compare failed: {e}");
        }
    }

    static void CompareAndNotify(string player, string[] theirs)
    {
        var differ = SettingsStoreHash.Diff(LocalLines(), theirs);
        if (differ.Count > 0)
        {
            var files = string.Join(", ", differ);
            Log.Message($"[Multiplayer] row 512: mod settings differ from {player}: {files}");
            Messages.Message($"Mod settings differ from {player}'s ({differ.Count} file(s), see the log). Defs may now differ between the PCs.",
                MessageTypeDefOf.RejectInput, false);
        }
    }
}
