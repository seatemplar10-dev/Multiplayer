using System.Collections.Generic;
using HarmonyLib;
using Verse;

namespace Multiplayer.Client
{
    // Keep unsealed: ThingWithComps.GetComp<T>() falls back to linear scan only for unsealed types not in compsByType.
    public class MultiplayerPawnComp : ThingComp
    {
        public int lastMap = -1;
        public int worldPawnRemoveTick = -1;

        // FIXES row 592: scan p.comps directly (RW 1.7 ThingWithComps.GetComp<T>() throws ArgumentOutOfRangeException
        // when comps != null && comps.Count == 0).
        public static MultiplayerPawnComp TryGet(Pawn p)
        {
            var comps = p?.comps;
            if (comps == null) return null;
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is MultiplayerPawnComp comp)
                    return comp;
            }
            return null;
        }

        // FIXES row 592: lazily re-attach with non-null props (required by SyncDictRimWorld ThingComp sync)
        // directly to p.comps (never p.AllComps, which returns shared static EmptyCompsList when comps == null).
        public static MultiplayerPawnComp GetOrAdd(Pawn p)
        {
            if (p == null) return null;
            var comp = TryGet(p);
            if (comp != null) return comp;

            comp = new MultiplayerPawnComp { parent = p, props = InitializeCompsPatch.props };
            p.comps ??= new List<ThingComp>();
            p.comps.Add(comp);
            return comp;
        }
    }

    [HarmonyPatch(typeof(ThingWithComps), nameof(ThingWithComps.InitializeComps))]
    static class InitializeCompsPatch
    {
        internal static CompProperties props = new(typeof(MultiplayerPawnComp));

        static void Postfix(ThingWithComps __instance)
        {
            if (__instance is Pawn pawn)
                MultiplayerPawnComp.GetOrAdd(pawn);
        }
    }
}
