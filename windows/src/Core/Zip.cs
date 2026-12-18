// Hashes, CRC-32 and a small zip reader/writer for .g80pkg packages and support reports. Inflate/deflate come
// from the framework's DeflateStream (raw DEFLATE, the zip method 8 stream); the zip structure is ours, so
// every rule of the reference's zipfile use (unix modes, the "concat" offset, entry checks) is kept.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace G80Apps
{
    public static class Hash
    {
        public static string Sha256Hex(byte[] data)
        {
            using (SHA256 h = SHA256.Create()) return Py.Hex(h.ComputeHash(data));
        }

        public static string Sha256File(string path)
        {
            using (SHA256 h = SHA256.Create())
            using (FileStream f = FS.OpenRead(path))
                return Py.Hex(h.ComputeHash(f));
        }
    }

    /// <summary>zlib's CRC-32 (the .ver checksums and zip entries).</summary>
    public static class Crc32
    {
        static readonly uint[] Table = MakeTable();

        static uint[] MakeTable()
        {
            uint[] t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        public static uint Checksum(byte[] data)
        {
            uint c = 0xFFFFFFFFu;
            foreach (byte b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
            return ~c;
        }
    }

    public sealed class ZipException : G80Exception
    {
        public ZipException(string m) : base(m) { }
    }

    public sealed class ZipEntryInfo
    {
        public string Filename;
        public int Method;
        public int Flags;
        public uint Crc;
        public long CompressedSize;
        public long UncompressedSize;
        public long LocalHeaderOffset;
        public uint ExternalAttr;
        public int CreateSystem;

        /// <summary>ZipInfo.is_dir()</summary>
        public bool IsDir { get { return Filename.EndsWith("/"); } }
        public uint UnixMode { get { return ExternalAttr >> 16; } }
    }

    public sealed class ZipReader
    {
        readonly byte[] data;
        public readonly List<ZipEntryInfo> Entries = new List<ZipEntryInfo>();

        public ZipReader(string path)
        {
            try { data = FS.ReadBytes(path); }
            catch (Exception e) { throw new ZipException("cannot open zip " + path + ": " + e.Message); }
            ParseCentralDirectory();
        }

        public ZipReader(byte[] bytes)
        {
            data = bytes;
            ParseCentralDirectory();
        }

        int U16(long o) { return data[o] | data[o + 1] << 8; }
        uint U32(long o) { return (uint)(data[o] | data[o + 1] << 8 | data[o + 2] << 16 | data[o + 3] << 24); }

        void ParseCentralDirectory()
        {
            long n = data.Length;
            if (n < 22) throw new ZipException("File is not a zip file");
            long eocd = -1;
            long lowest = Math.Max(0, n - 22 - 65535);
            for (long i = n - 22; i >= lowest; i--)
            {
                if (U32(i) == 0x06054b50) { eocd = i; break; }
            }
            if (eocd < 0) throw new ZipException("File is not a zip file");
            int count = U16(eocd + 10);
            long cdSize = U32(eocd + 12);
            long cdOffset = U32(eocd + 16);
            if (count == 0xFFFF || cdOffset == 0xFFFFFFFF) throw new ZipException("zip64 archives are not supported");
            // Python's zipfile tolerates bytes before the archive ("concat"); so do we.
            long concat = eocd - cdSize - cdOffset;
            if (concat < 0) throw new ZipException("Bad offset for central directory");
            long p = cdOffset + concat;
            for (int k = 0; k < count; k++)
            {
                if (p + 46 > n || U32(p) != 0x02014b50) throw new ZipException("Bad magic number for central directory");
                int nameLen = U16(p + 28), extraLen = U16(p + 30), commentLen = U16(p + 32);
                if (p + 46 + nameLen > n) throw new ZipException("truncated central directory");
                int flags = U16(p + 8);
                string name;
                if ((flags & 0x800) != 0)
                {
                    try { name = FS.Utf8Strict.GetString(data, (int)p + 46, nameLen); }
                    catch (Exception) { throw new ZipException("invalid UTF-8 entry name"); }
                }
                else
                {
                    // cp437: ASCII stays ASCII; anything else becomes non-ASCII and is refused by the package rules
                    StringBuilder b = new StringBuilder();
                    for (int i = 0; i < nameLen; i++)
                    {
                        byte c = data[p + 46 + i];
                        b.Append(c < 0x80 ? (char)c : (char)(0xC0 | (c & 0x3F)));
                    }
                    name = b.ToString();
                }
                ZipEntryInfo e = new ZipEntryInfo();
                e.Filename = name;
                e.CreateSystem = U16(p + 4) >> 8;
                e.Flags = flags;
                e.Method = U16(p + 10);
                e.Crc = U32(p + 16);
                e.CompressedSize = U32(p + 20);
                e.UncompressedSize = U32(p + 24);
                e.ExternalAttr = U32(p + 38);
                e.LocalHeaderOffset = U32(p + 42) + concat;
                Entries.Add(e);
                p += 46 + nameLen + extraLen + commentLen;
            }
        }

        public ZipEntryInfo Entry(string name)
        {
            foreach (ZipEntryInfo e in Entries) if (e.Filename == name) return e;
            return null;
        }

        public byte[] Read(string name)
        {
            ZipEntryInfo e = Entry(name);
            if (e == null) throw new ZipException("There is no item named '" + name + "' in the archive");
            return Read(e);
        }

        public byte[] Read(ZipEntryInfo e)
        {
            if ((e.Flags & 0x1) != 0) throw new ZipException(e.Filename + " is encrypted");
            long lh = e.LocalHeaderOffset;
            if (lh + 30 > data.Length || U32(lh) != 0x04034b50) throw new ZipException("Bad magic number for file header");
            long start = lh + 30 + U16(lh + 26) + U16(lh + 28);
            if (start + e.CompressedSize > data.Length) throw new ZipException("truncated entry " + e.Filename);
            byte[] outb;
            if (e.Method == 0)
            {
                outb = new byte[e.CompressedSize];
                Buffer.BlockCopy(data, (int)start, outb, 0, (int)e.CompressedSize);
            }
            else if (e.Method == 8)
            {
                outb = Deflate.Inflate(data, (int)start, (int)e.CompressedSize, e.UncompressedSize);
            }
            else
            {
                throw new ZipException("compression method " + e.Method + " is not supported");
            }
            if (outb.Length != e.UncompressedSize) throw new ZipException("Bad size for file " + e.Filename);
            if (Crc32.Checksum(outb) != e.Crc) throw new ZipException("Bad CRC-32 for file " + e.Filename);
            return outb;
        }
    }

    public static class Deflate
    {
        public static byte[] Inflate(byte[] src, int offset, int count, long expectedSize)
        {
            if (expectedSize == 0 && count <= 2) return new byte[0];
            try
            {
                using (MemoryStream input = new MemoryStream(src, offset, count, false))
                using (DeflateStream z = new DeflateStream(input, CompressionMode.Decompress))
                using (MemoryStream o = new MemoryStream())
                {
                    byte[] buf = new byte[65536];
                    int n;
                    // one byte past the size the header gives is enough for the size check to refuse it
                    while ((n = z.Read(buf, 0, buf.Length)) > 0)
                    {
                        o.Write(buf, 0, n);
                        if (o.Length > expectedSize) break;
                    }
                    return o.ToArray();
                }
            }
            catch (InvalidDataException)
            {
                throw new ZipException("Error -3 while decompressing data");
            }
        }

        public static byte[] Compress(byte[] src)
        {
            if (src.Length == 0) return new byte[] { 0x03, 0x00 };
            using (MemoryStream o = new MemoryStream())
            {
                using (DeflateStream z = new DeflateStream(o, CompressionMode.Compress, true))
                {
                    z.Write(src, 0, src.Length);
                }
                return o.ToArray();
            }
        }
    }

    /// <summary>Writes a zip the way g80card.write_reproducible_zip does: 1980-01-01, unix modes, deflate.</summary>
    public sealed class ZipWriter
    {
        readonly MemoryStream body = new MemoryStream();
        readonly MemoryStream central = new MemoryStream();
        int count;

        static void Le16(Stream s, int v) { s.WriteByte((byte)(v & 0xFF)); s.WriteByte((byte)((v >> 8) & 0xFF)); }
        static void Le32(Stream s, uint v) { Le16(s, (int)(v & 0xFFFF)); Le16(s, (int)(v >> 16)); }

        /// <summary>dosTime/dosDate default to 1980-01-01 00:00:00.</summary>
        public void Add(string name, byte[] data, uint mode = 0x81A4 /* 0o100644 */, int dosTime = 0, int dosDate = 0x21)
        {
            byte[] nameData = FS.Utf8.GetBytes(name);
            uint crc = Crc32.Checksum(data);
            byte[] payload = Deflate.Compress(data);
            int method = 8;
            int flags = Py.IsAscii(name) ? 0 : 0x800;
            uint offset = (uint)body.Length;
            Le32(body, 0x04034b50); Le16(body, 20); Le16(body, flags); Le16(body, method);
            Le16(body, dosTime); Le16(body, dosDate); Le32(body, crc);
            Le32(body, (uint)payload.Length); Le32(body, (uint)data.Length);
            Le16(body, nameData.Length); Le16(body, 0);
            body.Write(nameData, 0, nameData.Length);
            body.Write(payload, 0, payload.Length);

            Le32(central, 0x02014b50); Le16(central, 0x0314); Le16(central, 20); Le16(central, flags);
            Le16(central, method); Le16(central, dosTime); Le16(central, dosDate); Le32(central, crc);
            Le32(central, (uint)payload.Length); Le32(central, (uint)data.Length);
            Le16(central, nameData.Length); Le16(central, 0); Le16(central, 0); Le16(central, 0); Le16(central, 0);
            Le32(central, (mode & 0xFFFF) << 16);
            Le32(central, offset);
            central.Write(nameData, 0, nameData.Length);
            count++;
        }

        public byte[] Finish()
        {
            MemoryStream o = new MemoryStream();
            body.WriteTo(o);
            uint cdOffset = (uint)o.Length;
            central.WriteTo(o);
            Le32(o, 0x06054b50); Le16(o, 0); Le16(o, 0); Le16(o, count); Le16(o, count);
            Le32(o, (uint)central.Length); Le32(o, cdOffset); Le16(o, 0);
            return o.ToArray();
        }

        public static int[] DosStamp(DateTime t)
        {
            int y = Math.Max(1980, t.Year);
            int d = ((y - 1980) << 9) | (t.Month << 5) | t.Day;
            int tm = (t.Hour << 11) | (t.Minute << 5) | (t.Second / 2);
            return new int[] { tm & 0xFFFF, d & 0xFFFF };
        }
    }
}
