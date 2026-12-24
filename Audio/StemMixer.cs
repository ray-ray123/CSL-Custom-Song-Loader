using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using StageTourCustomSongs.Library;

namespace StageTourCustomSongs.Audio
{
    /// <summary>
    /// The game's song event has one programmer instrument per stem, so stems split over several files
    /// (drums_1..4.ogg, vocals_1/2.ogg, ...) are decoded with FMOD and mixed into one cached WAV.
    /// </summary>
    internal static unsafe class StemMixer
    {
        private const uint MODE_CREATESAMPLE = 0x100, MODE_ACCURATETIME = 0x4000;
        private const uint TIMEUNIT_PCMBYTES = 0x4;
        private const int FMT_PCM8 = 1, FMT_PCM16 = 2, FMT_PCM24 = 3, FMT_PCM32 = 4, FMT_PCMFLOAT = 5;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Locks = new();

        /// <summary>
        /// Returns a file FMOD can stream for this stem: the song's own file when possible, otherwise a WAV in the
        /// cache folder (several files mixed together, or Opus audio decoded).
        /// </summary>
        public static string GetPlayable(CustomSong song, Stem stem, List<string> names, IntPtr core)
        {
            var prefix = Path.Combine(Plugin.CacheFolder, song.Id);
            var target = $"{prefix}_{stem}.wav".ToLowerInvariant();
            lock (Locks.GetOrAdd(target, _ => new object()))
            {
                if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= SourceTime(song, names)) return Used(target);
                var files = names.Select(n => song.Files.LocalPath(n, prefix)).ToList();
                if (files.Count == 1)
                {
                    if (!OpusFile.IsOpus(files[0])) return song.Files is FolderFiles ? files[0] : Used(files[0]);
                    try
                    {
                        OpusToWav(files[0], target);
                        return target;
                    }
                    catch (Exception e)
                    {
                        Plugin.L.LogWarning($"[{song.Title}] could not decode {names[0]}: {e.Message}");
                        return null;
                    }
                }
                try
                {
                    Plugin.L.LogInfo($"[{song.Title}] mixing {files.Count} {stem} files into one track (first play only)...");
                    Mix(files, target, core);
                    return target;
                }
                catch (Exception e)
                {
                    Plugin.L.LogWarning($"[{song.Title}] could not mix {stem} files ({e.Message}); using {Path.GetFileName(files[0])} only");
                    try { if (File.Exists(target)) File.Delete(target); } catch { }
                    var playable = files.Find(f => !OpusFile.IsOpus(f));
                    return playable;
                }
            }
        }

        private static DateTime SourceTime(CustomSong song, List<string> names) =>
            song.Files is FolderFiles ? names.Max(n => File.GetLastWriteTimeUtc(Path.Combine(song.Folder, n))) : File.GetLastWriteTimeUtc(song.Folder);

        private static string Used(string path)
        {
            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
            return path;
        }

        /// <summary>Deletes the audio that has gone unplayed longest once the cache is over its size limit.</summary>
        public static void TrimCache()
        {
            try
            {
                long limit = (long)(Math.Max(1, Plugin.CacheLimitGB.Value) * 1024 * 1024 * 1024);
                var files = new DirectoryInfo(Plugin.CacheFolder).GetFiles("custom_*").OrderBy(f => f.LastAccessTimeUtc).ToList();
                long total = files.Sum(f => f.Length);
                foreach (var f in files)
                {
                    if (total <= limit || f.LastAccessTimeUtc > DateTime.UtcNow.AddHours(-1)) break;
                    try { long size = f.Length; f.Delete(); total -= size; } catch (IOException) { } // still playing
                }
            }
            catch (Exception e) { Plugin.Verbose("Cache cleanup: " + e.Message); }
        }

