// Package sources: fetch, minisign verify, TOFU pinning (spec 91): g80installer/sources.py (mac: Sources.swift).
// sources.json is the same file, in the same folder (%APPDATA%\G80 Apps), as the reference writes on Windows.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using G80Apps.Crypto;

namespace G80Apps
{
    public sealed class SourceException : G80Exception
    {
        public SourceException(string m) : base(m) { }
    }

    public sealed class Source
    {
        public string Url;
        public string Name;
        public string PubkeyText;
        public bool Pinned;
        public string KeyId;
        public bool IsDefault;
    }

    public static class Config
    {
        /// <summary>get_config_dir on win32: %APPDATA%\G80 Apps.</summary>
        public static string DefaultDir
        {
            get
            {
                string appdata = Environment.GetEnvironmentVariable("APPDATA");
                string b = string.IsNullOrEmpty(appdata) ? FS.Join(FS.Home, "AppData", "Roaming") : appdata;
                return FS.Join(b, "G80 Apps");
            }
        }
    }

    /// <summary>Files built into the exe (spec/texts.json, g80installer/keys/default.pub).</summary>
    public static class Resources
    {
        public static string Text(string name)
        {
            Assembly a = Assembly.GetExecutingAssembly();
            using (Stream s = a.GetManifestResourceStream(name))
            {
                if (s == null) return null;
                using (MemoryStream m = new MemoryStream())
                {
                    s.CopyTo(m);
                    return FS.Utf8.GetString(m.ToArray());
                }
            }
        }
    }

    // feature: sources.default, sources.tofu
    public static class Sources
    {
        public const string DefaultUrl = "https://VladislavEkimtcov.github.io/g80-source/";
        public const string DefaultName = "G80 Apps";
        public const int MaxIndexBytes = 1024 * 1024;
        public const int TimeoutMs = 15000;
        public const string PlaceholderMarker = "the default source has no key yet";

        /// <summary>The key built into the exe; G80_DEFAULT_PUBKEY_FILE replaces it, as in the reference (tests stay
        /// off the network that way).</summary>
        public static string LoadDefaultPubkey()
        {
            string text = null;
            string o = Environment.GetEnvironmentVariable("G80_DEFAULT_PUBKEY_FILE");
            if (!string.IsNullOrEmpty(o))
            {
                if (FS.IsFile(o)) text = FS.ReadTextReplacing(o);
            }
            else
            {
                text = Resources.Text("default.pub");
            }
            if (text == null || text.Contains(PlaceholderMarker) || text.Trim().Length == 0) throw new SourceException(PlaceholderMarker);
            int lines = 0;
            foreach (string l in Py.SplitLines(text))
            {
                string t = l.Trim();
                if (t.Length > 0 && !t.StartsWith("#")) lines++;
            }
            if (lines < 2) throw new SourceException(PlaceholderMarker);
            try { Minisign.ParsePublicKey(text); }
            catch (Exception e) { throw new SourceException("invalid default public key: " + e.Message); }
            return text;
        }

        public static string Normalize(string raw0)
        {
            string raw = raw0.Trim();
            if (raw.StartsWith("https://") || raw.StartsWith("http://") || raw.StartsWith("file://"))
            {
                if (raw.EndsWith("/index.json")) raw = raw.Substring(0, raw.Length - "index.json".Length);
                if (!raw.EndsWith("/")) raw += "/";
                return raw;
            }
            try { return FS.Resolve(raw); }
            catch (Exception) { return raw; }
        }

        /// <summary>What two source addresses are compared by: normalized, scheme and host in lower case (host names
        /// ignore case), so a lower-case spelling of the default source is the default source (source_key).</summary>
        public static string Key(string raw)
        {
            string norm = Normalize(raw);
            int sep = norm.IndexOf("://", StringComparison.Ordinal);
            if (norm.StartsWith("file://") || sep < 0) return norm;
            if (!Py.Matches("^[A-Za-z][A-Za-z0-9+.-]*$", norm.Substring(0, sep))) return norm;
            string rest = norm.Substring(sep + 3);
            int hostEnd = rest.IndexOf('/');
            if (hostEnd < 0) hostEnd = rest.Length;
            return norm.Substring(0, sep + 3).ToLowerInvariant() + rest.Substring(0, hostEnd).ToLowerInvariant() + rest.Substring(hostEnd);
        }

        public static bool IsDefault(string raw) { return Key(raw) == Key(DefaultUrl); }

