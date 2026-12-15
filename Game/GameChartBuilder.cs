using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthCommon.Info;
using RebirthCommon.Lists;
using RebirthCommon.Parsing;
using RebirthCommon.Parsing.Drums;
using RebirthCommon.Parsing.GamePad;
using RebirthCommon.Parsing.Guitar;
using RebirthCommon.Parsing.Vocals;
using RebirthCommon.Parsing.Tracks.Vocals;
using StageTourCustomSongs.Charts;
using ValueTupleMM = Il2CppSystem.ValueTuple<RebirthCommon.Parsing.Microseconds, RebirthCommon.Parsing.Microseconds>;

namespace StageTourCustomSongs.Game
{
    /// <summary>Turns a ProcessedChart into the game's RebirthCommon.Parsing.Chart object.</summary>
    internal static unsafe class GameChartBuilder
    {
        public static Chart Build(ProcessedChart p)
        {
            var chart = new Chart(p.Resolution);

            WriteSync(chart, p);
            WriteBeats(chart, p);
            WriteSections(chart, p);

            if (chart.Venue == null) chart._Venue_k__BackingField = new VenueTrack();
            if (chart.LeadVocals == null) chart._LeadVocals_k__BackingField = VocalsTrack.CreateLead();

            var guitar = chart.FiveFretGuitar ?? (chart._FiveFretGuitar_k__BackingField = new FiveFretTrack());
            var rhythm = chart.FiveFretRhythm ?? (chart._FiveFretRhythm_k__BackingField = new FiveFretTrack());
            var drums = chart.FourLaneDrums ?? (chart._FourLaneDrums_k__BackingField = new FourLaneDrumTrack());
            var pad4 = chart.FourLanePad ?? (chart._FourLanePad_k__BackingField = GamePadTrack.CreateFourLane());
            var pad5 = chart.FiveLanePad ?? (chart._FiveLanePad_k__BackingField = GamePadTrack.CreateFiveLane());

            if (p.Guitar != null) WriteFiveFret(guitar, p.Guitar, SongStem.Guitar);
            if (p.Rhythm != null) WriteFiveFret(rhythm, p.Rhythm, p.RhythmIsBass ? SongStem.Bass : SongStem.Rhythm);
            if (p.Drums != null) WriteDrums(drums, p.Drums);
            if (p.FourPad != null) WritePads(pad4, p.FourPad);
            if (p.FivePad != null) WritePads(pad5, p.FivePad);
            if (p.Vocals != null) WriteVocals(chart.LeadVocals, p.Vocals);

            chart._endTime = Il2CppUtil.Us(p.EndUs);
            chart._noteEndTime = Il2CppUtil.Us(p.NoteEndUs);
            return chart;
        }

        // ------------------------------------------------------------------ sync / beats / sections

        private static void WriteSync(Chart chart, ProcessedChart p)
        {
            var sync = chart.SyncTrack ?? (chart._SyncTrack_k__BackingField = new SyncTrack(p.Resolution));

            var tempos = p.Tempos.Select(t => (t.tick, new Tempo
            {
                MicrosecondsPerQuarter = Il2CppUtil.Us(t.usPerQuarter),
                PositionInMicroseconds = Il2CppUtil.Us(t.us),
            })).ToList();
            sync.TempoMarkers.Clear();
            Il2CppUtil.AppendPairs(sync.TempoMarkers, tempos);

            var sigs = new List<(long, TimeSig)>();
            long measureTicks = 0;
            TimeSig prev = default;
            long prevTick = 0;
            for (int i = 0; i < p.TimeSigs.Count; i++)
            {
                var (tick, num, denExp) = p.TimeSigs[i];
                if (i > 0) measureTicks += prev.QuarterTickOffsetToMeasureTicks(tick - prevTick, p.Resolution);
                var ts = new TimeSig
                {
                    Numerator = (byte)num,
                    DenominatorExponent = (byte)denExp,
                    MidiClocksPerClick = 24,
                    Num32ndsPerMidiQuarter = 8,
                    PositionInMeasureTicks = measureTicks,
                };
                sigs.Add((tick, ts));
                prev = ts; prevTick = tick;
            }
            sync.TimeSigs.Clear();
            Il2CppUtil.AppendPairs(sync.TimeSigs, sigs);
        }

