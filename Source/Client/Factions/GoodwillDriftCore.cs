#nullable enable
using System;
using System.Collections.Generic;

namespace Multiplayer.Client.Factions;

/// <summary>
/// Pure-C# multifaction goodwill drift, wastepack settlement filter, and orbital ship filter logic.
/// Shared by Multiplayer.Client and pure-.NET NUnit tests (no RimWorld runtime types).
/// </summary>
public static class GoodwillDriftCore
{
    public const int NaturalGoodwillTimerInterval = 3_000_000;
    public const int NaturalGoodwillTolerance = 50;
    public const int NaturalGoodwillMaxStep = 10;

    public static long PackPair(int playerFactionId, int npcFactionId) =>
        ((long)playerFactionId << 32) | (uint)npcFactionId;

    public static (int playerFactionId, int npcFactionId) UnpackPair(long key) =>
        ((int)(key >> 32), (int)(uint)key);

    /// <summary>
    /// Advances a single (playerFaction, npcFaction) natural goodwill timer by one world tick,
    /// mirroring vanilla Faction.CheckReachNaturalGoodwill (RimWorld/Faction.cs:356-388) independently per player.
    /// Returns the goodwill delta to apply (0 if no step occurred).
    /// </summary>
    public static int StepNaturalGoodwillTimer(
        Dictionary<long, int> timers,
        int playerFactionId,
        int npcFactionId,
        int baseGoodwill,
        int naturalGoodwill)
    {
        long key = PackPair(playerFactionId, npcFactionId);
        int min = naturalGoodwill - NaturalGoodwillTolerance;
        int max = naturalGoodwill + NaturalGoodwillTolerance;

        if (baseGoodwill >= min && baseGoodwill <= max)
        {
            timers.Remove(key);
            return 0;
        }

        timers.TryGetValue(key, out int timer);
        timer++;

        if (timer < NaturalGoodwillTimerInterval)
        {
            timers[key] = timer;
            return 0;
        }

        timers.Remove(key);
        if (baseGoodwill < min)
            return Math.Min(NaturalGoodwillMaxStep, min - baseGoodwill);

        return -Math.Min(NaturalGoodwillMaxStep, baseGoodwill - max);
    }

    /// <summary>
    /// Removes all timer entries referencing the removed faction as either player or NPC (A3).
    /// </summary>
    public static int PruneFaction(Dictionary<long, int>? timers, int factionId)
    {
        if (timers == null || timers.Count == 0) return 0;

        List<long>? toRemove = null;
        foreach (var key in timers.Keys)
        {
            var (playerId, npcId) = UnpackPair(key);
            if (playerId == factionId || npcId == factionId)
                (toRemove ??= new List<long>()).Add(key);
        }

        if (toRemove == null) return 0;
        for (int i = 0; i < toRemove.Count; i++)
            timers.Remove(toRemove[i]);
        return toRemove.Count;
    }

    /// <summary>
    /// Returns timer entries with ticks > 0 in deterministic ascending (playerFactionId, npcFactionId) order
    /// for cross-client identical XML serialization (A1).
    /// </summary>
    public static List<(int playerFactionId, int npcFactionId, int ticks)> GetSortedEntries(
        IDictionary<long, int>? timers,
        Func<int, bool>? isFactionAlive = null)
    {
        var list = new List<(int playerFactionId, int npcFactionId, int ticks)>();
        if (timers == null || timers.Count == 0) return list;

        foreach (var kv in timers)
        {
            if (kv.Value <= 0) continue;
            var (playerId, npcId) = UnpackPair(kv.Key);
            if (isFactionAlive != null && (!isFactionAlive(playerId) || !isFactionAlive(npcId)))
                continue;
            list.Add((playerId, npcId, kv.Value));
        }

        list.Sort((a, b) =>
        {
            int c = a.playerFactionId.CompareTo(b.playerFactionId);
            return c != 0 ? c : a.npcFactionId.CompareTo(b.npcFactionId);
        });
        return list;
    }

    /// <summary>
    /// True iff a settlement can be affected by wastepack dissolution goodwill penalties (A19):
    /// excludes all player factions (not only Faction.OfPlayer) and all hidden factions.
    /// </summary>
    public static bool IsAffectedWastepackSettlement(bool factionIsNull, bool factionIsPlayer, bool factionIsHidden) =>
        !factionIsNull && !factionIsPlayer && !factionIsHidden;

    /// <summary>
    /// True iff orbital trade ships on a map should be spared when an NPC becomes hostile to changedPlayerFactionId (A27):
    /// maps owned by a DIFFERENT real player faction keep their ships.
    /// </summary>
    public static bool ShouldPreserveOrbitalShipsOnMap(
        bool multifaction,
        int? mapOwnerFactionId,
        bool mapOwnerIsPlayer,
        int spectatorFactionId,
        int changedPlayerFactionId)
    {
        if (!multifaction || !mapOwnerFactionId.HasValue || !mapOwnerIsPlayer)
            return false;

        int owner = mapOwnerFactionId.Value;
        return owner != spectatorFactionId && owner != changedPlayerFactionId;
    }
}
