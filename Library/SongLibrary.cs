using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthClient.Common;
using RebirthClient.Common.Song;
using RebirthClient.Menu.MusicLibrary;
using RebirthCommon.Song;
using StageTourCustomSongs.Charts;
using StageTourCustomSongs.Game;
using UnityEngine;

namespace StageTourCustomSongs.Library
{
    /// <summary>Holds all loaded custom songs, puts them in the game's song list and rescans on request.</summary>
    internal static class SongLibrary
    {
        private static readonly ConcurrentDictionary<string, CustomSong> Songs = new();
        /// <summary>Songs taken off the list since startup. A menu or the song being played can still ask for them.</summary>
        private static readonly ConcurrentDictionary<string, CustomSong> Retired = new();
        private static readonly ConcurrentDictionary<string, SongEntry> Entries = new();
        private static readonly ConcurrentDictionary<string, SongNode> Nodes = new();
        private static readonly ConcurrentDictionary<string, Texture2D> Art = new();
        private static readonly HashSet<string> ArtFailed = new();
        private static bool _injected;

        // The game's own data from startup, needed to build a new song list later.
        private static Il2CppSystem.Collections.Generic.List<SongEntry> _hidden;
        private static Il2CppSystem.Collections.Generic.SortedDictionary<string, Il2CppSystem.Collections.Generic.List<string>> _genres;

        public static int Count => Songs.Count;
        public static bool IsCustom(string id) => Get(id) != null;
        public static CustomSong Get(string id) => id != null && (Songs.TryGetValue(id, out var s) || Retired.TryGetValue(id, out s)) ? s : null;

        // ------------------------------------------------------------------ startup

        /// <summary>Called from SongContainer.LoadManifest (song cache build, background thread).</summary>
        public static void InjectInto(
            Il2CppSystem.Collections.Generic.List<SongEntry> songs,
            Il2CppSystem.Collections.Generic.List<SongEntry> hiddenSongs,
            Il2CppSystem.Collections.Generic.SortedDictionary<string, Il2CppSystem.Collections.Generic.List<string>> genres)
        {
            if (_injected) return;
            _injected = true;
            _hidden = hiddenSongs;
            _genres = genres;

            var sw = Stopwatch.StartNew();
            GameSongFactory.MeasureUnits(songs);
            var scan = Scan(null);
            int added = 0;
            foreach (var (song, entry) in CreateEntries(scan, null))
            {
                Songs[song.Id] = song;
                Entries[song.Id] = entry;
                songs.Add(entry);
                AddGenres(entry);
                added++;
            }
            Plugin.L.LogInfo($"Added {added} custom song(s) in {sw.ElapsedMilliseconds} ms");
        }

        private static void AddGenres(SongEntry entry)
        {
            try { SongContainer.TryAddGenres(entry.Song, _genres); }
            catch (Exception e) { Plugin.Verbose("TryAddGenres: " + e.Message); }
        }

        // ------------------------------------------------------------------ scanning (plain .NET work, any thread)

        private sealed class ScanResult
        {
            public readonly List<CustomSong> Unchanged = new();
            public readonly ConcurrentBag<(CustomSong song, ProcessedChart chart)> Parsed = new();
            public int Skipped;
        }

