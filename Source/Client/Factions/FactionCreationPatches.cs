using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Multiplayer.Client.Factions;

[HarmonyPatch(typeof(RitualUtility), nameof(RitualUtility.AllRolesForPawn))]
static class RitualUtility_AllRolesForPawn_Patch
{
    static bool Prefix(Pawn p, ref IEnumerable<Precept_Role> __result)
    {
        // During Page_ConfigureStartingPawns_Multifaction (row 427 detached temp faction) or spectator mode,
        // Faction.OfPlayer.ideos.PrimaryIdeo is null. Loading a PawnEditor preset that carries a resolved p.Ideo
        // otherwise crashes vanilla AllRolesForPawn every OnGUI frame before DrawSkillSummaries & editor buttons.
        if (Multiplayer.Client == null || p?.Ideo == null || Faction.OfPlayerSilentFail?.ideos?.PrimaryIdeo != null)
            return true;

        var roles = p.Ideo.RolesListForReading;
        __result = roles == null
            ? Enumerable.Empty<Precept_Role>()
            : roles.Where(r => r?.def != null && !r.def.leaderRole);
        return false;
    }
}

[HarmonyPatch(typeof(Page_ConfigureStartingPawns), nameof(Page_ConfigureStartingPawns.DoWindowContents))]
static class ConfigureStartingPawns_DoWindowContents_Patch
{
    static void Prefix(Page_ConfigureStartingPawns __instance, ref ProgramState? __state)
    {
        if (Multiplayer.Client != null &&
            __instance is Page_ConfigureStartingPawns_Multifaction &&
            Current.ProgramState == ProgramState.Playing)
        {
            __state = Current.ProgramState;
            Current.programStateInt = ProgramState.Entry;
        }
    }

    static void Finalizer(ProgramState? __state)
    {
        if (__state.HasValue)
            Current.programStateInt = __state.Value;
    }
}

[HarmonyPatch(typeof(StartingPawnUtility), nameof(StartingPawnUtility.RandomizePawn))]
static class StartingPawnUtility_RandomizePawn_Patch
{
    static void Prefix(ref ProgramState? __state)
    {
        // todo is this compatible with 1.5's "Create new wanderers?"
        if (Multiplayer.Client != null &&
            Current.ProgramState == ProgramState.Playing &&
            Find.WindowStack?.IsOpen<Page_ConfigureStartingPawns_Multifaction>() == true)
        {
            __state = Current.ProgramState;
            Current.programStateInt = ProgramState.Entry;
        }
    }

    static void Finalizer(ProgramState? __state)
    {
        if (__state.HasValue)
            Current.programStateInt = __state.Value;
    }
}

[HarmonyPatch(typeof(LifeStageWorker_HumanlikeAdult), nameof(LifeStageWorker_HumanlikeAdult.Notify_LifeStageStarted))]
static class LifeStageWorker_Patch
{
    static bool Prefix()
    {
        // Corresponds to "Current.ProgramState == ProgramState.Playing" check in Notify_LifeStageStarted
        return !ScribeUtil.loading;
    }
}

[HarmonyPatch(typeof(StartingPawnUtility), nameof(StartingPawnUtility.GetGenerationRequest))]
static class StartingPawnUtility_GetGenerationRequest_Patch
{
    static void Postfix(ref PawnGenerationRequest __result)
    {
        if (Multiplayer.Client != null)
            __result.CanGeneratePawnRelations = false;
    }
}

[HarmonyPatch(typeof(StartingPawnUtility), nameof(StartingPawnUtility.DefaultStartingPawnRequest), MethodType.Getter)]
static class StartingPawnUtility_DefaultStartingPawnRequest_Patch
{
    static void Postfix(ref PawnGenerationRequest __result)
    {
        if (Multiplayer.Client != null)
            __result.CanGeneratePawnRelations = false;
    }
}
