using RimWorld;
using Verse;

namespace Multiplayer.Client.Factions
{
    internal class Page_ConfigureStartingPawns_Multifaction : Page_ConfigureStartingPawns
    {
        Faction _temporaryFactionForPawnCreation;
        Scenario _scenario;
        bool _submitted;

        public override void PreOpen()
        {
            base.PreOpen();

            _scenario = Find.Scenario;

            GenerateTemporaryFaction();
            GeneratePawnsForConfigurePage();
        }

        public override void PostClose()
        {
            base.PostClose();

            CleanUpTemporaryFaction();

            // FIXES rows 236/237: closed without sending (DoCreateFaction restores on Next); "Back" reopens the ideology page first.
            if (!Find.WindowStack.IsOpen<Page_ChooseIdeo_Multifaction>())
                FactionSidebar.RestoreGameStateAfterPages(keepInitDataForLabOff258: _submitted);
        }

        public override void DoNext()
        {
            _submitted = true;
            CleanUpTemporaryFaction();

            base.DoNext();
        }

        private void CleanUpTemporaryFaction()
        {
            if (_temporaryFactionForPawnCreation == null) return;

            if (!LabOff.Row(427))
            {
                // FIXES row 427: the temporary faction was never in FactionManager; detach the page pawns still on it.
                var pawns = Find.GameInitData?.startingAndOptionalPawns;
                if (pawns != null)
                    foreach (var pawn in pawns)
                        if (pawn != null && pawn.Faction == _temporaryFactionForPawnCreation)
                            pawn.SetFactionDirect(null);

                if (Current.Game?.InitData != null)
                    Current.Game.InitData.playerFaction = null;
                _temporaryFactionForPawnCreation = null;
                return;
            }

            Find.FactionManager.Remove(_temporaryFactionForPawnCreation);
            Find.FactionManager.toRemove.Remove(_temporaryFactionForPawnCreation);

            if (Current.Game?.InitData != null)
                Current.Game.InitData.playerFaction = null;
            _temporaryFactionForPawnCreation = null;
        }

        private void GenerateTemporaryFaction()
        {
            if (!LabOff.Row(427))
            {
                // FIXES row 427: detached faction (shape of FactionCreator.NewFactionWithIdeo), never added to FactionManager,
                // so no client-only faction enters the sim and no relations are made with the real factions.
                _temporaryFactionForPawnCreation = new Faction
                {
                    loadID = Find.UniqueIDsManager.GetNextFactionID(),
                    def = _scenario.playerFaction.factionDef,
                    temporary = true,
                    hidden = true,
                };
                _temporaryFactionForPawnCreation.ideos = new FactionIdeosTracker(_temporaryFactionForPawnCreation);
                return;
            }

            _temporaryFactionForPawnCreation = FactionGenerator.NewGeneratedFaction(new FactionGeneratorParms(_scenario.playerFaction.factionDef));
            _temporaryFactionForPawnCreation.temporary = true;

            Find.FactionManager.Add(_temporaryFactionForPawnCreation);
        }

        private void GeneratePawnsForConfigurePage()
        {
            if (Current.Game?.InitData == null)
                return;

            var prevProgramState = Current.programStateInt;
            try
            {
                SetEntryProgramStateForCorrectPawnCreation();
                Current.Game.InitData.playerFaction = _temporaryFactionForPawnCreation;
                GeneratingPawns();
            }
            finally
            {
                Current.programStateInt = prevProgramState;
            }
        }

        private static void SetEntryProgramStateForCorrectPawnCreation()
        {
            // Set ProgramState.Entry to ensure InInterface is false.
            // (#508 Tick-git)  InInterface seems unrelated to PawnCreation to me,
            //                  but it's necessary because it makes Faction.OfPlayer return
            //                  the temporary generated faction — which is required for proper apparel generation.

            Current.programStateInt = ProgramState.Entry;
        }

        private void GeneratingPawns()
        {
            _scenario.PostIdeoChosen();
        }
    }
}
