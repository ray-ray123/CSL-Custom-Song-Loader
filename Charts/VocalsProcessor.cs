using System;
using System.Collections.Generic;
using System.Linq;

namespace StageTourCustomSongs.Charts
{
    public sealed class PVocalNote
    {
        public long StartUs, EndUs;
        public byte Pitch;      // 0 = spoken, 1 = clap, 36..84 = sung
        public bool Slide;      // continues from the previous note ("+" lyric)
        public string Lyric = "";
    }

    public enum PVocalPhraseType { Vocal = 0, PoweredVocal = 1, Percussion = 2 }

    public sealed class PVocalPhrase
    {
        public long StartUs, EndUs;
        public PVocalPhraseType Type;
        public readonly List<PVocalNote> Notes = new();
    }

    public sealed class PVocals
    {
        public readonly List<PVocalPhrase> Phrases = new();
        public readonly List<(long, long)> Powers = new();
        public readonly List<(long, long)> PowerWindows = new();
        public IEnumerable<PVocalNote> Notes => Phrases.SelectMany(p => p.Notes);
    }

    /// <summary>
    /// Turns a PART VOCALS track into phrases the game's scoring accepts. It walks notes and phrases in
    /// step, so every phrase must hold at least one note and every note must sit inside its phrase.
    /// </summary>
    internal static class VocalsProcessor
    {
        public const byte Spoken = 0, Clap = 1;
        private const long MinNoteUs = 10_000, NoteGapUs = 1_000, SlideGapUs = 5_000;
        private const long StrayPhraseBreakUs = 1_000_000, MaxClapUs = 60_000, MinPowerWindowUs = 2_000_000;

        public static PVocals Process(RawVocals raw, TempoMap tm, long resolution)
        {
            if (raw == null || raw.Notes.Count == 0) return null;

            var notes = BuildNotes(raw, tm, resolution);
            if (notes.Count == 0) return null; // clap-only charts are not singable
            var claps = raw.Percussion.Distinct().OrderBy(t => t).Select(t => tm.ToUs(t)).ToList();

            var phrases = MergePhrases(raw, tm);
            Assign(notes, claps, phrases);
            phrases.RemoveAll(p => p.Notes.Count == 0);
            FixOverlaps(phrases);

            var result = new PVocals();
            result.Phrases.AddRange(phrases);

            foreach (var r in raw.StarPower.OrderBy(r => r.Start))
            {
                long s = tm.ToUs(r.Start), e = tm.ToUs(r.End);
                bool any = false;
                foreach (var p in phrases)
                {
                    if (p.Type == PVocalPhraseType.Percussion || p.StartUs >= e || p.EndUs <= s) continue;
                    // The phrase belongs to the overdrive marker that covers most of it.
                    if (Math.Min(e, p.EndUs) - Math.Max(s, p.StartUs) < (p.EndUs - p.StartUs) / 2) continue;
                    p.Type = PVocalPhraseType.PoweredVocal;
                    any = true;
                }
                if (any && (result.Powers.Count == 0 || result.Powers[^1].Item2 <= s)) result.Powers.Add((s, e));
            }

            var all = result.Notes.ToList();
            for (int i = 1; i < all.Count; i++)
                if (all[i].StartUs - all[i - 1].EndUs >= MinPowerWindowUs)
                    result.PowerWindows.Add((all[i - 1].EndUs, all[i].StartUs));
            return result;
        }

        private static List<PVocalNote> BuildNotes(RawVocals raw, TempoMap tm, long resolution)
        {
            var lyrics = raw.Lyrics.OrderBy(l => l.tick).ToList();
            long tolerance = Math.Max(1, resolution / 32);
            var result = new List<PVocalNote>();
            int li = 0;
            long lastStart = long.MinValue;
            foreach (var n in raw.Notes.OrderBy(n => n.Start).ThenByDescending(n => n.End))
            {
                if (n.Start == lastStart) continue; // two pitches at once: keep one
                lastStart = n.Start;

                while (li < lyrics.Count && lyrics[li].tick < n.Start - tolerance) li++;
                string text = "";
                if (li < lyrics.Count && lyrics[li].tick <= n.Start + tolerance) text = lyrics[li++].text;

                bool spoken = text.IndexOfAny(SpokenMarks) >= 0;
                string clean = CleanLyric(text);
                result.Add(new PVocalNote
                {
                    StartUs = tm.ToUs(n.Start),
                    EndUs = tm.ToUs(n.End),
                    Pitch = spoken ? Spoken : (byte)Math.Clamp(n.Pitch, 36, 84),
                    Slide = clean == "+",
                    Lyric = clean,
                });
            }

            // No overlaps, nothing zero-length.
            for (int i = 0; i < result.Count; i++)
            {
                var n = result[i];
                n.EndUs = Math.Max(n.EndUs, n.StartUs + MinNoteUs);
                if (i + 1 < result.Count)
                {
                    var next = result[i + 1];
                    if (next.StartUs < n.StartUs + MinNoteUs + SlideGapUs) next.StartUs = n.StartUs + MinNoteUs + SlideGapUs;
                    n.EndUs = Math.Min(n.EndUs, next.StartUs - (next.Slide ? SlideGapUs : NoteGapUs));
                }
            }
            return result;
        }

