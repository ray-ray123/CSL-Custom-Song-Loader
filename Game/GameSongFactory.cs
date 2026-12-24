using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Common.Song;
using RebirthCommon.Parsing;
using RebirthCommon.Parsing.Drums;
using RebirthCommon.Parsing.GamePad;
using RebirthCommon.Parsing.Guitar;
using RebirthCommon.Parsing.Vocals;
using RebirthCommon.Song;
using StageTourCustomSongs.Charts;
using StageTourCustomSongs.Library;
using UnityEngine;

namespace StageTourCustomSongs.Game
{
    /// <summary>Creates the game-side objects (SongEntry, SongNode, Texture2D) for custom songs.</summary>
    internal static class GameSongFactory
    {
        // Units used by SongInfo.SongLength / ChartInfo.PreviewStart, measured from an official song.
        private static double _lengthUnitsPerSecond = 1000;
        private static double _previewUnitsPerSecond = 1000;
        private static bool _unitsMeasured;
        private static bool _officialEnabled = true;
        private static int _bpmCount = 1;

        // Smallest length each array has across all official songs. The game's UI indexes some of
        // these directly (e.g. [0]), so custom songs are padded to at least the same length.
        private static readonly Dictionary<string, int> MinLen = new();
        private static bool _allHaveCover, _allHaveGender;
        private static VocalGender _commonGender;

        // Fields where at least one official song stores null instead of an array. The UI tests
        // "array != null" and then reads [0], so an empty custom array must be null there too.
        private static readonly HashSet<string> NullSeen = new();

        private static void Track(string key, Il2CppArrayBase arr)
        {
            if (arr == null) NullSeen.Add(key);
            Track(key, arr?.Length ?? 0);
        }

        private static void Track(string key, int len) => MinLen[key] = MinLen.TryGetValue(key, out var m) ? Math.Min(m, len) : len;
        private static int Min(string key) => MinLen.TryGetValue(key, out var m) ? m : 0;

        public static void MeasureUnits(Il2CppSystem.Collections.Generic.List<SongEntry> officialSongs)
        {
            if (_unitsMeasured || officialSongs == null) return;
            int counted = 0, withCover = 0, withGender = 0;
            for (int i = 0; i < officialSongs.Count; i++)
            {
                var e = officialSongs[i];
                if (e == null) continue;
                try
                {
                    var info = e.Song;
                    var chart = e.Chart;
                    if (!_unitsMeasured)
                    {
                        double secs = info.SongLengthSeconds;
                        if (secs > 1 && info.SongLength > 0) _lengthUnitsPerSecond = info.SongLength / secs;
                        double pSecs = chart.PreviewStartSeconds;
                        if (pSecs > 0.5 && chart.PreviewStart > 0) _previewUnitsPerSecond = chart.PreviewStart / pSecs;
                        _officialEnabled = e.IsEnabled;
                        _unitsMeasured = true;
                        Plugin.Verbose($"Official song '{info.Name.Original}': length={info.SongLength} ({secs:0.0}s), preview={chart.PreviewStart} ({pSecs:0.0}s), enabled={e.IsEnabled}");
                    }

                    if (info.Genre != null && info.Genre.Length > 0)
                    {
                        var g = new string[info.Genre.Length];
                        for (int k = 0; k < g.Length; k++) g[k] = info.Genre[k] ?? "";
                        OfficialGenres.Add(g);
                    }
                    try
                    {
                        var vr = e.Difficulties.Vocals;
                        if (vr != null && vr.HasValue)
                        {
                            float rating = vr.Value.Rating;
                            _vocalsMin = Math.Min(_vocalsMin, rating); _vocalsMax = Math.Max(_vocalsMax, rating);
                        }
                    }
                    catch (Exception ex) { Plugin.Verbose("Vocals rating: " + ex.Message); }
                    Track("Artist", info.Artist);
                    Track("Genre", info.Genre);
                    Track("SubGenre", info.SubGenre);
                    Track("BPM", info.BPM);
                    Track("CoverArtist", info.CoverArtist);
                    Track("OriginalArtist", info.OriginalArtist);
                    Track("AlbumOrganizer", info.AlbumOrganizer);
                    Track("Author", chart.Author);
                    Track("LoadingPhrase", chart.LoadingPhrase);
                    Track("ChartHash", chart.ChartHash);
                    Track("AudioHash", chart.AudioHash);
                    var c = e.Credits;
                    if (c != null)
                    {
                        Track("C.AlbumCoverArtist", c.AlbumCoverArtist); Track("C.Arranger", c.Arranger);
                        Track("C.Composer", c.Composer); Track("C.CourtesyOf", c.CourtesyOf);
                        Track("C.Engineer", c.Engineer); Track("C.Masterer", c.Masterer);
                        Track("C.Mixer", c.Mixer); Track("C.Performer", c.Performer);
                        Track("C.Producer", c.Producer); Track("C.Publisher", c.Publisher);
                        Track("C.Writer", c.Writer); Track("C.Licenses", c.Licenses);
                        Track("C.Links", c.Links);
                    }
                    try { if (info.Cover != null && info.Cover.HasValue) withCover++; } catch { }
                    try
                    {
                        if (info.VocalGender != null && info.VocalGender.HasValue)
                        {
                            if (withGender == 0) _commonGender = info.VocalGender.Value;
                            withGender++;
                        }
                    }
                    catch { }
                    counted++;
                }
                catch (Exception ex) { Plugin.Verbose("MeasureUnits: " + ex.Message); }
            }
            _allHaveCover = counted > 0 && withCover == counted;
            _allHaveGender = counted > 0 && withGender == counted;
            _bpmCount = Math.Max(1, Min("BPM"));
            Plugin.L.LogInfo($"Time units: song length x{_lengthUnitsPerSecond:0}/s, preview x{_previewUnitsPerSecond:0}/s");
            Plugin.L.LogInfo($"Official song fields ({counted} songs, minimum lengths): " +
                             string.Join(", ", MinLen.Select(kv => $"{kv.Key}={kv.Value}")) +
                             $", cover set {withCover}/{counted}, vocal gender set {withGender}/{counted}");
            if (_vocalsMin <= _vocalsMax) Plugin.L.LogInfo($"Official vocals ratings: {_vocalsMin:0.0} to {_vocalsMax:0.0}");
            Plugin.L.LogInfo("Official genres: " + GenreSummary());
            Plugin.L.LogInfo("Fields that are null on some official songs: " + string.Join(", ", NullSeen));
        }

