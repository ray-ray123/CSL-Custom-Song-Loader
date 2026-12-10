using System;
using System.Text;
using RebirthCommon.Lists;
using RebirthCommon.Parsing;
using RebirthCommon.Parsing.Drums;
using RebirthCommon.Parsing.GamePad;
using RebirthCommon.Parsing.Guitar;
using RebirthCommon.Song;

namespace StageTourCustomSongs.Game
{
    /// <summary>Debug: logs the structure of an official chart so the custom chart format can be verified.</summary>
    internal static unsafe class ChartDump
    {
        public static void Dump(SongEntry song, Chart c)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== Official chart dump: {song?.Song.Name.Original} ({song?.Id}) ===");
            try
            {
                var info = song.Song;
                sb.AppendLine($"SongLength={info.SongLength} SongLengthSeconds={info.SongLengthSeconds} PreviewStart={song.Chart.PreviewStart} PreviewStartSeconds={song.Chart.PreviewStartSeconds}");
            }
            catch (Exception e) { sb.AppendLine("entry: " + e.Message); }

            sb.AppendLine($"Resolution={c.SyncTrack.Resolution} endTime={Il2CppUtil.Us(c._endTime)} noteEnd={Il2CppUtil.Us(c._noteEndTime)}");
            var tempos = c.SyncTrack.TempoMarkers;
            for (int i = 0; i < Math.Min(3, tempos.Count); i++)
            {
                byte* e = Il2CppUtil.ListElement(tempos, i, out int sz);
                sb.AppendLine($"tempo[{i}] size={sz} tick={*(long*)e} uspq={*(long*)(e + 8)} pos={*(long*)(e + 16)}");
            }
            var sigs = c.SyncTrack.TimeSigs;
            for (int i = 0; i < Math.Min(3, sigs.Count); i++)
            {
                byte* e = Il2CppUtil.ListElement(sigs, i, out int sz);
                sb.AppendLine($"timesig[{i}] size={sz} key={*(long*)e} num={e[8]} denExp={e[9]} posMeasureTicks={*(long*)(e + 16)}");
            }
            sb.AppendLine($"beats={c.BeatMap.Count} measures={c.BeatMap.Measure.Count} sections={c.Sections?.Count}");
            for (int i = 0; i < Math.Min(6, c.BeatMap.Count); i++)
            {
                byte* e = Il2CppUtil.ListElement(c.BeatMap.AllBeats, i, out _);
                sb.AppendLine($"  beat {*(long*)e} type={*(int*)(e + 8)}");
            }

            DumpFiveFret(sb, "Guitar", c.FiveFretGuitar);
            DumpFiveFret(sb, "Rhythm", c.FiveFretRhythm);

            var dr = c.FourLaneDrums;
            if (dr != null)
            {
                sb.AppendLine($"Drums legacy={dr.Legacy} expert={dr.Expert.Count} powers={dr.Powers.Count} fills={dr.Activations.Count} body anims={dr.BodyAnimations.Count}");
                for (int i = 0; i < Math.Min(12, dr.Expert.Count); i++)
                {
                    byte* e = Il2CppUtil.ListElement(dr.Expert, i, out int sz);
                    sb.AppendLine($"  drum size={sz} tick={*(long*)e} us={*(long*)(e + 8)} lanes=0x{e[16]:X2} dyn=0x{e[17]:X2} flags={e[18]}");
                }
            }
            DumpPad(sb, "Pad4", c.FourLanePad);
            DumpPad(sb, "Pad5", c.FiveLanePad);
            Plugin.L.LogInfo(sb.ToString());
        }

        private static void DumpFiveFret(StringBuilder sb, string name, FiveFretTrack t)
        {
            if (t == null) { sb.AppendLine(name + ": null"); return; }
            var d = t.Expert;
            var notes = d.Notes; var sus = d.Sustains;
            sb.AppendLine($"{name}: expert notes={notes.Length} sustains={sus.Length} powers={t.Powers.Count} solos={t.Solos.Count} activeInstr={t.ActiveInstrumentEvents.Count} fretPos={t.FretPositions.Count}");
            for (int i = 0; i < Math.Min(t.ActiveInstrumentEvents.Count, 4); i++)
            {
                byte* e = Il2CppUtil.ListElement(t.ActiveInstrumentEvents, i, out _);
                sb.AppendLine($"  activeInstr {*(long*)e} stem={*(int*)(e + 8)}");
            }
            for (int i = 0; i < Math.Min(16, notes.Length); i++)
            {
                var n = notes._Elements_k__BackingField[i];
                sb.AppendLine($"  note tick={notes._Ticks_k__BackingField[i]} us={Il2CppUtil.Us(notes._Microseconds_k__BackingField[i])} mask=0x{(int)n.LaneMask:X2} count={n.LaneCount} style={n.Style} susIdx={n.SustainIndex} susCount={n.SustainCount}");
            }
            for (int i = 0; i < Math.Min(10, sus.Length); i++)
            {
                var s = sus._Elements_k__BackingField[i];
                sb.AppendLine($"  sustain[{i}] tick={sus._Ticks_k__BackingField[i]} us={Il2CppUtil.Us(sus._Microseconds_k__BackingField[i])} mask=0x{(int)s.LaneMask:X2} count={s.LaneCount} leniency={s._HasFretLeniency_k__BackingField}");
            }
        }

        private static void DumpPad(StringBuilder sb, string name, GamePadTrack t)
        {
            if (t == null) { sb.AppendLine(name + ": null"); return; }
            var notes = t.Expert.Notes;
            sb.AppendLine($"{name}: lanes={t.NumLanes} expert notes={notes.Length} sustains={t.Expert.Sustains.Length}");
            for (int i = 0; i < Math.Min(6, notes.Length); i++)
            {
                var n = notes._Elements_k__BackingField[i];
                sb.AppendLine($"  pad tick={notes._Ticks_k__BackingField[i]} mask=0x{(int)n.LaneMask:X2} count={n.LaneCount} susIdx={n.SustainIndex} susCount={n.SustainCount}");
            }
        }
    }
}
