using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.Client.Patches;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Client
{
    // RimWorld 1.7 (Waylith) guards for the arbiter, which runs with -headless: no window, UI.screenWidth 0, and
    // nobody reads anything but its stdout log.

    /// Verse.Log stops logging for good after 10,000 messages and turns Debug.unityLogger off with it, which also
    /// ends the stdout mirror the arbiter's log file is made from (Log.Notify_MessageReceivedThreadedInternal). A
    /// joiner on a big mod list writes more than that while it loads, so the arbiter's log would stop before it even
    /// joined. The arbiter never counts messages (debug builds do the same for everyone: DisableLogMessageLimit).
    /// An early patch: the count starts with the first message, long before the main patches are applied.
    [EarlyPatch]
    [HarmonyPatch(typeof(Log), nameof(Log.Notify_MessageReceivedThreadedInternal))]
    static class ArbiterNoLogMessageLimit
    {
        static bool Prepare(MethodBase original)
        {
            if (!Multiplayer.arbiterInstance) return false;

            // Prepare runs once without and once with the target; reset only once, in case the limit was reached
            // before Multiplayer loaded
            if (original != null && Log.reachedMaxMessagesLimit)
                Log.ResetMessageCount();

            return true;
        }

        static bool Prefix() => false;
    }

    /// Waylith's headless loop (EngineApplication.RunHeadlessLoop) never dispatches OnGUI, AND in windowed mode
    /// EngineApplication.RunFrame skips FrameRenderer/ImguiDispatch while the window is minimized or occluded
    /// (Window.ShouldPresent == false / SurfaceSize.IsZero) while continuing to pump OnUpdate when runInBackground=true.
    /// A synchronous long event with a text and the standard window waits until LongEventHandler.DrawLongEventWindowContents
    /// sets alreadyDisplayed on a Repaint (QueuedLongEvent.ShouldWaitUntilDisplayed), so on a headless instance or a
    /// minimized Waylith window it never runs (freezing MpCreatingJoinPoint, WX_Preparing, MpSaving, etc. indefinitely).
    /// Headless/arbiter marks alreadyDisplayed immediately; windowed MP sessions (or Mp* events) unblock after 8 consecutive
    /// Update() frames without an OnGUI Repaint so visible windows still paint normally while minimized windows never deadlock.
    [HarmonyPatch(typeof(LongEventHandler), nameof(LongEventHandler.LongEventsUpdate))]
    static class HeadlessLongEventDisplayed
    {
        private const int MinimizedFallbackFrames = 8;
        private static readonly bool AlwaysHeadless =
            Multiplayer.arbiterInstance || GenCommandLine.CommandLineArgPassed("headless");

        private static LongEventHandler.QueuedLongEvent lastWaitingEvent;
        private static int waitingFrames;

        static void Prefix()
        {
            var current = LongEventHandler.currentEvent;
            if (current == null || current.alreadyDisplayed || !current.ShouldWaitUntilDisplayed)
            {
                lastWaitingEvent = null;
                waitingFrames = 0;
                return;
            }

            bool inMpOrMpEvent = Multiplayer.Client != null
                || (current.eventTextKey != null && current.eventTextKey.StartsWith("Mp", System.StringComparison.Ordinal));

            if (!ReferenceEquals(current, lastWaitingEvent))
            {
                lastWaitingEvent = current;
                waitingFrames = 1;
            }
            else
            {
                waitingFrames++;
            }

            if (Util.EngineWallsCore.ShouldUnblockUndisplayedLongEvent(AlwaysHeadless, inMpOrMpEvent, waitingFrames, MinimizedFallbackFrames))
            {
                current.alreadyDisplayed = true;
                if (!AlwaysHeadless)
                    Log.Message($"[Multiplayer] Unblocked synchronous long event '{current.eventTextKey ?? current.eventText}' after {waitingFrames} frames without OnGUI repaint (window minimized/occluded)");
                lastWaitingEvent = null;
                waitingFrames = 0;
            }
        }
    }

    /// With -headless, UI.screenWidth is 0, so the colonist bar's maximum width (screen width - 520) is negative and
    /// ColonistBarDrawLocsFinder.FindBestScale loops forever looking for a scale at which a row fits. Anything that
    /// reads ColonistBar.Entries reaches it (the lab's headless observer hung there inside one frame through Moody's
    /// window update). A hung arbiter that stays connected is worse than none: while it plays, the server takes world
    /// data and sync opinions only from the arbiter. The arbiter draws no colonist bar, so the layout is skipped: one
    /// location per entry (callers index the locations by entry), scale 1.
    /// Applied only to the arbiter and to -headless instances; a game with a window never gets this patch.
    [HarmonyPatch]
    static class ArbiterHeadlessColonistBar
    {
        // UI.screenWidth below this leaves the bar too little width to ever fit a row
        public const int MinScreenWidth = 600;

        static bool Prepare() => Multiplayer.arbiterInstance || GenCommandLine.CommandLineArgPassed("headless");

        static MethodBase TargetMethod() =>
            AccessTools.Method(typeof(ColonistBarDrawLocsFinder), nameof(ColonistBarDrawLocsFinder.CalculateDrawLocs),
                [typeof(List<Vector2>), typeof(float).MakeByRefType(), typeof(int)]);

        static bool Prefix(List<Vector2> outDrawLocs, out float scale)
        {
            scale = 1f;
            if (!Multiplayer.arbiterInstance && UI.screenWidth >= MinScreenWidth) return true;

            outDrawLocs.Clear();
            int entries = (Find.UIRoot as UIRoot_Play)?.mapUI?.colonistBar?.cachedEntries?.Count ?? 0;
            for (int i = 0; i < entries; i++)
                outDrawLocs.Add(Vector2.zero);
            return false;
        }
    }

    /// A headless instance has no audio: once MusicManagerPlay picks a song (a raid starts combat music),
    /// ChooseNextSong finds no weighted song ("RandomElementByWeight with totalWeight=0") and PlaySong throws a
    /// NullReferenceException every frame. 1.7 lab mp89 (FIXES row 122): 153,818 such exceptions, each logged with its stack
    /// (the arbiter has no log limit), until the arbiter fell behind and timed out on the network during a resync.
    /// The arbiter plays no music, so its music update is skipped. Applied only to the arbiter and to -headless instances.
    [HarmonyPatch(typeof(MusicManagerPlay), nameof(MusicManagerPlay.MusicUpdate))]
    static class ArbiterHeadlessNoMusic
    {
        // lab switch row 122 (wave 2, 17 Nov): off = old behaviour
        static bool Prepare() => !LabOff.Row(122) && (Multiplayer.arbiterInstance || GenCommandLine.CommandLineArgPassed("headless"));

        static bool Prefix() => false;
    }
}
