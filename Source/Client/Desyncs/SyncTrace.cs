using System;
using Multiplayer.Common;
using Verse;

namespace Multiplayer.Client.Desyncs;

// Records a deterministic trace marker when a simulation tick, command, or long-event finalizer throws.
// On a 1-sided exception, the extra trace entry immediately flags a desync at the exact tick where the throw happened.
// On a 2-sided exception, hashDetail: false hashes only the stable site/subject/exception-type key so per-PC paths or
// messages never cause a false trace-hash divergence.
public static class SyncTrace
{
    public static void Poison(string site, string subject, Exception e, bool requireSimActive = true)
    {
        try
        {
            if (Multiplayer.Client == null) return;
            if (Multiplayer.game?.gameComp == null || Multiplayer.game.sync == null) return;
            if (Multiplayer.IsReplay) return;
            if (TickPatch.Simulating) return;
            if (requireSimActive && !Multiplayer.Ticking && !Multiplayer.ExecutingCmds) return;
            if (!Multiplayer.game.gameComp.logDesyncTraces) return;
            if (Multiplayer.settings == null || Multiplayer.settings.desyncTracingMode == DesyncTracingMode.None) return;
            if (!UnityData.IsInMainThread) return;

            string exType = e?.GetType().FullName ?? "Exception";
            string stableKey = $"POISON|{site ?? "?"}|{subject ?? "?"}|{exType}";

            string msg = (e?.Message ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (msg.Length > 180)
                msg = msg.Substring(0, 180) + "...";

            string topFrame = string.Empty;
            if (!string.IsNullOrEmpty(e?.StackTrace))
            {
                int nl = e.StackTrace.IndexOf('\n');
                topFrame = (nl >= 0 ? e.StackTrace.Substring(0, nl) : e.StackTrace).Trim().Replace('\r', ' ');
                if (topFrame.Length > 140)
                    topFrame = topFrame.Substring(0, 140) + "...";
            }

            string detail = string.IsNullOrEmpty(topFrame) ? msg : $"{msg} @ {topFrame}";
            Multiplayer.game.sync.TryAddInfoForDesyncLog(stableKey, detail, hashDetail: false);
        }
        catch
        {
            // Never throw from an exception handler
        }
    }
}
