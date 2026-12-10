using System;
using System.Runtime.InteropServices;
using BepInEx.Unity.IL2CPP.Hook;
using Il2CppInterop.Common;
using RebirthClient.Gameplay;

namespace StageTourCustomSongs
{
    /// <summary>
    /// GameplayManager.StartPerformanceServer is an async method on a struct state machine that
    /// streams your performance to the online servers. It is fire-and-forget, so returning from
    /// its first MoveNext without doing anything simply means "no upload" (same as playing offline).
    /// A raw native detour is used because Harmony can't safely wrap a struct 'this' pointer.
    /// </summary>
    internal static unsafe class NativeHooks
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void MoveNextFn(IntPtr self, IntPtr methodInfo);

        private static MoveNextFn _hook;
        private static MoveNextFn _original;
        private static INativeDetour _detour;

        public static void Apply()
        {
            try
            {
                var method = typeof(GameplayManager._StartPerformanceServer_d__253).GetMethod("MoveNext");
                var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
                var methodInfo = (IntPtr)field.GetValue(null);
                var fn = *(IntPtr*)methodInfo;
                if (fn == IntPtr.Zero) throw new InvalidOperationException("method pointer is null");
                _hook = Hook;
                _detour = INativeDetour.CreateAndApply(fn, _hook, out _original);
                Plugin.Verbose("Performance upload hook installed");
            }
            catch (Exception e)
            {
                Plugin.L.LogError("Could not install the online-upload block for custom songs: " + e.Message +
                                  " - custom songs will still work, but play them offline to be safe.");
            }
        }

        private static void Hook(IntPtr self, IntPtr methodInfo)
        {
            if (Plugin.BlockOnlineUpload.Value && (Patches.CustomSongActive || Patches.LastChartWasCustom))
            {
                Plugin.L.LogInfo("Custom song: skipping online performance upload.");
                return;
            }
            _original(self, methodInfo);
        }
    }
}
