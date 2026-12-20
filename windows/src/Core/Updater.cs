// Anonymous, zero-library self-updater for release builds: SleepPicker's AutoUpdater.cs, made testable.
//
// A HEAD request to GitHub's /releases/latest (no redirect followed) answers 302 with Location
// .../releases/tag/vX.Y.Z, so the newest version is read without the rate-limited API. When it is newer:
//   1. the release's fixed-name asset (G80-Apps-Windows.exe) is downloaded beside the running exe as
//      "<exe>.download" in the background,
//   2. checked: a .NET program (MZ, at least 32 KB) with this app's assembly name and the tag's version; then
//      staged as "<exe>.new",
//   3. the window says "Updating on restart (v0.4.0 -> v0.5.0)",
//   4. when the app exits (or Windows signs out), the running exe is renamed "<exe>.old" (Windows allows
//      renaming a running program, not deleting it) and "<exe>.new" takes its name,
//   5. the next launch deletes "<exe>.old".
// Nothing is replaced where the exe's folder is not writable for this user (Program Files): updates stay off.
// A downloaded update carries no Mark of the Web, so SmartScreen does not ask again.
// Only release builds start it (ENABLE_AUTO_UPDATE, see App/AutoUpdate.cs); the logic is always compiled so
// the tests drive it. Cases: spec/cases/update.json.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace G80Apps
{
    public sealed class UpdaterConfig
    {
        public string LatestUrl;
        public string AssetUrlFormat;  // {0} = tag ("v0.5.0")
        public string ExePath;
        public string AssemblyName;
        public string CurrentVersion;
    }

    // feature: update.self
    public sealed class Updater
    {
        public readonly UpdaterConfig Config;
        readonly object gate = new object();
        bool checking, swapped;
        string targetTag, statusText;
        public event EventHandler StatusChanged;

        public Updater(UpdaterConfig c) { Config = c; }

        string Dir { get { return FS.DirName(Config.ExePath); } }
        public string NewPath { get { return Config.ExePath + ".new"; } }
        public string OldPath { get { return Config.ExePath + ".old"; } }
        public string DownloadPath { get { return Config.ExePath + ".download"; } }

        public bool IsUpdatePending { get { lock (gate) return targetTag != null; } }
        public string TargetTag { get { lock (gate) return targetTag; } }

        public string DisplayStatus
        {
            get { lock (gate) return statusText ?? "Up to date (v" + Config.CurrentVersion + ")"; }
        }

        // ---- pure helpers (spec/cases/update.json)

        /// <summary>The release tag from a Location header: ".../releases/tag/v1.2.3" -> "1.2.3"; else null.</summary>
        public static string VersionFromLocation(string loc)
        {
            if (loc == null) return null;
            string s = loc.Trim();
            if (s.Length == 0) return null;
            int q = s.IndexOfAny(new char[] { '?', '#' });
            if (q >= 0) s = s.Substring(0, q);
            s = s.TrimEnd('/');
            string[] parts = s.Split('/');
            if (parts.Length < 3 || parts[parts.Length - 2] != "tag") return null;
            string tag = parts[parts.Length - 1];
            if (tag.StartsWith("v") || tag.StartsWith("V")) tag = tag.Substring(1);
            return ParseVersion(tag) != null ? tag : null;
        }

        /// <summary>"1.2.3" or "1.2" (missing parts are 0); pre-release or other text is null.</summary>
        public static long[] ParseVersion(string s)
        {
            if (s == null) return null;
            string[] p = s.Split('.');
            if (p.Length < 2 || p.Length > 4) return null;
            long[] o = new long[4];
            for (int i = 0; i < p.Length; i++)
            {
                if (p[i].Length == 0) return null;
                foreach (char c in p[i]) if (c < '0' || c > '9') return null;
                if (!long.TryParse(p[i], NumberStyles.None, CultureInfo.InvariantCulture, out o[i])) return null;
            }
            return o;
        }

        public static bool IsNewer(string remote, string local)
        {
            long[] r = ParseVersion(remote), l = ParseVersion(local);
            if (r == null || l == null) return false;
            for (int i = 0; i < 4; i++)
            {
                if (r[i] != l[i]) return r[i] > l[i];
            }
            return false;
        }

        // ---- checks

        /// <summary>Can this copy replace itself without asking for an administrator?</summary>
        public bool CanReplaceSelf()
        {
            try
            {
                string probe = FS.Join(Dir, ".g80-write-test-" + Guid.NewGuid().ToString("N"));
                File.WriteAllBytes(probe, new byte[0]);
                File.Delete(probe);
                using (FileStream f = new FileStream(Config.ExePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
                return (File.GetAttributes(Config.ExePath) & FileAttributes.ReadOnly) == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Start()
        {
            CleanupOld();
            CheckExistingStaged();
        }

        /// <summary>One check; downloads and stages when newer. Safe from any thread, runs synchronously.</summary>
        public void CheckNow()
        {
            lock (gate)
            {
                if (checking || targetTag != null) return;
                checking = true;
            }
            try
            {
                if (!CanReplaceSelf())
                {
                    SetStatus(null, "Updates are off for this copy (its folder is read-only)");
                    return;
                }
                string tag = VersionFromLocation(Http.RedirectLocation(Config.LatestUrl, 15000));
                if (tag == null || !IsNewer(tag, Config.CurrentVersion)) return;
                if (FS.IsFile(NewPath) && Validate(NewPath, tag))
                {
                    SetStatus(tag, PendingText(tag));
                    return;
                }
                string url = string.Format(CultureInfo.InvariantCulture, Config.AssetUrlFormat, "v" + tag);
                FS.TryRemove(DownloadPath);
                Http.Download(url, DownloadPath, 200L * 1024 * 1024, 120000);
                if (!Validate(DownloadPath, tag)) return;
                FS.TryRemove(NewPath);
                FS.Rename(DownloadPath, NewPath);
                SetStatus(tag, PendingText(tag));
            }
            catch (Exception)
            {
                // network down or no permission: try again at the next check
            }
            finally
            {
                FS.TryRemove(DownloadPath);
                lock (gate) checking = false;
            }
        }

        string PendingText(string tag)
        {
            return "Updating on restart (v" + Config.CurrentVersion + " -> v" + tag + ")";
        }

        void SetStatus(string tag, string text)
        {
            lock (gate)
            {
                targetTag = tag;
                statusText = text;
            }
            EventHandler h = StatusChanged;
            if (h != null) h(this, EventArgs.Empty);
        }

        /// <summary>The version of a .NET program on disk ("1.2.3"), read without running or loading it.</summary>
        public static string ExeVersion(string path, out string assemblyName)
        {
            assemblyName = null;
            try
            {
                AssemblyName n = AssemblyName.GetAssemblyName(path);
                assemblyName = n.Name;
                Version v = n.Version;
                return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The staged file is ours, is the version the tag names, and is a program.</summary>
        public bool Validate(string path, string expectVersion)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 32768) return false;
                using (FileStream fs = File.OpenRead(path))
                {
                    if (fs.ReadByte() != 0x4D || fs.ReadByte() != 0x5A) return false;  // "MZ"
                }
                string name;
                string v = ExeVersion(path, out name);
                if (v == null || name != Config.AssemblyName) return false;
                long[] a = ParseVersion(v), b = ParseVersion(expectVersion);
                if (a == null || b == null) return false;
                for (int i = 0; i < 4; i++) if (a[i] != b[i]) return false;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        void CheckExistingStaged()
        {
            if (!FS.IsFile(NewPath)) return;
            string name;
            string v = ExeVersion(NewPath, out name);
            if (v != null && IsNewer(v, Config.CurrentVersion) && Validate(NewPath, v))
            {
                SetStatus(v, PendingText(v));
                return;
            }
            FS.TryRemove(NewPath);
        }

        /// <summary>On exit: the running exe -> .old, the staged one -> its name. Silent; never blocks exiting.</summary>
        public void ApplyPending()
        {
            lock (gate)
            {
                if (swapped) return;
                swapped = true;
            }
            if (!FS.IsFile(NewPath)) return;
            // checked again right before the swap: the staged file must still be this app, newer, a program
            string name;
            string v = ExeVersion(NewPath, out name);
            if (v == null || !IsNewer(v, Config.CurrentVersion) || !Validate(NewPath, v))
            {
                FS.TryRemove(NewPath);
                return;
            }
            try
            {
                FS.TryRemove(OldPath);
                File.Move(Config.ExePath, OldPath);
            }
            catch (Exception)
            {
                return;
            }
            try
            {
                File.Move(NewPath, Config.ExePath);
            }
            catch (Exception)
            {
                try { File.Move(OldPath, Config.ExePath); }
                catch (Exception) { }
            }
        }

        public void CleanupOld()
        {
            FS.TryRemove(OldPath);
            FS.TryRemove(DownloadPath);
        }
    }
}
