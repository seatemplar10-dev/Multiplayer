using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.Client.Patches;
using Multiplayer.Common;
using Verse;

namespace Multiplayer.Client.Util;

/// Responsible for saving a server's config files and retrieving them later.
public static class SyncConfigs
{
    internal static readonly string TempConfigsPath = GenFilePaths.FolderUnderSaveData("MultiplayerTempConfigs");
    internal const string RestartConfigsVariable = "MultiplayerRestartConfigs";

    public static bool Applicable { private set; get; }

    // The env variable will get inherited by the child process started in GenCommandLine.Restart
    public static void MarkApplicableForChildProcess() =>
        Environment.SetEnvironmentVariable(RestartConfigsVariable, "true");

    public static void Init()
    {
        Applicable = Environment.GetEnvironmentVariable(RestartConfigsVariable) is "true";
        Environment.SetEnvironmentVariable(RestartConfigsVariable, "");
    }

    public static void SaveConfigs(List<ModConfig> configs)
    {
        var tempDir = new DirectoryInfo(TempConfigsPath);
        tempDir.Delete(true);
        tempDir.Create();

        foreach (var config in configs)
            File.WriteAllText(Path.Combine(TempConfigsPath, $"Mod_{config.ModId}_{config.FileName}.xml"), config.Contents);
    }

    [SuppressMessage("ReSharper", "StringLiteralTypo")]
    public static string[] ignoredConfigsModIds =
    [
        // todo unhardcode it
        "rwmt.multiplayer",
        "hodlhodl.twitchtoolkit", // contains username
        "dubwise.dubsmintmenus",
        "dubwise.dubsmintminimap",
        "arandomkiwi.rimthemes",
        "brrainz.cameraplus",
        "giantspacehamster.moody",
        "fluffy.modmanager",
        "jelly.modswitch",
        "betterscenes.rimconnect", // contains secret key for streamer
        "jaxe.rimhud",
        "telefonmast.graphicssettings",
        "derekbickley.ltocolonygroupsfinal",
        "dra.multiplayercustomtickrates", // syncs its own settings
        "merthsoft.designatorshapes", // settings for UI and stuff meaningless for MP
        "ilyvion.loadingprogress" // pure loading-screen progress UI / timing telemetry
        //"zetrith.prepatcher",
    ];

    public const string HugsLibId = "unlimitedhugs.hugslib";
    public const string HugsLibSettingsFile = "ModSettings";
    public const string MsfSettingsFile = MsfPathPolicy.MsfSettingsFile;

    public static string MsfLocalPath =>
        Path.Combine(GenFilePaths.ConfigFolderPath, GenText.SanitizeFilename(MsfSettingsFile + ".xml"));