        private static ScanResult Scan(Action<string> report)
        {
            var result = new ScanResult();
            if (!Plugin.CustomSongsEnabled.Value)
            {
                Plugin.L.LogInfo("Custom songs are turned off (Settings > Songs, or CustomSongsEnabled in the config)");
                return result;
            }
            var sources = new List<(string source, string root)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var root in Plugin.SongFolders())
            {
                if (!Directory.Exists(root)) { Plugin.L.LogWarning($"Song folder not found, skipping: {root}"); continue; }
                report?.Invoke("Looking for songs in " + root);
                int before = sources.Count;
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root, "*", options).Prepend(root))
                        if (CustomSong.IsSongFolder(dir) && seen.Add(dir)) sources.Add((dir, root));
                    foreach (var file in Directory.EnumerateFiles(root, "*.sng", options))
                        if (CustomSong.IsSng(file) && seen.Add(file)) sources.Add((file, root));
                }
                catch (Exception e) { Plugin.L.LogError($"Error while scanning {root}: {e.Message}"); }
                Plugin.L.LogInfo($"Found {sources.Count - before} song(s) in {root}");
            }

            var loaded = new Dictionary<string, CustomSong>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in Songs.Values) loaded[s.Folder] = s;

            int done = 0, skipped = 0;
            void Skip(string source, string why)
            {
                Interlocked.Increment(ref skipped);
                Plugin.L.LogWarning($"Skipping '{source}': {why}");
            }
            Parallel.ForEach(sources, item =>
            {
                var (source, root) = item;
                try
                {
                    if (loaded.TryGetValue(source, out var old) && old.Signature == CustomSong.SignatureOf(source))
                    {
                        lock (result.Unchanged) result.Unchanged.Add(old);
                        return;
                    }
                    var song = CustomSong.Load(source, root);
                    var chart = song.LoadChart();
                    song.ApplyChart(chart);
                    if (song.Audio.Count == 0) Skip(source, "no audio files (song.ogg, guitar.ogg, ...) found.");
                    else if (!song.HasInstrument) Skip(source, "it has no five-fret guitar, bass, rhythm, drums or vocals chart.");
                    else result.Parsed.Add((song, chart));
                }
                catch (Exception e) { Skip(source, e.Message); }
                finally
                {
                    int n = Interlocked.Increment(ref done);
                    if (n % 25 == 0) report?.Invoke($"Reading songs: {n} of {sources.Count}");
                }
            });
            result.Skipped = skipped;
            return result;
        }

        /// <summary>Creates the game objects for newly read songs. Needs a thread the game's runtime knows about.</summary>
        private static List<(CustomSong song, SongEntry entry)> CreateEntries(ScanResult scan, Action<string> report)
        {
            var created = new List<(CustomSong, SongEntry)>();
            var ids = new SongIds(scan.Unchanged, Plugin.AllowDuplicateSongs.Value);
            int done = 0, total = scan.Parsed.Count;
            foreach (var (song, chart) in scan.Parsed.OrderBy(p => p.song.Artist).ThenBy(p => p.song.Title).ThenBy(p => p.song.Folder))
            {
                if (++done % 25 == 0) report?.Invoke($"Adding songs: {done} of {total}");
                if (!ids.Accept(song))
                {
                    Plugin.L.LogWarning($"Skipping '{song.Folder}': another song folder has a song at the same path (AllowDuplicateSongs is off).");
                    continue;
                }
                try
                {
                    created.Add((song, GameSongFactory.CreateEntry(song, Plugin.ComputeRatings.Value ? chart : null)));
                    Plugin.Verbose($"Added '{song.Artist} - {song.Title}' ({song.Id}) instruments: " +
                                   $"{(song.HasGuitar ? "guitar " : "")}{(song.HasRhythm ? (song.RhythmIsBass ? "bass " : "rhythm ") : "")}{(song.HasDrums ? (song.ProDrums ? "pro-drums " : "drums ") : "")}{(song.HasVocals ? "vocals " : "")}{(song.HasPads ? "pads" : "")}");
                }
                catch (Exception e)
                {
                    Plugin.L.LogError($"Failed to add '{song.Folder}': {e}");
                }
            }
            return created;
        }

        // ------------------------------------------------------------------ rescan from the settings menu

        public static bool Scanning { get; private set; }
        /// <summary>Progress or result of the last scan, for the settings page.</summary>
        public static volatile string Status = "";

        /// <summary>Reads the song folders again without restarting. Call on the main thread.</summary>
        public static void StartRescan()
        {
            if (Scanning) return;
            if (_genres == null || GlobalVariables.Songs?.Cache == null)
            {
                Status = "The song list is still loading. Try again in a moment.";
                return;
            }
            Scanning = true;
            Status = "Looking for songs...";
            new Thread(RescanThread) { IsBackground = true, Name = "Custom song scan" }.Start();
        }

        private static void RescanThread()
        {
            IntPtr thread = IntPtr.Zero;
            try
            {
                var sw = Stopwatch.StartNew();
                var scan = Scan(s => Status = s);
                thread = IL2CPP.il2cpp_thread_attach(IL2CPP.il2cpp_domain_get());
                var created = CreateEntries(scan, s => Status = s);
                Status = "Updating the song list...";
                MainThread.Post(() =>
                {
                    try { Swap(scan, created, sw); }
                    catch (Exception e)
                    {
                        Plugin.L.LogError("Rescan failed: " + e);
                        Status = "The scan failed. Restart the game to load your songs.";
                    }
                    finally { Scanning = false; }
                });
            }
            catch (Exception e)
            {
                Plugin.L.LogError("Rescan failed: " + e);
                Status = "The scan failed: " + e.Message;
                Scanning = false;
            }
            finally
            {
                if (thread != IntPtr.Zero) IL2CPP.il2cpp_thread_detach(thread);
            }
        }

        /// <summary>Builds a new sorted song list and hands it to the game (main thread, so no menu reads a half-built list).</summary>
        private static void Swap(ScanResult scan, List<(CustomSong song, SongEntry entry)> created, Stopwatch sw)
        {
            var manager = GlobalVariables.Songs;
            var old = manager.Cache;
            var keep = scan.Unchanged.Select(s => s.Id).ToHashSet();
            int removed = Songs.Keys.Count(id => !keep.Contains(id) && !created.Any(c => c.song.Id == id));
            int fresh = created.Count(c => !Songs.ContainsKey(c.song.Id)), updated = created.Count - fresh;

            if (removed + created.Count > 0)
            {
                var list = new List<SongEntry>();
                var current = old._songList;
                for (int i = 0; i < current.Length; i++)
                {
                    var e = current[i];
                    if (e != null && (!IsCustom(e.Id) || keep.Contains(e.Id))) list.Add(e);
                }
                foreach (var (_, entry) in created) { list.Add(entry); AddGenres(entry); }

                // Sorting files every song under its filters again; the genre ones would pile up.
                foreach (var e in list) e.GenreFilters?.Clear();
                manager._Cache_k__BackingField = SongContainer.SortEntries(new Il2CppReferenceArray<SongEntry>(list.ToArray()), _hidden, _genres);

                foreach (var id in Songs.Keys.Where(id => !keep.Contains(id)).ToList())
                {
                    if (Songs.TryRemove(id, out var gone)) Retired[id] = gone;
                    Entries.TryRemove(id, out _); Nodes.TryRemove(id, out _); Art.TryRemove(id, out _);
                    lock (ArtFailed) ArtFailed.Remove(id);
                }
                foreach (var (song, entry) in created) { Songs[song.Id] = song; Entries[song.Id] = entry; Retired.TryRemove(song.Id, out _); }

                // Filter buttons that already exist still point at the old list's filters.
                foreach (var b in Resources.FindObjectsOfTypeAll<FilterButton>())
                {
                    var group = b.Group;
                    if (group != null) b._Group_k__BackingField = manager.Cache.GetFilterGroup(group.FilterType);
                }
            }

            var parts = new List<string> { $"{Songs.Count:N0} custom songs" };
            if (fresh > 0) parts.Add($"{fresh:N0} new");
            if (updated > 0) parts.Add($"{updated:N0} updated");
            if (removed > 0) parts.Add($"{removed:N0} removed");
            if (fresh + updated + removed == 0) parts.Add("nothing changed");
            if (scan.Skipped > 0) parts.Add($"{scan.Skipped:N0} could not be loaded");
            Status = Plugin.CustomSongsEnabled.Value ? string.Join(", ", parts) : "Custom songs are turned off";
            Plugin.L.LogInfo($"Rescan finished in {sw.ElapsedMilliseconds} ms: {Status}");
        }

        // ------------------------------------------------------------------ album art

        /// <summary>Returns a stand-in SongNode for a custom song (album art holder).</summary>
        public static SongNode GetNode(string id)
        {
            var song = Get(id);
            if (song == null) return null;
            var node = Nodes.GetOrAdd(id, _ => GameSongFactory.CreateNode(song));

            // Album art can only be created on Unity's main thread.
            if (song.AlbumArtFile != null && Plugin.OnMainThread && !Art.ContainsKey(id))
            {
                lock (ArtFailed)
                {
                    if (!ArtFailed.Contains(id))
                    {
                        try
                        {
                            var tex = GameSongFactory.LoadAlbumArt(song.Files.Read(song.AlbumArtFile));
                            if (tex != null) { Art[id] = tex; node._AlbumArt_k__BackingField = tex; }
                            else ArtFailed.Add(id);
                        }
                        catch (Exception e)
                        {
                            ArtFailed.Add(id);
                            Plugin.L.LogWarning($"[{song.Title}] album art failed: {e.Message}");
                        }
                    }
                }
            }
            return node;
        }
    }
}
