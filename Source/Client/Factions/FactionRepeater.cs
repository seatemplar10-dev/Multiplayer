using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.Client.Desyncs;
using Multiplayer.Client.Factions;
using RimWorld;
using Verse;

namespace Multiplayer.Client
{
    internal static partial class FactionRepeater
    {
        public static bool Template<T>(IDictionary<int, T> factionIdToData, Action<T> dataProcessor, Map map, ref bool ignore)
        {
            if (Multiplayer.Client == null || ignore) return true;

            var spectatorId = Multiplayer.WorldComp.spectatorFaction.loadID;
            return Execute(
                factionIdToData,
                spectatorId,
                map,
                static (m, id) => m.PushFaction(id),
                static m => m.PopFaction(),
                dataProcessor,
                static (id, e) =>
                {
                    Log.Error($"Exception in FactionRepeater for faction {id} {Faction.OfPlayer}: {e}");
                    SyncTrace.Poison("FactionRepeater", $"{typeof(T).Name}:{id}", e, requireSimActive: false);
                },
                ref ignore
            );
        }
    }

    [HarmonyPatch(typeof(ListerFilthInHomeArea), nameof(ListerFilthInHomeArea.RebuildAll))]
    static class ListerFilthRebuildPatch
    {
        static bool ignore;

        static bool Prefix(ListerFilthInHomeArea __instance) =>
            FactionRepeater.Template(
                __instance.map.MpComp()?.factionData, // The template doesn't run if not in MP
                d => d.listerFilthInHomeArea.RebuildAll(),
                __instance.map,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(ListerFilthInHomeArea), nameof(ListerFilthInHomeArea.Notify_FilthSpawned))]
    static class ListerFilthSpawnedPatch
    {
        static bool ignore;

        static bool Prefix(ListerFilthInHomeArea __instance, Filth f) =>
            FactionRepeater.Template(
                __instance.map.MpComp()?.factionData,
                d => d.listerFilthInHomeArea.Notify_FilthSpawned(f),
                __instance.map,
                ref ignore
            );
    }

    // todo look at slot group in ListerHaulables

    [HarmonyPatch(typeof(ListerHaulables), nameof(ListerHaulables.Notify_Spawned))]
    static class ListerHaulablesSpawnedPatch
    {
        static bool ignore;

        static bool Prefix(ListerHaulables __instance, Thing t) =>
            FactionRepeater.Template(
                __instance.map.MpComp()?.factionData,
                d => d.listerHaulables.Notify_Spawned(t),
                __instance.map,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(ListerHaulables), nameof(ListerHaulables.Notify_DeSpawned))]
    static class ListerHaulablesDespawnedPatch
    {
        static bool ignore;

        static bool Prefix(ListerHaulables __instance, Thing t) =>
            FactionRepeater.Template(
                __instance.map.MpComp()?.factionData,
                d => d.listerHaulables.Notify_DeSpawned(t),
                __instance.map,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(ListerMergeables), nameof(ListerMergeables.Notify_Spawned))]
    static class ListerMergeablesSpawnedPatch
    {
        static bool ignore;

        static bool Prefix(ListerMergeables __instance, Thing t) =>
            FactionRepeater.Template(
                __instance.map.MpComp()?.factionData,
                d => d.listerMergeables.Notify_Spawned(t),
                __instance.map,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(ListerMergeables), nameof(ListerMergeables.Notify_DeSpawned))]
    static class ListerMergeablesDespawnedPatch
    {
        static bool ignore;

        static bool Prefix(ListerMergeables __instance, Thing t) =>
            FactionRepeater.Template(
                __instance.map.MpComp()?.factionData,
                d => d.listerMergeables.Notify_DeSpawned(t),
                __instance.map,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(ListerMergeables), nameof(ListerMergeables.Notify_ThingStackChanged))]
    static class ListerMergeablesStackChangedPatch
    {
        static bool ignore;

        static bool Prefix(ListerMergeables __instance, Thing t) =>
            FactionRepeater.Template(
                __instance.map.MpComp()?.factionData,
                d => d.listerMergeables.Notify_ThingStackChanged(t),
                __instance.map,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(History), nameof(History.HistoryTick))]
    static class HistoryTickPatch
    {
        static bool ignore;

        static bool Prefix() =>
            FactionRepeater.Template(
                Multiplayer.game?.worldComp.factionData, // The template doesn't run if not in MP
                d => d.history.HistoryTick(),
                null,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(Storyteller), nameof(Storyteller.StorytellerTick))]
    static class StorytellerTickPatch
    {
        static bool ignore;

