using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.Client.Util;
using Multiplayer.Common;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Multiplayer.Client.AsyncTime;


[HarmonyPatch(typeof(GlobalControlsUtility), nameof(GlobalControlsUtility.DoTimespeedControls))]
public static class TimeControlPatch
{
    private static TimeVote[] GameSpeeds = { TimeVote.Paused, TimeVote.Normal, TimeVote.Fast, TimeVote.Superfast };

    private static bool ShouldReset => Event.current.shift && Multiplayer.GameComp.IsLowestWins;

    private static ITickable Tickable =>
        !WorldRendererUtility.WorldSelected && Multiplayer.GameComp.asyncTime
            ? Find.CurrentMap.AsyncTime()
            : Multiplayer.AsyncWorldTime;

    private static TimeVote CurTimeSpeedGame =>
        (TimeVote)(Multiplayer.IsReplay ? TickPatch.replayTimeSpeed : Tickable.DesiredTimeSpeed);

    private static TimeVote? CurTimeSpeedUI =>
        Multiplayer.IsReplay ? (TimeVote?)TickPatch.replayTimeSpeed :
        Multiplayer.GameComp.IsLowestWins ? Multiplayer.GameComp.LocalPlayerDataOrNull?.GetTimeVoteOrNull(Tickable.TickableId) : (TimeVote?)Tickable.DesiredTimeSpeed;

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> insts)
    {
        foreach (var inst in insts)
        {
            if (inst.operand as MethodInfo == AccessTools.Method(typeof(TimeControls), nameof(TimeControls.DoTimeControlsGUI)))
                inst.operand = AccessTools.Method(typeof(TimeControlPatch), nameof(DoTimeControlsGUI));

            yield return inst;

            if (inst.operand as ConstructorInfo == AccessTools.Constructor(typeof(Rect),
                    new[] { typeof(float), typeof(float), typeof(float), typeof(float) }))
            {
                yield return new CodeInstruction(OpCodes.Ldloca_S, 1);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(TimeControlPatch), nameof(ModifyRect)));
            }
        }
    }

    static void ModifyRect(ref Rect timerRect)
    {
        // Make space for time speed vote summary
        if (Multiplayer.Client != null && Multiplayer.GameComp.IsLowestWins)
            timerRect.yMin -= TimeControls.TimeButSize.y;
    }

    // Based on TimeControls.DoTimeControlsGUI
    private static void DoTimeControlsGUI(Rect timerRect)
    {
        if (Multiplayer.Client == null)
        {
            TimeControls.DoTimeControlsGUI(timerRect);
            return;
        }

        Widgets.BeginGroup(timerRect);
        Rect rect = new Rect(0f, 0f, TimeControls.TimeButSize.x, TimeControls.TimeButSize.y);

        if (AnyVotes(Tickable.TickableId))
        {
            var descRect = rect.Down(TimeControls.TimeButSize.y).Width(timerRect.width);

            Widgets.DrawHighlightIfMouseover(descRect);
            TooltipHandler.TipRegion(descRect, new TipSignal(
                MpUtil.TranslateWithDoubleNewLines("MpLowestWinsButtonsDesc", 3) + VoteCountDetailed(),
                483922
            ));

            if (Widgets.ButtonInvisible(descRect, false) && ShouldReset && Multiplayer.LocalServer != null)
                SendTimeVote(TimeVote.ResetTickable);
        }

        foreach (var speed in GameSpeeds)
        {
            if (Widgets.ButtonImage(rect, TexButton.SpeedButtonTextures[(uint)speed]))
            {
                // todo Move the host check to the server?
                if (ShouldReset && Multiplayer.LocalServer != null)
                    SendTimeVote(TimeVote.ResetTickable);
                else if (speed == TimeVote.Paused)
                    SendTimeVote(TogglePaused(CurTimeSpeedUI));
                else
                    SendTimeVote(speed);
            }

            if (speed == CurTimeSpeedGame)
                GUI.DrawTexture(rect, TexUI.HighlightTex);

            if (Multiplayer.GameComp.IsLowestWins)
                using (MpStyle.Set(TextAnchor.MiddleCenter))
                    Widgets.Label(rect.Down(TimeControls.TimeButSize.y), VoteCountLabel(speed));

            rect.x += rect.width;
        }

        float normalSpeed = Tickable.ActualRateMultiplier(TimeSpeed.Normal);
        float fastSpeed = Tickable.ActualRateMultiplier(TimeSpeed.Fast);

        if (normalSpeed == 0f) // Completely paused
            Widgets.DrawLineHorizontal(rect.width, rect.height / 2f, rect.width * 3f);
        else if (normalSpeed == fastSpeed) // Slowed down
            Widgets.DrawLineHorizontal(rect.width * 2f, rect.height / 2f, rect.width * 2f);

        Widgets.EndGroup();
        GenUI.AbsorbClicksInRect(timerRect);
        UIHighlighter.HighlightOpportunity(timerRect, "TimeControls");

        DoTimeControlsHotkeys();
    }

    private static void DoTimeControlsHotkeys()
    {
        if (Event.current.type != EventType.KeyDown)
            return;

        // Prevent multiple players changing the speed too quickly
        if (Time.realtimeSinceStartup - AsyncWorldTimeComp.lastSpeedChange < 0.4f)
            return;

        if (KeyBindingDefOf.TogglePause.KeyDownEvent)
        {
            SendTimeVote(ShouldReset ? TimeVote.PlayerResetTickable : TogglePaused(CurTimeSpeedUI));
            if (ShouldReset)
                prePauseTimeSpeed = null;
        }

        if (!Find.WindowStack.WindowsForcePause)
        {
            if (KeyBindingDefOf.TimeSpeed_Normal.KeyDownEvent)
                SendTimeVote(TimeVote.Normal);

            if (KeyBindingDefOf.TimeSpeed_Fast.KeyDownEvent)
                SendTimeVote(TimeVote.Fast);

            if (KeyBindingDefOf.TimeSpeed_Superfast.KeyDownEvent)
                SendTimeVote(TimeVote.Superfast);

            if (KeyBindingDefOf.TimeSpeed_Slower.KeyDownEvent && CurTimeSpeedUI != null && CurTimeSpeedUI != TimeVote.Paused)
                SendTimeVote(CurTimeSpeedUI.Value - 1);

            if (KeyBindingDefOf.TimeSpeed_Faster.KeyDownEvent && CurTimeSpeedUI != null && (TimeSpeed)CurTimeSpeedUI < TimeSpeed.Superfast)
                SendTimeVote(CurTimeSpeedUI.Value + 1);
        }

        if (Prefs.DevMode)
        {
            if (KeyBindingDefOf.TimeSpeed_Ultrafast.KeyDownEvent)
                SendTimeVote(TimeVote.Ultrafast);

            // Only for replaying
            if (KeyBindingDefOf.Dev_TickOnce.KeyDownEvent && CurTimeSpeedGame == TimeVote.Paused)
            {
                DoSingleTick();
                SoundDefOf.Clock_Stop.PlayOneShotOnCamera();
            }
        }
    }

    static bool AnyVotes(int tickableId)
    {
        return Multiplayer.GameComp.playerData.Values.Any(p => p.GetTimeVoteOrNull(tickableId) != null);
    }

    static IEnumerable<string> PlayerVotes(int tickableId, TimeVote vote)
    {
        return Multiplayer.GameComp.playerData
            .Where(p => p.Value.GetTimeVoteOrNull(Tickable.TickableId) == vote)
            .Select(p => Multiplayer.session.GetPlayerInfo(p.Key)?.username)
            .AllNotNull();
    }

    static string VoteCountLabel(TimeVote speed)
    {
        int votes = PlayerVotes(Tickable.TickableId, speed).Count();
        if (votes == 0) return "";
        return (CurTimeSpeedUI == speed ? $"{votes} ▲" : $"{votes}");
    }

    static string VoteCountDetailed()
    {
        if (!AnyVotes(Tickable.TickableId)) return "";
        var result = "\n";
        for (var speed = TimeVote.Paused; speed <= TimeVote.Ultrafast; speed++)
        {
            var players = PlayerVotes(Tickable.TickableId, speed).JoinStringsAtMost();
            if (!players.NullOrEmpty())
                result += $"\n{speed}: {players}";
        }
        return result;
    }

    public static TimeVote? prePauseTimeSpeed;

    private static TimeVote TogglePaused(TimeVote? fromSpeed)
    {
        if (fromSpeed == null)
        {
            if (CurTimeSpeedGame != TimeVote.Paused)
            {
                prePauseTimeSpeed = CurTimeSpeedGame;
                return TimeVote.Paused;
            }

            var lowestNotPaused = Multiplayer.GameComp.GetLowestTimeVote(Tickable.TickableId, true);
            if (lowestNotPaused != TimeSpeed.Paused)
                return (TimeVote)lowestNotPaused;
        }

        if (fromSpeed != null && fromSpeed != TimeVote.Paused)
        {
            prePauseTimeSpeed = fromSpeed;
            return TimeVote.Paused;
        }

        if (prePauseTimeSpeed != null && prePauseTimeSpeed != fromSpeed)
            return prePauseTimeSpeed.Value;

        return TimeVote.Normal;
    }

    private static void SendTimeVote(TimeVote vote)
    {
        if (Multiplayer.IsReplay)
            TickPatch.replayTimeSpeed = (TimeSpeed)vote;

        if (vote != CurTimeSpeedUI)
            if (Multiplayer.GameComp.IsLowestWins)
                Multiplayer.Client.SendCommand(CommandType.TimeSpeedVote, ScheduledCommand.Global, (byte)vote, Tickable.TickableId);
            else
                MpTimeControls.SendTimeChange(Tickable, (TimeSpeed)vote);

        if (Event.current.type == EventType.KeyDown)
            Event.current.Use();

        TimeControls.PlaySoundOf(vote >= TimeVote.PlayerResetTickable ? TimeSpeed.Paused : (TimeSpeed)vote);
    }

    private static void DoSingleTick()
    {
        if (TickPatch.Timer < TickPatch.tickUntil)
        {
            var replaySpeed = TickPatch.replayTimeSpeed;
            TickPatch.replayTimeSpeed = TimeSpeed.Normal;
            TickPatch.ticksToRun = 1;

            TickPatch.DoUpdate(out _);

            TickPatch.ticksToRun = 0;
            TickPatch.replayTimeSpeed = replaySpeed;
        }
    }
}

[HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.ShowGroupFrames), MethodType.Getter)]
static class AlwaysShowColonistBarFrames
{
    static void Postfix(ref bool __result)
    {
        if (Multiplayer.Client == null) return;
        __result = true;
    }
}


[HarmonyPatch(typeof(ColonistBar), nameof(ColonistBar.ColonistBarOnGUI))]
public static class ColonistBarTimeControl
{
    public static Color normalBgColor = new Color(0.5f, 0.5f, 0.5f, 0.4f);
    public static Color pauseBgColor = new Color(1f, 0.5f, 0.5f, 0.4f);
    public static float btnWidth = TimeControls.TimeButSize.x;
    public static float btnHeight = TimeControls.TimeButSize.y;

    private static Dictionary<Vector2, float> flashDict = new Dictionary<Vector2, float>();
    private static float flashInterval = 6f;
    private static Color flashColor = Color.red;

    // Optional integration with UI Rethemed - Colonist Portrait (3847790828):
    // when its themed bar is active, anchor below its actual rendered Cluster.frame (which includes
    // titles and weapon strips) instead of vanilla GroupFrameRect so || and Dialogs never overlap portraits.
    private static bool uiRethemedProbed;
    private static Func<bool> uiRethemedBarOn;
    private static Func<IList> uiRethemedClustersGetter;
    private static Func<object, Rect> uiRethemedClusterFrameGetter;

