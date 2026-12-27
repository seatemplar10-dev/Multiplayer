using System.Collections.Generic;
using System.Linq;
using System.Text;
using Multiplayer.Client.Factions;
using Multiplayer.Client.Util;
using Multiplayer.Common.Networking.Packet;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Multiplayer.Client
{
    public static class FactionSidebar
    {
        private static SidebarTabs currentTab = SidebarTabs.CreateFaction;

        private static string factionNameTextField;
        private static Color factionColor = new Color32(0x00, 0xBC, 0xD8, 255);
        private static bool setupNextMapFromTickZero;
        private static ScenarioDef chosenScenario = ScenarioDefOf.Crashlanded;

        private static Vector2 joinFactionScroll;

        private enum SidebarTabs
        {
            CreateFaction,
            JoinFaction
        }

        public static void DoFactionSidebarContents(Rect inRect)
        {
            using var _ = MpStyle.Set(GameFont.Small);

            var tabs = new List<TabRecord>
            {
            new("MpCreateFaction".Translate(), () => currentTab = SidebarTabs.CreateFaction, currentTab == SidebarTabs.CreateFaction),
            new("MpJoinFaction".Translate(), () => currentTab = SidebarTabs.JoinFaction, currentTab == SidebarTabs.JoinFaction),
            };
            inRect.yMin += 35f;

            TabDrawer.DrawTabs(inRect, tabs);


            GUI.BeginGroup(new Rect(0, inRect.yMin, inRect.width, inRect.height));
            {
                Rect groupRect = inRect.AtZero();
                switch (currentTab)
                {
                    case SidebarTabs.CreateFaction:
                        DrawFactionCreator(groupRect);
                        break;
                    case SidebarTabs.JoinFaction:
                        DrawFactionChooser(groupRect);
                        break;
                }
            }
            GUI.EndGroup();
        }

        private static void DrawFactionChooser(Rect inRect)
        {
            var allPlayerFactions = Find.FactionManager.AllFactions.Where(f => f.IsPlayer).Where(f => f.name != "Spectator");

            // Join Faction Headline
            inRect.yMin += 5f;
            using (MpStyle.Set(GameFont.Medium))
                Widgets.Label(inRect.Right(16), "MpJoinFaction".Translate());
            inRect.yMin += 25f + 5f;
            // END Join Faction Headline

            // Line
            float lineX = inRect.x + 16f;
            float lineY = inRect.yMin;
            float lineWidth = inRect.width - 32f;
            Widgets.DrawLineHorizontal(lineX, lineY, lineWidth);
            inRect.yMin += 5f;
            // END Line

            // Faction List
            Rect outRect = new Rect(0, inRect.yMin + 10, inRect.width - 16, inRect.height - 20);
            float height = allPlayerFactions.Count() * 40;
            Rect viewRect = new Rect(0, 0, outRect.width - 16f, height);
            Widgets.BeginScrollView(outRect, ref joinFactionScroll, viewRect, true);

            float y = 0;
            int i = 0;

            foreach (var playerFaction in allPlayerFactions)
            {
                Rect entryRect = new Rect(16, y, viewRect.width, 40);
                if (i % 2 == 0)
                    Widgets.DrawAltRect(entryRect);

                using (MpStyle.Set(TextAnchor.MiddleLeft))
                    LabelWithIcon(entryRect, playerFaction.Name, playerFaction.def.FactionIcon, playerFaction.Color, 0.6f);

                Rect joinButton = new Rect(entryRect.xMax - 75, entryRect.y + 5, 70, 40 - 10);
                if (Widgets.ButtonText(joinButton, "MpJoin".Translate()))
                {
                    var factionHome = Find.Maps.FirstOrDefault(m => m.ParentFaction == playerFaction);
                    if (factionHome != null)
                    {
                        Current.Game.CurrentMap = factionHome;
                        Find.World.renderer.wantedMode = WorldRenderMode.None;
                    }

                    Multiplayer.Client.Send(
                        new ClientSetFactionPacket(Multiplayer.session.playerId, playerFaction.loadID));
                }

                Rect locateButton = new Rect(entryRect.xMax - 110, entryRect.y+7, 24, 24);
                if (Widgets.ButtonImage(locateButton, TexButton.OpenInspector))
                {
                    var factionHomes = Find.Maps.Where(m => m.ParentFaction == playerFaction).ToList();

                    if (factionHomes.Count == 1)
                    {
                        CameraJumper.TryJumpAndSelect(factionHomes[0].Parent, CameraJumper.MovementMode.Pan);
                    }
                    else if (factionHomes.Count > 1)
                    {
                        List<FloatMenuOption> list = new();
                        foreach (Map m in factionHomes)
                        {
                            if (!m.IsPocketMap)
                            {
                                string label = m.Parent.LabelCap;
                                if (GravshipUtility.TryGetNameOfGravshipOnMap(m, out string shipName))
                                    label += " (" + shipName + ")";

                                var capturedMap = m; // <-- Closure-safe
                                list.Add(new FloatMenuOption(label, () =>
                                {
                                    CameraJumper.TryJumpAndSelect(capturedMap.Parent, CameraJumper.MovementMode.Pan);
                                },
                                capturedMap.Parent.ExpandingIcon,
                                capturedMap.Parent.ExpandingIconColor));
                            }
                        }
                        Find.WindowStack.Add(new FloatMenu(list));
                    }
                }

                TooltipHandler.TipRegion(locateButton, "MpLocateOnMap".Translate());

                y += entryRect.height;
                i++;
            }
            Widgets.EndScrollView();
            // END Faction List
        }
        private static void DrawFactionCreator(Rect inRect)
        {
            // Create Faction Headline
            inRect.yMin += 5f;
            using (MpStyle.Set(GameFont.Medium))
                Widgets.Label(inRect.Right(16), "MpCreateFaction".Translate());
            inRect.yMin += 25f + 5f;
            // END Create Faction Headline

            // Line
            float lineX = inRect.x + 16f;
            float lineY = inRect.yMin;
            float lineWidth = inRect.width - 32f;
            Widgets.DrawLineHorizontal(lineX, lineY, lineWidth);
            inRect.yMin += 5f;
            // END Line

            // Row Settings
            float rowHeight = 25f;
            float spacing = 5f;

            Rect outRect = new Rect(0, inRect.yMin + 10, inRect.width - 16, inRect.height - 20);
            Rect viewRect = new Rect(16, outRect.y, outRect.width - 16f, 300);
            // END Row Settings

            // Faction Name Row
            float fieldWidth = 160f;

            viewRect.yMin += 5f;
            Vector2 labelSize = Text.CalcSize("MpFactionName".Translate());
            float labelWidth = labelSize.x;

            Rect factionNameRowRect = new Rect(
                viewRect.x,
                viewRect.y,
                viewRect.width,
                rowHeight
            );

            Rect labelRect = new Rect(
                factionNameRowRect.x,
                factionNameRowRect.y,
                labelWidth,
                rowHeight
            );
            using (MpStyle.Set(GameFont.Small))
                Widgets.Label(labelRect, "MpFactionName".Translate());

            Rect fieldRect = new Rect(
                factionNameRowRect.xMax - fieldWidth,
                factionNameRowRect.y,
                fieldWidth,
                rowHeight
            );
            factionNameTextField = Widgets.TextField(fieldRect, factionNameTextField);

            viewRect.yMin += rowHeight + spacing;
            // END Faction Name Row

            // Faction Color Picker
            rowHeight = 24f;
            float boxSize = 24f;

            Rect colorRowRect = new Rect(viewRect.x, viewRect.y, viewRect.width, rowHeight);

            Rect colorPreviewRect = new Rect(
                colorRowRect.xMax - boxSize,
                colorRowRect.y + (rowHeight - boxSize) / 2f,
                boxSize,
                boxSize
            );

            Rect colorPreviewlabelRect = new Rect(
              colorRowRect.x,
              colorRowRect.y,
              colorRowRect.width - boxSize - spacing,
              rowHeight
            );
            using (MpStyle.Set(GameFont.Small))
                Widgets.Label(colorPreviewlabelRect, "MpFactionColor".Translate());


            Widgets.DrawBoxSolid(colorPreviewRect, factionColor);
            Widgets.DrawBox(colorPreviewRect);
            Widgets.DrawHighlightIfMouseover(colorPreviewRect);

            if (Widgets.ButtonInvisible(colorPreviewRect))
            {
                Find.WindowStack.Add(new Dialog_ChooseFactionColor(color =>
                {
                    factionColor = color;
                },factionColor));
            }
            viewRect.yMin += rowHeight + spacing;
            // END Faction Color Picker

            // Default Map Time Row
            float checkSize = 24f;
            bool asyncTimeDisabled = !Multiplayer.GameComp.asyncTime;

            StringBuilder sb = new StringBuilder();
            if (asyncTimeDisabled)
            {
                sb.Append("MpAsyncTimeDisabled".Translate());
            }
            sb.AppendLine("MpDefaultMapTimeDesc1".Translate());
            sb.AppendLine("MpDefaultMapTimeDesc2".Translate());
            sb.AppendLine("MpDefaultMapTimeDesc3".Translate());

            Rect defaultMapTimeRowRect = new Rect(viewRect.x, viewRect.y, viewRect.width, rowHeight);

            Rect checkRect = new Rect(
                defaultMapTimeRowRect.xMax - checkSize,
                defaultMapTimeRowRect.y + (rowHeight - checkSize) / 2f,
                checkSize,
                checkSize
            );

            Rect defaultMapTimelabelRect = new Rect(
                defaultMapTimeRowRect.x,
                defaultMapTimeRowRect.y,
                defaultMapTimeRowRect.width - checkSize - spacing,
                rowHeight
            );

            using (MpStyle.Set(GameFont.Small))
                Widgets.Label(defaultMapTimelabelRect, "MpDefaultMapTime".Translate());

            MpUI.Checkbox(
                checkRect.position.x,
               checkRect.position.y,
               ref setupNextMapFromTickZero,
               asyncTimeDisabled,
               checkSize);

            TooltipHandler.TipRegion(defaultMapTimeRowRect, sb.ToString());

            viewRect.yMin += rowHeight + spacing;
            // END Default Map Time Row

            // Scanerio Chooser
            rowHeight = 30f;

            Rect scenarioRect = new Rect(
                viewRect.x,
                viewRect.y,
                viewRect.width,
                rowHeight
            );

            if (Mouse.IsOver(scenarioRect))
                Widgets.DrawMenuSection(scenarioRect);
            else
                Widgets.DrawHighlight(scenarioRect);

            if (Widgets.ButtonInvisible(scenarioRect))
                OpenScenarioChooser();

            Text.Anchor = TextAnchor.MiddleCenter;
            Widgets.Label(scenarioRect, $"{chosenScenario?.label ?? Find.Scenario.name}");
            Text.Anchor = TextAnchor.UpperLeft;

            viewRect.yMin += rowHeight + spacing;
            // END Scanerio Chooser

            // Buttons
            float buttonHeight = 35f;

            Rect createFactionRect = new Rect(
                viewRect.x,
                viewRect.yMin + spacing + 5f,
                viewRect.width,
                buttonHeight
            );
            if (Widgets.ButtonText(createFactionRect, "MpSettleFaction".Translate()) && FactionCreationCanBeStarted())
            {
                OpenConfigurationPages();
            }

            Rect selectRandomSiteRect = new Rect(
                viewRect.x,
                createFactionRect.yMax + spacing + 10f,
                viewRect.width,
                buttonHeight
            );
            if (Widgets.ButtonText(selectRandomSiteRect, "MpSelectRandomSite".Translate()))
            {
                SoundDefOf.Click.PlayOneShotOnCamera(null);
                if (ModsConfig.OdysseyActive && Rand.Bool)
                {
                    Find.WorldInterface.SelectedTile = TileFinder.RandomSettlementTileFor(Find.WorldGrid.Surface, Faction.OfPlayer, true, (PlanetTile x) => x.Tile.Landmark != null);
                }
                else
                {
                    Find.WorldInterface.SelectedTile = TileFinder.RandomStartingTile();
                }
                CameraJumper.TryJumpAndSelect(new GlobalTargetInfo(Find.WorldInterface.SelectedTile), CameraJumper.MovementMode.Pan);
            }

            Rect worldFactionsRect = new Rect(
             viewRect.x,
             selectRandomSiteRect.yMax + spacing,
             viewRect.width,
             buttonHeight
            );
            if (Widgets.ButtonText(worldFactionsRect, "MpWorldFactions".Translate()))
            {
                Find.WindowStack.Add(new Dialog_FactionDuringLanding());
            }
            // END Buttons
        }

        private static void DoCreateFaction(IdeologyData chooseIdeoInfo, bool generateMap)
        {
            int playerId = Multiplayer.session.playerId;
            var prevState = Current.programStateInt;
            List<Pawn> startingPawns = new List<Pawn>();
            FactionCreationData factionCreationDto = new FactionCreationData();

            // OldComment: This is to force a sync
            // TODO: Make this clearer without a needed comment
            // LookUp Multiplayer.InInterface && Multiplayer.ShouldSync

            Current.programStateInt = ProgramState.Playing;

            try
            {
                if (Current.Game.InitData?.startingAndOptionalPawns is { } pawns)
                    for (int i = 0; i < Find.GameInitData.startingPawnCount; i++)
                    {
                        FactionCreator.SendPawnAnySize(playerId, pawns[i]); // FIXES row 421: a pawn over one command's size goes in parts
                        startingPawns.Add(pawns[i]);
                    }

                factionCreationDto.factionName = factionNameTextField;
                factionCreationDto.factionColor = factionColor;
                factionCreationDto.startingTile = Find.WorldInterface.SelectedTile;
                factionCreationDto.scenarioDef = chosenScenario;
                factionCreationDto.chooseIdeoInfo = chooseIdeoInfo;
                factionCreationDto.generateMap = generateMap;
                factionCreationDto.startingPossessions = GetStartingPossessions(startingPawns);
                factionCreationDto.setupNextMapFromTickZero = setupNextMapFromTickZero;
                // FIXES row 385: the custom xenotypes picked on the pawn page exist on this PC only (see PrepForMapGenWithCarriedXenotypes)
                factionCreationDto.customXenotypes = FactionCreator.CollectCustomXenotypes(Find.GameInitData.startingPawnCount);

                FactionCreator.CreateFaction(playerId, factionCreationDto);
            }
            finally
            {
                Current.programStateInt = prevState;
                // FIXES rows 236/237: the commands are sent; the synced event must find this PC's game as every other PC has it.
                RestoreGameStateAfterPages(keepInitDataForLabOff258: true);
            }
        }

        // 1.7 lab (FIXES rows 236/237, 26 Oct class sweep): the configuration pages change the GAME on the issuer only: the scenario
        // (InitializeDataForGameConfigurationPages) and the custom xenotype list (ScenPart_ConfigPage_ConfigureStartingPawnsBase
        // .PostIdeoChosen clears and refills it). Both are saved and read by the simulation (Find.Scenario every world tick and in
        // FactionCreator's synced event). Kept when the pages open, put back when they send (DoCreateFaction) or close without sending.
        private static Scenario gameScenarioBeforePages;
        private static List<CustomXenotype> customXenotypesBeforePages;

        internal static void KeepGameStateForPages()
        {
            gameScenarioBeforePages ??= Current.Game.Scenario;
            customXenotypesBeforePages ??= Current.Game.customXenotypeDatabase?.customXenotypes?.ToList();
        }

        internal static void RestoreGameStateAfterPages(bool keepInitDataForLabOff258 = false)
        {
            if (gameScenarioBeforePages != null)
            {
                // Lab switch (row 236 only): off = the scenario stays replaced, as before the fix. The xenotype part below is row 237, switched by LabOff.Row(237).
                if (!LabOff.Row(236) && Current.Game != null)
                    Current.Game.Scenario = gameScenarioBeforePages;
                gameScenarioBeforePages = null;
            }

            if (customXenotypesBeforePages != null)
            {
                var list = Current.Game?.customXenotypeDatabase?.customXenotypes;
                // Lab switch (row 237 only): off = the custom xenotype list stays as the pages left it, as before the fix.
                if (list != null && !LabOff.Row(237))
                {
                    list.Clear();
                    list.AddRange(customXenotypesBeforePages);
                }
                customXenotypesBeforePages = null;
            }

            if (Current.Game != null && !(keepInitDataForLabOff258 && LabOff.Row(258)))
                Current.Game.InitData = null;
        }

        private static void OpenScenarioChooser()
        {
            Find.WindowStack.Add(new Page_SelectScenario_Multifaction
            {
                curScen = chosenScenario?.scenario,
                onScenChosen = chosenScen =>
                {
                    var selectedDef = DefDatabase<ScenarioDef>.AllDefsListForReading.Find(def => def.scenario == chosenScen);

                    if (selectedDef != null)
                        chosenScenario = selectedDef;
                }
            });
        }
        private static void OpenConfigurationPages()
        {
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null || Multiplayer.Client == null || Multiplayer.reloading || TickPatch.Simulating)
                return;

            var gameConfigurationPages = new List<Page>();
            Page_ChooseIdeo_Multifaction ideologyConfigPage = null;
            Page_ConfigureStartingPawns pawnConfigPage = null;

            InitializeDataForGameConfigurationPages();

            ideologyConfigPage = TryGetIdeologyConfigurationPage();

            pawnConfigPage = new Page_ConfigureStartingPawns_Multifaction()
            {
                nextAct = () =>
                {
                    IdeologyData ideologyData = ideologyConfigPage?.GetIdeologyData() ?? new IdeologyData();
                    DoCreateFaction(ideologyData, true);
                }
            };

            if (ideologyConfigPage != null)
                gameConfigurationPages.Add(ideologyConfigPage);

            gameConfigurationPages.Add(pawnConfigPage);

            Find.WindowStack.Add(PageUtility.StitchedPages(gameConfigurationPages));
        }
        private static void InitializeDataForGameConfigurationPages()
        {
            KeepGameStateForPages();
            Current.Game.Scenario = chosenScenario?.scenario ?? Current.Game.Scenario;

            Current.Game.InitData = new GameInitData
            {
                startedFromEntry = true,
                gameToLoad = FactionCreator.preventSpecialCalculationPathInGenTicksTicksAbs
            };
        }

        private static List<ThingDefCount> GetStartingPossessions(List<Pawn> startingPawns)
        {
            Dictionary<Pawn, List<ThingDefCount>> allPossessions = Find.GameInitData.startingPossessions;
            List<ThingDefCount> startingPossessions = new List<ThingDefCount>();

            foreach (Pawn pawn in startingPawns)
            {
                startingPossessions.AddRange(allPossessions[pawn]);
            }

            return startingPossessions;
        }
        private static Page_ChooseIdeo_Multifaction TryGetIdeologyConfigurationPage()
        {
            Page_ChooseIdeo_Multifaction chooseIdeoPage = null;

            if (ModsConfig.IdeologyActive && !Find.IdeoManager.classicMode)
                chooseIdeoPage = new Page_ChooseIdeo_Multifaction();

            return chooseIdeoPage;
        }
        private static bool FactionCreationCanBeStarted()
        {
            if (Current.ProgramState != ProgramState.Playing || Current.Game == null || Multiplayer.Client == null || Multiplayer.reloading || TickPatch.Simulating)
                return false;

            var tileError = new StringBuilder();

            if (string.IsNullOrWhiteSpace(factionNameTextField))
            {
                ShowRejectInputMessage("MpEmptyFactionName".Translate());
                return false;
            }
            else if (Find.FactionManager.AllFactions.Any(f => f.Name == factionNameTextField))
            {
                ShowRejectInputMessage("MpTakenFactionName".Translate());
                return false;
            }
            else if (Find.WorldInterface.SelectedTile < 0)
            {
                ShowRejectInputMessage("MustSelectStartingSite".TranslateWithBackup("MustSelectLandingSite"));
                return false;
            }
            else if (!TileFinder.IsValidTileForNewSettlement(Find.WorldInterface.SelectedTile, tileError))
            {
                ShowRejectInputMessage(tileError.ToString());
                return false;
            }
            return true;
        }

        private static void ShowRejectInputMessage(string message)
        {
            Messages.Message(message, MessageTypeDefOf.RejectInput, historical: false);
        }
        public static void LabelWithIcon(Rect rect, string label, Texture2D labelIcon, Color iconColor, float labelIconScale = 1f)
        {
            float num = Mathf.Min((float)labelIcon.width, rect.height);
            Rect outerRect = new Rect(rect.x, rect.y, num, rect.height);
            rect.xMin += num;
            Color color = GUI.color;
            GUI.color = new Color(iconColor.r, iconColor.g, iconColor.b, iconColor.a * GUI.color.a);
            Widgets.DrawTextureFitted(outerRect, labelIcon, labelIconScale, 1f);
            GUI.color = color;
            Widgets.Label(rect, label);
        }
    }

    // FIXES row 257: a join point saves and reloads the game on every PC. With the configuration pages open, this PC's save holds
    // the pawn page's temporary faction and pawns and the scenario FactionSidebar keeps, and the reload cannot rebuild them (lab
    // c9soak_1: "Faction had no ideoligions after loading", Pawn_TrainingTracker PostLoadInit errors, the Settle lost). Close the
    // pages first, as Cancel does, so the save is the game every other PC has. The player opens Settle again after the join point.
    // Own class: a PC without pages (the arbiter too) returns before FactionSidebar's statics are touched. The join point runs in a
    // long event, where ids are not local: the close takes local ids, as FactionCreator.InitLocalVisuals does.
    internal static class SettlePagesAtJoinPoint
    {
        internal static bool Close()
        {
            var pages = Find.WindowStack?.Windows
                .Where(w => w is Page_ChooseIdeo_Multifaction or Page_ConfigureStartingPawns_Multifaction).ToList();
            if (pages == null || pages.Count == 0) return false;

            bool prevLocalIds = Patches.UniqueIdsPatch.useLocalIdsOverride;
            try
            {
                Patches.UniqueIdsPatch.useLocalIdsOverride = true;
                foreach (var page in pages)
                    Find.WindowStack.TryRemove(page, doCloseSound: false);
                FactionSidebar.RestoreGameStateAfterPages();
            }
            catch (System.Exception e)
            {
                Log.Error($"Multiplayer: closing the Settle pages before a join point failed (FIXES row 257): {e}");
            }
            finally
            {
                Patches.UniqueIdsPatch.useLocalIdsOverride = prevLocalIds;
            }
            return true;
        }
    }
}