        private static readonly char[] SpokenMarks = { '#', '^', '*' };

        internal static string CleanLyric(string s)
        {
            s = SongIni.StripTags(s ?? "");
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c is '#' or '^' or '*' or '$' or '%' or '/' or '"' || c < ' ') continue;
                sb.Append(c == '_' ? ' ' : c); // the game would draw '_' as an apostrophe
            }
            s = sb.ToString().Trim();
            // "word+" is an old way to write a slide marker on the word itself.
            if (s.Length > 1 && s[^1] == '+') s = s.TrimEnd('+').TrimEnd();
            return s.Length == 0 && sb.Length > 0 ? "" : s;
        }

        private static List<PVocalPhrase> MergePhrases(RawVocals raw, TempoMap tm)
        {
            var result = new List<PVocalPhrase>();
            foreach (var r in raw.Phrases.OrderBy(r => r.Start).ThenByDescending(r => r.End))
            {
                long s = tm.ToUs(r.Start), e = tm.ToUs(r.End);
                if (result.Count > 0 && s < result[^1].EndUs) s = result[^1].EndUs; // both versus markers on one phrase
                if (e - s < MinNoteUs) continue;
                result.Add(new PVocalPhrase { StartUs = s, EndUs = e });
            }
            return result;
        }

        private static void Assign(List<PVocalNote> notes, List<long> claps, List<PVocalPhrase> phrases)
        {
            var stray = new List<PVocalPhrase>();
            int pi = 0;
            PVocalNote prev = null;
            PVocalPhrase prevPhrase = null;
            foreach (var n in notes)
            {
                while (pi < phrases.Count && phrases[pi].EndUs <= n.StartUs) pi++;
                PVocalPhrase target;
                // Charted a hair before its phrase: snap it in.
                if (pi < phrases.Count && phrases[pi].StartUs > n.StartUs &&
                    n.EndUs - phrases[pi].StartUs >= Math.Max(MinNoteUs, (n.EndUs - n.StartUs) / 2)) n.StartUs = phrases[pi].StartUs;
                if (pi < phrases.Count && phrases[pi].StartUs <= n.StartUs) target = phrases[pi];
                else
                {
                    long limit = pi < phrases.Count ? phrases[pi].StartUs : long.MaxValue;
                    // A slide, or a note right after its phrase, still belongs to that phrase.
                    bool near = prev != null && n.StartUs - prev.EndUs < StrayPhraseBreakUs;
                    if (prevPhrase != null && near && (n.Slide || stray.Contains(prevPhrase))) target = prevPhrase;
                    else stray.Add(target = new PVocalPhrase { StartUs = n.StartUs, EndUs = Math.Min(n.EndUs, limit) });
                    target.EndUs = Math.Max(target.EndUs, Math.Min(n.EndUs, limit));
                }
                target.Notes.Add(n);
                prev = n; prevPhrase = target;
            }
            phrases.AddRange(stray);
            phrases.Sort((a, b) => a.StartUs.CompareTo(b.StartUs));

            // Claps only count in phrases without singing.
            foreach (var p in phrases)
            {
                if (p.Notes.Count > 0) continue;
                var inside = claps.Where(c => c >= p.StartUs && c < p.EndUs - NoteGapUs).ToList();
                if (inside.Count == 0) continue;
                p.Type = PVocalPhraseType.Percussion;
                for (int i = 0; i < inside.Count; i++)
                {
                    long end = Math.Min(inside[i] + MaxClapUs, (i + 1 < inside.Count ? inside[i + 1] : p.EndUs) - NoteGapUs);
                    if (end <= inside[i]) continue;
                    p.Notes.Add(new PVocalNote { StartUs = inside[i], EndUs = end, Pitch = Clap });
                }
            }
        }

        private static void FixOverlaps(List<PVocalPhrase> phrases)
        {
            for (int i = 0; i < phrases.Count; i++)
            {
                var p = phrases[i];
                long nextStart = i + 1 < phrases.Count ? phrases[i + 1].StartUs : long.MaxValue;
                p.EndUs = Math.Min(Math.Max(p.EndUs, p.Notes[^1].EndUs), nextStart);
                p.Notes[^1].EndUs = Math.Max(p.Notes[^1].StartUs + 1, Math.Min(p.Notes[^1].EndUs, p.EndUs));
                p.Notes[0].Slide = false; // nothing in this phrase to slide from
                for (int k = 1; k < p.Notes.Count; k++)
                    if (p.Notes[k].Slide && (p.Notes[k].Pitch < 36 || p.Notes[k - 1].Pitch < 36)) p.Notes[k].Slide = false;
            }
        }
    }
}
