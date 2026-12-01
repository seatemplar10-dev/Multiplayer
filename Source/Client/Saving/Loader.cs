using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using HarmonyLib;
using Multiplayer.Common;
using Verse;
using Verse.Profile;

namespace Multiplayer.Client.Saving;

public static class Loader
{
    public static void ReloadGame(List<int> mapsToLoad, bool changeScene, bool forceAsyncTime) => ReloadGame(mapsToLoad,
        changeScene, () =>
        {
            if (forceAsyncTime) Multiplayer.game.gameComp.asyncTime = true;
        });

    public static void ReloadGame(List<int> mapsToLoad, bool changeScene, Action customPostLoadAction)
    {
        // 1.7 lab, FIXES row 118: an in-place reload replaces the Game too; PostLoad gives this client's view back
        if (Current.Game != null)
            AsyncTime.WorldCurrentMapPin.RememberViewForReload();

        var gameDoc = DataSnapshotToXml(Multiplayer.session.dataSnapshot, mapsToLoad);

        LoadPatch.gameToLoad = new TempGameData(gameDoc, Multiplayer.session.dataSnapshot.SessionData);
        TickPatch.replayTimeSpeed = TimeSpeed.Paused;

        if (changeScene)
        {
            SaveLoad.DisposeCurrentGameSafe();
            LongEventHandler.QueueLongEvent(() =>
            {
                MemoryUtility.ClearAllMapsAndWorld();
                Current.Game = new Game
                {
                    InitData = new GameInitData
                    {
                        gameToLoad = "server"
                    }
                };

                LongEventHandler.ExecuteWhenFinished(() =>
                {
                    LongEventHandler.QueueLongEvent(() =>
                    {
                        PostLoad();
                        customPostLoadAction();
                    }, "MpSimulating", false, null);
                });
            }, "Play", "MpLoading", true, null);
        }
        else
        {
            LongEventHandler.QueueLongEvent(() =>
            {
                SaveLoad.LoadInMainThread(LoadPatch.gameToLoad);
                PostLoad();
                customPostLoadAction();
            }, "MpLoading", false, null);
        }
    }

    private static void PostLoad()
    {
        // If the client gets disconnected during loading
        if (Multiplayer.Client == null) return;

        Multiplayer.session.dataSnapshot = Multiplayer.session.dataSnapshot with
        {
            CachedAtTime = TickPatch.Timer
        };

        Multiplayer.session.replayTimerStart = TickPatch.Timer;

        Multiplayer.game.ChangeRealPlayerFaction(
            Find.FactionManager.GetById(Multiplayer.session.myFactionId) ?? Multiplayer.WorldComp.spectatorFaction
        );
        Multiplayer.game.myFactionLoading = null;

        Multiplayer.AsyncWorldTime.cmds = new Queue<ScheduledCommand>(
            Multiplayer.session.dataSnapshot.MapCmds.GetValueSafe(ScheduledCommand.Global) ?? []);
        // Map cmds are added in MapAsyncTimeComp.FinalizeInit

        // 1.7 lab, FIXES row 142: a map command that arrives after the map's FinalizeInit read its list went (consistentCommandOrder)
        // into the world queue replaced above, so this client never ran it (lab R6: the arbiter skipped the host's hold-fire press
        // at MP 7466 and split). The snapshot lists hold every command since the join point and none has run yet: rebuild the map
        // queues from them too. Same queues as before when nothing arrived in between.
        foreach (Map map in Find.Maps)
            map.AsyncTime().cmds = new Queue<ScheduledCommand>(
                Multiplayer.session.dataSnapshot.MapCmds.GetValueSafe(map.uniqueID) ?? []);

        // 1.7 lab, FIXES row 118: a multifaction snapshot has no currentMapIndex (SaveLoad.CreateGameDataSnapshot), so after a
        // rejoin this client viewed no map until something switched it (the host in lab mp89: 19 min, until the next desync).
        // Replays keep their old behaviour (the lab compares them with live runs).
        if (Multiplayer.IsReplay)
            AsyncTime.WorldCurrentMapPin.ForgetViewForReload();
        else
            AsyncTime.WorldCurrentMapPin.RestoreViewAfterLoad(Multiplayer.RealPlayerFaction, Multiplayer.WorldComp?.spectatorFaction);
    }

    private static XmlDocument DataSnapshotToXml(GameDataSnapshot dataSnapshot, List<int> mapsToLoad)
    {
        XmlDocument gameDoc = ScribeUtil.LoadDocument(dataSnapshot.GameData);
        XmlNode gameNode = gameDoc.DocumentElement["game"];

        foreach (int map in mapsToLoad)
        {
            using XmlReader reader = XmlReader.Create(new MemoryStream(dataSnapshot.MapData[map]));
            XmlNode mapNode = gameDoc.ReadNode(reader);
            gameNode["maps"].AppendChild(mapNode);
        }

        return gameDoc;
    }
}
