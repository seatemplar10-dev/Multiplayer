using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace Multiplayer.Client;

public class SharedCrossRefs : LoadedObjectDirectory
{
    // Used in CrossRefs patches
    public HashSet<string> tempKeys = new();

    public void Unregister(ILoadReferenceable reffable)
    {
        if (reffable == null) return;
        string key = reffable.GetUniqueLoadID();
        if (allObjectsByLoadID.TryGetValue(key, out var existing) && ReferenceEquals(existing, reffable))
            allObjectsByLoadID.Remove(key);
    }

    public void UnregisterAllTemp()
    {
        foreach (var key in tempKeys)
            allObjectsByLoadID.Remove(key);

        tempKeys.Clear();
    }

    public List<ILoadReferenceable> UnregisterAllFrom(Map map)
    {
        var unregistered = new List<ILoadReferenceable>();

        foreach (var val in allObjectsByLoadID.Values.ToArray())
        {
            if (val is Thing thing && thing.Map == map ||
                val is PassingShip ship && ship.Map == map ||
                val is Bill bill && bill.Map == map
               )
            {
                Unregister(val);
                unregistered.Add(val);
            }
        }

        return unregistered;
    }

    public void Reregister(List<ILoadReferenceable> items)
    {
        foreach (var item in items)
            allObjectsByLoadID[item.GetUniqueLoadID()] = item;
    }
}

// Isolated LoadedObjectDirectory used when deserializing imported starting pawns (SendPawn / SendPawnPart).
// Seeded ONLY with world metadata (World, Factions, Ideos, Precepts, Policies, Maps) — never live Things/Pawns/Hediffs/Genes/Abilities —
// so imported preset XML with stale positive IDs (e.g. Human8210 matching an existing live pawn or rock) resolves internal cross-refs
// exclusively to its own objects and never collides with or mutates ScribeUtil.sharedCrossRefs.
internal sealed class ImportedPawnCrossRefs : LoadedObjectDirectory
{
    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new();
        public new bool Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }

    public readonly List<ILoadReferenceable> localOrder = new();
    public readonly HashSet<object> seenLocalObjects = new(ReferenceComparer.Instance);

    public static ImportedPawnCrossRefs CreateWithWorldMetadata()
    {
        var dir = new ImportedPawnCrossRefs();

        void Seed(ILoadReferenceable obj)
        {
            if (obj == null) return;
            try
            {
                string key = obj.GetUniqueLoadID();
                if (!key.NullOrEmpty())
                    dir.allObjectsByLoadID[key] = obj;
            }
            catch
            {
            }
        }

        Seed(Find.World);

        if (Find.FactionManager?.AllFactionsListForReading is { } factions)
            for (int i = 0; i < factions.Count; i++)
                Seed(factions[i]);

        if (Find.IdeoManager?.IdeosListForReading is { } ideos)
        {
            for (int i = 0; i < ideos.Count; i++)
            {
                var ideo = ideos[i];
                Seed(ideo);
                if (ideo?.PreceptsListForReading is { } precepts)
                    for (int j = 0; j < precepts.Count; j++)
                        Seed(precepts[j]);
            }
        }

        if (Current.Game?.outfitDatabase?.AllOutfits is { } outfits)
            for (int i = 0; i < outfits.Count; i++)
                Seed(outfits[i]);

        if (Current.Game?.drugPolicyDatabase?.AllPolicies is { } drugs)
            for (int i = 0; i < drugs.Count; i++)
                Seed(drugs[i]);

        if (Current.Game?.foodRestrictionDatabase?.AllFoodRestrictions is { } foods)
            for (int i = 0; i < foods.Count; i++)
                Seed(foods[i]);

        if (Current.Game?.readingPolicyDatabase?.AllReadingPolicies is { } readings)
            for (int i = 0; i < readings.Count; i++)
                Seed(readings[i]);

        if (Find.Maps is { } maps)
            for (int i = 0; i < maps.Count; i++)
                Seed(maps[i]);

        return dir;
    }

    public void RegisterLocal(ILoadReferenceable reffable)
    {
        if (reffable == null) return;

        if (seenLocalObjects.Add(reffable))
            localOrder.Add(reffable);

        string key = reffable.GetUniqueLoadID();
        if (!key.NullOrEmpty())
            allObjectsByLoadID[key] = reffable;

        if (reffable is Thing thing)
            allThingsByThingID[thing.thingIDNumber] = reffable;
    }
}
