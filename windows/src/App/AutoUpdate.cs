// Release builds only (ENABLE_AUTO_UPDATE, set by build.cmd --release and the release workflow): wires the
// Updater to GitHub Releases, a first check immediately on launch, then every 4 hours and when the PC wakes.
// Developer builds compile the stubs, so a copy run from a work tree never replaces itself.
using System;
using System.Reflection;
using System.Threading;

namespace G80Apps.App
{
    public static class AutoUpdate
    {
        public static event EventHandler StatusChanged;
        /// <summary>The screenshot tour shows the pending-update footer with this.</summary>
        public static string ShowcaseStatus;

        public static void RaiseStatusChanged()
        {
            EventHandler h = StatusChanged;
            if (h != null) h(null, EventArgs.Empty);
        }

        public static string CurrentVersion
        {
            get
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                return v.Major + "." + v.Minor + "." + Math.Max(0, v.Build);
            }
        }

#if ENABLE_AUTO_UPDATE
        public const string LatestUrl = "https://github.com/VladislavEkimtcov/g80-installer/releases/latest";
        public const string AssetUrlFormat = "https://github.com/VladislavEkimtcov/g80-installer/releases/download/{0}/G80-Apps-Windows.exe";
        static Updater updater;
        static Timer timer;

        public static bool IsEnabled { get { return true; } }

        public static string StatusText
        {
            get { return ShowcaseStatus ?? (updater != null ? updater.DisplayStatus : null); }
        }

        public static void Start()
        {
            Assembly a = Assembly.GetExecutingAssembly();
            UpdaterConfig c = new UpdaterConfig();
            c.LatestUrl = LatestUrl;
            c.AssetUrlFormat = AssetUrlFormat;
            c.ExePath = a.Location;
            c.AssemblyName = a.GetName().Name;
            c.CurrentVersion = CurrentVersion;
            Updater u = new Updater(c);
            u.StatusChanged += delegate { RaiseStatusChanged(); };
            updater = u;
            ThreadPool.QueueUserWorkItem(delegate
            {
                u.Start();
                if (!u.IsUpdatePending) u.CheckNow();
            });
            timer = new Timer(delegate { CheckAsync(); }, null, TimeSpan.FromHours(4), TimeSpan.FromHours(4));
            Microsoft.Win32.SystemEvents.PowerModeChanged += delegate (object s, Microsoft.Win32.PowerModeChangedEventArgs e)
            {
                if (e.Mode == Microsoft.Win32.PowerModes.Resume) CheckAsync();
            };
        }

        public static void CheckAsync()
        {
            Updater u = updater;
            if (u == null || u.IsUpdatePending) return;
            ThreadPool.QueueUserWorkItem(delegate { u.CheckNow(); });
        }

        public static void ApplyPending()
        {
            if (updater != null) updater.ApplyPending();
        }
#else
        public static bool IsEnabled { get { return false; } }
        public static string StatusText { get { return ShowcaseStatus; } }
        public static void Start() { }
        public static void CheckAsync() { }
        public static void ApplyPending() { }
#endif
    }
}