        public static string LocalDir(string source)
        {
            if (source.StartsWith("file://"))
            {
                try { return new Uri(source).LocalPath; }
                catch (Exception) { return Uri.UnescapeDataString(source.Substring("file://".Length)); }
            }
            if (!source.StartsWith("http://") && !source.StartsWith("https://")) return source;
            return null;
        }

        public static byte[] ReadBoundedFile(string path, long maxBytes)
        {
            if (!FS.IsFile(path)) throw new SourceException("file not found: " + path);
            long size = FS.Size(path);
            if (size > maxBytes) throw new SourceException("file " + path + " exceeds " + maxBytes + " byte limit (" + size + " bytes)");
            return FS.ReadBytes(path);
        }

        public static byte[] FetchRelative(string source, string rel, long maxBytes)
        {
            string d = LocalDir(source);
            if (d != null) return ReadBoundedFile(FS.Join(d, rel), maxBytes);
            if (source.StartsWith("https://"))
            {
                string target;
                try { target = new Uri(new Uri(source), rel).AbsoluteUri; }
                catch (Exception) { target = source + rel; }
                try { return Http.Get(target, maxBytes, TimeoutMs); }
                catch (HttpException e) { throw new SourceException(e.Message); }
            }
            throw new SourceException("unsupported source URL (only https://, file://, or local folders allowed): " + source);
        }

        public static string DiscoverPubkey(string source)
        {
            string d = LocalDir(source);
            if (d != null)
            {
                foreach (string c in new string[] { "key.pub", "g80-source.pub", "test.pub" })
                    if (FS.IsFile(FS.Join(d, c))) return FS.ReadTextReplacing(FS.Join(d, c));
                List<string> pubs = new List<string>();
                foreach (string n in FS.ListDirOrEmpty(d)) if (n.EndsWith(".pub")) pubs.Add(n);
                if (pubs.Count == 1) return FS.ReadTextReplacing(FS.Join(d, pubs[0]));
                throw new SourceException("no public key (.pub) found in " + d);
            }
            foreach (string c in new string[] { "key.pub", "g80-source.pub" })
            {
                try
                {
                    byte[] raw = FetchRelative(source, c, 16384);
                    if (FS.IsUtf8(raw)) return FS.Utf8.GetString(raw);
                }
                catch (Exception) { }
            }
            throw new SourceException("no public key found at " + source + " (provide a .pub key)");
        }

        public static string SourcesFile(string configDir) { return FS.Join(configDir, "sources.json"); }

        public static List<Dictionary<string, object>> LoadPinned(string configDir)
        {
            string sf = SourcesFile(configDir);
            List<Dictionary<string, object>> o = new List<Dictionary<string, object>>();
            if (!FS.IsFile(sf)) return o;
            object parsed;
            try { parsed = Json.Parse(FS.ReadBytes(sf)); }
            catch (Exception e) { throw new SourceException("corrupt sources config " + sf + ": " + e.Message); }
            List<object> list = parsed as List<object>;
            if (list == null) throw new SourceException("corrupt sources config " + sf + ": expected JSON list");
            foreach (object x in list) if (x is Dictionary<string, object>) o.Add((Dictionary<string, object>)x);
            return o;
        }

        public static void SavePinned(List<Dictionary<string, object>> records, string configDir)
        {
            string sf = SourcesFile(configDir);
            FS.Mkdirs(configDir);
            string tmp = FS.Join(configDir, "sources.tmp");
            FS.WriteText(tmp, Json.DumpsPython(records) + "\n");
            FS.Rename(tmp, sf);
        }

        public static Source DefaultSource()
        {
            Source s = new Source();
            s.Url = DefaultUrl;
            s.Name = DefaultName;
            s.Pinned = true;
            s.IsDefault = true;
            try
            {
                s.PubkeyText = LoadDefaultPubkey();
                s.KeyId = Minisign.ParsePublicKey(s.PubkeyText).KeyIdHex;
            }
            catch (Exception)
            {
                s.PubkeyText = null;
                s.KeyId = null;
            }
            return s;
        }

        public static List<Source> List(string configDir)
        {
            List<Source> o = new List<Source> { DefaultSource() };
            List<Dictionary<string, object>> recs;
            try { recs = LoadPinned(configDir); }
            catch (Exception) { recs = new List<Dictionary<string, object>>(); }
            foreach (Dictionary<string, object> rec in recs)
            {
                string url = Json.Str(rec, "url");
                if (string.IsNullOrEmpty(url)) continue;
                Source s = new Source();
                s.Url = url;
                s.Name = Json.Str(rec, "name") ?? url;
                s.PubkeyText = Json.Str(rec, "pubkey_text");
                s.Pinned = true;
                s.KeyId = Json.Str(rec, "key_id");
                o.Add(s);
            }
            return o;
        }

