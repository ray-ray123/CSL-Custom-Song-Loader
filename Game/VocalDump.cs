using System;
using System.IO;
using System.Text;
using BepInEx;
using RebirthCommon.Parsing;
using RebirthCommon.Parsing.Vocals;
using RebirthCommon.Song;

namespace StageTourCustomSongs.Game
{
    /// <summary>
    /// Debug: writes the full lead vocal track of an official chart to BepInEx/vocal_dumps/&lt;song id&gt;.txt,
    /// so the custom PART VOCALS conversion can copy the game's own encoding.
    /// </summary>
    internal static unsafe class VocalDump
    {
        /// <summary>Loads every official chart once and dumps its vocals (used to fit the custom vocal ratings in VocalProcessor.Rate).</summary>
        public static void DumpAll(Il2CppSystem.Collections.Generic.List<SongEntry> songs)
        {
            int done = 0;
            for (int i = 0; i < songs.Count; i++)
            {
                var song = songs[i];
                try
                {
                    var loader = new RebirthClient.Common.Helpers.SongEntryExtensions.__c__DisplayClass1_0 { song = song };
                    var chart = loader._LoadChart_b__0(); // runs the patched loader, whose postfix calls Dump
                    chart?.Dispose();
                    done++;
                }
                catch (Exception e) { Plugin.L.LogWarning($"Vocal dump of {song?.Id}: {e.Message}"); }
            }
            Plugin.L.LogInfo($"Loaded {done}/{songs.Count} official charts for vocal dumps");
        }

        public static void Dump(SongEntry song, Chart c)
        {
            var vt = c.LeadVocals;
            if (vt == null || vt.IsEmpty()) return;

            string id = song?.Id.ToString() ?? "unknown";
            var sb = new StringBuilder();
            sb.AppendLine($"# {song?.Song.Name.Original} ({id})");
            Section(sb, "special pitches", () => sb.AppendLine($"# Talkie={(byte)SpecialPitches.Talkie} Clappie={(byte)SpecialPitches.Clappie} Minimum={(byte)SpecialPitches.Minimum} Maximum={(byte)SpecialPitches.Maximum}"));
            Section(sb, "track info", () => sb.AppendLine($"# parts={vt.TrackCount} tuningCents={vt.TuningInMidiCents}"));

            var dir = Path.Combine(Paths.BepInExRootPath, "vocal_dumps");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, string.Concat(id.Split(Path.GetInvalidFileNameChars())) + ".txt");
            try { DumpTrack(sb, vt); }
            finally { File.WriteAllText(file, sb.ToString()); }
            Plugin.L.LogInfo($"Vocal dump written: {file}");
        }

        private static void Section(StringBuilder sb, string name, Action body)
        {
            try { body(); }
            catch (Exception e) { sb.AppendLine($"ERROR in {name}: {e.GetType().Name}: {e.Message}"); }
        }

        private static void DumpTrack(StringBuilder sb, VocalsTrack vt)
        {
            for (int p = 0; p < vt.TrackCount; p++)
            {
                VocalPart part = null;
                Section(sb, $"part {p}", () => part = vt[p]);
                if (part == null) continue;
                Section(sb, $"part {p} spline", () =>
                {
                    var spline = part.NoteSpline;
                    sb.AppendLine($"part {p} spline {spline.Count}");
                    for (int i = 0; i < spline.Count; i++)
                    {
                        byte* e = Il2CppUtil.ListElement(spline, i, out int sz);
                        sb.AppendLine($"  pt {*(long*)e} raw={e[8]} size={sz}");
                    }
                });
                Section(sb, $"part {p} lyrics", () =>
                {
                    var lyrics = part.Lyrics;
                    sb.AppendLine($"part {p} lyrics {lyrics.Count}");
                    // Read the backing array directly: element = (long microseconds, string pointer) after the 32-byte array header.
                    byte* arr = (byte*)lyrics._buffer.Pointer;
                    for (int i = 0; i < lyrics.Count; i++)
                    {
                        byte* e = arr + 32 + i * 16;
                        string text = Il2CppInterop.Runtime.IL2CPP.Il2CppStringToManaged(*(IntPtr*)(e + 8));
                        sb.AppendLine($"  lyric {*(long*)e} \"{text}\"");
                    }
                });
            }

            Section(sb, "phrases1", () => DumpPhrases(sb, "phrases1", vt.VocalPhrases_1));
            Section(sb, "phrases2", () => DumpPhrases(sb, "phrases2", vt.VocalPhrases_2));
            Section(sb, "playablePercussion", () => DumpTimes(sb, "playablePercussion", vt.PlayablePercussion));
            Section(sb, "soundOnlyPercussion", () => DumpTimes(sb, "soundOnlyPercussion", vt.SoundOnlyPercussion));
            Section(sb, "lyricShifts", () => DumpTimes(sb, "lyricShifts", vt.LyricShifts));
            Section(sb, "powerPhrases", () => DumpRanges(sb, "powerPhrases", vt.PowerPhrases));
            Section(sb, "powerWindows", () => DumpRanges(sb, "powerWindows", vt.PowerWindows));
            Section(sb, "rangeShifts", () => DumpRanges(sb, "rangeShifts", vt.RangeShifts));
            Section(sb, "harmonyLines", () => DumpRanges(sb, "harmonyLines", vt.HarmonyLines));
            Section(sb, "keySignatureChanges", () =>
            {
                sb.AppendLine($"keySignatureChanges {vt.KeySignatureChanges.Count}");
                for (int i = 0; i < vt.KeySignatureChanges.Count; i++)
                {
                    byte* e = Il2CppUtil.ListElement(vt.KeySignatureChanges, i, out int sz);
                    sb.AppendLine($"  key size={sz} raw={Hex(e, sz)}");
                }
            });
        }

        private static void DumpPhrases(StringBuilder sb, string name, RebirthCommon.Lists.NativeList<VocalPhrase> list)
        {
            sb.AppendLine($"{name} {list.Count}");
            for (int i = 0; i < list.Count; i++)
            {
                byte* e = Il2CppUtil.ListElement(list, i, out int sz);
                sb.AppendLine($"  phrase {*(long*)e} {*(long*)(e + 8)} raw={Hex(e + 16, sz - 16)}");
            }
        }

        private static void DumpTimes(StringBuilder sb, string name, RebirthCommon.Lists.NativeList<Microseconds> list)
        {
            sb.AppendLine($"{name} {list.Count}");
            for (int i = 0; i < list.Count; i++)
            {
                byte* e = Il2CppUtil.ListElement(list, i, out _);
                sb.AppendLine($"  t {*(long*)e}");
            }
        }

        private static void DumpRanges<T>(StringBuilder sb, string name, RebirthCommon.Lists.NativeList<T> list) where T : new()
        {
            sb.AppendLine($"{name} {list.Count}");
            for (int i = 0; i < list.Count; i++)
            {
                byte* e = Il2CppUtil.ListElement(list, i, out _);
                sb.AppendLine($"  range {*(long*)e} {*(long*)(e + 8)}");
            }
        }

        private static string Hex(byte* p, int n)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++) sb.Append(p[i].ToString("X2"));
            return sb.ToString();
        }
    }
}
