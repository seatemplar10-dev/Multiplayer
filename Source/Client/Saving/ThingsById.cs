using HarmonyLib;
using System.Collections.Generic;
using Verse;

namespace Multiplayer.Client;

public class ThingsById
{
    private Dictionary<int, Thing> thingsById = new();

    public void Register(Thing t)
    {
        if (t == null) return;

        if (thingsById.TryGetValue(t.thingIDNumber, out var existing)
            && existing != null
            && !ReferenceEquals(existing, t)
            && !existing.Destroyed)
        {
            Log.ErrorOnce(
                $"[Multiplayer] ThingsById collision on id {t.thingIDNumber}: existing={existing.GetType().Name} ({existing.def?.defName ?? "null"}), incoming={t.GetType().Name} ({t.def?.defName ?? "null"})",
                t.thingIDNumber ^ 0x57B1D001);

            // Never let non-Pawn scenery/items silently overwrite a live Pawn in ThingsById (prevents InvalidCastException on right-click orders).
            if (existing is Pawn && t is not Pawn)
                return;
        }

        thingsById[t.thingIDNumber] = t;
    }

    public void Unregister(Thing t)
    {
        if (t == null) return;
        if (thingsById.TryGetValue(t.thingIDNumber, out var existing) && ReferenceEquals(existing, t))
            thingsById.Remove(t.thingIDNumber);
    }

    public void UnregisterAllFrom(Map map) => thingsById.RemoveAll(kv => kv.Value.Map == map);

    public Thing GetValueSafe(int thingIDNumber) => thingsById.GetValueSafe(thingIDNumber);

    public Thing GetValue(int thingIdNumber) => thingsById[thingIdNumber];

    public bool TryGetValue(int thingIDNumber, out Thing thing) => thingsById.TryGetValue(thingIDNumber, out thing);

}
