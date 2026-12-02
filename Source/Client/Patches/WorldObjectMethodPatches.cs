using HarmonyLib;
using Multiplayer.Client.Factions;
using RimWorld.Planet;

namespace Multiplayer.Client.Patches;

public static class WorldObjectMethodPatches
{
    private const byte PushNone = 0;
    private const byte PushContextOnly = 1;
    private const byte PushFull = 2;

    [HarmonyPriority(MpPriority.MpFirst)]
    public static void Prefix(WorldObject __instance, out byte __state)
    {
        __state = PushNone;
        if (Multiplayer.Client == null) return;
        if (__instance?.def == null || !__instance.def.canHaveFaction) return;

        // A17 (LabOff row 557): upgrade bare FactionContext.Push/Pop to full PushFaction/PopFaction
        // (null-safe when Multiplayer.WorldComp == null) so WorldObject ticks write History/Archive
        // under the object's faction rather than Spectator.
        if (!LabOff.Row(557))
        {
            FactionExtensions.PushFaction(null, __instance.Faction);
            __state = PushFull;
        }
        else
        {
            FactionContext.Push(__instance.Faction);
            __state = PushContextOnly;
        }
    }

    [HarmonyPriority(MpPriority.MpLast)]
    public static void Finalizer(byte __state)
    {
        if (__state == PushNone || FactionContext.stack.Count == 0) return;

        if (__state == PushFull)
            FactionExtensions.PopFaction();
        else
            FactionContext.Pop();
    }
}
