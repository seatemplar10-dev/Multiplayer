using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using Steamworks;
using Verse;

namespace Multiplayer.Client
{

    public static class JoinData
    {
        public static List<ModMetaData> activeModsSnapshot;
        public static ModFileDict modFilesSnapshot;
        private static bool warnedHostSentNoMsf;

        public static List<ClientInitDataPacket.ModData> WriteServerData(bool writeConfigs)
        {
            var configs = writeConfigs ? SyncConfigs.GetSyncableConfigContents(
                activeModsSnapshot.Select(m => m.PackageIdNonUnique).ToList()
            ) : new List<ModConfig>();

            // Fold 5a (row 486, M4/M5): even when host has "Sync configs" OFF, attach one MSF record
            // ("" sentinel when absent) so joiners can still detect and refuse sim-splitting MSF mismatches.
            if (!writeConfigs && !LabOff.Row(486) && SyncConfigs.MsfLoaded)
            {
                var msfOwner = SyncConfigs.ResolveMsfOwnerModId();
                var matchedOwner = string.IsNullOrEmpty(msfOwner)
                    ? null
                    : activeModsSnapshot
                        .Select(m => m.PackageIdNonUnique)
                        .FirstOrDefault(id => id.EqualsIgnoreCase(msfOwner));
                if (matchedOwner != null)
                    configs.Add(new ModConfig(matchedOwner, SyncConfigs.MsfSettingsFile, SyncConfigs.GetLocalMsfText() ?? ""));
            }
            return activeModsSnapshot.Select(meta =>
            {
                var files = modFilesSnapshot
                    .Where(kv => kv.Key == meta.PackageIdNonUnique)
                    .SelectMany(modIdToFilesPair => modIdToFilesPair.Value)
                    .Select(pathToFilePair => new ClientInitDataPacket.ModFile
                    {
                        path = pathToFilePair.Value.relPath,
                        hash = pathToFilePair.Value.hash,
                    })
                    .ToList();

                // All of the mod's configs, not the first: the joiner compares the full set (CompareToLocal)
                var modConfigs = configs
                    .Where(localConfig => localConfig.ModId == meta.PackageIdNonUnique)
                    .Select(localConfig => new ClientInitDataPacket.ModConfig
                    {
                        fileName = localConfig.FileName,
                        contents = localConfig.Contents,
                    })
                    .ToList();
                var source = meta.Source switch
                {
                    ContentSource.Undefined => ClientInitDataPacket.ModSource.Undefined,
                    ContentSource.OfficialModsFolder => ClientInitDataPacket.ModSource.OfficialModsFolder,
                    ContentSource.ModsFolder => ClientInitDataPacket.ModSource.ModsFolder,
                    ContentSource.SteamWorkshop => ClientInitDataPacket.ModSource.SteamWorkshop,
                    _ => throw new ArgumentOutOfRangeException()
                };

                return new ClientInitDataPacket.ModData
                {
                    packageIdNonUnique = meta.PackageIdNonUnique,
                    name = meta.Name,
                    publishedFileId = (ulong)meta.GetPublishedFileId(),
                    source = source,
                    files = files,
                    configs = modConfigs
                };
            }).ToList();
        }

        public static ModMetaData GetInstalledMod(string id)
        {
            if (ModsConfig.IsActive(id + ModMetaData.SteamModPostfix))
                id += ModMetaData.SteamModPostfix;

            return ModLister.GetModWithIdentifier(id);
        }

        private static IEnumerable<ConfigEntry> ToConfigEntries(IEnumerable<ModConfig> configs) =>
            configs.Select(c => new ConfigEntry(c.ModId, c.FileName, c.Contents));

        public static ConfigJoinEvaluation EvaluateConfigDiffs(RemoteData remote)
        {
            bool msfLoaded = SyncConfigs.MsfLoaded;
            var localConfigs = remote.hasConfigs
                ? ToConfigEntries(SyncConfigs.GetSyncableConfigContents(remote.RemoteModIds.ToList()))
                : Array.Empty<ConfigEntry>();

            var eval = ConfigJoinPolicy.Evaluate(
                remoteHasConfigs: remote.hasConfigs,
                remoteConfigs: ToConfigEntries(remote.remoteModConfigs),
                localConfigs: localConfigs,
                ignoredModIds: SyncConfigs.ignoredConfigsModIds,
                msfLoadedLocally: msfLoaded,
                localMsfContents: msfLoaded ? SyncConfigs.GetLocalMsfText() : null,
                localMsfPath: msfLoaded ? Msf_OverrideConfigsPatch.CurrentPath() : null,
                blockOnMsfDiff: !LabOff.Row(486));

            if (eval.HostSentNoMsfRecordWhenConfigsOff && !warnedHostSentNoMsf)
            {
                warnedHostSentNoMsf = true;
                Log.Warning("[Multiplayer] row 486: the host sent no MSF settings (config sync off, older host): MSF settings NOT checked for this join");
            }

            return eval;
        }

