// Source index parsing and validation (spec 91 section 2): g80card/index.py (mac: Index.swift).
using System;
using System.Collections.Generic;
using System.Globalization;
using G80Apps.Crypto;

namespace G80Apps
{
    public sealed class IndexException : G80Exception
    {
        public IndexException(string m) : base(m) { }
    }

    /// <summary>An entry of the default source's list of third-party sources (spec 91 section 5).</summary>
    public sealed class ListedSource
    {
        public string Url;
        public string Name;
        public string Maintainer;
        public string Repo;
        public string Description;
        public string PubkeyText;
    }

    // feature: sources.third_party
    /// <summary>community.json: g80card/community.py. One bad entry refuses the whole list, as in index.json.</summary>
    public static class SourceList
    {
        static string Text(Dictionary<string, object> e, string field, int limit, string at)
        {
            string s = Json.Str(e, field);
            if (s == null || s.Trim().Length == 0) throw new IndexException(at + "." + field + "': must be a non-empty string");
            int n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] < 32 || s[i] == 127) throw new IndexException(at + "." + field + "': on one line");
                if (!char.IsLowSurrogate(s[i])) n++;
            }
            if (n > limit) throw new IndexException(at + "." + field + "': at most " + limit + " characters");
            return s;
        }

        public static List<ListedSource> Parse(byte[] data)
        {
            Dictionary<string, object> obj;
            try { obj = Json.ParseObject(data); }
            catch (Exception ex) { throw new IndexException("rule 'json': invalid JSON: " + ex.Message); }
            if (obj == null) throw new IndexException("rule 'json': the list must be a JSON object");
            long? f = Json.IntValue(Json.Get(obj, "format"));
            if (f == null) throw new IndexException("rule 'format': must be integer 1");
            if (f.Value != 1) throw new IndexException("rule 'format': this list needs a newer installer (format " + f.Value + ")");
            SourceIndex.ValidateUtcTimestamp(Json.Get(obj, "updated"));
            List<object> entries = Json.List(obj, "sources");
            if (entries == null) throw new IndexException("rule 'sources': must be a list");
            HashSet<string> seen = new HashSet<string>();
            List<ListedSource> o = new List<ListedSource>();
            for (int i = 0; i < entries.Count; i++)
            {
                string at = "rule 'sources[" + i + "]";
                Dictionary<string, object> e = entries[i] as Dictionary<string, object>;
                if (e == null) throw new IndexException(at + "': entry must be a JSON object");
                ListedSource s = new ListedSource();
                s.Name = Text(e, "name", 60, at);
                s.Maintainer = Text(e, "maintainer", 60, at);
                s.Description = Text(e, "description", 200, at);
                SourceIndex.ValidateHttpsUrl(Json.Get(e, "url"), at + ".url'", false);
                s.Url = Json.Str(e, "url");
                if (!s.Url.EndsWith("/") || s.Url.IndexOf('?') >= 0 || s.Url.IndexOf('#') >= 0)
                    throw new IndexException(at + ".url': must be the source's base address, ending in '/'");
                SourceIndex.ValidateHttpsUrl(Json.Get(e, "repo"), at + ".repo'", false);
                s.Repo = Json.Str(e, "repo");
                string key = Json.Str(e, "pubkey");
                bool ok = !string.IsNullOrEmpty(key);
                if (ok) foreach (char c in key) if (char.IsWhiteSpace(c)) ok = false;
                if (!ok) throw new IndexException(at + ".pubkey': must be the base64 line of the source's .pub file");
                s.PubkeyText = "untrusted comment: minisign public key\n" + key + "\n";
                try { Minisign.ParsePublicKey(s.PubkeyText); }
                catch (Exception ex) { throw new IndexException(at + ".pubkey': " + ex.Message); }
                if (!seen.Add(Sources.Key(s.Url))) throw new IndexException("rule 'unique url': " + s.Url + " is listed twice");
                o.Add(s);
            }
            return o;
        }

        public static List<ListedSource> VerifyAndParse(byte[] data, string minisig, string pubkey)
        {
            Minisign.Verify(data, minisig, pubkey);
            return Parse(data);
        }
    }

    public static class SourceIndex
    {
        public static void ValidateUtcTimestamp(object v)
        {
            string s = v as string;
            if (s == null || !Py.Matches("^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?([Zz]|[+-]00:00)$", s) || s.EndsWith("\n"))
                throw new IndexException("rule 'updated': expected ISO-8601 UTC time, got " + Py.Str(v));
            // the calendar parts must exist (datetime.fromisoformat rejects 2026-02-30)
            string digits = s.Substring(0, 19).Replace('t', 'T');
            DateTime d;
            if (!DateTime.TryParseExact(digits, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                throw new IndexException("rule 'updated': invalid ISO-8601 UTC time '" + s + "'");
        }

        public static void ValidateHttpsUrl(object v, string rule, bool requireG80pkg)
        {
            string s = v as string;
            if (s == null || !s.StartsWith("https://")) throw new IndexException(rule + ": must be an https:// URL, got " + Py.Str(v));
            foreach (char c in s)
                if (char.IsWhiteSpace(c)) throw new IndexException(rule + ": URL must not contain whitespace: '" + s + "'");
            string rest = s.Substring("https://".Length);
            string host = rest.Split('/')[0].Split('?')[0].Split('#')[0];
            if (host.Length == 0) throw new IndexException(rule + ": invalid https:// URL '" + s + "'");
            if (requireG80pkg && !s.EndsWith(".g80pkg")) throw new IndexException(rule + ": package URL must end in .g80pkg, got '" + s + "'");
        }

        static bool NonEmptyString(object v)
        {
            string s = v as string;
            return s != null && s.Trim().Length > 0;
        }

        public static Dictionary<string, object> ValidateEntry(object raw, int idx)
        {
            string at = "rule 'packages[" + idx + "]";
            Dictionary<string, object> e = raw as Dictionary<string, object>;
            if (e == null) throw new IndexException(at + "': entry must be a JSON object");
            string type = Json.Str(e, "type");
            if (type != "app" && type != "system") throw new IndexException(at + ".type': must be 'app' or 'system'");
            if (type == "app")
            {
                if (!Package.IsValidAppId(Json.Get(e, "id"))) throw new IndexException(at + ".id': invalid app id");
            }
            else if (Json.Str(e, "id") != "g80.core")
            {
                throw new IndexException(at + ".id': system package id must be 'g80.core'");
            }
            if (!Semver.IsValid(Json.Get(e, "version"))) throw new IndexException(at + ".version': invalid semver");
            ValidateHttpsUrl(Json.Get(e, "url"), at + ".url'", true);
            if (!Package.IsSha256(Json.Get(e, "sha256"))) throw new IndexException(at + ".sha256': must be 64 lower-case hex chars");
            long? size = Json.IntValue(Json.Get(e, "size"));
            if (size == null || size.Value <= 0) throw new IndexException(at + ".size': must be a positive integer");
            Dictionary<string, object> req = new Dictionary<string, object>();
            if (e.ContainsKey("requires"))
            {
                Dictionary<string, object> r = e["requires"] as Dictionary<string, object>;
                if (r == null) throw new IndexException(at + ".requires': must be an object");
                foreach (KeyValuePair<string, object> kv in r)
                {
                    string s = kv.Value as string;
                    if (s == null || !s.StartsWith(">=") || !Semver.IsValid(s.Substring(2)))
                        throw new IndexException(at + ".requires': entry '" + kv.Key + "' must use '>=' semver");
                    req[kv.Key] = s;
                }
            }
            List<object> cars = new List<object>();
            if (e.ContainsKey("cars"))
            {
                List<string> c = Json.StringList(e["cars"]);
                if (c == null) throw new IndexException(at + ".cars': must be a list of strings");
                foreach (string x in c) cars.Add(x);
            }
            List<object> media = new List<object>(Package.AllowedMedia);
            if (e.ContainsKey("media"))
            {
                List<string> m = Json.StringList(e["media"]);
                bool ok = m != null && m.Count > 0;
                if (ok) foreach (string x in m) if (Array.IndexOf(Package.AllowedMedia, x) < 0) ok = false;
                if (!ok) throw new IndexException(at + ".media': must be a non-empty subset of ('sd', 'usb')");
                media = new List<object>();
                foreach (string x in m) media.Add(x);
            }
            if (e.ContainsKey("name") && !NonEmptyString(e["name"])) throw new IndexException(at + ".name': must be a non-empty string");
            if (e.ContainsKey("description") && !(e["description"] is string)) throw new IndexException(at + ".description': must be a string");
            if (e.ContainsKey("icon_url")) ValidateHttpsUrl(e["icon_url"], at + ".icon_url'", false);
            e["requires"] = req;
            e["cars"] = cars;
            e["media"] = media;
            return e;
        }

        public static Dictionary<string, object> Parse(byte[] data)
        {
            if (!FS.IsUtf8(data)) throw new IndexException("rule 'utf-8': invalid UTF-8 in index.json");
            object raw;
            try { raw = Json.Parse(data); }
            catch (Exception ex) { throw new IndexException("rule 'json': invalid JSON: " + ex.Message); }
            Dictionary<string, object> obj = raw as Dictionary<string, object>;
            if (obj == null) throw new IndexException("rule 'json': index must be a JSON object");
            if (!obj.ContainsKey("format")) throw new IndexException("rule 'format': missing required field 'format'");
            long? f = Json.IntValue(obj["format"]);
            if (f == null) throw new IndexException("rule 'format': must be integer 1");
            if (f.Value != 1) throw new IndexException("rule 'format': this source needs a newer installer (format " + f.Value + ")");
            if (!NonEmptyString(Json.Get(obj, "name"))) throw new IndexException("rule 'name': must be a non-empty string");
            if (obj.ContainsKey("maintainer") && !(obj["maintainer"] is string)) throw new IndexException("rule 'maintainer': must be a string");
            ValidateUtcTimestamp(Json.Get(obj, "updated"));
            List<object> pkgs = Json.List(obj, "packages");
            if (pkgs == null) throw new IndexException("rule 'packages': must be a list");
            HashSet<string> seen = new HashSet<string>();
            List<object> o = new List<object>();
            for (int i = 0; i < pkgs.Count; i++)
            {
                Dictionary<string, object> e = ValidateEntry(pkgs[i], i);
                string key = e["id"] + "\0" + e["version"];
                if (seen.Contains(key))
                    throw new IndexException("rule 'unique (id, version)': duplicate entry for '" + e["id"] + "' '" + e["version"] + "'");
                seen.Add(key);
                o.Add(e);
            }
            obj["packages"] = o;
            return obj;
        }

        public static Dictionary<string, object> VerifyAndParse(byte[] index, string minisig, string pubkey)
        {
            Minisign.Verify(index, minisig, pubkey);
            return Parse(index);
        }

        /// <summary>The packages of a parsed index, as objects.</summary>
        public static List<Dictionary<string, object>> Packages(Dictionary<string, object> idx)
        {
            List<Dictionary<string, object>> o = new List<Dictionary<string, object>>();
            List<object> l = Json.List(idx, "packages");
            if (l != null) foreach (object x in l) if (x is Dictionary<string, object>) o.Add((Dictionary<string, object>)x);
            return o;
        }
    }
}
