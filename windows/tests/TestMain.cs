// Console test runner for the Windows installer (no NuGet, no test framework: compiled by the in-box csc).
//   g80tests.exe --repo <g80-installer> [--platform <g80-platform>] [--app <built exe>] [--update-exe <9.9.9 build>]
//   g80tests.exe <g80-platform>                       (crypto only, as step 1 ran)
// Reads spec/ (texts, cases, vectors exported from the Python reference) so the port stays in lockstep.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace G80Apps.Tests
{
    public sealed class T
    {
        public int Pass, Fail, Skipped;
        public readonly List<string> Failures = new List<string>();
        string section = "";

        public void Section(string name)
        {
            section = name;
            Console.WriteLine();
            Console.WriteLine("== " + name);
        }

        public void True(bool ok, string what) { Ok(ok, what, ""); }

        public void Ok(bool ok, string what, string detail)
        {
            if (ok)
            {
                Pass++;
                Console.WriteLine("  PASS " + what);
            }
            else
            {
                Fail++;
                Console.WriteLine("  FAIL " + what + (string.IsNullOrEmpty(detail) ? "" : ": " + detail));
                Failures.Add(section + ": " + what);
            }
        }

        public void False(bool v, string what) { True(!v, what); }

        public void Eq(string got, string want, string what)
        {
            Ok(got == want, what, "got " + Show(got) + ", want " + Show(want));
        }

        public void Eq(long got, long want, string what) { Ok(got == want, what, "got " + got + ", want " + want); }
        public void Eq(bool got, bool want, string what) { Ok(got == want, what, "got " + got + ", want " + want); }

        public void Eq(IList<string> got, IList<string> want, string what)
        {
            bool same = got != null && want != null && got.Count == want.Count;
            if (same) for (int i = 0; i < got.Count; i++) if (got[i] != want[i]) same = false;
            Ok(same, what, "got [" + (got == null ? "null" : string.Join(", ", got)) + "], want [" + (want == null ? "null" : string.Join(", ", want)) + "]");
        }

        static string Show(string s) { return s == null ? "null" : "'" + s + "'"; }

        public void Skip(string what)
        {
            Skipped++;
            Console.WriteLine("  SKIP " + what);
        }

        public void Throws(string what, string contains, Action body)
        {
            try
            {
                body();
                Ok(false, what, "no error");
            }
            catch (Exception e)
            {
                Ok(contains == null || e.Message.Contains(contains), what, "error was: " + e.Message);
            }
        }
    }

    public sealed class TestEnv
    {
        public string Repo, Platform, App, UpdateExe, Tmp;
        public string Spec { get { return FS.Join(Repo, "spec"); } }

        public string Scratch(string name)
        {
            string p = FS.Join(Tmp, name);
            FS.TryRemove(p);
            FS.Mkdirs(p);
            return p;
        }
    }

    public static class TestUtil
    {
        public static Dictionary<string, object> LoadJson(string path)
        {
            try { return Json.Parse(File.ReadAllBytes(path)) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
            catch (Exception) { return new Dictionary<string, object>(); }
        }

        public static List<Dictionary<string, object>> Cases(Dictionary<string, object> doc, string key)
        {
            List<Dictionary<string, object>> o = new List<Dictionary<string, object>>();
            List<object> l = Json.List(doc, key);
            if (l != null) foreach (object x in l) if (x is Dictionary<string, object>) o.Add((Dictionary<string, object>)x);
            return o;
        }

        public static void CopyTree(string src, string dst)
        {
            FS.TryRemove(dst);
            FS.Mkdirs(dst);
            if (!FS.IsDir(src)) return;
            foreach (string d in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
                FS.Mkdirs(FS.Join(dst, d.Substring(src.Length).TrimStart(FS.Sep, '/')));
            foreach (string f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
                File.Copy(f, FS.Join(dst, f.Substring(src.Length).TrimStart(FS.Sep, '/')), true);
        }

        public static int Run(string exe, string args, out string output)
        {
            output = "";
            try
            {
                ProcessStartInfo si = new ProcessStartInfo(exe, args);
                si.UseShellExecute = false;
                si.RedirectStandardOutput = true;
                si.RedirectStandardError = true;
                si.CreateNoWindow = true;
                using (Process p = Process.Start(si))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    output = o + p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            catch (Exception e)
            {
                output = e.Message;
                return -1;
            }
        }
    }

    static class TestMain
    {
        static string Arg(string[] args, string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        /// <summary>tools/emulator_dryrun.sh --native windows: the Flow from welcome to done on a prepared card, the
        /// same checks as the reference's step 3 (PASS/FAIL lines, exit 1 on any failure).</summary>
        static int FlowDryRun(string[] args)
        {
            string src = args[1], drives = args[2], cfg = args[3];
            string repo = Arg(args, "--repo");
            if (repo != null) Texts.OverridePath = FS.Join(repo, "spec", "texts.json");
            int fails = 0;
            Action<bool, string, string> check = delegate (bool ok, string what, string detail)
            {
                Console.WriteLine("  " + (ok ? "PASS " : "FAIL ") + what + (ok ? "" : ": " + detail));
                if (!ok) fails++;
            };
            List<string> ejected = new List<string>();
            Flow flow = new Flow(cfg, delegate { return Drives.ListFake(drives); }, delegate (string m) { lock (ejected) ejected.Add(m); }, src, null);
            flow.NextFromWelcome(true, false);
            CardSummary s = flow.GetCardSummary();
            check(flow.State == FlowState.Card && s.Title == Texts.T("card_title_map"), "the card is found and called a map card", flow.State + " " + s.Title + " " + flow.ErrorMessage);
            Dictionary<string, AppOption> opts = new Dictionary<string, AppOption>();
            foreach (AppOption o in flow.AppOptions) opts[o.Id] = o;
            List<string> want = Py.Split(Arg(args, "--apps") ?? "carplay durak q20 broadsheet");
            bool all = want.TrueForAll(opts.ContainsKey);
            check(all, "the apps are offered (" + string.Join(", ", want) + ")", string.Join(" ", Py.Sorted(opts.Keys)));
            check(opts.ContainsKey("carplay") && opts["carplay"].Allowed && opts["carplay"].SelectedByDefault, "CarPlay allowed and ticked by default", "");
            flow.SetSelectedApps(want);
            check(flow.StartInstall(true), "Install starts", "");
            flow.WaitIdle(300000);
            check(flow.State == FlowState.Done, "done screen", flow.State + " " + flow.ErrorTitle + " " + flow.ErrorMessage);
            check(flow.DoneMessage == Texts.T("done_update_needed"), "done: the car needs the update", flow.DoneMessage);
            check(ejected.Count == 1, "the card was ejected once", string.Join(" ", ejected));
            CardState st = null;
            try { st = Card.State(FS.Join(drives, "GENESIS_SD")); }
            catch (Exception) { }
            check(st != null && string.Join(" ", st.Apps) == string.Join(" ", Py.Sorted(want)), "the card holds the apps", st == null ? "no state" : st.Formatted);
            if (st != null) Console.WriteLine("  card: " + st.Formatted.Replace("\n", "; "));
            return fails == 0 ? 0 : 1;
        }

        static int Main(string[] args)
        {
            if (args.Length >= 4 && args[0] == "flow-dryrun") return FlowDryRun(args);
            string repo = Arg(args, "--repo");
            string platform = Arg(args, "--platform") ?? Environment.GetEnvironmentVariable("G80_PLATFORM");
            if (args.Length > 0 && !args[0].StartsWith("--")) platform = args[0];
            if (repo == null)
            {
                string here = AppDomain.CurrentDomain.BaseDirectory;
                foreach (string c in new string[] { FS.Join(here, "..", ".."), FS.Join(here, "..", "..", ".."), Directory.GetCurrentDirectory() })
                    if (FS.IsFile(FS.Join(c, "spec", "texts.json"))) { repo = FS.Resolve(c); break; }
            }
            if (platform == null && repo != null)
            {
                foreach (string c in new string[] { FS.Join(repo, "..", "g80-platform"), FS.Join(repo, "g80-platform") })
                    if (FS.IsDir(FS.Join(c, "tests", "vectors"))) { platform = FS.Resolve(c); break; }
            }
            T t = new T();
            if (platform != null && FS.IsDir(FS.Join(platform, "tests", "vectors")))
                CryptoTests.Run(t, FS.Join(platform, "tests", "vectors", "index"));
            else
                t.Skip("crypto vectors: no g80-platform (pass --platform or set G80_PLATFORM)");
            if (repo == null)
            {
                Console.WriteLine("no repo (pass --repo <g80-installer>): only the crypto tests ran");
            }
            else
            {
                TestEnv env = new TestEnv();
                env.Repo = repo;
                env.Platform = platform;
                env.App = Arg(args, "--app");
                env.UpdateExe = Arg(args, "--update-exe");
                env.Tmp = FS.Join(Path.GetTempPath(), "g80win-tests-" + Process.GetCurrentProcess().Id);
                FS.Mkdirs(env.Tmp);
                // never the real default source over the network in tests (as the reference's tests)
                Environment.SetEnvironmentVariable("G80_DEFAULT_PUBKEY_FILE", FS.Join(repo, "tests", "fixtures", "default_placeholder.pub"));
                Texts.OverridePath = FS.Join(repo, "spec", "texts.json");
                CoreTests.Run(t, env);
                CoreTests.CardVectors(t, env);
                CoreTests.CopyFirst(t, env);
                CoreTests.RealDrives(t);
                FlowTests.Run(t, env);
                UpdaterTests.Run(t, env);
                FS.TryRemove(env.Tmp);
            }
            Console.WriteLine();
            Console.WriteLine(string.Format("{0} passed, {1} failed, {2} skipped", t.Pass, t.Fail, t.Skipped));
            foreach (string f in t.Failures) Console.WriteLine("  FAILED: " + f);
            return t.Fail == 0 ? 0 : 1;
        }
    }
}
