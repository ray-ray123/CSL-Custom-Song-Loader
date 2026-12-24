# Stage Tour Custom Songs

A [BepInEx](https://github.com/BepInEx/BepInEx) plugin that loads **Clone Hero / YARG song folders** into **STAGE TOUR**. Custom songs appear in the music library next to the official setlist, with album art, difficulty ratings and multi-stem audio.

> **Beta, version 3** (shown as 0.2.0 in the log). It works, but expect rough edges. Please [open an issue](../../issues) with your log files if something breaks (see [Reporting bugs](#reporting-bugs)).
>
> Made with the help of AI (Claude). See [AI disclosure](#ai-disclosure).

---

## Features

- Loads standard song folders: `song.ini` plus `notes.mid` or `notes.chart` plus audio stems
- Loads from the game folder **and** any other folders, such as your existing Clone Hero library, without copying anything
- `.sng` song files, without extracting them
- Audio in `.ogg`, `.opus`, `.mp3`, `.wav` and `.flac`, played through the game's own FMOD mixer, one stem per instrument
- Split stems (`drums_1.ogg` … `drums_4.ogg`, `vocals_1.ogg` …) are mixed automatically and cached
- Lead guitar, rhythm guitar (from the bass part), 4-lane drums, pro drums and lead vocals
- **Settings > Songs** in the game: scan for new songs, and add or remove song folders
- Hold yellow and strum in the song list to jump from letter to letter
- 4-lane and 5-lane pad charts generated from the guitar part
- HOPOs (natural and forced), taps, open notes, sustains, star power, solos, drum fills, 2x kick, accents and ghosts, flams, rolls, practice sections, and tempo and time-signature changes
- Album art and the game's own intensity ratings
- Offline only: custom songs never upload performances or touch leaderboards

## Requirements

- **STAGE TOUR** (Steam, Windows)
- **BepInEx 6, Unity IL2CPP x64, bleeding-edge build** (tested with build 793). Download it from [builds.bepinex.dev](https://builds.bepinex.dev/projects/bepinex_be).
  BepInEx 5 and the BepInEx 6 Mono builds will **not** work, because the game is IL2CPP.

## Installation

1. **Install BepInEx.** Extract BepInEx 6 IL2CPP into the game folder: in Steam, right-click STAGE TOUR > *Manage* > *Browse local files*. `BepInEx\`, `dotnet\` and `winhttp.dll` should sit next to `StageTour.exe`.
2. **Run the game once** from Steam. The first launch takes a few minutes while BepInEx sets itself up. Close the game when you reach the menu.
3. **Install the mod.** Download the latest release from the [Releases page](../../releases) and extract it into `STAGE TOUR\BepInEx\plugins`, so you have:
   ```
   STAGE TOUR\BepInEx\plugins\StageTourCustomSongs\StageTourCustomSongs.dll
   ```
4. **Start the game once.** A `CustomSongs` folder is created next to `StageTour.exe`.
5. **Add songs** (see below), then use **Settings > Songs > Scan for songs** or restart the game.

## Adding songs

One folder per song, or a single `.sng` file; sub-folders are fine:

```
STAGE TOUR\CustomSongs\
└── Artist - Song\
    ├── song.ini
    ├── notes.mid            (or notes.chart)
    ├── song.ogg             backing track (.ogg, .opus, .mp3, .wav or .flac)
    ├── guitar.ogg  bass.ogg  rhythm.ogg  drums.ogg  vocals.ogg  keys.ogg  crowd.ogg   (all optional)
    └── album.png            (optional, also album.jpg / cover.png)
```

### Using an existing library

In the game, open **Settings > Songs > Add a folder** and choose your library. It is saved for next time.

Or edit `BepInEx\config\community.stagetour.customsongs.cfg`:

```ini
[General]
ExtraSongFolders = C:\Users\YOU\Documents\Clone Hero\Songs;D:\More Songs
```

Separate folders with `;`. Full paths anywhere on your PC work.

### How parts map to Stage Tour

| Stage Tour instrument | Taken from |
|---|---|
| Lead guitar | `PART GUITAR` / `[ExpertSingle]` |
| Rhythm guitar | `PART BASS` / `[ExpertDoubleBass]` (falls back to `PART RHYTHM`) |
| Drums / Pro drums | `PART DRUMS` / `[ExpertDrums]`: 4-lane and pro drums, with 5-lane charts folded to 4 lanes |
| 4-lane / 5-lane pad | Generated from the guitar part (or bass) |
| Vocals | `PART VOCALS` (`notes.mid` only). Harmonies are not supported |

Supported `song.ini` options: `delay`, `hopo_frequency`, `eighthnote_hopo`, `sustain_cutoff_threshold`, `multiplier_note`, `pro_drums`, `five_lane_drums`, `preview_start_time`, `song_length`.

## Configuration

All settings are in `BepInEx\config\community.stagetour.customsongs.cfg` (created on first launch).

| Setting | Default | Description |
|---|---|---|
| `General.SongsFolder` | `CustomSongs` | Main songs folder. Relative paths start at the game folder; full paths work too |
| `General.ExtraSongFolders` | *(empty)* | More folders to load, separated by `;` |
| `Audio.CacheLimitGB` | `10` | Opus, `.sng` and split-stem songs are unpacked into `BepInEx\cache` the first time they play. The ones you haven't played for longest are removed above this size |
| `Controls.HoldYellowToJumpLetters` | `true` | Hold yellow and strum in the song list to jump between letters |
| `Safety.BlockOnlineUpload` | `true` | Never start the online performance upload for custom songs. Leave this on |
| `Safety.DisableStatSaving` | `true` | Don't record custom songs in profile stats |
| `Charts.GeneratePadCharts` | `true` | Create pad charts from the guitar part |
| `Charts.ComputeDifficultyRatings` | `true` | Calculate intensity ratings at startup. Turn off to load very large libraries faster |
| `Debug.VerboseLogging` | `false` | Extra detail in the log |
| `Debug.DumpOfficialChart` | `false` | Log how the next official song's chart is stored (developer use) |

## Online play

- Custom songs are **offline only**. Performance uploads and stat saving are skipped for them.
- **Don't pick custom songs in online or multiplayer rooms**: other players don't have them.
- Leaderboards are empty for custom songs.

## Not supported yet

- Vocal harmonies
- Vocals in `.chart` files
- Video backgrounds

## Known limitations

- The game only understands its own genre list, so each custom song is filed under the closest official genre.
- Songs without a year show `0` and are grouped under "0s" when sorting by year.
- Large libraries load more slowly while ratings are calculated (see `ComputeDifficultyRatings`).
- Songs with split stems, `.opus` audio or `.sng` files take a moment to start the first time they're played, while they are unpacked.
- `.opus` uses the decoder built into Windows, so it may not work on Linux (Proton).
- Game updates can break the mod until it's updated.

## Reporting bugs

Please attach:

1. `BepInEx\LogOutput.log`
2. `%USERPROFILE%\AppData\LocalLow\RedOctane Games\Stage Tour\Player.log`
3. The song folder, or a link to it, if the problem is with a specific song

If a song is missing from the list, search `LogOutput.log` for `Skipping`: each skipped song is listed with the reason.

## Uninstall

Delete `BepInEx\plugins\StageTourCustomSongs`. Your songs and game save are not touched.

---

## Building from source

Requirements: the .NET SDK (6.0 or newer), plus STAGE TOUR with BepInEx 6 IL2CPP installed and run once, so that `BepInEx\interop` exists.

```powershell
git clone <this repo>
cd CSL-Custom-Song-Loader
dotnet build -c Release
```

The project references BepInEx and the generated interop assemblies directly from the game folder. Neither is included in this repository.

| Command | Result |
|---|---|
| `dotnet build -c Release` | Builds and copies the DLL into the game's `BepInEx\plugins` folder |
| `dotnet build -c Release -p:GameDir="D:\Games\STAGE TOUR"` | Uses a different game location |
| `dotnet build -c Release -p:InstallToGame=false` | Builds without copying |

### Project layout

| Path | Purpose |
|---|---|
| `Plugin.cs` | Entry point and config |
| `Charts/` | `song.ini`, `.mid` and `.chart` parsers, plus conversion to the processed chart model (game-independent) |
| `Library/` | Song folder scanning and the custom song registry |
| `Game/` | Builds the game's `SongEntry` and `Chart` objects, plus IL2CPP helpers |
| `Audio/` | FMOD programmer-sound playback, stem mixing and Opus decoding |
| `SongsPage.cs` | The Songs tab in the game's settings |
| `LetterJump.cs` | Hold yellow to jump between letters |
| `Patches.cs` | Harmony patches on the game's song list, chart, audio and gameplay code |
| `NativeHooks.cs` | Native detour that skips the online performance upload |

### How it works

- **Song list:** a postfix on `SongContainer.LoadManifest` scans the folders, parses the charts, builds `SongEntry` objects and adds them to the game's list.
- **Song node:** a prefix on `SongManager.GetSongNode` returns a stand-in node for custom songs (used for album art).
- **Chart, audio and lip sync:** prefixes on the `SongEntryExtensions` loading lambdas build a `RebirthCommon.Parsing.Chart` from the MIDI or `.chart` file. For audio, they create the game's FMOD song event and answer its programmer-sound callbacks with streams opened from the song folder. Lip sync gets placeholder data.
- **Gameplay:** custom-song sessions are flagged, stat saving is disabled, and a native detour on the performance-server state machine skips the online upload.

## Credits

- [BepInEx](https://github.com/BepInEx/BepInEx), [HarmonyX](https://github.com/BepInEx/HarmonyX) and [Il2CppInterop](https://github.com/BepInEx/Il2CppInterop)
- The chart formats follow the conventions used by the Clone Hero and YARG communities

## AI disclosure

This mod was developed with the help of AI (Anthropic's Claude), which was used for reverse-engineering the game's code, writing the plugin and writing the documentation. The author tests it in-game.

## Disclaimer

This is a fan-made mod and is not affiliated with or endorsed by the developers or publishers of STAGE TOUR. No songs, game files or generated game assemblies are included. Only use charts and audio you have the right to use.
