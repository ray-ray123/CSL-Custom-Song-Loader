using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using StageTourCustomSongs.Charts;

namespace StageTourCustomSongs.Library
{
    /// <summary>Game stems, same order/values as RebirthCommon.Info.SongStem.</summary>
    public enum Stem { BackingTrack = 0, Guitar = 1, Bass = 2, Rhythm = 3, Keys = 4, Drums = 5, Vocals = 6, Crowd = 7, CountIn = 8 }

    /// <summary>Everything we know about one custom song folder (managed side only).</summary>
    public sealed class CustomSong
    {
        public string Id;
        /// <summary>Id from the path inside the song folder. Differs from Id only when another song folder has the same path.</summary>
        public string BaseId;
        /// <summary>Song folder or .sng file.</summary>
        public string Folder => Files.Source;
        public SongFiles Files;
        public SongIni Ini;
        public string ChartFile;
        /// <summary>Changes when the song's files change; lets a rescan skip songs that are already loaded.</summary>
        public string Signature;

        public string Title, Artist, Album, Genre, Charter, LoadingPhrase;
        public int Year, AlbumTrack;
        public long LengthMs, PreviewStartMs;
        public double Bpm;
        public byte[] ChartHash, AudioHash;
        public long ChartFileSize;
        public string AlbumArtFile;

        /// <summary>Stem -> one or more audio file names (several files get mixed down on first play).</summary>
        public readonly Dictionary<Stem, List<string>> Audio = new();

        public bool HasGuitar, HasRhythm, RhythmIsBass, HasDrums, ProDrums, HasPads, HasVocals;
        public bool HasInstrument => HasGuitar || HasRhythm || HasDrums || HasVocals;

        private static readonly string[] AudioExt = { ".ogg", ".mp3", ".wav", ".flac", ".opus" };

        public static bool IsSongFolder(string dir) =>
            File.Exists(Path.Combine(dir, "notes.mid")) || File.Exists(Path.Combine(dir, "notes.chart"));

        public static bool IsSng(string path) => path.EndsWith(".sng", StringComparison.OrdinalIgnoreCase);

        public static string SignatureOf(string source)
        {
            if (IsSng(source)) return Stamp(source);
            var sb = new StringBuilder(Directory.GetLastWriteTimeUtc(source).Ticks.ToString());
            foreach (var n in new[] { "song.ini", "notes.mid", "notes.chart" }) sb.Append('|').Append(Stamp(Path.Combine(source, n)));
            return sb.ToString();
        }

        private static string Stamp(string file)
        {
            var i = new FileInfo(file);
            return i.Exists ? i.Length + ":" + i.LastWriteTimeUtc.Ticks : "-";
        }

        public ProcessedChart LoadChart() =>
            ChartProcessor.Load(Files.Read(ChartFile), ChartFile.EndsWith(".mid", StringComparison.OrdinalIgnoreCase), Ini, Plugin.GeneratePadCharts.Value);

        /// <summary>Loads a song folder or .sng file.</summary>
        public static CustomSong Load(string source, string libraryRoot)
        {
            var s = new CustomSong { Signature = SignatureOf(source) };
            if (IsSng(source))
            {
                var sng = new SngFiles(source);
                s.Files = sng;
                s.Ini = new SongIni();
                foreach (var (key, value) in sng.Metadata) s.Ini.Set(key.Trim(), value);
            }
            else
            {
                s.Files = new FolderFiles(source);
                var ini = s.Files.Find("song.ini");
                s.Ini = ini != null ? SongIni.Parse(s.Files.Read(ini)) : new SongIni();
            }
            s.ChartFile = s.Files.Find("notes.mid") ?? s.Files.Find("notes.chart") ?? throw new FileNotFoundException("no notes.mid or notes.chart inside");

            var trimmed = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var folderName = IsSng(source) ? Path.GetFileNameWithoutExtension(trimmed) : Path.GetFileName(trimmed);
            s.Title = s.Ini.Str("name", "");
            if (string.IsNullOrWhiteSpace(s.Title)) s.Title = folderName;
            s.Artist = s.Ini.Str("artist", "");
            if (string.IsNullOrWhiteSpace(s.Artist)) s.Artist = "Unknown Artist";
            s.Album = s.Ini.Str("album", "");
            s.Genre = s.Ini.Str("genre", "Custom");
            s.Charter = s.Ini.Str("charter", s.Ini.Str("frets", ""));
            s.LoadingPhrase = s.Ini.Str("loading_phrase", "");
            var yearText = new string(s.Ini.Str("year", "").Where(char.IsDigit).Take(4).ToArray());
            s.Year = int.TryParse(yearText, out var y) ? y : 0;
            s.AlbumTrack = s.Ini.Int("album_track", s.Ini.Int("track", 0));
            s.PreviewStartMs = Math.Max(0, s.Ini.Long("preview_start_time", -1));

            var chartBytes = s.Files.Read(s.ChartFile);
            s.ChartFileSize = chartBytes.Length;
            s.ChartHash = SHA256.HashData(chartBytes);

            // Stable id: based on the folder path relative to the library root, so scores/favourites survive restarts.
            var rel = Path.GetRelativePath(libraryRoot, source).Replace('\\', '/').ToLowerInvariant();
            s.Id = s.BaseId = IdFor(rel);

            foreach (var f in s.Files.Names)
            {
                var ext = Path.GetExtension(f).ToLowerInvariant();
                var name = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                if (AudioExt.Contains(ext))
                {
                    var stem = StemFromName(name);
                    if (stem == null) continue;
                    if (!s.Audio.TryGetValue(stem.Value, out var list)) s.Audio[stem.Value] = list = new List<string>();
                    list.Add(f);
                }
                else if ((ext == ".png" || ext == ".jpg" || ext == ".jpeg") && (name == "album" || name == "cover" || name == "albumart"))
                {
                    s.AlbumArtFile ??= f;
                }
            }
            foreach (var l in s.Audio.Values) l.Sort(StringComparer.OrdinalIgnoreCase);

            var audioId = string.Join("|", s.Audio.OrderBy(k => k.Key).SelectMany(k => k.Value.Select(p => p + ":" + s.Files.Size(p))));
            s.AudioHash = SHA256.HashData(Encoding.UTF8.GetBytes(audioId));
            WholeSongToBacking(s.Audio);
            return s;
        }