        static bool Prefix()
        {
            var runOriginal = FactionRepeater.Template(
                Multiplayer.game?.worldComp.factionData,
                TickFactionStoryteller,
                null,
                ref ignore
            );

            // Multifaction: the world tick runs in the spectator's context (AsyncWorldTimeComp.PreContext), so whatever
            // GameComponents queue there (Anomaly's HarbingerTreeSpawn and monolith level incidents) lands in the spectator's
            // incident queue, which Template skips - those incidents never fired. Tick only that queue, once per world tick
            // (its fire ticks are world ticks); no interval incidents for the spectator (err-admech-storyteller, 22 Oct)
            if (!runOriginal && AsyncTime.AsyncWorldTimeComp.tickingWorld && Multiplayer.GameComp.multifaction &&
                Faction.OfPlayer == Multiplayer.WorldComp.spectatorFaction &&
                // lab switch row 211 (package G, 17 Nov): off = old behaviour (spectator incident queue never ticked)
                !LabOff.Row(211))
                Find.Storyteller.incidentQueue.IncidentQueueTick();

            return runOriginal;
        }

        // FIXES row 280: every player faction's storyteller ticks in the same game tick, so (1) each one gets its own
        // World StoryState (MultiplayerWorldComp.WorldStoryStateFor) and (2) IncidentWorker's per-tick CanFireNow cache
        // (lastCheckCanRunTick == TicksGame) is cleared first, or the second faction reused the first faction's result
        static void TickFactionStoryteller(FactionWorldData d)
        {
            // lab switch row 280 (package G, 17 Nov): off = old behaviour (shared World StoryState, per-tick CanFireNow cache kept)
            if (LabOff.Row(280))
            {
                d.storyteller.StorytellerTick();
                return;
            }

            foreach (var def in DefDatabase<IncidentDef>.AllDefsListForReading)
                if (def.workerInt != null)
                    def.workerInt.lastCheckCanRunTick = -1;

            var world = Find.World;
            var shared = world.storyState;
            world.storyState = Multiplayer.WorldComp.WorldStoryStateFor(d.factionId);
            try
            {
                d.storyteller.StorytellerTick();
            }
            finally
            {
                world.storyState = shared;
            }
        }
    }

    [HarmonyPatch(typeof(StoryWatcher), nameof(StoryWatcher.StoryWatcherTick))]
    static class StoryWatcherTickPatch
    {
        static bool ignore;

        static bool Prefix() =>
            FactionRepeater.Template(
                Multiplayer.game?.worldComp.factionData,
                d => d.storyWatcher.StoryWatcherTick(),
                null,
                ref ignore
            );
    }

    [HarmonyPatch(typeof(ResearchManager), nameof(ResearchManager.Notify_MonolithLevelChanged))]
    static class MonolithLevelChangedPatch
    {
        static bool ignore;

        static bool Prefix(int newLevel) =>
            FactionRepeater.Template(
                Multiplayer.game?.worldComp.factionData,
                d => d.researchManager.Notify_MonolithLevelChanged(newLevel),
                null,
                ref ignore
            );
    }

    // Fix for RimWorld 1.6 bug where HistoryAutoRecorder.Tick() calls .Last() on empty collection
    [HarmonyPatch(typeof(HistoryAutoRecorder), nameof(HistoryAutoRecorder.Tick))]
    static class HistoryAutoRecorderTickPatch
    {
        // Transpiler to fix the .Last() call on potentially empty collection
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var safeLastMethod = AccessTools.Method(typeof(HistoryAutoRecorderTickPatch), nameof(SafeLast));

            var codes = new List<CodeInstruction>(instructions);


            for (int i = 0; i < codes.Count; i++)
            {
                var instruction = codes[i];

                if (instruction.opcode == OpCodes.Call && instruction.operand is MethodInfo methodInfo)
                {
                    // Check if this is the generic Enumerable.Last<T>(...) method.
                    if (methodInfo.Name == nameof(Enumerable.Last) &&
                        methodInfo.DeclaringType == typeof(Enumerable) &&
                        methodInfo.IsGenericMethod)
                    {
                        // Found it, replace the operand with our safe method.
                        instruction.operand = safeLastMethod;
                        break;
                    }
                }
            }

            return codes;
        }

        // Safe version of .Last() that returns 0f for empty collections
        static float SafeLast(IEnumerable<float> source)
        {
            return source.Any() ? source.Last() : 0f;
        }
    }

}