        public static string GetBlockingConfigDiffReason(RemoteData remote) =>
            EvaluateConfigDiffs(remote).ConnectAnywayDisabledReason;

        public static bool CompareToLocal(RemoteData remote)
        {
            return
                remote.remoteRwVersion == VersionControl.CurrentVersionString &&
                remote.CompareMods(activeModsSnapshot) == ModListDiff.None &&
                remote.remoteFiles.DictsEqual(modFilesSnapshot) &&
                EvaluateConfigDiffs(remote).ConfigsMatch;
        }

        // The parts of CompareToLocal that fail, for the log
        internal static string DescribeDifferences(RemoteData remote)
        {
            var parts = new List<string>();

            if (remote.remoteRwVersion != VersionControl.CurrentVersionString)
                parts.Add($"RimWorld version {remote.remoteRwVersion} vs local {VersionControl.CurrentVersionString}");

            var modDiff = remote.CompareMods(activeModsSnapshot);
            if (modDiff != ModListDiff.None)
                parts.Add($"mod list: {modDiff}");

            if (!remote.remoteFiles.DictsEqual(modFilesSnapshot))
                parts.Add("mod files differ");

            var configEval = EvaluateConfigDiffs(remote);
            var fileDiffs = configEval.FileDiffs;
            if (fileDiffs.Count > 0)
            {
                static string TrimVal(string v) => v == null ? "<missing>" : (v.Length > 60 ? v.Substring(0, 60) + "..." : v);
                var filesSummary = fileDiffs.Take(10).Join(d => $"{d.ModId}/{d.FileName} ({d.Status})", ", ");
                var topKeys = fileDiffs
                    .SelectMany(f => f.KeyDiffs.Select(k => $"{f.ModId}/{f.FileName}::{k.KeyPath} (host=\"{TrimVal(k.HostValue)}\", local=\"{TrimVal(k.LocalValue)}\")"))
                    .Take(5)
                    .ToList();
                var keysPart = topKeys.Count > 0 ? $"; top keys: [{string.Join(", ", topKeys)}]" : "";
                parts.Add($"configs: {fileDiffs.Count} file(s) differ [{filesSummary}]{keysPart}");
            }

            return parts.Count == 0 ? "no difference found" : string.Join("; ", parts);
        }

        internal static void TakeModDataSnapshot()
        {
            activeModsSnapshot = ModsConfig.ActiveModsInLoadOrder.ToList();
            modFilesSnapshot = GetModFiles(activeModsSnapshot.Select(m => m.PackageIdNonUnique));
        }

        internal static ModFileDict GetModFiles(IEnumerable<string> modIds)
        {
            var fileDict = new ModFileDict();

            foreach (var modId in modIds)
            {
                var mod = GetInstalledMod(modId);
                if (mod == null || !mod.RootDir.Exists) continue;

                var contentPack = MultiplayerData.DummyContentPack(mod);

                foreach (var asm in MultiplayerData.GetModAssemblies(contentPack))
                {
                    var relPath = asm.FullName.RemovePrefix(contentPack.RootDir).NormalizePath();
                    fileDict.Add(modId, new ModFile(asm.FullName, relPath, asm.CRC32()));
                }

                foreach (var xmlFile in GetModDefsAndPatches(contentPack))
                {
                    var relPath = xmlFile.FullName.RemovePrefix(contentPack.RootDir).NormalizePath();
                    fileDict.Add(modId, new ModFile(xmlFile.FullName, relPath, xmlFile.CRC32()));
                }
            }

            return fileDict;
        }

        public static IEnumerable<FileInfo> GetModDefsAndPatches(ModContentPack mod)
        {
            foreach (var f in ModContentPack.GetAllFilesForModPreserveOrder(mod, "Defs/", f => f.ToLower() == ".xml"))
                yield return f.Item2;

            foreach (var f in ModContentPack.GetAllFilesForModPreserveOrder(mod, "Patches/", f => f.ToLower() == ".xml"))
                yield return f.Item2;
        }

        private static Dictionary<string, bool> modInstalled = new();

        public static bool IsModInstalledCached(string packageId)
        {
            if (modInstalled.TryGetValue(packageId, out var result))
                return result;

            return modInstalled[packageId] =
                GetInstalledMod(packageId) is { } m && (!m.OnSteamWorkshop || SteamModInstalled(m));
        }

        public static void ClearInstalledCache()
        {
            modInstalled.Clear();
        }

        private static bool SteamModInstalled(ModMetaData mod) =>
            ((EItemState)SteamUGC.GetItemState(mod.GetPublishedFileId()))
            .HasFlag(EItemState.k_EItemStateInstalled | EItemState.k_EItemStateSubscribed);
    }

    public class RemoteData
    {
        public string remoteRwVersion;
        public string remoteMpVersion;