        // The game only sorts genre combinations that exist in its own library (SortByGenre crashes
        // otherwise), so custom songs reuse the Genre array of an official song.
        private static readonly List<string[]> OfficialGenres = new();

        private static string[] PickGenre(string wanted)
        {
            if (OfficialGenres.Count == 0) return new[] { wanted };
            string w = (wanted ?? "").Trim();
            bool Eq(string a) => string.Equals(a?.Trim(), w, StringComparison.OrdinalIgnoreCase);
            // Prefer a song whose most specific (last) genre matches, then any position.
            var match = OfficialGenres.FirstOrDefault(g => Eq(g[^1]))
                        ?? OfficialGenres.FirstOrDefault(g => g.Any(Eq))
                        ?? OfficialGenres.FirstOrDefault(g => g.Any(x => x.Contains(w, StringComparison.OrdinalIgnoreCase) && w.Length >= 3));
            if (match != null) return match;
            // Fall back to the most common combination.
            return OfficialGenres.GroupBy(g => string.Join("\u0001", g)).OrderByDescending(x => x.Count()).First().First();
        }

        public static string GenreSummary() =>
            string.Join(", ", OfficialGenres.Select(g => "[" + string.Join(" / ", g) + "]").Distinct().Take(40));

        private static Il2CppStringArray Padded(string key, string filler, params string[] values)
        {
            var list = values.Where(v => !string.IsNullOrEmpty(v)).ToList();
            while (list.Count < Min(key)) list.Add(filler ?? "");
            if (list.Count == 0 && NullSeen.Contains(key)) return null;
            return Strings(list.ToArray());
        }

        private static Il2CppReferenceArray<StringGroup> PaddedGroups(string key, string filler, params string[] values)
        {
            var list = values.Where(v => !string.IsNullOrEmpty(v)).ToList();
            while (list.Count < Min(key)) list.Add(filler ?? "");
            if (list.Count == 0 && NullSeen.Contains(key)) return null;
            return StringGroups(list.ToArray());
        }

