// --screenshot-tour: walk every screen with fake drives and save the window's content as PNGs
// (docs/screens/windows/). The same screens as the reference's tools/screenshots.py and the Mac tour.
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace G80Apps.App
{
    // feature: dev.screenshots
    public sealed class ScreenshotTour
    {
        readonly MainWindow window;
        readonly string outDir;
        readonly string extraSource;
        readonly Action finish;
        readonly List<KeyValuePair<string, Action>> steps = new List<KeyValuePair<string, Action>>();
        readonly List<string> shots = new List<string>();

        public ScreenshotTour(MainWindow w, string outDir, string extraSource, Action finish)
        {
            window = w;
            this.outDir = outDir;
            this.extraSource = extraSource;
            this.finish = finish;
        }

        Flow F { get { return window.Flow; } }

        void Step(string name, Action a) { steps.Add(new KeyValuePair<string, Action>(name, a)); }

        Drive Named(string label)
        {
            foreach (Drive d in F.Drives) if (d.Label == label) return d;
            return F.Drives.Count > 0 ? F.Drives[0] : null;
        }

        public void Run()
        {
            FS.Mkdirs(outDir);
            window.Width = 1040;
            window.Height = 800;
            Step("01_welcome.png", delegate { });
            Step("02_insert.png", delegate { F.NextFromWelcome(false, false); F.PollDrives(false); });
            Step("03_card.png", delegate { F.SelectDrive(Named("GENESIS_SD"), false); });
            Step("04_backup.png", delegate
            {
                window.ShowcaseBackupFolder("C:\\Users\\you\\Documents\\G80 card backup 2026-12-14");
                F.OpenBackup();
            });
            Step(null, delegate { F.Back(); });
            Step("05_sources.png", delegate
            {
                F.OpenSources();
                if (extraSource != null) F.PreviewSource(extraSource, null, false);
            });
            Step(null, delegate { F.Back(); });
            Step("06_preparing.png", delegate { F.ShowcasePreparing(0.65, Texts.T("prep_step_write")); });
            Step(null, delegate { F.ShowcaseBackToCard(); });
            Step("07_done.png", delegate { F.StartInstall(false); });
            Step("08_error.png", delegate { F.Back(); F.SelectDrive(Named("MAGIC_SD"), false); });
            Step("10_card_updates.png", delegate
            {
                F.Back();
                Drive d = Named("OLD_SD");
                if (d != null && d.Label == "OLD_SD") F.SelectDrive(d, false);
            });
            Step("09_update_pending.png", delegate
            {
                F.StartOver();
                AutoUpdate.ShowcaseStatus = "Updating on restart (v" + AutoUpdate.CurrentVersion + " -> v9.9.9)";
                AutoUpdate.RaiseStatusChanged();
            });
            Next(0);
        }

        void Next(int i)
        {
            if (i >= steps.Count)
            {
                Console.WriteLine("captured " + shots.Count + " screenshot(s) in " + outDir);
                foreach (string s in shots) Console.WriteLine("  " + s);
                finish();
                return;
            }
            steps[i].Value();
            Later(600, delegate
            {
                window.Render();
                Later(400, delegate
                {
                    if (steps[i].Key != null) Snap(steps[i].Key);
                    Next(i + 1);
                });
            });
        }

        void Later(int ms, Action a)
        {
            DispatcherTimer t = new DispatcherTimer(DispatcherPriority.ApplicationIdle, window.Dispatcher);
            t.Interval = TimeSpan.FromMilliseconds(ms);
            t.Tick += delegate
            {
                t.Stop();
                a();
            };
            t.Start();
        }

        void Snap(string name)
        {
            FrameworkElement content = window.Content as FrameworkElement;
            if (content == null) return;
            double dpi = 96 * VisualTreeHelper.GetDpi(content).DpiScaleX;
            int w = (int)Math.Ceiling(content.ActualWidth * dpi / 96), h = (int)Math.Ceiling(content.ActualHeight * dpi / 96);
            RenderTargetBitmap bmp = new RenderTargetBitmap(w, h, dpi, dpi, PixelFormats.Pbgra32);
            DrawingVisual bg = new DrawingVisual();
            using (DrawingContext dc = bg.RenderOpen())
                dc.DrawRectangle(SystemColors.WindowBrush, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            bmp.Render(bg);
            bmp.Render(content);  // the whole client area, margins included (a VisualBrush would crop to the drawn bounds)
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            string path = FS.Join(outDir, name);
            using (FileStream f = File.Create(path)) enc.Save(f);
            shots.Add(path);
        }
    }
}
