using System.Linq;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Client.Persistent;

public class RitualSession : SemiPersistentSession
{
    public Map map;
    public Faction faction;
    public RitualData data;

    public override Map Map => map;

    public RitualSession(Map map) : base(map)
    {
        this.map = map;
    }

    public RitualSession(Map map, RitualData data) : this(map)
    {
        this.data = data;
        this.data.assignments.session = this;
        this.faction = Faction.OfPlayerSilentFail ?? ResolveFactionFromData(map, data);
    }

    public bool BelongsTo(Faction f)
    {
        var owner = faction ?? ResolveFactionFromData(map, data);
        return owner == null || f == null || owner == f;
    }

    internal static Faction ResolveFactionFromData(Map map, RitualData data)
    {
        if (data?.organizer?.Faction is { IsPlayer: true } organizerFaction)
            return organizerFaction;

        if (data?.assignments?.Participants != null)
        {
            foreach (var p in data.assignments.Participants)
                if (p?.Faction is { IsPlayer: true } participantFaction)
                    return participantFaction;
        }

        if (data != null && data.target.HasThing && data.target.Thing?.Faction is { IsPlayer: true } targetFaction)
            return targetFaction;

        if (data?.ritual?.ideo != null && Find.FactionManager != null)
        {
            var spectator = Multiplayer.game != null ? Multiplayer.WorldComp?.spectatorFaction : null;
            Faction uniqueOwner = null;
            int ownerCount = 0;
            foreach (var f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f != null && f.IsPlayer && f != spectator && f.ideos != null && f.ideos.IsPrimary(data.ritual.ideo))
                {
                    uniqueOwner = f;
                    ownerCount++;
                }
            }
            if (ownerCount == 1)
                return uniqueOwner;
        }

        if (map?.ParentFaction is { IsPlayer: true } mapFaction)
            return mapFaction;

        return null;
    }

    [SyncMethod]
    public void Remove()
    {
        if (!BelongsTo(Faction.OfPlayerSilentFail)) return;
        map.MpComp().sessionManager.RemoveSession(this);
    }

    [SyncMethod]
    public void Start()
    {
        if (!BelongsTo(Faction.OfPlayerSilentFail)) return;

        RitualBehaviorWorker_GravshipLaunch gravshipBehavior = null;
        bool prevForceVisitorsToLeave = false;
        bool prevBoardColonyAnimals = false;
        bool prevBoardColonyMechs = false;

        // Handle the same stuff as Dialog_BeginGravshipLaunch
        if (data.isGravshipRitual)
        {
            if (data.ritual.behavior is RitualBehaviorWorker_GravshipLaunch behavior)
            {
                gravshipBehavior = behavior;
                prevForceVisitorsToLeave = behavior.forceVisitorsToLeave;
                prevBoardColonyAnimals = behavior.boardColonyAnimals;
                prevBoardColonyMechs = behavior.boardColonyMechs;

                behavior.forceVisitorsToLeave = data.forceVisitorsToLeave;
                behavior.boardColonyAnimals = data.boardColonyAnimals;
                behavior.boardColonyMechs = data.boardColonyMechs;
            }
            else Log.Error($"Gravship ritual is using an incorrect ritual behavior. Expected {nameof(RitualBehaviorWorker_GravshipLaunch)} (or its subtype), received: {(data.ritual.behavior?.GetType()).ToStringSafe()}");
        }

        try
        {
            if (data.action != null && data.action(data.assignments))
                Remove();
        }
        finally
        {
            if (gravshipBehavior != null)
            {
                gravshipBehavior.forceVisitorsToLeave = prevForceVisitorsToLeave;
                gravshipBehavior.boardColonyAnimals = prevBoardColonyAnimals;
                gravshipBehavior.boardColonyMechs = prevBoardColonyMechs;
            }
        }
    }

    public void OpenWindow(bool sound = true)
    {
        var dialog = new RitualBeginProxy(
            data.assignments,
            data.ritualLabel,
            data.ritual,
            data.target,
            map,
            data.action,
            data.organizer,
            data.obligation,
            null,
            data.confirmText,
            null,
            null,
            data.outcome,
            data.extraInfos,
            null
        )
        {
            sessionId = SessionId
        };

        if (!sound)
            dialog.soundAppear = null;

        Find.WindowStack.Add(dialog);
    }

    // Protocol 62 wire format kept unchanged: faction is derived deterministically from synced RitualData on load.
    public override void Sync(SyncWorker sync)
    {
        if (sync.isWriting)
        {
            sync.Write(data);
        }
        else
        {
            data = sync.Read<RitualData>();
            data.assignments.session = this;
            faction = ResolveFactionFromData(map, data);
        }
    }

    public override bool IsCurrentlyPausing(Map map) => map == this.map;

    public override FloatMenuOption GetBlockingWindowOptions(ColonistBar.Entry entry)
    {
        string label = "MpRitualSession".Translate();
        var owner = faction ?? ResolveFactionFromData(map, data);
        if (owner != null && owner != Multiplayer.RealPlayerFaction)
            label += $" ({owner.Name})";

        return new FloatMenuOption(label, () =>
        {
            SessionMapSwitch.SwitchToMapOrWorld(entry.map);
            OpenWindow();
        });
    }

    // This method is only really relevant (and used by) gravship ritual sessions
    [SyncMethod]
    public void SetGravshipRitualData(bool forceVisitorsToLeave, bool boardColonyAnimals, bool boardColonyMechs)
    {
        if (!BelongsTo(Faction.OfPlayerSilentFail)) return;
        data.forceVisitorsToLeave = forceVisitorsToLeave;
        data.boardColonyAnimals = boardColonyAnimals;
        data.boardColonyMechs = boardColonyMechs;
    }
}