        private static Il2CppStructArray<byte> PaddedBytes(string key, byte[] data)
        {
            var b = data ?? Array.Empty<byte>();
            if (b.Length < Min(key)) Array.Resize(ref b, Min(key));
            return new Il2CppStructArray<byte>(b);
        }

        public static SongEntry CreateEntry(CustomSong s, ProcessedChart chartForRatings)
        {
            var info = SongInfo.DEFAULT;
            info.Name = Group(s.Title);
            info.Artist = PaddedGroups("Artist", s.Artist, s.Artist);
            info.Album = Group(s.Album);
            var genre = PickGenre(s.Genre);
            info.Genre = Strings(genre);
            Plugin.Verbose($"[{s.Title}] genre '{s.Genre}' -> [{string.Join(" / ", genre)}]");
            info.SubGenre = Padded("SubGenre", s.Genre);
            info.Year = s.Year;
            // SortByYear does yearText.Substring(0, yearText.Length - 1) + "0s"; an empty string crashes it,
            // null makes the game fall back to Year.ToString().
            info._yearAsString = s.Year > 0 ? s.Year.ToString() : null;
            info.AlbumTrack = s.AlbumTrack;
            info.SongLength = (long)(s.LengthMs / 1000.0 * _lengthUnitsPerSecond);
            var bpm = new Il2CppStructArray<float>(Math.Max(1, _bpmCount));
            for (int i = 0; i < bpm.Length; i++) bpm[i] = (float)Math.Round(s.Bpm);
            info.BPM = bpm;
            info.CoverArtist = PaddedGroups("CoverArtist", s.Artist);
            info.OriginalArtist = PaddedGroups("OriginalArtist", s.Artist);
            info.AlbumOrganizer = Padded("AlbumOrganizer", s.Album);
            info.Source = SourceManifest.Base;
            if (_allHaveCover) info.Cover = Il2CppUtil.Nullable(false);
            if (_allHaveGender) info.VocalGender = Il2CppUtil.Nullable(_commonGender);

            var chartInfo = ChartInfo.DEFAULT;
            chartInfo.Author = Padded("Author", "Unknown charter", s.Charter);
            chartInfo.PreviewStart = (uint)(s.PreviewStartMs / 1000.0 * _previewUnitsPerSecond);
            chartInfo.LoadingPhrase = Padded("LoadingPhrase", "Custom song", s.LoadingPhrase);
            chartInfo.FileSize = s.ChartFileSize;
            chartInfo.ChartHash = PaddedBytes("ChartHash", s.ChartHash);
            chartInfo.AudioHash = PaddedBytes("AudioHash", s.AudioHash);

            var difficulty = BuildDifficulty(s, chartForRatings);
            var settings = SettingsInfo.DEFAULT;
            var credits = EmptyCredits();
            if (!string.IsNullOrEmpty(s.Charter)) credits.Arranger = Padded("C.Arranger", "", s.Charter);

            var entry = new SongEntry(s.Id, info, chartInfo, difficulty, settings, credits);
            entry._IsEnabled_k__BackingField = _officialEnabled;
            return entry;
        }

        private static CreditsInfo EmptyCredits()
        {
            var c = new CreditsInfo();
            c.AlbumCoverArtist = Padded("C.AlbumCoverArtist", ""); c.Arranger = Padded("C.Arranger", "");
            c.Composer = Padded("C.Composer", ""); c.CourtesyOf = Padded("C.CourtesyOf", "");
            c.Engineer = Padded("C.Engineer", ""); c.Masterer = Padded("C.Masterer", "");
            c.Mixer = Padded("C.Mixer", ""); c.Performer = Padded("C.Performer", "");
            c.Producer = Padded("C.Producer", ""); c.Publisher = Padded("C.Publisher", "");
            c.Writer = Padded("C.Writer", ""); c.Licenses = Padded("C.Licenses", ""); c.Links = Padded("C.Links", "");
            return c;
        }

        /// <summary>
        /// StringGroup with non-empty sort/search keys. SortByTitle reads the first character of the
        /// sort key, so titles made only of symbols or non-Latin text (whose key ends up empty) would crash it.
        /// </summary>
        private static StringGroup Group(string text)
        {
            var g = new StringGroup(text ?? "");
            try
            {
                string fallback = string.IsNullOrWhiteSpace(text) ? "#" : text.Trim();
                if (string.IsNullOrEmpty(g.SortStr)) g._SortStr_k__BackingField = fallback.ToLowerInvariant();
                if (string.IsNullOrEmpty(g.SearchStr)) g._SearchStr_k__BackingField = fallback.ToLowerInvariant();
            }
            catch (Exception e) { Plugin.Verbose($"StringGroup fix for '{text}': {e.Message}"); }
            return g;
        }

