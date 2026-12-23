// Small helpers shared by the card, package and installer code. Each one mirrors a Python idiom the reference
// (g80installer + g80card) relies on, so the ports read side by side (mac/Sources/Core/Util.swift is the
// same list for Swift). C# 5 on .NET Framework 4.8: no string interpolation, no ?., no tuples.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace G80Apps
{
    /// <summary>An error with a plain message (Python's exception text), one subclass per module.</summary>
    public class G80Exception : Exception
    {
        public G80Exception(string message) : base(message) { }
        public override string ToString() { return Message; }
    }

    public sealed class Pair<A, B>
    {
        public A First;
        public B Second;
        public Pair(A a, B b) { First = a; Second = b; }
    }

    /// <summary>A file that did not read back the bytes just written: the card (or disk) is failing.</summary>
    public sealed class ReadBackException : IOException
    {
        public ReadBackException(string path, string what) : base("verification failed: " + path + " " + what) { }
    }

    public static class Py
    {
        /// <summary>Python's str ordering: by code point (UTF-16 order differs only for surrogates).</summary>
        public static int CodePointCompare(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                int ca = CodePoint(a, i), cb = CodePoint(b, j);
                if (ca != cb) return ca < cb ? -1 : 1;
                i += ca > 0xFFFF ? 2 : 1;
                j += cb > 0xFFFF ? 2 : 1;
            }
            if (i < a.Length) return 1;
            if (j < b.Length) return -1;
            return 0;
        }

        static int CodePoint(string s, int i)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                return char.ConvertToUtf32(s[i], s[i + 1]);
            return s[i];
        }

        public static List<string> Sorted(IEnumerable<string> items)
        {
            List<string> l = new List<string>(items);
            l.Sort(CodePointCompare);
            return l;
        }

        public static bool IsAscii(string s)
        {
            foreach (char c in s) if (c > 0x7F) return false;
            return true;
        }

        /// <summary>str.split() with no argument: runs of whitespace, no empty parts.</summary>
        public static List<string> Split(string s)
        {
            List<string> o = new List<string>();
            foreach (string p in s.Split(new char[] { ' ', '\t', '\n', '\r', '\v', '\f' }, StringSplitOptions.RemoveEmptyEntries))
                o.Add(p);
            return o;
        }

        /// <summary>str.splitlines() for the breaks that matter in text files (\n, \r\n, \r).</summary>
        public static List<string> SplitLines(string s)
        {
            List<string> lines = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool prevCR = false;
            foreach (char ch in s)
            {
                if (ch == '\n')
                {
                    if (prevCR) { prevCR = false; continue; }
                    lines.Add(cur.ToString());
                    cur.Length = 0;
                }
                else if (ch == '\r')
                {
                    lines.Add(cur.ToString());
                    cur.Length = 0;
                    prevCR = true;
                    continue;
                }
                else
                {
                    cur.Append(ch);
                }
                prevCR = false;
            }
            if (cur.Length > 0) lines.Add(cur.ToString());
            return lines;
        }

        /// <summary>str.strip(): Python's whitespace set (ASCII and Unicode spaces).</summary>
        public static string Strip(string s) { return s.Trim(); }

        public static string Hex(byte[] b) { return G80Apps.Crypto.Bytes.Hex(b); }

        public static byte[] FromHex(string hex)
        {
            if (hex == null || hex.Length % 2 != 0) return null;
            byte[] o = new byte[hex.Length / 2];
            for (int i = 0; i < o.Length; i++)
            {
                int hi = Nibble(hex[2 * i]), lo = Nibble(hex[2 * i + 1]);
                if (hi < 0 || lo < 0) return null;
                o[i] = (byte)(hi << 4 | lo);
            }
            return o;
        }

        static int Nibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        /// <summary>"{:.1f}".format(x): rounds the exact binary value half to even, as Python does.</summary>
        public static string Format1(double x)
        {
            if (double.IsNaN(x) || double.IsInfinity(x)) return x.ToString(CultureInfo.InvariantCulture);
            long bits = BitConverter.DoubleToInt64Bits(x);
            bool neg = bits < 0;
            int exp = (int)((bits >> 52) & 0x7FF);
            long frac = bits & 0xFFFFFFFFFFFFFL;
            if (exp == 0) exp = 1; else frac |= 1L << 52;
            exp -= 1075;  // x = frac * 2^exp
            System.Numerics.BigInteger tenths;
            System.Numerics.BigInteger m = new System.Numerics.BigInteger(frac) * 10;
            if (exp >= 0)
            {
                tenths = m << exp;
            }
            else
            {
                System.Numerics.BigInteger div = System.Numerics.BigInteger.One << -exp;
                System.Numerics.BigInteger rem;
                tenths = System.Numerics.BigInteger.DivRem(m, div, out rem);
                int c = (rem * 2).CompareTo(div);
                if (c > 0 || c == 0 && !tenths.IsEven) tenths += 1;
            }
            string digits = tenths.ToString(CultureInfo.InvariantCulture);
            if (digits.Length < 2) digits = "0" + digits;
            string o = digits.Substring(0, digits.Length - 1) + "." + digits.Substring(digits.Length - 1);
            return neg ? "-" + o : o;
        }

        public static string[] Groups(Match m)
        {
            string[] g = new string[m.Groups.Count];
            for (int i = 0; i < g.Length; i++) g[i] = m.Groups[i].Success ? m.Groups[i].Value : null;
            return g;
        }

        /// <summary>re.search: the groups of the first match, or null.</summary>
        public static string[] Search(string pattern, string text, RegexOptions options = RegexOptions.None)
        {
            Match m = Regex.Match(text, pattern, options | RegexOptions.CultureInvariant);
            return m.Success ? Groups(m) : null;
        }

        public static bool Matches(string pattern, string text)
        {
            return Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant);
        }

        public static string Join(string sep, IEnumerable<string> items) { return string.Join(sep, items); }

        public static string Lower(string s) { return s.ToLowerInvariant(); }

        public static string Str(object o)
        {
            if (o == null) return "None";
            if (o is bool) return (bool)o ? "True" : "False";
            if (o is double) return ((double)o).ToString("R", CultureInfo.InvariantCulture);
            if (o is long) return ((long)o).ToString(CultureInfo.InvariantCulture);
            if (o is int) return ((int)o).ToString(CultureInfo.InvariantCulture);
            return o.ToString();
        }

        public static string I(long n) { return n.ToString(CultureInfo.InvariantCulture); }
    }

    public static class FS
    {
        public static bool IsWindows
        {
            get
            {
                PlatformID p = Environment.OSVersion.Platform;
                return p == PlatformID.Win32NT || p == PlatformID.Win32Windows;
            }
        }

        public static char Sep { get { return Path.DirectorySeparatorChar; } }

        /// <summary>Path comparisons: Windows paths ignore case.</summary>
        public static StringComparison PathComparison
        {
            get { return IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal; }
        }

        public static bool IsFile(string p) { return !string.IsNullOrEmpty(p) && File.Exists(p); }
        public static bool IsDir(string p) { return !string.IsNullOrEmpty(p) && Directory.Exists(p); }
        public static bool Exists(string p) { return IsFile(p) || IsDir(p); }

        /// <summary>os.path.lexists: a dangling link counts too.</summary>
        public static bool Lexists(string p)
        {
            if (Exists(p)) return true;
            try
            {
                return ((int)File.GetAttributes(p) & (int)FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool IsSymlink(string p)
        {
            try
            {
                return (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>A regular file that is no link.</summary>
        public static bool IsRegularNoFollow(string p) { return IsFile(p) && !IsSymlink(p); }

        public static long Size(string p)
        {
            try { return new FileInfo(p).Length; }
            catch (Exception) { return 0; }
        }

        /// <summary>os.listdir(): names only, unsorted.</summary>
        public static List<string> ListDir(string p)
        {
            List<string> o = new List<string>();
            foreach (string e in Directory.GetFileSystemEntries(p)) o.Add(Path.GetFileName(e));
            return o;
        }

        public static List<string> ListDirOrEmpty(string p)
        {
            try { return ListDir(p); }
            catch (Exception) { return new List<string>(); }
        }

        /// <summary>os.path.join; "a/b" parts (zip names) become this system's separators.</summary>
        public static string Join(params string[] parts)
        {
            string o = "";
            foreach (string raw in parts)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string part = raw.Replace('/', Sep);
                if (o.Length == 0 || Path.IsPathRooted(part) && (part[0] != Sep || !IsWindows || part.StartsWith("" + Sep + Sep)))
                {
                    o = part;
                }
                else if (o[o.Length - 1] == Sep || o[o.Length - 1] == '/')
                {
                    o += part;
                }
                else
                {
                    o += Sep + part;
                }
            }
            return o;
        }

        public static string DirName(string p)
        {
            string d = Path.GetDirectoryName(p.TrimEnd(Sep, '/'));
            return d ?? p;
        }

        public static string BaseName(string p) { return Path.GetFileName(p.TrimEnd(Sep, '/')); }

        public static void Mkdirs(string p) { Directory.CreateDirectory(p); }

        /// <summary>Windows only: another program holding the file for a moment (Defender scanning what was just
        /// written, the search indexer, Explorer's preview) makes an open, rename or delete fail with a sharing
        /// violation. Python's own calls hit it rarely because they open with every sharing flag; here the same
        /// flags, plus up to 5 s of retries before the error counts.</summary>
        public static void Retry(Action op)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    op();
                    return;
                }
                catch (IOException e)
                {
                    if (!IsSharingViolation(e) || attempt >= 50) throw;
                }
                catch (UnauthorizedAccessException)
                {
                    // a file being deleted by a scanner reports access denied for a moment
                    if (!IsWindows || attempt >= 50) throw;
                }
                System.Threading.Thread.Sleep(100);
            }
        }

        public static bool IsSharingViolation(IOException e)
        {
            int code = e.HResult & 0xFFFF;
            return code == 32 || code == 33;  // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        }

        /// <summary>Open for reading, sharing as Python does (others may read, write and delete meanwhile).</summary>
        public static FileStream OpenRead(string p)
        {
            FileStream f = null;
            Retry(delegate { f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); });
            return f;
        }

        /// <summary>shutil.rmtree / unlink, whichever fits; missing is fine. Read-only and hidden flags (FAT)
        /// do not stop it.</summary>
        public static void Remove(string p)
        {
            if (IsDir(p) && !IsSymlink(p))
            {
                foreach (string e in Directory.GetFileSystemEntries(p)) Remove(e);
                ClearAttributes(p);
                Retry(delegate { Directory.Delete(p, false); });
            }
            else if (IsDir(p))
            {
                Retry(delegate { Directory.Delete(p, false); });
            }
            else if (Lexists(p))
            {
                ClearAttributes(p);
                Retry(delegate { File.Delete(p); });
            }
        }

        public static void TryRemove(string p)
        {
            try { Remove(p); }
            catch (Exception) { }
        }

        static void ClearAttributes(string p)
        {
            try
            {
                FileAttributes a = File.GetAttributes(p);
                FileAttributes keep = a & FileAttributes.Directory;
                if ((a & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                    File.SetAttributes(p, keep == 0 ? FileAttributes.Normal : keep);
            }
            catch (Exception) { }
        }

        public static byte[] ReadBytes(string p)
        {
            using (FileStream f = OpenRead(p))
            using (MemoryStream m = new MemoryStream())
            {
                f.CopyTo(m);
                return m.ToArray();
            }
        }

        static readonly Encoding Utf8Replacing = new UTF8Encoding(false, false);
        public static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);
        public static readonly Encoding Utf8 = new UTF8Encoding(false, false);

        /// <summary>read_text(encoding="utf-8", errors="replace").</summary>
        public static string ReadTextReplacing(string p) { return Utf8Replacing.GetString(ReadBytes(p)); }

        public static bool IsUtf8(byte[] b)
        {
            try { Utf8Strict.GetString(b); return true; }
            catch (Exception) { return false; }
        }

        /// <summary>The prefix of the temp file a write goes through. "._" names are what the card writer already
        /// ignores and sweeps (AppleDouble files), so a temp file left by a power cut is never taken for a card
        /// file and is cleaned on the next run.</summary>
        public const string TempPrefix = "._g80w_";

        // feature: card.copy_first
        /// <summary>Copy-first write: the bytes go to a temp file beside the target, are flushed to the device
        /// and read back; only a copy that reads back the same replaces the target (one rename), and the target
        /// is read back once more. A power cut leaves the old file or the new one, never half of either.</summary>
        public static void WritePlain(string p, byte[] data)
        {
            Mkdirs(DirName(p));
            string tmp = Join(DirName(p), TempPrefix + BaseName(p));
            TryRemove(tmp);
            WriteRaw(tmp, data);
            if (!SameBytes(tmp, data))
            {
                TryRemove(tmp);
                throw new ReadBackException(p, "the copy read back different");
            }
            if (File.Exists(p)) ClearAttributes(p);
            Replace(tmp, p);
            if (!SameBytes(p, data)) throw new ReadBackException(p, "read back different after it was put in place");
        }

        /// <summary>create, write, flush to the device (FlushFileBuffers), close.</summary>
        static void WriteRaw(string p, byte[] data)
        {
            FileStream fs = null;
            Retry(delegate { fs = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 65536); });
            using (fs)
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
            }
        }

        /// <summary>The file holds exactly these bytes.</summary>
        public static bool SameBytes(string p, byte[] want)
        {
            try
            {
                byte[] got = ReadBytes(p);
                if (got.Length != want.Length) return false;
                for (int i = 0; i < got.Length; i++) if (got[i] != want[i]) return false;
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        /// <summary>A file that was replaced only after its copy was checked; then the original goes.</summary>
        static void Replace(string tmp, string target)
        {
            if (IsWindows)
            {
                Retry(delegate { MoveFile(tmp, target, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH, "replace"); });
                return;
            }
            if (File.Exists(target)) File.Delete(target);
            File.Move(tmp, target);
        }

        // feature: card.copy_first
        /// <summary>Move by copying: the file is copied to its new place and read back there; only when the copy
        /// matches the original byte for byte is the original deleted. Never a bare rename or a cut-and-paste.</summary>
        public static void MoveVerified(string from, string to)
        {
            byte[] data = ReadBytes(from);
            WritePlain(to, data);
            if (!SameBytes(from, data)) throw new ReadBackException(from, "changed while it was copied");
            Remove(from);
            if (Lexists(from)) throw new IOException("could not remove " + from + " after copying it");
        }

        public static void WriteText(string p, string text) { WritePlain(p, Utf8.GetBytes(text)); }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool MoveFileExW(string from, string to, uint flags);
        const uint MOVEFILE_REPLACE_EXISTING = 1, MOVEFILE_COPY_ALLOWED = 2, MOVEFILE_WRITE_THROUGH = 8;

        static void MoveFile(string from, string to, uint flags, string what)
        {
            if (MoveFileExW(from, to, flags)) return;
            int err = Marshal.GetLastWin32Error();
            // the HResult carries the Win32 code, so Retry sees a sharing violation as one
            throw new IOException(what + " " + from + " -> " + to + ": " + new System.ComponentModel.Win32Exception(err).Message, unchecked((int)0x80070000) | err);
        }

        /// <summary>os.replace for a file, os.rename for a folder (the target folder must not exist).</summary>
        public static void Rename(string from, string to)
        {
            if (IsDir(from))
            {
                Retry(delegate { Directory.Move(from, to); });
                return;
            }
            if (IsWindows)
            {
                if (File.Exists(to)) ClearAttributes(to);
                Retry(delegate { MoveFile(from, to, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH, "rename"); });
                return;
            }
            if (File.Exists(to)) File.Delete(to);
            File.Move(from, to);
        }

        /// <summary>shutil.move for a file: rename, or copy and delete across volumes.</summary>
        public static void Move(string from, string to)
        {
            if (IsWindows)
            {
                if (File.Exists(to)) ClearAttributes(to);
                Retry(delegate { MoveFile(from, to, MOVEFILE_REPLACE_EXISTING | MOVEFILE_COPY_ALLOWED | MOVEFILE_WRITE_THROUGH, "move"); });
                return;
            }
            if (File.Exists(to)) File.Delete(to);
            File.Move(from, to);
        }

        public static string Home
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
        }

        public static string Documents
        {
            get
            {
                string d = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                return string.IsNullOrEmpty(d) ? Join(Home, "Documents") : d;
            }
        }

        public static string ExpandUser(string p)
        {
            if (p == "~") return Home;
            if (p.StartsWith("~/") || p.StartsWith("~\\")) return Join(Home, p.Substring(2));
            return p;
        }

        /// <summary>Path.resolve(strict=False): absolute and normalized (no trailing separator except a root).</summary>
        public static string Resolve(string p)
        {
            string full = Path.GetFullPath(ExpandUser(p));
            string root = Path.GetPathRoot(full);
            if (full.Length > root.Length) full = full.TrimEnd(Sep, '/');
            return full;
        }

        public static string Abspath(string p) { return Resolve(p); }

        /// <summary>True when child is folder or inside it.</summary>
        public static bool IsInside(string child, string folder)
        {
            string c = Resolve(child).TrimEnd(Sep, '/'), f = Resolve(folder).TrimEnd(Sep, '/');
            return string.Equals(c, f, PathComparison) || c.StartsWith(f + Sep, PathComparison);
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool GetDiskFreeSpaceExW(string dir, out ulong freeToCaller, out ulong total, out ulong totalFree);

        /// <summary>shutil.disk_usage: (total, free to this user).</summary>
        public static long[] DiskUsage(string p)
        {
            try
            {
                if (IsWindows)
                {
                    ulong free, total, totalFree;
                    string dir = p.EndsWith("\\") ? p : p + "\\";
                    if (GetDiskFreeSpaceExW(dir, out free, out total, out totalFree)) return new long[] { (long)total, (long)free };
                    return new long[] { 0, 0 };
                }
                // tests off Windows: the drive whose mount point is the longest prefix
                string full = Resolve(p);
                DriveInfo best = null;
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    string n = d.Name;
                    if (full.StartsWith(n, StringComparison.Ordinal) && (best == null || n.Length > best.Name.Length)) best = d;
                }
                if (best == null) return new long[] { 0, 0 };
                return new long[] { best.TotalSize, best.AvailableFreeSpace };
            }
            catch (Exception)
            {
                return new long[] { 0, 0 };
            }
        }

        /// <summary>os.walk(top) top-down, code-point order, links not followed. The visitor returns the
        /// dirnames to descend into (dirs[:] = ...).</summary>
        public delegate List<string> WalkVisitor(string dir, List<string> dirs, List<string> files);

        public static void Walk(string top, WalkVisitor visit)
        {
            List<string> names;
            try { names = Py.Sorted(ListDir(top)); }
            catch (Exception) { return; }
            List<string> dirs = new List<string>(), files = new List<string>();
            foreach (string n in names)
            {
                if (IsDir(Join(top, n))) dirs.Add(n);
                else files.Add(n);
            }
            List<string> descend = visit(top, dirs, files);
            foreach (string d in descend)
            {
                string full = Join(top, d);
                if (IsSymlink(full)) continue;
                Walk(full, visit);
            }
        }

        /// <summary>The path below root with "/" separators (zip names, report entries, manifests).</summary>
        public static string Rel(string root, string p)
        {
            string r = p.Substring(root.TrimEnd(Sep, '/').Length).TrimStart(Sep, '/');
            return r.Replace(Sep, '/');
        }

        public static string TempDir
        {
            get { return Path.GetTempPath(); }
        }

        // feature: apply.sync
        /// <summary>g80card.sync_volume(): every write here is already flushed to the device (WritePlain), and Windows has no
        /// unprivileged whole-system sync; kept so the steps read as in the reference.</summary>
        public static void SyncAll() { }
    }
}
