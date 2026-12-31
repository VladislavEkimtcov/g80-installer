// Card / USB stick recognition and the car's report (contract C5): g80installer/recognize.py (mac:
// Recognize.swift).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace G80Apps
{
    public sealed class RecognizeException : G80Exception
    {
        public RecognizeException(string m) : base(m) { }
    }

    public sealed class CarReport
    {
        public string Folder;
        public string ResultCode;
        public string ResultText;
        public string ShellVersion;
        public string LauncherVersion;
        public string Status;  // installed | restored | not_installed | unknown
    }

    public sealed class CardInfo
    {
        public string Mount;
        public string Kind;      // map_card | apps_card | blank | magic
        public string Medium;    // sd | usb
        public string CardSwVersion;
        public string CardState;
        public string Action;
        public List<string> Apps = new List<string>();
        public bool G80cpOff;
        public string ArmedShellVersion;
        public string ArmedLauncherVersion;
        public CarReport CarReport;
        public long FreeBytes;
        public long TotalBytes;
        public List<string> Problems = new List<string>();
        /// <summary>app id -> the package version this installer put there (g80apps/id/.package.json)</summary>
        public Dictionary<string, string> AppVersions = new Dictionary<string, string>();
        /// <summary>app id -> the name in its app.json on the card (shown when no source lists the app)</summary>
        public Dictionary<string, string> AppNames = new Dictionary<string, string>();
        /// <summary>the card's own factory update: none | open (the car can offer it) | blocked (Factory.cs)</summary>
        public string FactoryUpdate = "none";
        /// <summary>preferred launcher tile order from g80apps/.order.json ([] = alphabetical; card.app_order)</summary>
        public List<string> AppOrder = new List<string>();
    }

    // feature: card.recognize, car.report
    public static class Recognize
    {
        public const string InstalledRecord = ".package.json";
        public const string OrderFile = ".order.json";
        static readonly string[] OemMarkers = { "IBOX.tar", "essentials", "Data", "HU" };

        // feature: card.app_order
        /// <summary>The preferred app id order from g80apps/.order.json, or [] when absent or invalid (reference: read_app_order).</summary>
        public static List<string> ReadAppOrder(string root)
        {
            List<string> o = new List<string>();
            string p = FS.Join(root, "g80apps", OrderFile);
            if (!FS.IsFile(p)) return o;
            try
            {
                if (FS.Size(p) > 64 * 1024) return o;
                Dictionary<string, object> meta = Json.Parse(FS.ReadBytes(p)) as Dictionary<string, object>;
                List<object> raw = meta == null ? null : Json.List(meta, "order");
                if (raw == null) return o;
                HashSet<string> seen = new HashSet<string>();
                foreach (object item in raw)
                {
                    string id = item as string;
                    if (id == null || !IsAppId(id) || seen.Contains(id)) continue;
                    seen.Add(id);
                    o.Add(id);
                }
            }
            catch (Exception) { return new List<string>(); }
            return o;
        }

        /// <summary>^[a-z0-9_-]{1,32}$</summary>
        static bool IsAppId(string id)
        {
            if (id.Length < 1 || id.Length > 32) return false;
            foreach (char c in id)
                if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-')) return false;
            return true;
        }

        static Dictionary<string, object> ReadJsonObject(string p)
        {
            try { return FS.IsFile(p) ? Json.Parse(FS.ReadBytes(p)) as Dictionary<string, object> : null; }
            catch (Exception) { return null; }
        }

        /// <summary>The "name" in g80apps/id/app.json.</summary>
        public static string AppName(string appDir)
        {
            string n = Json.Str(ReadJsonObject(FS.Join(appDir, "app.json")), "name");
            if (n == null) return null;
            n = n.Trim();
            return n.Length == 0 ? null : n;
        }

        // feature: card.update_offer
        /// <summary>The version in g80apps/id/.package.json (written by the apply step), null for a card made
        /// otherwise.</summary>
        public static string InstalledVersion(string appDir)
        {
            Dictionary<string, object> m = ReadJsonObject(FS.Join(appDir, InstalledRecord));
            string v = Json.Str(m, "version");
            if (v == null || !Semver.IsValid(v) || Json.Str(m, "id") != FS.BaseName(appDir)) return null;
            return v;
        }

        public static string ReadXmlVersion(string path)
        {
            if (!FS.IsFile(path)) return null;
            string text;
            try { text = FS.ReadTextReplacing(path); }
            catch (Exception) { return null; }
            string[] m = Py.Search("<version>([^<]+)</version>", text);
            if (m == null || m[1] == null) return null;
            string s = m[1].Trim();
            return s.Length == 0 ? null : s;
        }

        public static string OwnUpgradeXmlPath(string root, string state, List<Pair<string, string>> stash)
        {
            string stashXml = FS.Join(root, "g80apps", ".installer", "stash", ".lge.upgrade.xml");
            string rootXml = FS.Join(root, ".lge.upgrade.xml");
            if (state == "armed" || state == "disarming")
            {
                if (FS.IsFile(stashXml)) return stashXml;
                // after step 1 of a cut-off disarm the factory .lge.upgrade.xml is back at the root
                string expected = null;
                foreach (Pair<string, string> s in stash) if (s.First == ".lge.upgrade.xml") expected = s.Second;
                if (expected != null && FS.IsFile(rootXml))
                {
                    try { if (Hash.Sha256File(rootXml) == expected) return rootXml; }
                    catch (Exception) { }
                }
                return null;
            }
            if (FS.IsFile(rootXml) && !Card.IsOurs(FS.Join(root, "AppUpgrade"))) return rootXml;
            return null;
        }

        static string NormalizeReported(string v)
        {
            if (v == null) return null;
            string c = v.Trim();
            return c.Length == 0 || c == "none" || c == "unknown" ? null : c;
        }

        static string ReadStripped(string p)
        {
            try
            {
                if (!FS.IsFile(p)) return null;
                string s = FS.ReadTextReplacing(p).Trim();
                return s.Length == 0 ? null : s;
            }
            catch (Exception) { return null; }
        }

        sealed class Cand
        {
            public string Stamp;
            public long Mtime;
            public string Name;
            public string Dir;
        }

        public static CarReport NewestCarReport(string root)
        {
            string probe = FS.Join(root, "g80probe");
            if (!FS.IsDir(probe)) return null;
            List<Cand> cands = new List<Cand>();
            foreach (string name in FS.ListDirOrEmpty(probe))
            {
                string dir = FS.Join(probe, name);
                if (!FS.IsDir(dir)) continue;
                string rep = FS.Join(dir, "REPORT.txt"), code = FS.Join(dir, "RESULT_CODE");
                if (!FS.IsFile(rep) && !FS.IsFile(code)) continue;
                string[] m = Py.Search("_([0-9]{8}_[0-9]{6})(?:_[0-9]+)?$", name);
                Cand c = new Cand();
                c.Stamp = m != null ? m[1] : "";
                c.Mtime = File.GetLastWriteTimeUtc(FS.IsFile(rep) ? rep : code).Ticks;
                c.Name = name;
                c.Dir = dir;
                cands.Add(c);
            }
            if (cands.Count == 0) return null;
            cands.Sort(delegate (Cand a, Cand b)
            {
                if (a.Stamp != b.Stamp) return Py.CodePointCompare(b.Stamp, a.Stamp);
                if (a.Mtime != b.Mtime) return b.Mtime.CompareTo(a.Mtime);
                return Py.CodePointCompare(b.Name, a.Name);
            });
            string newest = cands[0].Dir;
            string report = "";
            try { if (FS.IsFile(FS.Join(newest, "REPORT.txt"))) report = FS.ReadTextReplacing(FS.Join(newest, "REPORT.txt")); }
            catch (Exception) { }
            string resultCode = ReadStripped(FS.Join(newest, "RESULT_CODE"));
            string resultText = ReadStripped(FS.Join(newest, "RESULT"));
            if (resultText == null && report.Length > 0)
            {
                string[] m = Py.Search("^RESULT:\\s*(.+)$", report, RegexOptions.Multiline);
                if (m != null && m[1] != null) resultText = m[1].Trim();
            }
            string cardShell = null, cardLauncher = null, unitShell = null, unitLauncher = null;
            string[] mc = Py.Search("this card installs shell ([^\\s,]+),\\s*launcher ([^\\s,]+)", report);
            if (mc != null)
            {
                cardShell = NormalizeReported(mc[1]);
                cardLauncher = NormalizeReported(mc[2]);
            }
            string[] mu = Py.Search("on this unit:\\s*shell ([^\\s,]+),\\s*launcher ([^\\s,]+)", report);
            if (mu != null)
            {
                unitShell = NormalizeReported(mu[1]);
                unitLauncher = NormalizeReported(mu[2]);
            }
            string code0 = resultCode ?? "";
            CarReport r = new CarReport();
            if (code0.StartsWith("installed"))
            {
                r.ShellVersion = cardShell ?? unitShell;
                r.LauncherVersion = cardLauncher ?? unitLauncher;
                r.Status = r.ShellVersion != null || r.LauncherVersion != null ? "installed" : "unknown";
            }
            else if (code0.StartsWith("restored") || code0.StartsWith("factory_already"))
            {
                r.Status = "restored";
            }
            else if (code0.StartsWith("already"))
            {
                r.ShellVersion = unitShell ?? cardShell;
                r.LauncherVersion = unitLauncher ?? cardLauncher;
                r.Status = r.ShellVersion != null || r.LauncherVersion != null ? "installed" : "unknown";
            }
            else if (unitShell != null || unitLauncher != null)
            {
                r.ShellVersion = unitShell;
                r.LauncherVersion = unitLauncher;
                r.Status = "installed";
            }
            else if (mu != null)
            {
                r.Status = "not_installed";
            }
            else
            {
                r.Status = "unknown";
            }
            r.Folder = "g80probe/" + FS.BaseName(newest);
            r.ResultCode = resultCode;
            r.ResultText = resultText;
            return r;
        }

        /// <summary>The car's map program is on the card (also after G80 Map Trimmer, which leaves out the update
        /// files), or OEM map content with an update manifest.</summary>
        public static bool IsMapCard(string mount)
        {
            if (FS.IsFile(FS.Join(mount, "Bin", "AppNavi"))) return true;
            if (!FS.IsFile(FS.Join(mount, ".lge.upgrade.xml")) &&
                !FS.IsFile(FS.Join(mount, "g80apps", ".installer", "stash", ".lge.upgrade.xml"))) return false;
            foreach (string m in OemMarkers) if (FS.Exists(FS.Join(mount, m))) return true;
            return false;
        }

        public static CardInfo Inspect(string mount)
        {
            if (!FS.IsDir(mount)) throw new RecognizeException("mount folder does not exist: " + mount);
            CardState st = Card.State(mount);
            ParsedStateFile parsed = Card.ParseStateFile(FS.Join(mount, "g80apps", ".installer", "STATE"));
            bool isMagic = FS.Lexists(FS.Join(mount, "AppUpgrade.oem")) || FS.Lexists(FS.Join(mount, "g80mod", "oem_stock"));
            CardInfo info = new CardInfo();
            if (isMagic) info.Kind = "magic";
            else if (IsMapCard(mount)) info.Kind = "map_card";
            else if (FS.IsDir(FS.Join(mount, "g80apps"))) info.Kind = "apps_card";
            else info.Kind = "blank";
            info.Mount = mount;
            info.Medium = info.Kind == "map_card" ? "sd" : "usb";
            if (!isMagic) info.FactoryUpdate = Factory.State(mount);
            string own = info.FactoryUpdate == "blocked" ? FS.Join(mount, Factory.Backup) : OwnUpgradeXmlPath(mount, st.State, parsed.Stash);
            info.CardSwVersion = own == null ? null : ReadXmlVersion(own);
            long[] usage = FS.DiskUsage(mount);
            if (isMagic) info.Problems.Add("magic card (AppUpgrade.oem / g80mod/oem_stock): refused");
            if (st.State == "disarming") info.Problems.Add("half-disarmed card (power cut during car disarm): needs a re-arm");
            if ((st.State == "none" || st.State == "disarmed" || st.State == "") && Card.IsOurs(FS.Join(mount, "AppUpgrade")))
                info.Problems.Add("root AppUpgrade is our installer without an armed STATE");
            if (st.G80cpOff) info.Problems.Add("Apps disabled on this card (g80cp_off present)");
            List<string> vers = Card.RootVerFiles(mount);
            if (vers.Count > 1) info.Problems.Add("multiple .ver files at card root (" + vers.Count + ")");
            foreach (string a in st.Apps)
            {
                string v = InstalledVersion(FS.Join(mount, "g80apps", a));
                if (v != null) info.AppVersions[a] = v;
                string n = AppName(FS.Join(mount, "g80apps", a));
                if (n != null) info.AppNames[a] = n;
            }
            info.CardState = st.State;
            info.Action = st.Action;
            info.Apps = st.Apps;
            info.G80cpOff = st.G80cpOff;
            info.ArmedShellVersion = parsed.ArmedShell;
            info.ArmedLauncherVersion = parsed.ArmedLauncher;
            info.AppOrder = ReadAppOrder(mount);
            info.CarReport = NewestCarReport(mount);
            info.FreeBytes = usage[1];
            info.TotalBytes = usage[0];
            return info;
        }
    }
}
