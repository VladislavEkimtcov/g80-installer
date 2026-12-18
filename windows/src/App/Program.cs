// G80 Apps for Windows: WPF on the .NET Framework 4.8 that Windows 10 and 11 carry, nothing to install.
// Arguments (developers and tests only):
//   --fake-drives <dir>     every subfolder is a drive; eject only logs (as the reference's --fake-drives)
//   --source <url|folder>   use only this source
//   --config-dir <dir>      instead of %APPDATA%\G80 Apps
//   --screenshot-tour <dir> walk every screen and save PNGs there, then quit (with --fake-drives)
//   --tour-extra-source <folder>, --today <yyyy-mm-dd>
using System;
using System.Runtime.InteropServices;
using System.Threading;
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
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowW(string cls, string title);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

        static Mutex single;
        static DateTime lastCrashBox = DateTime.MinValue;

        [STAThread]
        public static int Main(string[] args)
        {
            LaunchOptions o = LaunchOptions.Parse(args);
            string logDir = o.ConfigDir ?? Config.DefaultDir;
            // feature: flow.fail_safe
            // One window per signed-in person: a second copy would write the same card at the same time. A second
            // start brings the first window forward instead (developer runs with fake drives may run side by side).
            if (o.FakeDrives == null)
            {
                bool first;
                single = new Mutex(true, "Local\\G80Apps.Installer", out first);
                if (!first)
                {
                    IntPtr h = FindWindowW(null, Texts.T("app_title"));
                    if (h != IntPtr.Zero)
                    {
                        ShowWindow(h, 9);  // SW_RESTORE
                        SetForegroundWindow(h);
                    }
                    return 0;
                }
            }
            // Anything nobody planned for: logged, and the window stays up with plain words instead of the
            // Windows crash dialog (the card steps themselves end on the error screen, see Flow.Guarded).
            AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e)
            {
                InstallerLog.Write("unhandled_error fatal=" + e.IsTerminating + " error=" + e.ExceptionObject, logDir);
            };
            Application app = new Application();
            app.DispatcherUnhandledException += delegate (object s, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
            {
                InstallerLog.Write("window_error error=" + e.Exception, logDir);
                e.Handled = true;
                if ((DateTime.UtcNow - lastCrashBox).TotalSeconds > 5)
                {
                    lastCrashBox = DateTime.UtcNow;
                    MessageBox.Show(Texts.T("err_generic"), Texts.T("app_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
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