        private static void WriteBeats(Chart chart, ProcessedChart p)
        {
            var beats = chart.BeatMap ?? (chart._BeatMap_k__BackingField = new BeatMap());
            foreach (var (us, type) in p.Beats)
            {
                var pos = Il2CppUtil.Us(us);
                var bt = type switch { RawBeat.Measure => BeatlineType.Measure, RawBeat.Strong => BeatlineType.Strong, _ => BeatlineType.Weak };
                beats.Add(ref pos, ref bt);
            }
            beats.RefreshCaches();
        }

        private static void WriteSections(Chart chart, ProcessedChart p)
        {
            if (p.Sections.Count == 0) return;
            try
            {
                var list = chart.Sections ?? (chart._Sections_k__BackingField = new ManagedList<Il2CppSystem.ValueTuple<Microseconds, NonNullString>>());
                AppendTimedStrings(list, p.Sections);
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("Could not add practice sections: " + e.Message);
            }
        }

        /// <summary>Appends (time, text) pairs to a ManagedList of ValueTuple&lt;Microseconds, NonNullString&gt;.</summary>
        private static void AppendTimedStrings(ManagedList<Il2CppSystem.ValueTuple<Microseconds, NonNullString>> list, IReadOnlyList<(long us, string text)> items)
        {
            if (items.Count == 0) return;
            IntPtr tupleClass = Il2CppUtil.ClassOf<Il2CppSystem.ValueTuple<Microseconds, NonNullString>>();
            IntPtr nnsClass = Il2CppUtil.ClassOf<NonNullString>();
            int o1 = Il2CppUtil.FieldOffset(tupleClass, "Item1");
            int o2 = Il2CppUtil.FieldOffset(tupleClass, "Item2");
            int strOff = Il2CppUtil.FieldOffset(nnsClass, "_value");

            var boxes = new List<Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase>();
            foreach (var (us, text) in items)
            {
                IntPtr box = IL2CPP.il2cpp_object_new(tupleClass);
                byte* data = (byte*)IL2CPP.il2cpp_object_unbox(box);
                *(long*)(data + o1) = us;
                IntPtr str = IL2CPP.ManagedStringToIl2Cpp(text ?? "");
                IL2CPP.il2cpp_gc_wbarrier_set_field(box, (IntPtr)(data + o2 + strOff), str);
                boxes.Add(new Il2CppSystem.ValueTuple<Microseconds, NonNullString>(box));
            }
            IntPtr arr = Il2CppUtil.ValueArray(tupleClass, boxes);
            var wrapped = new Il2CppReferenceArray<Il2CppSystem.ValueTuple<Microseconds, NonNullString>>(arr);
            list.AddRange(wrapped, 0, boxes.Count);
        }

        // ------------------------------------------------------------------ vocals