        public static Dictionary<string, object> FindPinned(string url, List<Dictionary<string, object>> records)
        {
            string k = Key(url);
            foreach (Dictionary<string, object> r in records)
            {
                string u = Json.Str(r, "url");
                if (u != null && Key(u) == k) return r;
            }
            return null;
        }

        static Source Made(string url, string name, string pub, string kid)
        {
            Source s = new Source();
            s.Url = url;
            s.Name = name;
            s.PubkeyText = pub;
            s.Pinned = true;
            s.KeyId = kid;
            return s;
        }

        /// <summary>The same signing key, whatever the comment line and line ends of the two .pub texts say
        /// (_same_key).</summary>
        public static bool SameKey(string a, string b)
        {
            if (a == null || b == null) return false;
            try
            {
                MinisignPublicKey ka = Minisign.ParsePublicKey(a), kb = Minisign.ParsePublicKey(b);
                return ka.KeyIdHex == kb.KeyIdHex && Bytes.Hex(ka.PublicKey) == Bytes.Hex(kb.PublicKey);
            }
            catch (Exception) { return false; }
        }

        public static Source Pin(string url, string name, string pubkey, string configDir)
        {
            string kid = Minisign.ParsePublicKey(pubkey).KeyIdHex;
            List<Dictionary<string, object>> records = LoadPinned(configDir);
            Dictionary<string, object> ex = FindPinned(url, records);
            if (ex != null)
            {
                if (!SameKey(Json.Str(ex, "pubkey_text"), pubkey))
                    throw new SourceException("key mismatch for pinned source " + url + ": pinned key " + Json.Str(ex, "key_id") + ", got " + kid);
                return Made(url, Json.Str(ex, "name") ?? name, pubkey, kid);
            }
            Dictionary<string, object> rec = new Dictionary<string, object>();
            rec["url"] = url;
            rec["name"] = name;
            rec["key_id"] = kid;
            rec["pubkey_text"] = pubkey;
            records.Add(rec);
            SavePinned(records, configDir);
            return Made(url, name, pubkey, kid);
        }

        public static Dictionary<string, object> VerifyIndex(string url, string pub)
        {
            byte[] idx = FetchRelative(url, "index.json", MaxIndexBytes);
            byte[] sig = FetchRelative(url, "index.json.minisig", MaxIndexBytes);
            if (!FS.IsUtf8(sig)) throw new SourceException("source verification failed for " + url + ": signature is not UTF-8");
            try
            {
                return SourceIndex.VerifyAndParse(idx, FS.Utf8.GetString(sig), pub);
            }
            catch (Exception e)
            {
                throw new SourceException("source verification failed for " + url + ": " + e.Message);
            }
        }

        /// <summary>add_source: TOFU, the index verified before the key is pinned.</summary>
        public static Source Add(string url0, string pubkey, string name, string configDir)
        {
            string url = Normalize(url0);
            if (IsDefault(url)) throw new SourceException("cannot override the built-in default source");
            List<Dictionary<string, object>> records = LoadPinned(configDir);
            Dictionary<string, object> existing = FindPinned(url, records);
            string pub = pubkey;
            if (pub == null) pub = existing != null && Json.Str(existing, "pubkey_text") != null ? Json.Str(existing, "pubkey_text") : DiscoverPubkey(url);
            MinisignPublicKey pk;
            try { pk = Minisign.ParsePublicKey(pub); }
            catch (Exception e) { throw new SourceException("invalid public key: " + e.Message); }
            if (existing != null && !SameKey(Json.Str(existing, "pubkey_text"), pub))
                throw new SourceException("refusing key change for pinned source " + url + " (pinned " + Json.Str(existing, "key_id") + ", got " + pk.KeyIdHex + ")");
            Dictionary<string, object> parsed = VerifyIndex(url, pub);
            return Pin(url, name ?? Json.Str(parsed, "name") ?? url, pub, configDir);
        }

