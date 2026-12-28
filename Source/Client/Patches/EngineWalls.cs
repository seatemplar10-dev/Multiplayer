using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.Client.Util;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Client.Patches
{
    // =========================================================================
    // Engine Wall 1C (Save Leak Alarm): Detect UI/non-sim isolated local IDs
    // (<= EngineWallsCore.NonSimLocalIdStart or < -1) ever reaching a real
    // full-game save (SaveLoad.SaveGameToDoc). Gated on SaveLoad.savingFullGameDoc
    // (Claude F1) so transient ScribeUtil.WriteExposable (bill paste, Settle pawns,
    // mod presets) never false-fire.
    // =========================================================================
    [HarmonyPatch(typeof(Thing), nameof(Thing.ExposeData))]
    static class Wall1ThingSaveLeakAlarm
    {
        static void Prefix(Thing __instance)
        {
            if (Multiplayer.Client == null || !SaveLoad.savingFullGameDoc || Scribe.mode != LoadSaveMode.Saving || __instance == null)
                return;
            if (__instance.def != null && !__instance.def.HasThingIDNumber)
                return;
            if (EngineWallsCore.IsNonSimLeakId(__instance.thingIDNumber) || __instance.thingIDNumber < -1)
            {
                Log.ErrorOnce(
                    $"[Multiplayer] Wall 1: local/UI Thing ID {__instance.thingIDNumber} leaked into save on {__instance.GetType().FullName} ({__instance.def?.defName ?? "null"})",
                    __instance.GetType().FullName.GetHashCode() ^ 0x57A11001);
            }
        }
    }

    [HarmonyPatch(typeof(Hediff), nameof(Hediff.ExposeData))]
    static class Wall1HediffSaveLeakAlarm
    {
        static void Prefix(Hediff __instance)
        {
            if (Multiplayer.Client == null || !SaveLoad.savingFullGameDoc || Scribe.mode != LoadSaveMode.Saving || __instance == null)
                return;
            if (EngineWallsCore.IsNonSimLeakId(__instance.loadID) || __instance.loadID < -1)
            {
                Log.ErrorOnce(
                    $"[Multiplayer] Wall 1: local/UI Hediff ID {__instance.loadID} leaked into save on {__instance.GetType().FullName} ({__instance.def?.defName ?? "null"})",
                    __instance.GetType().FullName.GetHashCode() ^ 0x57A11002);
            }
        }
    }

    [HarmonyPatch(typeof(Bill), nameof(Bill.ExposeData))]
    static class Wall1BillSaveLeakAlarm
    {
        static void Prefix(Bill __instance)
        {
            if (Multiplayer.Client == null || !SaveLoad.savingFullGameDoc || Scribe.mode != LoadSaveMode.Saving || __instance == null)
                return;
            if (EngineWallsCore.IsNonSimLeakId(__instance.loadID) || __instance.loadID < -1)
            {
                Log.ErrorOnce(
                    $"[Multiplayer] Wall 1: local/UI Bill ID {__instance.loadID} leaked into save on {__instance.GetType().FullName} ({__instance.recipe?.defName ?? "null"})",
                    __instance.GetType().FullName.GetHashCode() ^ 0x57A11003);
            }
        }
    }

    // =========================================================================
    // Engine Wall 2 (Vlad's Rand Depth Safety Net):
    // Around each Thing.DoTick in TickList.Tick and each Component tick in
    // MapComponentUtility / WorldComponentUtility / GameComponentUtility:
    // record OffThreadRand.CurrentStackDepth before the call and unwind any leaked
    // Rand.PushState(s) immediately in finally, logging the exact culprit so
    // an exception or missing PopState in one mod can never corrupt the map's
    // or world's RNG stream for the next thing/component.
    // =========================================================================
    public static class RandDepthGuard
    {
        internal static void UnwindIfLeaked(int expectedDepth, string site, object culprit)
        {
            bool offThread = OffThreadRand.IsOffThreadActive;
            int curDepth = OffThreadRand.CurrentStackDepth;
            int leaked = EngineWallsCore.ComputeLeakedRandDepth(expectedDepth, curDepth);
            if (leaked > 0)
            {
                int maxPops = leaked;
                while (OffThreadRand.CurrentStackDepth > expectedDepth && maxPops-- > 0)
                {
                    if (offThread && !OffThreadRand.IsOffThreadActive)
                        break;
                    Rand.PopState();
                }

                string typeName = culprit?.GetType().FullName ?? "null";
                string label = culprit is Thing t ? $"{t.def?.defName ?? "?"}#{t.thingIDNumber}" : culprit?.ToString() ?? "null";
                Log.ErrorOnce(
                    $"[Multiplayer] Wall 2 ({site}): unwound {leaked} leaked Rand.PushState(s) from {typeName} ({label})",
                    (int)EngineWallsCore.Fnv1a32(site + ":" + typeName) ^ 0x57A12000);
                return;
            }

            // Claude F7: also detect extra PopState() calls that shrink the stack below entry depth (log only, never push).
            int underflow = EngineWallsCore.ComputeUnderflowRandDepth(expectedDepth, curDepth);
            if (underflow > 0)
            {
                string typeName = culprit?.GetType().FullName ?? "null";
                string label = culprit is Thing t ? $"{t.def?.defName ?? "?"}#{t.thingIDNumber}" : culprit?.ToString() ?? "null";
                Log.ErrorOnce(
                    $"[Multiplayer] Wall 2 ({site}): Rand.stateStack shrank by {underflow} (extra PopState) inside {typeName} ({label})",
                    (int)EngineWallsCore.Fnv1a32(site + ":under:" + typeName) ^ 0x57A12100);
            }
        }

        public static void DoTickGuarded(Thing thing)
        {
            if (Multiplayer.Client == null || thing == null)
            {
                thing?.DoTick();
                return;
            }

            int depth = OffThreadRand.CurrentStackDepth;
            try
            {
                thing.DoTick();
            }
            finally
            {
                if (OffThreadRand.CurrentStackDepth != depth)
                    UnwindIfLeaked(depth, "TickList.Tick", thing);
            }
        }

        public static void MapComponentTickGuarded(MapComponent comp)
        {
            if (Multiplayer.Client == null || comp == null)
            {
                comp?.MapComponentTick();
                return;
            }

            int depth = OffThreadRand.CurrentStackDepth;
            try
            {
                comp.MapComponentTick();
            }
            finally
            {
                if (OffThreadRand.CurrentStackDepth != depth)
                    UnwindIfLeaked(depth, "MapComponentTick", comp);
            }
        }

        public static void WorldComponentTickGuarded(WorldComponent comp)
        {
            if (Multiplayer.Client == null || comp == null)
            {
                comp?.WorldComponentTick();
                return;
            }

            int depth = OffThreadRand.CurrentStackDepth;
            try
            {
                comp.WorldComponentTick();
            }
            finally
            {
                if (OffThreadRand.CurrentStackDepth != depth)
                    UnwindIfLeaked(depth, "WorldComponentTick", comp);
            }
        }

        public static void GameComponentTickGuarded(GameComponent comp)
        {
            if (Multiplayer.Client == null || comp == null)
            {
                comp?.GameComponentTick();
                return;
            }

            int depth = OffThreadRand.CurrentStackDepth;
            try
            {
                comp.GameComponentTick();
            }
            finally
            {
                if (OffThreadRand.CurrentStackDepth != depth)
                    UnwindIfLeaked(depth, "GameComponentTick", comp);
            }
        }
    }

    [HarmonyPatch(typeof(TickList), nameof(TickList.Tick))]
    static class Wall2TickListRandDepthPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(Thing), nameof(Thing.DoTick));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(RandDepthGuard), nameof(RandDepthGuard.DoTickGuarded));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else
                {
                    yield return ci;
                }
            }

            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 2: TickList.Tick transpiler matched 0 Thing.DoTick calls!");
        }
    }

    [HarmonyPatch(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick))]
    static class Wall2MapComponentTickRandDepthPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(MapComponent), nameof(MapComponent.MapComponentTick));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(RandDepthGuard), nameof(RandDepthGuard.MapComponentTickGuarded));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else
                {
                    yield return ci;
                }
            }

            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 2: MapComponentUtility.MapComponentTick transpiler matched 0 calls!");
        }
    }

    [HarmonyPatch(typeof(WorldComponentUtility), nameof(WorldComponentUtility.WorldComponentTick))]
    static class Wall2WorldComponentTickRandDepthPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(WorldComponent), nameof(WorldComponent.WorldComponentTick));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(RandDepthGuard), nameof(RandDepthGuard.WorldComponentTickGuarded));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else
                {
                    yield return ci;
                }
            }

            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 2: WorldComponentUtility.WorldComponentTick transpiler matched 0 calls!");
        }
    }

    [HarmonyPatch(typeof(GameComponentUtility), nameof(GameComponentUtility.GameComponentTick))]
    static class Wall2GameComponentTickRandDepthPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(GameComponent), nameof(GameComponent.GameComponentTick));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(RandDepthGuard), nameof(RandDepthGuard.GameComponentTickGuarded));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else
                {
                    yield return ci;
                }
            }

            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 2: GameComponentUtility.GameComponentTick transpiler matched 0 calls!");
        }
    }

    // =========================================================================
    // Engine Wall 4 (Vlad's Loading Isolation):
    // Seed each mod's MapComponent.FinalizeInit, WorldComponent.FinalizeInit,
    // GameComponent.FinalizeInit, and GameComponent.LoadedGame individually with
    // a deterministic FNV-1a type-name seed so one mod's extra/missing Rand draw
    // during LoadGame can NEVER shift any subsequent mod's rolls.
    // Also unwinds any leaked PushState from that component and logs the culprit.
    // =========================================================================
    public static class LoadSeedGuard
    {
        private const int ScopeWorldFinalize = 0x10001;
        private const int ScopeGameFinalize = 0x20001;
        private const int ScopeGameLoaded = 0x30001;

        public static void InvokeMapFinalizeInit(MapComponent comp)
        {
            if (Multiplayer.Client == null || comp == null)
            {
                comp?.FinalizeInit();
                return;
            }

            int worldSeed = Find.World?.ConstantRandSeed ?? 1;
            int seed = EngineWallsCore.ComputeComponentLoadSeed(comp.GetType().FullName, comp.map?.uniqueID ?? 0, worldSeed);
            bool offThread = OffThreadRand.IsOffThreadActive;
            int depthBefore = OffThreadRand.CurrentStackDepth;
            Rand.PushState(seed);
            try
            {
                comp.FinalizeInit();
            }
            finally
            {
                if (!offThread || OffThreadRand.IsOffThreadActive)
                {
                    if (OffThreadRand.CurrentStackDepth > depthBefore + 1)
                        RandDepthGuard.UnwindIfLeaked(depthBefore + 1, "Wall4.MapFinalizeInit", comp);
                    if (OffThreadRand.CurrentStackDepth > depthBefore)
                        Rand.PopState();
                }
            }
        }

        public static void InvokeWorldFinalizeInit(WorldComponent comp, bool fromLoad)
        {
            if (Multiplayer.Client == null || comp == null)
            {
                comp?.FinalizeInit(fromLoad);
                return;
            }

            int worldSeed = Find.World?.ConstantRandSeed ?? 1;
            int seed = EngineWallsCore.ComputeComponentLoadSeed(comp.GetType().FullName, ScopeWorldFinalize, worldSeed);
            bool offThread = OffThreadRand.IsOffThreadActive;
            int depthBefore = OffThreadRand.CurrentStackDepth;
            Rand.PushState(seed);
            try
            {
                comp.FinalizeInit(fromLoad);
            }
            finally
            {
                if (!offThread || OffThreadRand.IsOffThreadActive)
                {
                    if (OffThreadRand.CurrentStackDepth > depthBefore + 1)
                        RandDepthGuard.UnwindIfLeaked(depthBefore + 1, "Wall4.WorldFinalizeInit", comp);
                    if (OffThreadRand.CurrentStackDepth > depthBefore)
                        Rand.PopState();
                }
            }
        }

        public static void InvokeGameFinalizeInit(GameComponent comp)
        {
            if (Multiplayer.Client == null || comp == null)
            {
                comp?.FinalizeInit();
                return;
            }

            int worldSeed = Find.World?.ConstantRandSeed ?? 1;
            int seed = EngineWallsCore.ComputeComponentLoadSeed(comp.GetType().FullName, ScopeGameFinalize, worldSeed);
            bool offThread = OffThreadRand.IsOffThreadActive;
            int depthBefore = OffThreadRand.CurrentStackDepth;
            Rand.PushState(seed);
            try
            {
                comp.FinalizeInit();
            }
            finally
            {
                if (!offThread || OffThreadRand.IsOffThreadActive)
                {
                    if (OffThreadRand.CurrentStackDepth > depthBefore + 1)
                        RandDepthGuard.UnwindIfLeaked(depthBefore + 1, "Wall4.GameFinalizeInit", comp);
                    if (OffThreadRand.CurrentStackDepth > depthBefore)
                        Rand.PopState();
                }
            }
        }

        public static void InvokeGameLoadedGame(GameComponent comp)
        {
            if (Multiplayer.Client == null || comp == null)
            {
                comp?.LoadedGame();
                return;
            }

            int worldSeed = Find.World?.ConstantRandSeed ?? 1;
            int seed = EngineWallsCore.ComputeComponentLoadSeed(comp.GetType().FullName, ScopeGameLoaded, worldSeed);
            bool offThread = OffThreadRand.IsOffThreadActive;
            int depthBefore = OffThreadRand.CurrentStackDepth;
            Rand.PushState(seed);
            try
            {
                comp.LoadedGame();
            }
            finally
            {
                if (!offThread || OffThreadRand.IsOffThreadActive)
                {
                    if (OffThreadRand.CurrentStackDepth > depthBefore + 1)
                        RandDepthGuard.UnwindIfLeaked(depthBefore + 1, "Wall4.GameLoadedGame", comp);
                    if (OffThreadRand.CurrentStackDepth > depthBefore)
                        Rand.PopState();
                }
            }
        }
    }

    [HarmonyPatch(typeof(MapComponentUtility), nameof(MapComponentUtility.FinalizeInit))]
    static class Wall4MapFinalizeInitSeedPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(MapComponent), nameof(MapComponent.FinalizeInit));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(LoadSeedGuard), nameof(LoadSeedGuard.InvokeMapFinalizeInit));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else yield return ci;
            }
            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 4: MapComponentUtility.FinalizeInit transpiler matched 0 calls!");
        }
    }

    [HarmonyPatch(typeof(WorldComponentUtility), nameof(WorldComponentUtility.FinalizeInit))]
    static class Wall4WorldFinalizeInitSeedPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(WorldComponent), nameof(WorldComponent.FinalizeInit), new[] { typeof(bool) });
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(LoadSeedGuard), nameof(LoadSeedGuard.InvokeWorldFinalizeInit));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else yield return ci;
            }
            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 4: WorldComponentUtility.FinalizeInit transpiler matched 0 calls!");
        }
    }

    [HarmonyPatch(typeof(GameComponentUtility), nameof(GameComponentUtility.FinalizeInit))]
    static class Wall4GameFinalizeInitSeedPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(GameComponent), nameof(GameComponent.FinalizeInit));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(LoadSeedGuard), nameof(LoadSeedGuard.InvokeGameFinalizeInit));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else yield return ci;
            }
            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 4: GameComponentUtility.FinalizeInit transpiler matched 0 calls!");
        }
    }

    [HarmonyPatch(typeof(GameComponentUtility), nameof(GameComponentUtility.LoadedGame))]
    static class Wall4GameLoadedGameSeedPatch
    {
        private static readonly MethodInfo Target = AccessTools.Method(typeof(GameComponent), nameof(GameComponent.LoadedGame));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(LoadSeedGuard), nameof(LoadSeedGuard.InvokeGameLoadedGame));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.Calls(Target))
                {
                    yield return new CodeInstruction(OpCodes.Call, Replacement).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else yield return ci;
            }
            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 4: GameComponentUtility.LoadedGame transpiler matched 0 calls!");
        }
    }

    // =========================================================================
    // Engine Wall 4 Stage Separation (Vlad Scanner 3 Gap #1):
    // Isolate World.ExposeData (during load) and Game.FinalizeInit (as a whole,
    // including all Harmony postfixes like Hospitality, EyeGenes3, MojaveMask,
    // RominaReady) on their own deterministic seeds, Priority.First -> Priority.Last.
    // =========================================================================
    internal struct LoadStageRandState
    {
        public bool Pushed;
        public bool OffThread;
        public int DepthBefore;
    }

    [HarmonyPatch(typeof(World), nameof(World.ExposeData))]
    static class Wall4WorldExposeDataSeedPatch
    {
        [HarmonyPriority(Priority.First)]
        static void Prefix(out LoadStageRandState __state)
        {
            __state = default;
            if (Multiplayer.Client == null)
                return;
            if (Scribe.mode != LoadSaveMode.LoadingVars
                && Scribe.mode != LoadSaveMode.ResolvingCrossRefs
                && Scribe.mode != LoadSaveMode.PostLoadInit)
                return;

            int seed = EngineWallsCore.ComputeLoadStageSeed(
                "Wall4.World.ExposeData",
                EngineWallsCore.ScopeWorldExposeDataBase + (int)Scribe.mode,
                1);
            __state.OffThread = OffThreadRand.IsOffThreadActive;
            __state.DepthBefore = OffThreadRand.CurrentStackDepth;
            Rand.PushState(seed);
            __state.Pushed = true;
        }

        [HarmonyPriority(Priority.Last)]
        static void Finalizer(LoadStageRandState __state)
        {
            if (!__state.Pushed)
                return;
            if (__state.OffThread && !OffThreadRand.IsOffThreadActive)
                return;
            if (OffThreadRand.CurrentStackDepth > __state.DepthBefore + 1)
                RandDepthGuard.UnwindIfLeaked(__state.DepthBefore + 1, "Wall4.World.ExposeData", typeof(World));
            if (OffThreadRand.CurrentStackDepth > __state.DepthBefore)
                Rand.PopState();
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    static class Wall4GameFinalizeInitStageSeedPatch
    {
        [HarmonyPriority(Priority.First)]
        static void Prefix(out LoadStageRandState __state)
        {
            __state = default;
            if (Multiplayer.Client == null)
                return;

            int worldSeed = Find.World?.ConstantRandSeed ?? 1;
            int seed = EngineWallsCore.ComputeLoadStageSeed(
                "Wall4.Game.FinalizeInit",
                EngineWallsCore.ScopeGameFinalizeInitStage,
                worldSeed);
            __state.OffThread = OffThreadRand.IsOffThreadActive;
            __state.DepthBefore = OffThreadRand.CurrentStackDepth;
            Rand.PushState(seed);
            __state.Pushed = true;
        }

        [HarmonyPriority(Priority.Last)]
        static void Finalizer(LoadStageRandState __state)
        {
            if (!__state.Pushed)
                return;
            if (__state.OffThread && !OffThreadRand.IsOffThreadActive)
                return;
            if (OffThreadRand.CurrentStackDepth > __state.DepthBefore + 1)
                RandDepthGuard.UnwindIfLeaked(__state.DepthBefore + 1, "Wall4.Game.FinalizeInit", typeof(Game));
            if (OffThreadRand.CurrentStackDepth > __state.DepthBefore)
                Rand.PopState();
        }
    }

    // Engine Wall 4 Belt-and-Suspenders (Claude #298 B1):
    // Seed Pawn_NeedsTracker.AddNeed during Game.LoadGame by (needDef.defName, pawn.thingIDNumber, worldSeed)
    // so even if any mod re-adds a Need during load, its initial Rand roll is 100% deterministic and isolated.
    // Note: Per-component/stage seeds isolate Verse.Rand only, not System.Random or UnityEngine.Random.
    [HarmonyPatch(typeof(Pawn_NeedsTracker), nameof(Pawn_NeedsTracker.AddNeed))]
    static class Wall4AddNeedDuringLoadSeedPatch
    {
        static void Prefix(Pawn ___pawn, NeedDef nd, out LoadStageRandState __state)
        {
            __state = default;
            if (Multiplayer.Client == null || !LoadGameMarker.IsLoadingThread || ___pawn == null || nd == null)
                return;

            int worldSeed = Find.World?.ConstantRandSeed ?? 1;
            int seed = EngineWallsCore.ComputeComponentLoadSeed("Wall4.AddNeed:" + nd.defName, ___pawn.thingIDNumber, worldSeed);
            __state.OffThread = OffThreadRand.IsOffThreadActive;
            __state.DepthBefore = OffThreadRand.CurrentStackDepth;
            Rand.PushState(seed);
            __state.Pushed = true;
        }

        static void Finalizer(Pawn ___pawn, LoadStageRandState __state)
        {
            if (!__state.Pushed)
                return;
            if (__state.OffThread && !OffThreadRand.IsOffThreadActive)
                return;
            if (OffThreadRand.CurrentStackDepth > __state.DepthBefore + 1)
                RandDepthGuard.UnwindIfLeaked(__state.DepthBefore + 1, "Wall4.AddNeed", ___pawn);
            if (OffThreadRand.CurrentStackDepth > __state.DepthBefore)
                Rand.PopState();
        }
    }
}
