using System;
using System.Collections.Generic;
using System.Linq;

namespace StageTourCustomSongs.Charts
{
    public sealed class PVocalNote
    {
        public long StartUs, EndUs;
        public int Pitch;          // MIDI note, or 0 for a spoken (talkie) note
        public bool SlidesToNext;  // the pitch line stays on and glides into the next note
        public string Lyric = "";
    }

    public sealed class PVocals
    {
        public readonly List<PVocalNote> Notes = new();
        public readonly List<(long startUs, long endUs, bool power)> Phrases = new();
        public readonly List<(long startUs, long endUs)> PowerWindows = new();
        public int Key; // RebirthCommon.Parsing.Tracks.Vocals.KeySignature: 0..11 major from C, 12..23 minor from C
        public float Density, Peak, PitchRating; // intensity ratings, see VocalProcessor.Rate
        public float Rating => Math.Max(Density, Math.Max(Peak, PitchRating));
    }

    /// <summary>
    /// Converts a Rock Band PART VOCALS track to the layout Stage Tour uses for its own charts
    /// (worked out from official vocal dumps, see Game/VocalDump.cs).
    /// </summary>
    public static class VocalProcessor
    {
        // Overdrive activation windows in official charts start after the second overdrive phrase,
        // cover gaps of roughly 380 ms or more, and only reach a few seconds back into long breaks.
        private const long MinWindowUs = 380_000;
        private const long MaxWindowUs = 3_000_000;
        // Used to split notes into phrases when a chart has no 105/106 phrase markers.
        private const long PhraseBreakUs = 600_000;

        internal static PVocals Process(RawVocals raw, TempoMap tm)
        {
            if (raw == null || raw.IsEmpty) return null;
            var v = new PVocals();

            var lyrics = new Dictionary<long, string>();
            foreach (var (tick, text) in raw.Lyrics) lyrics.TryAdd(tick, text);

            PVocalNote prev = null;
            foreach (var n in raw.Notes.OrderBy(n => n.Tick))
            {
                if (prev != null && tm.ToUs(n.Tick) < prev.EndUs) prev.EndUs = tm.ToUs(n.Tick); // overlapping notes
                lyrics.TryGetValue(n.Tick, out var text);
                text ??= "";

                var note = new PVocalNote { StartUs = tm.ToUs(n.Tick), EndUs = tm.ToUs(n.Tick + n.Length), Pitch = n.Pitch };
                if (text.StartsWith("+"))
                {
                    // Slide: the previous note glides into this one, which has no syllable of its own.
                    if (prev != null && prev.Pitch != 0) prev.SlidesToNext = true;
                }
                else
                {
                    if (text.Contains('#') || text.Contains('^')) note.Pitch = 0;
                    note.Lyric = CleanLyric(text);
                }
                if (note.EndUs <= note.StartUs) note.EndUs = note.StartUs + 1;
                v.Notes.Add(note);
                prev = note;
            }

            BuildPhrases(v, raw, tm);
            BuildPowerWindows(v);
            v.Key = EstimateKey(v.Notes);
            Rate(v);
            return v;
        }

        /// <summary>Removes Rock Band lyric markers Stage Tour doesn't show. Keeps '-' and '=' like official charts.</summary>
        private static string CleanLyric(string s)
        {
            var chars = s.Where(c => c != '#' && c != '^' && c != '$' && c != '%' && c != '/' && c != '§').ToArray();
            return new string(chars).Trim();
        }

        private static void BuildPhrases(PVocals v, RawVocals raw, TempoMap tm)
        {
            var groups = new List<List<PVocalNote>>();
            if (raw.Phrases.Count > 0)
            {
                var markers = raw.Phrases.Select(r => (tm.ToUs(r.Start), tm.ToUs(r.End))).OrderBy(r => r.Item1).ToList();
                int mi = 0;
                List<PVocalNote> current = null;
                foreach (var note in v.Notes)
                {
                    while (mi < markers.Count && markers[mi].Item2 <= note.StartUs) { mi++; current = null; }
                    bool inside = mi < markers.Count && note.StartUs >= markers[mi].Item1;
                    if (!inside) { current = null; groups.Add(new List<PVocalNote> { note }); continue; }
                    if (current == null) { current = new List<PVocalNote>(); groups.Add(current); }
                    current.Add(note);
                }
            }
            else
            {
                List<PVocalNote> current = null;
                foreach (var note in v.Notes)
                {
                    if (current == null || note.StartUs - current[^1].EndUs >= PhraseBreakUs) { current = new List<PVocalNote>(); groups.Add(current); }
                    current.Add(note);
                }
            }

            var power = raw.StarPower.Select(r => (tm.ToUs(r.Start), tm.ToUs(r.End))).ToList();
            foreach (var g in groups)
            {
                long start = g[0].StartUs, end = g.Max(n => n.EndUs);
                bool isPower = power.Any(p => p.Item1 < end && p.Item2 > start);
                v.Phrases.Add((start, end, isPower));
            }
            // A phrase can't slide into the next one.
            foreach (var g in groups) g[^1].SlidesToNext = false;
        }