        public static bool Remove(string url0, string configDir)
        {
            string url = Normalize(url0);
            if (IsDefault(url)) throw new SourceException("cannot remove the default source");
            List<Dictionary<string, object>> records = LoadPinned(configDir);
            string k = Key(url);
            List<Dictionary<string, object>> kept = records.FindAll(delegate (Dictionary<string, object> r)
            {
                string u = Json.Str(r, "url");
                return u == null || Key(u) != k;
            });
            if (kept.Count == records.Count) return false;
            SavePinned(kept, configDir);
            return true;
        }

        // feature: sources.third_party
        /// <summary>fetch_listed: community.json, signed with the default source's key. source (a dev override)
        /// replaces the default source, with the key found there.</summary>
        public static List<ListedSource> FetchListed(string source)
        {
            string at = DefaultUrl;
            string pub;
            if (source != null && !IsDefault(source))
            {
                at = Normalize(source);
                pub = DiscoverPubkey(at);
            }
            else
            {
                pub = LoadDefaultPubkey();
            }
            byte[] data = FetchRelative(at, "community.json", MaxIndexBytes);
            byte[] sig = FetchRelative(at, "community.json.minisig", MaxIndexBytes);
            try { return SourceList.VerifyAndParse(data, FS.Utf8.GetString(sig), pub); }
            catch (Exception e) { throw new SourceException("list verification failed for " + at + ": " + e.Message); }
        }

        // feature: sources.first_wins
        /// <summary>package_owners: which index each package id comes from, the first that lists it (spec 91
        /// section 6).</summary>
        public static Dictionary<string, int> PackageOwners(List<Dictionary<string, object>> indexes)
        {
            Dictionary<string, int> owners = new Dictionary<string, int>();
            for (int pos = 0; pos < indexes.Count; pos++)
                foreach (Dictionary<string, object> pkg in SourceIndex.Packages(indexes[pos]))
                {
                    string id = Json.Str(pkg, "id") ?? "";
                    if (!owners.ContainsKey(id)) owners[id] = pos;
                }
            return owners;
        }

        /// <summary>fetch(): verify and parse a source's index. A pinned source refuses any other key.</summary>
        public static Dictionary<string, object> Fetch(Source source, string urlIn, string configDir, string pubkey,
                                                       bool allowTofu, bool pinOnTofu)
        {
            string url;
            bool isDefault;
            string pinnedPub = null;
            if (source != null)
            {
                url = Normalize(source.Url);
                isDefault = source.IsDefault || IsDefault(url);
                pinnedPub = source.Pinned ? source.PubkeyText : null;
            }
            else
            {
                url = Normalize(urlIn ?? "");
                isDefault = IsDefault(url);
            }
            string verifyPub;
            bool alreadyPinned = true;
            if (isDefault)
            {
                verifyPub = LoadDefaultPubkey();
            }
            else
            {
                Dictionary<string, object> ex = FindPinned(url, LoadPinned(configDir));
                string exPub = Json.Str(ex, "pubkey_text");
                if (ex != null && exPub != null)
                {
                    verifyPub = exPub;
                    if (pubkey != null)
                    {
                        string kid;
                        try { kid = Minisign.ParsePublicKey(pubkey).KeyIdHex; }
                        catch (Exception e) { throw new SourceException("invalid public key: " + e.Message); }
                        if (!SameKey(exPub, pubkey))
                            throw new SourceException("refusing key change for pinned source " + url + " (pinned " + Json.Str(ex, "key_id") + ", got " + kid + ")");
                    }
                }
                else if (pinnedPub != null)
                {
                    verifyPub = pinnedPub;
                }
                else if (allowTofu)
                {
                    verifyPub = pubkey ?? DiscoverPubkey(url);
                    alreadyPinned = false;
                }
                else
                {
                    throw new SourceException("source " + url + " has no pinned public key");
                }
            }
            Dictionary<string, object> parsed = VerifyIndex(url, verifyPub);
            if (!alreadyPinned && pinOnTofu) Pin(url, Json.Str(parsed, "name") ?? url, verifyPub, configDir);
            return parsed;
        }

        /// <summary>{ index, folder } for a local source folder (not pinned).</summary>
        public static Pair<Dictionary<string, object>, string> FetchLocalFolder(string folder, string configDir)
        {
            string p = FS.Resolve(folder);
            if (!FS.IsDir(p)) throw new SourceException("local source folder does not exist: " + folder);
            string pub = DiscoverPubkey(p);
            return new Pair<Dictionary<string, object>, string>(Fetch(null, p, configDir, pub, true, false), p);
        }
    }

    public sealed class DownloadException : G80Exception
    {
        public DownloadException(string m) : base(m) { }
    }

