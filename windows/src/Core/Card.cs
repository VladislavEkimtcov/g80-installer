// Card layout, arming and state (spec 70 sections 3-4, spec 90 section 3): g80card/card.py and templates.py
// (mac: Card.swift). Byte parity with the reference is checked by spec/vectors/card (see PARITY.md).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace G80Apps
{
    public sealed class CardException : G80Exception
    {
        public CardException(string m) : base(m) { }
    }

    public sealed class CardState
    {
        public string State = "none";
        public string Action = "none";
        public List<string> Apps = new List<string>();
        public List<string> Stash = new List<string>();
        public List<string> Root = new List<string>();
        public bool G80cpOff;

        static string Csv(List<string> l) { return l.Count == 0 ? "none" : string.Join(",", l); }

        /// <summary>format_state: spec 90 section 3 "key value" lines.</summary>
        public string Formatted
        {
            get
            {
                return "state " + State + "\naction " + Action + "\napps " + Csv(Apps) + "\nstash " + Csv(Stash) +
                       "\nroot " + Csv(Root) + "\ng80cp_off " + (G80cpOff ? "yes" : "no") + "\n";
            }
        }
    }

    public sealed class ParsedStateFile
    {
        public string State = "";
        public string Action = "";
        public string Armed = "";
        public List<Pair<string, string>> Stash = new List<Pair<string, string>>();
        public List<Pair<string, string>> Root = new List<Pair<string, string>>();
        public string ArmedShell;
        public string ArmedLauncher;
    }

    // feature: card.arm, card.stash, card.ver_patch, card.templates
    public static class Card
    {
        public const string DefaultVerName = "2017_G80_9_2_in_touch_USA.ver";
        static readonly byte[] OursMarker = FS.Utf8.GetBytes("G80 Apps: checked installer");
        public const string G80cpOffText = "Apps off: with this card in, the factory SiriusXM Data app runs (spec 10 section 2)\n";
        static readonly string[] InstallerKeepCarry = { "stash", "STATE", "armed" };
        static readonly string[] InstallerPayloadItems = { "manifest", "payload", "tree", "launcher.list", "guide", "tools" };

        public static bool IsOurs(string appUpgradePath)
        {
            if (!FS.IsFile(appUpgradePath)) return false;
            try
            {
                byte[] head = new byte[400];
                int n;
                using (FileStream f = FS.OpenRead(appUpgradePath)) n = f.Read(head, 0, head.Length);
                for (int i = 0; i + OursMarker.Length <= n; i++)
                {
                    int k = 0;
                    while (k < OursMarker.Length && head[i + k] == OursMarker[k]) k++;
                    if (k == OursMarker.Length) return true;
                }
            }
            catch (Exception) { }
            return false;
        }

        public static ParsedStateFile ParseStateFile(string path)
        {
            ParsedStateFile info = new ParsedStateFile();
            if (!FS.IsFile(path)) return info;
            string text;
            try { text = FS.ReadTextReplacing(path); }
            catch (Exception) { return info; }
            foreach (string raw in Py.SplitLines(text))
            {
                List<string> parts = Py.Split(raw);
                if (parts.Count == 0) continue;
                string kw = parts[0];
                if (kw == "state" && parts.Count >= 2 && info.State.Length == 0)
                {
                    info.State = parts[1];
                }
                else if (kw == "action" && parts.Count >= 2 && info.Action.Length == 0)
                {
                    info.Action = parts[1];
                }
                else if (kw == "armed" && parts.Count >= 2)
                {
                    if (info.Armed.Length == 0) info.Armed = string.Join(" ", parts.GetRange(1, parts.Count - 1));
                    // recognize.py: the last "shell"/"launcher" pair on any armed line wins
                    for (int i = 1; i < parts.Count - 1; i++)
                    {
                        if (parts[i] == "shell") info.ArmedShell = parts[i + 1];
                        if (parts[i] == "launcher") info.ArmedLauncher = parts[i + 1];
                    }
                }
                else if (kw == "stash" && parts.Count >= 3)
                {
                    info.Stash.Add(new Pair<string, string>(parts[1], parts[2]));
                }
                else if (kw == "root" && parts.Count >= 3)
                {
                    info.Root.Add(new Pair<string, string>(parts[1], parts[2]));
                }
            }
            return info;
        }

        // ---- .lge.upgrade.xml and .ver

        public static string BumpVerStr(string v)
        {
            int dot = v.LastIndexOf('.');
            if (dot < 0) return v;
            string last = v.Substring(dot + 1);
            long n;
            if (!long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out n)) n = 0;
            string s = (n + 1).ToString(CultureInfo.InvariantCulture);
            while (s.Length < last.Length) s = "0" + s;
            return v.Substring(0, dot) + "." + s;
        }

        /// <summary>bump_upgrade_version_text: raise version and the matching versionCountry by one.
        /// Returns { text, old, new }.</summary>
        public static string[] BumpUpgradeVersionText(string text)
        {
            string[] m = Py.Search("<version>([^<]+)</version>", text);
            if (m == null || m[1] == null || !Py.Matches("\\.[0-9]+$", m[1]))
                throw new CardException("no usable <version> in .lge.upgrade.xml");
            string old = m[1], nw = BumpVerStr(old);
            string o = text;
            foreach (string tag in new string[] { "version", "versionCountry" })
                o = o.Replace("<" + tag + ">" + old + "</" + tag + ">", "<" + tag + ">" + nw + "</" + tag + ">");
            return new string[] { o, old, nw };
        }

        /// <summary>In place, line endings untouched (the OEM file is CRLF). Returns { old, new }.</summary>
        public static string[] BumpUpgradeVersionFile(string path)
        {
            byte[] data = FS.ReadBytes(path);
            if (!FS.IsUtf8(data)) throw new CardException(path + " is not UTF-8");
            string[] r = BumpUpgradeVersionText(FS.Utf8.GetString(data));
            FS.WritePlain(path, FS.Utf8.GetBytes(r[0]));
            return new string[] { r[1], r[2] };
        }

        /// <summary>Split bytes into lines keeping each terminator (\n, \r\n or a lone \r), as newline="" does.</summary>
        public static List<byte[]> SplitLinesKeepingEnds(byte[] b)
        {
            List<byte[]> lines = new List<byte[]>();
            int start = 0, i = 0;
            while (i < b.Length)
            {
                if (b[i] == 0x0A)
                {
                    lines.Add(Slice(b, start, i + 1));
                    start = i + 1;
                }
                else if (b[i] == 0x0D)
                {
                    if (i + 1 < b.Length && b[i + 1] == 0x0A) i++;
                    lines.Add(Slice(b, start, i + 1));
                    start = i + 1;
                }
                i++;
            }
            if (start < b.Length) lines.Add(Slice(b, start, b.Length));
            return lines;
        }

        static byte[] Slice(byte[] b, int from, int to)
        {
            byte[] o = new byte[to - from];
            Buffer.BlockCopy(b, from, o, 0, o.Length);
            return o;
        }

        /// <summary>patch_ver_file: set CRC32 and size of target in a .ver, every other byte and line ending kept.</summary>
        public static void PatchVerFile(string verPath, string target, string replacement)
        {
            if (!FS.IsFile(verPath)) throw new CardException(".ver file not found: " + verPath);
            if (!FS.IsFile(replacement)) throw new CardException("file not found for checksum: " + replacement);
            byte[] rep = FS.ReadBytes(replacement);
            uint crc = Crc32.Checksum(rep);
            long signed = crc > 0x7FFFFFFF ? (long)crc - 0x100000000L : crc;
            MemoryStream o = new MemoryStream();
            bool patched = false;
            byte[] targetBytes = FS.Utf8.GetBytes(target);
            foreach (byte[] line in SplitLinesKeepingEnds(FS.ReadBytes(verPath)))
            {
                int bodyEnd = line.Length;
                while (bodyEnd > 0 && (line[bodyEnd - 1] == 0x0A || line[bodyEnd - 1] == 0x0D)) bodyEnd--;
                List<byte[]> parts = new List<byte[]>();
                int st = 0;
                for (int i = 0; i <= bodyEnd; i++)
                {
                    if (i == bodyEnd || line[i] == 0x7C)
                    {
                        parts.Add(Slice(line, st, i));
                        st = i + 1;
                    }
                }
                if (parts.Count >= 5 && EndsWith(parts[1], targetBytes))
                {
                    parts[3] = FS.Utf8.GetBytes(signed.ToString(CultureInfo.InvariantCulture));
                    parts[4] = FS.Utf8.GetBytes(((long)rep.Length).ToString(CultureInfo.InvariantCulture));
                    for (int i = 0; i < parts.Count; i++)
                    {
                        if (i > 0) o.WriteByte(0x7C);
                        o.Write(parts[i], 0, parts[i].Length);
                    }
                    o.Write(line, bodyEnd, line.Length - bodyEnd);
                    patched = true;
                }
                else
                {
                    o.Write(line, 0, line.Length);
                }
            }
            if (!patched) throw new CardException("could not find entry for '" + target + "' in " + verPath);
            FS.WritePlain(verPath, o.ToArray());
        }

        static bool EndsWith(byte[] a, byte[] suffix)
        {
            // the reference decodes the field as UTF-8 (replacing) and uses str.endswith; ASCII targets agree
            if (suffix.Length > a.Length) return false;
            for (int i = 0; i < suffix.Length; i++)
                if (a[a.Length - suffix.Length + i] != suffix[i]) return false;
            return true;
        }

        // ---- state

        public static List<string> RootVerFiles(string root)
        {
            List<string> o = new List<string>();
            foreach (string n in FS.ListDirOrEmpty(root))
                if (!n.StartsWith(".") && n.EndsWith(".ver") && FS.IsFile(FS.Join(root, n))) o.Add(n);
            return Py.Sorted(o);
        }

        public static List<string> RootInstallFiles(string root)
        {
            List<string> names = new List<string>();
            foreach (string c in new string[] { "AppUpgrade", ".lge.upgrade.xml" })
                if (FS.IsFile(FS.Join(root, c))) names.Add(c);
            names.AddRange(RootVerFiles(root));
            return Py.Sorted(names);
        }

        public static CardState State(string root)
        {
            if (!FS.IsDir(root)) throw new CardException("no folder " + root);
            string g = FS.Join(root, "g80apps");
            string i = FS.Join(g, ".installer");
            ParsedStateFile parsed = ParseStateFile(FS.Join(i, "STATE"));
            CardState st = new CardState();
            if (FS.IsDir(g))
            {
                List<string> apps = new List<string>();
                foreach (string n in FS.ListDirOrEmpty(g)) if (!n.StartsWith(".") && FS.IsDir(FS.Join(g, n))) apps.Add(n);
                st.Apps = Py.Sorted(apps);
            }
            string sd = FS.Join(i, "stash");
            if (FS.IsDir(sd))
            {
                List<string> stash = new List<string>();
                foreach (string n in FS.ListDirOrEmpty(sd)) if (!n.StartsWith("._") && FS.IsFile(FS.Join(sd, n))) stash.Add(n);
                st.Stash = Py.Sorted(stash);
            }
            st.State = parsed.State.Length == 0 ? "none" : parsed.State;
            st.Action = parsed.Action.Length == 0 ? "none" : parsed.Action;
            st.Root = RootInstallFiles(root);
            st.G80cpOff = FS.Lexists(FS.Join(root, "g80cp_off"));
            return st;
        }

        // ---- templates (T1.3)

        /// <summary>{ version, build date } from the core's SUPPORTED line.</summary>
        public static string[] SupportedFromCore(string corePkg)
        {
            ZipReader zip = new ZipReader(corePkg);
            string text = "";
            foreach (string a in new string[] { "install", "restore", "stock" })
            {
                string n = "payload/installer/manifest." + a;
                if (zip.Entry(n) != null) text += FS.Utf8.GetString(zip.Read(n)) + "\n";
            }
            foreach (string line in Py.SplitLines(text))
            {
                List<string> p = Py.Split(line);
                if (p.Count >= 3 && p[0] == "SUPPORTED")
                {
                    if (!Py.Matches("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", p[2]) || !Py.Matches("\\.[0-9]+$", p[1]))
                        throw new CardException("unusable SUPPORTED line: '" + line + "'");
                    return new string[] { p[1], p[2] };
                }
            }
            throw new CardException("the core package's manifest has no SUPPORTED line");
        }

        public static byte[] TemplateXml(string version, string buildDate)
        {
            string[] lines = {
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
                "<dhavn>",
                "\t<upgrade-mode>user</upgrade-mode>",
                "\t<build-date>" + buildDate + "</build-date>",
                "\t<version>" + version + "</version>",
                "\t<versionCountry>" + version + "</versionCountry>",
                "</dhavn>",
            };
            return FS.Utf8.GetBytes(string.Join("\r\n", lines) + "\r\n");
        }

        public static byte[] TemplateVer()
        {
            string dir = "2017_G80_9_2_in_touch_USA";
            string[] lines = {
                "+|2|G80APPS.TEMPLATE|GN|" + dir + "|2|0",
                dir + "|.lge.upgrade.xml|1|0|0|1",
                dir + "|AppUpgrade|2|0|0|1",
            };
            return FS.Utf8.GetBytes(string.Join("\n", lines) + "\n");
        }

        public static string WriteTemplates(string corePkg, string outDir)
        {
            string[] vd = SupportedFromCore(corePkg);
            FS.Mkdirs(outDir);
            FS.WritePlain(FS.Join(outDir, ".lge.upgrade.xml"), TemplateXml(vd[0], vd[1]));
            FS.WritePlain(FS.Join(outDir, DefaultVerName), TemplateVer());
            return outDir;
        }

        // ---- install

        public static void CopyFilePlain(string src, string dst)
        {
            FS.WritePlain(dst, FS.ReadBytes(src));
        }

        public static void CopyTreePlain(string src, string dst)
        {
            if (FS.IsRegularNoFollow(src))
            {
                CopyFilePlain(src, dst);
                return;
            }
            if (FS.IsDir(src) && !FS.IsSymlink(src))
            {
                FS.Mkdirs(dst);
                foreach (string name in Py.Sorted(FS.ListDir(src)))
                {
                    if (name.StartsWith("._")) continue;
                    CopyTreePlain(FS.Join(src, name), FS.Join(dst, name));
                }
            }
        }

        public static void CheckRefusedRoot(string root)
        {
            List<string> bad = new List<string> { FS.Resolve(FS.Home) };
            if (FS.IsWindows)
            {
                string sys = Path.GetPathRoot(Environment.SystemDirectory);
                if (!string.IsNullOrEmpty(sys)) bad.Add(FS.Resolve(sys));
            }
            else
            {
                bad.Add("/");
            }
            string r = FS.Resolve(root);
            foreach (string b in bad)
                if (string.Equals(r, b, FS.PathComparison)) throw new CardException("refusing card root " + root);
        }

        public static void ExtractAppPkg(string pkg, string dest)
        {
            FS.Mkdirs(dest);
            ZipReader zip = new ZipReader(pkg);
            foreach (ZipEntryInfo info in zip.Entries)
            {
                if (!info.Filename.StartsWith("payload/")) continue;
                FS.WritePlain(FS.Join(dest, info.Filename.Substring("payload/".Length)), zip.Read(info));
            }
        }

        public static byte[] ExtractCoreInstaller(string corePkg, string action, string dest)
        {
            string manifestEntry = "payload/installer/manifest." + action;
            byte[] appUpgrade = null;
            bool manifestFound = false;
            FS.Mkdirs(dest);
            ZipReader zip = new ZipReader(corePkg);
            foreach (ZipEntryInfo info in zip.Entries)
            {
                string name = info.Filename;
                if (name == "payload/AppUpgrade")
                {
                    appUpgrade = zip.Read(info);
                    continue;
                }
                if (!name.StartsWith("payload/installer/")) continue;
                string rel = name.Substring("payload/installer/".Length);
                if (name == manifestEntry)
                {
                    FS.WritePlain(FS.Join(dest, "manifest"), zip.Read(info));
                    manifestFound = true;
                }
                else if (rel.StartsWith("manifest."))
                {
                    continue;
                }
                else if (rel.StartsWith("guide/") || rel.StartsWith("tools/"))
                {
                    FS.WritePlain(FS.Join(dest, rel), zip.Read(info));
                }
                else if (rel.StartsWith("payload/"))
                {
                    if (action != "stock") FS.WritePlain(FS.Join(dest, rel), zip.Read(info));
                }
                else if (rel.StartsWith("tree/") || rel == "launcher.list")
                {
                    if (action == "install") FS.WritePlain(FS.Join(dest, rel), zip.Read(info));
                }
            }
            if (appUpgrade == null) throw new CardException("core package missing payload/AppUpgrade: " + corePkg);
            if (!manifestFound) throw new CardException("core package missing " + manifestEntry + ": " + corePkg);
            return appUpgrade;
        }

        /// <summary>Every file below top: path (with "/") to SHA-256, read from the card.</summary>
        public static Dictionary<string, string> TreeHashes(string top)
        {
            Dictionary<string, string> o = new Dictionary<string, string>();
            string t = top.TrimEnd(FS.Sep, '/');
            FS.Walk(t, delegate (string dir, List<string> dirs, List<string> files)
            {
                foreach (string f in files)
                {
                    string p = FS.Join(dir, f);
                    o[FS.Rel(t, p)] = Hash.Sha256File(p);
                }
                return dirs;
            });
            return o;
        }

        /// <summary>null when both trees hold the same files with the same bytes, else the first difference.</summary>
        public static string TreeDiff(Dictionary<string, string> got, Dictionary<string, string> want)
        {
            foreach (KeyValuePair<string, string> kv in want)
            {
                string h;
                if (!got.TryGetValue(kv.Key, out h)) return kv.Key + " missing";
                if (h != kv.Value) return kv.Key + " differs";
            }
            foreach (string k in got.Keys) if (!want.ContainsKey(k)) return k + " not written";
            return null;
        }

        public static string Stamp(DateTime local)
        {
            return local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        }

        static string LostStash(string fn)
        {
            return "stash/" + fn + " does not match STATE: the card's own " + fn + " is lost; restore it from the OEM card backup";
        }

        /// <summary>install_card: stage app/core packages onto a card and optionally arm it. stampOverride fixes
        /// the STATE time for the parity vectors; say receives the lines the Python CLI prints.</summary>
        public static CardState Install(string cardRoot, string corePkg, string arm, string updateDir,
                                        List<string> appPkgs, string stampOverride, Action<string> say)
        {
            if (say == null) say = delegate (string s) { };
            if (appPkgs == null) appPkgs = new List<string>();
            if (arm != null && arm != "install" && arm != "restore" && arm != "stock")
                throw new CardException("--arm takes install, restore or stock (got '" + arm + "')");
            if (arm != null && corePkg == null) throw new CardException("--arm requires --core <core.g80pkg>");
            if (!FS.IsDir(cardRoot)) throw new CardException("no folder " + cardRoot);
            string root = FS.Abspath(cardRoot);
            CheckRefusedRoot(root);
            if (FS.Lexists(FS.Join(root, "AppUpgrade.oem")) || FS.Lexists(FS.Join(root, "g80mod", "oem_stock")))
                throw new CardException(root + " is a magic card (AppUpgrade.oem / g80mod/oem_stock): one card, one job");

            // Validate every package before anything on the card changes (spec 90 section 1).
            Dictionary<string, object> coreMeta = null;
            if (corePkg != null)
            {
                try { coreMeta = Package.Read(corePkg); }
                catch (Exception e) { throw new CardException("invalid core package " + corePkg + ": " + e.Message); }
                if (Json.Str(coreMeta, "type") != "system" || Json.Str(coreMeta, "id") != "g80.core")
                    throw new CardException(corePkg + " is not a g80.core system package");
                if (arm != null)
                {
                    foreach (string key in new string[] { "shell", "launcher" })
                    {
                        string s = Json.Str(coreMeta, key);
                        if (string.IsNullOrEmpty(s)) throw new CardException("core package missing '" + key + "' version in package.json");
                    }
                    Dictionary<string, object> files = Json.Obj(coreMeta, "files") ?? new Dictionary<string, object>();
                    if (!files.ContainsKey("payload/AppUpgrade") || !files.ContainsKey("payload/installer/manifest." + arm))
                        throw new CardException("core package missing AppUpgrade or manifest." + arm);
                }
            }
            List<Pair<string, Dictionary<string, object>>> validated = new List<Pair<string, Dictionary<string, object>>>();
            HashSet<string> seen = new HashSet<string>();
            foreach (string ap in appPkgs)
            {
                Dictionary<string, object> m;
                try { m = Package.Read(ap); }
                catch (Exception e) { throw new CardException("invalid app package " + ap + ": " + e.Message); }
                if (Json.Str(m, "type") != "app")
                    throw new CardException(ap + " is not an app package (type='" + Py.Str(Json.Get(m, "type")) + "')");
                string aid = (string)m["id"];
                if (seen.Contains(aid)) throw new CardException("duplicate app id '" + aid + "' in arguments");
                seen.Add(aid);
                Dictionary<string, object> req = Json.Obj(m, "requires");
                string rc = Json.Str(req, "core");
                if (coreMeta != null && rc != null)
                {
                    Semver reqV = Semver.Parse(rc.Substring(2));
                    Semver coreV = Semver.Parse((string)coreMeta["version"]);
                    if (Semver.Less(coreV, reqV))
                        throw new CardException("app " + aid + " requires core >=" + rc.Substring(2) + ", got " + coreMeta["version"]);
                }
                validated.Add(new Pair<string, Dictionary<string, object>>(ap, m));
            }

            // 0. the card as it is
            string g = FS.Join(root, "g80apps");
            string i = FS.Join(g, ".installer");
            string statePath = FS.Join(i, "STATE");
            // feature: card.copy_first
            // A run cut off between the two renames of the g80apps/ swap leaves g80apps.old as the only copy of
            // the apps (and of the STATE that knows where the card's own files are): put it back, never delete it.
            string gOld0 = FS.Join(root, "g80apps.old");
            if (!FS.Exists(g) && FS.IsDir(gOld0))
            {
                FS.Rename(gOld0, g);
                say("g80apps/ put back from g80apps.old (an earlier run stopped half way)");
            }
            ParsedStateFile parsed = ParseStateFile(statePath);
            string cardSt = parsed.State;
            say("card " + root + ": " + (cardSt.Length == 0 ? "not armed" : cardSt));
            bool notArmed = cardSt.Length == 0 || cardSt == "disarmed";

            if (arm != null && notArmed && IsOurs(FS.Join(root, "AppUpgrade")))
                throw new CardException("the root AppUpgrade is our installer but the card has no armed STATE: it would be stashed as the card's own file. Put the card's factory AppUpgrade, .lge.upgrade.xml and .ver back first.");
            List<string> rootVers = RootVerFiles(root);
            if (arm != null && rootVers.Count > 1) throw new CardException("more than one .ver at the card root");

            // Root files for a card with nothing to stash: our own templates from the core's SUPPORTED line,
            // or an explicit update folder (the frozen builder's way).
            string resolvedUpdateDir = updateDir ?? "";
            string templateTmp = null;
            try
            {
                if (arm != null)
                {
                    bool willHaveXml, willHaveVer;
                    if (notArmed)
                    {
                        // feature: card.copy_first
                        // an old stash is deleted on a first arm only when every file in it is also at the card
                        // root, byte for byte (the car put them back when it disarmed); otherwise it may be the
                        // only copy of the card's own files: refused before anything changes
                        string oldStash = FS.Join(i, "stash");
                        if (FS.IsDir(oldStash))
                        {
                            foreach (string f in Py.Sorted(FS.ListDir(oldStash)))
                            {
                                string sf = FS.Join(oldStash, f), rf = FS.Join(root, f);
                                if (f.StartsWith("._") || !FS.IsFile(sf)) continue;
                                if (!FS.IsFile(rf) || Hash.Sha256File(rf) != Hash.Sha256File(sf))
                                    throw new CardException("stash/" + f + " is not at the card root: the card's own " + f + " would be lost; restore it from the OEM card backup");
                            }
                        }
                        willHaveXml = FS.IsFile(FS.Join(root, ".lge.upgrade.xml"));
                        willHaveVer = rootVers.Count == 1;
                    }
                    else
                    {
                        string sd0 = FS.Join(i, "stash");
                        foreach (Pair<string, string> rec in parsed.Stash)
                        {
                            string sp = FS.Join(sd0, rec.First), rp = FS.Join(root, rec.First);
                            string actual = "";
                            if (FS.IsFile(sp)) actual = Hash.Sha256File(sp);
                            else if (FS.IsFile(rp) && Hash.Sha256File(rp) == rec.Second) actual = rec.Second;
                            if (actual != rec.Second) throw new CardException(LostStash(rec.First));
                        }
                        willHaveXml = false;
                        willHaveVer = false;
                        foreach (Pair<string, string> rec in parsed.Stash)
                        {
                            if (rec.First == ".lge.upgrade.xml") willHaveXml = true;
                            if (rec.First.EndsWith(".ver")) willHaveVer = true;
                        }
                    }
                    if ((!willHaveXml || !willHaveVer) && updateDir == null)
                    {
                        templateTmp = FS.Join(FS.TempDir, "g80card_tpl." + Guid.NewGuid().ToString("N"));
                        try { resolvedUpdateDir = WriteTemplates(corePkg, templateTmp); }
                        catch (Exception e) { throw new CardException("no root-file templates from the core package: " + e.Message); }
                    }
                    if (!willHaveXml && !FS.IsFile(FS.Join(resolvedUpdateDir, ".lge.upgrade.xml")))
                        throw new CardException("missing " + FS.Join(resolvedUpdateDir, ".lge.upgrade.xml"));
                    if (!willHaveVer && !FS.IsFile(FS.Join(resolvedUpdateDir, DefaultVerName)))
                        throw new CardException("missing " + FS.Join(resolvedUpdateDir, DefaultVerName));
                }

                // 4. g80apps/ swap
                string docs = FS.Join(root, "Documents");
                if (!FS.IsDir(docs)) FS.Mkdirs(docs);
                string gNew = FS.Join(root, "g80apps.new");
                string gOld = FS.Join(root, "g80apps.old");
                if (FS.Exists(gNew)) FS.Remove(gNew);  // a half-built copy from a run that stopped: g80apps/ is whole
                if (FS.Exists(gOld) && FS.IsDir(g)) FS.Remove(gOld);  // the swap finished: g80apps/ is the newer one
                FS.Mkdirs(gNew);
                List<string> appIds = new List<string>();
                foreach (Pair<string, Dictionary<string, object>> v in validated)
                {
                    string aid = (string)v.Second["id"];
                    ExtractAppPkg(v.First, FS.Join(gNew, aid));
                    appIds.Add(aid);
                }
                string iNew = FS.Join(gNew, ".installer");
                FS.Mkdirs(iNew);
                foreach (string keep in InstallerKeepCarry)
                    if (FS.Exists(FS.Join(i, keep))) CopyTreePlain(FS.Join(i, keep), FS.Join(iNew, keep));
                byte[] appUpgradeBytes = null;
                if (arm != null)
                {
                    appUpgradeBytes = ExtractCoreInstaller(corePkg, arm, iNew);
                }
                else if (FS.IsDir(i))
                {
                    foreach (string item in InstallerPayloadItems)
                        if (FS.Exists(FS.Join(i, item))) CopyTreePlain(FS.Join(i, item), FS.Join(iNew, item));
                }
                FS.SyncAll();
                // copy first: the new folder is complete and read back (every file) before it takes the place of
                // the old one, and the old one is deleted only when the folder now in place is that new one, file
                // for file; otherwise the old one goes back
                Dictionary<string, string> built = TreeHashes(gNew);
                if (FS.Exists(g)) FS.Rename(g, gOld);
                FS.Rename(gNew, g);
                string diff = TreeDiff(TreeHashes(g), built);
                if (diff != null)
                {
                    if (FS.IsDir(gOld))
                    {
                        FS.Rename(g, gNew);
                        FS.Rename(gOld, g);
                    }
                    throw new ReadBackException(g, "is not what was written (" + diff + "); the earlier g80apps/ is back");
                }
                if (FS.Exists(gOld)) FS.Remove(gOld);
                FS.SyncAll();
                say("g80apps/ on the card:" + (appIds.Count == 0 ? " (no apps)" : " " + string.Join(" ", appIds)));

                // 5. arm
                if (arm != null && coreMeta != null && appUpgradeBytes != null)
                {
                    string sd = FS.Join(i, "stash");
                    string armedDir = FS.Join(i, "armed");
                    FS.Mkdirs(sd);
                    List<Pair<string, string>> records = new List<Pair<string, string>>();
                    if (notArmed)
                    {
                        if (FS.Exists(sd)) FS.Remove(sd);
                        if (FS.Exists(armedDir)) FS.Remove(armedDir);
                        FS.Mkdirs(sd);
                        List<string> names = new List<string> { "AppUpgrade", ".lge.upgrade.xml" };
                        names.AddRange(RootVerFiles(root));
                        List<string> moved = new List<string>();
                        foreach (string fname in names)
                        {
                            string src = FS.Join(root, fname);
                            if (!FS.IsFile(src)) continue;
                            string dst = FS.Join(sd, fname);
                            string before = Hash.Sha256File(src);
                            FS.MoveVerified(src, dst);
                            string after = Hash.Sha256File(dst);
                            if (after != before) throw new ReadBackException(dst, "is not the card's own " + fname);
                            records.Add(new Pair<string, string>(fname, after));
                            moved.Add(fname);
                        }
                        FS.SyncAll();
                        say("first arm: stashed " + string.Join(" ", moved));
                    }
                    else
                    {
                        foreach (Pair<string, string> rec in parsed.Stash)
                        {
                            string sp = FS.Join(sd, rec.First), rp = FS.Join(root, rec.First);
                            if (!FS.IsFile(sp) && FS.IsFile(rp) && Hash.Sha256File(rp) == rec.Second)
                            {
                                FS.MoveVerified(rp, sp);
                                say("re-arm: " + rec.First + " back into the stash");
                            }
                            if (!FS.IsFile(sp) || Hash.Sha256File(sp) != rec.Second) throw new CardException(LostStash(rec.First));
                            records.Add(new Pair<string, string>(rec.First, rec.Second));
                        }
                        say("re-arm: stash kept");
                    }
                    string sv = DefaultVerName;
                    foreach (Pair<string, string> rec in records)
                    {
                        if (rec.First.EndsWith(".ver")) { sv = rec.First; break; }
                    }
                    string stashedXml = FS.Join(sd, ".lge.upgrade.xml");
                    CopyFilePlain(FS.IsFile(stashedXml) ? stashedXml : FS.Join(resolvedUpdateDir, ".lge.upgrade.xml"), FS.Join(root, ".lge.upgrade.xml"));
                    string stashedVer = FS.Join(sd, sv);
                    CopyFilePlain(FS.IsFile(stashedVer) ? stashedVer : FS.Join(resolvedUpdateDir, DefaultVerName), FS.Join(root, sv));
                    string[] bumped = BumpUpgradeVersionFile(FS.Join(root, ".lge.upgrade.xml"));
                    FS.WritePlain(FS.Join(root, "AppUpgrade"), appUpgradeBytes);
                    PatchVerFile(FS.Join(root, sv), "AppUpgrade", FS.Join(root, "AppUpgrade"));
                    PatchVerFile(FS.Join(root, sv), ".lge.upgrade.xml", FS.Join(root, ".lge.upgrade.xml"));

                    List<string> lines = new List<string>();
                    lines.Add("state armed");
                    lines.Add("action " + arm);
                    lines.Add("armed " + (stampOverride ?? Stamp(DateTime.Now)) + " shell " + coreMeta["shell"] + " launcher " + coreMeta["launcher"]);
                    foreach (Pair<string, string> rec in records) lines.Add("stash " + rec.First + " " + rec.Second);
                    foreach (string fname in new string[] { "AppUpgrade", ".lge.upgrade.xml", sv })
                        lines.Add("root " + fname + " " + Hash.Sha256File(FS.Join(root, fname)));
                    string tmp = FS.Join(i, "STATE.tmp");
                    FS.WritePlain(tmp, FS.Utf8.GetBytes(string.Join("\n", lines) + "\n"));
                    FS.Rename(tmp, statePath);
                    if (arm == "stock") FS.WritePlain(FS.Join(root, "g80cp_off"), FS.Utf8.GetBytes(G80cpOffText));
                    FS.SyncAll();
                    say("armed for " + arm + ": Update offers " + bumped[1]);
                }
                if ((arm == "install" || arm == "restore") && FS.Lexists(FS.Join(root, "g80cp_off")))
                {
                    FS.Remove(FS.Join(root, "g80cp_off"));
                    say("removed g80cp_off (Apps no longer forced off by this card)");
                }
                FS.SyncAll();
                return State(root);
            }
            finally
            {
                if (templateTmp != null) FS.TryRemove(templateTmp);
            }
        }
    }
}
