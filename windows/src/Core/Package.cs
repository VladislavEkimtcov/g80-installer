// .g80pkg reading, validation and packing (spec 90 section 1): g80card/pkg.py (mac: Package.swift).
using System;
using System.Collections.Generic;
using System.IO;

namespace G80Apps
{
    public sealed class PackageException : G80Exception
    {
        public PackageException(string m) : base(m) { }
    }

    public sealed class Semver : IComparable<Semver>
    {
        public readonly long Major, Minor, Patch;

        public Semver(long a, long b, long c) { Major = a; Minor = b; Patch = c; }

        public int CompareTo(Semver o)
        {
            if (Major != o.Major) return Major < o.Major ? -1 : 1;
            if (Minor != o.Minor) return Minor < o.Minor ? -1 : 1;
            if (Patch != o.Patch) return Patch < o.Patch ? -1 : 1;
            return 0;
        }

        public override string ToString() { return Major + "." + Minor + "." + Patch; }

        public static bool IsValid(object v)
        {
            string s = v as string;
            if (s == null || !Py.IsAscii(s)) return false;
            return Py.Matches("^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$", s) && !s.EndsWith("\n");
        }

        /// <summary>parse_semver: PackageException when invalid.</summary>
        public static Semver Parse(string s)
        {
            if (!IsValid(s)) throw new PackageException("invalid semver version: '" + s + "'");
            string[] p = s.Split('.');
            return new Semver(ParsePart(p[0]), ParsePart(p[1]), ParsePart(p[2]));
        }

        static long ParsePart(string x)
        {
            long n;
            return long.TryParse(x, out n) ? n : long.MaxValue;
        }

        /// <summary>Parse, or null when invalid.</summary>
        public static Semver Try(string s)
        {
            return s != null && IsValid(s) ? Parse(s) : null;
        }

        public static bool Less(Semver a, Semver b) { return a.CompareTo(b) < 0; }
    }

    public sealed class PackFile
    {
        public string Name;
        public byte[] Data;
        public bool Exec;
        public PackFile(string n, byte[] d, bool x) { Name = n; Data = d; Exec = x; }
    }

    public static class Package
    {
        public static readonly string[] AllowedMedia = { "sd", "usb" };
        public const int MaxCardPathLen = 200;

        public static bool IsValidAppId(object v)
        {
            string s = v as string;
            return s != null && Py.IsAscii(s) && Py.Matches("^[a-z][a-z0-9_]{0,30}$", s) && !s.EndsWith("\n");
        }

        public static bool IsSha256(object v)
        {
            string s = v as string;
            return s != null && Py.Matches("^[0-9a-f]{64}$", s) && !s.EndsWith("\n");
        }

        public static string CardPathForEntry(string type, string id, string entry)
        {
            string rel = entry.Substring("payload/".Length);
            if (type == "app") return "g80apps/" + id + "/" + rel;
            if (rel == "AppUpgrade") return "AppUpgrade";
            if (rel.StartsWith("installer/")) return "g80apps/.installer/" + rel.Substring("installer/".Length);
            return "g80apps/" + rel;
        }

        public static void ValidateEntryName(string name)
        {
            if (name.Length == 0) throw new PackageException("empty zip entry name");
            if (!Py.IsAscii(name)) throw new PackageException("non-ASCII entry name: '" + name + "'");
            if (name.Contains("\\")) throw new PackageException("backslash in entry name: '" + name + "'");
            if (name.StartsWith("/")) throw new PackageException("leading slash in entry name: '" + name + "'");
            string[] parts = name.Split('/');
            foreach (string p in parts)
                if (p.Length == 0) throw new PackageException("empty path component in entry name: '" + name + "'");
            foreach (string p in parts)
                if (p == ".." || p == ".") throw new PackageException("disallowed '.' or '..' component in entry name: '" + name + "'");
            foreach (string p in parts)
                if (p.StartsWith("._")) throw new PackageException("entry name component starts with '._': '" + name + "'");
            if (name == "package.json" || name == "icon.png") return;
            if (name.StartsWith("payload/") && name.Length > "payload/".Length) return;
            throw new PackageException("unexpected zip entry '" + name + "' (only package.json, icon.png, payload/ allowed)");
        }

