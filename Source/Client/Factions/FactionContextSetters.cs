using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using System;
using System.Collections.Generic;
using Verse;

namespace Multiplayer.Client.Factions;

// FIXES row 418: the caravan / map gen / gravship setters below swap the faction's world data (storyWatcher, history, research...)
// together with ofPlayer, as FactionExtensions.PushFaction does. The bare FactionContext.Push changed only ofPlayer, so on a PC of
// another faction Find.StoryWatcher stayed that PC's own and Pawn.SpawnSetup raised the wrong faction's greatestPopulation.
// -mplaboff=418 restores the bare push (lab control arm).
// FIXES row 450: in single player (Multiplayer.game == null) PushFaction/PopFaction read Multiplayer.WorldComp, whose getter
// (game.worldComp) throws NullReferenceException; there is no world comp to swap, so the bare FactionContext push/pop (the pre-row-418
// behaviour) is used. -mplaboff=450 restores the crash (lab control arm).
static class CaravanFactionScope
{
    static bool NoMpGame() => Multiplayer.game == null && !LabOff.Row(450);

    public static void Push(Faction faction)
    {
        if (!LabOff.Row(418) && !NoMpGame()) FactionExtensions.PushFaction(null, faction);
        else FactionContext.Push(faction);
    }

    public static void Pop()
    {
        if (!LabOff.Row(418) && !NoMpGame()) FactionExtensions.PopFaction();
        else FactionContext.Pop();
    }
}

[HarmonyPatch(typeof(SettlementUtility), nameof(SettlementUtility.AttackNow))]
static class AttackNowPatch
{
    static void Prefix(Caravan caravan)
    {
        CaravanFactionScope.Push(caravan.Faction);
    }

    static void Finalizer()
    {
        CaravanFactionScope.Pop();
    }
}

[HarmonyPatch(typeof(GetOrGenerateMapUtility), nameof(GetOrGenerateMapUtility.GetOrGenerateMap), [typeof(PlanetTile), typeof(IntVec3), typeof(WorldObjectDef), typeof(IEnumerable<GenStepWithParams>), typeof(bool)])]
static class MapGenFactionPatch
{
    static void Prefix(PlanetTile tile)
    {
        Faction factionToSet = GetFactionAt(tile);

        if (Multiplayer.Client != null && factionToSet == null)
            Log.Warning($"Couldn't set the faction context for map gen at {tile.tileId}: no world object and no stored faction.");

        CaravanFactionScope.Push(factionToSet);
    }

    private static Faction GetFactionAt(PlanetTile tile)
    {
        var worldObjectsHolder = Find.WorldObjects;

        var mapParent = worldObjectsHolder.MapParentAt(tile);
        if (mapParent != null && mapParent.Faction is { IsPlayer: true })
            return mapParent.Faction;

        // FIXES row 417: first caravan of ANY player faction on the tile, in Caravans order (same on every PC); the old lookup only saw this PC's own faction.
        var caravan = !LabOff.Row(417) ? worldObjectsHolder.Caravans.Find(c => c.Tile == tile && c.Faction is { IsPlayer: true }) : worldObjectsHolder.PlayerControlledCaravanAt(tile);
        if (caravan != null)
            return caravan.Faction;

        var transporters = worldObjectsHolder.TravellingTransporters.Find(t => t.destinationTile == tile && t.Faction is { IsPlayer: true });
        if (transporters != null)
            return transporters.Faction;

        var gravship = worldObjectsHolder.AllWorldObjects.Find(t => t is Gravship g && g.destinationTile == tile && t.Faction is { IsPlayer: true });
        if (gravship != null)
            return gravship.Faction;

        return TileFactionContext.GetFactionForTile(tile);
    }

    static void Finalizer()
    {
        CaravanFactionScope.Pop();
    }
}

[HarmonyPatch(typeof(CaravanEnterMapUtility), nameof(CaravanEnterMapUtility.Enter), new[] { typeof(Caravan), typeof(Map), typeof(Func<Pawn, IntVec3>), typeof(CaravanDropInventoryMode), typeof(bool) })]
static class CaravanEnterFactionPatch
{
    static void Prefix(Caravan caravan)
    {
        CaravanFactionScope.Push(caravan.Faction);
    }

    static void Finalizer()
    {
        CaravanFactionScope.Pop();
    }
}

