using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using RebirthClient.Common.Song;
using RebirthCommon.Song;
using StageTourCustomSongs.Charts;
using StageTourCustomSongs.Game;
using UnityEngine;

namespace StageTourCustomSongs.Library
{
    /// <summary>Holds all loaded custom songs and injects them into the game's song list.</summary>
    internal static class SongLibrary
    {
        private static readonly ConcurrentDictionary<string, CustomSong> Songs = new();
        private static readonly ConcurrentDictionary<string, SongNode> Nodes = new();
        private static readonly ConcurrentDictionary<string, Texture2D> Art = new();
        private static readonly HashSet<string> ArtFailed = new();
        private static readonly List<SongEntry> KeepAlive = new();
        private static bool _injected;

        public static bool IsCustom(string id) => id != null && Songs.ContainsKey(id);

        public static CustomSong Get(string id) => id != null && Songs.TryGetValue(id, out var s) ? s : null;

        /// <summary>Called from SongContainer.LoadManifest (song cache build, background thread).</summary>
        public static void InjectInto(
            Il2CppSystem.Collections.Generic.List<SongEntry> songs,
            Il2CppSystem.Collections.Generic.SortedDictionary<string, Il2CppSystem.Collections.Generic.List<string>> genres)
        {
            if (_injected) return;
            _injected = true;

            var sw = Stopwatch.StartNew();
            GameSongFactory.MeasureUnits(songs);
            if (Plugin.DumpOfficialChart.Value) StageTourCustomSongs.Game.VocalDump.DumpAll(songs);

            var folders = new List<(string dir, string root)>();
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var root in Plugin.AllSongFolders)
            {
                if (!Directory.Exists(root)) { Plugin.L.LogInfo($"Song folder does not exist, skipping: {root}"); continue; }
                int before = folders.Count;
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root, "*", options).Prepend(root))
                        if (CustomSong.IsSongFolder(dir)) folders.Add((dir, root));
                }
                catch (Exception e) { Plugin.L.LogError($"Error while scanning {root}: {e.Message}"); }
                Plugin.L.LogInfo($"Found {folders.Count - before} song folder(s) in {root}");
            }

            // Parse everything in parallel (pure managed work).
            var parsed = new ConcurrentBag<(CustomSong song, ProcessedChart chart)>();
            Parallel.ForEach(folders, item =>
            {
                var (dir, root) = item;
                try
                {
                    var song = CustomSong.FromFolder(dir, root);
                    var chart = ChartProcessor.LoadFromFolder(dir, song.Ini, Plugin.GeneratePadCharts.Value);
                    song.ApplyChart(chart);
                    if (song.Audio.Count == 0)
                    {
                        Plugin.L.LogWarning($"Skipping '{dir}': no audio files (song.ogg, guitar.ogg, ...) found.");
                        return;
                    }
                    if (!song.HasGuitar && !song.HasRhythm && !song.HasDrums && !song.HasVocals)
                    {
                        Plugin.L.LogWarning($"Skipping '{dir}': no guitar, bass, rhythm, drums or vocals chart found.");
                        return;
                    }
                    parsed.Add((song, chart));
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning($"Skipping '{dir}': {e.Message}");
                }
            });

            // Create game objects sequentially on this (IL2CPP-attached) thread.
            int added = 0;
            foreach (var (song, chart) in parsed.OrderBy(p => p.song.Artist).ThenBy(p => p.song.Title))
            {
                if (Songs.ContainsKey(song.Id))
                {
                    Plugin.L.LogWarning($"Skipping '{song.Folder}': a song at the same relative path was already loaded from another folder ({Songs[song.Id].Folder}).");
                    continue;
                }
                try
                {
                    var entry = GameSongFactory.CreateEntry(song, Plugin.ComputeRatings.Value ? chart : null);
                    Songs[song.Id] = song;
                    songs.Add(entry);
                    KeepAlive.Add(entry);
                    try { SongContainer.TryAddGenres(entry.Song, genres); } catch (Exception ge) { Plugin.Verbose("TryAddGenres: " + ge.Message); }
                    added++;
                    Plugin.Verbose($"Added '{song.Artist} - {song.Title}' ({song.Id}) instruments: " +
                                   $"{(song.HasGuitar ? "guitar " : "")}{(song.HasRhythm ? (song.RhythmIsBass ? "bass " : "rhythm ") : "")}{(song.HasDrums ? (song.ProDrums ? "pro-drums " : "drums ") : "")}{(song.HasPads ? "pads" : "")}");
                }
                catch (Exception e)
                {
                    Plugin.L.LogError($"Failed to add '{song.Folder}': {e}");
                }
            }
            Plugin.L.LogInfo($"Added {added} custom song(s) in {sw.ElapsedMilliseconds} ms");
        }

        /// <summary>Returns a stand-in SongNode for a custom song (album art holder).</summary>
        public static SongNode GetNode(string id)
        {
            var song = Get(id);
            if (song == null) return null;
            var node = Nodes.GetOrAdd(id, _ => GameSongFactory.CreateNode(song));

            // Album art can only be created on Unity's main thread.
            if (song.AlbumArtPath != null && Plugin.OnMainThread && !Art.ContainsKey(id))
            {
                lock (ArtFailed)
                {
                    if (!ArtFailed.Contains(id))
                    {
                        try
                        {
                            var tex = GameSongFactory.LoadAlbumArt(song.AlbumArtPath);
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
