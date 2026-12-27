using HarmonyLib;
using RimWorld;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Verse;

namespace Multiplayer.Client.Patches
{
    [HarmonyPatch(typeof(UniqueIDsManager))]
    [HarmonyPatch(nameof(UniqueIDsManager.GetNextID))]
    public static class UniqueIdsPatch
    {
        // Start at -2 because -1 is sometimes used as the uninitialized marker
        private static int localIds = -2;
        // Separate negative range for non-simulation/UI-isolated allocations (Engine Wall 1C)
        private static int nonSimLocalIds = global::Multiplayer.Client.Util.EngineWallsCore.NonSimLocalIdStart;

        public static bool useLocalIdsOverride;

        private static global::Multiplayer.Client.Util.LocalIdBucket CurrentBucket =>
            Multiplayer.Client == null
                ? global::Multiplayer.Client.Util.LocalIdBucket.Synced
                : global::Multiplayer.Client.Util.EngineWallsCore.ResolveLocalIdBucket(
                    useLocalIdsOverride,
                    Multiplayer.InInterface,
                    Current.ProgramState == ProgramState.Entry,
                    UnityData.IsInMainThread,
                    !LabOff.Row(514),
                    LoadGameMarker.IsLoadingThread,
                    Multiplayer.Ticking || Multiplayer.ExecutingCmds || SimGuards.SimulatingLongEvent,
                    LongEventEnd.runningMarkedQueue || LongEventEnd.runningLoadGameQueue,
                    Scribe.mode != LoadSaveMode.Inactive || ScribeUtil.loading);

        public static bool UseLocalIdsFor(bool overrideOn, bool inInterface, bool entry, bool mainThread, bool isLoadGameThread = false) =>
            global::Multiplayer.Client.Util.LocalIdRule.UseLocal(overrideOn, inInterface, entry, mainThread, !LabOff.Row(514), isLoadGameThread);

        private static bool startLogged;

        // Once per process, at startup.
        public static void LogStart()
        {
            if (startLogged || LabOff.Row(514)) return;
            startLogged = true;
            Log.Message("[Multiplayer] row 514 + Wall 1C: non-sim and off-thread unique ids stay local in isolated range");
        }

        static bool Prefix(out global::Multiplayer.Client.Util.LocalIdBucket __state)
        {
            __state = CurrentBucket;
            return __state == global::Multiplayer.Client.Util.LocalIdBucket.Synced;
        }

        static void Postfix(ref int __result, global::Multiplayer.Client.Util.LocalIdBucket __state)
        {
            if (__state == global::Multiplayer.Client.Util.LocalIdBucket.OrderLocal)
                __result = Interlocked.Decrement(ref localIds) + 1;
            else if (__state == global::Multiplayer.Client.Util.LocalIdBucket.NonSimIsolated)
                __result = Interlocked.Decrement(ref nonSimLocalIds) + 1;
        }
    }

