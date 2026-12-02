using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.Client.AsyncTime;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Verse;

namespace Multiplayer.Client.Factions;

/// <summary>
/// Wave 1 multifaction goodwill, wastepack dissolution, proximity UI, and orbital trader isolation patches:
/// A3, A4, A5, A9, A10, A19, A20, A27, A30.
/// Note: GetNaturalGoodwillPatch / GetMaxGoodwillPatch in MultifactionPatches.cs:400-416 remain untouched (F1/A7 hard veto).
/// </summary>
internal static class GoodwillPatches
{
    private static readonly List<GoodwillSituationManager.CachedSituation> EmptySituations = new();

    private static bool IsMultifactionActive =>
        Multiplayer.Client != null && Multiplayer.GameComp is { multifaction: true };

    internal static bool IsPlayerOrNullFaction(Faction f) => f == null || f.IsPlayer;

    // A9: Prevent Recalculate(Faction, bool) from running CheckHostilityChanged on player-vs-player pairs
    // (PlayerFactionsHaveGoodwill makes IsPlayer factions report HasGoodwill == true).
    [HarmonyPatch(typeof(GoodwillSituationManager), nameof(GoodwillSituationManager.Recalculate),
        new[] { typeof(Faction), typeof(bool) })]
    static class SkipPlayerPairsInGoodwillRecalculate
    {
        static bool Prefix(Faction other)
        {
            if (!IsMultifactionActive) return true;
            if (other == null || other.IsPlayer) return false;
            return true;
        }
    }

    // A9 + A10:
    // - A9: Return shared empty list for null/player factions (avoids Log.Error and GetExplanation NRE).
    // - A10: Under Multiplayer.InInterface on a cold cache miss, compute into a temporary list via the 2-arg
    //   Recalculate(other, tmp) without mutating cachedData or calling CheckHostilityChanged.
    [HarmonyPatch(typeof(GoodwillSituationManager), nameof(GoodwillSituationManager.GetSituations),
        new[] { typeof(Faction) })]
    static class GoodwillGetSituationsIsolationPatch
    {
        static bool Prefix(
            GoodwillSituationManager __instance,
            Faction other,
            ref List<GoodwillSituationManager.CachedSituation> __result)
        {
            if (!IsMultifactionActive) return true;

            if (other == null || other.IsPlayer)
            {
                __result = EmptySituations;
                return false;
            }

            if (Multiplayer.InInterface && !__instance.cachedData.ContainsKey(other))
            {
                var tmp = new List<GoodwillSituationManager.CachedSituation>();
                __instance.Recalculate(other, tmp);
                __result = tmp;
                return false;
            }

            return true;
        }
    }

    // A4: Suppress vanilla single-player GoodwillManagerTick in multifaction (run per real player in A5).
    [HarmonyPatch(typeof(GoodwillSituationManager), nameof(GoodwillSituationManager.GoodwillManagerTick))]
    static class SuppressVanillaGoodwillManagerTick
    {
        static bool Prefix() => !IsMultifactionActive;
    }

    // A4: Suppress vanilla shared-timer CheckReachNaturalGoodwill in multifaction (run per (player, npc) in A5).
    [HarmonyPatch(typeof(Faction), nameof(Faction.CheckReachNaturalGoodwill))]
    static class SuppressVanillaCheckReachNaturalGoodwill
    {
        static bool Prefix() => !IsMultifactionActive;
    }

    // A3: Prune per-player natural goodwill timer entries when a temporary faction is removed.
    [HarmonyPatch(typeof(FactionManager), nameof(FactionManager.Remove))]
    static class PruneGoodwillTimersOnFactionRemove
    {
        static void Postfix(Faction faction)
        {
            if (Multiplayer.Client == null || faction == null) return;
            var worldComp = Multiplayer.WorldComp;
            if (worldComp == null) return;
            GoodwillDriftCore.PruneFaction(worldComp.naturalGoodwillTimers, faction.loadID);
        }
    }

