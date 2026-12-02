using System;
using RimWorld;
using Verse;

namespace Multiplayer.Client
{
    public static class MpLifecycleEvents
    {
        public static event Action<Faction> OnFactionContextChanged;
        public static event Action OnBeforeClearAllMapsAndWorld;
        public static event Action OnAfterClearAllMapsAndWorld;
        public static event Action OnMultiplayerStopped;

        internal static void RaiseFactionContextChanged(Faction faction) => SafeInvoke(OnFactionContextChanged, faction, nameof(OnFactionContextChanged));
        internal static void RaiseBeforeClearAllMapsAndWorld() => SafeInvoke(OnBeforeClearAllMapsAndWorld, nameof(OnBeforeClearAllMapsAndWorld));
        internal static void RaiseAfterClearAllMapsAndWorld() => SafeInvoke(OnAfterClearAllMapsAndWorld, nameof(OnAfterClearAllMapsAndWorld));
        internal static void RaiseMultiplayerStopped() => SafeInvoke(OnMultiplayerStopped, nameof(OnMultiplayerStopped));

        private static void SafeInvoke(Action ev, string name)
        {
            if (ev == null) return;
            foreach (Action d in ev.GetInvocationList())
            {
                try { d(); }
                catch (Exception e) { Log.Error($"[Multiplayer] MpLifecycleEvents.{name} subscriber error: {e}"); }
            }
        }

        private static void SafeInvoke<T>(Action<T> ev, T arg, string name)
        {
            if (ev == null) return;
            foreach (Action<T> d in ev.GetInvocationList())
            {
                try { d(arg); }
                catch (Exception e) { Log.Error($"[Multiplayer] MpLifecycleEvents.{name} subscriber error: {e}"); }
            }
        }
    }
}
