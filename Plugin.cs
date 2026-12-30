using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace StageTourCustomSongs
{
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BasePlugin
    {
        public const string Guid = "community.stagetour.customsongs";
        public const string Name = "Stage Tour Custom Songs";
        public const string Version = "0.2.3";

        internal static ManualLogSource L;
        internal static int MainThreadId;

        internal static ConfigEntry<string> SongsFolder;
        internal static ConfigEntry<bool> BlockOnlineUpload;
        internal static ConfigEntry<bool> DisableStatSaving;
        internal static ConfigEntry<bool> GeneratePadCharts;
        internal static ConfigEntry<bool> ComputeRatings;
        internal static ConfigEntry<bool> VerboseLogging;
        internal static ConfigEntry<bool> DumpOfficialChart;

        internal static ConfigEntry<string> ExtraSongFolders;
        internal static ConfigEntry<bool> CustomSongsEnabled;
        internal static ConfigEntry<bool> AllowDuplicateSongs;
        internal static ConfigEntry<float> CacheLimitGB;
        internal static ConfigEntry<bool> LetterJumpEnabled;
        internal static string ResolvedSongsFolder;
        internal static string CacheFolder;

        internal static Plugin Instance;

        public override void Load()
        {
            Instance = this;
            L = Log;
            MainThreadId = Thread.CurrentThread.ManagedThreadId;

            SongsFolder = Config.Bind("General", "SongsFolder", "CustomSongs",
                "Folder scanned for custom songs. Relative paths are relative to the game folder (next to StageTour.exe). " +
                "Each song is a folder containing song.ini, notes.mid or notes.chart, and .ogg/.opus/.mp3/.wav/.flac stems, or a single .sng file.");
            ExtraSongFolders = Config.Bind("General", "ExtraSongFolders", "",
                "More folders to load songs from, separated by ; (for example an existing Clone Hero or YARG library: " +
                "C:\\Games\\Clone Hero\\Songs;D:\\Songs). Sub-folders are scanned too. Leave empty to only use SongsFolder. " +
                "You can also add and remove these in the game: Settings > Songs.");
            CustomSongsEnabled = Config.Bind("General", "CustomSongsEnabled", true,
                "Turn off to only show the game's own songs. You can also change this in the game: Settings > Songs.");
            AllowDuplicateSongs = Config.Bind("General", "AllowDuplicateSongs", true,
                "When two song folders hold a song at the same path inside them (for example Rock\\My Song in both), load both versions. " +
                "Turn off to only load one of them. You can also change this in the game: Settings > Songs.");
            CacheLimitGB = Config.Bind("Audio", "CacheLimitGB", 10f,
                "Opus songs, .sng songs and songs with several files per instrument are unpacked into BepInEx\\cache the first time they play. " +
                "The songs you have not played for longest are removed from there once it grows past this size.");
            LetterJumpEnabled = Config.Bind("Controls", "HoldYellowToJumpLetters", true,
                "In the song list, hold yellow and strum up or down to jump to the previous or next letter.");
            BlockOnlineUpload = Config.Bind("Safety", "BlockOnlineUpload", true,
                "Do not start the online performance/score upload when playing a custom song. Strongly recommended.");
            DisableStatSaving = Config.Bind("Safety", "DisableStatSaving", true,
                "Mark the band as 'stat saving disabled' while playing a custom song, so it is not recorded in your profile stats.");
            GeneratePadCharts = Config.Bind("Charts", "GeneratePadCharts", true,
                "Generate 4-lane and 5-lane pad charts from the guitar part (or bass if there is no guitar).");
            ComputeRatings = Config.Bind("Charts", "ComputeDifficultyRatings", true,
                "Build every chart once at startup to compute the game's difficulty ratings. Turn off to speed up startup with huge libraries.");
            VerboseLogging = Config.Bind("Debug", "VerboseLogging", false, "Log extra detail while scanning and loading songs.");
            DumpOfficialChart = Config.Bind("Debug", "DumpOfficialChart", false,
                "Log the first notes of the next OFFICIAL song you play. Used to verify the chart format; leave off normally.");

            string gameDir = Paths.GameRootPath;
            ResolvedSongsFolder = Path.IsPathRooted(SongsFolder.Value) ? SongsFolder.Value : Path.Combine(gameDir, SongsFolder.Value);
            CacheFolder = Path.Combine(Paths.CachePath, "StageTourCustomSongs");
            try
            {
                Directory.CreateDirectory(ResolvedSongsFolder);
                Directory.CreateDirectory(CacheFolder);
            }
            catch (Exception e) { L.LogError($"Could not create folders: {e.Message}"); }

            L.LogInfo($"{Name} {Version} - song folders: {string.Join("; ", SongFolders())}");

            try
            {
                var harmony = new Harmony(Guid);
                Patches.Apply(harmony);
                NativeHooks.Apply();
                SongsPage.Apply(harmony);
                LetterJump.Apply(harmony);
            }
            catch (Exception e)
            {
                L.LogError("Failed to apply patches: " + e);
            }
        }

        // ------------------------------------------------------------------ song folders (config)

        /// <summary>The main folder followed by the extra ones, as currently set in the config.</summary>
        internal static List<string> SongFolders()
        {
            var result = new List<string> { Path.GetFullPath(ResolvedSongsFolder) };
            foreach (var p in ExtraFolders())
                if (!result.Exists(x => SamePath(x, p))) result.Add(p);
            return result;
        }

        private static List<string> ExtraFolders()
        {
            var result = new List<string>();
            foreach (var raw in (ExtraSongFolders.Value ?? "").Split(new[] { ';', '|', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var p = raw.Trim().Trim('"');
                if (p.Length == 0) continue;
                try { result.Add(Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(Paths.GameRootPath, p))); }
                catch (Exception e) { L.LogWarning($"Ignoring song folder '{p}' from the config: {e.Message}"); }
            }
            return result;
        }

        internal static void AddSongFolder(string path)
        {
            var list = ExtraFolders();
            list.Add(Path.GetFullPath(path));
            ExtraSongFolders.Value = string.Join(";", list); // setting a value also saves the config file
        }

        internal static void RemoveSongFolder(string path)
        {
            var list = ExtraFolders();
            list.RemoveAll(p => SamePath(p, path));
            ExtraSongFolders.Value = string.Join(";", list);
        }

        /// <summary>Picks up edits made to the config file while the game is running.</summary>
        internal static void ReloadConfig()
        {
            try { Instance.Config.Reload(); }
            catch (Exception e) { L.LogWarning("Could not re-read the config: " + e.Message); }
        }

        internal static bool SamePath(string a, string b) => string.Equals(Slashed(a), Slashed(b), StringComparison.OrdinalIgnoreCase);
        internal static bool IsInside(string path, string folder) => Slashed(path).StartsWith(Slashed(folder), StringComparison.OrdinalIgnoreCase);
        private static string Slashed(string p) => p.Replace('/', '\\').TrimEnd('\\') + "\\";

        internal static void Verbose(string msg)
        {
            if (VerboseLogging != null && VerboseLogging.Value) L.LogInfo(msg);
        }

        internal static bool OnMainThread => Thread.CurrentThread.ManagedThreadId == MainThreadId;
    }
}