    // A5: Run GoodwillSituationManager.RecalculateAll (% 1000) and per-player natural goodwill drift
    // across all real player factions in ascending loadID order via FactionRepeater.Template (try/catch poison/finally).
    // Returns true so vanilla FactionManagerTick still runs kidnapped, predatorThreats, ShouldHaveLeader, and toRemove once.
    // Note: Periodic proximity goodwill ticks (A6) remain deferred.
    [HarmonyPatch(typeof(FactionManager), nameof(FactionManager.FactionManagerTick))]
    static class MultifactionFactionManagerGoodwillTick
    {
        static bool ignore;

        static bool Prefix(FactionManager __instance)
        {
            if (!IsMultifactionActive) return true;
            var worldComp = Multiplayer.WorldComp;
            if (worldComp == null) return true;

            int ticksGame = Find.TickManager.TicksGame;
            FactionRepeater.Template(
                worldComp.factionData,
                _ => TickRealPlayerGoodwill(__instance, worldComp, ticksGame),
                null,
                ref ignore);

            return true;
        }

        private static void TickRealPlayerGoodwill(
            FactionManager manager,
            MultiplayerWorldComp worldComp,
            int ticksGame)
        {
            var player = Faction.OfPlayer;
            if (player == null || !player.IsPlayer || player == worldComp.spectatorFaction)
                return;

            if (ticksGame % 1000 == 0)
                manager.goodwillSituationManager.RecalculateAll(canSendHostilityChangedLetter: true);

            var factions = manager.AllFactionsListForReading;
            for (int i = 0; i < factions.Count; i++)
            {
                var npc = factions[i];
                if (npc == null || npc.IsPlayer || !npc.HasGoodwill || npc.def.permanentEnemy)
                    continue;

                int baseGoodwill = npc.BaseGoodwillWith(player);
                int naturalGoodwill = npc.NaturalGoodwill;
                int delta = GoodwillDriftCore.StepNaturalGoodwillTimer(
                    worldComp.naturalGoodwillTimers,
                    player.loadID,
                    npc.loadID,
                    baseGoodwill,
                    naturalGoodwill);

                if (delta != 0)
                {
                    npc.TryAffectGoodwillWith(
                        player,
                        delta,
                        canSendMessage: true,
                        canSendHostilityLetter: !npc.temporary,
                        reason: HistoryEventDefOf.ReachNaturalGoodwill);
                }
            }
        }
    }