        private static Il2CppStringArray Strings(params string[] values)
        {
            var arr = new Il2CppStringArray(values.Length);
            for (int i = 0; i < values.Length; i++) arr[i] = values[i];
            return arr;
        }

        private static Il2CppReferenceArray<StringGroup> StringGroups(params string[] values)
        {
            var boxes = values.Select(v => (Il2CppObjectBase)Group(v)).ToList();
            IntPtr arr = Il2CppUtil.ValueArray(Il2CppUtil.ClassOf<StringGroup>(), boxes);
            return new Il2CppReferenceArray<StringGroup>(arr);
        }

        // ------------------------------------------------------------------ difficulty ratings

        private static DifficultyInfo BuildDifficulty(CustomSong s, ProcessedChart p)
        {
            var di = DifficultyInfo.DEFAULT;
            if (p == null) return di;

            if (p.Vocals != null) di.Vocals = Il2CppUtil.Nullable(VocalsRadar(p.Vocals));

            Chart chart = null;
            try
            {
                chart = GameChartBuilder.Build(p);
                var ratings = new List<float>();

                if (p.Guitar != null) { di.LeadGuitar = GuitarRadar(chart.FiveFretGuitar, ratings); }
                if (p.Rhythm != null) { di.RhythmGuitar = GuitarRadar(chart.FiveFretRhythm, ratings); }
                if (p.Drums != null)
                {
                    try
                    {
                        di.Drums = DrumRadar(chart.FourLaneDrums, chart.BeatMap.Measure, ratings);
                        if (!p.Drums.Legacy) di.ProDrums = DrumRadar(chart.FourLaneDrums, chart.BeatMap.Measure, null);
                    }
                    catch (Exception e)
                    {
                        // The game's own drum maths fails on some charts; the drum part still has to show as playable.
                        Plugin.Verbose($"[{s.Title}] drum rating failed: {e.Message}");
                        di.Drums = FlatDrumRadar(ratings.Count > 0 ? ratings.Average() : 3);
                        if (!p.Drums.Legacy) di.ProDrums = FlatDrumRadar(ratings.Count > 0 ? ratings.Average() : 3);
                    }
                }
                if (p.FourPad != null)
                {
                    float r = ratings.Count > 0 ? ratings.Average() : 3;
                    di.FourLanePad = PadRadar(r);
                    di.FiveLanePad = PadRadar(r);
                }
                if (ratings.Count == 0 && p.Vocals != null) ratings.Add(VocalsRadar(p.Vocals).Rating);
                if (ratings.Count > 0) di.Band = ratings.Average();
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning($"[{s.Title}] could not compute difficulty ratings: {e.Message}");
            }
            finally
            {
                try { chart?.Dispose(); } catch { }
            }
            return di;
        }

        private static float _vocalsMin = float.MaxValue, _vocalsMax = float.MinValue;

        /// <summary>The game ships no vocals rating maths, so notes per second is mapped onto the official songs' rating range.</summary>
        private static VocalsIntensityRadar VocalsRadar(PVocals v)
        {
            float lo = _vocalsMin, hi = _vocalsMax;
            if (lo > hi) { lo = 1; hi = 6; }
            var notes = v.Notes.Where(n => n.Pitch != VocalsProcessor.Clap).ToList();
            double singing = v.Phrases.Where(p => p.Type != PVocalPhraseType.Percussion).Sum(p => p.EndUs - p.StartUs) / 1e6;
            double density = notes.Count / Math.Max(1, singing);
            var pitched = notes.Where(n => n.Pitch >= 36).ToList();
            double range = pitched.Count > 0 ? pitched.Max(n => n.Pitch) - pitched.Min(n => n.Pitch) : 0;
            double score = Math.Clamp((density - 1) / 4, 0, 1) * 0.6 + Math.Clamp(range / 28, 0, 1) * 0.4;
            return new VocalsIntensityRadar { Rating = (float)(lo + (hi - lo) * score) };
        }