        private static void WriteVocals(VocalsTrack track, PVocals v)
        {
            var part = track[0];

            // Two spline points per note: the start (line on) and the end (line on only when sliding into the next note).
            // RawValue: bit 7 = line on, bits 0..6 = MIDI pitch (0 = spoken).
            IntPtr pointClass = Il2CppUtil.ClassOf<VocalSplinePoint>();
            int pSize = Il2CppUtil.ValueSize(pointClass);
            int pTime = Il2CppUtil.FieldOffset(pointClass, "Time");
            int pRaw = Il2CppUtil.FieldOffset(pointClass, "RawValue");
            int count = v.Notes.Count * 2;
            byte* buf = (byte*)NativeMemory.AllocZeroed((nuint)(pSize * Math.Max(1, count)));
            try
            {
                for (int i = 0; i < v.Notes.Count; i++)
                {
                    var n = v.Notes[i];
                    byte pitch = (byte)Math.Clamp(n.Pitch, 0, 127);
                    byte* start = buf + (2 * i) * pSize;
                    byte* end = start + pSize;
                    *(long*)(start + pTime) = n.StartUs;
                    start[pRaw] = (byte)(0x80 | pitch);
                    *(long*)(end + pTime) = n.EndUs;
                    end[pRaw] = (byte)((n.SlidesToNext ? 0x80 : 0) | pitch);
                }
                Il2CppUtil.AppendRaw(part.NoteSpline, buf, pSize, count);
            }
            finally { NativeMemory.Free(buf); }

            AppendTimedStrings(part.Lyrics, v.Notes.Select(n => (n.StartUs, n.Lyric)).ToList());

            IntPtr phraseClass = Il2CppUtil.ClassOf<VocalPhrase>();
            int phSize = Il2CppUtil.ValueSize(phraseClass);
            int phStart = Il2CppUtil.FieldOffset(phraseClass, "StartTime");
            int phEnd = Il2CppUtil.FieldOffset(phraseClass, "EndTime");
            int phType = Il2CppUtil.FieldOffset(phraseClass, "PhraseType");
            buf = (byte*)NativeMemory.AllocZeroed((nuint)(phSize * Math.Max(1, v.Phrases.Count)));
            try
            {
                for (int i = 0; i < v.Phrases.Count; i++)
                {
                    byte* e = buf + i * phSize;
                    *(long*)(e + phStart) = v.Phrases[i].startUs;
                    *(long*)(e + phEnd) = v.Phrases[i].endUs;
                    *(int*)(e + phType) = (int)(v.Phrases[i].power ? VocalPhraseType.PoweredVocal : VocalPhraseType.Vocal);
                }
                Il2CppUtil.AppendRaw(track.VocalPhrases_1, buf, phSize, v.Phrases.Count);
            }
            finally { NativeMemory.Free(buf); }

            Il2CppUtil.AppendPairs(track.PowerPhrases, Ranges(v.Phrases.Where(ph => ph.power).Select(ph => (ph.startUs, ph.endUs)).ToList()));
            Il2CppUtil.AppendPairs(track.PowerWindows, Ranges(v.PowerWindows));

            IntPtr keyClass = Il2CppUtil.ClassOf<KeySignatureChange>();
            int kSize = Il2CppUtil.ValueSize(keyClass);
            int kKey = Il2CppUtil.FieldOffset(keyClass, "KeySignature");
            buf = (byte*)NativeMemory.AllocZeroed((nuint)kSize);
            try
            {
                *(int*)(buf + kKey) = v.Key;
                Il2CppUtil.AppendRaw(track.KeySignatureChanges, buf, kSize, 1);
            }
            finally { NativeMemory.Free(buf); }
        }

        // ------------------------------------------------------------------ guitar / bass

        private static void WriteFiveFret(FiveFretTrack track, PFiveFret part, SongStem stem)
        {
            for (int d = 0; d < 4; d++)
            {
                var diff = Difficulty(track, d);
                var notes = part.Diffs[d];
                int sustainTotal = notes.Sum(n => n.Sustains.Count);

                var noteColl = TimedCollection<GuitarNote>.Create(notes.Count);
                var susColl = TimedCollection<GuitarSustain>.Create(sustainTotal);
                long* nTicks = noteColl._Ticks_k__BackingField;
                Microseconds* nUs = noteColl._Microseconds_k__BackingField;
                GuitarNote* nEl = noteColl._Elements_k__BackingField;
                long* sTicks = susColl._Ticks_k__BackingField;
                Microseconds* sUs = susColl._Microseconds_k__BackingField;
                GuitarSustain* sEl = susColl._Elements_k__BackingField;

                int si = 0;
                for (int i = 0; i < notes.Count; i++)
                {
                    var n = notes[i];
                    nTicks[i] = n.Tick;
                    nUs[i] = Il2CppUtil.Us(n.Us);
                    nEl[i] = new GuitarNote
                    {
                        LaneMask = (GuitarLaneMask)n.Mask,
                        LaneCount = n.Count,
                        Style = (GuitarNoteStyle)n.Style,
                        SustainCount = (byte)n.Sustains.Count,
                        SustainIndex = n.Sustains.Count > 0 ? si : 0,
                    };
                    foreach (var s in n.Sustains)
                    {
                        sTicks[si] = s.EndTick;
                        sUs[si] = Il2CppUtil.Us(s.EndUs);
                        sEl[si] = new GuitarSustain { LaneMask = (GuitarLaneMask)s.Mask, LaneCount = s.Count };
                        si++;
                    }
                }
                diff._Notes_k__BackingField = noteColl;
                diff._Sustains_k__BackingField = susColl;
            }
            Il2CppUtil.AppendPairs(track.Powers, Ranges(part.Powers));
            Il2CppUtil.AppendPairs(track.Solos, Ranges(part.Solos));
            try
            {
                Il2CppUtil.AppendPairs(track.ActiveInstrumentEvents, new List<(Microseconds, SongStem)> { (Il2CppUtil.Us(0), stem) });
            }
            catch (Exception e) { Plugin.Verbose("ActiveInstrumentEvents: " + e.Message); }
        }

