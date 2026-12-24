using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using FMOD.Studio;
using FMODUnity;
using Il2CppInterop.Runtime;
using RebirthClient.Common.Audio;
using StageTourCustomSongs.Library;

namespace StageTourCustomSongs.Audio
{
    /// <summary>
    /// Plays custom songs through the game's own FMOD "song" event. The event has one programmer
    /// instrument per stem; we answer its CREATE_PROGRAMMER_SOUND callbacks with streams opened from disk.
    /// </summary>
    internal static unsafe class CustomAudio
    {
        private const uint CB_DESTROYED = 0x2, CB_CREATE_SOUND = 0x80, CB_DESTROY_SOUND = 0x100;
        private const uint MODE_LOOP_OFF = 0x1, MODE_2D = 0x8, MODE_CREATESTREAM = 0x80, MODE_OPENONLY = 0x2000, MODE_ACCURATETIME = 0x4000;
        private const uint TIMEUNIT_MS = 0x1;

        private sealed class Session
        {
            public string SongTitle;
            public Dictionary<Stem, string> Files;
            public IntPtr CoreSystem;
        }

        private static readonly ConcurrentDictionary<IntPtr, Session> Sessions = new();
        private static readonly ConcurrentDictionary<string, Stem?> NameCache = new();
        [ThreadStatic] private static bool _attached;

        // ------------------------------------------------------------------ public entry point

        public static SongAudio Load(CustomSong song, float speed, HashSet<int> excludedStems)
        {
            var studio = RuntimeManager.StudioSystem;
            Check(Native.FMOD_Studio_System_GetCoreSystem(studio.handle, out var core), "getCoreSystem");

            var ready = new ConcurrentDictionary<Stem, string>();
            var wanted = song.Audio.Where(a => excludedStems == null || !excludedStems.Contains((int)a.Key)).ToList();
            System.Threading.Tasks.Parallel.ForEach(wanted, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 }, a =>
            {
                var path = StemMixer.GetPlayable(song, a.Key, a.Value, core);
                if (path != null) ready[a.Key] = path;
            });
            var files = new Dictionary<Stem, string>(ready);
            if (files.Count == 0) throw new InvalidOperationException("No playable audio files.");
            System.Threading.Tasks.Task.Run(StemMixer.TrimCache);

            int lengthMs = (int)Math.Max(song.LengthMs, files.Values.Max(f => LengthOf(core, f)));

            var instance = RuntimeManager.CreateInstance(SongAudio._songEvent);
            if (instance.handle == IntPtr.Zero) throw new InvalidOperationException("Could not create the song FMOD event.");

            Sessions[instance.handle] = new Session { SongTitle = song.Title, Files = files, CoreSystem = core };
            Check(Native.FMOD_Studio_EventInstance_SetCallback(instance.handle, CallbackPtr,CB_CREATE_SOUND | CB_DESTROY_SOUND | CB_DESTROYED), "setCallback");

            instance.setPaused(true);
            instance.start();
            studio.flushCommands();
            try { FMODExtensions.waitTillReady(instance, new Il2CppSystem.Threading.CancellationToken(), 5f); }
            catch (Exception e) { Plugin.Verbose("waitTillReady: " + e.Message); }

            Plugin.Verbose($"[{song.Title}] audio ready: {string.Join(", ", files.Select(f => f.Key + "=" + Path.GetFileName(f.Value)))}, {lengthMs} ms");
            return new SongAudio(instance, song.Title, lengthMs, speed);
        }

        private static long LengthOf(IntPtr core, string path)
        {
            try
            {
                if (Native.FMOD_System_CreateSound(core, Utf8(path), MODE_OPENONLY | MODE_ACCURATETIME, IntPtr.Zero, out var snd) != 0) return 0;
                Native.FMOD_Sound_GetLength(snd, out uint ms, TIMEUNIT_MS);
                Native.FMOD_Sound_Release(snd);
                return ms;
            }
            catch { return 0; }
        }

        // ------------------------------------------------------------------ FMOD callback (FMOD's thread)

        [StructLayout(LayoutKind.Sequential)]
        private struct ProgrammerSoundProps
        {
            public IntPtr Name;
            public IntPtr Sound;
            public int SubsoundIndex;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EventCallbackFn(uint type, IntPtr instance, IntPtr parameters);

        // Kept in a static field so the delegate (and its native thunk) is never garbage collected.
        private static readonly EventCallbackFn CallbackDelegate = EventCallback;
        private static readonly IntPtr CallbackPtr = Marshal.GetFunctionPointerForDelegate(CallbackDelegate);

