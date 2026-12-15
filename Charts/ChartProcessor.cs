using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace StageTourCustomSongs.Charts
{
    // ------------------------------------------------------------------ processed (game-ready) model

    public sealed class PSustain
    {
        public long EndTick, EndUs;
        public int Mask;
        public byte Count;
    }

    public sealed class PNote
    {
        public long Tick, Us;
        public int Mask;     // GuitarLaneMask or PadLaneMask bits
        public byte Count;
        public byte Style;   // 0 strum, 1 hopo, 2 tap (guitar only)
        public readonly List<PSustain> Sustains = new();
    }

    public sealed class PFiveFret
    {
        public readonly List<PNote>[] Diffs = { new(), new(), new(), new() };
        public readonly List<(long, long)> Powers = new();
        public readonly List<(long, long)> Solos = new();
    }

    public sealed class PDrumNote
    {
        public long Tick, Us;
        public byte Lanes, Dynamics, Flags;
    }

    public sealed class PDrums
    {
        public readonly List<PDrumNote>[] Diffs = { new(), new(), new(), new() };
        public readonly List<(long, long)> Powers = new();
        public readonly List<(long, long)> Solos = new();
        public readonly List<(long, long)> Activations = new();
        public readonly List<(long, long)> SingleLanes = new();
        public readonly List<(long, long)> DoubleLanes = new();
        public bool Legacy;
    }

    public sealed class ProcessedChart
    {
        public long Resolution;
        public readonly List<(long tick, long usPerQuarter, long us)> Tempos = new();
        public readonly List<(long tick, int num, int denExp)> TimeSigs = new();
        public readonly List<(long us, RawBeat type)> Beats = new();
        public readonly List<(long us, string name)> Sections = new();
        public long EndUs, NoteEndUs;

        public PFiveFret Guitar;   // -> FiveFretGuitar
        public PFiveFret Rhythm;   // -> FiveFretRhythm (from PART BASS, or PART RHYTHM)
        public bool RhythmIsBass;
        public PDrums Drums;
        public PFiveFret FourPad;
        public PFiveFret FivePad;

        public double FirstBpm => Tempos.Count > 0 ? 60_000_000.0 / Tempos[0].usPerQuarter : 120;
    }

    public static class ChartProcessor
    {
        public static ProcessedChart LoadFromFolder(string folder, SongIni ini, bool generatePads)
        {
            var mid = Path.Combine(folder, "notes.mid");
            var chartPath = Path.Combine(folder, "notes.chart");
            RawChart raw;
            double offsetSeconds = 0;
            if (File.Exists(mid))
            {
                raw = MidiChartParser.Parse(File.ReadAllBytes(mid), ini);
            }
            else if (File.Exists(chartPath))
            {
                var r = DotChartParser.Parse(File.ReadAllText(chartPath, Encoding.UTF8), ini);
                raw = r.Chart;
                offsetSeconds = r.OffsetSeconds;
            }
            else throw new FileNotFoundException("No notes.mid or notes.chart in " + folder);

            long delayUs = ini.Long("delay", 0) * 1000 + (long)(offsetSeconds * 1_000_000);
            return Process(raw, ini, delayUs, generatePads);
        }

        public static ProcessedChart Process(RawChart raw, SongIni ini, long delayUs, bool generatePads)
        {
            var p = new ProcessedChart { Resolution = raw.Resolution };
            var tm = new TempoMap(raw, delayUs);
            foreach (var t in tm.Segments) p.Tempos.Add((t.Tick, t.Uspq, t.Us));
            foreach (var ts in raw.TimeSigs) p.TimeSigs.Add((ts.Tick, Math.Max(1, ts.Numerator), Math.Clamp(ts.DenominatorExp, 0, 6)));

            long res = raw.Resolution;
            long hopoThreshold;
            if (ini.Has("hopo_frequency")) hopoThreshold = ini.Long("hopo_frequency", res * 65 / 192);
            else if (ini.Bool("eighthnote_hopo")) hopoThreshold = res / 2;
            else hopoThreshold = res * 65 / 192;
            long sustainCutoff = ini.Has("sustain_cutoff_threshold")
                ? ini.Long("sustain_cutoff_threshold", 0)
                : raw.IsMidi ? res / 3 : 0;

            p.Guitar = FiveFret(raw.Guitar, tm, hopoThreshold, sustainCutoff, raw.IsMidi);
            if (raw.Bass != null && !raw.Bass.IsEmpty) { p.Rhythm = FiveFret(raw.Bass, tm, hopoThreshold, sustainCutoff, raw.IsMidi); p.RhythmIsBass = true; }
            else p.Rhythm = FiveFret(raw.Rhythm, tm, hopoThreshold, sustainCutoff, raw.IsMidi);
            p.Drums = Drums(raw.Drums, tm);

            if (generatePads)
            {
                var src = p.Guitar ?? p.Rhythm;
                if (src != null)
                {
                    p.FivePad = Pads(src, 5);
                    p.FourPad = Pads(src, 4);
                }
            }

            foreach (var (tick, name) in raw.Sections.OrderBy(s => s.tick)) p.Sections.Add((tm.ToUs(tick), name));

            // End of notes
            long noteEnd = 0;
            void Track(PFiveFret f)
            {
                if (f == null) return;
                foreach (var d in f.Diffs)
                    foreach (var n in d)
                    {
                        noteEnd = Math.Max(noteEnd, n.Us);
                        foreach (var s in n.Sustains) noteEnd = Math.Max(noteEnd, s.EndUs);
                    }
            }
            Track(p.Guitar); Track(p.Rhythm); Track(p.FourPad); Track(p.FivePad);
            if (p.Drums != null) foreach (var d in p.Drums.Diffs) foreach (var n in d) noteEnd = Math.Max(noteEnd, n.Us);
            p.NoteEndUs = noteEnd;
            long endUs = raw.EndTick is long e ? tm.ToUs(e) : noteEnd + 1_500_000;
            p.EndUs = Math.Max(endUs, noteEnd);

            // Beat lines
            long lastTick = Math.Max(tm.ToTick(p.EndUs), raw.EndTick ?? 0);
            var beats = new List<(long tick, RawBeat type)>();
            if (raw.Beats.Count > 0) beats.AddRange(raw.Beats);
            else GenerateBeats(raw, lastTick, beats);
            ExtendPastLastNote(beats, raw.Resolution, tm.ToTick(noteEnd));
            foreach (var (tick, type) in beats) p.Beats.Add((tm.ToUs(tick), type));
            return p;
        }

        // ------------------------------------------------------------------ guitar / bass

        private static PFiveFret FiveFret(RawFiveFret raw, TempoMap tm, long hopoThreshold, long sustainCutoff, bool isMidi)
        {
            if (raw == null || raw.IsEmpty) return null;
            var part = new PFiveFret();
            for (int diff = 0; diff < 4; diff++)
            {
                PNote prev = null;
                foreach (var group in raw.Notes[diff].GroupBy(n => n.Tick).OrderBy(g => g.Key))
                {
                    int mask = 0;
                    bool forceHopo = false, forceStrum = false, tap = false, toggle = false;
                    var ends = new SortedDictionary<long, int>();
                    foreach (var n in group)
                    {
                        int bit = 1 << n.Lane; // lane 0 open -> 1, lane 1 green -> 2 ... orange -> 32
                        mask |= bit;
                        forceHopo |= n.ForceHopo; forceStrum |= n.ForceStrum; tap |= n.Tap; toggle |= n.ToggleForce;
                        if (n.Length > sustainCutoff && n.Length > 0)
                        {
                            long end = n.Tick + n.Length;
                            ends[end] = (ends.TryGetValue(end, out var m) ? m : 0) | bit;
                        }
                    }
                    byte count = (byte)PopCount(mask);
                    long tick = group.Key;

                    bool natural = prev != null && tick - prev.Tick <= hopoThreshold && count == 1 && (prev.Mask & mask) == 0;
                    byte style;
                    if (tap) style = 2;
                    else if (isMidi) style = forceHopo ? (byte)1 : forceStrum ? (byte)0 : natural ? (byte)1 : (byte)0;
                    else style = (natural ^ toggle) ? (byte)1 : (byte)0;

                    var note = new PNote { Tick = tick, Us = tm.ToUs(tick), Mask = mask, Count = count, Style = style };
                    foreach (var kv in ends)
                        note.Sustains.Add(new PSustain { EndTick = kv.Key, EndUs = tm.ToUs(kv.Key), Mask = kv.Value, Count = (byte)PopCount(kv.Value) });
                    part.Diffs[diff].Add(note);
                    prev = note;
                }
            }
            foreach (var r in raw.StarPower) part.Powers.Add((tm.ToUs(r.Start), tm.ToUs(r.End)));
            foreach (var r in raw.Solos) part.Solos.Add((tm.ToUs(r.Start), tm.ToUs(r.End)));
            return part;
        }

        // ------------------------------------------------------------------ pads (generated from guitar)

        private static int PadMaskFromGuitar(int guitarMask, int lanes)
        {
            int m = 0;
            for (int lane = 1; lane <= 5; lane++)
            {
                if ((guitarMask & (1 << lane)) == 0) continue;
                int padLane = lanes == 5 ? lane : Math.Min(lane, 4);
                m |= 1 << (padLane - 1);
            }
            return m; // open notes (bit 0) are dropped
        }

        private static PFiveFret Pads(PFiveFret src, int lanes)
        {
            var part = new PFiveFret();
            for (int diff = 0; diff < 4; diff++)
            {
                foreach (var n in src.Diffs[diff])
                {
                    int mask = PadMaskFromGuitar(n.Mask, lanes);
                    if (mask == 0) continue;
                    var pn = new PNote { Tick = n.Tick, Us = n.Us, Mask = mask, Count = (byte)PopCount(mask) };
                    foreach (var s in n.Sustains)
                    {
                        int sm = PadMaskFromGuitar(s.Mask, lanes);
                        if (sm == 0) continue;
                        pn.Sustains.Add(new PSustain { EndTick = s.EndTick, EndUs = s.EndUs, Mask = sm, Count = (byte)PopCount(sm) });
                    }
                    part.Diffs[diff].Add(pn);
                }
            }
            part.Powers.AddRange(src.Powers);
            part.Solos.AddRange(src.Solos);
            return part;
        }

        // ------------------------------------------------------------------ drums

        private const byte KICK = 1, SNARE = 2, YPAD = 4, BPAD = 8, GPAD = 16, YCYM = 32, BCYM = 64, GCYM = 128;
        private const byte PLUS_KICK_ONLY = 1, FLAM = 4;

        private static PDrums Drums(RawDrums raw, TempoMap tm)
        {
            if (raw == null || raw.IsEmpty) return null;
            var part = new PDrums { Legacy = !raw.ProDrums };
            for (int diff = 0; diff < 4; diff++)
            {
                foreach (var group in raw.Notes[diff].GroupBy(n => n.Tick).OrderBy(g => g.Key))
                {
                    byte lanes = 0, dyn = 0, flags = 0;
                    bool normalKick = false, doubleKick = false;
                    foreach (var n in group)
                    {
                        switch (n.Lane)
                        {
                            case 0:
                                lanes |= KICK;
                                if (n.DoubleKick) doubleKick = true; else normalKick = true;
                                break;
                            case 1:
                                lanes |= SNARE;
                                if (n.Accent) dyn |= 0x01;
                                if (n.Ghost) dyn |= 0x10;
                                break;
                            case 2:
                                lanes |= n.Cymbal ? YCYM : YPAD;
                                if (n.Accent) dyn |= 0x02;
                                if (n.Ghost) dyn |= 0x20;
                                break;
                            case 3:
                                lanes |= n.Cymbal ? BCYM : BPAD;
                                if (n.Accent) dyn |= 0x04;
                                if (n.Ghost) dyn |= 0x40;
                                break;
                            case 4:
                                lanes |= n.Cymbal ? GCYM : GPAD;
                                if (n.Accent) dyn |= 0x08;
                                if (n.Ghost) dyn |= 0x80;
                                break;
                        }
                    }
                    if (doubleKick && !normalKick) flags |= PLUS_KICK_ONLY;
                    if (raw.Flams.Any(r => r.Contains(group.Key))) flags |= FLAM;
                    if (lanes == 0) continue;
                    part.Diffs[diff].Add(new PDrumNote { Tick = group.Key, Us = tm.ToUs(group.Key), Lanes = lanes, Dynamics = dyn, Flags = flags });
                }
            }
            foreach (var r in raw.StarPower) part.Powers.Add((tm.ToUs(r.Start), tm.ToUs(r.End)));
            foreach (var r in raw.Solos) part.Solos.Add((tm.ToUs(r.Start), tm.ToUs(r.End)));
            foreach (var r in raw.Fills) part.Activations.Add((tm.ToUs(r.Start), tm.ToUs(r.End)));
            foreach (var r in raw.SingleRolls) part.SingleLanes.Add((tm.ToUs(r.Start), tm.ToUs(r.End)));
            foreach (var r in raw.DoubleRolls) part.DoubleLanes.Add((tm.ToUs(r.Start), tm.ToUs(r.End)));
            return part;
        }

        // ------------------------------------------------------------------ beats

        /// <summary>
        /// The game's drum intensity radar throws when a note falls after the last measure line.
        /// Rock Band BEAT tracks often stop a beat or two before the final drum hit, so keep adding
        /// beats at the track's last spacing until a measure line lies past the last note.
        /// </summary>
        private static void ExtendPastLastNote(List<(long tick, RawBeat type)> beats, long res, long lastNoteTick)
        {
            beats.Sort((a, b) => a.tick.CompareTo(b.tick));
            int lastMeasure = beats.FindLastIndex(b => b.type == RawBeat.Measure);
            if (lastMeasure >= 0 && beats[lastMeasure].tick > lastNoteTick) return;

            long beatLen = beats.Count >= 2 ? beats[^1].tick - beats[^2].tick : res;
            if (beatLen <= 0) beatLen = res;
            int perMeasure = 4;
            int prevMeasure = lastMeasure > 0 ? beats.FindLastIndex(lastMeasure - 1, b => b.type == RawBeat.Measure) : -1;
            if (prevMeasure >= 0) perMeasure = lastMeasure - prevMeasure;

            long t = beats.Count > 0 ? beats[^1].tick : 0;
            int sinceMeasure = lastMeasure >= 0 ? beats.Count - 1 - lastMeasure : perMeasure - 1;
            while (true)
            {
                t += beatLen;
                sinceMeasure++;
                bool measure = sinceMeasure >= perMeasure;
                beats.Add((t, measure ? RawBeat.Measure : RawBeat.Strong));
                if (measure)
                {
                    sinceMeasure = 0;
                    if (t > lastNoteTick) break;
                }
            }
        }

        private static void GenerateBeats(RawChart raw, long lastTick, List<(long, RawBeat)> beats)
        {
            var sigs = raw.TimeSigs;
            long res = raw.Resolution;
            for (int i = 0; i < sigs.Count; i++)
            {
                long start = sigs[i].Tick;
                long stop = i + 1 < sigs.Count ? sigs[i + 1].Tick : lastTick + 1;
                int num = Math.Max(1, sigs[i].Numerator);
                long den = 1L << Math.Clamp(sigs[i].DenominatorExp, 0, 6);
                long beatTicks = Math.Max(1, res * 4 / den);
                int beatIndex = 0;
                for (long t = start; t < stop; t += beatTicks, beatIndex++)
                    beats.Add((t, beatIndex % num == 0 ? RawBeat.Measure : RawBeat.Strong));
            }
        }

        private static int PopCount(int v) { int c = 0; while (v != 0) { c += v & 1; v >>= 1; } return c; }
    }

    /// <summary>Tick &lt;-&gt; microsecond conversion with an optional global offset.</summary>
    public sealed class TempoMap
    {
        public readonly struct Seg
        {
            public readonly long Tick, Uspq, Us;
            public Seg(long t, long u, long us) { Tick = t; Uspq = u; Us = us; }
        }

        public readonly List<Seg> Segments = new();
        private readonly long _res;

        public TempoMap(RawChart raw, long offsetUs)
        {
            _res = Math.Max(1, raw.Resolution);
            long us = offsetUs, lastTick = 0, lastUspq = 500000;
            bool first = true;
            foreach (var t in raw.Tempos)
            {
                if (!first) us += (t.Tick - lastTick) * lastUspq / _res;
                if (Segments.Count > 0 && Segments[^1].Tick == t.Tick) Segments.RemoveAt(Segments.Count - 1);
                Segments.Add(new Seg(t.Tick, Math.Max(1, t.MicrosPerQuarter), us));
                lastTick = t.Tick; lastUspq = Math.Max(1, t.MicrosPerQuarter); first = false;
            }
            if (Segments.Count == 0) Segments.Add(new Seg(0, 500000, offsetUs));
        }

        private int Find(long tick)
        {
            int lo = 0, hi = Segments.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (Segments[mid].Tick <= tick) lo = mid; else hi = mid - 1;
            }
            return lo;
        }

        public long ToUs(long tick)
        {
            var s = Segments[Find(tick)];
            return s.Us + (tick - s.Tick) * s.Uspq / _res;
        }

        public long ToTick(long us)
        {
            int i = 0;
            while (i + 1 < Segments.Count && Segments[i + 1].Us <= us) i++;
            var s = Segments[i];
            return s.Tick + (us - s.Us) * _res / s.Uspq;
        }
    }
}
