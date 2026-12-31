// The screen state machine and its workers: g80installer/flow.py (mac: Flow.swift). No WPF here, so the tests
// drive every screen headlessly; the window only renders the state and calls these methods.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace G80Apps
{
    public enum FlowState { Welcome, Insert, Card, Backup, Sources, Preparing, Done, Error }

    public sealed class FlowEvent
    {
        public string Kind;
        public Dictionary<string, object> Data = new Dictionary<string, object>();
    }

    public sealed class AppOption
    {
        public string Id;
        public string Name;
        public string Version;
        public long SizeBytes;
        public string Description = "";
        public Dictionary<string, object> Entry = new Dictionary<string, object>();
        public bool Allowed;
        public string Reason;
        public bool SelectedByDefault;
        public string InstalledVersion;
        /// <summary>The added source it comes from; null: the default source.</summary>
        public string SourceName;

        /// <summary>On the card in an older version than the one offered.</summary>
        public bool IsUpdate
        {
            get
            {
                if (!Allowed || InstalledVersion == null) return false;
                Semver i = Semver.Try(InstalledVersion), o = Semver.Try(Version);
                return i != null && o != null && Semver.Less(i, o);
            }
        }
    }

    public sealed class SourcePreview
    {
        public string Url;
        public string Name;
        public string KeyId;
        public string PubkeyText;
        public string TrustWarning;
    }

    public sealed class CardSummary
    {
        public string Title = "";
        public string SwLine = "";
        public string CarLine = "";
        public string OnCardLine = "";
        public List<string> Notes = new List<string>();
        public string SpaceLine = "";
        public string BlockerText;
        public bool CanContinue;
        public bool CanRemove;
        public List<string> Updates = new List<string>();
        public string PrimaryText = "";
        /// <summary>null: the card has no factory update, so there is nothing to choose</summary>
        public bool? BlockFactory;
        public string BlockFactoryNote = "";
        /// <summary>the user dragged the apps into an order (card.app_order): Reset A-Z is offered</summary>
        public bool CustomOrder;
    }

    public static class FlowText
    {
        /// <summary>format_bytes: plain MB/GB/KB.</summary>
        public static string FormatBytes(long n)
        {
            double d = n;
            if (n >= 1L << 30) return Py.Format1(d / (1L << 30)) + " GB";
            if (n >= 1L << 20) return Py.Format1(d / (1L << 20)) + " MB";
            if (n >= 1024) return Py.Format1(d / 1024) + " KB";
            return n + " B";
        }

        // feature: card.update_offer
        /// <summary>What has a newer version here than on this card or in the car (spec/cases/update_offer.json):
        /// update_lines.</summary>
        public static List<string> UpdateLines(CardInfo info, Dictionary<string, object> core, List<AppOption> options)
        {
            List<string> lines = new List<string>();
            string cv = Json.Str(core, "version");
            Semver coreV = Semver.Try(cv);
            if (core != null && coreV != null)
            {
                string have = null;
                if (info.CarReport != null && info.CarReport.Status == "installed") have = info.CarReport.LauncherVersion;
                if (have == null && info.CardState == "armed" && info.Action == "install") have = info.ArmedLauncherVersion;
                bool newer = false;
                Semver hv = Semver.Try(have);
                if (hv != null)
                {
                    newer = Semver.Less(hv, coreV);
                    Semver av = Semver.Try(info.ArmedLauncherVersion);
                    if (newer && info.CardState == "armed" && info.Action == "install" && av != null && av.CompareTo(coreV) >= 0)
                        newer = false;  // already on this card, waiting for the car to run it
                }
                if (newer && have != null)
                    lines.Add(Texts.T("card_update_line", "name", Texts.T("card_update_system_name"), "old", have, "new", cv));
            }
            foreach (AppOption o in options)
                if (o.IsUpdate) lines.Add(Texts.T("card_update_line", "name", o.Name, "old", o.InstalledVersion ?? "", "new", o.Version));
            return lines;
        }
    }

    public delegate List<Drive> ListDrivesFn();
    public delegate void EjectFn(string mount);

    public sealed class Flow
    {
        public readonly string ConfigDir;
        readonly ListDrivesFn listDrivesFn;
        readonly EjectFn ejectFn;
        readonly string overrideSource;
        readonly Func<string> todayFn;
        public Action<FlowEvent> OnEvent;

        readonly object gate = new object();
        int runningWorkers;
        bool polling;

        // public state, read by the window and the tests (under the gate while workers run)
        public FlowState State { get; private set; }
        public List<Drive> Drives { get; private set; }
        public Drive SelectedDrive { get; private set; }
        public CardInfo CardInfo { get; private set; }
        public bool LoadingCard { get; private set; }
        bool autoSelectSingle = true;

        public Dictionary<string, object> CoreEntry { get; private set; }
        public List<AppOption> AppOptions { get; private set; }
        public HashSet<string> SelectedAppIds { get; private set; }
        /// <summary>the launcher tile order is one the user chose (dragged or on the card): written with the install (card.app_order)</summary>
        public bool CustomAppOrder { get; private set; }
        bool orderExplicit;
        List<string> draftOrderIds;
        public Plan Plan { get; private set; }
        Dictionary<string, string> pkgLocalDirs = new Dictionary<string, string>();

        public bool EjectAfterInstall { get; private set; }
        public bool BlockFactoryUpdate { get; private set; }
        public string PreparingAction { get; private set; }
        public double ProgressFraction { get; private set; }
        public string ProgressText { get; private set; }
        public ApplyReport ApplyReport { get; private set; }
        public string DoneMessage { get; private set; }
        public string EjectWarning { get; private set; }

        public bool BackupInProgress { get; private set; }
        public bool BackupDone { get; private set; }
        public string BackupPath { get; private set; }
        public int BackupCount { get; private set; }
        public string BackupError { get; private set; }
        public string BackupProgressText { get; private set; }
        public double BackupProgressFraction { get; private set; }

        public List<Source> SourcesList { get; private set; }
        public SourcePreview PendingSource { get; private set; }
        public bool SourceChecking { get; private set; }
        public string SourceError { get; private set; }
        public string SourceStatus { get; private set; }
        /// <summary>The third-party sources on offer; null: not loaded (yet).</summary>
        public List<ListedSource> ListedSources { get; private set; }
        public bool ListedLoading { get; private set; }
        /// <summary>The check on screen was started from that list, not by address.</summary>
        public bool SourceFromList { get; private set; }
        Dictionary<string, string> appSources = new Dictionary<string, string>();
        List<string> failedSources = new List<string>();
        FlowState returnFromSources = FlowState.Welcome;
        bool sourcesDirty;

        public string ErrorTitle { get; private set; }
        public string ErrorMessage { get; private set; }
        public bool CanSaveReport { get; private set; }
        FlowState errorBackState = FlowState.Insert;

        public Flow(string configDir, ListDrivesFn listDrives, EjectFn eject, string overrideSource, Func<string> today)
        {
            ConfigDir = configDir ?? Config.DefaultDir;
            listDrivesFn = listDrives ?? new ListDrivesFn(Drives_List);
            ejectFn = eject ?? new EjectFn(G80Apps.Drives.Eject);
            this.overrideSource = overrideSource;
            todayFn = today ?? new Func<string>(Today);
            State = FlowState.Welcome;
            Drives = new List<Drive>();
            AppOptions = new List<AppOption>();
            SelectedAppIds = new HashSet<string>();
            EjectAfterInstall = true;
            BlockFactoryUpdate = true;
            PreparingAction = "install";
            ProgressText = "";
            DoneMessage = "";
            BackupProgressText = "";
            ErrorTitle = "";
            ErrorMessage = "";
            CanSaveReport = true;
            SourcesList = Sources.List(ConfigDir);
        }

        static List<Drive> Drives_List() { return G80Apps.Drives.List(); }

        static string Today() { return DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture); }

        public bool IsBusy()
        {
            lock (gate) return State == FlowState.Preparing || (State == FlowState.Backup && BackupInProgress);
        }

        void Emit(string kind, params object[] kv)
        {
            Action<FlowEvent> h = OnEvent;
            if (h == null) return;
            FlowEvent e = new FlowEvent();
            e.Kind = kind;
            for (int i = 0; i + 1 < kv.Length; i += 2) e.Data[(string)kv[i]] = kv[i + 1];
            try
            {
                h(e);
            }
            catch (Exception ex)
            {
                // feature: flow.fail_safe
                // the window failing to show something must never stop a card half way through being written
                Log("event_handler_failed kind=" + kind + " error=" + ex);
            }
        }

        /// <summary>Tests only: runs right before the card is checked again and written.</summary>
        internal ThreadStart BeforeWriteForTests { get; set; }

        void Run(bool background, ThreadStart fn)
        {
            if (!background)
            {
                fn();
                return;
            }
            lock (gate) runningWorkers++;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Guarded(fn); }
                finally
                {
                    lock (gate)
                    {
                        runningWorkers--;
                        Monitor.PulseAll(gate);
                    }
                }
            });
        }

        // feature: flow.fail_safe
        /// <summary>A background step that fails in a way nobody planned for ends on the error screen, logged:
        /// never stuck on "Preparing" (a busy screen the window will not close over), never a dead worker taking
        /// the program down with it.</summary>
        void Guarded(ThreadStart fn)
        {
            try
            {
                fn();
            }
            catch (Exception e)
            {
                Log("unexpected_error state=" + State + " error=" + e);
                FlowState back;
                lock (gate)
                {
                    BackupInProgress = false;
                    polling = false;
                    back = CardInfo != null ? FlowState.Card : FlowState.Insert;
                }
                EnterError(T("err_title"), T("err_generic"), back, SelectedDrive, CardInfo);
            }
        }

        /// <summary>Right before the first write: the card in the slot is still the one the plan was made for, and
        /// the plan still holds (a card can be swapped, pulled or filled while the packages download).</summary>
        bool CardStillTheSame(Job job)
        {
            CardInfo now;
            try
            {
                now = Recognize.Inspect(job.Info.Mount);
            }
            catch (Exception e)
            {
                Log("card_recheck_failed mount=" + job.Info.Mount + " error=" + e.Message);
                return false;
            }
            CardInfo was = job.Info;
            bool same = now.Kind == was.Kind && now.Medium == was.Medium && now.CardState == was.CardState &&
                        now.Action == was.Action && string.Join(",", Py.Sorted(now.Apps)) == string.Join(",", Py.Sorted(was.Apps)) &&
                        now.CardSwVersion == was.CardSwVersion && now.FactoryUpdate == was.FactoryUpdate;
            Plan again = Planner.Make(now, job.Plan.Packages, job.Core, job.Plan.Action, SelectedDrive != null ? SelectedDrive.KindHint : null, job.Plan.AppOrder);
            if (!same || again.Blockers.Count > 0 || again.ArmAction != job.Plan.ArmAction)
            {
                Log("card_changed mount=" + was.Mount + " same=" + same + " blockers=" + string.Join("; ", again.Blockers) +
                    " arm=" + (again.ArmAction ?? "None") + " planned_arm=" + (job.Plan.ArmAction ?? "None"));
                return false;
            }
            return true;
        }

        /// <summary>Tests: wait for the running workers.</summary>
        public bool WaitIdle(int timeoutMs)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (gate)
            {
                while (runningWorkers > 0)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return false;
                    Monitor.Wait(gate, left);
                }
                return true;
            }
        }

        void Log(string m) { InstallerLog.Write(m, ConfigDir); }

        static string T(string key, params string[] args) { return Texts.T(key, args); }

        // ---- navigation

        public void NextFromWelcome(bool autoPoll = true, bool background = true)
        {
            lock (gate)
            {
                State = FlowState.Insert;
                SelectedDrive = null;
                CardInfo = null;
                LoadingCard = false;
                autoSelectSingle = true;
            }
            Emit("state_changed", "state", "insert");
            if (autoPoll) PollDrives(background);
        }

        public void StartOver()
        {
            if (IsBusy()) return;
            lock (gate)
            {
                State = FlowState.Welcome;
                SelectedDrive = null;
                CardInfo = null;
                AppOptions = new List<AppOption>();
                SelectedAppIds = new HashSet<string>();
                CustomAppOrder = false;
                draftOrderIds = null;
                orderExplicit = false;
                Plan = null;
                ApplyReport = null;
                DoneMessage = "";
                EjectWarning = null;
                ErrorTitle = "";
                ErrorMessage = "";
            }
            Emit("state_changed", "state", "welcome");
        }

        public void Back()
        {
            if (IsBusy()) return;
            switch (State)
            {
                case FlowState.Insert:
                    lock (gate) State = FlowState.Welcome;
                    Emit("state_changed", "state", "welcome");
                    break;
                case FlowState.Card:
                    lock (gate)
                    {
                        State = FlowState.Insert;
                        SelectedDrive = null;
                        CardInfo = null;
                        autoSelectSingle = false;
                    }
                    Emit("state_changed", "state", "insert");
                    PollDrives(false);
                    break;
                case FlowState.Backup:
                    lock (gate)
                    {
                        State = FlowState.Card;
                        BackupError = null;
                    }
                    Emit("state_changed", "state", "card");
                    break;
                case FlowState.Sources:
                    BackFromSources(true);
                    break;
                case FlowState.Error:
                    FlowState target = errorBackState;
                    if (target == FlowState.Card && CardInfo != null)
                    {
                        lock (gate) State = FlowState.Card;
                        Emit("state_changed", "state", "card");
                    }
                    else if (target == FlowState.Insert)
                    {
                        lock (gate)
                        {
                            State = FlowState.Insert;
                            SelectedDrive = null;
                            CardInfo = null;
                            autoSelectSingle = false;
                        }
                        Emit("state_changed", "state", "insert");
                    }
                    else
                    {
                        StartOver();
                    }
                    break;
                case FlowState.Done:
                    StartOver();
                    break;
            }
        }

        // ---- drives

        // feature: flow.insert_poll
        public void PollDrives(bool background = true)
        {
            if (State != FlowState.Insert || LoadingCard) return;
            if (background)
            {
                lock (gate)
                {
                    if (polling) return;
                    polling = true;
                }
                Run(true, delegate
                {
                    try { DoPollDrives(); }
                    finally { lock (gate) polling = false; }
                });
            }
            else
            {
                DoPollDrives();
            }
        }

        void DoPollDrives()
        {
            List<Drive> found = new List<Drive>();
            try { found = listDrivesFn(); }
            catch (Exception e) { Log("list_drives_failed error=" + e.Message); }
            int auto;  // 1: pick the one drive, 0: the list changed, -1: nothing to do
            lock (gate)
            {
                if (State != FlowState.Insert || LoadingCard) return;
                bool changed = !Drive.ListsEqual(Drives, found);
                Drives = found;
                if (autoSelectSingle && found.Count == 1) auto = 1;
                else auto = changed ? 0 : -1;
            }
            if (auto == 1) InspectAndLoadCard(found[0]);
            else if (auto == 0) Emit("drives_updated", "count", found.Count);
        }

        public void SelectDrive(Drive d, bool background = true)
        {
            lock (gate)
            {
                LoadingCard = true;
                SelectedDrive = d;
            }
            Emit("drives_updated", "loading", true);
            Run(background, delegate { InspectAndLoadCard(d); });
        }

        sealed class Catalog
        {
            public Dictionary<string, object> Core;
            public List<Dictionary<string, object>> Apps = new List<Dictionary<string, object>>();
        }

        Catalog LoadCatalog()
        {
            Dictionary<string, string> dirs = new Dictionary<string, string>();
            List<Pair<Dictionary<string, object>, string>> indexes = new List<Pair<Dictionary<string, object>, string>>();
            List<string> addedNames = new List<string>();  // beside indexes: the name of an added source, else null
            List<string> failed = new List<string>();
            if (overrideSource != null)
            {
                string norm = Sources.Normalize(overrideSource);
                string ld = Sources.LocalDir(norm);
                if (ld != null && FS.IsDir(ld))
                    indexes.Add(Sources.FetchLocalFolder(ld, ConfigDir));
                else
                    indexes.Add(new Pair<Dictionary<string, object>, string>(Sources.Fetch(null, norm, ConfigDir, null, true, false), null));
            }
            else
            {
                List<Source> configured = Sources.List(ConfigDir);
                bool hasCustom = configured.Exists(delegate (Source s) { return !s.IsDefault; });
                foreach (Source s in configured)
                {
                    if (s.IsDefault && s.PubkeyText == null && hasCustom) continue;
                    Dictionary<string, object> idx;
                    try
                    {
                        idx = Sources.Fetch(s, null, ConfigDir, null, true, true);
                    }
                    catch (Exception e)
                    {
                        // feature: sources.skip_failed
                        if (s.IsDefault || indexes.Count == 0) throw;
                        Log("added_source_failed url=" + s.Url + " error=" + e.Message);
                        failed.Add(s.Name);
                        continue;
                    }
                    addedNames.Add(s.IsDefault ? null : s.Name);
                    indexes.Add(new Pair<Dictionary<string, object>, string>(idx, Sources.LocalDir(Sources.Normalize(s.Url))));
                }
            }
            Catalog c = new Catalog();
            List<Dictionary<string, object>> parsed = new List<Dictionary<string, object>>();
            foreach (Pair<Dictionary<string, object>, string> ix in indexes) parsed.Add(ix.First);
            Dictionary<string, int> owners = Sources.PackageOwners(parsed);
            Dictionary<string, string> from = new Dictionary<string, string>();
            foreach (KeyValuePair<string, int> kv in owners)
                if (kv.Value < addedNames.Count && addedNames[kv.Value] != null) from[kv.Key] = addedNames[kv.Value];
            for (int pos = 0; pos < indexes.Count; pos++)
            {
                Pair<Dictionary<string, object>, string> ix = indexes[pos];
                foreach (Dictionary<string, object> pkg in SourceIndex.Packages(ix.First))
                {
                    if (owners[Json.Str(pkg, "id") ?? ""] != pos) continue;
                    dirs[Json.Str(pkg, "id") + "\0" + Json.Str(pkg, "version")] = ix.Second;
                    string type = Json.Str(pkg, "type");
                    if (type == "system" && Json.Str(pkg, "id") == "g80.core")
                    {
                        if (c.Core == null || Semver.Parse(Json.Str(pkg, "version")).CompareTo(Semver.Parse(Json.Str(c.Core, "version"))) > 0)
                            c.Core = pkg;
                    }
                    else if (type == "app")
                    {
                        c.Apps.Add(pkg);
                    }
                }
            }
            lock (gate)
            {
                pkgLocalDirs = dirs;
                appSources = from;
                failedSources = failed;
            }
            return c;
        }

        // feature: card.app_list, card.app_order
        /// <summary>Order (id, name) pairs: the ids in order_ids first (stale and repeated ids ignored), the rest A-Z by
        /// name, case-insensitive, then by name and id (reference: flow.sort_app_order, spec/cases/app_order.json).</summary>
        public static List<string> SortAppOrder(List<Pair<string, string>> items, IList<string> orderIds)
        {
            Dictionary<string, int> rank = new Dictionary<string, int>();
            if (orderIds != null)
                foreach (string aid in orderIds)
                    if (!rank.ContainsKey(aid)) rank[aid] = rank.Count;
            int fallback = rank.Count;
            List<Pair<string, string>> sorted = new List<Pair<string, string>>(items);
            sorted.Sort(delegate (Pair<string, string> x, Pair<string, string> y)
            {
                int rx, ry;
                int kx = rank.TryGetValue(x.First, out rx) ? rx : fallback;
                int ky = rank.TryGetValue(y.First, out ry) ? ry : fallback;
                if (kx != ky) return kx.CompareTo(ky);
                int c = Py.CodePointCompare(x.Second.ToLowerInvariant(), y.Second.ToLowerInvariant());
                if (c != 0) return c;
                c = Py.CodePointCompare(x.Second, y.Second);
                if (c != 0) return c;
                return Py.CodePointCompare(x.First, y.First);
            });
            List<string> o = new List<string>();
            foreach (Pair<string, string> p in sorted) o.Add(p.First);
            return o;
        }

        // feature: card.app_list, card.app_order
        List<AppOption> BuildAppOptions(CardInfo info, Dictionary<string, object> core, List<Dictionary<string, object>> all, string driveKindHint, IList<string> orderIds)
        {
            string effective = Json.Str(core, "version");
            if (effective == null && info.CarReport != null && !string.IsNullOrEmpty(info.CarReport.LauncherVersion))
                effective = info.CarReport.LauncherVersion;
            Dictionary<string, List<Dictionary<string, object>>> byId = new Dictionary<string, List<Dictionary<string, object>>>();
            foreach (Dictionary<string, object> p in all)
            {
                string id = (string)p["id"];
                if (!byId.ContainsKey(id)) byId[id] = new List<Dictionary<string, object>>();
                byId[id].Add(p);
            }
            List<string> ids = new List<string>(byId.Keys);
            ids.Sort(Py.CodePointCompare);
            List<AppOption> o = new List<AppOption>();
            Semver effV = Semver.Try(effective);
            foreach (string pid in ids)
            {
                List<Dictionary<string, object>> entries = byId[pid];
                entries.Sort(delegate (Dictionary<string, object> x, Dictionary<string, object> y)
                {
                    return Semver.Parse((string)y["version"]).CompareTo(Semver.Parse((string)x["version"]));
                });
                Dictionary<string, object> chosen = null;
                string coreReason = null;
                if (effV != null)
                {
                    foreach (Dictionary<string, object> c in entries)
                    {
                        string req = Planner.RequiresCore(c);
                        if (req != null && req.StartsWith(">="))
                        {
                            Semver m = Semver.Try(req.Substring(2));
                            if (m != null && Semver.Less(effV, m)) continue;
                        }
                        chosen = c;
                        break;
                    }
                }
                if (chosen == null)
                {
                    chosen = entries[0];
                    string req = Planner.RequiresCore(chosen);
                    coreReason = T("card_app_reason_core", "req", req != null && req.StartsWith(">=") ? req.Substring(2) : "latest");
                }
                List<string> media = Planner.Media(chosen);
                AppOption a = new AppOption();
                a.Allowed = true;
                if (coreReason != null)
                {
                    a.Allowed = false;
                    a.Reason = coreReason;
                }
                long? kb = Json.IntValue(Json.Get(chosen, "size_kb"));
                a.Id = pid;
                a.Name = Json.Str(chosen, "name") ?? pid;
                a.Version = (string)chosen["version"];
                a.SizeBytes = kb != null ? kb.Value * 1024 : (Json.IntValue(Json.Get(chosen, "size")) ?? 0);
                a.Description = Json.Str(chosen, "description") ?? "";
                a.Entry = chosen;
                a.SelectedByDefault = a.Allowed && (info.Apps.Contains(pid) || (pid == "carplay" && (media.Contains(info.Medium) || driveKindHint == "sd")));
                string iv;
                a.InstalledVersion = info.AppVersions.TryGetValue(pid, out iv) ? iv : null;
                string sn;
                a.SourceName = appSources.TryGetValue(pid, out sn) ? sn : null;
                o.Add(a);
            }
            // the launcher tile order: the card's or the user's; with none, alphabetical by name (0.9.0)
            List<string> ordered = SortAppOrder(Pairs(o), orderIds ?? new List<string>());
            Dictionary<string, AppOption> byOpt = new Dictionary<string, AppOption>();
            foreach (AppOption x in o) byOpt[x.Id] = x;
            List<AppOption> outList = new List<AppOption>();
            foreach (string pid in ordered) outList.Add(byOpt[pid]);
            return outList;
        }

        static List<Pair<string, string>> Pairs(List<AppOption> o)
        {
            List<Pair<string, string>> l = new List<Pair<string, string>>();
            foreach (AppOption x in o) l.Add(new Pair<string, string>(x.Id, x.Name));
            return l;
        }

        static bool RefusingProblem(string p)
        {
            return p.Contains("root AppUpgrade is our installer without an armed STATE") || p.Contains("multiple .ver files");
        }

        void InspectAndLoadCard(Drive d)
        {
            CardInfo info;
            try
            {
                info = Recognize.Inspect(d.Mount);
            }
            catch (Exception e)
            {
                Log("inspect_failed mount=" + d.Mount + " error=" + e.Message);
                EnterError(T("err_title"), MapError(e, ""), FlowState.Insert, null, null);
                return;
            }
            if (info.Kind == "magic")
            {
                Log("refused_magic_card mount=" + d.Mount);
                EnterError(T("refusal_magic_title"), T("refusal_magic_body"), FlowState.Insert, d, info);
                return;
            }
            foreach (string p in info.Problems)
            {
                if (!RefusingProblem(p)) continue;
                Log("refused_card_problem mount=" + d.Mount + " problem=" + p);
                EnterError(T("refusal_card_title"), T("refusal_card_body"), FlowState.Insert, d, info);
                return;
            }
            Catalog cat;
            try
            {
                cat = LoadCatalog();
            }
            catch (Exception e)
            {
                Log("catalog_load_failed error=" + e.Message);
                EnterError(T("err_title"), MapError(e, ""), FlowState.Insert, d, info);
                return;
            }
            List<string> orderIds;
            bool hasCustom, wasDraft;
            lock (gate)
            {
                // a draft kept across a trip to Sources (BackFromSources) wins over the card's own order
                wasDraft = draftOrderIds != null;
                if (draftOrderIds != null)
                {
                    orderIds = draftOrderIds;
                    hasCustom = draftOrderIds.Count > 0;
                }
                else
                {
                    orderIds = info.AppOrder;
                    hasCustom = info.AppOrder.Count > 0;
                }
                draftOrderIds = null;
            }
            List<AppOption> options = BuildAppOptions(info, cat.Core, cat.Apps, d.KindHint, orderIds);
            lock (gate)
            {
                SelectedDrive = d;
                CardInfo = info;
                CoreEntry = cat.Core;
                AppOptions = options;
                HashSet<string> sel = new HashSet<string>();
                foreach (AppOption o in options) if (o.SelectedByDefault) sel.Add(o.Id);
                SelectedAppIds = sel;
                CustomAppOrder = hasCustom;
                orderExplicit = wasDraft;
                LoadingCard = false;
                BackupDone = false;
                BackupPath = null;
                BackupError = null;
                RecomputePlan();
                State = FlowState.Card;
            }
            Emit("state_changed", "state", "card");
        }

        void RecomputePlan()
        {
            if (CardInfo == null)
            {
                Plan = null;
                return;
            }
            List<Dictionary<string, object>> sel = new List<Dictionary<string, object>>();
            List<string> order = new List<string>();
            foreach (AppOption o in AppOptions) if (SelectedAppIds.Contains(o.Id)) { sel.Add(o.Entry); order.Add(o.Id); }
            Plan = Planner.Make(CardInfo, sel, CoreEntry, "install", SelectedDrive != null ? SelectedDrive.KindHint : null, CustomAppOrder ? order : null);
            Plan.BlockFactory = BlockChoice(CardInfo);
        }

        // feature: card.app_order
        /// <summary>Move app_id to to_index in the launcher display order (clamped). False when nothing moved.</summary>
        public bool MoveApp(string appId, int toIndex)
        {
            bool moved = false;
            lock (gate)
            {
                int idx = AppOptions.FindIndex(delegate (AppOption o) { return o.Id == appId; });
                if (idx >= 0)
                {
                    int target = Math.Max(0, Math.Min(AppOptions.Count - 1, toIndex));
                    if (target != idx)
                    {
                        AppOption item = AppOptions[idx];
                        AppOptions.RemoveAt(idx);
                        AppOptions.Insert(target, item);
                        CustomAppOrder = true;
                        orderExplicit = true;
                        RecomputePlan();
                        moved = true;
                    }
                }
            }
            if (moved) Emit("state_changed", "state", "card");
            return moved;
        }

        // feature: card.app_order
        /// <summary>Clear the custom order and sort the apps A-Z. True when the list or the order changed.</summary>
        public bool ResetAppOrder()
        {
            bool changed;
            lock (gate)
            {
                List<string> ordered = SortAppOrder(Pairs(AppOptions), new List<string>());
                Dictionary<string, AppOption> byOpt = new Dictionary<string, AppOption>();
                foreach (AppOption o in AppOptions) byOpt[o.Id] = o;
                List<AppOption> sorted = new List<AppOption>();
                foreach (string pid in ordered) sorted.Add(byOpt[pid]);
                changed = CustomAppOrder;
                for (int i = 0; i < sorted.Count && !changed; i++)
                    if (sorted[i].Id != AppOptions[i].Id) changed = true;
                AppOptions = sorted;
                CustomAppOrder = false;
                orderExplicit = true;
                RecomputePlan();
            }
            if (changed) Emit("state_changed", "state", "card");
            return changed;
        }

        public void ToggleApp(string id, bool selected)
        {
            bool changed = false;
            lock (gate)
            {
                AppOption o = AppOptions.Find(delegate (AppOption x) { return x.Id == id; });
                if (o != null && !(selected && !o.Allowed))
                {
                    HashSet<string> sel = new HashSet<string>(SelectedAppIds);
                    if (selected) sel.Add(id); else sel.Remove(id);
                    SelectedAppIds = sel;
                    RecomputePlan();
                    changed = true;
                }
            }
            if (changed) Emit("state_changed", "state", "card");
        }

        public void SetSelectedApps(IEnumerable<string> ids)
        {
            lock (gate)
            {
                HashSet<string> ok = new HashSet<string>();
                foreach (AppOption o in AppOptions) if (o.Allowed) ok.Add(o.Id);
                HashSet<string> sel = new HashSet<string>();
                foreach (string i in ids) if (ok.Contains(i)) sel.Add(i);
                SelectedAppIds = sel;
                RecomputePlan();
            }
            Emit("state_changed", "state", "card");
        }

        List<string> AppIds()
        {
            List<string> ids = new List<string>();
            foreach (AppOption o in AppOptions) ids.Add(o.Id);
            return ids;
        }

        // feature: card.summary
        public CardSummary GetCardSummary()
        {
            lock (gate)
            {
                CardSummary s = new CardSummary();
                CardInfo info = CardInfo;
                if (info == null) return s;
                string kindHint = SelectedDrive != null ? SelectedDrive.KindHint : null;
                if (info.Kind == "map_card") s.Title = T("card_title_map");
                else if (info.Kind == "apps_card")
                    s.Title = kindHint == "sd" ? T("card_title_apps_sd") : kindHint == "usb" ? T("card_title_apps_usb") : T("card_title_apps_other");
                else s.Title = kindHint == "sd" ? T("card_title_blank_sd") : T("card_title_blank");
                s.SwLine = info.CardSwVersion != null ? T("card_sw_line", "sw", info.CardSwVersion) : T("card_sw_unknown");
                CarReport cr = info.CarReport;
                if (cr != null && cr.Status == "installed") s.CarLine = T("card_car_installed", "ver", cr.LauncherVersion ?? cr.ShellVersion ?? "");
                else if (cr != null && cr.Status == "restored") s.CarLine = T("card_car_restored");
                else s.CarLine = T("card_car_none");
                if (info.Apps.Count > 0)
                {
                    Dictionary<string, string> names = AppNames();
                    List<string> shown = new List<string>();
                    foreach (string a in info.Apps)
                    {
                        string n;
                        shown.Add(names.TryGetValue(a, out n) ? n : a);
                    }
                    s.OnCardLine = T("card_on_card_apps", "apps", string.Join(", ", shown));
                }
                else
                {
                    s.OnCardLine = T("card_on_card_none");
                }
                if (info.Medium == "usb") s.Notes.Add(Planner.NonMapMediaWarning(kindHint));
                if (info.CardState == "disarming") s.Notes.Add(T("card_interrupted_note"));
                if (info.Kind == "map_card" && info.Apps.Count == 0 && cr != null && cr.Status == "installed") s.Notes.Add(T("card_reinstall_note"));
                foreach (string n in failedSources) s.Notes.Add(T("card_source_failed", "name", n));
                string w = SoftwareWarningText();
                if (w != null) s.Notes.Add(w);
                s.BlockFactory = BlockChoice(info);
                s.CustomOrder = CustomAppOrder;
                s.BlockFactoryNote = T(BlockFactoryUpdate ? "card_block_factory_on" : "card_block_factory_off");
                s.SpaceLine = T("card_space_line", "need", FlowText.FormatBytes(Plan != null ? Plan.RequiredBytes : 0), "free", FlowText.FormatBytes(info.FreeBytes));
                if (AppOptions.Count == 0)
                {
                    s.BlockerText = T("card_no_apps_available");
                }
                else if (SelectedAppIds.Count == 0)
                {
                    s.BlockerText = T("card_select_one");
                }
                else if (Plan != null && Plan.Blockers.Count > 0)
                {
                    string j = string.Join(" ", Plan.Blockers).ToLowerInvariant();
                    if (j.Contains("free space")) s.BlockerText = T("card_space_low");
                    else s.BlockerText = T("refusal_card_body");
                }
                s.CanContinue = SelectedAppIds.Count > 0 && Plan != null && Plan.Blockers.Count == 0;
                s.CanRemove = CoreEntry != null && info.Kind != "magic";
                s.Updates = FlowText.UpdateLines(info, CoreEntry, AppOptions);
                s.PrimaryText = s.Updates.Count == 0 ? T("btn_continue") : T("btn_update_card");
                return s;
            }
        }

        /// <summary>Display names: the sources' names, else the card's own app.json names (callers fall back to the id).</summary>
        public Dictionary<string, string> AppNames()
        {
            lock (gate)
            {
                Dictionary<string, string> n = CardInfo != null ? new Dictionary<string, string>(CardInfo.AppNames) : new Dictionary<string, string>();
                foreach (AppOption o in AppOptions) n[o.Id] = o.Name;
                return n;
            }
        }

        string SoftwareWarningText()
        {
            CardInfo info = CardInfo;
            if (info == null || info.CardSwVersion == null) return null;
            string sw = info.CardSwVersion;
            List<Dictionary<string, object>> pkgs = new List<Dictionary<string, object>>();
            foreach (AppOption o in AppOptions) if (SelectedAppIds.Contains(o.Id)) pkgs.Add(o.Entry);
            if (Plan != null && Plan.ArmAction != null && CoreEntry != null) pkgs.Add(CoreEntry);
            if (pkgs.Count == 0) foreach (AppOption o in AppOptions) if (o.Allowed) pkgs.Add(o.Entry);
            foreach (Dictionary<string, object> p in pkgs)
            {
                List<string> cars = Json.StringList(Json.Get(p, "cars")) ?? new List<string>();
                if (cars.Count > 0 && !cars.Contains(sw))
                    return T("card_sw_warning", "sw", sw, "tested", string.Join(", ", cars.GetRange(0, Math.Min(2, cars.Count))));
            }
            return null;
        }

        // ---- install / remove

        sealed class Job
        {
            public Plan Plan;
            public CardInfo Info;
            public Dictionary<string, object> Core;
            public bool EjectAfter;
        }

        // feature: card.eject_option
        public void SetEjectAfterInstall(bool enabled)
        {
            lock (gate) EjectAfterInstall = enabled;
        }

        // feature: card.factory_block
        bool? BlockChoice(CardInfo info)
        {
            return info.FactoryUpdate == "none" ? (bool?)null : BlockFactoryUpdate;
        }

        public void SetBlockFactoryUpdate(bool enabled)
        {
            lock (gate)
            {
                BlockFactoryUpdate = enabled;
                RecomputePlan();
            }
            Emit("state_changed", "state", "card");
        }

        void ResetForPrepare(string action)
        {
            PreparingAction = action;
            ProgressFraction = 0.05;
            ProgressText = T("prep_step_check");
            ApplyReport = null;
            DoneMessage = "";
            EjectWarning = null;
            State = FlowState.Preparing;
        }

        public bool StartInstall(bool background = true)
        {
            Job job = null;
            lock (gate)
            {
                if (State == FlowState.Card && CardInfo != null)
                {
                    RecomputePlan();
                    if (SelectedAppIds.Count > 0 && Plan != null && Plan.Blockers.Count == 0)
                    {
                        job = new Job();
                        job.Plan = Plan;
                        job.Info = CardInfo;
                        job.Core = CoreEntry;
                        job.EjectAfter = EjectAfterInstall;
                        ResetForPrepare("install");
                    }
                }
            }
            if (job == null) return false;
            Emit("state_changed", "state", "preparing");
            Run(background, delegate { RunPrepare(job); });
            return true;
        }

        // feature: card.remove
        public bool StartRemove(bool background = true)
        {
            Job job = null;
            bool blocked = false;
            lock (gate)
            {
                if (State == FlowState.Card && CardInfo != null && CoreEntry != null)
                {
                    // Remove Apps keeps the card's own tile order (card.app_order)
                    Plan p = Planner.Make(CardInfo, new List<Dictionary<string, object>>(), CoreEntry, "restore", null, CardInfo.AppOrder);
                    p.BlockFactory = BlockChoice(CardInfo);
                    if (p.Blockers.Count > 0)
                    {
                        blocked = true;
                    }
                    else
                    {
                        job = new Job();
                        job.Plan = p;
                        job.Info = CardInfo;
                        job.Core = CoreEntry;
                        job.EjectAfter = EjectAfterInstall;
                        ResetForPrepare("restore");
                    }
                }
            }
            if (blocked)
            {
                EnterError(T("refusal_card_title"), T("refusal_card_body"), FlowState.Card, SelectedDrive, CardInfo);
                return false;
            }
            if (job == null) return false;
            Emit("state_changed", "state", "preparing");
            Run(background, delegate { RunPrepare(job); });
            return true;
        }

        void SetProgress(double f, string text)
        {
            double v;
            lock (gate)
            {
                ProgressFraction = Math.Max(0, Math.Min(1, f));
                ProgressText = text;
                v = ProgressFraction;
            }
            Emit("progress", "fraction", v, "text", text);
        }

        void RunPrepare(Job job)
        {
            Plan p = job.Plan;
            CardInfo info = job.Info;
            string cache = FS.Join(ConfigDir, "cache");
            Dictionary<string, string> pkgPaths = new Dictionary<string, string>();
            string corePath = null;
            List<Dictionary<string, object>> items = new List<Dictionary<string, object>>(p.Packages);
            if (p.ArmAction != null && job.Core != null) items.Add(job.Core);
            double total = Math.Max(1, items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                Dictionary<string, object> e = items[i];
                bool isCore = p.ArmAction != null && job.Core != null && i == items.Count - 1;
                string name = Json.Str(e, "name") ?? (isCore ? "G80 Core" : Json.Str(e, "id"));
                SetProgress(0.05 + 0.35 * (i / total), T("prep_step_download", "name", name));
                string key = Json.Str(e, "id") + "\0" + Json.Str(e, "version");
                string ldir;
                lock (gate) pkgLocalDirs.TryGetValue(key, out ldir);
                try
                {
                    string path = Download.Get(e, cache, ldir);
                    if (isCore) corePath = path; else pkgPaths[(string)e["id"]] = path;
                }
                catch (Exception ex)
                {
                    Log("download_failed id=" + Json.Str(e, "id") + " error=" + ex.Message);
                    EnterError(T("err_title"), MapError(ex, name), FlowState.Card, SelectedDrive, info);
                    return;
                }
            }
            SetProgress(0.45, T("prep_step_check"));
            try
            {
                foreach (string path in pkgPaths.Values) Package.Check(path);
                if (corePath != null) Package.Check(corePath);
            }
            catch (Exception ex)
            {
                Log("package_check_failed error=" + ex.Message);
                EnterError(T("err_title"), MapError(ex, ""), FlowState.Card, SelectedDrive, info);
                return;
            }
            if (BeforeWriteForTests != null) BeforeWriteForTests();
            // feature: flow.fail_safe
            if (!CardStillTheSame(job))
            {
                EnterError(T("err_title"), T("err_drive"), FlowState.Insert, SelectedDrive, info);
                return;
            }
            ApplyReport report;
            try
            {
                report = Applier.Apply(p, info.Mount, pkgPaths, corePath, delegate (string stage, int cur, int tot)
                {
                    if (stage == "prepare" || stage == "install") SetProgress(0.55, T("prep_step_write"));
                    else if (stage == "verify") SetProgress(0.70 + 0.22 * ((double)cur / Math.Max(1, tot)), T("prep_step_verify"));
                }, ConfigDir, null);
            }
            catch (Exception ex)
            {
                Log("apply_failed mount=" + info.Mount + " error=" + ex.Message);
                EnterError(T("err_title"), MapError(ex, ""), FlowState.Card, SelectedDrive, info);
                return;
            }
            string warn = null;
            if (job.EjectAfter)
            {
                SetProgress(0.95, T("prep_step_eject"));
                try
                {
                    ejectFn(info.Mount);
                }
                catch (Exception ex)
                {
                    Log("eject_failed mount=" + info.Mount + " error=" + ex.Message);
                    warn = T("done_eject_warning");
                }
            }
            else
            {
                Log("eject_skipped mount=" + info.Mount);
            }
            // feature: flow.done
            // What the car will do with this card: an armed card brings up the update offer (also one armed by an
            // earlier run and not armed again now); any other card just carries apps.
            string msg = report.State.State == "armed" ? T("done_update_needed") : T("done_no_update");
            if (p.BlockFactory == false) msg += "\n\n" + T("done_factory_open");
            lock (gate)
            {
                ApplyReport = report;
                DoneMessage = msg;
                EjectWarning = warn;
                ProgressFraction = 1;
                State = FlowState.Done;
            }
            Emit("state_changed", "state", "done");
        }

        // ---- backup

        // feature: card.backup
        public string DefaultBackupDir()
        {
            string b = FS.Documents;
            string name = "G80 card backup " + todayFn();
            string cand = FS.Join(b, name);
            int n = 2;
            while (FS.Exists(cand) && FS.ListDirOrEmpty(cand).Count > 0)
            {
                cand = FS.Join(b, name + " (" + n + ")");
                n++;
            }
            return cand;
        }

        public void OpenBackup()
        {
            if (CardInfo == null || IsBusy()) return;
            lock (gate)
            {
                BackupError = null;
                BackupProgressText = "";
                BackupProgressFraction = 0;
                State = FlowState.Backup;
            }
            Emit("state_changed", "state", "backup");
        }

        public bool StartBackup(string target, bool background = true)
        {
            bool refused = false;
            string card = null, dst = null;
            lock (gate)
            {
                if (CardInfo == null || BackupInProgress) return false;
                card = FS.Resolve(CardInfo.Mount);
                dst = FS.Resolve(FS.ExpandUser(target));
                if (FS.IsInside(dst, card))
                {
                    BackupError = T("backup_err_inside_card");
                    refused = true;
                }
                else
                {
                    BackupError = null;
                    BackupDone = false;
                    BackupInProgress = true;
                    BackupProgressFraction = 0;
                    BackupProgressText = T("backup_progress", "done", "0", "total", "0");
                }
            }
            if (refused)
            {
                Emit("error", "message", BackupError ?? "");
                return false;
            }
            Emit("progress", "fraction", 0.0, "text", BackupProgressText);
            Run(background, delegate { RunBackup(card, dst); });
            return true;
        }

        void RunBackup(string card, string dst)
        {
            try
            {
                List<string> relDirs = new List<string>();
                List<Pair<string, string>> files = new List<Pair<string, string>>();
                string top = card.TrimEnd(FS.Sep, '/');
                if (top.Length == 2 && top[1] == ':') top += FS.Sep;
                FS.Walk(top, delegate (string dir, List<string> dirs, List<string> names)
                {
                    string rel = string.Equals(dir, top, StringComparison.Ordinal) ? "" : FS.Rel(top, dir);
                    relDirs.Add(rel);
                    foreach (string n in names)
                    {
                        string full = FS.Join(dir, n);
                        if (FS.IsRegularNoFollow(full)) files.Add(new Pair<string, string>(full, rel.Length == 0 ? n : rel + "/" + n));
                    }
                    return WindowsSkip(dir, dirs, top);
                });
                FS.Mkdirs(dst);
                foreach (string r in relDirs) if (r.Length > 0) FS.Mkdirs(FS.Join(dst, r));
                for (int i = 0; i < files.Count; i++)
                {
                    CopyWithStat(files[i].First, FS.Join(dst, files[i].Second));
                    string msg = T("backup_progress", "done", (i + 1).ToString(), "total", files.Count.ToString());
                    double f = (i + 1) / (double)Math.Max(1, files.Count);
                    lock (gate)
                    {
                        BackupProgressFraction = f;
                        BackupProgressText = msg;
                    }
                    Emit("progress", "fraction", f, "text", msg);
                }
                Log("backup_complete src=" + card + " dst=" + dst + " files=" + files.Count);
                lock (gate)
                {
                    BackupInProgress = false;
                    BackupDone = true;
                    BackupPath = dst;
                    BackupCount = files.Count;
                    BackupProgressFraction = 1;
                    BackupProgressText = T("backup_done", "count", files.Count.ToString());
                }
                Emit("backup_done", "path", dst, "count", files.Count);
            }
            catch (Exception e)
            {
                Log("backup_failed src=" + card + " dst=" + dst + " error=" + e.Message);
                lock (gate)
                {
                    BackupInProgress = false;
                    BackupError = T("backup_err_failed");
                }
                Emit("error", "message", BackupError ?? "");
            }
        }

        /// <summary>Windows puts "System Volume Information" (unreadable) at the root of every FAT volume; it is
        /// not the card's, so a backup leaves it out.</summary>
        static List<string> WindowsSkip(string dir, List<string> dirs, string top)
        {
            if (!FS.IsWindows || !string.Equals(dir, top, StringComparison.Ordinal)) return dirs;
            return dirs.FindAll(delegate (string d) { return !string.Equals(d, "System Volume Information", StringComparison.OrdinalIgnoreCase); });
        }

        /// <summary>Copy bytes in chunks, then the times (shutil.copy2).</summary>
        static void CopyWithStat(string src, string dst)
        {
            using (FileStream i = FS.OpenRead(src))
            using (FileStream o = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 262144))
            {
                i.CopyTo(o, 262144);
                o.Flush(true);
            }
            // feature: card.copy_first
            // a backup that does not read back the same as the card is no backup
            if (Hash.Sha256File(dst) != Hash.Sha256File(src)) throw new ReadBackException(dst, "is not the same as " + src);
            try
            {
                File.SetLastWriteTimeUtc(dst, File.GetLastWriteTimeUtc(src));
                File.SetLastAccessTimeUtc(dst, File.GetLastAccessTimeUtc(src));
            }
            catch (Exception) { }
        }

        // ---- sources

        // feature: sources.screen
        public void OpenSources(bool background = true)
        {
            if (IsBusy()) return;
            lock (gate)
            {
                if (State != FlowState.Sources) returnFromSources = State;
                SourcesList = Sources.List(ConfigDir);
                PendingSource = null;
                SourceError = null;
                SourceStatus = null;
                SourceChecking = false;
                sourcesDirty = false;
                ListedSources = null;
                ListedLoading = true;
                SourceFromList = false;
                State = FlowState.Sources;
            }
            Emit("state_changed", "state", "sources");
            Run(background, LoadListedSources);
        }

        // feature: sources.third_party
        /// <summary>The list of third-party sources. Not getting it stops nothing: the screen says so.</summary>
        void LoadListedSources()
        {
            List<ListedSource> listed = null;
            try { listed = Sources.FetchListed(overrideSource); }
            catch (Exception e) { Log("listed_sources_failed error=" + e.Message); }
            bool show;
            lock (gate)
            {
                ListedSources = listed;
                ListedLoading = false;
                show = State == FlowState.Sources;
            }
            if (show) Emit("listed_sources");
        }

        public bool IsSourceOn(string url)
        {
            string k = Sources.Key(url);
            return SourcesList.Exists(delegate (Source s) { return Sources.Key(s.Url) == k; });
        }

        /// <summary>Turn on, first step: the source checked against the key in the list, then the owner confirms.</summary>
        public void PreviewListedSource(ListedSource s, bool background = true)
        {
            PreviewSource(s.Url, s.PubkeyText, background, s);
        }

        public void PreviewSource(string raw0, string pubkey = null, bool background = true, ListedSource listed = null)
        {
            string raw = (raw0 ?? "").Trim();
            if (raw.Length == 0)
            {
                lock (gate) SourceError = T("err_source_fetch");
                Emit("error", "message", SourceError ?? "");
                return;
            }
            lock (gate)
            {
                SourceFromList = listed != null;
                SourceChecking = true;
                SourceError = null;
                SourceStatus = T("sources_checking");
                PendingSource = null;
            }
            Emit("state_changed", "state", "sources");
            Run(background, delegate { RunPreviewSource(raw, pubkey, listed); });
        }

        void RunPreviewSource(string raw, string pubkey, ListedSource listed)
        {
            try
            {
                string norm = Sources.Normalize(raw);
                if (Sources.IsDefault(norm)) throw new SourceException("already default source");
                string pub = pubkey ?? Sources.DiscoverPubkey(norm);
                G80Apps.Crypto.MinisignPublicKey pk = G80Apps.Crypto.Minisign.ParsePublicKey(pub);
                Dictionary<string, object> parsed = Sources.Fetch(null, norm, ConfigDir, pub, true, false);
                SourcePreview preview = new SourcePreview();
                preview.Url = norm;
                preview.Name = listed != null ? listed.Name : Json.Str(parsed, "name") ?? norm;
                preview.KeyId = pk.KeyIdHex;
                preview.PubkeyText = pub;
                preview.TrustWarning = T(listed != null ? "sources_third_warning" : "sources_trust_warning");
                lock (gate)
                {
                    SourceChecking = false;
                    PendingSource = preview;
                    SourceStatus = null;
                    SourceError = null;
                }
                Emit("source_preview");
            }
            catch (Exception e)
            {
                Log("preview_source_failed url=" + raw + " error=" + e.Message);
                lock (gate)
                {
                    SourceChecking = false;
                    SourceStatus = null;
                    PendingSource = null;
                    SourceError = MapError(e, "");
                }
                Emit("error", "message", SourceError ?? "");
            }
        }

        public bool ConfirmAddSource(bool trusted)
        {
            SourcePreview p;
            lock (gate)
            {
                if (!trusted)
                {
                    SourceError = T("sources_need_trust");
                    p = null;
                }
                else
                {
                    if (PendingSource == null) SourceError = T("err_source_fetch");
                    p = PendingSource;
                }
            }
            if (p == null)
            {
                Emit("error", "message", SourceError ?? "");
                return false;
            }
            try
            {
                Source added = Sources.Add(p.Url, p.PubkeyText, p.Name, ConfigDir);
                lock (gate)
                {
                    SourcesList = Sources.List(ConfigDir);
                    PendingSource = null;
                    SourceError = null;
                    SourceStatus = T("sources_added_ok", "name", added.Name);
                    sourcesDirty = true;
                }
                Emit("source_added", "name", added.Name);
                return true;
            }
            catch (Exception e)
            {
                Log("add_source_failed url=" + p.Url + " error=" + e.Message);
                lock (gate) SourceError = MapError(e, "");
                Emit("error", "message", SourceError ?? "");
                return false;
            }
        }

        public bool RemoveConfiguredSource(string url)
        {
            try
            {
                bool removed = Sources.Remove(url, ConfigDir);
                lock (gate)
                {
                    SourcesList = Sources.List(ConfigDir);
                    SourceError = null;
                    if (removed) sourcesDirty = true;
                }
                Emit("state_changed", "state", "sources");
                return removed;
            }
            catch (Exception e)
            {
                Log("remove_source_failed url=" + url + " error=" + e.Message);
                lock (gate) SourceError = MapError(e, "");
                Emit("error", "message", SourceError ?? "");
                return false;
            }
        }

        public void BackFromSources(bool background = true)
        {
            FlowState target;
            bool dirty;
            Drive drive;
            lock (gate)
            {
                target = returnFromSources;
                dirty = sourcesDirty;
                drive = SelectedDrive;
                sourcesDirty = false;
                PendingSource = null;
                SourceError = null;
                SourceStatus = null;
            }
            if (target == FlowState.Card && drive != null && dirty)
            {
                lock (gate)
                {
                    // the order on screen goes into the reload (reference: _draft_order_ids)
                    if (orderExplicit) draftOrderIds = CustomAppOrder ? AppIds() : new List<string>();
                    else draftOrderIds = null;
                    LoadingCard = true;
                }
                Run(background, delegate { InspectAndLoadCard(drive); });
            }
            else
            {
                lock (gate) State = target;
                Emit("state_changed", "state", target.ToString().ToLowerInvariant());
            }
        }

        // ---- errors and the report

        void EnterError(string title, string message, FlowState back, Drive drive, CardInfo info)
        {
            lock (gate)
            {
                LoadingCard = false;
                ErrorTitle = title;
                ErrorMessage = message;
                errorBackState = back;
                CanSaveReport = true;
                if (drive != null) SelectedDrive = drive;
                if (info != null) CardInfo = info;
                State = FlowState.Error;
            }
            Emit("state_changed", "state", "error");
        }

        // feature: flow.errors
        /// <summary>_map_exception_message: internal errors to plain words.</summary>
        public string MapError(Exception e, string pkgName)
        {
            string low = e.Message.ToLowerInvariant();
            if (e is SourceException || e is G80Apps.Crypto.MinisignException || e is IndexException)
            {
                if (low.Contains("newer installer") || low.Contains("format")) return T("err_source_newer");
                if (low.Contains("no public key")) return T("err_source_nokey");
                if (low.Contains("verification failed") || low.Contains("invalid public key") || low.Contains("key")) return T("err_source_verify");
                return T("err_source_fetch");
            }
            if (e is DownloadException) return T("err_download", "name", string.IsNullOrEmpty(pkgName) ? "the app" : pkgName);
            if (e is ApplyException) return low.Contains("verification failed") ? T("err_verify") : T("err_write");
            if (e is DriveException) return T("err_drive");
            return T("err_generic");
        }

        public string DefaultReportPath()
        {
            return FS.Join(FS.Documents, "G80-Apps-report-" + todayFn() + ".zip");
        }

        // feature: report.zip
        public string SaveReport(string outPath)
        {
            string target = FS.ExpandUser(outPath);
            FS.Mkdirs(FS.DirName(target));
            string mount = CardInfo != null ? CardInfo.Mount : (SelectedDrive != null ? SelectedDrive.Mount : null);
            ZipWriter w = new ZipWriter();
            string logDir = FS.DirName(InstallerLog.PathIn(ConfigDir));
            if (FS.IsDir(logDir))
            {
                List<string> logs = FS.ListDirOrEmpty(logDir).FindAll(delegate (string n) { return n.StartsWith("installer.log"); });
                foreach (string n in Py.Sorted(logs))
                {
                    string p = FS.Join(logDir, n);
                    if (!FS.IsFile(p)) continue;
                    int[] st = ZipWriter.DosStamp(File.GetLastWriteTime(p));
                    w.Add("installer_log/" + n, ReadShared(p), 0x81A4, st[0], st[1]);
                }
            }
            if (mount != null && FS.IsDir(FS.Join(mount, "g80probe")))
            {
                string top = mount.TrimEnd(FS.Sep, '/');
                FS.Walk(FS.Join(mount, "g80probe"), delegate (string dir, List<string> dirs, List<string> files)
                {
                    foreach (string f in files)
                    {
                        string p = FS.Join(dir, f);
                        if (!FS.IsFile(p)) continue;
                        int[] st = ZipWriter.DosStamp(File.GetLastWriteTime(p));
                        w.Add(FS.Rel(top, p), FS.ReadBytes(p), 0x81A4, st[0], st[1]);
                    }
                    return dirs;
                });
            }
            FS.WritePlain(target, w.Finish());
            Log("report_saved path=" + target);
            Emit("report_saved", "path", target);
            return target;
        }

        static byte[] ReadShared(string p)
        {
            using (FileStream f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (MemoryStream m = new MemoryStream())
            {
                f.CopyTo(m);
                return m.ToArray();
            }
        }

        // ---- screenshots

        /// <summary>Puts the preparing screen up with a given step, for the screenshot tour only.</summary>
        public void ShowcasePreparing(double fraction, string text)
        {
            lock (gate)
            {
                PreparingAction = "install";
                ProgressFraction = fraction;
                ProgressText = text;
                State = FlowState.Preparing;
            }
            Emit("state_changed", "state", "preparing");
        }

        /// <summary>Leaves the showcase preparing screen for the card screen again (screenshot tour only).</summary>
        public void ShowcaseBackToCard()
        {
            lock (gate) State = FlowState.Card;
            Emit("state_changed", "state", "card");
        }
    }
}