        public static void ValidateZipInfo(ZipEntryInfo info)
        {
            ValidateEntryName(info.Filename);
            if (info.IsDir) throw new PackageException("directory entry not allowed: '" + info.Filename + "'");
            uint unixType = info.UnixMode & 0xF000;  // 0o170000
            if (unixType != 0 && unixType != 0x8000)
                throw new PackageException("non-regular file entry '" + info.Filename + "' (mode " + Convert.ToString(info.UnixMode, 8) + ")");
            if (unixType == 0 && (info.ExternalAttr & 0x10) != 0)
                throw new PackageException("directory attribute set on entry '" + info.Filename + "'");
        }

        static bool NonEmptyString(object v)
        {
            string s = v as string;
            return s != null && s.Trim().Length > 0;
        }

        public static Dictionary<string, object> ValidateMetadata(object raw)
        {
            Dictionary<string, object> meta = raw as Dictionary<string, object>;
            if (meta == null) throw new PackageException("package.json must be a JSON object");
            long? f = Json.IntValue(Json.Get(meta, "format"));
            if (f == null || f.Value != 1) throw new PackageException("package.json format must be 1, got " + Py.Str(Json.Get(meta, "format")));
            string type = Json.Str(meta, "type");
            if (type != "app" && type != "system") throw new PackageException("package.json type must be 'app' or 'system'");
            if (type == "app")
            {
                if (!IsValidAppId(Json.Get(meta, "id"))) throw new PackageException("invalid app id " + Py.Str(Json.Get(meta, "id")));
            }
            else if (Json.Str(meta, "id") != "g80.core")
            {
                throw new PackageException("system package id must be 'g80.core'");
            }
            if (!NonEmptyString(Json.Get(meta, "name"))) throw new PackageException("package.json name must be a non-empty string");
            if (!Semver.IsValid(Json.Get(meta, "version"))) throw new PackageException("package.json version must be MAJOR.MINOR.PATCH");
            long? sizeKb = Json.IntValue(Json.Get(meta, "size_kb"));
            if (sizeKb == null || sizeKb.Value < 0) throw new PackageException("package.json size_kb must be a non-negative integer");
            if (meta.ContainsKey("min_free_mb"))
            {
                long? mf = Json.IntValue(meta["min_free_mb"]);
                if (mf == null || mf.Value < 0) throw new PackageException("package.json min_free_mb must be a non-negative integer");
            }
            if (meta.ContainsKey("requires"))
            {
                Dictionary<string, object> req = meta["requires"] as Dictionary<string, object>;
                if (req == null) throw new PackageException("package.json requires must be an object");
                foreach (KeyValuePair<string, object> kv in req)
                {
                    string s = kv.Value as string;
                    if (s == null || !s.StartsWith(">=")) throw new PackageException("package.json requires entry '" + kv.Key + "' must use '>='");
                    Semver.Parse(s.Substring(2));
                }
            }
            if (meta.ContainsKey("cars") && Json.StringList(meta["cars"]) == null)
                throw new PackageException("package.json cars must be a list of strings");
            if (meta.ContainsKey("media"))
            {
                List<string> media = Json.StringList(meta["media"]);
                bool ok = media != null && media.Count > 0;
                if (ok) foreach (string m in media) if (Array.IndexOf(AllowedMedia, m) < 0) ok = false;
                if (!ok) throw new PackageException("package.json media must be a non-empty subset of ('sd', 'usb')");
            }
            foreach (string opt in new string[] { "description", "maintainer", "homepage" })
            {
                if (meta.ContainsKey(opt) && !(meta[opt] is string)) throw new PackageException("package.json " + opt + " must be a string");
            }
            Dictionary<string, object> files = Json.Obj(meta, "files");
            if (files == null) throw new PackageException("package.json files must be an object");
            foreach (KeyValuePair<string, object> kv in files)
            {
                if (!kv.Key.StartsWith("payload/") || kv.Key.Length <= "payload/".Length)
                    throw new PackageException("package.json files key must be 'payload/...', got '" + kv.Key + "'");
                if (!IsSha256(kv.Value)) throw new PackageException("package.json files['" + kv.Key + "'] must be a 64-char hex sha256");
            }
            return meta;
        }