    [HarmonyPatch]
    static class CancelReinitializationDuringLoading
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(OutfitDatabase), nameof(OutfitDatabase.GenerateStartingOutfits));
            yield return AccessTools.Method(typeof(DrugPolicyDatabase), nameof(DrugPolicyDatabase.GenerateStartingDrugPolicies));
            yield return AccessTools.Method(typeof(FoodRestrictionDatabase), nameof(FoodRestrictionDatabase.GenerateStartingFoodRestrictions));
        }

        static bool Prefix() => Scribe.mode != LoadSaveMode.LoadingVars;
    }

    [HarmonyPatch(typeof(OutfitDatabase), nameof(OutfitDatabase.MakeNewOutfit))]
    static class OutfitUniqueIdPatch
    {
        static void Postfix(ApparelPolicy __result)
        {
            if (Multiplayer.Ticking || Multiplayer.ExecutingCmds)
                __result.id = Find.UniqueIDsManager.GetNextThingID();
        }
    }

    [HarmonyPatch(typeof(DrugPolicyDatabase), nameof(DrugPolicyDatabase.MakeNewDrugPolicy))]
    static class DrugPolicyUniqueIdPatch
    {
        static void Postfix(DrugPolicy __result)
        {
            if (Multiplayer.Ticking || Multiplayer.ExecutingCmds)
                __result.id = Find.UniqueIDsManager.GetNextThingID();
        }
    }

    [HarmonyPatch(typeof(FoodRestrictionDatabase), nameof(FoodRestrictionDatabase.MakeNewFoodRestriction))]
    static class FoodRestrictionUniqueIdPatch
    {
        static void Postfix(FoodPolicy __result)
        {
            if (Multiplayer.Ticking || Multiplayer.ExecutingCmds)
                __result.id = Find.UniqueIDsManager.GetNextThingID();
        }
    }

    [HarmonyPatch]
    static class MessagesMarker
    {
        public static bool? historical;

        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Messages), nameof(Messages.Message), new[] { typeof(string), typeof(MessageTypeDef), typeof(bool) });
            yield return AccessTools.Method(typeof(Messages), nameof(Messages.Message), new[] { typeof(string), typeof(LookTargets), typeof(MessageTypeDef), typeof(bool) });
        }

        static void Prefix(bool historical) => MessagesMarker.historical = historical;
        static void Postfix() => historical = null;
    }

    [HarmonyPatch(typeof(UniqueIDsManager), nameof(UniqueIDsManager.GetNextMessageID))]
    static class NextMessageIdPatch
    {
        static int nextUniqueUnhistoricalMessageId = -1;

        static bool Prefix() => !MessagesMarker.historical.HasValue || MessagesMarker.historical.Value;

        static void Postfix(ref int __result)
        {
            if (MessagesMarker.historical.HasValue && !MessagesMarker.historical.Value)
                __result = nextUniqueUnhistoricalMessageId--;
        }
    }

    [HarmonyPatch(typeof(Archive), nameof(Archive.Add))]
    static class ArchiveAddPatch
    {
        static bool Prefix(IArchivable archivable)
        {
            if (Multiplayer.Client == null) return true;

            // Negative id means they are interface-only
            if (archivable is Message { ID: < 0 })
                return false;

            if (archivable is Letter { ID: < 0 })
                return false;

            // 1.7 lab (FIXES row 192): the issuer-only scenario intro of a multifaction Settle (ScenPart_GameStartDialog in
            // FactionCreator.InitLocalVisuals, now under useLocalIdsOverride) gets a local id: shown, never archived.
            if (archivable is ArchivedDialog { ID: < 0 })
                return false;

            return true;
        }
    }

    [HarmonyPatch(typeof(CrossRefHandler), nameof(CrossRefHandler.Clear))]
    static class CrossRefHandler_Clear_Patch
    {
        static void Prefix(CrossRefHandler __instance, bool errorIfNotEmpty)
        {
            // If called from CrossRefHandler.ResolveAllCrossReferences and exposing during playtime, fix object ids
            if (errorIfNotEmpty && ScribeUtil.loading)
            {
                foreach (var key in ScribeUtil.sharedCrossRefs.tempKeys)
                {
                    var obj = ScribeUtil.sharedCrossRefs.allObjectsByLoadID[key];
                    if (obj is Thing { thingIDNumber: < 0 } t)
                        t.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
                    else if (obj is Gene { loadID: < 0 } g)
                        g.loadID = Find.UniqueIDsManager.GetNextGeneID();
                    else if (obj is Hediff { loadID: < 0 } h)
                        h.loadID = Find.UniqueIDsManager.GetNextHediffID();
                }
            }
        }
    }

    [HarmonyPatch(typeof(Thing), nameof(Thing.IDNumberFromThingID))]
    static class HandleNegativeThingIdWhenLoading
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            foreach (var inst in insts)
            {
                // Handle negative thing ids when loading
                // These come from getting a unique id in the interface and are fixed (replaced) later when necessary
                if (inst.operand is "\\d+$")
                    inst.operand = "-?\\d+$";

                yield return inst;
            }
        }
    }

}