        private static string IdFor(string path) =>
            "custom_" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(path))).Substring(0, 16).ToLowerInvariant();

        /// <summary>Gives a song its own id, for when another song folder has one at the same path inside it.</summary>
        public void UseOwnId() => Id = IdFor("duplicate|" + Folder.Replace('\\', '/').ToLowerInvariant());

        /// <summary>
        /// Many songs have the whole mix in a single guitar.ogg. The game mutes the player's stem on a missed note,
        /// which would silence everything, so a lone stem plays as the backing track, which is never muted.
        /// </summary>
        private static void WholeSongToBacking(Dictionary<Stem, List<string>> audio)
        {
            var stems = audio.Keys.Where(k => k != Stem.Crowd).ToList();
            if (stems.Count == 1 && audio.Remove(stems[0], out var files)) audio[Stem.BackingTrack] = files;
        }

        private static Stem? StemFromName(string n)
        {
            if (n == "song" || n == "backing" || n == "guitar_backing") return Stem.BackingTrack;
            if (n == "guitar" || n.StartsWith("guitar_")) return Stem.Guitar;
            if (n == "bass" || n.StartsWith("bass_")) return Stem.Bass;
            if (n == "rhythm" || n.StartsWith("rhythm_")) return Stem.Rhythm;
            if (n == "keys" || n.StartsWith("keys_")) return Stem.Keys;
            if (n == "drums" || n.StartsWith("drums_")) return Stem.Drums;
            if (n == "vocals" || n.StartsWith("vocals_")) return Stem.Vocals;
            if (n == "crowd") return Stem.Crowd;
            return null; // preview.ogg etc.
        }

        /// <summary>Fills in fields that come from the parsed chart (instruments, length, bpm).</summary>
        public void ApplyChart(ProcessedChart chart)
        {
            HasGuitar = chart.Guitar != null;
            HasRhythm = chart.Rhythm != null;
            RhythmIsBass = chart.RhythmIsBass;
            HasDrums = chart.Drums != null;
            ProDrums = chart.Drums != null && !chart.Drums.Legacy;
            HasVocals = chart.Vocals != null;
            HasPads = chart.FourPad != null;
            Bpm = chart.FirstBpm;
            long iniLen = Ini.Long("song_length", 0);
            LengthMs = iniLen > 0 ? iniLen : Math.Max(1000, chart.EndUs / 1000);
            if (PreviewStartMs <= 0) PreviewStartMs = Math.Max(0, LengthMs / 3);
        }
    }

    /// <summary>Decides what happens to songs that sit at the same path in two song folders.</summary>
    public sealed class SongIds
    {
        private readonly HashSet<string> _paths, _used;
        private readonly bool _allowDuplicates;

        /// <summary>Takes the songs that are already loaded. Drops extra versions from the list if they are no longer allowed.</summary>
        public SongIds(List<CustomSong> loaded, bool allowDuplicates)
        {
            _allowDuplicates = allowDuplicates;
            if (!allowDuplicates)
            {
                var kept = loaded.Where(s => s.Id == s.BaseId).Select(s => s.BaseId).ToHashSet();
                loaded.RemoveAll(s => s.Id != s.BaseId && !kept.Add(s.BaseId));
            }
            _paths = loaded.Select(s => s.BaseId).ToHashSet();
            _used = loaded.Select(s => s.Id).ToHashSet();
        }

        /// <summary>False if the song should be skipped. A second version of a song gets its own id.</summary>
        public bool Accept(CustomSong song)
        {
            if (!_paths.Add(song.BaseId))
            {
                if (!_allowDuplicates) return false;
                if (_used.Contains(song.Id)) song.UseOwnId();
            }
            return _used.Add(song.Id);
        }
    }
}
