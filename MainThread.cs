using System;
using System.Collections.Concurrent;

namespace StageTourCustomSongs
{
    /// <summary>Runs work on Unity's main thread, once per frame while a menu is open.</summary>
    internal static class MainThread
    {
        private static readonly ConcurrentQueue<Action> Queue = new();

        public static void Post(Action action) => Queue.Enqueue(action);

        public static void Pump()
        {
            // Only what is queued now: work posted by these actions waits for the next frame.
            for (int n = Queue.Count; n > 0 && Queue.TryDequeue(out var action); n--)
            {
                try { action(); }
                catch (Exception e) { Plugin.L.LogError("Menu action failed: " + e); }
            }
        }
    }
}
