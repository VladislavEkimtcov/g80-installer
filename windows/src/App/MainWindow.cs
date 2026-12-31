// The one window: renders Flow.State as the reference's Tk screens do (same texts, order and sizes), with WPF
// controls built in code (no XAML, so the in-box csc builds it without MSBuild). Big type throughout, in the
// reference's points: title 24 pt, headings 20 pt, body and buttons 18 pt (WPF sizes are 1/96 inch).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace G80Apps.App
{
    // feature: ui.screens
    public sealed class MainWindow : Window
    {
        public readonly Flow Flow;
        readonly StackPanel body = new StackPanel();
        readonly ScrollViewer scroll = new ScrollViewer();
        readonly DockPanel bottomBar = new DockPanel();
        readonly TextBlock footer = new TextBlock();
        Button primaryButton;

        // live widgets updated without a full render
        StackPanel insertArea;
        ProgressBar prepBar, backupBar;
        TextBlock prepLabel, backupLabel, reportStatus;
        TextBox backupField, sourceField;
        string backupDirText;
        string sourceText = "";
        readonly DispatcherTimer pollTimer;

        // feature: ui.big_type
        static double Pt(double points) { return points * 96.0 / 72.0; }
        public static readonly double TitleSize = Pt(24), HeadingSize = Pt(20), BodySize = Pt(18), FooterSize = Pt(9);

        static string T(string key, params string[] a) { return Texts.T(key, a); }

        public MainWindow(Flow flow)
        {
            Flow = flow;
            backupDirText = flow.DefaultBackupDir();
            Title = T("app_title");
            Rect wa = SystemParameters.WorkArea;
            Width = Math.Min(1040, wa.Width);
            Height = Math.Min(800, wa.Height);
            MinWidth = Math.Min(900, wa.Width);
            MinHeight = Math.Min(650, wa.Height);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI");
            FontSize = BodySize;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            try
            {
                System.IO.Stream ico = typeof(MainWindow).Assembly.GetManifestResourceStream("G80Apps.ico");
                if (ico != null) Icon = System.Windows.Media.Imaging.BitmapFrame.Create(ico);
            }
            catch (Exception) { }
            BuildFrame();
            flow.OnEvent = delegate (FlowEvent ev)
            {
                Dispatcher.BeginInvoke(new Action(delegate { Handle(ev); }));
            };
            Render();
            pollTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, delegate
            {
                if (Flow.State == FlowState.Insert && !Flow.LoadingCard) Flow.PollDrives(true);
            }, Dispatcher);
            pollTimer.Start();
            Closing += OnClosing;
        }

        void BuildFrame()
        {
            Grid g = new Grid();
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroll.Margin = new Thickness(36, 28, 24, 12);
            scroll.Focusable = false;
            body.Margin = new Thickness(0, 0, 12, 8);
            scroll.Content = body;
            Grid.SetRow(scroll, 0);
            g.Children.Add(scroll);

            Separator sep = new Separator();
            sep.Margin = new Thickness(36, 0, 36, 16);
            Grid.SetRow(sep, 1);
            g.Children.Add(sep);

            bottomBar.LastChildFill = false;
            bottomBar.Margin = new Thickness(36, 0, 36, 8);
            bottomBar.MinHeight = 44;
            Grid.SetRow(bottomBar, 2);
            g.Children.Add(bottomBar);

            footer.FontSize = FooterSize;
            footer.Foreground = SystemColors.GrayTextBrush;
            footer.TextAlignment = TextAlignment.Right;
            footer.Margin = new Thickness(36, 0, 36, 10);
            Grid.SetRow(footer, 3);
            g.Children.Add(footer);
            Content = g;
        }

        /// <summary>The screenshot tour shows a neutral folder instead of the developer's own.</summary>
        public void ShowcaseBackupFolder(string path) { backupDirText = path; }

        public void SetFooter(string text) { footer.Text = text ?? ""; }

        // ---- widgets

        TextBlock Label(string text, double size, bool bold, double top, double bottom, double indent, Panel into)
        {
            TextBlock l = new TextBlock();
            l.Text = text ?? "";
            l.TextWrapping = TextWrapping.Wrap;
            l.FontSize = size;
            l.FontWeight = bold ? FontWeights.Bold : FontWeights.Normal;
            l.Margin = new Thickness(indent, top, 0, bottom);
            (into ?? body).Children.Add(l);
            return l;
        }

        TextBlock Label(string text) { return Label(text, BodySize, false, 0, 10, 0, null); }
        TextBlock Title1(string text, double top, double bottom) { return Label(text, TitleSize, true, top, bottom, 0, null); }
        TextBlock Heading(string text, double top, double bottom) { return Label(text, HeadingSize, true, top, bottom, 0, null); }
        TextBlock Bold(string text, double top, double bottom, Panel into) { return Label(text, BodySize, true, top, bottom, 0, into); }

        Button MakeButton(string title, bool primary, Action action)
        {
            Button b = new Button();
            TextBlock tb = new TextBlock();
            tb.Text = title;
            tb.TextWrapping = TextWrapping.Wrap;
            b.Content = tb;
            b.FontSize = BodySize;
            b.FontWeight = primary ? FontWeights.Bold : FontWeights.Normal;
            b.Padding = primary ? new Thickness(24, 10, 24, 10) : new Thickness(18, 8, 18, 8);
            b.MinHeight = 44;
            if (action != null) b.Click += delegate { action(); };
            if (primary)
            {
                b.IsDefault = true;  // Return presses the main button
                primaryButton = b;
            }
            return b;
        }

        ProgressBar Bar(double value, bool indeterminate)
        {
            ProgressBar p = new ProgressBar();
            p.Minimum = 0;
            p.Maximum = 100;
            p.Value = value * 100;
            p.Height = 24;
            p.IsIndeterminate = indeterminate;
            return p;
        }

        void AddFull(FrameworkElement v, Panel into, double top, double bottom)
        {
            v.Margin = new Thickness(0, top, 0, bottom);
            v.HorizontalAlignment = HorizontalAlignment.Stretch;
            (into ?? body).Children.Add(v);
        }

        static CheckBox BigCheck(string text)
        {
            // the box itself grows with the text: older eyes, bigger targets
            const double scale = 1.5;
            CheckBox cb = new CheckBox();
            TextBlock tb = new TextBlock();
            tb.Text = text;
            tb.TextWrapping = TextWrapping.Wrap;
            tb.FontSize = BodySize / scale;
            tb.Margin = new Thickness(4, 0, 0, 0);
            cb.Content = tb;
            cb.VerticalContentAlignment = VerticalAlignment.Center;
            cb.LayoutTransform = new ScaleTransform(scale, scale);
            return cb;
        }

        sealed class Item
        {
            public string Title;
            public Action Act;
            public Item(string t, Action a) { Title = t; Act = a; }
        }

        void Bottom(Item back, List<Item> extras, Item primary, bool primaryEnabled)
        {
            Bottom(back, extras, null, primary, primaryEnabled);
        }

        void Bottom(Item back, List<Item> extras, FrameworkElement rightExtra, Item primary, bool primaryEnabled)
        {
            bottomBar.Children.Clear();
            if (back != null) Dock(MakeButton(back.Title, false, back.Act), System.Windows.Controls.Dock.Left);
            if (extras != null) foreach (Item e in extras) Dock(MakeButton(e.Title, false, e.Act), System.Windows.Controls.Dock.Left);
            if (primary != null)
            {
                Button b = MakeButton(primary.Title, true, primary.Act);
                b.IsEnabled = primaryEnabled;
                Dock(b, System.Windows.Controls.Dock.Right);
            }
            if (rightExtra != null)
            {
                DockPanel.SetDock(rightExtra, System.Windows.Controls.Dock.Right);
                rightExtra.VerticalAlignment = VerticalAlignment.Center;
                rightExtra.Margin = new Thickness(12, 0, 12, 0);
                bottomBar.Children.Add(rightExtra);
            }
        }

        void Dock(Button b, Dock side)
        {
            DockPanel.SetDock(b, side);
            b.Margin = side == System.Windows.Controls.Dock.Left ? new Thickness(0, 0, 12, 0) : new Thickness(12, 0, 0, 0);
            b.MaxWidth = 520;
            bottomBar.Children.Add(b);
        }

        // ---- events

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint flags);
        bool keptAwake;

        // feature: flow.fail_safe
        /// <summary>While the card is written or backed up the PC must not go to sleep (a laptop on battery
        /// sleeping mid-write leaves the card half done); afterwards sleep is allowed again.</summary>
        void KeepAwake(bool on)
        {
            if (on == keptAwake || !FS.IsWindows) return;
            const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1;
            try
            {
                SetThreadExecutionState(on ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);
                keptAwake = on;
            }
            catch (Exception) { }
        }

        void Handle(FlowEvent ev)
        {
            KeepAwake(Flow.IsBusy());
            switch (ev.Kind)
            {
                case "state_changed":
                case "source_preview":
                case "listed_sources":
                case "source_added":
                case "backup_done":
                case "error":
                    Render();
                    break;
                case "drives_updated":
                    if (Flow.State == FlowState.Insert) RefreshInsert();
                    break;
                case "progress":
                    if (Flow.State == FlowState.Preparing)
                    {
                        if (prepBar != null) prepBar.Value = Flow.ProgressFraction * 100;
                        if (prepLabel != null) prepLabel.Text = Flow.ProgressText;
                    }
                    else if (Flow.State == FlowState.Backup)
                    {
                        if (backupBar != null) backupBar.Value = Flow.BackupProgressFraction * 100;
                        if (backupLabel != null) backupLabel.Text = Flow.BackupError ?? Flow.BackupProgressText;
                    }
                    break;
                case "report_saved":
                    object p;
                    ev.Data.TryGetValue("path", out p);
                    if (reportStatus != null) reportStatus.Text = T("report_saved", "path", p as string ?? "");
                    break;
            }
        }

        public void Render()
        {
            if (backupField != null) backupDirText = backupField.Text;
            if (sourceField != null) sourceText = sourceField.Text;
            body.Children.Clear();
            primaryButton = null;
            insertArea = null;
            prepBar = null;
            prepLabel = null;
            backupBar = null;
            backupLabel = null;
            backupField = null;
            sourceField = null;
            reportStatus = null;
            switch (Flow.State)
            {
                case FlowState.Welcome: RenderWelcome(); break;
                case FlowState.Insert: RenderInsert(); break;
                case FlowState.Card: RenderCard(); break;
                case FlowState.Backup: RenderBackup(); break;
                case FlowState.Sources: RenderSources(); break;
                case FlowState.Preparing: RenderPreparing(); break;
                case FlowState.Done: RenderDone(); break;
                case FlowState.Error: RenderError(); break;
            }
            scroll.ScrollToTop();
            if (primaryButton != null && primaryButton.IsEnabled) primaryButton.Focus();
        }

        // ---- screens

        void RenderWelcome()
        {
            Bottom(null, new List<Item> { new Item(T("btn_sources"), delegate { Flow.OpenSources(); }) },
                   new Item(T("btn_next"), delegate { Flow.NextFromWelcome(true, true); }), true);
            Title1(T("welcome_title"), 12, 20);
            Label(T("welcome_body"), BodySize, false, 0, 16, 0, null);
            Label(T("welcome_hint"), BodySize, false, 0, 16, 0, null);
        }

        void RenderInsert()
        {
            Bottom(new Item(T("btn_back"), delegate { Flow.Back(); }), null, null, false);
            Title1(T("insert_title"), 8, 16);
            Label(T("insert_body"), BodySize, false, 0, 20, 0, null);
            insertArea = new StackPanel();
            AddFull(insertArea, null, 0, 0);
            RefreshInsert();
        }

        void RefreshInsert()
        {
            if (insertArea == null) return;
            insertArea.Children.Clear();
            if (Flow.LoadingCard)
            {
                Bold(T("insert_loading"), 12, 12, insertArea);
                AddFull(Bar(0, true), insertArea, 8, 12);
                return;
            }
            List<Drive> drives = Flow.Drives;
            if (drives.Count == 0)
            {
                Bold(T("insert_waiting"), 12, 12, insertArea);
                return;
            }
            Bold(T(drives.Count == 1 ? "insert_found_one" : "insert_pick_many"), 4, 14, insertArea);
            foreach (Drive d0 in drives)
            {
                Drive d = d0;
                string kind = d.KindHint == "sd" ? T("drive_kind_sd") : T("drive_kind_usb");
                string name = string.IsNullOrEmpty(d.Label) ? d.Mount : d.Label + " (" + d.Mount.TrimEnd('\\') + ")";
                if (!FS.IsWindows || d.Device.StartsWith("fake://")) name = string.IsNullOrEmpty(d.Label) ? FS.BaseName(d.Mount) : d.Label;
                Button b = MakeButton(T("insert_drive_btn", "label", name, "kind", kind, "size", FlowText.FormatBytes(d.SizeBytes)), drives.Count == 1,
                                      delegate { Flow.SelectDrive(d, true); });
                b.HorizontalContentAlignment = HorizontalAlignment.Left;
                AddFull(b, insertArea, 0, 12);
            }
        }

        void RenderCard()
        {
            CardSummary s = Flow.GetCardSummary();
            // feature: card.eject_option
            CheckBox ejectCb = BigCheck(T("card_eject_after_install"));
            ejectCb.IsChecked = Flow.EjectAfterInstall;
            ejectCb.Click += delegate { Flow.SetEjectAfterInstall(ejectCb.IsChecked == true); };
            Bottom(new Item(T("btn_back"), delegate { Flow.Back(); }), null, ejectCb,
                   new Item(string.IsNullOrEmpty(s.PrimaryText) ? T("btn_continue") : s.PrimaryText, delegate { Flow.StartInstall(true); }), s.CanContinue);
            Title1(s.Title, 0, 12);
            Label(s.SwLine, BodySize, false, 0, 4, 0, null);
            Label(s.CarLine, BodySize, false, 0, 4, 0, null);
            Label(s.OnCardLine, BodySize, false, 0, 12, 0, null);
            foreach (string n in s.Notes) Bold(n, 0, 10, null);
            // feature: card.factory_block
            if (s.BlockFactory != null)
            {
                CheckBox blockCb = BigCheck(T("card_block_factory"));
                blockCb.IsChecked = s.BlockFactory;
                blockCb.Margin = new Thickness(0, 4, 0, 2);
                blockCb.Click += delegate { Flow.SetBlockFactoryUpdate(blockCb.IsChecked == true); };
                body.Children.Add(blockCb);
                Label(s.BlockFactoryNote, BodySize, s.BlockFactory == false, 0, 12, 28, null);
            }
            if (s.Updates.Count > 0)
            {
                Heading(T("card_updates_heading"), 4, 6);
                foreach (string line in s.Updates) Label(line, BodySize, true, 0, 4, 20, null);
                Label(T("card_updates_nudge"), BodySize, false, 4, 12, 0, null);
            }
            RenderAppOrder(s);
            Label(s.SpaceLine, BodySize, false, 12, 6, 0, null);
            if (s.BlockerText != null) Bold(s.BlockerText, 0, 10, null);
            WrapPanel links = new WrapPanel();
            links.Margin = new Thickness(0, 12, 0, 0);
            List<Button> lb = new List<Button> { MakeButton(T("card_link_backup"), false, delegate { Flow.OpenBackup(); }) };
            if (s.CanRemove) lb.Add(MakeButton(T("card_link_remove"), false, ConfirmRemove));
            lb.Add(MakeButton(T("btn_sources"), false, delegate { Flow.OpenSources(); }));
            foreach (Button b in lb)
            {
                b.Margin = new Thickness(0, 0, 10, 10);
                links.Children.Add(b);
            }
            body.Children.Add(links);
        }

        void ConfirmRemove()
        {
            MessageBoxResult r = MessageBox.Show(this, T("card_remove_confirm_body"), T("card_remove_confirm_title"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) Flow.StartRemove(true);
        }

        // feature: card.app_order
        // The app list: a grip (three bars) on each row drags it to a new place in the launcher order; a line shows
        // where it will land. Reset A-Z is offered once the user has an order of their own.
        readonly List<FrameworkElement> appRows = new List<FrameworkElement>();
        StackPanel appList;
        Border appDropMark;
        int appDragFrom = -1, appDragSlot = -1;

        void RenderAppOrder(CardSummary s)
        {
            bool canReorder = Flow.AppOptions.Count >= 2;
            DockPanel head = new DockPanel();
            head.Margin = new Thickness(0, 8, 0, canReorder ? 4 : 8);
            if (s.CustomOrder)
            {
                Button reset = MakeButton(T("btn_sort_az"), false, delegate { Flow.ResetAppOrder(); });
                DockPanel.SetDock(reset, System.Windows.Controls.Dock.Right);
                head.Children.Add(reset);
            }
            head.Children.Add(new TextBlock
            {
                Text = T("card_apps_heading"),
                FontSize = HeadingSize,
                FontWeight = FontWeights.Bold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            });
            body.Children.Add(head);
            if (canReorder) Label(T("card_apps_order_hint"), BodySize, false, 0, 8, 0, null);

            appRows.Clear();
            appDragFrom = -1;
            appDragSlot = -1;
            appDropMark = new Border { Height = 4, Margin = new Thickness(0, 1, 0, 1), Background = SystemColors.HighlightBrush, CornerRadius = new CornerRadius(2) };
            appList = new StackPanel();
            appList.MouseMove += AppListMouseMove;
            appList.MouseLeftButtonUp += AppListMouseUp;
            body.Children.Add(appList);
            for (int i = 0; i < Flow.AppOptions.Count; i++)
            {
                AppOption o = Flow.AppOptions[i];
                int index = i;
                string text = o.IsUpdate
                    ? T("card_app_row_update", "name", o.Name, "old", o.InstalledVersion ?? "", "version", o.Version, "size", FlowText.FormatBytes(o.SizeBytes))
                    : T("card_app_row", "name", o.Name, "version", o.Version, "size", FlowText.FormatBytes(o.SizeBytes));
                Grid row = new Grid();
                row.Margin = new Thickness(0, 2, 0, 2);
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                TextBlock grip = new TextBlock
                {
                    Text = "\u2261",
                    FontSize = HeadingSize,
                    Padding = new Thickness(6, 0, 14, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = canReorder ? SystemColors.GrayTextBrush : SystemColors.InactiveCaptionTextBrush,
                    Cursor = canReorder ? Cursors.SizeNS : Cursors.Arrow
                };
                if (canReorder)
                {
                    grip.MouseLeftButtonDown += delegate (object sender, MouseButtonEventArgs e)
                    {
                        appDragFrom = index;
                        appDragSlot = index;
                        grip.CaptureMouse();
                        e.Handled = true;
                    };
                }
                Grid.SetColumn(grip, 0);
                row.Children.Add(grip);
                StackPanel content = new StackPanel();
                CheckBox cb = BigCheck(text);
                cb.IsChecked = Flow.SelectedAppIds.Contains(o.Id);
                cb.IsEnabled = o.Allowed;
                cb.Margin = new Thickness(0, 4, 0, 4);
                cb.Click += delegate { Flow.ToggleApp(o.Id, cb.IsChecked == true); };
                content.Children.Add(cb);
                if (o.SourceName != null) content.Children.Add(MakeLine(T("card_app_from", "source", o.SourceName), 28, 6));
                if (!o.Allowed && o.Reason != null) content.Children.Add(MakeLine(o.Reason, 28, 8));
                Grid.SetColumn(content, 1);
                row.Children.Add(content);
                appRows.Add(row);
                appList.Children.Add(row);
            }
        }

        TextBlock MakeLine(string text, double indent, double bottom)
        {
            TextBlock l = new TextBlock();
            l.Text = text ?? "";
            l.TextWrapping = TextWrapping.Wrap;
            l.FontSize = BodySize;
            l.Margin = new Thickness(indent, 0, 0, bottom);
            return l;
        }

        // feature: card.app_order
        /// <summary>The slot (0..rows) the pointer is over: before the first row whose middle is below it.</summary>
        int AppSlotAt(Point p)
        {
            for (int k = 0; k < appRows.Count; k++)
            {
                Point top = appRows[k].TranslatePoint(new Point(0, 0), appList);
                if (p.Y < top.Y + appRows[k].ActualHeight / 2) return k;
            }
            return appRows.Count;
        }

        // feature: card.app_order
        void AppListMouseMove(object sender, MouseEventArgs e)
        {
            if (appDragFrom < 0 || e.LeftButton != MouseButtonState.Pressed) return;
            int slot = AppSlotAt(e.GetPosition(appList));
            if (slot == appDragSlot) return;
            appDragSlot = slot;
            appList.Children.Remove(appDropMark);
            appList.Children.Insert(slot, appDropMark);
        }

        // feature: card.app_order
        void AppListMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (appDragFrom < 0) return;
            int from = appDragFrom, slot = appDragSlot;
            appDragFrom = -1;
            appDragSlot = -1;
            appList.Children.Remove(appDropMark);
            // the slot is before a row; once the dragged row is out of the way, the place it lands at is one less
            int to = slot > from ? slot - 1 : slot;
            if (to != from && from < Flow.AppOptions.Count)
                Flow.MoveApp(Flow.AppOptions[from].Id, to);
            else
                Render();
        }

        void RenderBackup()
        {
            bool busy = Flow.BackupInProgress;
            Bottom(busy ? null : new Item(T("btn_back"), delegate { Flow.Back(); }), null,
                   new Item(T("btn_start_backup"), delegate
                   {
                       if (backupField != null) backupDirText = backupField.Text;
                       Flow.StartBackup(backupDirText, true);
                   }), !busy);
            Title1(T("backup_title"), 4, 12);
            Label(T("backup_body"), BodySize, false, 0, 16, 0, null);
            Bold(T("backup_folder_label"), 0, 6, null);
            DockPanel row = new DockPanel();
            Button choose = MakeButton(T("btn_choose_folder"), false, ChooseBackupFolder);
            choose.IsEnabled = !busy;
            choose.Margin = new Thickness(10, 0, 0, 0);
            DockPanel.SetDock(choose, System.Windows.Controls.Dock.Right);
            row.Children.Add(choose);
            backupField = new TextBox();
            backupField.Text = backupDirText;
            backupField.FontSize = BodySize;
            backupField.IsEnabled = !busy;
            backupField.VerticalContentAlignment = VerticalAlignment.Center;
            row.Children.Add(backupField);
            AddFull(row, null, 0, 14);
            backupBar = Bar(Flow.BackupProgressFraction, false);
            AddFull(backupBar, null, 10, 10);
            string status = Flow.BackupError ?? Flow.BackupProgressText;
            backupLabel = Label(status, BodySize, Flow.BackupError != null, 0, 10, 0, null);
        }

        void ChooseBackupFolder()
        {
            string start = FS.IsDir(backupDirText) ? backupDirText : FS.Documents;
            string picked = FolderPicker.Pick(this, T("backup_title"), start);
            if (picked == null) return;
            backupDirText = picked;
            if (backupField != null) backupField.Text = picked;
        }

        void RenderSources()
        {
            Bottom(new Item(T("btn_back"), delegate { Flow.Back(); }), null, null, false);
            Title1(T("sources_title"), 0, 10);
            Label(T("sources_body"), BodySize, false, 0, 10, 0, null);
            foreach (Source src0 in Flow.SourcesList)
            {
                Source src = src0;
                DockPanel row = new DockPanel();
                if (!src.IsDefault)
                {
                    Button rm = MakeButton(T("btn_remove_source"), false, delegate { Flow.RemoveConfiguredSource(src.Url); });
                    rm.Margin = new Thickness(10, 0, 0, 0);
                    rm.VerticalAlignment = VerticalAlignment.Center;
                    DockPanel.SetDock(rm, System.Windows.Controls.Dock.Right);
                    row.Children.Add(rm);
                }
                string tag = src.IsDefault ? " " + T("sources_default_tag") : "";
                Label(src.Name + tag + " — " + src.Url, BodySize, false, 0, 0, 0, row).VerticalAlignment = VerticalAlignment.Center;
                AddFull(row, null, 4, 6);
            }
            AddFull(new Separator(), null, 14, 12);
            RenderThirdParty();
            AddFull(new Separator(), null, 14, 12);
            Heading(T("sources_add_heading"), 0, 8);
            Label(T("sources_url_hint"), BodySize, false, 0, 6, 0, null);
            SourcePreview pending = Flow.PendingSource;
            DockPanel line = new DockPanel();
            Button check = MakeButton(T("btn_check_source"), pending == null, delegate
            {
                Flow.PreviewSource(sourceField != null ? sourceField.Text : "", null, true);
            });
            check.IsEnabled = !Flow.SourceChecking;
            Button browse = MakeButton(T("btn_browse_folder"), false, BrowseSourceFolder);
            foreach (Button b in new Button[] { check, browse })
            {
                b.Margin = new Thickness(10, 0, 0, 0);
                DockPanel.SetDock(b, System.Windows.Controls.Dock.Right);
                line.Children.Add(b);
            }
            sourceField = new TextBox();
            sourceField.Text = sourceText;
            sourceField.FontSize = BodySize;
            sourceField.VerticalContentAlignment = VerticalAlignment.Center;
            line.Children.Add(sourceField);
            AddFull(line, null, 0, 10);
            if (!Flow.SourceFromList) RenderSourceCheck();
        }

        // feature: sources.third_party
        void RenderThirdParty()
        {
            Heading(T("sources_third_heading"), 0, 8);
            Label(T("sources_third_body"), BodySize, false, 0, 10, 0, null);
            List<ListedSource> listed = Flow.ListedSources;
            if (listed == null || listed.Count == 0)
                Label(T(Flow.ListedLoading ? "sources_third_loading" : listed == null ? "sources_third_failed" : "sources_third_none"),
                      BodySize, false, 0, 6, 0, null);
            if (listed != null) foreach (ListedSource s0 in listed)
            {
                ListedSource s = s0;
                Label(T("sources_third_row", "name", s.Name, "maintainer", s.Maintainer, "description", s.Description), BodySize, false, 6, 4, 0, null);
                WrapPanel row = new WrapPanel();
                row.Margin = new Thickness(0, 0, 0, 8);
                Button code = MakeButton(T("btn_view_code"), false, delegate { OpenWeb(s.Repo); });
                code.Margin = new Thickness(0, 0, 10, 0);
                row.Children.Add(code);
                if (Flow.IsSourceOn(s.Url))
                {
                    Label(T("sources_third_on"), BodySize, true, 0, 0, 0, row).VerticalAlignment = VerticalAlignment.Center;
                }
                else
                {
                    Button on = MakeButton(T("btn_turn_on"), false, delegate { Flow.PreviewListedSource(s, true); });
                    on.IsEnabled = !Flow.SourceChecking;
                    row.Children.Add(on);
                }
                body.Children.Add(row);
            }
            if (Flow.SourceFromList) RenderSourceCheck();
        }

        /// <summary>A web page in the owner's browser; only https addresses get here (SourceList.Parse).</summary>
        static void OpenWeb(string url)
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception) { }
        }

        /// <summary>The source just checked, waiting for the trust tick, and what the last step said.</summary>
        void RenderSourceCheck()
        {
            SourcePreview pending = Flow.PendingSource;
            if (pending != null)
            {
                Bold(pending.Name, 8, 4, null);
                Label(T("sources_key_label", "key_id", pending.KeyId), BodySize, false, 0, 6, 0, null);
                Bold(pending.TrustWarning, 0, 8, null);
                Button add = MakeButton(T(Flow.SourceFromList ? "btn_turn_on" : "btn_add_source"), true, null);
                CheckBox tick = BigCheck(T("sources_trust_tick"));
                add.Click += delegate { Flow.ConfirmAddSource(tick.IsChecked == true); };
                add.IsEnabled = false;
                add.HorizontalAlignment = HorizontalAlignment.Left;
                tick.Click += delegate { add.IsEnabled = tick.IsChecked == true; };
                tick.Margin = new Thickness(0, 0, 0, 10);
                body.Children.Add(tick);
                add.Margin = new Thickness(0, 0, 0, 10);
                body.Children.Add(add);
            }
            string m = Flow.SourceError ?? Flow.SourceStatus;
            if (m != null) Bold(m, 8, 4, null);
        }

        void BrowseSourceFolder()
        {
            string picked = FolderPicker.Pick(this, T("sources_title"), FS.Documents);
            if (picked != null && sourceField != null) sourceField.Text = picked;
        }

        void RenderPreparing()
        {
            Bottom(null, null, null, false);
            Title1(T(Flow.PreparingAction == "restore" ? "prep_title_remove" : "prep_title_install"), 12, 16);
            Label(T("prep_wait_note"), BodySize, false, 0, 24, 0, null);
            prepBar = Bar(Flow.ProgressFraction, false);
            AddFull(prepBar, null, 8, 16);
            prepLabel = Bold(Flow.ProgressText, 0, 12, null);
        }

        // feature: flow.done
        void RenderDone()
        {
            Bottom(new Item(T("btn_start_over"), delegate { Flow.StartOver(); }), null,
                   new Item(T("btn_close"), delegate { Close(); }), true);
            Title1(T("done_title"), 12, 20);
            Bold(Flow.DoneMessage, 0, 16, null);
            ApplyReport r = Flow.ApplyReport;
            if (r != null)
            {
                if (r.ArmAction == "restore")
                {
                    Label(T("done_removed_line"), BodySize, false, 0, 12, 0, null);
                }
                else if (r.Apps.Count > 0)
                {
                    Dictionary<string, string> names = Flow.AppNames();
                    List<string> shown = new List<string>();
                    foreach (string a in r.Apps)
                    {
                        string n;
                        shown.Add(names.TryGetValue(a, out n) ? n : a);
                    }
                    Label(T("done_apps_line", "apps", string.Join(", ", shown)), BodySize, false, 0, 12, 0, null);
                }
            }
            if (Flow.EjectWarning != null) Bold(Flow.EjectWarning, 8, 8, null);
        }

        void RenderError()
        {
            List<Item> extras = Flow.CanSaveReport ? new List<Item> { new Item(T("btn_save_report"), SaveReport) } : null;
            Bottom(null, extras, new Item(T("btn_try_again"), delegate { Flow.Back(); }), true);
            Title1(string.IsNullOrEmpty(Flow.ErrorTitle) ? T("err_title") : Flow.ErrorTitle, 12, 18);
            Label(Flow.ErrorMessage, BodySize, false, 0, 16, 0, null);
            reportStatus = Bold("", 8, 8, null);
        }

        void SaveReport()
        {
            string def = Flow.DefaultReportPath();
            Microsoft.Win32.SaveFileDialog d = new Microsoft.Win32.SaveFileDialog();
            d.Title = T("btn_save_report");
            d.InitialDirectory = FS.DirName(def);
            d.FileName = FS.BaseName(def);
            d.DefaultExt = ".zip";
            d.Filter = "Zip (*.zip)|*.zip";
            if (d.ShowDialog(this) != true) return;
            try
            {
                Flow.SaveReport(d.FileName);
            }
            catch (Exception)
            {
                if (reportStatus != null) reportStatus.Text = T("report_save_failed");
            }
        }

        // ---- closing

        // feature: flow.busy_close
        void OnClosing(object sender, CancelEventArgs e)
        {
            if (Flow.IsBusy())
            {
                e.Cancel = true;
                MessageBox.Show(this, T("prep_busy_close"), T("app_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
