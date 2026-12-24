using System;
using System.Collections.Generic;
using HarmonyLib;
using RebirthClient.Common.Audio;
using RebirthClient.Common.Helpers;
using RebirthClient.Common.Song;
using RebirthClient.Gameplay;
using RebirthCommon.Engine;
using RebirthCommon.Parsing;
using RebirthCommon.Song;
using StageTourCustomSongs.Audio;
using StageTourCustomSongs.Charts;
using StageTourCustomSongs.Game;
using StageTourCustomSongs.Library;

namespace StageTourCustomSongs
{
    internal static class Patches
    {
        /// <summary>True while a custom song is being played (set when gameplay starts).</summary>
        internal static volatile bool CustomSongActive;
        internal static volatile bool LastChartWasCustom;

        public static void Apply(Harmony h)
        {
            Patch(h, AccessTools.Method(typeof(SongContainer), nameof(SongContainer.LoadManifest)), postfix: nameof(LoadManifest_Postfix));
            Patch(h, AccessTools.Method(typeof(SongManager), nameof(SongManager.GetSongNode)), prefix: nameof(GetSongNode_Prefix));
            Patch(h, AccessTools.Method(typeof(SongEntryExtensions.__c__DisplayClass1_0), "_LoadChart_b__0"),
                prefix: nameof(LoadChart_Prefix), postfix: nameof(LoadChart_Postfix));
            Patch(h, AccessTools.Method(typeof(SongEntryExtensions.__c__DisplayClass3_0), "_LoadLipSync_b__0"), prefix: nameof(LoadLipSync_Prefix));
            Patch(h, AccessTools.Method(typeof(SongEntryExtensions.__c__DisplayClass0_0), "_LoadAudio_b__0"), prefix: nameof(LoadAudio_Prefix));
            Patch(h, AccessTools.Method(typeof(GameplayManager), nameof(GameplayManager.Awake)), postfix: nameof(GameplayStart_Postfix));
            Patch(h, AccessTools.Method(typeof(GameplayManager), nameof(GameplayManager.SpawnPlayers)), postfix: nameof(GameplayStart_Postfix));
        }