        private static RadarGroup<GuitarIntensityRadar> GuitarRadar(FiveFretTrack track, List<float> ratings)
        {
            var g = new RadarGroup<GuitarIntensityRadar>();
            var e = GuitarIntensityRadar.Process(track.Expert);
            g.Expert = Il2CppUtil.Nullable(e);
            g.Hard = Il2CppUtil.Nullable(GuitarIntensityRadar.Process(track.Hard));
            g.Medium = Il2CppUtil.Nullable(GuitarIntensityRadar.Process(track.Medium));
            g.Easy = Il2CppUtil.Nullable(GuitarIntensityRadar.Process(track.Easy));
            ratings?.Add(e.Rating);
            return g;
        }

        private static RadarGroup<DrumsIntensityRadar> DrumRadar(FourLaneDrumTrack track, RebirthCommon.Lists.NativeList<Microseconds> measures, List<float> ratings)
        {
            var g = new RadarGroup<DrumsIntensityRadar>();
            var e = DrumsIntensityRadar.Process(track.Expert, measures);
            g.Expert = Il2CppUtil.Nullable(e);
            g.Hard = Il2CppUtil.Nullable(DrumsIntensityRadar.Process(track.Hard, measures));
            g.Medium = Il2CppUtil.Nullable(DrumsIntensityRadar.Process(track.Medium, measures));
            g.Easy = Il2CppUtil.Nullable(DrumsIntensityRadar.Process(track.Easy, measures));
            ratings?.Add(e.Rating);
            return g;
        }

        private static RadarGroup<DrumsIntensityRadar> FlatDrumRadar(float rating) => new()
        {
            Expert = Il2CppUtil.Nullable(new DrumsIntensityRadar { Rating = rating }),
            Hard = Il2CppUtil.Nullable(new DrumsIntensityRadar { Rating = rating * 0.75f }),
            Medium = Il2CppUtil.Nullable(new DrumsIntensityRadar { Rating = rating * 0.5f }),
            Easy = Il2CppUtil.Nullable(new DrumsIntensityRadar { Rating = rating * 0.25f }),
        };

        private static RadarGroup<PadIntensityRadar> PadRadar(float rating)
        {
            var g = new RadarGroup<PadIntensityRadar>();
            g.Expert = Il2CppUtil.Nullable(new PadIntensityRadar { Rating = rating });
            g.Hard = Il2CppUtil.Nullable(new PadIntensityRadar { Rating = rating * 0.75f });
            g.Medium = Il2CppUtil.Nullable(new PadIntensityRadar { Rating = rating * 0.5f });
            g.Easy = Il2CppUtil.Nullable(new PadIntensityRadar { Rating = rating * 0.25f });
            return g;
        }

        // ------------------------------------------------------------------ song node / album art

        public static SongNode CreateNode(CustomSong s)
        {
            var node = new SongNode(IL2CPP.il2cpp_object_new(Il2CppUtil.ClassOf<SongNode>()));
            node._Id_k__BackingField = s.Id;
            try { Il2CppSystem.GC.SuppressFinalize(node); } catch { }
            return node;
        }

        // Unity 6 icall: bool LoadImage_Injected(IntPtr tex, ManagedSpanWrapper* data, bool markNonReadable).
        // Called directly because the interop's LoadImage wrapper needs Il2CppSystem.ReadOnlySpan, which fails at runtime.
        [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private delegate bool LoadImageInjected(IntPtr tex, IntPtr span, bool markNonReadable);
        private static LoadImageInjected _loadImage;

        private struct SpanWrapper { public IntPtr Begin; public int Length; }

        public static unsafe Texture2D LoadAlbumArt(byte[] bytes)
        {
            _loadImage ??= IL2CPP.ResolveICall<LoadImageInjected>("UnityEngine.ImageConversion::LoadImage_Injected");
            var tex = new Texture2D(2, 2);
            bool ok;
            fixed (byte* p = bytes)
            {
                var span = new SpanWrapper { Begin = (IntPtr)p, Length = bytes.Length };
                ok = _loadImage(tex.m_CachedPtr, (IntPtr)(&span), true);
            }
            if (!ok)
            {
                UnityEngine.Object.Destroy(tex);
                return null;
            }
            tex.name = "CustomSongArt";
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return tex;
        }
    }
}
