using System.Collections.Generic;
using RimWorld;
using Verse;

namespace Multiplayer.Client
{
    public static class FactionContext
    {
        public static Stack<Faction> stack = new();

        public static Faction Push(Faction newFaction, bool force = false)
        {
            if (newFaction == null || !force && Find.FactionManager.ofPlayer == newFaction || !newFaction.def.isPlayer)
            {
                stack.Push(null);
                return null;
            }

            stack.Push(Find.FactionManager.OfPlayer);
            Set(newFaction);
            MpLifecycleEvents.RaiseFactionContextChanged(newFaction);

            return newFaction;
        }

        public static Faction Pop()
        {
            Faction f = stack.Pop();
            if (f != null)
            {
                Set(f);
                MpLifecycleEvents.RaiseFactionContextChanged(f);
            }
            return f;
        }

        public static void Set(Faction newFaction)
        {
            var fm = Find.FactionManager;
            if (fm == null) return;
            fm.ofPlayer = newFaction;
            // A13: Swap per-faction GoodwillSituationManager ONLY here (both Push and Pop call Set).
            // FIXES row 587 (F-0754): with no MultiplayerGame (single player) the Multiplayer.WorldComp getter throws.
            // Skip the swap there and keep the bare ofPlayer swap (row 450). -mplaboff=587 restores the crash (lab control arm).
            var worldComp = (Multiplayer.game != null || LabOff.Row(587)) ? Multiplayer.WorldComp : null;
            if (newFaction != null
                && worldComp?.factionData?.TryGetValue(newFaction.loadID, out var data) == true)
            {
                data.goodwillSituationManager ??= new GoodwillSituationManager();
                fm.goodwillSituationManager = data.goodwillSituationManager;
            }
        }

        public static void Clear()
        {
            stack.Clear();
        }
    }

}

