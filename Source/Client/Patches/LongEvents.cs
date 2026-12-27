using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Util;
using RimWorld;
using HarmonyLib;
using Multiplayer.Common;
using Multiplayer.Common.Networking.Packet;
using Verse;

namespace Multiplayer.Client.Patches
{
    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.QueueLongEvent),
        typeof(Action), typeof(string), typeof(bool), typeof(Action<Exception>), typeof(bool), typeof(bool), typeof(Action))]
    static class MarkLongEvents
    {
        private static MethodInfo MarkerMethod = AccessTools.Method(typeof(MarkLongEvents), nameof(Marker));

        static void Prefix(ref Action action, string textKey)
        {
            if (Multiplayer.Client is { State: ConnectionStateEnum.ClientPlaying } && (Multiplayer.Ticking || Multiplayer.ExecutingCmds || textKey == "MpSaving"))
            {
                action += Marker;
            }
        }

        private static void Marker()
        {
        }

        public static bool IsTickMarked(Action action)
        {
            return action?.GetInvocationList()?.Any(d => d.Method == MarkerMethod) ?? false;
        }
    }

    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsUpdate))]
    static class NewLongEvent
    {
        public static bool currentEventWasMarked;
        // row 453 (25 Nov): the text key of the running event, still known after vanilla nulls currentEvent (LongEventEnd needs it).
        public static string currentEventKey;
        // row 453 (25 Nov, Fable review): true for Multiplayer's own events (Mp*, Saving), so LongEventEnd can skip them without string work.
        public static bool keyIsMpOrSaving;
        // row 456 (27 Nov): the running event itself (vanilla nulls currentEvent before the end queue runs); key into LongEventQueueInfo
        public static LongEventHandler.QueuedLongEvent currentQueued;

        static void Prefix(ref bool __state)
        {
            __state = LongEventHandler.currentEvent == null;
            currentEventKey = LongEventHandler.currentEvent?.eventTextKey;
            currentQueued = LongEventHandler.currentEvent;
            // row 453 (25 Nov, Fable review): computed here because vanilla nulls currentEvent before the end queue runs.
            keyIsMpOrSaving = currentEventKey != null
                && (currentEventKey.StartsWith("Mp", StringComparison.Ordinal) || currentEventKey == "Saving");
            currentEventWasMarked = MarkLongEvents.IsTickMarked(LongEventHandler.currentEvent?.eventAction);
        }

        static void Postfix(bool __state)
        {
            currentEventWasMarked = false;
            currentQueued = null;

            if (Multiplayer.Client == null) return;

            if (__state && MarkLongEvents.IsTickMarked(LongEventHandler.currentEvent?.eventAction))
                Multiplayer.Client.Send(ClientFreezePacket.Freeze());
        }
    }

    // 1.7 lab (FIXES row 202): with no long event running, vanilla runs the action at once (LongEventHandler.cs:301-303). Inside
    // Multiplayer's ReadExposable that is mid-load; queue it for ScribeUtil.ReadExposable to run after FinalizeLoading.
    // Wall 4 (Vlad Scanner 3 Gap #2): also defer ExecuteWhenFinished queued during Host in-place Game.LoadGame (where
    // LongEventHandler.currentEvent == null) so Host drains them right after Game.LoadGame under the exact same fixed seed
    // as Joiner's ExecuteToExecuteWhenFinished().
    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.ExecuteWhenFinished))]
    static class DeferWhenFinishedDuringReadExposable
    {
        static bool Prefix(Action action)
        {
            if (LongEventHandler.currentEvent != null || !UnityData.IsInMainThread)
                return true;

            if (ScribeUtil.readingExposable != 0 && !LabOff.Row(202))
            {
                ScribeUtil.deferredWhenFinished.Add(action);
                return false;
            }

            if (Multiplayer.Client != null && LongEventEnd.hostLoadDeferDepth > 0 && action != null)
            {
                LongEventHandler.toExecuteWhenFinished.Add(action);
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.ExecuteToExecuteWhenFinished))]
    public static class LongEventEnd
    {
        // row 453 (25 Nov): vanilla sets currentEvent = null before running ExecuteWhenFinished actions, so mods' actions queued
        // inside a tick-marked event (e.g. VEF map spawns after a grav ship landing) saw InInterface == true and got per-PC ids.
        public static bool runningMarkedQueue;

        // Wall 4 (Vlad Scanner 3 Gap #2 + Class 4 Engine P0-0): fixed deterministic seed AND symmetric Synced ID bucket
        // for the ExecuteWhenFinished queue of the event that ran Game.LoadGame (both Joiner fresh load via LongEventEnd
        // and Host in-place reload via shared LongEventHandler.toExecuteWhenFinished FIFO drain).
        internal static LongEventHandler.QueuedLongEvent armedLoadGameEvent;
        internal static int hostLoadDeferDepth;
        internal static int hostLoadToExecuteStartCount;
        public static bool runningLoadGameQueue;

        internal static void ArmLoadGameQueueSeed(LongEventHandler.QueuedLongEvent ev)
        {
            if (ev != null)
                armedLoadGameEvent = ev;
        }

        internal static void ClearLoadGameQueueState()
        {
            armedLoadGameEvent = null;
            hostLoadDeferDepth = 0;
            hostLoadToExecuteStartCount = 0;
            runningLoadGameQueue = false;
        }

        internal static void BeginHostLoadDefer()
        {
            if (hostLoadDeferDepth == 0)
                hostLoadToExecuteStartCount = LongEventHandler.toExecuteWhenFinished.Count;
            hostLoadDeferDepth++;
        }

        internal static void DrainHostLoadDeferredWhenFinished(bool loadFailed)
        {
            int start = Math.Max(0, Math.Min(hostLoadToExecuteStartCount, LongEventHandler.toExecuteWhenFinished.Count));
            hostLoadToExecuteStartCount = 0;

            if (loadFailed)
            {
                int dropped = LongEventHandler.toExecuteWhenFinished.Count - start;
                if (dropped > 0)
                {
                    Log.Warning($"Multiplayer: Wall 4 dropped {dropped} ExecuteWhenFinished action(s) after failed Host LoadGame");
                    LongEventHandler.toExecuteWhenFinished.RemoveRange(start, dropped);
                }
                return;
            }

            if (LongEventHandler.currentEvent != null || LongEventHandler.toExecuteWhenFinished.Count <= start)
                return;

            int worldSeed = Find.World?.ConstantRandSeed ?? 1;
            int seed = EngineWallsCore.ComputeLoadStageSeed(
                "Wall4.LoadGame.ExecuteWhenFinished",
                EngineWallsCore.ScopeLoadGameWhenFinished,
                worldSeed);
            // Council MP-H1 & MP-H2: hold executingToExecuteWhenFinished=true (so nested ExecuteWhenFinished calls
            // append FIFO identically to Joiner) and enter SimGuards symmetrically with LongEventEnd.
            bool prevExecuting = LongEventHandler.executingToExecuteWhenFinished;
            bool prevRunningLoadQueue = runningLoadGameQueue;
            LongEventHandler.executingToExecuteWhenFinished = true;
            runningLoadGameQueue = true;
            int depthBefore = Rand.stateStack.Count;
            Rand.PushState(seed);
            SimGuards.EnterLongEvent();
            try
            {
                while (LongEventHandler.currentEvent == null)
                {
                    int curStart = Math.Min(start, LongEventHandler.toExecuteWhenFinished.Count);
                    int count = LongEventHandler.toExecuteWhenFinished.Count - curStart;
                    if (count <= 0)
                        break;

                    var batch = LongEventHandler.toExecuteWhenFinished.GetRange(curStart, count);
                    LongEventHandler.toExecuteWhenFinished.RemoveRange(curStart, count);
                    for (int i = 0; i < batch.Count; i++)
                    {
                        try
                        {
                            batch[i]?.Invoke();
                        }
                        catch (Exception e)
                        {
                            Log.Error("Could not execute post-long-event action. Exception: " + e);
                        }
                    }
                }
            }
            finally
            {
                LongEventHandler.executingToExecuteWhenFinished = prevExecuting;
                runningLoadGameQueue = prevRunningLoadQueue;
                try
                {
                    SimGuards.ExitLongEvent();
                }
                finally
                {
                    if (Rand.stateStack.Count > depthBefore + 1)
                        RandDepthGuard.UnwindIfLeaked(depthBefore + 1, "Wall4.HostLoadGame.ExecuteWhenFinished", typeof(LongEventHandler));
                    if (Rand.stateStack.Count > depthBefore)
                        Rand.PopState();
                }
            }
        }

        // row 456 (27 Nov): what Prefix changed, so Finalizer undoes exactly that
        public struct EndState
        {
            public bool prevRunning;
            public bool prevRunningLoadGameQueue;
            public bool pushedRand;
            public bool pushedFaction;
            public bool enteredSimGuards;
            public bool pushedLoadQueueSeed;
            public bool enteredLoadQueueSimGuards;
            public int loadQueueDepthBefore;
        }

        // row 453 (25 Nov, Fable review): save/restore instead of set/clear, so a nested call cannot clear the outer flag; main thread,
        // currentEvent == null (the queue really runs now) and not an Mp/Saving event; lab switch -mplaboff=453 restores the old behaviour.
        static void Prefix(out EndState __state)
        {
            __state = default;
            __state.prevRunning = runningMarkedQueue;
            __state.prevRunningLoadGameQueue = runningLoadGameQueue;
            if (Multiplayer.Client != null && NewLongEvent.currentEventWasMarked && UnityData.IsInMainThread
                && LongEventHandler.currentEvent == null && !NewLongEvent.keyIsMpOrSaving && !LabOff.Row(453))
            {
                runningMarkedQueue = true;

                // row 456 (27 Nov): outermost drain only; seed and faction recorded when the event was queued (LongEventQueueInfo)
                if (!__state.prevRunning && !LabOff.Row(456)
                    && NewLongEvent.currentQueued != null && LongEventQueueInfo.table.TryGetValue(NewLongEvent.currentQueued, out var info))
                {
                    // row 456 1b-4 (review finding 4, stage 1b review): the seed is consumed by the first outermost drain. A later drain
                    // of the same event (a callback or a second ExecuteToExecuteWhenFinished) is not re-seeded with this seed and continues
                    // the ambient stream (the callback has its own callbackSeed from SeedLongEvents), but it keeps the queued faction.
                    var queuedSeed = info.seed;
                    info.seed = null;
                    if (queuedSeed is { } seed)
                    {
                        Rand.PushState(seed);
                        __state.pushedRand = true;
                    }

                    if (info.faction != null && Multiplayer.game != null && Multiplayer.GameComp.multifaction)
                    {
                        FactionExtensions.PushFaction(null, info.faction, force: true);
                        __state.pushedFaction = true;
                        foreach (var map in Find.Maps)
                            map.MpComp().SetFaction(info.faction);
                    }

                    // Enter SimGuards right after the synced seed is pushed so ExecuteWhenFinished simulation actions
                    // (e.g. VEF DoMapSpawns on gravship landing or encounters) see SimGuards.InSim/InTick and synced UnityEngine.Random.
                    if (__state.pushedRand)
                    {
                        SimGuards.EnterLongEvent();
                        __state.enteredSimGuards = true;
                    }
                }
            }

            // Wall 4 (Vlad Scanner 3 Gap #2): seed the ExecuteWhenFinished queue of the event that ran Game.LoadGame
            // (including MpLoading / LoadingLongEvent, which row 453 skips because keyIsMpOrSaving is true).
            bool matchesArmedLoad = armedLoadGameEvent != null && ReferenceEquals(NewLongEvent.currentQueued, armedLoadGameEvent);
            if (EngineWallsCore.ShouldSeedLoadGameEndQueue(
                Multiplayer.Client != null,
                UnityData.IsInMainThread,
                LongEventHandler.currentEvent == null,
                __state.prevRunning,
                __state.pushedRand,
                matchesArmedLoad))
            {
                armedLoadGameEvent = null;
                int worldSeed = Find.World?.ConstantRandSeed ?? 1;
                int seed = EngineWallsCore.ComputeLoadStageSeed(
                    "Wall4.LoadGame.ExecuteWhenFinished",
                    EngineWallsCore.ScopeLoadGameWhenFinished,
                    worldSeed);
                __state.loadQueueDepthBefore = Rand.stateStack.Count;
                Rand.PushState(seed);
                SimGuards.EnterLongEvent();
                runningLoadGameQueue = true;
                __state.pushedLoadQueueSeed = true;
                __state.enteredLoadQueueSimGuards = true;
            }
        }

        // row 453 (25 Nov, Fable review): void finalizer restores the outer value even if a queued action throws, and does not swallow the exception.
        // row 456: also pops SimGuards, faction, and seed in strict LIFO order.
        static void Finalizer(EndState __state)
        {
            runningMarkedQueue = __state.prevRunning;
            runningLoadGameQueue = __state.prevRunningLoadGameQueue;

            // Strict LIFO unwind: Wall 4 load-queue SimGuards -> Wall 4 load-queue seed -> row 456 SimGuards -> faction -> row 456 Rand; each step runs even if an earlier unwind throws.
            try
            {
                try
                {
                    if (__state.enteredLoadQueueSimGuards)
                        SimGuards.ExitLongEvent();
                }
                finally
                {
                    if (__state.pushedLoadQueueSeed)
                    {
                        if (Rand.stateStack.Count > __state.loadQueueDepthBefore + 1)
                            RandDepthGuard.UnwindIfLeaked(__state.loadQueueDepthBefore + 1, "Wall4.LoadGame.ExecuteWhenFinished", typeof(LongEventHandler));
                        if (Rand.stateStack.Count > __state.loadQueueDepthBefore)
                            Rand.PopState();
                    }
                }
            }
            finally
            {
                try
                {
                    try
                    {
                        if (__state.enteredSimGuards)
                            SimGuards.ExitLongEvent();
                    }
                    finally
                    {
                        if (__state.pushedFaction)
                        {
                            var f = FactionExtensions.PopFaction();
                            if (f != null)
                                foreach (var map in Find.Maps)
                                    map.MpComp().SetFaction(f);
                        }
                    }
                }
                finally
                {
                    if (__state.pushedRand)
                        Rand.PopState();
                }
            }
        }

        static void Postfix()
        {
            if (Multiplayer.Client != null && NewLongEvent.currentEventWasMarked)
                Multiplayer.Client.Send(ClientFreezePacket.Unfreeze());
        }
    }

    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.QueueLongEvent), [typeof(Action), typeof(string), typeof(bool), typeof(Action<Exception>), typeof(bool), typeof(bool), typeof(Action)])]
    static class LongEventAlwaysSync
    {
        static void Prefix(ref bool doAsynchronously, ref Action action, Action callback)
        {
            // Force sync for BOTH commands AND simulation map/world ticks (excluding ConstantTicker, which is per-PC).
            // Otherwise tick-queued async events (e.g. Anomaly CompObelisk_Abductor GenerateLabyrinth) run off the main thread,
            // taking per-PC local UniqueIDs (row 514) and skipping SimGuards.
            bool inSimTickOrCmd = Multiplayer.ExecutingCmds
                || AsyncTime.AsyncWorldTimeComp.tickingWorld
                || AsyncTimeComp.tickingMap != null;
            if (inSimTickOrCmd)
            {
                doAsynchronously = false;

                // Row 549: vanilla 1.7 UpdateCurrentSynchronousEvent runs callback?.Invoke() itself (LongEventHandler.cs:425-430),
                // so appending it here ran it twice. Only the old behaviour (LabOff row 549 on) still appends.
                // callback checked first: LabOff.Row logs a HIT line, so it must run only when the row can act (Neon recheck 28 Nov)
                if (Multiplayer.ExecutingCmds && callback != null && PinRule.AppendCallback(true, !LabOff.Row(549)))
                    action += callback;
            }
        }
    }

    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.UpdateCurrentAsynchronousEvent))]
    public static class PatchUpdateCurrentAsynchronousEventCleanUpOrder
    {
        readonly static MethodInfo OrginalMethod = AccessTools.Method(typeof(LongEventHandler), nameof(LongEventHandler.ExecuteToExecuteWhenFinished));
        readonly static MethodInfo ReplacementMethod = AccessTools.Method(typeof(PatchUpdateCurrentAsynchronousEventCleanUpOrder), nameof(ReorderCleanupCode));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction.Calls(OrginalMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, ReplacementMethod);
                    yield return new CodeInstruction(OpCodes.Ret);
                }
                else
                    yield return instruction;
            }
        }

        public static void ReorderCleanupCode()
        {
            Action callback = LongEventHandler.currentEvent.callback;

            LongEventHandler.currentEvent = null;
            LongEventHandler.eventThread = null;
            LongEventHandler.levelLoadOp = null;

            LongEventHandler.ExecuteToExecuteWhenFinished();

            if (callback != null)
                callback();
        }
    }

    // row 456 (27 Nov): per queued long event, the seed (derived from the draw SeedLongEvents already makes, so the tick's Rand sequence
    // does not shift) and the faction in force when the event was queued. Read by LongEventEnd for the event's ExecuteWhenFinished queue.
    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.QueueLongEvent),
        typeof(Action), typeof(string), typeof(bool), typeof(Action<Exception>), typeof(bool), typeof(bool), typeof(Action))]
    static class LongEventQueueInfo
    {
        public class Info
        {
            public int? seed;
            public Faction faction;
        }

        public static readonly ConditionalWeakTable<LongEventHandler.QueuedLongEvent, Info> table = new();

        static readonly AccessTools.FieldRef<Queue<LongEventHandler.QueuedLongEvent>> EventQueue =
            AccessTools.StaticFieldRefAccess<Queue<LongEventHandler.QueuedLongEvent>>(AccessTools.Field(typeof(LongEventHandler), "eventQueue"));

        // row 456 1b-2 (review finding 2): the faction in force right now. FactionContext.Push/Set (used by the map tick, the command
        // executor and WorldObjectMethodPatches, which sets the gravship's faction around Gravship.TickInterval where the landing event is
        // queued) writes FactionManager.ofPlayer, so that field is the top of the context stack. CaravanFactionScope acts only inside the
        // event action (the ArriveNewMap prefix), not at queue time. Read the field, not a fallback to the spectator.
        static Faction ActiveFaction()
        {
            if (Multiplayer.game == null) return null;
            var fm = Find.FactionManager;
            return fm.ofPlayer ?? fm.OfPlayer;
        }

        static void Postfix()
        {
            var drawn = SeedLongEvents.lastDrawnSeed;
            SeedLongEvents.lastDrawnSeed = null;
            if (drawn == null || Multiplayer.Client == null) return;

            var queue = EventQueue();
            if (queue.Count == 0) return;

            table.AddOrUpdate(queue.Last(), new Info
            {
                seed = Gen.HashCombineInt(drawn.Value, 456),
                faction = ActiveFaction()
            });

            // row 456 field check: one Player.log line per process, the first time a queued long event gets its seed and faction
            if (!loggedRow456)
            {
                loggedRow456 = true;
                Log.Message("[Multiplayer] row 456: queued long event seeded with its faction context");
            }
        }

        static bool loggedRow456;
    }
}
