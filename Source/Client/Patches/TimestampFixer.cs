using System;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace Multiplayer.Client.Patches;

public static class TimestampFixer
{
    delegate ref int FieldGetter<in T>(T obj) where T : IExposable;

    private static Dictionary<Type, List<FieldGetter<IExposable>>> timestampFields = new();

    private static void Add<T>(FieldGetter<T> t) where T : IExposable
    {
        timestampFields.GetOrAddNew(typeof(T)).Add(obj => ref t((T)obj));
    }

    static TimestampFixer()
    {
        Add((Pawn_MindState mind) => ref mind.canSleepTick);
        Add((Pawn_MindState mind) => ref mind.canLovinTick);
        Add((Pawn_GuestTracker guest) => ref guest.ticksWhenAllowedToEscapeAgain);
        Add((Pawn_GuestTracker guest) => ref guest.lastPrisonBreakTicks);
    }

    public static int? currentOffset;
    private static HashSet<Ability> adjustedAbilities;

    public static void FixPawn(Pawn p, Map oldMap, Map newMap)
    {
        if (p == null || p.Destroyed || p.Discarded)
            return;

        var oldTime = oldMap?.AsyncTime().mapTicks ?? Multiplayer.AsyncWorldTime.worldTicks;
        var newTime = newMap?.AsyncTime().mapTicks ?? Multiplayer.AsyncWorldTime.worldTicks;
        if (oldTime == newTime)
            return;

        var offset = newTime - oldTime;
        currentOffset = offset;
        adjustedAbilities = new HashSet<Ability>();

        MpLog.Debug($"Fixing pawn timestamps for {p} moving from {oldMap?.ToString() ?? "World"}:{oldTime} to {newMap?.ToString() ?? "World"}:{newTime}");

        try
        {
            // Auxiliary save which is used to visit the pawn's data
            Scribe.saver.DebugOutputFor(p);

            // Ideology role abilities live on Precept_Role (in Ideo) rather than Pawn_AbilityTracker, so adjust them too.
            if (ModsConfig.IdeologyActive)
            {
                var roleAbilities = p.Ideo?.GetRole(p)?.AbilitiesFor(p);
                if (roleAbilities != null)
                {
                    for (int i = 0; i < roleAbilities.Count; i++)
                    {
                        var ab = roleAbilities[i];
                        if (ab != null && ab.inCooldown && adjustedAbilities.Add(ab))
                            ab.cooldownEndTick += offset;
                    }
                }
            }
        }
        finally
        {
            currentOffset = null;
            adjustedAbilities = null;
        }
    }

    public static void ProcessExposable(IExposable exposable)
    {
        if (timestampFields.TryGetValue(exposable.GetType(), out var fieldGetters))
            foreach (var del in fieldGetters)
                del(exposable) += currentOffset!.Value;

        if (exposable is Ability ability && ability.inCooldown && (adjustedAbilities == null || adjustedAbilities.Add(ability)))
            ability.cooldownEndTick += currentOffset!.Value;
    }
}

[HarmonyPatch(typeof(DebugLoadIDsSavingErrorsChecker), nameof(DebugLoadIDsSavingErrorsChecker.RegisterDeepSaved))]
static class RegisterDeepSaved_ProcessExposable
{
    static void Prefix(object obj)
    {
        if (TimestampFixer.currentOffset != null && obj is IExposable exposable)
            TimestampFixer.ProcessExposable(exposable);
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.DeSpawn))]
static class PawnDespawn_RememberMap
{
    static void Prefix(Pawn __instance)
    {
        if (Multiplayer.Client == null) return;
        // FIXES row 592: guard null pawn/map and missing comp (e.g. pawn stripped of comps)
        if (!LabOff.Row(592))
        {
            if (__instance == null || __instance.Map == null) return;
            var comp = MultiplayerPawnComp.GetOrAdd(__instance);
            if (comp == null) return;
            comp.lastMap = __instance.Map.uniqueID;
            return;
        }
        __instance.GetComp<MultiplayerPawnComp>().lastMap = __instance.Map.uniqueID;
    }
}

[HarmonyPatch(typeof(WorldPawns), nameof(WorldPawns.RemovePawn))]
static class WorldPawnsRemovePawn_RememberTick
{
    static void Prefix(Pawn p)
    {
        if (Multiplayer.Client == null) return;
        if (!LabOff.Row(592))
        {
            if (p == null) return;
            var comp = MultiplayerPawnComp.GetOrAdd(p);
            if (comp == null) return;
            comp.worldPawnRemoveTick = Multiplayer.AsyncWorldTime.worldTicks;
            return;
        }
        p.GetComp<MultiplayerPawnComp>().worldPawnRemoveTick = Multiplayer.AsyncWorldTime.worldTicks;
    }
}

[HarmonyPatch(typeof(Pawn), nameof(Pawn.SpawnSetup))]
static class PawnSpawn_FixTimestamp
{
    static void Postfix(Pawn __instance)
    {
        if (Multiplayer.Client == null) return;
        if (__instance.Map == null) return;

        MultiplayerPawnComp comp;
        if (!LabOff.Row(592))
        {
            comp = MultiplayerPawnComp.TryGet(__instance);
            if (comp == null) return;
        }
        else
        {
            comp = __instance.GetComp<MultiplayerPawnComp>();
        }

        if (comp.worldPawnRemoveTick != -1)
        {
            TimestampFixer.FixPawn(__instance, null, __instance.Map);
            comp.worldPawnRemoveTick = -1;
        }
    }
}

[HarmonyPatch(typeof(WorldPawns), nameof(WorldPawns.AddPawn))]
static class WorldPawnsAddPawn_FixTimestamp
{
    static void Prefix(Pawn p)
    {
        if (Multiplayer.Client == null) return;

        if (!LabOff.Row(592))
        {
            var comp = MultiplayerPawnComp.TryGet(p);
            if (comp == null) return;
            var lastMap = comp.lastMap;
            if (lastMap != -1)
            {
                TimestampFixer.FixPawn(p, Find.Maps.FirstOrDefault(m => m.uniqueID == lastMap), null);
                comp.lastMap = -1;
            }
            return;
        }

        var oldLastMap = p.GetComp<MultiplayerPawnComp>().lastMap;
        if (oldLastMap != -1)
        {
            TimestampFixer.FixPawn(p, Find.Maps.FirstOrDefault(m => m.uniqueID == oldLastMap), null);
            p.GetComp<MultiplayerPawnComp>().lastMap = -1;
        }
    }
}
