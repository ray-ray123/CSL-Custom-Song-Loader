using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace StageTourCustomSongs.Charts
{
    /// <summary>Parses Clone Hero / Moonscraper notes.chart files.</summary>
    public static class DotChartParser
    {
        private static readonly Regex LineRx = new(@"^\s*(\d+)\s*=\s*(\w+)\s*(.*)$", RegexOptions.Compiled);
        private static readonly string[] Diffs = { "Easy", "Medium", "Hard", "Expert" };

        public sealed class Result
        {
            public RawChart Chart;
            public double OffsetSeconds;
        }

        public static Result Parse(string text, SongIni ini)
        {
            var chart = new RawChart { IsMidi = false, Resolution = 192 };
            var res = new Result { Chart = chart };
            var sections = SplitSections(text);

            if (sections.TryGetValue("Song", out var song))
            {
                foreach (var line in song)
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var key = line.Substring(0, eq).Trim();
                    var val = line.Substring(eq + 1).Trim().Trim('"');
                    if (key.Equals("Resolution", StringComparison.OrdinalIgnoreCase) && long.TryParse(val, out var r)) chart.Resolution = r;
                    if (key.Equals("Offset", StringComparison.OrdinalIgnoreCase) &&
                        double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var o)) res.OffsetSeconds = o;
                }
            }

            if (sections.TryGetValue("SyncTrack", out var sync))
            {
                foreach (var (tick, type, args) in Entries(sync))
                {
                    if (type == "B" && args.Length >= 1 && long.TryParse(args[0], out var milliBpm) && milliBpm > 0)
                        chart.Tempos.Add(new TempoChange { Tick = tick, MicrosPerQuarter = (long)Math.Round(60_000_000_000.0 / milliBpm) });
                    else if (type == "TS" && args.Length >= 1 && int.TryParse(args[0], out var num))
                    {
                        int denExp = args.Length >= 2 && int.TryParse(args[1], out var de) ? de : 2;
                        chart.TimeSigs.Add(new TimeSigChange { Tick = tick, Numerator = num, DenominatorExp = denExp });
                    }
                }
            }
            if (chart.Tempos.Count == 0 || chart.Tempos[0].Tick != 0) chart.Tempos.Insert(0, new TempoChange { Tick = 0, MicrosPerQuarter = 500000 });
            if (chart.TimeSigs.Count == 0 || chart.TimeSigs[0].Tick != 0) chart.TimeSigs.Insert(0, new TimeSigChange { Tick = 0, Numerator = 4, DenominatorExp = 2 });
            chart.Tempos.Sort((a, b) => a.Tick.CompareTo(b.Tick));
            chart.TimeSigs.Sort((a, b) => a.Tick.CompareTo(b.Tick));

            if (sections.TryGetValue("Events", out var events))
            {
                foreach (var (tick, type, args) in Entries(events))
                {
                    if (type != "E") continue;
                    var ev = string.Join(" ", args).Trim().Trim('"').Trim('[', ']');
                    if (ev.Equals("end", StringComparison.OrdinalIgnoreCase)) chart.EndTick ??= tick;
                    else if (ev.StartsWith("section ", StringComparison.OrdinalIgnoreCase))
                        chart.Sections.Add((tick, MidiChartParser.PrettySection(ev.Substring(8))));
                    else if (ev.StartsWith("prc_", StringComparison.OrdinalIgnoreCase))
                        chart.Sections.Add((tick, MidiChartParser.PrettySection(ev.Substring(4))));
                }
            }

            chart.Guitar = ParseFiveFret(sections, "Single");
            chart.Bass = ParseFiveFret(sections, "DoubleBass");
            chart.Rhythm = ParseFiveFret(sections, "DoubleRhythm");
            chart.Drums = ParseDrums(sections, ini);
            return res;
        }

        private static Dictionary<string, List<string>> SplitSections(string text)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            List<string> current = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    var name = line.Substring(1, line.Length - 2);
                    current = new List<string>();
                    result[name] = current;
                }
                else if (line == "{" || line == "}" || line.Length == 0) continue;
                else current?.Add(line);
            }
            return result;
        }

        private static IEnumerable<(long tick, string type, string[] args)> Entries(List<string> lines)
        {
            foreach (var line in lines)
            {
                var m = LineRx.Match(line);
                if (!m.Success) continue;
                if (!long.TryParse(m.Groups[1].Value, out var tick)) continue;
                var rest = m.Groups[3].Value.Trim();
                string[] args;
                if (m.Groups[2].Value == "E") args = new[] { rest };
                else args = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                yield return (tick, m.Groups[2].Value, args);
            }
        }

        private static RawFiveFret ParseFiveFret(Dictionary<string, List<string>> sections, string suffix)
        {
            var part = new RawFiveFret();
            bool any = false;
            for (int diff = 0; diff < 4; diff++)
            {
                if (!sections.TryGetValue(Diffs[diff] + suffix, out var lines)) continue;
                any = true;
                var forced = new HashSet<long>();
                var tap = new HashSet<long>();
                var notes = new List<RawFretNote>();
                long? soloStart = null;
                foreach (var (tick, type, args) in Entries(lines))
                {
                    if (type == "N" && args.Length >= 1 && int.TryParse(args[0], out var n))
                    {
                        long len = args.Length >= 2 && long.TryParse(args[1], out var l) ? l : 0;
                        if (n >= 0 && n <= 4) notes.Add(new RawFretNote { Tick = tick, Length = len, Lane = n + 1 });
                        else if (n == 7) notes.Add(new RawFretNote { Tick = tick, Length = len, Lane = 0 });
                        else if (n == 5) forced.Add(tick);
                        else if (n == 6) tap.Add(tick);
                    }
                    else if (type == "S" && args.Length >= 2 && args[0] == "2" && long.TryParse(args[1], out var spLen))
                    {
                        if (diff == 3 || part.StarPower.Count == 0) part.StarPower.Add(new TickRange(tick, tick + Math.Max(1, spLen)));
                    }
                    else if (type == "E" && args.Length >= 1)
                    {
                        var ev = args[0].Trim();
                        if (ev == "solo") soloStart = tick;
                        else if (ev == "soloend" && soloStart is long s) { if (diff == 3) part.Solos.Add(new TickRange(s, tick)); soloStart = null; }
                    }
                }
                for (int i = 0; i < notes.Count; i++)
                {
                    var x = notes[i];
                    x.ToggleForce = forced.Contains(x.Tick);
                    x.Tap = tap.Contains(x.Tick);
                    notes[i] = x;
                }
                part.Notes[diff].AddRange(notes);
            }
            // Star power is per difficulty in .chart; keep Expert's if present (deduplicate).
            var sp = part.StarPower.GroupBy(r => r.Start).Select(g => g.First()).OrderBy(r => r.Start).ToList();
            part.StarPower.Clear(); part.StarPower.AddRange(sp);
            return any && !part.IsEmpty ? part : null;
        }

        private static RawDrums ParseDrums(Dictionary<string, List<string>> sections, SongIni ini)
        {
            var part = new RawDrums();
            bool any = false;
            bool fiveLane = ini.Bool("five_lane_drums");
            bool pro = ini.Bool("pro_drums");

            // First pass: detect 5-lane / pro markers
            for (int diff = 0; diff < 4; diff++)
            {
                if (!sections.TryGetValue(Diffs[diff] + "Drums", out var lines)) continue;
                foreach (var (_, type, args) in Entries(lines))
                {
                    if (type != "N" || args.Length < 1 || !int.TryParse(args[0], out var n)) continue;
                    if (n == 5) fiveLane = true;
                    if (n >= 66 && n <= 68) pro = true;
                }
            }
            part.ProDrums = pro || fiveLane;

            for (int diff = 0; diff < 4; diff++)
            {
                if (!sections.TryGetValue(Diffs[diff] + "Drums", out var lines)) continue;
                any = true;
                var cymbalFlags = new HashSet<(long, int)>();
                var accentFlags = new HashSet<(long, int)>();
                var ghostFlags = new HashSet<(long, int)>();
                var flams = new HashSet<long>();
                var raws = new List<(long tick, int lane, bool dbl)>();
                long? soloStart = null;

                foreach (var (tick, type, args) in Entries(lines))
                {
                    if (type == "N" && args.Length >= 1 && int.TryParse(args[0], out var n))
                    {
                        if (n >= 0 && n <= 5) raws.Add((tick, n, false));
                        else if (n == 32 && diff == 3) raws.Add((tick, 0, true));
                        else if (n >= 66 && n <= 68) cymbalFlags.Add((tick, n - 64));      // 66->2 yellow, 67->3 blue, 68->4 green
                        else if (n >= 34 && n <= 38) accentFlags.Add((tick, n - 33));      // 34->1 red .. 38->5
                        else if (n >= 40 && n <= 44) ghostFlags.Add((tick, n - 39));
                        else if (n == 109) flams.Add(tick);
                    }
                    else if (type == "S" && args.Length >= 2 && long.TryParse(args[1], out var len))
                    {
                        var r = new TickRange(tick, tick + Math.Max(1, len));
                        if (diff != 3) continue;
                        if (args[0] == "2") part.StarPower.Add(r);
                        else if (args[0] == "64") part.Fills.Add(r);
                        else if (args[0] == "65") part.SingleRolls.Add(r);
                        else if (args[0] == "66") part.DoubleRolls.Add(r);
                    }
                    else if (type == "E" && args.Length >= 1)
                    {
                        var ev = args[0].Trim();
                        if (ev == "solo") soloStart = tick;
                        else if (ev == "soloend" && soloStart is long s) { if (diff == 3) part.Solos.Add(new TickRange(s, tick)); soloStart = null; }
                    }
                }

                foreach (var (tick, rawLane, dbl) in raws)
                {
                    int lane; bool cym;
                    if (fiveLane)
                    {
                        switch (rawLane)
                        {
                            case 0: lane = 0; cym = false; break;
                            case 1: lane = 1; cym = false; break;
                            case 2: lane = 2; cym = true; break;
                            case 3: lane = 3; cym = false; break;
                            case 4: lane = 4; cym = true; break;  // orange -> green cymbal
                            default: lane = 4; cym = false; break; // green -> green tom
                        }
                    }
                    else
                    {
                        if (rawLane > 4) continue;
                        lane = rawLane;
                        cym = pro && lane >= 2 && cymbalFlags.Contains((tick, lane));
                    }
                    if (diff == 3 && flams.Contains(tick)) part.Flams.Add(new TickRange(tick, tick + 1));
                    part.Notes[diff].Add(new RawDrumNote
                    {
                        Tick = tick,
                        Lane = lane,
                        Cymbal = cym,
                        DoubleKick = dbl,
                        Accent = lane != 0 && accentFlags.Contains((tick, rawLane)),
                        Ghost = lane != 0 && ghostFlags.Contains((tick, rawLane)),
                    });
                }
            }
            return any && !part.IsEmpty ? part : null;
        }
    }
}
