using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace StageTourCustomSongs.Library
{
    /// <summary>The files of one song, whether they sit in a folder or inside a .sng container.</summary>
    public abstract class SongFiles
    {
        /// <summary>Song folder or .sng file.</summary>
        public string Source { get; protected set; }
        public abstract IReadOnlyList<string> Names { get; }
        public abstract byte[] Read(string name);
        public abstract long Size(string name);
        /// <summary>A real file on disk with this content (FMOD opens files by path).</summary>
        public abstract string LocalPath(string name, string cachePrefix);

        public string Find(string name) => Names.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class FolderFiles : SongFiles
    {
        private readonly List<string> _names;

        public FolderFiles(string dir)
        {
            Source = dir;
            _names = Directory.EnumerateFiles(dir).Select(Path.GetFileName).ToList();
        }

        public override IReadOnlyList<string> Names => _names;
        public override byte[] Read(string name) => File.ReadAllBytes(Path.Combine(Source, name));
        public override long Size(string name) => new FileInfo(Path.Combine(Source, name)).Length;
        public override string LocalPath(string name, string cachePrefix) => Path.Combine(Source, name);
    }

    /// <summary>
    /// Clone Hero / YARG .sng container: header, song.ini values, file list, then the file data masked with a
    /// 16-byte key. Only the header is read up front; files are unpacked when they are needed.
    /// </summary>
    public sealed class SngFiles : SongFiles
    {
        private readonly record struct Entry(long Offset, long Length);

        private readonly Dictionary<string, Entry> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _names = new();
        private readonly byte[] _mask;

        public readonly List<(string key, string value)> Metadata = new();

        public SngFiles(string path)
        {
            Source = path;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var r = new BinaryReader(fs);
            if (fs.Length < 42 || Encoding.ASCII.GetString(r.ReadBytes(6)) != "SNGPKG") throw new InvalidDataException("not a valid .sng file");
            uint version = r.ReadUInt32();
            if (version != 1) throw new InvalidDataException($".sng version {version} is not supported");
            _mask = r.ReadBytes(16);

            long metaEnd = Section(r, fs);
            ulong count = r.ReadUInt64();
            for (ulong i = 0; i < count && fs.Position < metaEnd; i++)
            {
                var key = Text(r, r.ReadInt32(), metaEnd);
                Metadata.Add((key, Text(r, r.ReadInt32(), metaEnd)));
            }
            fs.Position = metaEnd;

            long indexEnd = Section(r, fs);
            count = r.ReadUInt64();
            for (ulong i = 0; i < count && fs.Position < indexEnd; i++)
            {
                var name = Text(r, r.ReadByte(), indexEnd);
                long length = checked((long)r.ReadUInt64()), offset = checked((long)r.ReadUInt64());
                if (length < 0 || offset < 0 || length > fs.Length || offset > fs.Length - length) throw new InvalidDataException($".sng file is cut off ({name})");
                if (_files.TryAdd(name, new Entry(offset, length))) _names.Add(name);
            }
        }

        private static long Section(BinaryReader r, FileStream fs)
        {
            ulong length = r.ReadUInt64();
            if (length < 8 || length > (ulong)(fs.Length - fs.Position)) throw new InvalidDataException(".sng header is damaged");
            return fs.Position + (long)length;
        }

        private static string Text(BinaryReader r, int length, long end)
        {
            if (length < 0 || length > end - r.BaseStream.Position) throw new InvalidDataException(".sng header is damaged");
            return Encoding.UTF8.GetString(r.ReadBytes(length));
        }

        public override IReadOnlyList<string> Names => _names;
        public override long Size(string name) => _files[name].Length;

        public override byte[] Read(string name)
        {
            var e = _files[name];
            var data = new byte[checked((int)e.Length)];
            using var fs = new FileStream(Source, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Position = e.Offset;
            for (int at = 0; at < data.Length;)
            {
                int n = fs.Read(data, at, data.Length - at);
                if (n <= 0) throw new EndOfStreamException(".sng file is cut off");
                at += n;
            }
            for (int i = 0; i < data.Length; i++) data[i] ^= (byte)(_mask[i & 15] ^ (i & 0xFF));
            return data;
        }

        public override string LocalPath(string name, string cachePrefix)
        {
            // Names come from the file, so only the last part and plain characters are used on disk.
            var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());
            var target = cachePrefix + "_" + safe.ToLowerInvariant();
            var written = File.GetLastWriteTimeUtc(Source);
            if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= written) return target;
            var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, Read(name));
            File.SetLastWriteTimeUtc(tmp, DateTime.UtcNow > written ? DateTime.UtcNow : written);
            File.Move(tmp, target, true);
            return target;
        }
    }
}
