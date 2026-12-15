using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace StageTourCustomSongs.Charts
{
    /// <summary>Parses Rock Band / Clone Hero / YARG style notes.mid files.</summary>
    public static class MidiChartParser
    {
        private struct NoteSpan { public int Note; public long Start, End; public int Velocity; }

        private sealed class MidiTrack
        {
            public string Name = "";
            public readonly List<NoteSpan> Notes = new();
            public readonly List<(long tick, string text)> Texts = new();
            public readonly List<(long tick, byte[] data)> SysEx = new();
        }

        private static readonly int[] DiffBase = { 60, 72, 84, 96 };

        public static RawChart Parse(byte[] data, SongIni ini)
        {
            var chart = new RawChart { IsMidi = true };
            var tracks = ReadFile(data, chart);
            RawVocals harm1 = null;

            foreach (var t in tracks)
            {
                switch (t.Name.Trim().ToUpperInvariant())
                {
                    case "PART GUITAR":
                    case "T1 GEMS":
                        chart.Guitar ??= ParseFiveFret(t, ini);
                        break;
                    case "PART BASS":
                        chart.Bass ??= ParseFiveFret(t, ini);
                        break;
                    case "PART RHYTHM":
                        chart.Rhythm ??= ParseFiveFret(t, ini);
                        break;
                    case "PART DRUMS":
                        chart.Drums ??= ParseDrums(t, ini);
                        break;
                    case "PART VOCALS":
                        chart.Vocals ??= ParseVocals(t);
                        break;
                    case "HARM1":
                        harm1 ??= ParseVocals(t);
                        break;
                    case "EVENTS":
                        ParseEvents(t, chart);
                        break;
                    case "BEAT":
                        foreach (var n in t.Notes)
                        {
                            if (n.Note == 12) chart.Beats.Add((n.Start, RawBeat.Measure));
                            else if (n.Note == 13) chart.Beats.Add((n.Start, RawBeat.Strong));
                        }
                        break;
                }
            }
            // Stage Tour has a single lead vocal part; fall back to the top harmony line.
            if ((chart.Vocals == null || chart.Vocals.IsEmpty) && harm1 != null && !harm1.IsEmpty) chart.Vocals = harm1;
            chart.Beats.Sort((a, b) => a.tick.CompareTo(b.tick));
            return chart;
        }

        // ------------------------------------------------------------------ file reading

        private static List<MidiTrack> ReadFile(byte[] data, RawChart chart)
        {
            int pos = 0;
            string Id() { var s = Encoding.ASCII.GetString(data, pos, 4); pos += 4; return s; }
            int BE32() { int v = (data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3]; pos += 4; return v; }
            int BE16() { int v = (data[pos] << 8) | data[pos + 1]; pos += 2; return v; }

            if (data.Length < 14 || Id() != "MThd") throw new InvalidDataException("Not a MIDI file (missing MThd).");
            int hdrLen = BE32();
            int hdrStart = pos;
            BE16(); // format
            int ntrks = BE16();
            int division = BE16();
            if ((division & 0x8000) != 0) throw new InvalidDataException("SMPTE-timed MIDI files are not supported.");
            chart.Resolution = division;
            pos = hdrStart + hdrLen;

            var tracks = new List<MidiTrack>();
            for (int t = 0; t < ntrks && pos + 8 <= data.Length; t++)
            {
                string id = Id();
                int len = BE32();
                int end = Math.Min(data.Length, pos + len);
                if (id == "MTrk") tracks.Add(ReadTrack(data, pos, end, chart, tracks.Count == 0));
                pos = end;
            }
            if (chart.Tempos.Count == 0 || chart.Tempos[0].Tick != 0)
                chart.Tempos.Insert(0, new TempoChange { Tick = 0, MicrosPerQuarter = 500000 });
            if (chart.TimeSigs.Count == 0 || chart.TimeSigs[0].Tick != 0)
                chart.TimeSigs.Insert(0, new TimeSigChange { Tick = 0, Numerator = 4, DenominatorExp = 2 });
            chart.Tempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
            chart.TimeSigs.Sort((a, b) => a.Tick.CompareTo(b.Tick));
            return tracks;
        }

        private static MidiTrack ReadTrack(byte[] d, int pos, int end, RawChart chart, bool isFirst)
        {
            var track = new MidiTrack();
            long tick = 0;
            int running = 0;
            var open = new Dictionary<int, (long start, int vel)>();

            int VarLen()
            {
                int v = 0;
                for (int i = 0; i < 4 && pos < end; i++)
                {
                    byte b = d[pos++];
                    v = (v << 7) | (b & 0x7F);
                    if ((b & 0x80) == 0) break;
                }
                return v;
            }

            void CloseNote(int note, long at)
            {
                if (open.TryGetValue(note, out var o))
                {
                    track.Notes.Add(new NoteSpan { Note = note, Start = o.start, End = at, Velocity = o.vel });
                    open.Remove(note);
                }
            }

            while (pos < end)
            {
                tick += VarLen();
                if (pos >= end) break;
                int status = d[pos];
                if (status >= 0x80) { pos++; if (status < 0xF0) running = status; }
                else status = running;

                if (status == 0xFF)
                {
                    int type = d[pos++];
                    int len = VarLen();
                    int dataStart = pos;
                    pos = Math.Min(end, pos + len);
                    switch (type)
                    {
                        case 0x03:
                            if (track.Name.Length == 0) track.Name = Latin1(d, dataStart, len);
                            break;
                        case 0x51 when len >= 3:
                            chart.Tempos.Add(new TempoChange
                            {
                                Tick = tick,
                                MicrosPerQuarter = (d[dataStart] << 16) | (d[dataStart + 1] << 8) | d[dataStart + 2]
                            });
                            break;
                        case 0x58 when len >= 2:
                            chart.TimeSigs.Add(new TimeSigChange { Tick = tick, Numerator = d[dataStart], DenominatorExp = d[dataStart + 1] });
                            break;
                        case 0x2F:
                            pos = end;
                            break;
                        default:
                            if (type >= 0x01 && type <= 0x0F) track.Texts.Add((tick, Latin1(d, dataStart, len)));
                            break;
                    }
                }
                else if (status == 0xF0 || status == 0xF7)
                {
                    int len = VarLen();
                    var bytes = new byte[Math.Max(0, Math.Min(len, end - pos))];
                    Array.Copy(d, pos, bytes, 0, bytes.Length);
                    pos += len;
                    track.SysEx.Add((tick, bytes));
                }
                else
                {
                    int kind = status & 0xF0;
                    int a = pos < end ? d[pos++] : 0;
                    int b = 0;
                    if (kind != 0xC0 && kind != 0xD0) b = pos < end ? d[pos++] : 0;
                    if (kind == 0x90 && b > 0)
                    {
                        CloseNote(a, tick); // re-trigger closes the previous instance
                        open[a] = (tick, b);
                    }
                    else if (kind == 0x80 || (kind == 0x90 && b == 0))
                    {
                        CloseNote(a, tick);
                    }
                }
            }
            foreach (var n in open.Keys.ToList()) CloseNote(n, tick);
            track.Notes.Sort((x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start) : x.Note.CompareTo(y.Note));
            return track;
        }

        private static string Latin1(byte[] d, int start, int len)
        {
            len = Math.Max(0, Math.Min(len, d.Length - start));
            try { return Encoding.UTF8.GetString(d, start, len); }
            catch { return Encoding.Latin1.GetString(d, start, len); }
        }

        private static List<TickRange> Ranges(MidiTrack t, int note) =>
            t.Notes.Where(n => n.Note == note).Select(n => new TickRange(n.Start, Math.Max(n.End, n.Start + 1))).ToList();

        private static bool InAny(List<TickRange> ranges, long tick)
        {
            foreach (var r in ranges) if (r.Contains(tick)) return true;
            return false;
        }

        private static bool HasText(MidiTrack t, string token) =>
            t.Texts.Any(x => x.text.Trim().Trim('[', ']').Equals(token, StringComparison.OrdinalIgnoreCase));

        // ------------------------------------------------------------------ five fret

        /// <summary>Phase Shift sysex: 'P','S',0,0,difficulty,type,on/off. Returns ranges per difficulty.</summary>
        private static List<TickRange>[] SysExRanges(MidiTrack t, int wantedType)
        {
            var result = new[] { new List<TickRange>(), new List<TickRange>(), new List<TickRange>(), new List<TickRange>() };
            var startAt = new long?[4];
            foreach (var (tick, raw) in t.SysEx)
            {
                if (raw.Length < 7 || raw[0] != 0x50 || raw[1] != 0x53 || raw[2] != 0x00 || raw[3] != 0x00) continue;
                int diff = raw[4], type = raw[5], on = raw[6];
                if (type != wantedType) continue;
                for (int dIdx = 0; dIdx < 4; dIdx++)
                {
                    if (diff != 0xFF && diff != dIdx) continue;
                    if (on != 0) startAt[dIdx] ??= tick;
                    else if (startAt[dIdx] is long s) { result[dIdx].Add(new TickRange(s, Math.Max(tick, s + 1))); startAt[dIdx] = null; }
                }
            }
            return result;
        }

        private static RawFiveFret ParseFiveFret(MidiTrack t, SongIni ini)
        {
            var part = new RawFiveFret();
            bool enhancedOpens = HasText(t, "ENHANCED_OPENS");
            var taps = Ranges(t, 104);
            var sysOpen = SysExRanges(t, 1);
            var sysTap = SysExRanges(t, 4);

            for (int diff = 0; diff < 4; diff++)
            {
                int b = DiffBase[diff];
                var forceHopo = Ranges(t, b + 5);
                var forceStrum = Ranges(t, b + 6);
                foreach (var n in t.Notes)
                {
                    int lane;
                    if (n.Note >= b && n.Note <= b + 4) lane = n.Note - b + 1;
                    else if (enhancedOpens && n.Note == b - 1) lane = 0;
                    else continue;

                    if (lane == 1 && InAny(sysOpen[diff], n.Start)) lane = 0;

                    part.Notes[diff].Add(new RawFretNote
                    {
                        Tick = n.Start,
                        Length = n.End - n.Start,
                        Lane = lane,
                        ForceHopo = InAny(forceHopo, n.Start),
                        ForceStrum = InAny(forceStrum, n.Start),
                        Tap = InAny(taps, n.Start) || InAny(sysTap[diff], n.Start),
                    });
                }
            }

            var sp = Ranges(t, 116);
            var solo = Ranges(t, 103);
            if (sp.Count == 0 && ini.Int("multiplier_note", 116) == 103)
            {
                part.StarPower.AddRange(solo);
            }
            else
            {
                part.StarPower.AddRange(sp);
                part.Solos.AddRange(solo);
            }
            return part;
        }

        // ------------------------------------------------------------------ drums

        private static RawDrums ParseDrums(MidiTrack t, SongIni ini)
        {
            var part = new RawDrums();
            bool fiveLane = ini.Bool("five_lane_drums") || t.Notes.Any(n => DiffBase.Any(b => n.Note == b + 5));
            var yTom = Ranges(t, 110);
            var bTom = Ranges(t, 111);
            var gTom = Ranges(t, 112);
            bool pro = fiveLane || ini.Bool("pro_drums") || yTom.Count + bTom.Count + gTom.Count > 0;
            bool dynamics = HasText(t, "ENABLE_CHART_DYNAMICS");
            part.ProDrums = pro;

            for (int diff = 0; diff < 4; diff++)
            {
                int b = DiffBase[diff];
                foreach (var n in t.Notes)
                {
                    bool dbl = diff == 3 && n.Note == 95;
                    int raw;
                    if (dbl) raw = 0;
                    else if (n.Note >= b && n.Note <= b + 5) raw = n.Note - b;
                    else continue;

                    int lane; bool cym;
                    if (fiveLane)
                    {
                        // kick, red, yellow(cym), blue(tom), orange(cym), green(tom)
                        switch (raw)
                        {
                            case 0: lane = 0; cym = false; break;
                            case 1: lane = 1; cym = false; break;
                            case 2: lane = 2; cym = true; break;
                            case 3: lane = 3; cym = false; break;
                            case 4: lane = 4; cym = true; break;
                            default: lane = 4; cym = false; break;
                        }
                    }
                    else
                    {
                        if (raw > 4) continue;
                        lane = raw;
                        cym = false;
                        if (pro)
                        {
                            if (lane == 2) cym = !InAny(yTom, n.Start);
                            else if (lane == 3) cym = !InAny(bTom, n.Start);
                            else if (lane == 4) cym = !InAny(gTom, n.Start);
                        }
                    }

                    part.Notes[diff].Add(new RawDrumNote
                    {
                        Tick = n.Start,
                        Lane = lane,
                        Cymbal = cym,
                        DoubleKick = dbl,
                        Accent = dynamics && lane != 0 && n.Velocity == 127,
                        Ghost = dynamics && lane != 0 && n.Velocity == 1,
                    });
                }
            }

            part.StarPower.AddRange(Ranges(t, 116));
            part.Solos.AddRange(Ranges(t, 103));
            part.Flams.AddRange(Ranges(t, 109));
            part.SingleRolls.AddRange(Ranges(t, 126));
            part.DoubleRolls.AddRange(Ranges(t, 127));
            // Drum fills are marked with 120-124 together; use any of them, de-duplicated by start tick.
            var fills = new SortedDictionary<long, long>();
            for (int note = 120; note <= 124; note++)
                foreach (var r in Ranges(t, note))
                    fills[r.Start] = Math.Max(fills.TryGetValue(r.Start, out var e) ? e : 0, r.End);
            foreach (var kv in fills) part.Fills.Add(new TickRange(kv.Key, kv.Value));
            return part;
        }

        // ------------------------------------------------------------------ events

        // ------------------------------------------------------------------ vocals

        /// <summary>PART VOCALS / HARMx: notes 36..84 are sung (or spoken) notes, 105/106 phrases, 116 overdrive.</summary>
        private static RawVocals ParseVocals(MidiTrack t)
        {
            var v = new RawVocals();
            foreach (var n in t.Notes)
            {
                if (n.Note >= 36 && n.Note <= 84)
                    v.Notes.Add(new RawVocalNote { Tick = n.Start, Length = Math.Max(1, n.End - n.Start), Pitch = n.Note });
            }
            v.Phrases.AddRange(Ranges(t, 105));
            v.Phrases.AddRange(Ranges(t, 106));
            v.Phrases.Sort((a, b) => a.Start.CompareTo(b.Start));
            v.StarPower.AddRange(Ranges(t, 116));
            foreach (var (tick, text) in t.Texts)
            {
                var s = text.Trim();
                if (s.Length == 0 || s.StartsWith("[")) continue; // [play], [idle], ... animation events
                v.Lyrics.Add((tick, s));
            }
            return v;
        }

        private static void ParseEvents(MidiTrack t, RawChart chart)
        {
            foreach (var (tick, rawText) in t.Texts)
            {
                var text = rawText.Trim().Trim('[', ']').Trim();
                if (text.Equals("end", StringComparison.OrdinalIgnoreCase)) { chart.EndTick ??= tick; continue; }
                string name = null;
                if (text.StartsWith("section ", StringComparison.OrdinalIgnoreCase)) name = text.Substring(8);
                else if (text.StartsWith("prc_", StringComparison.OrdinalIgnoreCase)) name = text.Substring(4);
                if (name != null) chart.Sections.Add((tick, PrettySection(name)));
            }
        }

        internal static string PrettySection(string s)
        {
            s = s.Replace('_', ' ').Trim();
            if (s.Length == 0) return s;
            return char.ToUpperInvariant(s[0]) + s.Substring(1);
        }
    }
}