        internal static void Patch(Harmony h, System.Reflection.MethodInfo target, string prefix = null, string postfix = null, Type from = null)
        {
            if (target == null)
            {
                Plugin.L.LogError($"Patch target not found (prefix={prefix}, postfix={postfix}) - the game may have updated.");
                return;
            }
            try
            {
                from ??= typeof(Patches);
                h.Patch(target,
                    prefix: prefix != null ? new HarmonyMethod(from, prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(from, postfix) : null);
                Plugin.Verbose($"Patched {target.DeclaringType?.Name}.{target.Name}");
            }
            catch (Exception e)
            {
                Plugin.L.LogError($"Failed to patch {target.DeclaringType?.Name}.{target.Name}: {e}");
            }
        }

        // ------------------------------------------------------------------ song list

        private static void LoadManifest_Postfix(
            Il2CppSystem.Collections.Generic.List<SongEntry> songs,
            Il2CppSystem.Collections.Generic.List<SongEntry> hiddenSongs,
            Il2CppSystem.Collections.Generic.SortedDictionary<string, Il2CppSystem.Collections.Generic.List<string>> genres)
        {
            try { SongLibrary.InjectInto(songs, hiddenSongs, genres); }
            catch (Exception e) { Plugin.L.LogError("Custom song injection failed: " + e); }
        }

        private static bool GetSongNode_Prefix(string id, ref SongNode __result)
        {
            if (!SongLibrary.IsCustom(id)) return true;
            try { __result = SongLibrary.GetNode(id); }
            catch (Exception e) { Plugin.L.LogError("GetSongNode: " + e); __result = null; }
            return false;
        }

        // ------------------------------------------------------------------ chart

        private static bool LoadChart_Prefix(SongEntryExtensions.__c__DisplayClass1_0 __instance, ref Chart __result)
        {
            string id = null;
            try { id = __instance.song?.Id; } catch { }
            LastChartWasCustom = SongLibrary.IsCustom(id);
            if (!LastChartWasCustom) return true;

            var song = SongLibrary.Get(id);
            try
            {
                var processed = song.LoadChart();
                __result = GameChartBuilder.Build(processed);
                Plugin.Verbose($"[{song.Title}] chart built");
            }
            catch (Exception e)
            {
                Plugin.L.LogError($"[{song.Title}] failed to build chart: {e}");
                __result = null;
            }
            return false;
        }

        private static bool _dumped;

        private static void LoadChart_Postfix(SongEntryExtensions.__c__DisplayClass1_0 __instance, Chart __result)
        {
            if (_dumped || LastChartWasCustom || __result == null || !Plugin.DumpOfficialChart.Value) return;
            _dumped = true;
            try { ChartDump.Dump(__instance.song, __result); }
            catch (Exception e) { Plugin.L.LogWarning("Chart dump failed: " + e.Message); }
        }

        private static bool LoadLipSync_Prefix(SongEntryExtensions.__c__DisplayClass3_0 __instance, ref LipSyncData __result)
        {
            string id = null;
            try { id = __instance.song?.Id; } catch { }
            if (!SongLibrary.IsCustom(id)) return true;
            try
            {
                __result = LipSync(SongLibrary.Get(id)?.LoadChart().Vocals);
            }
            catch (Exception e)
            {
                Plugin.Verbose("Empty lip sync failed: " + e.Message);
                __result = null;
            }
            return false;
        }

        /// <summary>
        /// LipSyncController.ChartUpdate indexes the viseme list without bounds checks, so an empty list
        /// throws every frame. Always give it a closed-mouth entry far in the past and two far in the future,
        /// with the mouth opening on each sung note in between.
        /// </summary>
        private static unsafe LipSyncData LipSync(PVocals vocals)
        {
            var keys = new List<(long us, RebirthCommon.Info.Viseme shape)> { (-1_000_000_000_000L, RebirthCommon.Info.Viseme.Mbp) };
            if (vocals != null)
            {
                foreach (var n in vocals.Notes)
                {
                    if (n.Pitch == VocalsProcessor.Clap) continue;
                    var shape = n.Lyric == "+" && keys.Count > 2 ? keys[^2].shape : MouthShape(n.Lyric);
                    keys.Add((n.StartUs, shape));
                    keys.Add((n.EndUs, RebirthCommon.Info.Viseme.Mbp));
                }
            }
            keys.Add((1_000_000_000_000_000L, RebirthCommon.Info.Viseme.Mbp));
            keys.Add((1_000_000_000_000_001L, RebirthCommon.Info.Viseme.Mbp));

            IntPtr vClass = Il2CppUtil.ClassOf<LipSyncViseme>();
            IntPtr nClass = Il2CppUtil.ClassOf<Il2CppSystem.Nullable<RebirthCommon.Info.Viseme>>();
            int posOff = Il2CppUtil.FieldOffset(vClass, "<Position>k__BackingField");
            int visOff = Il2CppUtil.FieldOffset(vClass, "<Viseme>k__BackingField");
            int hasOff = Il2CppUtil.FieldOffset(nClass, "hasValue");
            int valOff = Il2CppUtil.FieldOffset(nClass, "value");

            var boxes = new List<Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase>();
            foreach (var (us, shape) in keys)
            {
                IntPtr box = Il2CppInterop.Runtime.IL2CPP.il2cpp_object_new(vClass);
                byte* d = (byte*)Il2CppInterop.Runtime.IL2CPP.il2cpp_object_unbox(box);
                *(long*)(d + posOff) = us;
                *(bool*)(d + visOff + hasOff) = true;
                *(int*)(d + visOff + valOff) = (int)shape;
                boxes.Add(new LipSyncViseme(box));
            }
            IntPtr arr = Il2CppUtil.ValueArray(vClass, boxes);

            var list = new Il2CppSystem.Collections.Generic.List<LipSyncViseme>();
            IntPtr listPtr = Il2CppInterop.Runtime.IL2CPP.Il2CppObjectBaseToPtrNotNull(list);
            IntPtr lClass = Il2CppUtil.ClassOf<Il2CppSystem.Collections.Generic.List<LipSyncViseme>>();
            int header = IntPtr.Size * 2;
            Il2CppInterop.Runtime.IL2CPP.il2cpp_gc_wbarrier_set_field(listPtr,
                listPtr + header + Il2CppUtil.FieldOffset(lClass, "_items"), arr);
            *(int*)(listPtr + header + Il2CppUtil.FieldOffset(lClass, "_size")) = boxes.Count;

            var data = new LipSyncData();
            data._Visemes_k__BackingField = list;
            return data;
        }

        private static RebirthCommon.Info.Viseme MouthShape(string lyric)
        {
            foreach (char c in lyric.ToLowerInvariant())
            {
                switch (c)
                {
                    case 'a': return RebirthCommon.Info.Viseme.Ahh;
                    case 'e': return RebirthCommon.Info.Viseme.Eh;
                    case 'i': case 'y': return RebirthCommon.Info.Viseme.Iee;
                    case 'o': return RebirthCommon.Info.Viseme.Ohh;
                    case 'u': return RebirthCommon.Info.Viseme.Uuu;
                }
            }
            return RebirthCommon.Info.Viseme.Aaa;
        }

        // ------------------------------------------------------------------ audio

        private static bool LoadAudio_Prefix(SongEntryExtensions.__c__DisplayClass0_0 __instance, ref SongAudio __result)
        {
            string id = null;
            try { id = __instance.song?.Id; } catch { }
            if (!SongLibrary.IsCustom(id)) return true;

            var song = SongLibrary.Get(id);
            try
            {
                HashSet<int> excluded = null;
                var ex = __instance.excludedStems;
                if (ex != null)
                {
                    excluded = new HashSet<int>();
                    for (int i = 0; i < ex.Length; i++) excluded.Add((int)ex[i]);
                }
                __result = CustomAudio.Load(song, __instance.speed, excluded);
            }
            catch (Exception e)
            {
                Plugin.L.LogError($"[{song.Title}] failed to load audio: {e}");
                __result = null;
            }
            return false;
        }

        // ------------------------------------------------------------------ gameplay safety

        private static void GameplayStart_Postfix(GameplayManager __instance)
        {
            try
            {
                bool custom;
                try { custom = SongLibrary.IsCustom(__instance.Song?.Id); }
                catch { custom = LastChartWasCustom; }
                CustomSongActive = custom;
                if (!custom) return;

                if (Plugin.DisableStatSaving.Value)
                {
                    var band = __instance._band;
                    if (band != null) band._SaveAllowance_k__BackingField = StatSaveAllowance.CompletelyDisabled;
                }
            }
            catch (Exception e) { Plugin.Verbose("Gameplay hook: " + e.Message); }
        }
    }
}