    // A19: Exclude ALL player settlements (not only Faction.OfPlayer) in CompDissolutionEffect_Goodwill.TryGetAffectedSettlement
    // so non-hidden player settlements cannot receive PvP wastepack goodwill penalties or broken PollutionRaid quests.
    [HarmonyPatch(typeof(CompDissolutionEffect_Goodwill), nameof(CompDissolutionEffect_Goodwill.TryGetAffectedSettlement))]
    static class WastepackAffectedSettlementSkipAllPlayers
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            ReplaceOfPlayerComparisonsWithIsPlayer(instructions, expectedReplacements: 2, "CompDissolutionEffect_Goodwill.TryGetAffectedSettlement");
    }

    // A30: Exclude ALL player settlements (not only Faction.OfPlayer) in SettlementProximityGoodwillUtility.AppendProximityGoodwillOffsets
    // so Settle-confirm UI does not warn about settling near a co-op teammate's base.
    [HarmonyPatch(typeof(SettlementProximityGoodwillUtility), nameof(SettlementProximityGoodwillUtility.AppendProximityGoodwillOffsets))]
    static class ProximityGoodwillSkipAllPlayers
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            ReplaceOfPlayerComparisonsWithIsPlayer(instructions, expectedReplacements: 1, "SettlementProximityGoodwillUtility.AppendProximityGoodwillOffsets");
    }

    private static IEnumerable<CodeInstruction> ReplaceOfPlayerComparisonsWithIsPlayer(
        IEnumerable<CodeInstruction> instructions,
        int expectedReplacements,
        string targetName)
    {
        var ofPlayerGetter = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        var isPlayerHelper = AccessTools.Method(typeof(GoodwillPatches), nameof(IsPlayerOrNullFaction));
        var codes = new List<CodeInstruction>(instructions);
        int replaced = 0;

        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].Calls(ofPlayerGetter) && i + 1 < codes.Count)
            {
                var next = codes[i + 1];
                if (next.opcode == OpCodes.Beq || next.opcode == OpCodes.Beq_S)
                {
                    var callInst = new CodeInstruction(OpCodes.Call, isPlayerHelper);
                    callInst.MoveLabelsFrom(codes[i]);
                    callInst.MoveBlocksFrom(codes[i]);
                    yield return callInst;

                    var branchInst = new CodeInstruction(
                        next.opcode == OpCodes.Beq_S ? OpCodes.Brtrue_S : OpCodes.Brtrue,
                        next.operand);
                    branchInst.MoveLabelsFrom(next);
                    branchInst.MoveBlocksFrom(next);
                    yield return branchInst;

                    replaced++;
                    i++;
                    continue;
                }
                if (next.opcode == OpCodes.Bne_Un || next.opcode == OpCodes.Bne_Un_S)
                {
                    var callInst = new CodeInstruction(OpCodes.Call, isPlayerHelper);
                    callInst.MoveLabelsFrom(codes[i]);
                    callInst.MoveBlocksFrom(codes[i]);
                    yield return callInst;

                    var branchInst = new CodeInstruction(
                        next.opcode == OpCodes.Bne_Un_S ? OpCodes.Brfalse_S : OpCodes.Brfalse,
                        next.operand);
                    branchInst.MoveLabelsFrom(next);
                    branchInst.MoveBlocksFrom(next);
                    yield return branchInst;

                    replaced++;
                    i++;
                    continue;
                }
                if (next.opcode == OpCodes.Ceq)
                {
                    var callInst = new CodeInstruction(OpCodes.Call, isPlayerHelper);
                    callInst.MoveLabelsFrom(codes[i]);
                    callInst.MoveBlocksFrom(codes[i]);
                    yield return callInst;

                    replaced++;
                    i++;
                    continue;
                }
            }

            yield return codes[i];
        }

        if (replaced != expectedReplacements)
            Log.Error($"[Multiplayer] {targetName} transpiler replaced {replaced} OfPlayer check(s), expected {expectedReplacements}");
    }

    // A20: In asyncTime, run wastepack retaliation CanRun + GenerateQuestAndMakeAvailable on the target map's clock
    // (saving/restoring AsyncTimeComp.tickingMap like StorytellerPatches.cs:87-138); skip clock push if map is null.
    [HarmonyPatch(typeof(CompDissolutionEffect_Goodwill), nameof(CompDissolutionEffect_Goodwill.TriggerRetaliationEvent))]
    static class WastepackRetaliationMapClockPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var canRun = AccessTools.Method(typeof(QuestScriptDef), nameof(QuestScriptDef.CanRun),
                new[] { typeof(Slate), typeof(IIncidentTarget) });
            var genQuest = AccessTools.Method(typeof(QuestUtility), nameof(QuestUtility.GenerateQuestAndMakeAvailable),
                new[] { typeof(QuestScriptDef), typeof(Slate) });

            var canRunWrapper = AccessTools.Method(typeof(WastepackRetaliationMapClockPatch), nameof(CanRunOnMapClock));
            var genQuestWrapper = AccessTools.Method(typeof(WastepackRetaliationMapClockPatch), nameof(GenerateQuestOnMapClock));

            int replacedCanRun = 0;
            int replacedGen = 0;

            foreach (var inst in instructions)
            {
                if (inst.Calls(canRun))
                {
                    var repl = new CodeInstruction(OpCodes.Call, canRunWrapper);
                    repl.MoveLabelsFrom(inst);
                    repl.MoveBlocksFrom(inst);
                    yield return repl;
                    replacedCanRun++;
                }
                else if (inst.Calls(genQuest))
                {
                    var repl = new CodeInstruction(OpCodes.Call, genQuestWrapper);
                    repl.MoveLabelsFrom(inst);
                    repl.MoveBlocksFrom(inst);
                    yield return repl;
                    replacedGen++;
                }
                else
                {
                    yield return inst;
                }
            }

            if (replacedCanRun != 1 || replacedGen != 1)
                Log.Error($"[Multiplayer] TriggerRetaliationEvent transpiler mismatch: CanRun={replacedCanRun}, GenerateQuest={replacedGen}");
        }

        private static bool CanRunOnMapClock(QuestScriptDef script, Slate slate, IIncidentTarget target)
        {
            if (Multiplayer.Client == null || Multiplayer.GameComp is not { asyncTime: true } || target is not Map map)
                return script.CanRun(slate, target);

            var asyncTime = map.AsyncTime();
            if (asyncTime == null || AsyncTimeComp.tickingMap == map)
                return script.CanRun(slate, target);

            var prev = AsyncTimeComp.tickingMap;
            AsyncTimeComp.tickingMap = map;
            asyncTime.PreContext();
            try
            {
                return script.CanRun(slate, target);
            }
            finally
            {
                asyncTime.PostContext();
                AsyncTimeComp.tickingMap = prev;
            }
        }

        private static Quest GenerateQuestOnMapClock(QuestScriptDef root, Slate slate)
        {
            if (Multiplayer.Client == null || Multiplayer.GameComp is not { asyncTime: true })
                return QuestUtility.GenerateQuestAndMakeAvailable(root, slate);

            var map = slate?.Get<Map>("map");
            var asyncTime = map?.AsyncTime();
            if (asyncTime == null || AsyncTimeComp.tickingMap == map)
                return QuestUtility.GenerateQuestAndMakeAvailable(root, slate);

            var prev = AsyncTimeComp.tickingMap;
            AsyncTimeComp.tickingMap = map;
            asyncTime.PreContext();
            try
            {
                return QuestUtility.GenerateQuestAndMakeAvailable(root, slate);
            }
            finally
            {
                asyncTime.PostContext();
                AsyncTimeComp.tickingMap = prev;
            }
        }
    }

    // A27: In Faction.Notify_RelationKindChanged, when removing orbital trade ships on becoming hostile,
    // skip maps owned by a real player other than `other`.
    [HarmonyPatch(typeof(Faction), nameof(Faction.Notify_RelationKindChanged))]
    static class OrbitalTraderHostilityMapFilterPatch
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var removeAllShips = AccessTools.Method(typeof(PassingShipManager), nameof(PassingShipManager.RemoveAllShipsOfFaction),
                new[] { typeof(Faction) });
            var helper = AccessTools.Method(typeof(OrbitalTraderHostilityMapFilterPatch), nameof(RemoveAllShipsIfMapOwned));
            int replaced = 0;

            foreach (var inst in instructions)
            {
                if (inst.Calls(removeAllShips))
                {
                    var loadOther = new CodeInstruction(OpCodes.Ldarg_1);
                    loadOther.MoveLabelsFrom(inst);
                    loadOther.MoveBlocksFrom(inst);
                    yield return loadOther;
                    yield return new CodeInstruction(OpCodes.Call, helper);
                    replaced++;
                }
                else
                {
                    yield return inst;
                }
            }

            if (replaced != 1)
                Log.Error($"[Multiplayer] Faction.Notify_RelationKindChanged transpiler replaced {replaced} RemoveAllShipsOfFaction call(s), expected 1");
        }

        private static void RemoveAllShipsIfMapOwned(PassingShipManager manager, Faction faction, Faction other)
        {
            if (IsMultifactionActive && manager?.map != null && other != null)
            {
                var mapOwner = manager.map.ParentFaction;
                var spectatorId = Multiplayer.WorldComp?.spectatorFaction?.loadID ?? int.MinValue;
                if (GoodwillDriftCore.ShouldPreserveOrbitalShipsOnMap(
                    multifaction: true,
                    mapOwnerFactionId: mapOwner?.loadID,
                    mapOwnerIsPlayer: mapOwner is { IsPlayer: true },
                    spectatorFactionId: spectatorId,
                    changedPlayerFactionId: other.loadID))
                {
                    return;
                }
            }

            manager.RemoveAllShipsOfFaction(faction);
        }
    }
}
