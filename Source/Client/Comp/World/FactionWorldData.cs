using System.Collections.Generic;
using RimWorld;
using Verse;

namespace Multiplayer.Client;

public class FactionRitualState : IExposable
{
    public int abilityOnCooldownUntilTick = -1;
    public int lastFinishedTick = -1;

    public void ExposeData()
    {
        Scribe_Values.Look(ref abilityOnCooldownUntilTick, "abilityOnCooldownUntilTick", -1);
        Scribe_Values.Look(ref lastFinishedTick, "lastFinishedTick", -1);
    }
}

public class FactionWorldData : IExposable
{
    public int factionId;

    public ResearchManager researchManager;
    public OutfitDatabase outfitDatabase;
    public DrugPolicyDatabase drugPolicyDatabase;
    public FoodRestrictionDatabase foodRestrictionDatabase;
    public PlaySettings playSettings;

    public History history;
    public Storyteller storyteller;
    public StoryWatcher storyWatcher;

    // Runtime-only per-faction goodwill situation cache (A13: not serialized; swapped ONLY in FactionContext.Set)
    public GoodwillSituationManager goodwillSituationManager = new();

    // Monotonic per-faction active clock & per-faction ritual runtime state (backwards-compatible defaults for older saves)
    public int factionActiveTicks = -1;
    public int lastActiveAdvanceMpTick = -1;
    public int activeAdvancesThisMpTick;
    public int lastAdvanceSourceId = int.MinValue;
    public int curSourceAdvancesThisMpTick;
    public Dictionary<int, FactionRitualState> ritualStates = new();

    public FactionWorldData() { }

    public void ExposeData()
    {
        Scribe_Values.Look(ref factionId, "factionId");

        Scribe_Deep.Look(ref researchManager, "researchManager");
        Scribe_Deep.Look(ref drugPolicyDatabase, "drugPolicyDatabase");
        Scribe_Deep.Look(ref outfitDatabase, "outfitDatabase");
        Scribe_Deep.Look(ref foodRestrictionDatabase, "foodRestrictionDatabase");
        Scribe_Deep.Look(ref playSettings, "playSettings");

        Scribe_Deep.Look(ref history, "history");
        Scribe_Deep.Look(ref storyteller, "storyteller");
        Scribe_Deep.Look(ref storyWatcher, "storyWatcher");

        Scribe_Values.Look(ref factionActiveTicks, "factionActiveTicks", -1);
        Scribe_Values.Look(ref lastActiveAdvanceMpTick, "lastActiveAdvanceMpTick", -1);
        Scribe_Values.Look(ref activeAdvancesThisMpTick, "activeAdvancesThisMpTick", 0);
        Scribe_Values.Look(ref lastAdvanceSourceId, "lastAdvanceSourceId", int.MinValue);
        Scribe_Values.Look(ref curSourceAdvancesThisMpTick, "curSourceAdvancesThisMpTick", 0);
        Scribe_Collections.Look(ref ritualStates, "ritualStates", LookMode.Value, LookMode.Deep);

        if (Scribe.mode == LoadSaveMode.LoadingVars)
        {
            researchManager ??= new ResearchManager();
            drugPolicyDatabase ??= new DrugPolicyDatabase();
            outfitDatabase ??= new OutfitDatabase();
            foodRestrictionDatabase ??= new FoodRestrictionDatabase();
            playSettings ??= new PlaySettings();

            history ??= new History();
            storyteller ??= new Storyteller(Find.Storyteller.def, Find.Storyteller.difficultyDef,
                Find.Storyteller.difficulty);
            storyWatcher ??= new StoryWatcher();
            ritualStates ??= new Dictionary<int, FactionRitualState>();
            goodwillSituationManager ??= new GoodwillSituationManager();
        }
        else if (Scribe.mode == LoadSaveMode.PostLoadInit)
        {
            ritualStates ??= new Dictionary<int, FactionRitualState>();
            goodwillSituationManager ??= new GoodwillSituationManager();
        }
    }

    public void ReassignIds()
    {
        foreach (DrugPolicy p in drugPolicyDatabase.policies)
            p.id = Find.UniqueIDsManager.GetNextThingID();

        foreach (ApparelPolicy o in outfitDatabase.outfits)
            o.id = Find.UniqueIDsManager.GetNextThingID();

        foreach (FoodPolicy o in foodRestrictionDatabase.foodRestrictions)
            o.id = Find.UniqueIDsManager.GetNextThingID();
    }

    public static FactionWorldData New(int factionId)
    {
        return new FactionWorldData()
        {
            factionId = factionId,

            researchManager = new ResearchManager(),
            drugPolicyDatabase = new DrugPolicyDatabase(),
            outfitDatabase = new OutfitDatabase(),
            foodRestrictionDatabase = new FoodRestrictionDatabase(),
            playSettings = new PlaySettings(),

            history = new History(),
            storyteller = new Storyteller(Find.Storyteller.def, Find.Storyteller.difficultyDef, Find.Storyteller.difficulty),
            storyWatcher = new StoryWatcher(),
            goodwillSituationManager = new GoodwillSituationManager()
        };
    }

    public static FactionWorldData FromCurrent(int factionId)
    {
        return new FactionWorldData()
        {
            factionId = factionId == int.MinValue ? Faction.OfPlayer.loadID : factionId,

            researchManager = Find.ResearchManager,
            drugPolicyDatabase = Current.Game.drugPolicyDatabase,
            outfitDatabase = Current.Game.outfitDatabase,
            foodRestrictionDatabase = Current.Game.foodRestrictionDatabase,
            playSettings = Current.Game.playSettings,

            history = Find.History,
            storyteller = Find.Storyteller,
            storyWatcher = Find.StoryWatcher,
            goodwillSituationManager = Find.FactionManager?.goodwillSituationManager ?? new GoodwillSituationManager()
        };
    }
}
