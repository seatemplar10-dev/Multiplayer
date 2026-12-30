using System;
using System.Diagnostics;
using Multiplayer.Common;
using Verse;

namespace Multiplayer.Client.Util;

/// <summary>
/// Zero-allocation per-frame stall & TPS drop telemetry logger.
/// Logs one compact [MP Stall] line to Player.log when a single frame exceeds 65ms
/// or when unpaused map TPS stays below 45% of target speed for 2+ seconds.
/// Never touches simulation state or Rand.
/// </summary>
internal static class StallTelemetry
{
    private const double FrameSpikeThresholdMs = 65.0;
    private const double FrameSpikeCooldownMs = 2000.0;
    private const double LowTpsWindowMs = 2000.0;
    private const double LowTpsCooldownMs = 5000.0;

    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    private static MultiplayerSession lastSession;
    private static long lastFrameTs;
    private static long lastSpikeLogTs;
    private static long lastLowTpsLogTs;
    private static long lowTpsStartTs;
    private static int prevGc0;
    private static int prevGc1;
    private static int prevGc2;

    public static void OnFrame(double doTickMs, int ticksBehind)
    {
        var session = Multiplayer.session;
        if (session == null || Multiplayer.IsReplay || TickPatch.Simulating || LongEventHandler.eventQueue.Count > 0)
        {
            Reset(session);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (session != lastSession || lastFrameTs == 0)
        {
            Reset(session);
            lastFrameTs = now;
            return;
        }

        double frameMs = (now - lastFrameTs) * TicksToMs;
        lastFrameTs = now;

        int gc0 = GC.CollectionCount(0);
        int gc1 = GC.CollectionCount(1);
        int gc2 = GC.CollectionCount(2);
        int d0 = gc0 - prevGc0;
        int d1 = gc1 - prevGc1;
        int d2 = gc2 - prevGc2;
        prevGc0 = gc0;
        prevGc1 = gc1;
        prevGc2 = gc2;

        if (frameMs >= FrameSpikeThresholdMs)
        {
            if (lastSpikeLogTs == 0 || (now - lastSpikeLogTs) * TicksToMs >= FrameSpikeCooldownMs)
            {
                lastSpikeLogTs = now;
                Emit("FRAME", frameMs, doTickMs, d0, d1, d2, ticksBehind);
            }
            return;
        }

        // Check sustained low TPS while unpaused on an active map
        var map = Find.CurrentMap;
        if (map == null || TickPatch.Frozen)
        {
            lowTpsStartTs = 0;
            return;
        }

        var speed = map.AsyncTime()?.DesiredTimeSpeed ?? TimeSpeed.Paused;
        float expectedTps = speed switch
        {
            TimeSpeed.Normal => 60f,
            TimeSpeed.Fast => 180f,
            TimeSpeed.Superfast => 360f,
            TimeSpeed.Ultrafast => 600f,
            _ => 0f
        };

        if (expectedTps <= 0f || IngameUIPatch.tps >= expectedTps * 0.45f)
        {
            lowTpsStartTs = 0;
            return;
        }

        if (lowTpsStartTs == 0)
        {
            lowTpsStartTs = now;
        }
        else if ((now - lowTpsStartTs) * TicksToMs >= LowTpsWindowMs &&
                 (lastLowTpsLogTs == 0 || (now - lastLowTpsLogTs) * TicksToMs >= LowTpsCooldownMs))
        {
            lastLowTpsLogTs = now;
            Emit("LOW_TPS", frameMs, doTickMs, d0, d1, d2, ticksBehind);
        }
    }

    private static void Reset(MultiplayerSession session)
    {
        lastSession = session;
        lastFrameTs = 0;
        lowTpsStartTs = 0;
        prevGc0 = GC.CollectionCount(0);
        prevGc1 = GC.CollectionCount(1);
        prevGc2 = GC.CollectionCount(2);
    }

    private static void Emit(string kind, double frameMs, double doTickMs, int d0, int d1, int d2, int ticksBehind)
    {
        long heapMb = GC.GetTotalMemory(false) / (1024L * 1024L);
        string serverInfo = "";
        var srv = Multiplayer.LocalServer;
        if (srv != null)
        {
            string worstName = "-";
            int worstBehind = -1;
            float worstFrame = 0f;
            try
            {
                foreach (var p in srv.PlayingIngamePlayers)
                {
                    if (p.ticksBehind > worstBehind || (p.ticksBehind == worstBehind && p.frameTime > worstFrame))
                    {
                        worstBehind = p.ticksBehind;
                        worstFrame = p.frameTime;
                        worstName = p.Username;
                    }
                }
            }
            catch { }
            serverInfo = $" srvStpt={srv.serverTimePerTick:F1}ms worst={worstName}(behind={worstBehind},ft={worstFrame:F1}ms)";
        }

        Log.Message($"[MP Stall] {kind} frame={frameMs:F1}ms doTick={doTickMs:F1}ms gc=+{d0}/+{d1}/+{d2} heap={heapMb}MB tps={IngameUIPatch.tps:F0} behind={ticksBehind} stpt={TickPatch.serverTimePerTick:F1}ms{serverInfo}");
    }
}
