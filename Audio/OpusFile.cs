using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace StageTourCustomSongs.Audio
{
    /// <summary>
    /// Decodes Ogg Opus files. FMOD can't read Opus, so the packets are unpacked from the Ogg container here
    /// and decoded with the Opus decoder that ships with Windows 10 and 11.
    /// </summary>
    internal static unsafe class OpusFile
    {
        public const int SampleRate = 48000;

        public static bool IsOpus(string path) => path.EndsWith(".opus", StringComparison.OrdinalIgnoreCase) || HasOpusHeader(path);

        /// <summary>Some charts name Opus audio ".ogg".</summary>
        private static bool HasOpusHeader(string path)
        {
            if (!path.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)) return false;
            Span<byte> head = stackalloc byte[64];
            using var fs = File.OpenRead(path);
            int n = fs.Read(head);
            return head.Slice(0, n).IndexOf("OpusHead"u8) >= 0;
        }

        /// <summary>Decodes to interleaved stereo at 48 kHz, passing blocks to the callback as they are ready.</summary>
        public static void Decode(string path, Action<float[], int> onStereo)
        {
            var data = File.ReadAllBytes(path);
            byte[] head = null;
            long lastGranule = 0;
            var packets = new List<ArraySegment<byte>>();
            foreach (var (packet, granule) in Packets(data))
            {
                if (granule > 0) lastGranule = granule;
                if (head == null)
                {
                    if (packet.Count < 19 || !packet.AsSpan(0, 8).SequenceEqual("OpusHead"u8)) throw new InvalidDataException("not an Opus file");
                    head = packet.ToArray();
                    continue;
                }
                if (packet.Count >= 8 && packet.AsSpan(0, 8).SequenceEqual("OpusTags"u8)) continue;
                if (packet.Count > 0) packets.Add(packet);
            }
            if (head == null || packets.Count == 0) throw new InvalidDataException("no Opus audio in file");

            int channels = head[9];
            int preSkip = head[10] | (head[11] << 8);
            float gain = (float)Math.Pow(10, BitConverter.ToInt16(head, 16) / 256.0 / 20.0);
            if (channels < 1 || channels > 2) throw new NotSupportedException($"{channels}-channel Opus is not supported");

            long skip = preSkip;
            long remaining = lastGranule > preSkip ? lastGranule - preSkip : long.MaxValue;
            using var decoder = new Decoder(channels);
            var stereo = Array.Empty<float>();

            void Emit(float[] pcm, int samples)
            {
                int frames = samples / channels, start = 0;
                if (skip > 0) { start = (int)Math.Min(skip, frames); skip -= start; }
                int count = (int)Math.Min(remaining, frames - start);
                if (count <= 0) return;
                remaining -= count;
                if (stereo.Length < count * 2) stereo = new float[count * 2];
                for (int i = 0; i < count; i++)
                {
                    int at = (start + i) * channels;
                    stereo[i * 2] = pcm[at] * gain;
                    stereo[i * 2 + 1] = pcm[at + channels - 1] * gain;
                }
                onStereo(stereo, count);
            }

            foreach (var p in packets) decoder.Push(p, Emit);
            decoder.Drain(Emit);
        }

        // ------------------------------------------------------------------ Ogg pages -> packets

        private static IEnumerable<(ArraySegment<byte> packet, long granule)> Packets(byte[] d)
        {
            int pos = 0, serial = 0;
            bool first = true;
            MemoryStream partial = null;
            while (pos + 27 <= d.Length)
            {
                if (d[pos] != 'O' || d[pos + 1] != 'g' || d[pos + 2] != 'g' || d[pos + 3] != 'S') { pos++; continue; }
                long granule = BitConverter.ToInt64(d, pos + 6);
                int pageSerial = BitConverter.ToInt32(d, pos + 14);
                int segments = d[pos + 26];
                int table = pos + 27, body = table + segments;
                if (body > d.Length) yield break;
                if (first) { serial = pageSerial; first = false; }
                bool ours = pageSerial == serial;
                int at = body, length = 0;
                for (int i = 0; i < segments; i++)
                {
                    int lace = d[table + i];
                    length += lace;
                    if (at + length > d.Length) yield break;
                    if (lace == 255) continue;
                    if (ours)
                    {
                        if (partial != null)
                        {
                            partial.Write(d, at, length);
                            yield return (new ArraySegment<byte>(partial.ToArray()), granule);
                            partial = null;
                        }
                        else yield return (new ArraySegment<byte>(d, at, length), granule);
                    }
                    at += length; length = 0;
                }
                if (ours && length > 0) (partial ??= new MemoryStream()).Write(d, at, length); // continues on the next page
                pos = at + length;
            }
        }

        // ------------------------------------------------------------------ Windows Opus decoder (a Media Foundation transform)

        private sealed class Decoder : IDisposable
        {
            private static readonly Guid ClsidOpus = new("63e17c10-2d43-4c42-8fe3-8d8b63e46a6a");
            private static readonly Guid IidTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
            private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
            private static readonly Guid SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
            private static readonly Guid AudioType = new("73647561-0000-0010-8000-00aa00389b71");
            private static readonly Guid OpusType = new("0000704f-0000-0010-8000-00aa00389b71");
            private static readonly Guid FloatType = new("00000003-0000-0010-8000-00aa00389b71");
            private static readonly Guid PcmType = new("00000001-0000-0010-8000-00aa00389b71");
            private static readonly Guid Channels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
            private static readonly Guid Rate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
            private static readonly Guid Bits = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
            private static readonly Guid BlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d");
            private static readonly Guid BytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
            private const int NeedMoreInput = unchecked((int)0xC00D6D72), StreamChange = unchecked((int)0xC00D6D61);

            private IntPtr _mft, _outSample, _outBuffer;
            private float[] _pcm = new float[0];
            private readonly int _channels;
            private bool _float;

            public Decoder(int channels)
            {
                _channels = channels;
                CoInitializeEx(IntPtr.Zero, 0);
                Check(MFStartup(0x20070, 1), "Media Foundation start");
                Guid cls = ClsidOpus, iid = IidTransform;
                int hr = CoCreateInstance(&cls, IntPtr.Zero, 1, &iid, out _mft);
                if (hr < 0) throw new NotSupportedException($"this system has no Opus decoder (0x{hr:X8}); convert the song to .ogg");
                try
                {
                    SetType(15, OpusType, 0);
                    ChooseOutput();
                    int* info = stackalloc int[3]; // flags, size, alignment
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int*, int>)Slot(_mft, 7))(_mft, 0, info), "GetOutputStreamInfo");
                    int longestPacket = SampleRate / 1000 * 120 * channels * 4;
                    Check(MFCreateMemoryBuffer(Math.Max(info[1], longestPacket), out _outBuffer), "output buffer");
                    Check(MFCreateSample(out _outSample), "output sample");
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(_outSample, 42))(_outSample, _outBuffer), "AddBuffer");
                    Message(0x10000000); // begin streaming
                    Message(0x10000003); // start of stream
                }
                catch { Dispose(); throw; }
            }

            /// <summary>Picks one of the output formats the decoder offers for this input.</summary>
            private void ChooseOutput()
            {
                var offered = "";
                for (int i = 0; ; i++)
                {
                    IntPtr type;
                    int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, IntPtr*, int>)Slot(_mft, 14))(_mft, 0, i, &type);
                    if (hr < 0) throw new NotSupportedException($"Opus decoder: no usable output format (offered: {offered})");
                    try
                    {
                        Guid key = SubType, sub; Guid chKey = Channels, rateKey = Rate; int ch = 0, rate = 0;
                        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Slot(type, 10))(type, &key, &sub);
                        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int*, int>)Slot(type, 7))(type, &chKey, &ch);
                        ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int*, int>)Slot(type, 7))(type, &rateKey, &rate);
                        offered += $"{sub.ToString().Substring(0, 8)}/{ch}ch/{rate} ";
                        if ((sub != FloatType && sub != PcmType) || ch != _channels || rate != SampleRate) continue;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int, int>)Slot(_mft, 16))(_mft, 0, type, 0) < 0) continue;
                        _float = sub == FloatType;
                        return;
                    }
                    finally { Marshal.Release(type); }
                }
            }

            private void SetType(int slot, Guid subtype, int bits)
            {
                Check(MFCreateMediaType(out var type), "media type");
                try
                {
                    SetGuid(type, MajorType, AudioType);
                    SetGuid(type, SubType, subtype);
                    SetInt(type, Channels, _channels);
                    SetInt(type, Rate, SampleRate);
                    if (bits > 0)
                    {
                        SetInt(type, Bits, bits);
                        SetInt(type, BlockAlign, _channels * bits / 8);
                        SetInt(type, BytesPerSecond, _channels * bits / 8 * SampleRate);
                    }
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int, int>)Slot(_mft, slot))(_mft, 0, type, 0), slot == 15 ? "SetInputType" : "SetOutputType");
                }
                finally { Marshal.Release(type); }
            }

            public void Push(ArraySegment<byte> packet, Action<float[], int> emit)
            {
                Check(MFCreateMemoryBuffer(packet.Count, out var buffer), "input buffer");
                IntPtr sample = IntPtr.Zero;
                try
                {
                    byte* dst = Lock(buffer, out _);
                    packet.AsSpan().CopyTo(new Span<byte>(dst, packet.Count));
                    Unlock(buffer);
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(buffer, 6))(buffer, packet.Count), "SetCurrentLength");
                    Check(MFCreateSample(out sample), "input sample");
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(sample, 42))(sample, buffer), "AddBuffer");
                    int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int, int>)Slot(_mft, 24))(_mft, 0, sample, 0);
                    // One damaged packet shouldn't lose the whole song.
                    if (hr >= 0) Pull(emit);
                }
                finally
                {
                    if (sample != IntPtr.Zero) Marshal.Release(sample);
                    Marshal.Release(buffer);
                }
            }

            public void Drain(Action<float[], int> emit)
            {
                Message(0x10000002); // end of stream
                Message(1);          // drain
                Pull(emit);
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct OutputData { public int Stream; public IntPtr Sample; public int Status; public IntPtr Events; }

            private void Pull(Action<float[], int> emit)
            {
                while (true)
                {
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(_outBuffer, 6))(_outBuffer, 0), "SetCurrentLength");
                    var od = new OutputData { Sample = _outSample };
                    int status = 0;
                    int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int, OutputData*, int*, int>)Slot(_mft, 25))(_mft, 0, 1, &od, &status);
                    if (od.Events != IntPtr.Zero) Marshal.Release(od.Events);
                    if (hr == NeedMoreInput) return;
                    if (hr == StreamChange) { ChooseOutput(); continue; }
                    Check(hr, "ProcessOutput");
                    byte* src = Lock(_outBuffer, out int bytes);
                    int samples = bytes / (_float ? 4 : 2);
                    if (_pcm.Length < samples) _pcm = new float[samples];
                    if (_float) new Span<float>(src, samples).CopyTo(_pcm);
                    else for (int i = 0; i < samples; i++) _pcm[i] = ((short*)src)[i] / 32768f;
                    Unlock(_outBuffer);
                    if (samples == 0) return;
                    emit(_pcm, samples);
                }
            }

            private void Message(int message) =>
                ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int>)Slot(_mft, 23))(_mft, message, IntPtr.Zero);

            private static byte* Lock(IntPtr buffer, out int length)
            {
                byte* p; int max, cur;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, int*, int*, int>)Slot(buffer, 3))(buffer, &p, &max, &cur), "Lock");
                length = cur;
                return p;
            }

            private static void Unlock(IntPtr buffer) => ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(buffer, 4))(buffer);
            private static void SetInt(IntPtr attrs, Guid key, int value) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, int, int>)Slot(attrs, 21))(attrs, &key, value), "SetUINT32");
            private static void SetGuid(IntPtr attrs, Guid key, Guid value) => Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Slot(attrs, 24))(attrs, &key, &value), "SetGUID");
            private static IntPtr Slot(IntPtr com, int index) => (*(IntPtr**)com)[index];
            private static void Check(int hr, string what) { if (hr < 0) throw new InvalidOperationException($"Opus decoder: {what} failed (0x{hr:X8})"); }

            public void Dispose()
            {
                if (_outSample != IntPtr.Zero) Marshal.Release(_outSample);
                if (_outBuffer != IntPtr.Zero) Marshal.Release(_outBuffer);
                if (_mft != IntPtr.Zero) Marshal.Release(_mft);
                _outSample = _outBuffer = _mft = IntPtr.Zero;
            }

            [DllImport("ole32")] private static extern int CoInitializeEx(IntPtr reserved, int flags);
            [DllImport("ole32")] private static extern int CoCreateInstance(Guid* cls, IntPtr outer, int context, Guid* iid, out IntPtr obj);
            [DllImport("mfplat")] private static extern int MFStartup(int version, int flags);
            [DllImport("mfplat")] private static extern int MFCreateMediaType(out IntPtr type);
            [DllImport("mfplat")] private static extern int MFCreateSample(out IntPtr sample);
            [DllImport("mfplat")] private static extern int MFCreateMemoryBuffer(int size, out IntPtr buffer);
        }
    }
}
