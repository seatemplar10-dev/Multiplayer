#nullable enable
using System;
using System.Collections.Generic;

namespace Multiplayer.Client.Comp;

/// <summary>
/// Pure-C# async quest cache deduplication/removal (A23, A24) and minimal quest owner resolution (A25).
/// Shared by Multiplayer.Client and pure-.NET NUnit tests (no RimWorld runtime types).
/// </summary>
public static class QuestOwnerCore
{
    /// <summary>
    /// Removes quest from EVERY map cache list and from worldQuestsCache without throwing on duplicates (A24).
    /// </summary>
    public static bool RemoveQuest<TMap, TQuest>(
        Dictionary<TMap, List<TQuest>> mapQuestsCache,
        List<TQuest> worldQuestsCache,
        TQuest? quest)
        where TMap : notnull
        where TQuest : class
    {
        if (quest == null) return false;

        bool removed = false;
        foreach (var kv in mapQuestsCache)
        {
            if (kv.Value.RemoveAll(q => ReferenceEquals(q, quest)) > 0)
                removed = true;
        }

        if (worldQuestsCache.RemoveAll(q => ReferenceEquals(q, quest)) > 0)
            removed = true;

        return removed;
    }

    /// <summary>
    /// Removes any existing map or world cache entry for quest before adding it once to worldQuestsCache (A23).
    /// Prevents 2x ticking when QuestGen.Generate and Quest.Accept both cache a world quest.
    /// </summary>
    public static void AddWorldQuest<TMap, TQuest>(
        Dictionary<TMap, List<TQuest>> mapQuestsCache,
        List<TQuest> worldQuestsCache,
        TQuest? quest)
        where TMap : notnull
        where TQuest : class
    {
        if (quest == null) return;
        RemoveQuest(mapQuestsCache, worldQuestsCache, quest);
        worldQuestsCache.Add(quest);
    }

    /// <summary>
    /// Moves all quests cached for a removed/abandoned map into worldQuestsCache without duplicates.
    /// </summary>
    public static bool MoveMapQuestsToWorld<TMap, TQuest>(
        Dictionary<TMap, List<TQuest>> mapQuestsCache,
        List<TQuest> worldQuestsCache,
        TMap? mapKey,
        Action<TQuest>? onMoved = null)
        where TMap : notnull
        where TQuest : class
    {
        if (mapKey == null || !mapQuestsCache.TryGetValue(mapKey, out var quests))
            return false;

        for (int i = 0; i < quests.Count; i++)
        {
            var quest = quests[i];
            if (quest == null) continue;
            onMoved?.Invoke(quest);
            if (!worldQuestsCache.Exists(q => ReferenceEquals(q, quest)))
                worldQuestsCache.Add(quest);
        }

        return mapQuestsCache.Remove(mapKey);
    }

    /// <summary>
    /// Minimal A25 owner resolution chain ONLY:
    /// 1. Explicit saved questOwnerFactionIds[questId] (if still a real player faction)
    /// 2. quest.AccepterPawn?.Faction?.loadID (if a real player faction)
    /// 3. null (never guesses, never scans quest parts or recurses into parent quests)
    /// </summary>
    public static int? ResolveOwnerFactionId(
        int questId,
        IDictionary<int, int>? savedOwners,
        int? accepterFactionId,
        Func<int, bool>? isRealPlayerFactionId)
    {
        if (isRealPlayerFactionId == null)
            return null;

        if (savedOwners != null && savedOwners.TryGetValue(questId, out int savedId) && isRealPlayerFactionId(savedId))
            return savedId;

        if (accepterFactionId.HasValue && isRealPlayerFactionId(accepterFactionId.Value))
            return accepterFactionId.Value;

        return null;
    }

    /// <summary>
    /// Deterministic ascending-questId list for XML serialization of questOwnerFactionIds (A25).
    /// </summary>
    public static List<(int questId, int factionId)> GetSortedOwnerEntries(IDictionary<int, int>? owners)
    {
        var list = new List<(int questId, int factionId)>();
        if (owners == null || owners.Count == 0) return list;

        foreach (var kv in owners)
            list.Add((kv.Key, kv.Value));

        list.Sort((a, b) => a.questId.CompareTo(b.questId));
        return list;
    }
}