        /// <summary>read_package / check_package: every spec 90 section 1 rule; returns package.json.</summary>
        public static Dictionary<string, object> Read(string path)
        {
            if (!FS.IsFile(path)) throw new PackageException("package not found: " + path);
            ZipReader zip;
            try { zip = new ZipReader(path); }
            catch (Exception e) { throw new PackageException("cannot open zip " + path + ": " + e.Message); }
            HashSet<string> seen = new HashSet<string>();
            List<ZipEntryInfo> payload = new List<ZipEntryInfo>();
            bool hasPkgJson = false;
            foreach (ZipEntryInfo info in zip.Entries)
            {
                if (seen.Contains(info.Filename)) throw new PackageException("duplicate zip entry: '" + info.Filename + "'");
                seen.Add(info.Filename);
                ValidateZipInfo(info);
                if (info.Filename == "package.json") hasPkgJson = true;
                else if (info.Filename.StartsWith("payload/")) payload.Add(info);
            }
            if (!hasPkgJson) throw new PackageException("missing package.json");
            object metaRaw;
            try
            {
                byte[] d = zip.Read("package.json");
                if (!FS.IsUtf8(d)) throw new PackageException("invalid package.json: not UTF-8");
                metaRaw = Json.Parse(d);
            }
            catch (PackageException) { throw; }
            catch (Exception e) { throw new PackageException("invalid package.json: " + e.Message); }
            Dictionary<string, object> meta = ValidateMetadata(metaRaw);
            string type = (string)meta["type"], id = (string)meta["id"];
            Dictionary<string, object> files = (Dictionary<string, object>)meta["files"];
            HashSet<string> zipNames = new HashSet<string>();
            foreach (ZipEntryInfo i in payload) zipNames.Add(i.Filename);
            HashSet<string> listed = new HashSet<string>(files.Keys);
            if (!zipNames.SetEquals(listed))
            {
                List<string> missing = new List<string>(listed);
                missing.RemoveAll(zipNames.Contains);
                List<string> unlisted = new List<string>(zipNames);
                unlisted.RemoveAll(listed.Contains);
                throw new PackageException("payload/files mismatch: missing_in_zip=" + Repr(Py.Sorted(missing), 3) + ", unlisted=" + Repr(Py.Sorted(unlisted), 3));
            }
            foreach (ZipEntryInfo info in payload)
            {
                string cardPath = CardPathForEntry(type, id, info.Filename);
                if (cardPath.Length >= MaxCardPathLen)
                    throw new PackageException("card path exceeds " + (MaxCardPathLen - 1) + " chars (" + cardPath.Length + "): '" + cardPath + "'");
                byte[] data;
                try { data = zip.Read(info); }
                catch (Exception e) { throw new PackageException("cannot read '" + info.Filename + "': " + e.Message); }
                string digest = Hash.Sha256Hex(data);
                if (digest != (string)files[info.Filename])
                    throw new PackageException("sha256 mismatch for '" + info.Filename + "': expected " + files[info.Filename] + ", got " + digest);
            }
            if (seen.Contains("icon.png"))
            {
                try { zip.Read("icon.png"); }
                catch (Exception e) { throw new PackageException("cannot read icon.png: " + e.Message); }
            }
            return meta;
        }

        static string Repr(List<string> l, int max)
        {
            List<string> o = new List<string>();
            for (int i = 0; i < l.Count && i < max; i++) o.Add("'" + l[i] + "'");
            return "[" + string.Join(", ", o) + "]";
        }