    private static bool IsSpectator =>
        Multiplayer.Client != null &&
        Multiplayer.RealPlayerFaction == Multiplayer.WorldComp.spectatorFaction;

    // Priority above Priority.First (800) so mouse events on || and Dialogs are handled and consumed
    // BEFORE colonist-bar replacement mods (e.g. UI Rethemed at Priority 800 returning false).
    [HarmonyPriority(Priority.First + 100)]
    static bool Prefix(ref bool __state)
    {
        if (IsSpectator)
            return false;

        if (Event.current.type is EventType.MouseDown or EventType.MouseUp)
        {
            DrawButtons();
            __state = true;
        }

        return true;
    }

    static void Postfix(bool __state)
    {
        if (!__state && !IsSpectator)
            DrawButtons();
    }

    private static bool TryGetGroupButtonAnchor(ColonistBar bar, int group, out float anchorX, out float anchorY)
    {
        anchorX = 0f;
        anchorY = 0f;

        if (!uiRethemedProbed)
        {
            uiRethemedProbed = true;
            try
            {
                var partType = AccessTools.TypeByName("UIRethemed.ColonistPortrait.PortraitPart");
                var layoutType = AccessTools.TypeByName("UIRethemed.ColonistPortrait.BarLayout");
                var clusterType = AccessTools.TypeByName("UIRethemed.ColonistPortrait.Cluster");
                var barOnGetter = partType != null ? AccessTools.PropertyGetter(partType, "BarOn") : null;
                if (barOnGetter != null && layoutType != null && clusterType != null)
                {
                    var clustersField = AccessTools.Field(layoutType, "Clusters");
                    var frameField = AccessTools.Field(clusterType, "frame");
                    if (clustersField != null && frameField != null && frameField.FieldType == typeof(Rect))
                    {
                        uiRethemedBarOn = AccessTools.MethodDelegate<Func<bool>>(barOnGetter);
                        uiRethemedClustersGetter = System.Linq.Expressions.Expression.Lambda<Func<IList>>(
                            System.Linq.Expressions.Expression.Convert(
                                System.Linq.Expressions.Expression.Field(null, clustersField),
                                typeof(IList))).Compile();
                        var pObj = System.Linq.Expressions.Expression.Parameter(typeof(object), "c");
                        uiRethemedClusterFrameGetter = System.Linq.Expressions.Expression.Lambda<Func<object, Rect>>(
                            System.Linq.Expressions.Expression.Field(
                                System.Linq.Expressions.Expression.Convert(pObj, clusterType),
                                frameField),
                            pObj).Compile();
                    }
                }
            }
            catch (Exception)
            {
                uiRethemedBarOn = null;
                uiRethemedClustersGetter = null;
                uiRethemedClusterFrameGetter = null;
            }
        }

        if (uiRethemedBarOn != null && uiRethemedClustersGetter != null && uiRethemedClusterFrameGetter != null)
        {
            try
            {
                var clusters = uiRethemedBarOn() ? uiRethemedClustersGetter() : null;
                if (clusters != null && group >= 0 && group < clusters.Count)
                {
                    var cluster = clusters[group];
                    if (cluster == null)
                        return false;
                    Rect frame = uiRethemedClusterFrameGetter(cluster);
                    if (frame.width <= 0f || frame.height <= 0f)
                        return false; // Folded-into-square or hidden cluster: skip rather than clamping parked (-10000) coords

                    const float gap = 4f;
                    float totalW = btnWidth + 70f;
                    Rect below = new Rect(frame.x, frame.yMax + gap, totalW, btnHeight);

                    // If UI Rethemed stacked another row right beneath this frame (ShelfGap = 6px), avoid covering row 2:
                    // first try placing beside the frame on the right; if that overlaps or overflows screen, drop below the lowest blocking frame.
                    bool belowBlocked = false;
                    float lowestBlockerYMax = frame.yMax;
                    for (int i = 0; i < clusters.Count; i++)
                    {
                        if (i == group) continue;
                        var otherObj = clusters[i];
                        if (otherObj == null) continue;
                        Rect other = uiRethemedClusterFrameGetter(otherObj);
                        if (other.width <= 0f || other.height <= 0f)
                            continue;
                        if (below.Overlaps(other))
                        {
                            belowBlocked = true;
                            if (other.yMax > lowestBlockerYMax)
                                lowestBlockerYMax = other.yMax;
                        }
                    }

                    if (!belowBlocked)
                    {
                        anchorX = frame.x;
                        anchorY = frame.yMax + gap;
                        return true;
                    }

                    Rect rightCandidate = new Rect(frame.xMax + gap, frame.y, totalW, btnHeight);
                    bool rightBlocked = rightCandidate.xMax > UI.screenWidth - 4f;
                    if (!rightBlocked)
                    {
                        for (int i = 0; i < clusters.Count; i++)
                        {
                            if (i == group) continue;
                            var otherObj = clusters[i];
                            if (otherObj == null) continue;
                            Rect other = uiRethemedClusterFrameGetter(otherObj);
                            if (other.width <= 0f || other.height <= 0f)
                                continue;
                            if (rightCandidate.Overlaps(other))
                            {
                                rightBlocked = true;
                                break;
                            }
                        }
                    }

                    if (!rightBlocked)
                    {
                        anchorX = rightCandidate.x;
                        anchorY = rightCandidate.y;
                        return true;
                    }

                    // Drop below the lowest overlapping shelf
                    for (int pass = 0; pass < clusters.Count; pass++)
                    {
                        Rect dropped = new Rect(frame.x, lowestBlockerYMax + gap, totalW, btnHeight);
                        bool extended = false;
                        for (int i = 0; i < clusters.Count; i++)
                        {
                            if (i == group) continue;
                            var otherObj = clusters[i];
                            if (otherObj == null) continue;
                            Rect other = uiRethemedClusterFrameGetter(otherObj);
                            if (other.width <= 0f || other.height <= 0f)
                                continue;
                            if (dropped.Overlaps(other) && other.yMax > lowestBlockerYMax)
                            {
                                lowestBlockerYMax = other.yMax;
                                extended = true;
                            }
                        }
                        if (!extended) break;
                    }

                    anchorX = frame.x;
                    anchorY = lowestBlockerYMax + gap;
                    return true;
                }
            }
            catch (Exception)
            {
                // Fall back to vanilla GroupFrameRect on any unexpected UI mod state
            }
        }

        try
        {
            Rect groupBar = bar.drawer.GroupFrameRect(group);
            if (groupBar.width <= 0f || groupBar.height <= 0f || groupBar.x < -5000f || groupBar.y < -5000f)
                return false;
            anchorX = groupBar.x;
            anchorY = groupBar.yMax;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void DrawButtons()
    {
        if (Multiplayer.Client == null) return;

        ColonistBar bar = Find.ColonistBar;
        if (!bar.Visible || bar.Entries.Count == 0) return;

        int curGroup = -1;
        foreach (var entry in bar.Entries)
        {
            if (curGroup == entry.group) continue;
            curGroup = entry.group;

            ITickable entryTickable = entry.map?.AsyncTime();
            if (entryTickable == null) entryTickable = Multiplayer.AsyncWorldTime;

            if (!TryGetGroupButtonAnchor(bar, entry.group, out float rawX, out float rawY))
                continue;

            float drawXPos = Mathf.Clamp(rawX, 4f, Mathf.Max(4f, UI.screenWidth - btnWidth - 74f));
            float drawYPos = Mathf.Clamp(rawY, 4f, Mathf.Max(4f, UI.screenHeight - btnHeight - 40f));
            Color bgColor = (entryTickable.ActualRateMultiplier(TimeSpeed.Normal) == 0f) ? pauseBgColor : normalBgColor;
            Vector2 flashPos = new Vector2(drawXPos + btnWidth / 2, drawYPos + btnHeight / 2);

            List<FloatMenuOption> options = GetBlockingWindowOptions(entry, entryTickable);

            if (Multiplayer.GameComp.asyncTime)
            {
                Rect button = new Rect(drawXPos, drawYPos, btnWidth, btnHeight);

                if (entry.map != null)
                {
                    MpTimeControls.TimeControlButton(button, bgColor, entryTickable);
                    GenUI.AbsorbClicksInRect(button);
                    drawXPos += TimeControls.TimeButSize.x;
                }
                else if (entryTickable.ActualRateMultiplier(TimeSpeed.Normal) == 0f)
                {
                    MpTimeControls.TimeIndicateBlockingPause(button, bgColor, options);
                    GenUI.AbsorbClicksInRect(button);
                    drawXPos += TimeControls.TimeButSize.x;
                }
            }
            else if (entryTickable.TickRateMultiplier(TimeSpeed.Normal) == 0f)
            {
                Rect button = new Rect(drawXPos, drawYPos, btnWidth, btnHeight);
                MpTimeControls.TimeIndicateBlockingPause(button, bgColor, options);
                GenUI.AbsorbClicksInRect(button);
                drawXPos += TimeControls.TimeButSize.x;

                float pauseTime = flashDict.GetValueOrDefault(flashPos);
                if (flashDict.ContainsKey(flashPos))
                {
                    // Draw flash for ongoing blocking pause
                    DrawPauseFlash(flashPos);
                }
                else
                {
                    // There is a new blocking pause
                    flashDict.Add(flashPos, Time.time);
                }
            }

            if (entryTickable.ActualRateMultiplier(TimeSpeed.Normal) != 0f && flashDict.ContainsKey(flashPos))
            {
                // No longer any blocking pauses, stop flashing here
                flashDict.Remove(flashPos);
            }

            if (!options.NullOrEmpty())
            {
                Rect dialogBtn = new Rect(drawXPos, drawYPos, 70, btnHeight);
                DrawWindowShortcuts(dialogBtn, bgColor, options);
                GenUI.AbsorbClicksInRect(dialogBtn);
            }
        }
    }

    static void DrawWindowShortcuts(Rect button, Color bgColor, List<FloatMenuOption> options)
    {
        Widgets.DrawRectFast(button, bgColor);

        using (MpStyle.Set(GameFont.Tiny))
            if (Widgets.ButtonText(button, "MpDialogsButton".Translate()))
                Find.WindowStack.Add(new FloatMenu(options));
    }

    static List<FloatMenuOption> GetBlockingWindowOptions(ColonistBar.Entry entry, ITickable tickable)
    {
        return Multiplayer.WorldComp.sessionManager.AllSessions
            .ConcatIfNotNull(entry.map?.MpComp().sessionManager.AllSessions)
            .Select(s => s.GetBlockingWindowOptions(entry)).AllNotNull().ToList();
    }

    static void SwitchToMapOrWorld(Map map)
    {
        if (map == null)
        {
            Find.World.renderer.wantedMode = WorldRenderMode.Planet;
        }
        else
        {
            if (WorldRendererUtility.WorldSelected) CameraJumper.TryHideWorld();
            Current.Game.CurrentMap = map;
        }
    }

    static void DrawPauseFlash(Vector2 pos)
    {
        float pauseTime = flashDict.GetValueOrDefault(pos);
        float pauseDuration = Time.time - pauseTime;

        // Only flash at flashInterval from the time the blocking pause began
        if (pauseDuration > 0f && pauseDuration % flashInterval < 1f)
        {
            GenUI.DrawFlash(pos.x, pos.y, UI.screenWidth * 0.6f, Pulser.PulseBrightness(1f, 1f, pauseDuration) * 0.4f, flashColor);
        }
    }
}

[HarmonyPatch(typeof(MainButtonWorker), nameof(MainButtonWorker.DoButton))]
static class MainButtonWorldTimeControl
{
    static void Prefix(MainButtonWorker __instance, Rect rect, ref Rect? __state)
    {
        if (Multiplayer.Client == null) return;
        if (__instance.def != MainButtonDefOf.World) return;
        if (__instance.Disabled) return;
        if (Find.CurrentMap == null) return;
        if (!Multiplayer.GameComp.asyncTime) return;

        Rect button = new Rect(rect.xMax - TimeControls.TimeButSize.x - 5f,
            rect.y + (rect.height - TimeControls.TimeButSize.y) / 2f, TimeControls.TimeButSize.x,
            TimeControls.TimeButSize.y);
        __state = button;

        if (Event.current.type is EventType.MouseDown or EventType.MouseUp)
            MpTimeControls.TimeControlButton(__state.Value, ColonistBarTimeControl.normalBgColor, Multiplayer.AsyncWorldTime);
    }

    static void Postfix(MainButtonWorker __instance, Rect? __state)
    {
        if (__state == null) return;

        if (Event.current.type == EventType.Repaint)
            MpTimeControls.TimeControlButton(__state.Value, ColonistBarTimeControl.normalBgColor, Multiplayer.AsyncWorldTime);
    }
}

static class MpTimeControls
{
    public static void TimeIndicateBlockingPause(Rect button, Color bgColor, List<FloatMenuOption> options = null)
    {
        Widgets.DrawRectFast(button, bgColor);
        if (Widgets.ButtonImage(button, TexButton.SpeedButtonTextures[0], doMouseoverSound: !options.NullOrEmpty()) && !options.NullOrEmpty())
            Find.WindowStack.Add(new FloatMenu(options));
    }

    public static void TimeControlButton(Rect button, Color bgColor, ITickable tickable)
    {
        int speed = (int)tickable.DesiredTimeSpeed;
        if (tickable.ActualRateMultiplier(TimeSpeed.Normal) == 0f)
            speed = 0;

        Widgets.DrawRectFast(button, bgColor);
        if (Widgets.ButtonImage(button, TexButton.SpeedButtonTextures[speed]))
        {
            int dir = Event.current.button == 0 ? 1 : -1;
            SendTimeChange(tickable, (TimeSpeed)GenMath.PositiveMod(speed + dir, (int)TimeSpeed.Ultrafast));
            Event.current.Use();
        }
    }

    public static void SendTimeChange(ITickable tickable, TimeSpeed newSpeed)
    {
        if (tickable is AsyncWorldTimeComp)
            Multiplayer.Client.SendCommand(CommandType.GlobalTimeSpeed, ScheduledCommand.Global, (byte)newSpeed);
        else if (tickable is AsyncTimeComp comp)
            Multiplayer.Client.SendCommand(CommandType.MapTimeSpeed, comp.map.uniqueID, (byte)newSpeed);
    }
}