    // feature: download.verify
    public static class Download
    {
        public const long MaxOverhead = 1024 * 1024;
        public const int TimeoutMs = 30000;

        sealed class Entry
        {
            public string Id, Version, Type, Url, Sha;
            public long Size;
        }

        static Entry Validate(Dictionary<string, object> e)
        {
            Entry v = new Entry();
            v.Id = Json.Str(e, "id");
            if (string.IsNullOrEmpty(v.Id)) throw new DownloadException("index entry missing valid 'id'");
            v.Version = Json.Str(e, "version");
            if (string.IsNullOrEmpty(v.Version)) throw new DownloadException("index entry missing valid 'version'");
            v.Type = Json.Str(e, "type");
            if (v.Type != "app" && v.Type != "system") throw new DownloadException("index entry invalid 'type'");
            v.Url = Json.Str(e, "url");
            if (string.IsNullOrEmpty(v.Url)) throw new DownloadException("index entry missing 'url'");
            v.Sha = Json.Str(e, "sha256");
            if (v.Sha == null || v.Sha.Length != 64) throw new DownloadException("index entry missing valid 64-char 'sha256'");
            long? n = Json.IntValue(Json.Get(e, "size"));
            if (n == null || n.Value <= 0) throw new DownloadException("index entry invalid 'size'");
            v.Size = n.Value;
            return v;
        }

        public static void VerifyFile(string path, Dictionary<string, object> e)
        {
            Entry v = Validate(e);
            long size = FS.Size(path);
            if (size != v.Size)
                throw new DownloadException("size mismatch for " + v.Id + " " + v.Version + ": expected " + v.Size + " bytes, got " + size);
            string sha = Hash.Sha256File(path);
            if (sha != v.Sha) throw new DownloadException("sha256 mismatch for " + v.Id + " " + v.Version + ": expected " + v.Sha + ", got " + sha);
            Dictionary<string, object> meta;
            try { meta = Package.Check(path); }
            catch (Exception ex) { throw new DownloadException("package validation failed for " + v.Id + " " + v.Version + ": " + ex.Message); }
            if (Json.Str(meta, "id") != v.Id || Json.Str(meta, "version") != v.Version || Json.Str(meta, "type") != v.Type)
                throw new DownloadException("package.json mismatch for " + v.Id + " " + v.Version);
        }

        static string UrlFileName(string url)
        {
            try { return FS.BaseName(Uri.UnescapeDataString(new Uri(url).AbsolutePath)); }
            catch (Exception) { return FS.BaseName(url); }
        }

        /// <summary>get(): the cached copy if it still verifies, else download (or copy from a local source) and
        /// verify.</summary>
        public static string Get(Dictionary<string, object> e, string cacheDir, string localDir)
        {
            Entry v = Validate(e);
            FS.Mkdirs(cacheDir);
            string cached = FS.Join(cacheDir, v.Sha + ".g80pkg");
            if (FS.IsFile(cached))
            {
                try
                {
                    VerifyFile(cached, e);
                    return cached;
                }
                catch (Exception)
                {
                    FS.TryRemove(cached);
                }
            }
            long maxBytes = v.Size + MaxOverhead;
            string tmp = FS.Join(cacheDir, ".tmp_" + v.Sha + "_" + System.Diagnostics.Process.GetCurrentProcess().Id + ".g80pkg");
            try
            {
                string local = null;
                if (localDir != null)
                {
                    string cand = FS.Join(localDir, UrlFileName(v.Url));
                    if (FS.IsFile(cand)) local = cand;
                }
                else if (v.Url.StartsWith("file://"))
                {
                    local = Sources.LocalDir(v.Url);
                }
                if (local != null)
                {
                    if (FS.Size(local) > maxBytes) throw new DownloadException("local package " + local + " exceeds size cap (" + maxBytes + " bytes)");
                    FS.WritePlain(tmp, FS.ReadBytes(local));
                }
                else
                {
                    if (!v.Url.StartsWith("https://")) throw new DownloadException("refusing non-HTTPS package URL for " + v.Id + ": '" + v.Url + "'");
                    try { Http.Download(v.Url, tmp, maxBytes, TimeoutMs); }
                    catch (HttpException ex) { throw new DownloadException(ex.Message); }
                }
                VerifyFile(tmp, e);
                FS.Rename(tmp, cached);
                return cached;
            }
            catch (Exception)
            {
                FS.TryRemove(tmp);
                throw;
            }
        }
    }
}