[HarmonyPatch(typeof(WealthWatcher), nameof(WealthWatcher.ForceRecount))]
static class WealthRecountFactionPatch
{
    static void Prefix(WealthWatcher __instance)
    {
        FactionContext.Push(__instance.map.ParentFaction);
    }

    static void Finalizer()
    {
        FactionContext.Pop();
    }
}

[HarmonyPatch(typeof(FactionIdeosTracker), nameof(FactionIdeosTracker.RecalculateIdeosBasedOnPlayerPawns))]
static class RecalculateFactionIdeosContext
{
    static void Prefix(FactionIdeosTracker __instance)
    {
        FactionContext.Push(__instance.faction);
    }

    static void Finalizer()
    {
        FactionContext.Pop();
    }
}

[HarmonyPatch(typeof(Bill), nameof(Bill.ValidateSettings))]
static class BillValidateSettingsPatch
{
    static void Prefix(Bill __instance)
    {
        if (Multiplayer.Client == null) return;
        FactionContext.Push(__instance.pawnRestriction?.Faction); // todo HostFaction, SlaveFaction?
    }

    static void Finalizer()
    {
        if (Multiplayer.Client == null) return;
        FactionContext.Pop();
    }
}

[HarmonyPatch(typeof(Bill_Production), nameof(Bill_Production.ValidateSettings))]
static class BillProductionValidateSettingsPatch
{
    static void Prefix(Bill_Production __instance, ref Map __state)
    {
        if (Multiplayer.Client == null) return;

        if (__instance.Map != null && __instance.billStack?.billGiver is Thing { Faction: { } faction })
        {
            __instance.Map.PushFaction(faction);
            __state = __instance.Map;
        }
    }

    static void Finalizer(Map __state)
    {
        __state?.PopFaction();
    }
}

[HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.ArriveNewMap))]
static class GravshipArriveNewMapFactionPatch
{
    static void Prefix(Gravship gravship)
    {
        CaravanFactionScope.Push(gravship.Faction);
    }

    static void Finalizer()
    {
        CaravanFactionScope.Pop();
    }
}

// Clean up after map generation is complete
[HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
static class CleanupTileFactionContext
{
    static void Finalizer(MapParent parent)
    {
        if (parent != null)
            TileFactionContext.ClearTile(parent.Tile);
    }
}

// MP-1: Push the map's owning player faction (or spectator fallback) during Map.FinalizeLoading in multifaction MP
// so loaded buildings/things initialize under the map's owner rather than the loading client's faction.
[HarmonyPatch(typeof(Map), nameof(Map.FinalizeLoading))]
static class MapFinalizeLoadingFactionPatch
{
    [HarmonyPriority(MpPriority.MpFirst)]
    static void Prefix(Map __instance, out bool __state)
    {
        __state = false;
        if (Multiplayer.Client == null || Multiplayer.game?.gameComp is not { multifaction: true } || __instance == null)
            return;

        Faction target = __instance.ParentFaction is { IsPlayer: true }
            ? __instance.ParentFaction
            : Multiplayer.game?.worldComp?.spectatorFaction;
        if (target != null && __instance.MpComp()?.factionData?.ContainsKey(target.loadID) == true)
        {
            __instance.PushFaction(target, force: true);
            __state = true;
        }
    }

    [HarmonyPriority(MpPriority.MpLast)]
    static void Finalizer(Map __instance, bool __state)
    {
        if (__state)
            __instance.PopFaction();
    }
}

// MP-1: Push a player-owned MapParent's faction during MapParent.FinalizeLoading in multifaction MP.
[HarmonyPatch(typeof(MapParent), nameof(MapParent.FinalizeLoading))]
static class MapParentFinalizeLoadingFactionPatch
{
    struct State
    {
        public bool pushed;
        public Map map;
    }

    [HarmonyPriority(MpPriority.MpFirst)]
    static void Prefix(MapParent __instance, out State __state)
    {
        __state = default;
        if (Multiplayer.Client == null || Multiplayer.game?.gameComp is not { multifaction: true })
            return;
        if (__instance?.Faction is not { IsPlayer: true } faction)
            return;

        var map = __instance.Map;
        if (map == null || map.MpComp()?.factionData?.ContainsKey(faction.loadID) == true)
        {
            map.PushFaction(faction, force: true);
            __state = new State { pushed = true, map = map };
        }
    }

    [HarmonyPriority(MpPriority.MpLast)]
    static void Finalizer(State __state)
    {
        if (__state.pushed)
            __state.map.PopFaction();
    }
}