        public static Dictionary<string, object> Check(string path) { return Read(path); }

        /// <summary>write_reproducible_zip: sorted entries, 1980-01-01, 0o100755/0o100644, atomic.</summary>
        public static void WriteReproducibleZip(string outPath, List<PackFile> entries)
        {
            List<PackFile> sorted = new List<PackFile>(entries);
            sorted.Sort(delegate (PackFile a, PackFile b) { return Py.CodePointCompare(a.Name, b.Name); });
            ZipWriter w = new ZipWriter();
            foreach (PackFile e in sorted) w.Add(e.Name, e.Data, e.Exec ? 0x81EDu : 0x81A4u);
            string tmp = FS.Join(FS.DirName(outPath), ".g80pkg." + System.Diagnostics.Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
            FS.WritePlain(tmp, w.Finish());
            try { FS.Rename(tmp, outPath); }
            catch (Exception)
            {
                FS.TryRemove(tmp);
                throw;
            }
        }

        /// <summary>pack_app's file filter: no obj/, *.dSYM, dot dirs, root save/, *.o, dot files, links. Exec is
        /// false here: FAT and Windows keep no executable bit (the car's mount makes them runnable).</summary>
        public static List<Pair<string, string>> CollectAppFiles(string buildDir)
        {
            List<Pair<string, string>> results = new List<Pair<string, string>>();
            string root = buildDir.TrimEnd(FS.Sep, '/');
            FS.Walk(root, delegate (string dir, List<string> dirs, List<string> files)
            {
                string relRoot = string.Equals(dir, root, StringComparison.Ordinal) ? "" : FS.Rel(root, dir);
                List<string> kept = new List<string>();
                foreach (string d in dirs)
                {
                    if (FS.IsSymlink(FS.Join(dir, d))) continue;
                    if (d == "obj" || d.EndsWith(".dSYM") || d.StartsWith(".")) continue;
                    if (relRoot.Length == 0 && d == "save") continue;
                    kept.Add(d);
                }
                foreach (string f in files)
                {
                    string full = FS.Join(dir, f);
                    if (!FS.IsRegularNoFollow(full)) continue;
                    if (f.EndsWith(".o") || f.StartsWith(".")) continue;
                    results.Add(new Pair<string, string>(relRoot.Length == 0 ? f : relRoot + "/" + f, full));
                }
                return kept;
            });
            results.Sort(delegate (Pair<string, string> a, Pair<string, string> b) { return Py.CodePointCompare(a.First, b.First); });
            return results;
        }

        /// <summary>pack_app with no overrides but the version (the installer packs apps it keeps on a card during
        /// a restore).</summary>
        public static Dictionary<string, object> PackApp(string buildDir, string outPath, string versionOverride)
        {
            if (!FS.IsDir(buildDir)) throw new PackageException("app build directory does not exist: " + buildDir);
            string appJsonPath = FS.Join(buildDir, "app.json");
            if (!FS.IsFile(appJsonPath) || FS.IsSymlink(appJsonPath)) throw new PackageException("missing app.json in " + buildDir);
            Dictionary<string, object> appMeta;
            try { appMeta = Json.Parse(FS.ReadBytes(appJsonPath)) as Dictionary<string, object>; }
            catch (Exception) { appMeta = null; }
            if (appMeta == null) throw new PackageException("invalid app.json in " + buildDir);
            if (!IsValidAppId(Json.Get(appMeta, "id"))) throw new PackageException("invalid app id in app.json");
            string appId = (string)appMeta["id"];
            if (!NonEmptyString(Json.Get(appMeta, "name"))) throw new PackageException("app.json must have a non-empty string 'name'");
            string appName = (string)appMeta["name"];
            string version;
            object rawV = Json.Get(appMeta, "version");
            if (versionOverride != null)
            {
                if (!Semver.IsValid(versionOverride)) throw new PackageException("invalid --version '" + versionOverride + "' (expected MAJOR.MINOR.PATCH)");
                version = versionOverride;
            }
            else if (rawV == null)
            {
                version = "0.0.0";
            }
            else if (Json.IsInt(rawV) && Json.IntValue(rawV).Value >= 0)
            {
                version = Json.IntValue(rawV).Value + ".0.0";
            }
            else if (rawV is string && Semver.IsValid(rawV))
            {
                version = (string)rawV;
            }
            else
            {
                throw new PackageException("unsupported version in app.json");
            }
            List<string> media = new List<string>(AllowedMedia);
            if (appMeta.ContainsKey("media"))
            {
                List<object> m = appMeta["media"] as List<object>;
                if (m == null) throw new PackageException("app.json media must be a list");
                media = new List<string>();
                foreach (object x in m) media.Add(Py.Str(x));
            }
            bool mediaOk = media.Count > 0;
            foreach (string x in media) if (Array.IndexOf(AllowedMedia, x) < 0) mediaOk = false;
            if (!mediaOk) throw new PackageException("invalid media (allowed: sd, usb)");
            List<string> cars = new List<string>();
            if (appMeta.ContainsKey("cars"))
            {
                cars = Json.StringList(appMeta["cars"]);
                if (cars == null) throw new PackageException("app.json cars must be a list of strings");
            }
            long minFree = 0;
            if (appMeta.ContainsKey("min_free_mb") && appMeta["min_free_mb"] != null)
            {
                object raw = appMeta["min_free_mb"];
                if (!Json.IsNumber(raw) || Json.NumberValue(raw) < 0) throw new PackageException("invalid min_free_mb in app.json");
                minFree = (long)Json.NumberValue(raw);
            }
            List<Pair<string, string>> collected = CollectAppFiles(buildDir);
            if (collected.Count == 0) throw new PackageException("no files found to pack in " + buildDir);
            Dictionary<string, object> files = new Dictionary<string, object>();
            List<PackFile> entries = new List<PackFile>();
            long total = 0;
            foreach (Pair<string, string> c in collected)
            {
                string arc = "payload/" + c.First;
                ValidateEntryName(arc);
                string cp = CardPathForEntry("app", appId, arc);
                if (cp.Length >= MaxCardPathLen) throw new PackageException("card path too long (" + cp.Length + " >= " + MaxCardPathLen + "): '" + cp + "'");
                byte[] data = FS.ReadBytes(c.Second);
                total += data.Length;
                files[arc] = Hash.Sha256Hex(data);
                entries.Add(new PackFile(arc, data, false));
            }
            string icon = FS.Join(buildDir, "data", "icon.png");
            if (FS.IsRegularNoFollow(icon)) entries.Add(new PackFile("icon.png", FS.ReadBytes(icon), false));
            List<object> carsO = new List<object>(), mediaO = new List<object>();
            foreach (string x in cars) carsO.Add(x);
            foreach (string x in media) mediaO.Add(x);
            Dictionary<string, object> meta = new Dictionary<string, object>();
            meta["format"] = 1L;
            meta["id"] = appId;
            meta["name"] = appName;
            meta["version"] = version;
            meta["type"] = "app";
            meta["cars"] = carsO;
            meta["media"] = mediaO;
            meta["size_kb"] = (total + 1023) / 1024;
            meta["min_free_mb"] = minFree;
            meta["files"] = files;
            if (appMeta.ContainsKey("requires")) meta["requires"] = appMeta["requires"];
            foreach (string opt in new string[] { "description", "maintainer", "homepage" })
            {
                string s = Json.Str(appMeta, opt);
                if (s != null) meta[opt] = s;
            }
            ValidateMetadata(meta);
            entries.Add(new PackFile("package.json", FS.Utf8.GetBytes(Json.DumpsPython(meta) + "\n"), false));
            WriteReproducibleZip(outPath, entries);
            return Check(outPath);
        }
    }
}
