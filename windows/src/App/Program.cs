// G80 Apps for Windows: WPF on the .NET Framework 4.8 that Windows 10 and 11 carry, nothing to install.
// Arguments (developers and tests only):
//   --fake-drives <dir>     every subfolder is a drive; eject only logs (as the reference's --fake-drives)
//   --source <url|folder>   use only this source
//   --config-dir <dir>      instead of %APPDATA%\G80 Apps
//   --screenshot-tour <dir> walk every screen and save PNGs there, then quit (with --fake-drives)
//   --tour-extra-source <folder>, --today <yyyy-mm-dd>
using System;
using System.Windows;

namespace G80Apps.App
{
    // feature: dev.fake_drives
    public sealed class LaunchOptions
    {
        public string FakeDrives, Source, ConfigDir, TourOut, TourExtraSource, Today;

        public static LaunchOptions Parse(string[] args)
        {
            LaunchOptions o = new LaunchOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string next = i + 1 < args.Length ? args[i + 1] : null;
                switch (args[i])
                {
                    case "--fake-drives": o.FakeDrives = next; i++; break;
                    case "--source": o.Source = next; i++; break;
                    case "--config-dir": o.ConfigDir = next; i++; break;
                    case "--screenshot-tour": o.TourOut = next; i++; break;
                    case "--tour-extra-source": o.TourExtraSource = next; i++; break;
                    case "--today": o.Today = next; i++; break;
                }
            }
            return o;
        }
    }

    public static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            LaunchOptions o = LaunchOptions.Parse(args);
            Application app = new Application();
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            string cfg = o.ConfigDir;
            ListDrivesFn list = null;
            EjectFn eject = null;
            if (o.FakeDrives != null)
            {
                string fake = o.FakeDrives;
                list = delegate { return Drives.ListFake(fake); };
                eject = delegate (string mount) { InstallerLog.Write("fake_eject mount=" + mount, cfg ?? Config.DefaultDir); };
            }
            Func<string> today = null;
            if (o.Today != null)
            {
                string d = o.Today;
                today = delegate { return d; };
            }
            Flow flow = new Flow(cfg, list, eject, o.Source, today);
            MainWindow w = new MainWindow(flow);
            AutoUpdate.StatusChanged += delegate
            {
                w.Dispatcher.BeginInvoke(new Action(delegate { RefreshUpdateStatus(w); }));
            };
            if (o.TourOut == null) AutoUpdate.Start();
            RefreshUpdateStatus(w);
            app.Exit += delegate { AutoUpdate.ApplyPending(); };
            app.SessionEnding += delegate (object s, SessionEndingCancelEventArgs e)
            {
                if (flow.IsBusy()) e.Cancel = true;
                else AutoUpdate.ApplyPending();
            };
            if (o.TourOut != null)
            {
                w.Loaded += delegate
                {
                    new ScreenshotTour(w, o.TourOut, o.TourExtraSource, delegate { w.Close(); }).Run();
                };
            }
            return app.Run(w);
        }

        static void RefreshUpdateStatus(MainWindow w)
        {
            string s = AutoUpdate.StatusText;
            bool pending = s != null && s.StartsWith("Updating on restart");
            w.SetFooter(pending ? s : null);
        }
    }
}