        public List<ModInfo> remoteMods = new();
        public ModFileDict remoteFiles = new();
        public List<ModConfig> remoteModConfigs = new();
        public bool hasConfigs;

        public IEnumerable<string> RemoteModIds => remoteMods.Select(m => m.packageId);

        public ModListDiff CompareMods(List<ModMetaData> localMods)
        {
            var mods1 = remoteMods.Select(m => (m.packageId, m.source));
            var mods2 = localMods.Select(m => (m.PackageIdNonUnique, m.Source));

            if (!mods1.EqualAsSets(mods2))
                return ModListDiff.NoMatchAsSets;

            if (!RemoteModIds.SequenceEqual(localMods.Select(m => m.PackageIdNonUnique)))
                return ModListDiff.WrongOrder;

            return ModListDiff.None;
        }

        public static RemoteData FromNet(ServerJoinDataPacket packet)
        {
            var remoteInfo = new RemoteData
            {
                remoteRwVersion = packet.rwVersion,
                remoteMpVersion = packet.mpVersion,
                hasConfigs = packet.configsIncluded,
            };

            foreach (var mod in packet.ServerInitData)
            {
                var modInfo = new ModInfo
                {
                    packageId = mod.packageIdNonUnique, name = mod.name, steamId = mod.publishedFileId,
                    source = mod.source switch
                    {
                        ClientInitDataPacket.ModSource.Undefined => ContentSource.Undefined,
                        ClientInitDataPacket.ModSource.OfficialModsFolder => ContentSource.OfficialModsFolder,
                        ClientInitDataPacket.ModSource.ModsFolder => ContentSource.ModsFolder,
                        ClientInitDataPacket.ModSource.SteamWorkshop => ContentSource.SteamWorkshop,
                        _ => throw new ArgumentOutOfRangeException()
                    }
                };
                remoteInfo.remoteMods.Add(modInfo);

                var modMeta = JoinData.GetInstalledMod(modInfo.packageId);
                foreach (var modFile in mod.files)
                {
                    var absPath = modMeta == null ? null : Path.Combine(modMeta.RootDir.FullName, modFile.path);
                    remoteInfo.remoteFiles.Add(modInfo.packageId, new ModFile(absPath, modFile.path, modFile.hash));
                }

                if (mod.configs != null)
                    foreach (var modConfig in mod.configs)
                        remoteInfo.remoteModConfigs.Add(
                            new ModConfig(modInfo.packageId, modConfig.fileName, modConfig.contents));
            }

            return remoteInfo;
        }
    }

    public enum ModListDiff
    {
        None, NoMatchAsSets, WrongOrder
    }

    public record ModConfig(string ModId, string FileName, string Contents);

    public class ModFileDict : IEnumerable<KeyValuePair<string, Dictionary<string, ModFile>>>
    {
        // Mod id => (path => file)
        private Dictionary<string, Dictionary<string, ModFile>> files = new();

        public void Add(string mod, ModFile file){
            files.GetOrAddNew(mod)[file.relPath] = file;
        }

        public ModFile? GetOrDefault(string mod, string relPath){
            if (files.TryGetValue(mod, out var modFiles) && modFiles.TryGetValue(relPath, out var file))
                return file;
            return null;
        }

        public bool DictsEqual(ModFileDict other)
        {
            return files.Keys.EqualAsSets(other.files.Keys) &&
                   files.All(kv => kv.Value.Values.EqualAsSets(other.files[kv.Key].Values));
        }

        public IEnumerator<KeyValuePair<string, Dictionary<string, ModFile>>> GetEnumerator()
        {
            return files.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return files.GetEnumerator();
        }

        public ModFileDict CopyWithMods(IEnumerable<string> modIds)
        {
            var dict = new ModFileDict();

            foreach (var modId in modIds)
                if (files.TryGetValue(modId, out var ofMod))
                    dict.files[modId] = ofMod;

            return dict;
        }
    }

    public struct ModInfo
    {
        public string packageId; // Mod package id, lower case, no _steam suffix
        public string name;
        public ulong steamId; // Zero means invalid
        public ContentSource source;

        public bool Installed => JoinData.IsModInstalledCached(packageId);

        public bool CanSubscribe => steamId != 0;
    }

    public struct ModFile(string absPath, string relPath, int hash)
    {
        public string absPath = absPath?.NormalizePath(); // Can be null on the remote side
        public string relPath = relPath.NormalizePath();
        public int hash = hash;

        public bool Equals(ModFile other) =>
            relPath == other.relPath && hash == other.hash;

        public override bool Equals(object obj) =>
            obj is ModFile other && Equals(other);

        public override int GetHashCode() =>
            Gen.HashCombineInt(relPath.GetHashCode(), hash);
    }

    [HarmonyPatch(typeof(ModLister), nameof(ModLister.RebuildModList))]
    static class ClearCacheRebuildModList
    {
        static void Prefix()
        {
            JoinData.ClearInstalledCache();
        }
    }
}