    internal static List<Type> FindAllMsfModTypes()
    {
        var found = new List<Type>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                var t = asm.GetType("ModSettingsFramework.ModSettingsFrameworkMod", throwOnError: false);
                if (t != null && !found.Contains(t))
                    found.Add(t);
            }
            catch (Exception) { }
        }
        return found;
    }

    public static bool MsfLoaded => FindAllMsfModTypes().Count > 0;

    public static string ResolveMsfOwnerModId()
    {
        var msfTypes = FindAllMsfModTypes();
        if (msfTypes.Count == 0) return null;

        var running = LoadedModManager.RunningModsListForReading;
        string assemblyOwner = null;
        for (int i = 0; i < msfTypes.Count && assemblyOwner == null; i++)
        {
            var asm = msfTypes[i].Assembly;
            var pack = running.FirstOrDefault(m => m.assemblies.loadedAssemblies.Contains(asm));
            var id = pack?.ModMetaData?.PackageIdNonUnique;
            if (!string.IsNullOrEmpty(id))
                assemblyOwner = id;
        }

        return MsfPathPolicy.ResolveOwnerModId(
            running.Select(m => m.ModMetaData?.PackageIdNonUnique),
            assemblyOwner,
            ignoredConfigsModIds);
    }

    public static string GetLocalMsfText()
    {
        if (!MsfLoaded) return null;
        var path = Msf_OverrideConfigsPatch.CurrentPath();
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public static List<ModConfig> GetSyncableConfigContents(List<string> modIds)
    {
        var list = new List<ModConfig>();

        foreach (var modId in modIds.Except(ignoredConfigsModIds, StringComparer.OrdinalIgnoreCase))
        {
            var mod = LoadedModManager.RunningMods
                .FirstOrDefault(m => m.PackageIdPlayerFacing.EqualsIgnoreCase(modId));
            if (mod == null) continue;

            foreach (var modInstance in LoadedModManager.runningModClasses.Values)
            {
                if (modInstance.modSettings == null) continue;
                if (!mod.assemblies.loadedAssemblies.Contains(modInstance.GetType().Assembly)) continue;

                var instanceName = modInstance.GetType().Name;

                // This path may point to configs downloaded from the server
                var file = LoadedModManager.GetSettingsFilename(mod.FolderName, instanceName);

                if (File.Exists(file))
                    list.Add(GetConfigCatchError(file, modId, instanceName));
            }
        }

        // Special case for HugsLib
        if (modIds.Contains(HugsLibId) && JoinData.GetInstalledMod(HugsLibId) is { Active: true })
        {
            // Read the file HugsLib really loaded: its override prefix only applies when Applicable, so a leftover temp
            // copy from an earlier Fix-and-restart must not be compared (or sent by a host) in a normal session
            var hugsConfig = Applicable && HugsLib_OverrideConfigsPatch.HugsLibConfigIsOverriden
                ? HugsLib_OverrideConfigsPatch.HugsLibConfigOverridePath
                : Path.Combine(GenFilePaths.SaveDataFolderPath, "HugsLib", "ModSettings.xml");

            if (File.Exists(hugsConfig))
                list.Add(GetConfigCatchError(hugsConfig, HugsLibId, HugsLibSettingsFile));
        }

        // Fold 5a (rows 294 & 449, M4): ModSettingsFramework settings (Config/ModSettingsFrameworkMod_Settings.xml)
        if (MsfLoaded && !LabOff.Row(294))
        {
            var msfOwner = ResolveMsfOwnerModId();
            var matchedOwner = string.IsNullOrEmpty(msfOwner)
                ? null
                : modIds.FirstOrDefault(id => id.EqualsIgnoreCase(msfOwner));
            if (matchedOwner != null)
            {
                var msfPath = Msf_OverrideConfigsPatch.CurrentPath();
                if (!LabOff.Row(449)
                    && !Msf_OverrideConfigsPatch.lateWarned
                    && !Msf_OverrideConfigsPatch.readSeen
                    && Msf_OverrideConfigsPatch.MsfSettingsLoaded()
                    && Applicable)
                {
                    Msf_OverrideConfigsPatch.lateWarned = true;
                    Log.Warning($"[Multiplayer] row 449: MSF already read its LOCAL file {MsfLocalPath} before the host configs were applied; comparing that file (MP temp copy {Msf_OverrideConfigsPatch.GetTempPath()} was NOT read).");
                }

                if (File.Exists(msfPath))
                    list.Add(GetConfigCatchError(msfPath, matchedOwner, MsfSettingsFile));
            }
        }

        return list;

        ModConfig GetConfigCatchError(string path, string id, string file)
        {
            try
            {
                return new ModConfig(id, file, Contents: File.ReadAllText(path));
            }
            catch (Exception e)
            {
                Log.Error($"Exception getting config contents {file}: {e}");
                return new ModConfig(id, "ERROR", "");
            }
        }
    }

    public static string GetConfigPath(string modId, string handleName) =>
        Path.Combine(TempConfigsPath, GenText.SanitizeFilename($"Mod_{modId}_{handleName}.xml"));
}

// Affects both reading and writing
[EarlyPatch]
[HarmonyPatch(typeof(LoadedModManager), nameof(LoadedModManager.GetSettingsFilename))]
static class OverrideConfigsPatch
{
    private static Dictionary<(string, string), ModContentPack> modCache = new();

    static void Postfix(string modIdentifier, string modHandleName, ref string __result)
    {
        if (!SyncConfigs.Applicable) return;
        if (!modCache.TryGetValue((modIdentifier, modHandleName), out var mod))
        {
            mod = modCache[(modIdentifier, modHandleName)] =
                LoadedModManager.RunningModsListForReading.FirstOrDefault(m =>
                    m.FolderName == modIdentifier
                    && m.assemblies.loadedAssemblies.Any(a => a.GetTypes().Any(t => t.Name == modHandleName))
                );
        }

        if (mod == null) return;
        if (SyncConfigs.ignoredConfigsModIds.Contains(mod.ModMetaData.PackageIdNonUnique, StringComparer.OrdinalIgnoreCase)) return;

        __result = SyncConfigs.GetConfigPath(mod.PackageIdPlayerFacing.ToLowerInvariant(), modHandleName);
    }
}

[EarlyPatch]
[HarmonyPatch]
static class HugsLib_OverrideConfigsPatch
{
    public static string HugsLibConfigOverridePath =
        SyncConfigs.GetConfigPath(SyncConfigs.HugsLibId, SyncConfigs.HugsLibSettingsFile);
    public static bool HugsLibConfigIsOverriden => File.Exists(HugsLibConfigOverridePath);

    private static readonly MethodInfo MethodToPatch =
        AccessTools.Method("HugsLib.Core.PersistentDataManager:GetSettingsFilePath");

    static bool Prepare() => MethodToPatch != null;

    static MethodInfo TargetMethod() => MethodToPatch;

    static void Prefix(object __instance)
    {
        if (!SyncConfigs.Applicable) return;
        if (__instance.GetType().Name != "ModSettingsManager") return;
        if (!HugsLibConfigIsOverriden) return;
        __instance.SetPropertyOrField("OverrideFilePath", HugsLibConfigOverridePath);
    }
}