        private static int EventCallback(uint type, IntPtr instance, IntPtr parameters)
        {
            try
            {
                if (type == CB_CREATE_SOUND)
                {
                    var props = (ProgrammerSoundProps*)parameters;
                    props->Sound = IntPtr.Zero;
                    props->SubsoundIndex = -1;
                    if (!Sessions.TryGetValue(instance, out var s)) return 0;
                    var name = Marshal.PtrToStringUTF8(props->Name) ?? "";
                    var stem = StemForInstrument(name);
                    if (stem == null || !s.Files.TryGetValue(stem.Value, out var path))
                    {
                        Plugin.Verbose($"[{s.SongTitle}] programmer instrument '{name}' -> {(stem?.ToString() ?? "?")}: no file, silent");
                        return 0;
                    }
                    int r = Native.FMOD_System_CreateSound(s.CoreSystem, Utf8(path),
                        MODE_LOOP_OFF | MODE_2D | MODE_CREATESTREAM | MODE_ACCURATETIME, IntPtr.Zero, out var snd);
                    if (r != 0) { Plugin.L.LogWarning($"[{s.SongTitle}] FMOD could not open {Path.GetFileName(path)} (error {r})"); return 0; }
                    props->Sound = snd;
                    Plugin.Verbose($"[{s.SongTitle}] '{name}' -> {stem} -> {Path.GetFileName(path)}");
                }
                else if (type == CB_DESTROY_SOUND)
                {
                    var props = (ProgrammerSoundProps*)parameters;
                    // This callback is only registered on our own instances, so every programmer sound is ours.
                    if (props->Sound != IntPtr.Zero) Native.FMOD_Sound_Release(props->Sound);
                }
                else if (type == CB_DESTROYED)
                {
                    Sessions.TryRemove(instance, out _);
                }
            }
            catch (Exception e)
            {
                try { Plugin.L.LogError("FMOD callback error: " + e.Message); } catch { }
            }
            return 0;
        }

        /// <summary>Maps an FMOD programmer instrument name to a stem using the game's own mapping.</summary>
        private static Stem? StemForInstrument(string name)
        {
            return NameCache.GetOrAdd(name, n =>
            {
                try
                {
                    if (!_attached) { IL2CPP.il2cpp_thread_attach(IL2CPP.il2cpp_domain_get()); _attached = true; }
                    var st = SongAudio.ProgrammerInstrumentToStem(n);
                    Plugin.Verbose($"Programmer instrument '{n}' -> {st}");
                    return (Stem)(int)st;
                }
                catch (Exception e)
                {
                    Plugin.Verbose($"ProgrammerInstrumentToStem('{n}') failed ({e.Message}); guessing");
                    var l = n.ToLowerInvariant();
                    if (l.Contains("guitar") || l.Contains("lead")) return Stem.Guitar;
                    if (l.Contains("bass")) return Stem.Bass;
                    if (l.Contains("rhythm")) return Stem.Rhythm;
                    if (l.Contains("key")) return Stem.Keys;
                    if (l.Contains("drum")) return Stem.Drums;
                    if (l.Contains("vocal") || l.Contains("vox")) return Stem.Vocals;
                    if (l.Contains("crowd")) return Stem.Crowd;
                    if (l.Contains("count")) return Stem.CountIn;
                    if (l.Contains("back") || l.Contains("song") || l.Contains("other")) return Stem.BackingTrack;
                    return null;
                }
            });
        }

        private static byte[] Utf8(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            Array.Resize(ref b, b.Length + 1);
            return b;
        }

        private static void Check(int result, string what)
        {
            if (result != 0) throw new InvalidOperationException($"FMOD {what} failed with error {result}");
        }

        // ------------------------------------------------------------------ native FMOD API (fmodstudio.dll also exports the core API)

        internal static class Native
        {
            private const string Dll = "fmodstudio";

            [DllImport(Dll)] public static extern int FMOD_Studio_System_GetCoreSystem(IntPtr studio, out IntPtr core);
            [DllImport(Dll)] public static extern int FMOD_Studio_EventInstance_SetCallback(IntPtr instance, IntPtr callback, uint mask);
            [DllImport(Dll)] public static extern int FMOD_System_CreateSound(IntPtr core, byte[] nameOrData, uint mode, IntPtr exinfo, out IntPtr sound);
            [DllImport(Dll)] public static extern int FMOD_Sound_Release(IntPtr sound);
            [DllImport(Dll)] public static extern int FMOD_Sound_GetLength(IntPtr sound, out uint length, uint unit);
            [DllImport(Dll)] public static extern int FMOD_Sound_GetFormat(IntPtr sound, out int type, out int format, out int channels, out int bits);
            [DllImport(Dll)] public static extern int FMOD_Sound_GetDefaults(IntPtr sound, out float frequency, out int priority);
            // FMOD_Sound_ReadData is not exported by the game's FMOD build; use Lock/Unlock on a decoded sample.
            [DllImport(Dll)] public static extern int FMOD_Sound_Lock(IntPtr sound, uint offset, uint length, out IntPtr ptr1, out IntPtr ptr2, out uint len1, out uint len2);
            [DllImport(Dll)] public static extern int FMOD_Sound_Unlock(IntPtr sound, IntPtr ptr1, IntPtr ptr2, uint len1, uint len2);
        }

        internal static byte[] Utf8Path(string s) => Utf8(s);
    }
}
