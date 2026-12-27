using System;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Multiplayer.Client.AsyncTime;
using Multiplayer.Client.Util;
using RimWorld.QuestGen;
using UnityEngine;
using Verse;
using Random = UnityEngine.Random;

namespace Multiplayer.Client.Patches
{
    [EarlyPatch]
    [HarmonyPatch(typeof(PawnTweener))]
    [HarmonyPatch(nameof(PawnTweener.TweenedPos), MethodType.Getter)]
    static class DrawPosPatch
    {
        public static bool returnTruePosition = false;

        static bool Prefix() => Multiplayer.Client == null || Multiplayer.InInterface || returnTruePosition;

        // Give the root position during ticking
        static void Postfix(PawnTweener __instance, ref Vector3 __result)
        {
            if (Multiplayer.Client == null || Multiplayer.InInterface || returnTruePosition) return;
            __result = __instance.TweenedPosRoot();
        }
    }

    [HarmonyPatch]
    static class FixApparelSort
    {
        static MethodBase TargetMethod() =>
            MpMethodUtil.GetLambda(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.SortWornApparelIntoDrawOrder));

        static void Postfix(Apparel a, Apparel b, ref int __result)
        {
            if (__result == 0)
                __result = a.thingIDNumber.CompareTo(b.thingIDNumber);
        }
    }

    [HarmonyPatch(typeof(Pawn_MeleeVerbs), nameof(Pawn_MeleeVerbs.TryGetMeleeVerb))]
    static class TryGetMeleeVerbPatch
    {
        // FIXES row 129: the re-pick draws Rand and writes curMeleeVerb/curMeleeVerbUpdateTick, which are saved. Skip it
        // whenever the call is not part of the simulation. InInterface alone let it run with a long event current or during
        // a reload. Long events queued by a tick or a command (join point reload, map generation) run the simulation on
        // every PC, so they are not cancelled; neither are calls off the main thread (asynchronous long events), never UI.
        internal static bool Cancel =>
            Multiplayer.Client != null
            && !Multiplayer.Ticking
            && !Multiplayer.ExecutingCmds
            && !NewLongEvent.currentEventWasMarked
            && UnityData.IsInMainThread;

        static bool Prefix()
        {
            // lab switch row 129 (package G, 17 Nov): off = old behaviour (the re-pick runs outside the simulation)
            // Namely FloatMenuUtility.GetMeleeAttackAction
            return !(Cancel && !LabOff.Row(129));
        }

        static void Postfix(Pawn_MeleeVerbs __instance, Thing target, ref Verb __result)
        {
            if (Cancel && !LabOff.Row(129))
                __result = __instance.GetUpdatedAvailableVerbsList(false).FirstOrDefault(ve => ve.GetSelectionWeight(target) != 0).verb;
        }
    }

    // FIXES row 129: Melee Animation (AM.Outcome.OutcomeUtility.Damage) calls the private ChooseMeleeVerb directly, past
    // the TryGetMeleeVerb guard. Outside the simulation keep the current verb: no Rand draw and no write.
    [HarmonyPatch(typeof(Pawn_MeleeVerbs), nameof(Pawn_MeleeVerbs.ChooseMeleeVerb))]
    static class ChooseMeleeVerbPatch
    {
        // lab switch row 129 (package G, 17 Nov): off = old behaviour (direct ChooseMeleeVerb calls run outside the simulation)
        static bool Prefix() => !(TryGetMeleeVerbPatch.Cancel && !LabOff.Row(129));
    }

    [HarmonyPatch(typeof(PawnBioAndNameGenerator), nameof(PawnBioAndNameGenerator.TryGetRandomUnusedSolidName))]
    static class GenerateNewPawnInternalPatch
    {
        static MethodBase FirstOrDefault = SymbolExtensions.GetMethodInfo<IEnumerable<NameTriple>>(
            e => e.FirstOrDefault()
        );

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> e)
        {
            List<CodeInstruction> insts = new List<CodeInstruction>(e);

            for (int i = insts.Count - 1; i >= 0; i--)
            {
                if (insts[i].operand as MethodBase == FirstOrDefault)
                    insts.Insert(
                       i + 1,
                       new CodeInstruction(OpCodes.Ldloc_1),
                       new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(GenerateNewPawnInternalPatch), nameof(Unshuffle)).MakeGenericMethod(typeof(NameTriple)))
                   );
            }

            return insts;
        }

        public static void Unshuffle<T>(List<T> list)
        {
            uint iters = Rand.iterations;

            int i = 0;
            while (i < list.Count)
            {
                int index = Mathf.Abs(MurmurHash.GetInt(Rand.seed, iters--) % (i + 1));
                (list[index], list[i]) = (list[i], list[index]);
                i++;
            }
        }
    }

    [HarmonyPatch(typeof(WorldObjectSelectionUtility), nameof(WorldObjectSelectionUtility.VisibleToCameraNow))]
    static class CaravanVisibleToCameraPatch
    {
        static void Postfix(ref bool __result)
        {
            if (!Multiplayer.InInterface)
                __result = false;
        }
    }

    // Engine Wall 1B: positive simulation gate for WealthWatcher.ForceRecount
    // (keeps Map.FinalizeLoading allowDuringInit=true during MapInitializing, blocks UI allowDuringInit=true during Playing).
    [HarmonyPatch(typeof(WealthWatcher), nameof(WealthWatcher.ForceRecount))]
    static class WealthWatcherRecalc
    {
        static bool Prefix(bool allowDuringInit) =>
            Util.EngineWallsCore.AllowWealthForceRecount(
                Multiplayer.Client != null,
                allowDuringInit,
                Current.ProgramState == ProgramState.Playing,
                UnityData.IsInMainThread,
                Multiplayer.Ticking,
                Multiplayer.ExecutingCmds,
                SimGuards.SimulatingLongEvent);
    }

    [HarmonyPatch(typeof(FloodFillerFog), nameof(FloodFillerFog.FloodUnfog))]
    static class FloodUnfogPatch
    {
        static void Postfix(ref FloodUnfogResult __result)
        {
            if (Multiplayer.Client != null)
                __result.allOnScreen = false;
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.ProcessPostTickVisuals))]
    static class DrawTrackerTickPatch
    {
        static MethodInfo CellRectContains = AccessTools.Method(typeof(CellRect), nameof(CellRect.Contains));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            foreach (var inst in insts)
            {
                yield return inst;

                if (inst.operand as MethodInfo == CellRectContains)
                {
                    yield return new CodeInstruction(OpCodes.Ldc_I4_1);
                    yield return new CodeInstruction(OpCodes.Or);
                }
            }
        }
    }

    public static class CellsShufflePatchShared
    {
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts, FieldInfo cellsShuffledField)
        {
            bool found = false;
            foreach (CodeInstruction inst in insts)
            {
                yield return inst;
                if (!found && inst.operand as FieldInfo == cellsShuffledField)
                {
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CellsShufflePatchShared), nameof(ShouldShuffle)));
                    // W444C: Not is bitwise (always non-zero with Or); -mplaboff=444 keeps that shipped IL
                    foreach (var op in global::Multiplayer.Common.ShuffleIl.NegateOps(LabOff.Row(444)))
                        yield return new CodeInstruction(op);
                    yield return new CodeInstruction(OpCodes.Or);
                    found = true;
                }
            }
        }

        public static bool ShouldShuffle()
        {
            // FIXES row 444 (W444B): in MP no zone / plan cell shuffle on any PC (row 444 off = old rule: shuffle while ticking)
            return global::Multiplayer.Common.ZoneOrderHash.ShouldShuffle(Multiplayer.Client != null, Multiplayer.Ticking, LabOff.Row(444));
        }
    }

    [HarmonyPatch(typeof(Zone), nameof(Zone.Cells), MethodType.Getter)]
    static class ZoneCellsShufflePatch
    {
        static readonly FieldInfo CellsShuffled = AccessTools.Field(typeof(Zone), "cellsShuffled");
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
            => CellsShufflePatchShared.Transpiler(insts, CellsShuffled);
    }

    [HarmonyPatch(typeof(Plan), nameof(Plan.Cells), MethodType.Getter)]
    static class PlanCellsShufflePatch
    {
        static readonly FieldInfo CellsShuffled = AccessTools.Field(typeof(Plan), "cellsShuffled");
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
            => CellsShufflePatchShared.Transpiler(insts, CellsShuffled);
    }

    [HarmonyPatch]
    static class SortArchivablesById
    {
        static MethodBase TargetMethod()
        {
            return MpMethodUtil.GetLambda(typeof(Archive), nameof(Archive.Add));
        }

        static void Postfix(IArchivable x, ref int __result)
        {
            if (x is ArchivedDialog dialog)
                __result = dialog.ID;
            else if (x is Letter letter)
                __result = letter.ID;
            else if (x is Message msg)
                __result = msg.ID;
        }
    }

    [HarmonyPatch(typeof(DangerWatcher), nameof(DangerWatcher.DangerRating), MethodType.Getter)]
    static class DangerRatingPatch
    {
        static bool Prefix() => !Multiplayer.InInterface;

        static void Postfix(DangerWatcher __instance, ref StoryDanger __result)
        {
            if (Multiplayer.InInterface)
                __result = __instance.dangerRatingInt;
        }
    }

    [HarmonyPatch(typeof(Caravan), nameof(Caravan.ImmobilizedByMass), MethodType.Getter)]
    static class ImmobilizedByMass_Patch
    {
        static bool Prefix() => !Multiplayer.InInterface;
    }

    [HarmonyPatch(typeof(StoryWatcher_PopAdaptation), nameof(StoryWatcher_PopAdaptation.Notify_PawnEvent))]
    static class CancelStoryWatcherEventInInterface
    {
        // 1.7 lab (FIXES row 192, round 1): after a multifaction Settle the joiner's adaptDays was 0 and the host's 5.5 (GainedColonist
        // resets it; vanilla PawnGenerator raises it for every starting pawn, also for the joiner-only page pawns, generated under
        // ProgramState.Entry where Multiplayer.InInterface is false). A pawn with a negative thing id (page pawn, or a SendPawn pawn before
        // its renumbering) raises nothing. Every event is logged (first 40) with the watcher's owner, so a lab run names the caller if a
        // split remains.
        static int logged;

        static bool Prefix(StoryWatcher_PopAdaptation __instance, Pawn p, PopAdaptationEvent ev)
        {
            if (Multiplayer.InInterface) return false;
            if (Multiplayer.Client == null) return true;

            bool skip = p != null && p.thingIDNumber < 0;
            if (logged < 40)
            {
                logged++;
                try
                {
                    int owner = -1;
                    var data = Multiplayer.game?.worldComp?.factionData;
                    if (data != null)
                        foreach (var kv in data)
                            if (kv.Value?.storyWatcher?.watcherPopAdaptation == __instance) { owner = kv.Key; break; }
                    Log.Message($"[MP row192] PopAdaptation {ev} pawn {p?.ThingID} faction {p?.Faction?.loadID} watcher of faction {owner} " +
                                $"state {Current.ProgramState} skipped {skip} ticks {Find.TickManager?.TicksGame}");
                }
                catch (Exception e)
                {
                    Log.Warning($"[MP row192] PopAdaptation log failed: {e.Message}");
                }
            }

            return !skip;
        }
    }

    [HarmonyPatch(typeof(IdeoFoundation), nameof(IdeoFoundation.RandomizeIcon))]
    static class SkipIdeoIconWhileCreatingFaction
    {
        // FIXES row 192: FactionCreator.NewFactionWithIdeo picks the new faction ideo's icon and colour from a seeded state instead.
        static bool Prefix() => !Factions.FactionCreator.generatingIdeo;
    }

    [HarmonyPatch(typeof(AutoSlaughterManager), nameof(AutoSlaughterManager.Notify_ConfigChanged))]
    static class CancelAutoslaughterDirtying
    {
        static bool Prefix() => !Multiplayer.InInterface;
    }

    [HarmonyPatch(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.AllAbilitiesForReading), MethodType.Getter)]
    static class DontRecacheAbilitiesInInterface
    {
        static bool Prefix() => !Multiplayer.InInterface;

        static void Postfix(Pawn_AbilityTracker __instance, ref List<Ability> __result)
        {
            // The result can be null only if the method gets cancelled by the prefix
            if (__result == null)
                __result = __instance.allAbilitiesCached;
        }
    }

    [HarmonyPatch(typeof(PriorityWork), nameof(PriorityWork.Clear))]
    static class PriorityWorkClearNoInterface
    {
        // This can get called in the UI but has side effects
        static bool Prefix(PriorityWork __instance)
        {
            return Multiplayer.Client == null || Multiplayer.ExecutingCmds;
        }
    }

    [HarmonyPatch(typeof(Pawn_GeneTracker), nameof(Pawn_GeneTracker.Notify_GenesChanged))]
    static class CheckWhetherBiotechIsActive
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            foreach (var inst in insts)
            {
                if (inst.operand as MethodInfo == AccessTools.PropertyGetter(typeof(ModLister), nameof(ModLister.BiotechInstalled)))
                    inst.operand = AccessTools.PropertyGetter(typeof(ModsConfig), nameof(ModsConfig.BiotechActive));
                yield return inst;
            }
        }
    }

    [HarmonyPatch]
    static class UpdateWorldStateWhenTickingOnly
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            // Handles relation and retaliation for polluting the world
            yield return AccessTools.DeclaredMethod(typeof(CompDissolutionEffect_Goodwill), nameof(CompDissolutionEffect_Goodwill.WorldUpdate));
            // Handles increasing/decreasing world pollution
            yield return AccessTools.DeclaredMethod(typeof(CompDissolutionEffect_Pollution), nameof(CompDissolutionEffect_Pollution.WorldUpdate));
        }

        static bool Prefix()
        {
            // In MP only allow updates from MultiplayerWorldComp:Tick()
            return Multiplayer.Client == null || AsyncWorldTimeComp.tickingWorld;
        }
    }

    [HarmonyPatch(typeof(Pawn_RecordsTracker), nameof(Pawn_RecordsTracker.ExposeData))]
    static class RecordsTrackerExposePatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            var battleActiveField =
                AccessTools.Field(typeof(Pawn_RecordsTracker), nameof(Pawn_RecordsTracker.battleActive));

            foreach (var inst in insts)
            {
                // Remove mutation of battleActive during saving which was a source of non-determinism
                if (inst.opcode == OpCodes.Stfld && inst.operand as FieldInfo == battleActiveField)
                {
                    yield return new CodeInstruction(OpCodes.Pop);
                    yield return new CodeInstruction(OpCodes.Pop);
                }
                else
                    yield return inst;
            }
        }
    }

    [HarmonyPatch(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.CheckRecalculateSocialThoughts))]
    static class DontRecalculateSocialThoughtsInInterface
    {
        static bool Prefix(SituationalThoughtHandler __instance, Pawn otherPawn)
        {
            if (Multiplayer.Client == null) return true;
            if (Multiplayer.Ticking || Multiplayer.ExecutingCmds) return true;

            // This initializer needs to always run (the method itself begins with it)
            if (!__instance.cachedSocialThoughts.TryGetValue(otherPawn, out var value))
            {
                value = new SituationalThoughtHandler.CachedSocialThoughts();
                __instance.cachedSocialThoughts.Add(otherPawn, value);
            }

            return false;
        }
    }

    [HarmonyPatch(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.AppendSocialThoughts))]
    static class DontUpdateThoughtQueryTickInInterface
    {
        private static FieldInfo queryTickField = AccessTools.Field(typeof(SituationalThoughtHandler.CachedSocialThoughts), nameof(SituationalThoughtHandler.CachedSocialThoughts.lastQueryTick));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            foreach (var inst in insts)
            {
                if (inst.opcode == OpCodes.Stfld && inst.operand as FieldInfo == queryTickField)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(DontUpdateThoughtQueryTickInInterface), nameof(NewQueryTick)));
                }

                yield return inst;
            }
        }

        private static int NewQueryTick(int ticks, SituationalThoughtHandler thoughtHandler, Pawn otherPawn)
        {
            return Multiplayer.Client == null || Multiplayer.Ticking || Multiplayer.ExecutingCmds ?
                ticks :
                thoughtHandler.cachedSocialThoughts[otherPawn].lastQueryTick;
        }
    }

    [HarmonyPatch(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.UpdateAllMoodThoughts))]
    static class DontRecalculateMoodThoughtsInInterface
    {
        static bool Prefix(SituationalThoughtHandler __instance)
        {
            if (Multiplayer.Client != null && !Multiplayer.Ticking && !Multiplayer.ExecutingCmds) return false;

            // Notify_SituationalThoughtsDirty was called
            if (__instance.thoughtsDirty)
                __instance.cachedThoughts.Clear();

            return true;
        }
    }

    // 1.7 lab (FIXES row 23, lab runs mp26b/c, mp27a-d): the per-def overload re-evaluates cached situational thoughts
    // (RecalculateState) and creates + caches missing ones (TryCreateThought) for whoever asks. Called from interface code
    // (tooltips, inspect panes, mood widgets) it changed the mood of pawns on the viewing client only (state dumps: host
    // instant mood 5 points lower than the arbiter at the same tick, an extra -5 situational thought), so mood-gated Rand
    // draws (inspirations, mental breaks) split. Outside ticks and commands it now only reads the cache.
    [HarmonyPatch(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.AppendMoodThoughts),
        new[] { typeof(ThoughtDef), typeof(List<Thought>) })]
    static class DontCreateMoodThoughtsInInterface
    {
        static bool Prefix(SituationalThoughtHandler __instance, ThoughtDef def, List<Thought> thoughts)
        {
            if (Multiplayer.Client == null || Multiplayer.Ticking || Multiplayer.ExecutingCmds) return true;

            foreach (var thought in __instance.cachedThoughts)
                if (thought.def == def && thought.Active)
                    thoughts.Add(thought);

            return false;
        }
    }

    [HarmonyPatch(typeof(SituationalThoughtHandler), nameof(SituationalThoughtHandler.Notify_SituationalThoughtsDirty))]
    static class NotifyThoughtsDirtyPatch
    {
        private static MethodInfo clearMethod =
            AccessTools.Method(typeof(List<Thought_Situational>), nameof(List<Thought_Situational>.Clear));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            foreach (var inst in insts)
            {
                if (inst.operand as MethodInfo == clearMethod)
                    yield return new CodeInstruction(OpCodes.Pop);
                else
                    yield return inst;
            }
        }
    }

    [HarmonyPatch(typeof(PawnCapacitiesHandler), nameof(PawnCapacitiesHandler.GetLevel))]
    static class PawnCapacitiesHandlerGetLevelPatch
    {
        private static readonly PawnCapacitiesHandler.CacheStatus CachedInInterface = (PawnCapacitiesHandler.CacheStatus)3;

        private static FieldInfo statusField = AccessTools.Field(typeof(PawnCapacitiesHandler.CacheElement),
            nameof(PawnCapacitiesHandler.CacheElement.status));

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            var matcher = new CodeMatcher(insts);

            // Modify cache update checking
            matcher.MatchEndForward(
                new CodeMatch(OpCodes.Ldfld, statusField),
                new CodeMatch(OpCodes.Brtrue_S)
            ).Insert(
                new CodeInstruction(OpCodes.Call,
                    AccessTools.Method(typeof(PawnCapacitiesHandlerGetLevelPatch), nameof(ShouldUpdateCache))),
                new CodeInstruction(OpCodes.Ldc_I4_0),
                new CodeInstruction(OpCodes.Ceq)
            );

            // Modify status setter
            matcher.MatchEndForward(
                new CodeMatch(OpCodes.Ldc_I4_2),
                new CodeMatch(OpCodes.Stfld, statusField)
            ).Insert(
                new CodeInstruction(OpCodes.Call,
                    AccessTools.Method(typeof(PawnCapacitiesHandlerGetLevelPatch), nameof(NewCacheStatus)))
            );

            return matcher.Instructions();
        }

        private static bool ShouldUpdateCache(PawnCapacitiesHandler.CacheStatus status)
        {
            // 1.7 lab (FIXES row 34): simulation decided positively (see StatWorkerGetValuePatch.HasValueInCache).
            return status == PawnCapacitiesHandler.CacheStatus.Uncached || (Multiplayer.Client == null || Multiplayer.Ticking || Multiplayer.ExecutingCmds) && status == CachedInInterface;
        }

        private static PawnCapacitiesHandler.CacheStatus NewCacheStatus(PawnCapacitiesHandler.CacheStatus _)
        {
            return Multiplayer.Client == null || Multiplayer.Ticking || Multiplayer.ExecutingCmds ? PawnCapacitiesHandler.CacheStatus.Cached : CachedInInterface;
        }
    }

    // Engine Wall 1A: Separate per-worker UI store for StatWorker.temporaryStatCache.
    // Replaces the legacy negative-gameTick overwrite which evicted valid simulation entries whenever UI called
    // GetStatValue(thing, true, -1) (or any shorter stale window). Simulation exclusively owns worker.temporaryStatCache;
    // UI/non-sim main-thread reads use uiStatCaches; off-thread reads (Waylith pre-draw) bypass caching cleanly.
    [HarmonyPatch(typeof(StatWorker), nameof(StatWorker.GetValue), typeof(Thing), typeof(bool), typeof(int))]
    static class StatWorkerGetValuePatch
    {
        private static readonly FieldInfo TempCacheField = AccessTools.Field(typeof(StatWorker), nameof(StatWorker.temporaryStatCache));
        private static readonly MethodInfo GetCacheMethod = AccessTools.Method(typeof(StatWorkerGetValuePatch), nameof(GetTemporaryStatCache));
        private static System.Runtime.CompilerServices.ConditionalWeakTable<StatWorker, Dictionary<Thing, StatCacheEntry>> uiStatCaches = new();

        public static void ClearUiCaches()
        {
            uiStatCaches = new System.Runtime.CompilerServices.ConditionalWeakTable<StatWorker, Dictionary<Thing, StatCacheEntry>>();
        }

        internal static void ClearUiCacheForWorker(StatWorker worker)
        {
            if (worker != null && uiStatCaches.TryGetValue(worker, out var dict))
                dict.Clear();
        }

        internal static void ClearUiCacheForThing(StatWorker worker, Thing thing)
        {
            if (worker != null && thing != null && uiStatCaches.TryGetValue(worker, out var dict))
                dict.Remove(thing);
        }

        internal static void RemoveUiCacheForWorker(StatWorker worker)
        {
            if (worker != null)
                uiStatCaches.Remove(worker);
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
        {
            int replaced = 0;
            foreach (var ci in insts)
            {
                if (ci.opcode == OpCodes.Ldfld && ci.operand as FieldInfo == TempCacheField)
                {
                    yield return new CodeInstruction(OpCodes.Call, GetCacheMethod).MoveLabelsFrom(ci).MoveBlocksFrom(ci);
                    replaced++;
                }
                else
                {
                    yield return ci;
                }
            }

            if (replaced == 0)
                Log.Error("[Multiplayer] Wall 1A: StatWorker.GetValue transpiler matched 0 temporaryStatCache loads!");
            else if (replaced != 7)
                Log.Warning($"[Multiplayer] Wall 1A: StatWorker.GetValue transpiler matched {replaced} temporaryStatCache loads (expected 7).");
        }

        private static Dictionary<Thing, StatCacheEntry> GetTemporaryStatCache(StatWorker worker)
        {
            var simCache = worker.temporaryStatCache;
            if (simCache == null)
                return null;

            var route = Util.EngineWallsCore.ResolveStatCacheRoute(
                Multiplayer.Client != null,
                UnityData.IsInMainThread,
                Multiplayer.Ticking,
                Multiplayer.ExecutingCmds,
                SimGuards.SimulatingLongEvent);

            return route switch
            {
                Util.StatCacheRoute.Sim => simCache,
                Util.StatCacheRoute.Ui => uiStatCaches.GetValue(worker, _ => new Dictionary<Thing, StatCacheEntry>()),
                _ => null
            };
        }
    }

    [HarmonyPatch(typeof(StatWorker), nameof(StatWorker.TryClearCache))]
    static class StatWorkerTryClearCacheUiPatch
    {
        static void Postfix(StatWorker __instance) => StatWorkerGetValuePatch.ClearUiCacheForWorker(__instance);
    }

    [HarmonyPatch(typeof(StatWorker), nameof(StatWorker.ClearCacheForThing))]
    static class StatWorkerClearCacheForThingUiPatch
    {
        static void Postfix(StatWorker __instance, Thing thing) => StatWorkerGetValuePatch.ClearUiCacheForThing(__instance, thing);
    }

    [HarmonyPatch(typeof(StatWorker), nameof(StatWorker.DeleteStatCache))]
    static class StatWorkerDeleteStatCacheUiPatch
    {
        static void Postfix(StatWorker __instance) => StatWorkerGetValuePatch.RemoveUiCacheForWorker(__instance);
    }

    [HarmonyPatch(typeof(GameConditionManager.MapBrightnessTracker), nameof(GameConditionManager.MapBrightnessTracker.Tick))]
    static class MapBrightnessLerpPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instr)
        {
            var patchCount = 0;

            // The method is using delta time for darkness changes,
            // which is not good for MP since it's tied to the FPS.
            var target = AccessTools.DeclaredPropertyGetter(typeof(Time), nameof(Time.deltaTime));

            foreach (var ci in instr)
            {
                if (ci.Calls(target))
                {
                    // Replace deltaTime with a constant value.
                    // We use 1/60 since 1 second at speed 1 the deltaTime
                    // should (in perfect situation) be 60 ticks.
                    ci.opcode = OpCodes.Ldc_R4;
                    ci.operand = 1f / GenTicks.TicksPerRealSecond;

                    patchCount++;
                }

                yield return ci;
            }

            const int expectedPatches = 1;
            if (patchCount != expectedPatches)
                Log.Error($"Replaced an incorrect amount of Time.deltaTime calls for GameConditionManager.MapBrightnessTracker:Tick (expected: {expectedPatches}, patched: {patchCount}). Was the original method changed?");
        }
    }

    [HarmonyPatch(typeof(UndercaveMapComponent), nameof(UndercaveMapComponent.MapComponentTick))]
    static class DeterministicUndercaveRockCollapse
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instr)
        {
            var target = MethodOf.Lambda(Rand.MTBEventOccurs);

            foreach (var ci in instr)
            {
                yield return ci;

                // Add "& false" to any call to Rand.MTBEventOccurs.
                // We'll handle those calls in our postfix.
                if (ci.Calls(target))
                {
                    yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                    yield return new CodeInstruction(OpCodes.And);
                }
            }
        }

        static void Prefix(ref bool __state)
        {
            Rand.PushState();
            __state = true;
        }

        static void Finalizer(UndercaveMapComponent __instance, bool __state, Exception __exception)
        {
            // Pop the RNG state from the prefix even on exception (Wall 3)
            if (__state)
                Rand.PopState();

            if (__exception != null)
                return;

            // Make sure the pit gate is collapsing
            if (__instance.pitGate is not { IsCollapsing: true })
                return;

            // Check if the rocks should collapse
            var mtb = UndercaveMapComponent.HoursToShakeMTBTicksCurve.Evaluate(__instance.pitGate.TicksUntilCollapse / 2500f);
            if (!Rand.MTBEventOccurs(mtb, 1, 1))
                return;

            // Since the number of RNG calls will depend on numDustEffecters argument, we need to push/pop the RNG state.
            // The RNG calls related to simulation will happen first, followed by the one determined by amount of
            // effecters - it would not be MP safe, but since it happens last it will be fine once we pop the state.
            Rand.PushState();
            try
            {
                // If not looking at the map, trigger the collapse without shake/effecters (since it's not needed for current player).
                // The call to play a sound is handled by RW itself, since it targets a specific map already.
                if (Find.CurrentMap != __instance.map)
                {
                    // Progress the RNG state, matching the RandomInRange call in other two cases
                    Rand.RangeInclusive(0, 100);
                    __instance.TriggerCollapseFX(0, 0);
                }
                // Else, follow vanilla shake/effecter rules
                else if (__instance.pitGate.CollapseStage == 1)
                    __instance.TriggerCollapseFX(UndercaveMapComponent.StageOneShakeAmount, UndercaveMapComponent.StageOneNumCollapseEffects.RandomInRange);
                else
                    __instance.TriggerCollapseFX(UndercaveMapComponent.StageTwoShakeAmount, UndercaveMapComponent.StageTwoNumCollapseEffects.RandomInRange);
            }
            finally
            {
                Rand.PopState();
            }
        }
    }

    [HarmonyPatch(typeof(MoteMaker), nameof(MoteMaker.MakeStaticMote))]
    [HarmonyPatch([typeof(Vector3), typeof(Map), typeof(ThingDef), typeof(float), typeof(bool), typeof(float)])]
    static class FixNullMotes
    {
        // Make sure that motes will (almost) always spawn. We skip based to player-specific
        // data, and instead only allow the only fully deterministic checks (location is in map bounds).
        // We skip checks to current map and current mote counter saturation, as those may vary between players.

        static void Prefix(ref bool makeOffscreen)
        {
            // Skip a call to GenView.ShouldSpawnMotesAt, forcing
            // each call to check GenGrid.InBounds instead.
            // ShouldSpawnMotesAt would check for bounds, but also
            // include a current map check as well, which we don't want.
            makeOffscreen = true;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instr)
        {
            var targetCall = AccessTools.DeclaredPropertyGetter(typeof(MoteCounter), nameof(MoteCounter.Saturated));

            foreach (var ci in instr)
            {
                yield return ci;

                // Add "& false" to any call to MoteCounter.Saturated to get a deterministic result.
                // Not a perfect solution performance-wise, but will prevent desyncs due to
                // MoteMaker.MakeStaticMote being non-deterministic without this change.
                if (ci.Calls(targetCall))
                {
                    yield return new CodeInstruction(OpCodes.Ldc_I4_0);
                    yield return new CodeInstruction(OpCodes.And);
                }
            }
        }
    }

    [HarmonyPatch(typeof(Building_BioferriteHarvester), nameof(Building_BioferriteHarvester.SpawnSetup))]
    static class AlwaysRebuildBioferriteHarvesterCables
    {
        static void Postfix(Building_BioferriteHarvester __instance)
        {
            // After reloading the game the initialize method will generally be called
            // during rendering, ensure it's called on respawning as well.
            if (!__instance.initalized)
            {
                // We need to call ExecuteWhenFinished, as it will crash otherwise.
                LongEventHandler.ExecuteWhenFinished(__instance.Initialize);
            }
        }
    }

    [HarmonyPatch(typeof(Building_Electroharvester), nameof(Building_Electroharvester.SpawnSetup))]
    static class AlwaysRebuildElectroharvesterCables
    {
        static void Postfix(Building_Electroharvester __instance)
        {
            // After reloading the game the initialize method will generally be called
            // during rendering, ensure it's called on respawning as well.
            if (!__instance.initalized)
            {
                // We need to call ExecuteWhenFinished, as it will crash otherwise.
                LongEventHandler.ExecuteWhenFinished(__instance.Initialize);
            }
        }
    }

    [HarmonyPatch(typeof(MainTabWindow), nameof(MainTabWindow.SetInitialSizeAndPosition))]
    static class MainTabWindow_NoResizingInSimulation
    {
        static bool Prefix()
        {
            return Multiplayer.Client == null || Multiplayer.InInterface;
        }
    }

    [HarmonyPatch(typeof(MainTabWindow_PawnTable), nameof(MainTabWindow_PawnTable.DoWindowContents))]
    static class MainTabWindow_ResizeIfDirty
    {
        static void Prefix(MainTabWindow_PawnTable __instance)
        {
            if (__instance.table.dirty)
                __instance.SetInitialSizeAndPosition();
        }
    }

    [HarmonyPatch(typeof(PawnsArrivalModeWorker_EmergeFromWater), nameof(PawnsArrivalModeWorker_EmergeFromWater.Arrive))]
    static class PawnsArrivalModeWorker_EmergeFromWater_FixCurrentMapUsage
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instr)
        {
            // Due to an oversight, the vanilla method is using Find.CurrentMap rather than using (Map)parms.target.
            // This causes bugs in the game, like mechanoids emerging from void/sand/random locations rather than water.
            // For us, it currently causes desyncs with multiple maps active, so we need to fix it.

            var currentMapMethod = typeof(Find).DeclaredPropertyGetter(nameof(Find.CurrentMap));
            var targetField = typeof(IncidentParms).DeclaredField(nameof(IncidentParms.target));

            var patched = 0;

            foreach (var ci in instr)
            {
                yield return ci;

                // Replace the Find.CurrentMap calls with (Map)parms.target
                if (ci.Calls(currentMapMethod))
                {
                    // Change the current instruction to load the 2nd argument (IncidentParms)
                    ci.opcode = OpCodes.Ldarg_2;
                    ci.operand = null;

                    // Load the IncidentParms.target field
                    yield return new CodeInstruction(OpCodes.Ldfld, targetField);

                    // Cast the field's value to Map
                    yield return new CodeInstruction(OpCodes.Castclass, typeof(Map));

                    patched++;
                }
            }

            const int expectedPatches = 2;
            if (patched != expectedPatches)
                Log.Error($"Patching emerge from water arrival mode failed. Expected patches: {expectedPatches}, actual patches: {patched}. There was either an issue or the bug was fixed in RimWorld itself.");
        }
    }

    // FastTileFinder.ComputeQueryJob uses Interlocked.Increment to race-fill a 50-slot result array
    // across parallel Unity Job batches. Thread scheduling differs between machines, so clients get
    // different candidate tile sets. Force single-batch execution in MP so tiles are processed in
    // tileId order, making the first 50 valid tiles consistent across all clients.
    //
    // FastTileFinder.Closest schedules the same job with its own UnityData.GetIdealBatchCount call. Each worker
    // keeps its own best result and replaces it only on a strictly smaller distance, so when two tiles tie exactly
    // the winner depends on how the range was split into batches (and so on the core count). One batch means one
    // worker slot walking the tiles in index order, and the lowest index wins every tie on every client.
    [HarmonyPatch]
    static class FastTileFinderQueryDeterminismPatch
    {
        static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var name in new[] { nameof(FastTileFinder.Query), nameof(FastTileFinder.Closest) })
            {
                // DeclaredMethod, not a name attribute: a missing method must fail loudly instead of patching nothing
                var method = AccessTools.DeclaredMethod(typeof(FastTileFinder), name);
                if (method == null)
                    throw new Exception($"FastTileFinder.{name} not found, the single-batch determinism patch cannot be applied");
                yield return method;
            }
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
        {
            var getIdealBatchCount = AccessTools.Method(typeof(UnityData), nameof(UnityData.GetIdealBatchCount));
            var getBatchCount = AccessTools.Method(typeof(FastTileFinderQueryDeterminismPatch), nameof(GetBatchCount));

            var patched = 0;

            foreach (var instr in instructions)
            {
                if (instr.Calls(getIdealBatchCount))
                {
                    yield return new CodeInstruction(OpCodes.Call, getBatchCount);
                    patched++;
                }
                else
                    yield return instr;
            }

            // Both methods schedule exactly one job through UnityData.GetIdealBatchCount in the 1.7 game.
            const int expectedPatches = 1;
            if (patched != expectedPatches)
                Log.Error($"Patching FastTileFinder.{original?.Name} to a single job batch failed. Expected patches: {expectedPatches}, actual patches: {patched}. The game changed how it schedules the job; tile search results can differ between clients until this patch is updated.");
        }

        static int GetBatchCount(int length) =>
            Multiplayer.Client != null ? Math.Max(length, 1) : UnityData.GetIdealBatchCount(length);
    }

    // 1.7 lab (FIXES row 35, lab runs mp43/mp47p): PawnApparelGenerator.allApparelPairs held the same 55,127 pairs with the
    // same prices on host and arbiter, but in a different order (the arbiter's one price-descending sort; the host's four
    // separately sorted runs). Pawn generation walks that list with Where(...).TryRandomElementByWeight, and
    // ApparelRequirementTagsMatch draws Rand inside the predicate, so the order changes the number of draws -> "Wrong random
    // state" at the first generated pawn. Whenever a multiplayer game finishes initialising (hosting reload, join point,
    // arbiter/joiner load) both generator lists are sorted with one total order: price descending (vanilla's own order), then
    // thing defName, then stuff defName.
    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    static class SortGeneratorPairsDeterministically
    {
        static void Postfix()
        {
            // lab switch row 35 (wave 2, 17 Nov): off = old behaviour
            if (Multiplayer.Client == null || LabOff.Row(35)) return;
            SortPairs(PawnApparelGenerator.allApparelPairs);
            SortPairs(PawnWeaponGenerator.allWeaponPairs);
        }

        static void SortPairs(List<ThingStuffPair> pairs) => pairs?.Sort(ComparePairs);

        static int ComparePairs(ThingStuffPair a, ThingStuffPair b)
        {
            int c = b.Price.CompareTo(a.Price);
            if (c != 0) return c;
            c = string.CompareOrdinal(a.thing?.defName, b.thing?.defName);
            if (c != 0) return c;
            return string.CompareOrdinal(a.stuff?.defName, b.stuff?.defName);
        }
    }

    // 1.7 lab (FIXES row 160, live save-state checksum run SS-A1): Pawn_AgeTracker.ExposeData resets the unsaved cachedLifeStageIndex
    // to -1 at PostLoadInit, and the first CurLifeStageIndex read after a load recalculates it and sets the SAVED lifeStageChange = true
    // (the new index differs from -1). Which code reads first is per PC: the simulation for most spawned pawns, but for a corpse or a
    // portrait only the windowed PC's renderer (SS-A1: a dead world pawn's lifeStageChange True on the host, absent on the arbiter); for
    // a living pawn the next AgeTickInterval then runs PostResolveLifeStageChange (health state check, a cache clear) on one PC only.
    // Whenever a multiplayer game finishes initialising, every pawn alive or dead reads its life stage once, in one fixed order, under a
    // pushed random state, so the flag (and the kind name it may change) is set by the same code at the same point on every PC.
    // 1.7 lab (FIXES row 165, live save-state checksum + id-caller probe, runs SS-B1 / SS-A5 / SS-A6): LetterStack.BundleLetter
    // makes its "N more letters" bundle lazily with LetterMaker.MakeLetter, which takes an id from the SAVED letter counter
    // (Verse/LetterStack.cs:32-40, decomp 4981). Only LettersOnGUI reads it, i.e. only a PC that draws letters, and the cache is
    // per LetterStack, so a drawing PC took one more id after every load: every later letter id (the archive, and Multiplayer's
    // persistent dialogs that name a letter) differed from the arbiter's. In a session the bundle letter gets id -1 and the counter
    // is put back; it is never saved or referenced by id.
    [HarmonyPatch(typeof(LetterStack), nameof(LetterStack.BundleLetter), MethodType.Getter)]
    static class BundleLetterTakesNoSavedId
    {
        static readonly AccessTools.FieldRef<LetterStack, BundleLetter> cache = AccessTools.FieldRefAccess<LetterStack, BundleLetter>("bundleLetterCache");
        static readonly AccessTools.FieldRef<UniqueIDsManager, int> nextLetterID = AccessTools.FieldRefAccess<UniqueIDsManager, int>("nextLetterID");

        static void Prefix(LetterStack __instance, out int __state)
        {
            __state = Multiplayer.Client != null && !LabOff.Row(165) && cache(__instance) == null && Find.UniqueIDsManager != null
                ? nextLetterID(Find.UniqueIDsManager) : int.MinValue;
        }

        static void Postfix(BundleLetter __result, int __state)
        {
            if (__state == int.MinValue || Find.UniqueIDsManager == null) return;
            nextLetterID(Find.UniqueIDsManager) = __state;
            if (__result != null) __result.ID = -1;
        }
    }

    // 1.7 lab (FIXES row 157 = row 79 as a class, forced-fire run SS-F1): Fire keeps its "fires on the map" count in two STATIC
    // fields (fireCount, lastFireCountUpdateTick; decomp 4981 RimWorld/Fire.cs TickInterval) and reads it to decide a simulation
    // Rand.Value (sparks when fireCount < 15). Statics outlive Multiplayer's join-point reload: after the reload the host still held
    // the count of its last pre-save tick (SS-F1 fire probe: host count=15@46132, a fresh joiner count=0@0), so a count that changed
    // after that update in the same tick would steer the draw differently per PC. Mod copies of the pattern (VGE Astrofire, VQE
    // Cryptofreeze, FireFlamework FireFrame - lane d157's statics list) use the same field names. Whenever a multiplayer game finishes
    // initialising, every such static is reset so every PC recounts on its first fire tick.
    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    static class ResetFireCountStaticsOnLoad
    {
        static List<FieldInfo> fields;

        static void Postfix()
        {
            if (Multiplayer.Client == null) return;
            fields ??= GenTypes.AllTypes
                .SelectMany(StaticFieldsOf)
                .Where(f => f.FieldType == typeof(int) && !f.IsLiteral && !f.IsInitOnly && (f.Name == "lastFireCountUpdateTick" || f.Name == "fireCount"))
                .ToList();
            foreach (var f in fields)
                f.SetValue(null, f.Name == "fireCount" ? 0 : -1);
        }

        static IEnumerable<FieldInfo> StaticFieldsOf(Type t)
        {
            try { return t.IsGenericTypeDefinition ? Array.Empty<FieldInfo>() : t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly); }
            catch { return Array.Empty<FieldInfo>(); }   // a mod type that cannot load
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    static class ResolveLifeStagesOnLoad
    {
        static void Postfix()
        {
            if (Multiplayer.Client == null) return;
            Rand.PushState();
            try
            {
                foreach (var pawn in PawnsFinder.AllMapsWorldAndTemporary_AliveOrDead)
                    _ = pawn?.ageTracker?.CurLifeStageIndex;
            }
            finally
            {
                Rand.PopState();
            }
        }
    }

    // 1.7 lab (FIXES row 261, soak c11soak_2 on C11, full-state mismatch at MP 100,100): Room keeps its stats and role in a lazy
    // cache (decomp 4982 Verse/Room.cs GetStat, Role, GetRoomRoleIfBuildingPlaced: "if (statsAndRoleDirty) UpdateRoomStatsAndRole()").
    // Item spawn/despawn dirties it, pawns and other changes in between do not, so the stored values depend on the tick of the first
    // read after a dirtying. A read from the interface (inspect pane, overlays, mod UI) on one PC filled it at another tick than the
    // first simulation read on the other PC, and a Raid tale then saved a different room impressiveness. Outside the simulation a
    // dirty room now reads a separate copy (computed by the original, reused for 0.25 s of real time); the room's own cache stays
    // dirty and untouched, so only simulation reads fill it, at the same tick on every PC.
    [HarmonyPatch]
    static class RoomStatsCacheOnlyFromSimulation
    {
        static readonly AccessTools.FieldRef<Room, bool> dirty = AccessTools.FieldRefAccess<Room, bool>("statsAndRoleDirty");
        static readonly AccessTools.FieldRef<Room, DefMap<RoomStatDef, float>> stats = AccessTools.FieldRefAccess<Room, DefMap<RoomStatDef, float>>("stats");
        static readonly AccessTools.FieldRef<Room, RoomRoleDef> role = AccessTools.FieldRefAccess<Room, RoomRoleDef>("role");
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Room, InterfaceCopy> copies = new();
        static int reported;

        class InterfaceCopy { public float time; public DefMap<RoomStatDef, float> stats; public RoomRoleDef role; }

        struct Saved { public bool active, fresh; public DefMap<RoomStatDef, float> stats; public RoomRoleDef role; }

        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Room), nameof(Room.GetStat));
            yield return AccessTools.PropertyGetter(typeof(Room), nameof(Room.Role));
            yield return AccessTools.Method(typeof(Room), nameof(Room.GetRoomRoleIfBuildingPlaced));
        }

        static void Prefix(Room __instance, out Saved __state)
        {
            __state = default;
            if (!Multiplayer.InInterface || !dirty(__instance)) return;
            __state = new Saved { active = true, stats = stats(__instance), role = role(__instance) };
            if (copies.TryGetValue(__instance, out var copy) && UnityEngine.Time.realtimeSinceStartup - copy.time < 0.25f)
            {
                // The original sees a clean cache and reads the copy
                stats(__instance) = copy.stats;
                role(__instance) = copy.role;
                dirty(__instance) = false;
                return;
            }
            // The original recomputes into a new map, never into the room's own one
            __state.fresh = true;
            stats(__instance) = null;
            if (Prefs.DevMode && reported < 3)
            {
                reported++;
                Log.Message($"Multiplayer: a room stat read outside the simulation, kept out of the room's cache (FIXES row 261):\n{Environment.StackTrace}");
            }
        }

        static void Finalizer(Room __instance, Saved __state, Exception __exception)
        {
            if (!__state.active) return;
            if (__state.fresh && __exception == null)
            {
                copies.Remove(__instance);
                copies.Add(__instance, new InterfaceCopy { time = UnityEngine.Time.realtimeSinceStartup, stats = stats(__instance), role = role(__instance) });
            }
            stats(__instance) = __state.stats;
            role(__instance) = __state.role;
            dirty(__instance) = true;
        }
    }

    // Fold 4 (FIXES row 242, supersedes MPCompat17 Moody.cs row 76; folded from SWC MoodCacheFix):
    // Need_Mood.CurInstantLevel caches lastInstantMood at lastInstantMoodCheckTick. Any read outside the synced
    // simulation (UI, Moody, RimHUD, join-point reload, long event) would poison that cache for the same tick on one PC only.
    // Pattern mirrors RoomStatsCacheOnlyFromSimulation (row 261):
    //  - Off-thread (!UnityData.IsInMainThread) checked FIRST (before static Ticking/ExecutingCmds!): returns last sim
    //    value or baseLevel with zero mutation and zero ThoughtHandler static scratch-list access.
    //  - Main-thread sim (Ticking || ExecutingCmds) runs vanilla + all mod patches untouched.
    //  - Main-thread non-sim saves (lastInstantMoodCheckTick, lastInstantMood) in Priority.First Prefix and unconditionally
    //    restores them in Priority.Last Finalizer. On a <250 ms live-UI hit (Multiplayer.InInterface), feeds the cached
    //    pre-postfix value via vanilla's fast-return path (returns true) so transpilers and postfixes (e.g. NeurolictorAura)
    //    still run exactly once with zero double-application.
    [HarmonyPatch(typeof(Need_Mood), nameof(Need_Mood.CurInstantLevel), MethodType.Getter)]
    static class MoodInstantLevelCacheOnlyFromSimulation
    {
        sealed class UiValue { public float value; public long at; public bool filled; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Need_Mood, UiValue> uiValues = new();
        const long RefreshMs = 250;

        struct Saved
        {
            public bool restore, captureUi, isUiCall;
            public UiValue ui;
            public long now;
            public int tick, curTick;
            public float value;
        }

        [HarmonyPriority(Priority.First)]
        static bool Prefix(Need_Mood __instance, ref float __result, out Saved __state)
        {
            __state = default;
            if (Multiplayer.Client == null) return true;
            if (LabOff.Row(242) || LabOff.Row(76)) return true;

            // 1. Off the main thread (Waylith parallel pre-draw): checked BEFORE static Ticking/ExecutingCmds!
            if (!UnityData.IsInMainThread)
            {
                int t = __instance.lastInstantMoodCheckTick;
                __result = t != -9999 ? __instance.lastInstantMood : (__instance.def?.baseLevel ?? 0.5f);
                return false;
            }

            // 2. Synced simulation on main thread: run vanilla + all mod patches unchanged
            if (Multiplayer.Ticking || Multiplayer.ExecutingCmds)
                return true;

            var pawn = __instance.pawn;
            if (__instance.thoughts == null || pawn?.health?.hediffSet == null || __instance.def == null)
                return true;

            int curTick = Find.TickManager?.TicksGame ?? -9999;
            int prevTick = __instance.lastInstantMoodCheckTick;
            float prevVal = __instance.lastInstantMood;

            // 3. Simulation already filled this tick's cache: let real getter fast-return (writes nothing)
            if (prevTick == curTick)
                return true;

            // 4. Non-sim main-thread read: save cache fields for Finalizer restore
            bool inUi = Multiplayer.InInterface;
            __state = new Saved
            {
                restore = true,
                isUiCall = inUi,
                tick = prevTick,
                curTick = curTick,
                value = prevVal
            };

            if (inUi)
            {
                var ui = uiValues.GetValue(__instance, _ => new UiValue());
                long now = Environment.TickCount64;
                if (ui.filled && now - ui.at < RefreshMs)
                {
                    __instance.lastInstantMoodCheckTick = curTick;
                    __instance.lastInstantMood = ui.value;
                    return true;
                }
                __state.captureUi = true;
                __state.ui = ui;
                __state.now = now;
            }

            return true;
        }

        [HarmonyPriority(Priority.Last)]
        static Exception Finalizer(Need_Mood __instance, ref float __result, Saved __state, Exception __exception)
        {
            if (!__state.restore) return __exception;

            int afterTick = __instance.lastInstantMoodCheckTick;
            float afterVal = __instance.lastInstantMood;
            __instance.lastInstantMoodCheckTick = __state.tick;
            __instance.lastInstantMood = __state.value;

            if (__exception == null)
            {
                // Only cache when the getter actually computed for curTick (protects against another prefix short-circuiting)
                if (__state.captureUi && __state.ui != null && afterTick == __state.curTick)
                {
                    __state.ui.value = afterVal;
                    __state.ui.at = __state.now;
                    __state.ui.filled = true;
                }
                return null;
            }

            if (__state.isUiCall)
            {
                Log.ErrorOnce("[Multiplayer] row 242: a mood read for the interface threw (shown once): " + __exception,
                    __exception.GetType().Name.GetHashCode() ^ 0x5EA22);
                float fallback = __state.tick != -9999 ? __state.value : (__instance.def?.baseLevel ?? 0.5f);
                if (__state.ui != null)
                {
                    if (!__state.ui.filled) __state.ui.value = fallback;
                    __state.ui.at = __state.now;
                    __state.ui.filled = true;
                    __result = __state.ui.value;
                }
                else
                {
                    __result = fallback;
                }
                return null;
            }

            return __exception;
        }
    }

}