// Fold 5a (rows 294 & 449, M4): Redirect ModSettingsFrameworkMod.GetSettingsFilename() to MP's temp copy
// when SyncConfigs.Applicable is true, patching EVERY loaded copy of ModSettingsFrameworkMod (VEF + ReGrowth).
[EarlyPatch]
[HarmonyPatch]
internal static class Msf_OverrideConfigsPatch
{
    internal static List<Type> msfTypes = new();
    internal static bool inRead;
    internal static bool readSeen;
    internal static string readPath;
    internal static bool lateWarned;

    static bool Prepare()
    {
        msfTypes = SyncConfigs.FindAllMsfModTypes();
        if (msfTypes.Count == 0) return false;

        int patchable = msfTypes.Count(t => AccessTools.Method(t, "GetSettingsFilename", Type.EmptyTypes) != null);
        Log.Message($"[Multiplayer] Fold 5a MSF early hook (rows 294/449): found {msfTypes.Count} loaded ModSettingsFrameworkMod copy/copies ({patchable} patchable, Applicable={SyncConfigs.Applicable})");
        return patchable > 0;
    }

    static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var t in msfTypes)
        {
            var m = AccessTools.Method(t, "GetSettingsFilename", Type.EmptyTypes);
            if (m != null)
                yield return m;
            else
                Log.Error($"[Multiplayer] Fold 5a MSF: GetSettingsFilename() not found on {t.AssemblyQualifiedName}");
        }
    }

    static void Postfix(ref string __result)
    {
        try
        {
            if (SyncConfigs.Applicable && !LabOff.Row(294))
            {
                __result = MsfPathPolicy.ResolveReadPath(
                    applicable: true,
                    labOff294: false,
                    tempPath: GetTempPath(),
                    localPath: __result);
            }

            if (inRead)
            {
                readPath = __result;
                Log.Message($"[Multiplayer] row 449: MSF reads its settings from {__result} (exists: {File.Exists(__result)})");
            }
        }
        catch (Exception e)
        {
            Log.Error($"[Multiplayer] MSF GetSettingsFilename postfix failed: {e}");
        }
    }

    public static string GetTempPath()
    {
        var ownerId = SyncConfigs.ResolveMsfOwnerModId() ?? MsfPathPolicy.FallbackOwnerModId;
        var primary = SyncConfigs.GetConfigPath(ownerId, SyncConfigs.MsfSettingsFile);
        if (File.Exists(primary))
            return primary;

        if (Directory.Exists(SyncConfigs.TempConfigsPath))
        {
            try
            {
                var matches = Directory.GetFiles(SyncConfigs.TempConfigsPath, $"Mod_*_{SyncConfigs.MsfSettingsFile}.xml");
                if (matches.Length == 1)
                    return matches[0];
            }
            catch (Exception) { }
        }

        return primary;
    }

    public static bool MsfSettingsLoaded()
    {
        var types = msfTypes.Count > 0 ? msfTypes : SyncConfigs.FindAllMsfModTypes();
        for (int i = 0; i < types.Count; i++)
        {
            try
            {
                var f = AccessTools.Field(types[i], "settings");
                if (f != null && f.GetValue(null) != null)
                    return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    public static string CurrentPath()
    {
        bool labOff294 = LabOff.Row(294);
        bool labOff449 = !labOff294 && LabOff.Row(449);
        return MsfPathPolicy.ResolveComparePath(
            applicable: SyncConfigs.Applicable,
            readSeen: readSeen,
            readPath: readPath,
            msfSettingsLoaded: MsfSettingsLoaded(),
            labOff294: labOff294,
            labOff449: labOff449,
            tempPath: GetTempPath(),
            localPath: SyncConfigs.MsfLocalPath);
    }
}

// Companion [EarlyPatch] tracking ReadModSettings across ALL loaded ModSettingsFrameworkMod copies (row 449).
[EarlyPatch]
[HarmonyPatch]
internal static class Msf_ReadModSettingsTrackerPatch
{
    static bool Prepare()
    {
        if (Msf_OverrideConfigsPatch.msfTypes.Count == 0)
            Msf_OverrideConfigsPatch.msfTypes = SyncConfigs.FindAllMsfModTypes();
        return Msf_OverrideConfigsPatch.msfTypes.Any(t => AccessTools.Method(t, "ReadModSettings", Type.EmptyTypes) != null);
    }

    static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var t in Msf_OverrideConfigsPatch.msfTypes)
        {
            var m = AccessTools.Method(t, "ReadModSettings", Type.EmptyTypes);
            if (m != null)
                yield return m;
            else
                Log.Error($"[Multiplayer] Fold 5a MSF: ReadModSettings() not found on {t.AssemblyQualifiedName}");
        }
    }

    static void Prefix() => Msf_OverrideConfigsPatch.inRead = true;

    static void Finalizer()
    {
        Msf_OverrideConfigsPatch.inRead = false;
        Msf_OverrideConfigsPatch.readSeen = true;
    }
}