        private static SustainedDifficulty<GuitarNote, GuitarSustain> Difficulty(FiveFretTrack t, int d) =>
            d switch { 0 => t.Easy, 1 => t.Medium, 2 => t.Hard, _ => t.Expert };

        // ------------------------------------------------------------------ pads

        private static void WritePads(GamePadTrack track, PFiveFret part)
        {
            for (int d = 0; d < 4; d++)
            {
                var diff = d switch { 0 => track.Easy, 1 => track.Medium, 2 => track.Hard, _ => track.Expert };
                var notes = part.Diffs[d];
                int sustainTotal = notes.Sum(n => n.Sustains.Count);
                var noteColl = TimedCollection<PadNote>.Create(notes.Count);
                var susColl = TimedCollection<PadSustain>.Create(sustainTotal);
                long* nTicks = noteColl._Ticks_k__BackingField;
                Microseconds* nUs = noteColl._Microseconds_k__BackingField;
                PadNote* nEl = noteColl._Elements_k__BackingField;
                long* sTicks = susColl._Ticks_k__BackingField;
                Microseconds* sUs = susColl._Microseconds_k__BackingField;
                PadSustain* sEl = susColl._Elements_k__BackingField;
                int si = 0;
                for (int i = 0; i < notes.Count; i++)
                {
                    var n = notes[i];
                    nTicks[i] = n.Tick;
                    nUs[i] = Il2CppUtil.Us(n.Us);
                    nEl[i] = new PadNote
                    {
                        LaneMask = (PadLaneMask)n.Mask,
                        LaneCount = n.Count,
                        SustainCount = (byte)n.Sustains.Count,
                        SustainIndex = n.Sustains.Count > 0 ? si : 0,
                    };
                    foreach (var s in n.Sustains)
                    {
                        sTicks[si] = s.EndTick;
                        sUs[si] = Il2CppUtil.Us(s.EndUs);
                        sEl[si] = new PadSustain { LaneMask = (PadLaneMask)s.Mask };
                        si++;
                    }
                }
                diff._Notes_k__BackingField = noteColl;
                diff._Sustains_k__BackingField = susColl;
            }
            Il2CppUtil.AppendPairs(track.Powers, Ranges(part.Powers));
            Il2CppUtil.AppendPairs(track.Solos, Ranges(part.Solos));
        }

        // ------------------------------------------------------------------ drums

        private static void WriteDrums(FourLaneDrumTrack track, PDrums part)
        {
            track._Legacy_k__BackingField = part.Legacy;
            for (int d = 0; d < 4; d++)
            {
                var list = d switch { 0 => track.Easy, 1 => track.Medium, 2 => track.Hard, _ => track.Expert };
                var items = part.Diffs[d].Select(n => (
                    new ChartTime { Ticks = n.Tick, Microseconds = Il2CppUtil.Us(n.Us) },
                    new DrumNote { Lanes = (DrumLaneMask)n.Lanes, Dynamics = (DrumDynamicsMask)n.Dynamics, Flags = (DrumFlags)n.Flags })).ToList();
                Il2CppUtil.AppendPairs(list, items);
            }
            Il2CppUtil.AppendPairs(track.Powers, Ranges(part.Powers));
            Il2CppUtil.AppendPairs(track.Solos, Ranges(part.Solos));
            Il2CppUtil.AppendPairs(track.Activations, Ranges(part.Activations));
            Il2CppUtil.AppendPairs(track.SingleLanes, Ranges(part.SingleLanes));
            Il2CppUtil.AppendPairs(track.DoubleLanes, Ranges(part.DoubleLanes));
        }

        private static List<(Microseconds, Microseconds)> Ranges(List<(long, long)> r) =>
            r.Select(x => (Il2CppUtil.Us(x.Item1), Il2CppUtil.Us(x.Item2))).ToList();
    }
}
