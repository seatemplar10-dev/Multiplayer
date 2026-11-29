namespace Multiplayer.Client.Util;

// FIXES row 514 (+ RD_F3_26b async LoadGame fix): no game types here so the unit tests can link this file.
public static class LocalIdRule
{
    // The simulation only runs on the main thread — except Game.LoadGame() on a joiner/replay, which runs on the
    // LongEvent loader thread (isLoadGameThread). A rogue worker thread (Map Preview) is neither and stays local,
    // while async Game.LoadGame() matches host LoadInMainThread so BackCompatibility/PostLoadInit IDs stay synced.
    public static bool UseLocal(bool overrideOn, bool inInterface, bool entry, bool mainThread, bool rowOn, bool isLoadGameThread = false) =>
        overrideOn || inInterface || (!isLoadGameThread && (entry || (rowOn && !mainThread)));
}
