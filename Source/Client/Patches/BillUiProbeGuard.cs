using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace Multiplayer.Client.Patches
{
    // FIXES row 589: Desync #1 defensive layer for UI probes into WorkGiver_DoBill.JobOnThing (e.g. Achtung / right-click float menu).
    // 1. Pins FloatMenuMakerMap.makingFor = pawn during InInterface probes so StartOrResumeBillJob does not draw Rand or mutate
    //    bill.nextTickToSearchForIngredients.
    // 2. Rejects any returned job targeting an incompletable bill that remained in the stack because BillStack.RemoveIncompletableBills
    //    is suppressed in InInterface (CrossRefs.BillStackRemoveIncompletablePatch).
    // 3. Clears WorkGiver_DoBill.tmpMissingUniqueIngredients in the InInterface finalizer so a UI probe cannot leak stale entries into
    //    a later simulation tick.
    [HarmonyPatch(typeof(WorkGiver_DoBill), nameof(WorkGiver_DoBill.JobOnThing), [typeof(Pawn), typeof(Thing), typeof(bool)])]
    static class BillUiProbeGuard
    {
        struct MakingForPin
        {
            public bool pinned;
            public Pawn prev;
        }

        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        static void Prefix(Pawn pawn, out MakingForPin __state)
        {
            __state = default;
            if (Multiplayer.InInterface && !LabOff.Row(589) && pawn != null && FloatMenuMakerMap.makingFor != pawn)
            {
                __state = new MakingForPin { pinned = true, prev = FloatMenuMakerMap.makingFor };
                FloatMenuMakerMap.makingFor = pawn;
            }
        }

        [HarmonyPostfix]
        static void Postfix(ref Job __result)
        {
            if (Multiplayer.InInterface && !LabOff.Row(589) && __result?.bill != null && !__result.bill.CompletableEver)
                __result = null;
        }

        [HarmonyFinalizer, HarmonyPriority(Priority.Last)]
        static void Finalizer(MakingForPin __state)
        {
            if (__state.pinned)
                FloatMenuMakerMap.makingFor = __state.prev;

            if (Multiplayer.InInterface && !LabOff.Row(589))
                WorkGiver_DoBill.tmpMissingUniqueIngredients?.Clear();
        }
    }
}
