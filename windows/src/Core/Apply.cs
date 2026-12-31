// Apply a plan to a card, clean "._*" files, re-read and verify every written file: apply.py (mac: Apply.swift).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace G80Apps
{
    public sealed class ApplyException : G80Exception
    {
        public ApplyException(string m) : base(m) { }
    }

    public sealed class ApplyReport
    {
        public string Mount;
        public string ArmAction;
        public List<string> Apps;
        public int VerifiedFiles;
        public long VerifiedBytes;
        public int RemovedDotFiles;
        public CardState State;
    }

    /// <summary>installer.log with the reference's rotation (256 KB, 3 backups) and line format.</summary>
    public static class InstallerLog
    {
        const long MaxBytes = 256 * 1024;
        const int Backups = 3;
        static readonly object Gate = new object();

        public static string PathIn(string configDir) { return FS.Join(configDir, "installer.log"); }

        public static void Write(string message, string configDir)
        {
            lock (Gate)
            {
                try
                {
                    string p = PathIn(configDir);
                    FS.Mkdirs(configDir);
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture) + " INFO " + message + "\n";
                    byte[] data = FS.Utf8.GetBytes(line);
                    if (FS.IsFile(p) && FS.Size(p) + data.Length > MaxBytes)
                    {
                        for (int i = Backups - 1; i >= 1; i--)
                        {
                            string src = p + "." + i;
                            if (FS.Exists(src))
                            {
                                FS.TryRemove(p + "." + (i + 1));
                                try { FS.Rename(src, p + "." + (i + 1)); }
                                catch (Exception) { }
                            }
                        }
                        FS.TryRemove(p + ".1");
                        try { FS.Rename(p, p + ".1"); }
                        catch (Exception) { }
                    }
                    using (FileStream f = new FileStream(p, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                        f.Write(data, 0, data.Length);
                }
                catch (Exception) { }
            }
        }
    }

    public delegate void ApplyProgress(string stage, int current, int total);

    // feature: apply.verify, apply.clean_dot_files
    public static class Applier
    {
        public static int CleanDotUnderscore(string root)
        {
            int removed = 0;
            if (FS.IsDir(root))
            {
                foreach (string e in FS.ListDirOrEmpty(root))
                {
                    if (!e.StartsWith("._")) continue;
                    string p = FS.Join(root, e);
                    if (FS.IsFile(p))
                    {
                        try { FS.Remove(p); removed++; }
                        catch (Exception) { }
                    }
                }
            }
            string g = FS.Join(root, "g80apps");
            if (FS.IsDir(g))
            {
                FS.Walk(g, delegate (string dir, List<string> dirs, List<string> files)
                {
                    foreach (string f in files)
                    {
                        if (!f.StartsWith("._")) continue;
                        try { FS.Remove(FS.Join(dir, f)); removed++; }
                        catch (Exception) { }
                    }
                    return dirs;
                });
            }
            return removed;
        }

        /// <summary>Each app package's own package.json at g80apps/id/.package.json: what version is on the card.
        /// The launcher reads only app.json and pack_app leaves dot files out. Returns (path, sha256) to verify.</summary>
        public static List<Pair<string, string>> WriteInstalledRecords(string root, List<string> appPkgs)
        {
            List<Pair<string, string>> o = new List<Pair<string, string>>();
            foreach (string ap in appPkgs)
            {
                byte[] data = new ZipReader(ap).Read("package.json");
                Dictionary<string, object> m = null;
                try { m = Json.Parse(data) as Dictionary<string, object>; }
                catch (Exception) { }
                string id = Json.Str(m, "id");
                if (id == null) throw new ApplyException("no package.json id in " + ap);
                string dst = FS.Join(root, "g80apps", id, Recognize.InstalledRecord);
                FS.WritePlain(dst, data);
                o.Add(new Pair<string, string>(dst, Hash.Sha256Hex(data)));
            }
            return o;
        }

        // feature: card.app_order
        /// <summary>The preferred launcher tile order to g80apps/.order.json (copy-first). Returns (path, sha256) to verify.
        /// Nothing is written for an empty order (reference: write_app_order).</summary>
        public static List<Pair<string, string>> WriteAppOrder(string root, List<string> order)
        {
            List<Pair<string, string>> o = new List<Pair<string, string>>();
            List<object> ids = new List<object>();
            foreach (string id in order) if (!string.IsNullOrEmpty(id)) ids.Add(id);
            if (ids.Count == 0) return o;
            Dictionary<string, object> doc = new Dictionary<string, object>();
            doc["order"] = ids;
            byte[] data = FS.Utf8.GetBytes(Json.DumpsPython(doc) + "\n");
            string dst = FS.Join(root, "g80apps", Recognize.OrderFile);
            FS.WritePlain(dst, data);
            o.Add(new Pair<string, string>(dst, Hash.Sha256Hex(data)));
            return o;
        }

        public static List<Pair<string, string>> ExpectedCoreTargets(Dictionary<string, object> coreMeta, string arm)
        {
            Dictionary<string, object> files = Json.Obj(coreMeta, "files") ?? new Dictionary<string, object>();
            List<Pair<string, string>> o = new List<Pair<string, string>>();
            foreach (string arc in Py.Sorted(files.Keys))
            {
                string sha = (string)files[arc];
                if (arc == "payload/AppUpgrade")
                {
                    o.Add(new Pair<string, string>("AppUpgrade", sha));
                }
                else if (arc.StartsWith("payload/installer/"))
                {
                    string rel = arc.Substring("payload/installer/".Length);
                    if (rel == "manifest." + arm) o.Add(new Pair<string, string>("g80apps/.installer/manifest", sha));
                    else if (rel.StartsWith("manifest.")) continue;
                    else if (rel.StartsWith("guide/") || rel.StartsWith("tools/")) o.Add(new Pair<string, string>("g80apps/.installer/" + rel, sha));
                    else if (rel.StartsWith("payload/")) { if (arm != "stock") o.Add(new Pair<string, string>("g80apps/.installer/" + rel, sha)); }
                    else if (rel.StartsWith("tree/") || rel == "launcher.list") { if (arm == "install") o.Add(new Pair<string, string>("g80apps/.installer/" + rel, sha)); }
                }
            }
            return o;
        }

        public static Pair<int, long> VerifyWritten(string root, List<string> appPkgs, string corePath, string arm,
                                                    List<Pair<string, string>> extra, ApplyProgress progress)
        {
            List<Pair<string, string>> checks = new List<Pair<string, string>>();
            foreach (string ap in appPkgs)
            {
                Dictionary<string, object> meta = Package.Read(ap);
                string id = (string)meta["id"];
                Dictionary<string, object> files = (Dictionary<string, object>)meta["files"];
                foreach (string arc in Py.Sorted(files.Keys))
                    checks.Add(new Pair<string, string>(FS.Join(root, "g80apps", id, arc.Substring("payload/".Length)), (string)files[arc]));
            }
            if (arm != null && corePath != null)
            {
                Dictionary<string, object> cm = Package.Read(corePath);
                foreach (Pair<string, string> t in ExpectedCoreTargets(cm, arm)) checks.Add(new Pair<string, string>(FS.Join(root, t.First), t.Second));
                foreach (Pair<string, string> r in Card.ParseStateFile(FS.Join(root, "g80apps", ".installer", "STATE")).Root)
                    checks.Add(new Pair<string, string>(FS.Join(root, r.First), r.Second));
            }
            checks.AddRange(extra);
            long bytes = 0;
            for (int i = 0; i < checks.Count; i++)
            {
                string p = checks[i].First, sha = checks[i].Second;
                if (!FS.IsFile(p)) throw new ApplyException("verification failed: missing written file " + p);
                string actual = Hash.Sha256File(p);
                if (actual != sha) throw new ApplyException("verification failed for " + p + ": expected sha256 " + sha + ", got " + actual);
                bytes += FS.Size(p);
                if (progress != null) progress("verify", i + 1, checks.Count);
            }
            return new Pair<int, long>(checks.Count, bytes);
        }

        public static List<Pair<string, string>> CopyDirPlainWithHashes(string src, string dst)
        {
            List<Pair<string, string>> recorded = new List<Pair<string, string>>();
            FS.Mkdirs(dst);
            string top = src.TrimEnd(FS.Sep, '/');
            FS.Walk(top, delegate (string dir, List<string> dirs, List<string> files)
            {
                string rel = string.Equals(dir, top, StringComparison.Ordinal) ? "" : FS.Rel(top, dir);
                string target = rel.Length == 0 ? dst : FS.Join(dst, rel);
                FS.Mkdirs(target);
                foreach (string f in files)
                {
                    if (f.StartsWith("._")) continue;
                    string s = FS.Join(dir, f);
                    if (!FS.IsRegularNoFollow(s)) continue;
                    byte[] data = FS.ReadBytes(s);
                    string d = FS.Join(target, f);
                    FS.WritePlain(d, data);
                    recorded.Add(new Pair<string, string>(d, Hash.Sha256Hex(data)));
                }
                return dirs.FindAll(delegate (string x) { return !x.StartsWith("."); });
            });
            return recorded;
        }

        public static ApplyReport Apply(Plan plan, string mount, Dictionary<string, string> pkgPaths, string corePath,
                                        ApplyProgress progress, string configDir, string updateDir)
        {
            if (plan.Blockers.Count > 0) throw new ApplyException("cannot apply blocked plan: " + string.Join("; ", plan.Blockers));
            if (!FS.IsDir(mount)) throw new ApplyException("card mount does not exist: " + mount);
            if (plan.ArmAction != null && corePath == null) throw new ApplyException("plan requires arming, but no core_path was provided");
            List<string> appPkgs = new List<string>();
            foreach (Dictionary<string, object> e in plan.Packages)
            {
                string pid = (string)e["id"];
                string pp;
                if (!pkgPaths.TryGetValue(pid, out pp)) throw new ApplyException("missing local package path for '" + pid + "'");
                appPkgs.Add(pp);
            }
            if (progress != null) progress("prepare", 0, 1);
            string tmpDir = null;
            bool wasBlocked = false;
            List<Pair<string, string>> keptRaw = new List<Pair<string, string>>();
            List<Pair<string, string>> extraVerified = new List<Pair<string, string>>();
            try
            {
                // "Remove Apps from my car" keeps the apps already on the card
                if (plan.KeepExistingApps)
                {
                    string g = FS.Join(mount, "g80apps");
                    if (FS.IsDir(g))
                    {
                        tmpDir = FS.Join(FS.TempDir, "g80inst_keep_" + Guid.NewGuid().ToString("N"));
                        FS.Mkdirs(tmpDir);
                        foreach (string name in Py.Sorted(FS.ListDir(g)))
                        {
                            if (name.StartsWith(".")) continue;
                            string appDir = FS.Join(g, name);
                            if (!FS.IsDir(appDir)) continue;
                            if (FS.IsFile(FS.Join(appDir, "app.json")))
                            {
                                string outp = FS.Join(tmpDir, name + ".g80pkg");
                                // keep the version the card says it has (app.json's version is the protocol's)
                                try
                                {
                                    Package.PackApp(appDir, outp, Recognize.InstalledVersion(appDir));
                                    appPkgs.Add(outp);
                                    continue;
                                }
                                catch (Exception) { }
                            }
                            string backup = FS.Join(tmpDir, "raw", name);
                            CopyDirPlainWithHashes(appDir, backup);
                            keptRaw.Add(new Pair<string, string>(name, backup));
                        }
                    }
                }
                if (progress != null) progress("install", 0, 1);
                try
                {
                    // The block comes off first: our own offer is made from the card's own version (Factory.cs).
                    wasBlocked = Factory.State(mount) == "blocked";
                    bool wantBlock = plan.BlockFactory ?? wasBlocked;
                    Factory.Unblock(mount);
                    Card.Install(mount, corePath, plan.ArmAction, updateDir, appPkgs, null, null);
                    foreach (Pair<string, string> k in keptRaw)
                        extraVerified.AddRange(CopyDirPlainWithHashes(k.Second, FS.Join(mount, "g80apps", k.First)));
                    extraVerified.AddRange(WriteInstalledRecords(mount, appPkgs));
                    if (plan.AppOrder != null) extraVerified.AddRange(WriteAppOrder(mount, plan.AppOrder));
                    if (wantBlock)
                    {
                        extraVerified.AddRange(Factory.Block(mount));
                        wasBlocked = false;      // done: nothing to put back below
                    }
                }
                catch (CardException e)
                {
                    throw new ApplyException("g80card install failed: " + e.Message);
                }
                catch (ReadBackException e)
                {
                    // written, but it did not read back the same: the card is failing (err_verify)
                    throw new ApplyException(e.Message);
                }
                catch (IOException e)
                {
                    // the card said no: a locked card ("The media is write protected": the switch on its side), a
                    // full or worn card; the plain words for that are err_write ("check that the lock switch is off")
                    throw new ApplyException("could not write to the card: " + e.Message);
                }
                catch (UnauthorizedAccessException e)
                {
                    throw new ApplyException("could not write to the card: " + e.Message);
                }
                int removed = CleanDotUnderscore(mount);
                FS.SyncAll();
                Pair<int, long> v = VerifyWritten(mount, appPkgs, corePath, plan.ArmAction, extraVerified, progress);
                FS.SyncAll();
                CardState st = Card.State(mount);
                InstallerLog.Write("apply mount=" + mount + " action=" + plan.Action + " arm=" + (plan.ArmAction ?? "None") +
                                   " apps=" + (st.Apps.Count == 0 ? "none" : string.Join(",", st.Apps)) + " verified_files=" + v.First +
                                   " verified_bytes=" + v.Second + " removed_dots=" + removed + " factory_update=" + Factory.State(mount), configDir);
                ApplyReport r = new ApplyReport();
                r.Mount = mount;
                r.ArmAction = plan.ArmAction;
                r.Apps = st.Apps;
                r.VerifiedFiles = v.First;
                r.VerifiedBytes = v.Second;
                r.RemovedDotFiles = removed;
                r.State = st;
                return r;
            }
            catch (Exception e)
            {
                if (wasBlocked)
                {
                    try { Factory.Block(mount); }      // a run that failed half way must not leave the factory update open
                    catch (Exception again) { InstallerLog.Write("factory_block_failed mount=" + mount + " error=" + again.Message, configDir); }
                }
                InstallerLog.Write("apply_failed mount=" + mount + " action=" + plan.Action + " error=" + e.Message, configDir);
                throw;
            }
            finally
            {
                if (tmpDir != null) FS.TryRemove(tmpDir);
            }
        }
    }
}
