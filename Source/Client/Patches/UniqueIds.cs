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

        [System.ThreadStatic]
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
                    LoadGameMarker.loading || ScribeUtil.loading);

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
        private static bool ReassignObjectId(object obj, bool forceAllIds)
        {
            if (obj is Thing t)
            {
                if (t.def != null && t.def.HasThingIDNumber && (forceAllIds || t.thingIDNumber < 0))
                {
                    t.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
                    return true;
                }
                return false;
            }

            if (obj is Gene g && (forceAllIds || g.loadID < 0))
            {
                g.loadID = Find.UniqueIDsManager.GetNextGeneID();
                return true;
            }

            if (obj is Hediff h && (forceAllIds || h.loadID < 0))
            {
                h.loadID = Find.UniqueIDsManager.GetNextHediffID();
                return true;
            }

            if (obj is Ability a && (forceAllIds || a.Id < 0))
            {
                a.Id = Find.UniqueIDsManager.GetNextAbilityID();
                return true;
            }

            if (obj is Bill b && (forceAllIds || b.loadID < 0))
            {
                b.loadID = Find.UniqueIDsManager.GetNextBillID();
                return true;
            }

            if (obj is Verse.AI.Job j && (forceAllIds || j.loadID < 0))
            {
                j.loadID = Find.UniqueIDsManager.GetNextJobID();
                return true;
            }

            return false;
        }

        private static void RefreshVerbTrackerLoadIds(CrossRefHandler handler)
        {
            var list = handler?.crossReferencingExposables;
            if (list == null) return;

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not VerbTracker vt || vt.verbs == null || vt.directOwner == null)
                    continue;

                var verbProps = vt.directOwner.VerbProperties;
                int propCursor = 0;
                for (int j = 0; j < vt.verbs.Count; j++)
                {
                    var verb = vt.verbs[j];
                    if (verb == null) continue;

                    if (verb.tool != null || verb.maneuver != null)
                    {
                        verb.loadID = Verb.CalculateUniqueLoadID(vt.directOwner, verb.tool, verb.maneuver);
                    }
                    else if (verbProps != null && verbProps.Count > 0)
                    {
                        int idx = -1;
                        if (propCursor < verbProps.Count && ReferenceEquals(verb.verbProps, verbProps[propCursor]))
                        {
                            idx = propCursor++;
                        }
                        else
                        {
                            idx = verbProps.IndexOf(verb.verbProps);
                            if (idx >= 0) propCursor = idx + 1;
                        }

                        if (idx >= 0)
                            verb.loadID = Verb.CalculateUniqueLoadID(vt.directOwner, idx);
                    }
                }
            }
        }

        static void Prefix(CrossRefHandler __instance, bool errorIfNotEmpty)
        {
            // If called from CrossRefHandler.ResolveAllCrossReferences and exposing during playtime, fix object ids
            if (!errorIfNotEmpty || !ScribeUtil.loading)
                return;

            bool anyReassigned = false;

            if (__instance.loadedObjectDirectory is ImportedPawnCrossRefs overlay)
            {
                for (int i = 0; i < overlay.localOrder.Count; i++)
                {
                    if (ReassignObjectId(overlay.localOrder[i], forceAllIds: true))
                        anyReassigned = true;
                }
            }
            else if (ScribeUtil.sharedCrossRefs != null)
            {
                foreach (var key in ScribeUtil.sharedCrossRefs.tempKeys)
                {
                    if (ScribeUtil.sharedCrossRefs.allObjectsByLoadID.TryGetValue(key, out var obj)
                        && ReassignObjectId(obj, forceAllIds: false))
                    {
                        anyReassigned = true;
                    }
                }
            }

            if (anyReassigned)
                RefreshVerbTrackerLoadIds(__instance);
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
