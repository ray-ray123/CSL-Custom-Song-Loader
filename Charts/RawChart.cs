using System.Collections.Generic;

namespace StageTourCustomSongs.Charts
{
    // ------------------------------------------------------------------
    // Format-independent data produced by the .mid and .chart parsers.
    // Everything is in ticks; ChartProcessor turns it into game-ready data.
    // ------------------------------------------------------------------

    public struct TickRange
    {
        public long Start, End;
        public TickRange(long s, long e) { Start = s; End = e; }
        public bool Contains(long tick) => tick >= Start && tick < End;
    }

    public struct TempoChange { public long Tick; public long MicrosPerQuarter; }
    public struct TimeSigChange { public long Tick; public int Numerator; public int DenominatorExp; }

    /// <summary>Five-fret note. Lane: 0 = open, 1..5 = green..orange.</summary>
    public struct RawFretNote
    {
        public long Tick, Length;
        public int Lane;
        public bool ForceHopo, ForceStrum, Tap, ToggleForce;
    }

    public sealed class RawFiveFret
    {
        public readonly List<RawFretNote>[] Notes = { new(), new(), new(), new() }; // Easy..Expert
        public readonly List<TickRange> StarPower = new();
        public readonly List<TickRange> Solos = new();
        public bool IsEmpty
        {
            get { foreach (var d in Notes) if (d.Count > 0) return false; return true; }
        }
    }

    /// <summary>Drum note already resolved to 4-lane pro semantics.
    /// Lane: 0 kick, 1 snare, 2 yellow, 3 blue, 4 green.</summary>
    public struct RawDrumNote
    {
        public long Tick;
        public int Lane;
        public bool Cymbal, Accent, Ghost, DoubleKick;
    }

    public sealed class RawDrums
    {
        public readonly List<RawDrumNote>[] Notes = { new(), new(), new(), new() };
        public readonly List<TickRange> StarPower = new();
        public readonly List<TickRange> Solos = new();
        public readonly List<TickRange> Fills = new();
        public readonly List<TickRange> Flams = new();
        public readonly List<TickRange> SingleRolls = new();
        public readonly List<TickRange> DoubleRolls = new();
        public bool ProDrums;
        public bool IsEmpty
        {
            get { foreach (var d in Notes) if (d.Count > 0) return false; return true; }
        }
    }

    /// <summary>Rock Band vocal note. Pitch is the MIDI note (36..84).</summary>
    public struct RawVocalNote
    {
        public long Tick, Length;
        public int Pitch;
    }

    public sealed class RawVocals
    {
        public readonly List<RawVocalNote> Notes = new();
        public readonly List<(long tick, string text)> Lyrics = new();
        public readonly List<TickRange> Phrases = new();   // notes 105 / 106
        public readonly List<TickRange> StarPower = new(); // note 116
        public bool IsEmpty => Notes.Count == 0;
    }

    public enum RawBeat { Measure, Strong, Weak }

    public sealed class RawChart
    {
        public long Resolution = 480;
        public readonly List<TempoChange> Tempos = new();
        public readonly List<TimeSigChange> TimeSigs = new();
        public readonly List<(long tick, RawBeat type)> Beats = new(); // from a BEAT track, if present
        public readonly List<(long tick, string name)> Sections = new();
        public long? EndTick;

        public RawFiveFret Guitar;
        public RawFiveFret Bass;
        public RawFiveFret Rhythm;
        public RawDrums Drums;
        public RawVocals Vocals;

        /// <summary>True for .mid charts (affects default sustain cutoff).</summary>
        public bool IsMidi;
    }
}
