using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using JetBrains.Annotations;
using Multiplayer.Common;
using Multiplayer.Common.Util;
using RimWorld;
using UnityEngine;
using Verse;
using CompressionLevel = System.IO.Compression.CompressionLevel;

namespace Multiplayer.Client.Desyncs;

public class SaveableDesyncInfo(
    SyncCoordinator coordinator,
    ClientSyncOpinion local,
    ClientSyncOpinion remote,
    int diffAt,
    bool diffAtFound)
{
    public readonly ClientSyncOpinion local = local;
    public readonly ClientSyncOpinion remote = remote;
    public readonly int diffAt = diffAt;
    private readonly Task<string> metadata = Task.Run(MetadataGenerator.Generate);
    private readonly Task<FileInfo> replay = Task.Run(SaveReplayIfApplicable);

    // FIXES row 315: built with the report in SyncCoordinator.HandleDesync, on the main thread, after the PC stopped ticking
    private readonly string traceWarning = DesyncEvidence.WarnIfNoTraces(local, remote);
    private readonly List<(int mapId, string text)> thingLists = DesyncEvidence.ThingListsForSplit(local, remote);
    private readonly string randRingDump = DeferredStackTracing.FormatRandRing();

    public bool ReadyToSave => metadata.IsCompleted && replay.IsCompleted;

    // FIXES row 446: the report is written once, by the window or (if the window is gone first) when the tasks end
    private DesyncReportWriter<HostInfo> writer;
    private DesyncReportWriter<HostInfo> Writer => writer ??= new DesyncReportWriter<HostInfo>(
        Task.WhenAll(metadata, replay), Save, OnMainThread.Enqueue, text => Log.Message(text));

    public bool Written => Writer.Written;
    public bool TryWriteOnce([CanBeNull] HostInfo hostInfo) => Writer.TryWrite(hostInfo, false);

    // FIXES row 446 (c): the late write runs after Rejoiner.DoRejoin dropped the game, so GetDesyncDetails threw
    // (Multiplayer.GameComp NRE) and left an empty zip (lab 446f5_1123). Take the game-state lines when the write is
    // armed: DoRejoin, ClearWindowStack and PostClose arm it while the game still exists.
    private string details;

    public void WriteWhenReady(Func<HostInfo> hostNow)
    {
        try { details ??= GetDesyncDetails(); }
        catch (Exception e) { Log.Warning($"Multiplayer: desync details not taken at arm time: {e.Message}"); }
        Writer.WriteWhenReady(hostNow);
    }

    public string Save([CanBeNull] HostInfo hostInfo)
    {
        var watch = Stopwatch.StartNew();
        string savedPath = null;

        try
        {
            var desyncFilePath = FindFileNameForNextDesyncFile();
            var zipPath = Path.Combine(Multiplayer.DesyncsDir, desyncFilePath + ".zip");
            using var zip = MpZipFile.Open(zipPath, ZipArchiveMode.Create);
            savedPath = zipPath;

            zip.AddEntry("desync_info", details ?? GetDesyncDetails());

            zip.AddEntry("local_traces.txt", GetLocalTraces());
            zip.AddEntry("local_rand_ring.txt", randRingDump);
            zip.AddEntry("host_traces.txt", hostInfo?.Traces ?? "No host traces");

            foreach (var (mapId, text) in thingLists)
                zip.AddEntry($"local_things_map{mapId}.txt", text);

            zip.AddEntry("local_jitted_methods.txt", JittedMethods.GetJittedMethodsString());
            zip.AddEntry("host_jitted_methods.txt", hostInfo?.JittedMethods ?? "No host jitted methods");

            var extraLogs = LogGenerator.PrepareLogData();
            if (extraLogs != null) zip.AddEntry("local_logs.txt", extraLogs);

            zip.AddEntry("local_metadata.txt", metadata.Result);

            try
            {
                replay.Wait();
            }
            catch (AggregateException e)
            {
                if (e.InnerExceptions.SingleOrDefault(inner => inner is TaskCanceledException) == null) throw;
            }
            if (replay.IsCompletedSuccessfully) {
                var replayFile = replay.Result;
                zip.CreateEntryFromFile(replayFile.FullName, "replay.rwmts", CompressionLevel.NoCompression);
                DeleteFileSilent(replayFile);
            }
        }
        catch (Exception e)
        {
            Log.Error($"Exception writing desync info: {e}");
        }

        Log.Message($"Desync info writing took {watch.ElapsedMilliseconds}");
        return savedPath;
    }

    private string GetLocalTraces()
    {
        var traceMessage = traceWarning != null ? traceWarning + "\n\n" : "";
        var localCount = local.desyncStackTraceHashes.Count;
        var remoteCount = remote.desyncStackTraceHashes.Count;
        int count = Math.Min(localCount, remoteCount);

        if (diffAt == -1)
        {
            if (count == 0)
            {
                return traceMessage + $"No traces (remote: {remoteCount}, local: {localCount})";
            }

            traceMessage += "Note: trace hashes are equal between local and remote\n\n";
        }
        else if (!diffAtFound)
        {
            traceMessage += "Note: traces differ in amount, but the existing ones are equal. This means that a tick" +
                           " has ended sooner on one of the connection sides\n\n";
        }

        traceMessage += local.GetFormattedStackTracesForRange(diffAt);
        return traceMessage;
    }

    private string GetDesyncDetails()
    {
        var desyncInfo = new StringBuilder();

        desyncInfo
            .AppendLine("###Tick Data###")
            .AppendLine($"Arbiter Connected And Playing|||{Multiplayer.session?.ArbiterPlaying.ToStringSafe() ?? "no session"}")
            .AppendLine($"Last Valid Tick - Local|||{coordinator.lastValidTick}")
            .AppendLine($"Last Valid Tick - Arbiter|||{coordinator.arbiterWasPlayingOnLastValidTick}")
            .AppendLine("\n###Version Data###")
            .AppendLine($"Multiplayer Mod Version|||{MpVersion.Version}")
            .AppendLine($"Rimworld Version and Rev|||{VersionControl.CurrentVersionStringWithRev}")
            .AppendLine("\n###Debug Options###")
            .AppendLine($"Multiplayer Debug Build - Client|||{MpVersion.IsDebug}")
            .AppendLine($"Multiplayer Debug Mode - Host|||{Multiplayer.game?.gameComp?.debugMode.ToStringSafe() ?? "no game"}")
            .AppendLine($"Rimworld Developer Mode - Client|||{Prefs.DevMode}")
            .AppendLine($"Desync Tracing Mode - Client|||{Multiplayer.settings.desyncTracingMode}{(DeferredStackTracing.FastBoostActive ? $" (boosted->Fast, {DeferredStackTracing.BoostFastTicksRemaining}t left)" : "")}{(DeferredStackTracing.HashManagedFrames ? " +frame hash" : "")}")
            .AppendLine($"Fast Trace Cache - Client|||{(FastManagedTrace.Supported ? FastManagedTrace.Stats : "unwinder not supported here")}")
            .AppendLine($"Trace Hashes - Local / Remote|||{local.desyncStackTraceHashes.Count} / {remote.desyncStackTraceHashes.Count}")
            .AppendLine($"Trace Warning|||{traceWarning ?? "none"}")
            .AppendLine($"Thing Lists In Zip|||{(thingLists.Count > 0 ? string.Join(", ", thingLists.Select(t => $"local_things_map{t.mapId}.txt")) : "none (no map with different things)")}")
            .AppendLine("\n###Server Info###")
            .AppendLine($"Player Count|||{Multiplayer.session?.players?.Count.ToStringSafe() ?? "no session"}")
            .AppendLine($"Async time active|||{Multiplayer.game?.gameComp?.asyncTime.ToStringSafe() ?? "no game"}")
            .AppendLine($"Multifaction active|||{Multiplayer.game?.gameComp?.multifaction.ToStringSafe() ?? "no game"}")
            .AppendLine($"Map Count|||{Current.Game?.Maps?.Count.ToStringSafe() ?? "no game"}")
            .AppendLine("\n###CPU Info###")
            .AppendLine($"Processor Name|||{SystemInfo.processorType}")
            .AppendLine($"Processor Speed (MHz)|||{SystemInfo.processorFrequency}")
            .AppendLine($"Thread Count|||{SystemInfo.processorCount}")
            .AppendLine("\n###GPU Info###")
            .AppendLine($"GPU Vendor ID|||{SystemInfo.graphicsDeviceVendorID}")
            .AppendLine($"GPU Type|||{SystemInfo.graphicsDeviceType}")
            .AppendLine($"GPU Name|||{SystemInfo.graphicsDeviceName}")
            .AppendLine($"GPU VRAM|||{SystemInfo.graphicsMemorySize}")
            .AppendLine("\n###RAM Info###")
            .AppendLine($"Physical Memory Present|||{SystemInfo.systemMemorySize}")
            .AppendLine("\n###OS Info###")
            .AppendLine($"OS Type|||{SystemInfo.operatingSystemFamily}")
            .AppendLine($"OS Name and Version|||{SystemInfo.operatingSystem}");

        return desyncInfo.ToString();
    }

    private static string FindFileNameForNextDesyncFile()
    {
        const string FilePrefix = "Desync-";
        const string FileExtension = ".zip";

        //Find all current existing desync zips
        var files = new DirectoryInfo(Multiplayer.DesyncsDir).GetFiles($"{FilePrefix}*{FileExtension}");

        const int MaxFiles = 10;

        //Delete any pushing us over the limit, and reserve room for one more
        if (files.Length > MaxFiles - 1)
            files.OrderByDescending(f => f.LastWriteTime).Skip(MaxFiles - 1).Do(DeleteFileSilent);

        //Find the current max desync number
        int max = 0;
        foreach (var f in files)
            if (int.TryParse(
                    f.Name.Substring(FilePrefix.Length, f.Name.Length - FilePrefix.Length - FileExtension.Length),
                    out int result) && result > max)
                max = result;

        return $"{FilePrefix}{max + 1:00}";
    }

    private static Task<FileInfo> SaveReplayIfApplicable()
    {
        if (!Multiplayer.settings.includeReplayInDesync) return Task.FromCanceled<FileInfo>(new CancellationToken(true));

        try
        {
            var tmp = new FileInfo(Path.Combine(Multiplayer.DesyncsDir, "desync-replay.tmp.zip"));
            if (tmp.Exists) tmp.Delete();
            Replay.ForSaving(tmp).WriteData(Multiplayer.session.dataSnapshot);
            return Task.FromResult(tmp);
        }
        catch (Exception e)
        {
            Log.Error($"Failed to save replay for desync: {e}");
            return Task.FromException<FileInfo>(e);
        }
    }

    private static void DeleteFileSilent(FileInfo file)
    {
        try
        {
            file.Delete();
        }
        catch (IOException)
        {
        }
    }

    public record HostInfo([CanBeNull] string Traces, [CanBeNull] string JittedMethods);
}