        private static void OpusToWav(string source, string target)
        {
            var tmp = target + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(fs))
            {
                WriteHeader(w, OpusFile.SampleRate, 0);
                var bytes = Array.Empty<byte>();
                OpusFile.Decode(source, (pcm, frames) =>
                {
                    if (bytes.Length < frames * 4) bytes = new byte[frames * 4];
                    for (int i = 0; i < frames * 2; i++)
                    {
                        short v = (short)Math.Clamp((int)(pcm[i] * 32767f), short.MinValue, short.MaxValue);
                        bytes[i * 2] = (byte)v; bytes[i * 2 + 1] = (byte)(v >> 8);
                    }
                    w.Write(bytes, 0, frames * 4);
                });
                w.Flush();
                int dataBytes = checked((int)(fs.Length - 44));
                fs.Position = 0;
                WriteHeader(w, OpusFile.SampleRate, dataBytes);
            }
            File.Move(tmp, target, true);
        }

        private static (float[] pcm, int rate) DecodeOpus(string path)
        {
            var data = new float[OpusFile.SampleRate * 2 * 60];
            int at = 0;
            OpusFile.Decode(path, (pcm, frames) =>
            {
                if (at + frames * 2 > data.Length) Array.Resize(ref data, Math.Max(data.Length * 2, at + frames * 2));
                Array.Copy(pcm, 0, data, at, frames * 2);
                at += frames * 2;
            });
            Array.Resize(ref data, at);
            return (data, OpusFile.SampleRate);
        }

        private static void WriteHeader(BinaryWriter w, int rate, int dataBytes)
        {
            w.Write("RIFF"u8); w.Write(36 + dataBytes); w.Write("WAVEfmt "u8);
            w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write("data"u8); w.Write(dataBytes);
        }

        private static void Mix(List<string> files, string target, IntPtr core)
        {
            float[] mix = null;
            int rate = 0;
            long frames = 0;

            foreach (var f in files)
            {
                var (pcm, fileRate) = OpusFile.IsOpus(f) ? DecodeOpus(f) : DecodeStereo(core, f);
                if (rate == 0) rate = fileRate;
                if (fileRate != rate) pcm = Resample(pcm, fileRate, rate);
                if (mix == null || pcm.Length > mix.Length) Array.Resize(ref mix, pcm.Length);
                for (int i = 0; i < pcm.Length; i++) mix[i] += pcm[i];
                frames = Math.Max(frames, pcm.Length / 2);
            }
            if (mix == null) throw new InvalidDataException("nothing decoded");

            float peak = 0;
            for (int i = 0; i < mix.Length; i++) peak = Math.Max(peak, Math.Abs(mix[i]));
            float gain = peak > 1f ? 1f / peak : 1f;

            var tmp = target + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var w = new BinaryWriter(fs))
            {
                WriteHeader(w, rate, mix.Length * 2);
                var buf = new byte[65536];
                int bi = 0;
                for (int i = 0; i < mix.Length; i++)
                {
                    short v = (short)Math.Clamp((int)(mix[i] * gain * 32767f), short.MinValue, short.MaxValue);
                    buf[bi++] = (byte)v; buf[bi++] = (byte)(v >> 8);
                    if (bi == buf.Length) { w.Write(buf, 0, bi); bi = 0; }
                }
                w.Write(buf, 0, bi);
            }
            if (File.Exists(target)) File.Delete(target);
            File.Move(tmp, target);
        }

        /// <summary>Decodes a file with FMOD into interleaved stereo float samples.</summary>
        private static (float[] pcm, int rate) DecodeStereo(IntPtr core, string path)
        {
            // The game's FMOD build doesn't export FMOD_Sound_ReadData, so the file is decoded fully
            // into an in-memory PCM sample and read through Sound::lock instead.
            int r = CustomAudio.Native.FMOD_System_CreateSound(core, CustomAudio.Utf8Path(path), MODE_CREATESAMPLE | MODE_ACCURATETIME, IntPtr.Zero, out var snd);
            if (r != 0) throw new IOException($"FMOD could not open {Path.GetFileName(path)} (error {r})");
            try
            {
                CustomAudio.Native.FMOD_Sound_GetFormat(snd, out _, out int format, out int channels, out int bits);
                CustomAudio.Native.FMOD_Sound_GetDefaults(snd, out float freq, out _);
                int bytesPerSample = Math.Max(1, bits / 8);
                if (channels < 1) channels = 1;

                CustomAudio.Native.FMOD_Sound_GetLength(snd, out uint pcmBytes, TIMEUNIT_PCMBYTES);
                if (pcmBytes == 0) throw new InvalidDataException($"{Path.GetFileName(path)} decoded to 0 bytes");
                r = CustomAudio.Native.FMOD_Sound_Lock(snd, 0, pcmBytes, out var p1, out var p2, out uint l1, out uint l2);
                if (r != 0) throw new IOException($"FMOD could not read {Path.GetFileName(path)} (lock error {r})");
                try
                {
                    long frames = ((long)l1 + l2) / bytesPerSample / channels;
                    var output = new float[frames * 2];
                    long o = 0;
                    void Copy(IntPtr ptr, uint len)
                    {
                        if (ptr == IntPtr.Zero || len == 0) return;
                        byte* bp = (byte*)ptr;
                        int samples = (int)(len / (uint)bytesPerSample);
                        for (int i = 0; i + channels - 1 < samples && o + 1 < output.Length; i += channels)
                        {
                            float left = Sample(bp, i, format), right = channels > 1 ? Sample(bp, i + 1, format) : left;
                            output[o++] = left; output[o++] = right;
                        }
                    }
                    Copy(p1, l1);
                    Copy(p2, l2);
                    if (o != output.Length) Array.Resize(ref output, (int)o);
                    return (output, (int)Math.Round(freq));
                }
                finally { CustomAudio.Native.FMOD_Sound_Unlock(snd, p1, p2, l1, l2); }
            }
            finally { CustomAudio.Native.FMOD_Sound_Release(snd); }
        }

        private static float Sample(byte* p, int index, int format)
        {
            switch (format)
            {
                case FMT_PCM8: return (p[index] - 128) / 128f;
                case FMT_PCM16: return ((short*)p)[index] / 32768f;
                case FMT_PCM24:
                    {
                        byte* s = p + index * 3;
                        int v = (s[0] | (s[1] << 8) | (s[2] << 16)) << 8 >> 8;
                        return v / 8388608f;
                    }
                case FMT_PCM32: return ((int*)p)[index] / 2147483648f;
                case FMT_PCMFLOAT: return ((float*)p)[index];
                default: throw new NotSupportedException("unsupported sample format " + format);
            }
        }

        private static float[] Resample(float[] stereo, int from, int to)
        {
            long inFrames = stereo.Length / 2;
            long outFrames = inFrames * to / from;
            var result = new float[outFrames * 2];
            double step = (double)from / to;
            for (long i = 0; i < outFrames; i++)
            {
                double pos = i * step;
                long i0 = (long)pos;
                long i1 = Math.Min(inFrames - 1, i0 + 1);
                float t = (float)(pos - i0);
                result[i * 2] = stereo[i0 * 2] * (1 - t) + stereo[i1 * 2] * t;
                result[i * 2 + 1] = stereo[i0 * 2 + 1] * (1 - t) + stereo[i1 * 2 + 1] * t;
            }
            return result;
        }
    }
}
