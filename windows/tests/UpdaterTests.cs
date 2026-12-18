// The self-updater end to end, offline: a tiny HTTP server plays GitHub (302 for /releases/latest, the exe for
// the asset); a copy of the built app is replaced by a real build that says 9.9.9 (build.cmd makes both).
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace G80Apps.Tests
{
    /// <summary>One-thread HTTP/1.0 server on 127.0.0.1: enough for HEAD and GET.</summary>
    sealed class StubGitHub
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        public string LatestTag = "v9.9.9";
        public byte[] Asset = new byte[0];
        public int Heads, Gets;
        volatile bool stop;

        public int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
        public string Base { get { return "http://127.0.0.1:" + Port; } }

        public void Start()
        {
            listener.Start();
            Thread th = new Thread(Loop);
            th.IsBackground = true;
            th.Start();
        }

        public void Stop()
        {
            stop = true;
            listener.Stop();
        }

        void Loop()
        {
            while (!stop)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch (Exception) { return; }
                try { Serve(c); }
                catch (Exception) { }
                finally { c.Close(); }
            }
        }

        void Serve(TcpClient c)
        {
            NetworkStream s = c.GetStream();
            StreamReader r = new StreamReader(s, Encoding.ASCII);
            string line = r.ReadLine() ?? "";
            string h;
            while (!string.IsNullOrEmpty(h = r.ReadLine())) { }
            string[] parts = line.Split(' ');
            string method = parts.Length > 0 ? parts[0] : "", path = parts.Length > 1 ? parts[1] : "";
            byte[] body = new byte[0];
            string head;
            if (path.EndsWith("/releases/latest"))
            {
                Heads++;
                head = "HTTP/1.1 302 Found\r\nLocation: https://github.com/x/y/releases/tag/" + LatestTag + "\r\nContent-Length: 0\r\n";
            }
            else if (path.EndsWith("/G80-Apps-Windows.exe"))
            {
                Gets++;
                body = Asset;
                head = "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: " + body.Length + "\r\n";
            }
            else
            {
                head = "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\n";
            }
            byte[] hb = Encoding.ASCII.GetBytes(head + "Connection: close\r\n\r\n");
            s.Write(hb, 0, hb.Length);
            if (method != "HEAD") s.Write(body, 0, body.Length);
            s.Flush();
        }
    }

    static class UpdaterTests
    {
        public static void Run(T t, TestEnv env)
        {
            t.Section("self-updater (a stub GitHub, real builds)");
            if (env.App == null || env.UpdateExe == null || !FS.IsFile(env.App) || !FS.IsFile(env.UpdateExe))
            {
                t.Skip("no --app and --update-exe (build.cmd passes the app and its 9.9.9 build)");
                return;
            }
            string name;
            string current = Updater.ExeVersion(env.App, out name);
            string name9;
            string v9 = Updater.ExeVersion(env.UpdateExe, out name9);
            t.Ok(current != null && name == "G80-Apps-Windows", "the app is a .NET program named G80-Apps-Windows", name + " " + current);
            t.Eq(v9, "9.9.9", "the update build says 9.9.9");
            t.Eq(name9, name, "and has the same name");

            string dir = env.Scratch("updater");
            string exe = FS.Join(dir, "G80-Apps-Windows.exe");
            File.Copy(env.App, exe);
            StubGitHub gh = new StubGitHub();
            gh.Asset = File.ReadAllBytes(env.UpdateExe);
            gh.Start();
            try
            {
                UpdaterConfig cfg = new UpdaterConfig();
                cfg.LatestUrl = gh.Base + "/VladislavEkimtcov/g80-installer/releases/latest";
                cfg.AssetUrlFormat = gh.Base + "/VladislavEkimtcov/g80-installer/releases/download/{0}/G80-Apps-Windows.exe";
                cfg.ExePath = exe;
                cfg.AssemblyName = name;
                cfg.CurrentVersion = current;
                Updater u = new Updater(cfg);
                int changes = 0;
                u.StatusChanged += delegate { Interlocked.Increment(ref changes); };
                t.True(u.CanReplaceSelf(), "a copy in a writable folder can replace itself");
                u.Start();
                t.False(u.IsUpdatePending, "nothing staged at first");
                t.Eq(u.DisplayStatus, "Up to date (v" + current + ")", "says up to date");

                gh.LatestTag = "v" + current;
                u.CheckNow();
                t.False(u.IsUpdatePending, "the same version is not an update");
                t.Eq(gh.Gets, 0, "nothing downloaded");

                gh.LatestTag = "v9.9.9";
                u.CheckNow();
                t.True(u.IsUpdatePending, "9.9.9 is staged");
                t.Eq(u.DisplayStatus, "Updating on restart (v" + current + " -> v9.9.9)", "the window says so");
                t.True(FS.IsFile(exe + ".new") && !FS.IsFile(exe + ".download"), "staged as <exe>.new, the download gone");
                t.True(changes >= 1, "the window is told");
                int gets = gh.Gets;
                u.CheckNow();
                t.Eq(gh.Gets, gets, "no second download once staged");

                // a fresh start finds the staged update again
                Updater again = new Updater(cfg);
                again.Start();
                t.True(again.IsUpdatePending, "a restart before the swap still knows the update");

                u.ApplyPending();
                string nm;
                t.Eq(Updater.ExeVersion(exe, out nm), "9.9.9", "on exit the new build takes the exe's name");
                t.True(FS.IsFile(exe + ".old") && !FS.IsFile(exe + ".new"), "the old one is kept as .old");
                Updater next = new Updater(cfg);
                next.Start();
                t.False(FS.IsFile(exe + ".old"), "the next start deletes .old");

                // a wrong asset is refused
                string dir2 = env.Scratch("updater_bad");
                string exe2 = FS.Join(dir2, "G80-Apps-Windows.exe");
                File.Copy(env.App, exe2);
                gh.Asset = File.ReadAllBytes(env.App);  // says the current version, not 9.9.9
                cfg.ExePath = exe2;
                Updater bad = new Updater(cfg);
                bad.CheckNow();
                t.False(bad.IsUpdatePending, "an asset that is not the tag's version is refused");
                t.False(FS.IsFile(exe2 + ".new") || FS.IsFile(exe2 + ".download"), "and nothing is left beside the exe");
                gh.Asset = Encoding.ASCII.GetBytes("MZ not really a program");
                bad.CheckNow();
                t.False(bad.IsUpdatePending, "a file that is no program is refused");
            }
            finally
            {
                gh.Stop();
            }
        }
    }
}