        private static void BuildPowerWindows(PVocals v)
        {
            int powerSeen = 0;
            for (int i = 0; i + 1 < v.Phrases.Count; i++)
            {
                if (v.Phrases[i].power) powerSeen++;
                if (powerSeen < 2) continue;
                long gapStart = v.Phrases[i].endUs, gapEnd = v.Phrases[i + 1].startUs;
                long gap = gapEnd - gapStart;
                if (gap < MinWindowUs) continue;
                v.PowerWindows.Add((Math.Max(gapStart, gapEnd - MaxWindowUs), gapEnd));
            }
        }

        /// <summary>
        /// Stage Tour stores hand-set vocal ratings in its song data (VocalsIntensityRadar.Process returns
        /// zeros, even for official charts). These linear fits to the 74 official vocal charts land within
        /// one point of the official rating for about three songs in four.
        /// </summary>
        private static void Rate(PVocals v)
        {
            var notes = v.Notes;
            if (notes.Count == 0) return;
            const double S = 1_000_000;
            double span = Math.Max(1, (notes[^1].EndUs - notes[0].StartUs) / S);
            double phraseTime = v.Phrases.Sum(p => (p.endUs - p.startUs) / S);
            if (phraseTime <= 0) phraseTime = span;
            int syllables = notes.Count(n => n.Lyric.Length > 0);

            var pitched = notes.Where(n => n.Pitch >= 36).Select(n => n.Pitch).ToList();
            double intervals = 0;
            int range = 0;
            if (pitched.Count > 2)
            {
                for (int i = 1; i < pitched.Count; i++) intervals += Math.Abs(pitched[i] - pitched[i - 1]);
                range = pitched.Max() - pitched.Min();
            }
            double intervalsPerSec = intervals / span;

            v.Density = Round(0.914 * intervalsPerSec - 0.944 * (syllables / phraseTime) + 6.315);
            v.Peak = Round(0.709 * PeakNotesPerSec(notes, 8) + 0.601 * intervalsPerSec + 1.824);
            v.PitchRating = Round(0.101 * range + 0.422 * PeakNotesPerSec(notes, 4) + 2.738);
        }

        /// <summary>Most note starts inside any window of the given length, per second.</summary>
        private static double PeakNotesPerSec(List<PVocalNote> notes, int seconds)
        {
            long w = seconds * 1_000_000L;
            int best = 0;
            for (int i = 0, j = 0; i < notes.Count; i++)
            {
                while (notes[i].StartUs - notes[j].StartUs > w) j++;
                best = Math.Max(best, i - j + 1);
            }
            return (double)best / seconds;
        }

        // Official ratings use half steps.
        private static float Round(double x) => (float)(Math.Round(Math.Clamp(x, 1, 15) * 2) / 2);

        // Krumhansl-Kessler key profiles.
        private static readonly double[] Major = { 6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88 };
        private static readonly double[] Minor = { 6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17 };

        /// <summary>Guesses the song's key from sung pitches weighted by duration.</summary>
        private static int EstimateKey(List<PVocalNote> notes)
        {
            var hist = new double[12];
            foreach (var n in notes)
                if (n.Pitch >= 36) hist[n.Pitch % 12] += Math.Max(1, n.EndUs - n.StartUs);
            if (hist.All(h => h == 0)) return 0;

            int best = 0;
            double bestScore = double.NegativeInfinity;
            for (int tonic = 0; tonic < 12; tonic++)
            {
                double maj = Correlate(hist, Major, tonic), min = Correlate(hist, Minor, tonic);
                if (maj > bestScore) { bestScore = maj; best = tonic; }
                if (min > bestScore) { bestScore = min; best = 12 + tonic; }
            }
            return best;
        }

        private static double Correlate(double[] hist, double[] profile, int tonic)
        {
            double mh = hist.Average(), mp = profile.Average(), num = 0, dh = 0, dp = 0;
            for (int i = 0; i < 12; i++)
            {
                double h = hist[(i + tonic) % 12] - mh, p = profile[i] - mp;
                num += h * p; dh += h * h; dp += p * p;
            }
            return dh == 0 || dp == 0 ? 0 : num / Math.Sqrt(dh * dp);
        }
    }
}
