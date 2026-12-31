// The screens, headless: the same paths the reference's tests/test_flow.py and the Mac port's TestFlow.swift walk.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace G80Apps.Tests
{
    static class FlowTests
    {
        sealed class Rig
        {
            public Flow Flow;
            public List<string> Ejected = new List<string>();
            public string Card;
        }

        static Rig Make(TestEnv env, string name, string drive, string cardFrom, string source)
        {
            string work = env.Scratch("flow_" + name);
            string drives = FS.Join(work, "drives");
            FS.Mkdirs(drives);
            Rig r = new Rig();
            r.Card = FS.Join(drives, drive);
            TestUtil.CopyTree(cardFrom ?? "", r.Card);
            r.Flow = new Flow(FS.Join(work, "cfg"), delegate { return Drives.ListFake(drives); }, delegate (string m) { r.Ejected.Add(m); },
                              source ?? FS.Join(env.Spec, "vectors", "source"), delegate { return "2026-12-17"; });
            return r;
        }

        static List<string> Ids(List<AppOption> o)
        {
            List<string> l = new List<string>();
            foreach (AppOption x in o) l.Add(x.Id);
            return l;
        }

        static List<string> SortedSel(Flow f) { return Py.Sorted(f.SelectedAppIds); }

        static AppOption Opt(Flow f, string id) { return f.AppOptions.Find(delegate (AppOption o) { return o.Id == id; }); }

        static string T_(string key, params string[] a) { return Texts.T(key, a); }

        /// <summary>What the car's installer does: checks the stash against STATE and puts it back.</summary>
        static void CarDisarms(T t, string card)
        {
            string ins = FS.Join(card, "g80apps", ".installer"), st = FS.Join(ins, "STATE");
            foreach (Pair<string, string> s in Card.ParseStateFile(st).Stash)
            {
                string from = FS.Join(ins, "stash", s.First);
                t.Eq(Hash.Sha256File(from), s.Second, "the car accepts stash/" + s.First);
                FS.WritePlain(FS.Join(card, s.First), FS.ReadBytes(from));
                FS.Remove(from);
            }
            FS.WriteText(st, FS.ReadTextReplacing(st).Replace("state armed", "state disarmed"));
        }

        // feature: card.app_order
        /// <summary>The reference's test_app_order_default_alpha_drag_persist_remove_reset, on the test source's two apps.</summary>
        static void AppOrder(T t, TestEnv env, string mapCard)
        {
            t.Section("flow: card.app_order (default A-Z, drag, saved, kept by Remove Apps, Reset A-Z)");
            Rig r = Make(env, "order", "GENESIS_SD", mapCard, null);
            Flow flow = r.Flow;
            string orderFile = FS.Join(r.Card, "g80apps", ".order.json");
            flow.NextFromWelcome(true, false);
            t.Eq(Ids(flow.AppOptions), new List<string> { "carplay", "q20" }, "no preference: A-Z by name");
            t.False(flow.CustomAppOrder, "no custom order yet");
            t.True(flow.Plan.AppOrder == null, "the plan writes no order");
            t.False(flow.GetCardSummary().CustomOrder, "no Reset A-Z offered");
            flow.SetSelectedApps(new List<string> { "carplay", "q20" });
            t.True(flow.StartInstall(false), "install without dragging");
            t.Ok(flow.State == FlowState.Done, "done", flow.ErrorMessage);
            t.False(FS.Exists(orderFile), "no .order.json without a drag");

            flow.StartOver();
            flow.NextFromWelcome(true, false);
            t.True(flow.MoveApp("q20", 0), "drag q20 to the top");
            t.False(flow.MoveApp("q20", 0), "dropping it where it is moves nothing");
            t.Eq(Ids(flow.AppOptions), new List<string> { "q20", "carplay" }, "the list shows the new order");
            t.True(flow.CustomAppOrder && flow.GetCardSummary().CustomOrder, "custom order, Reset A-Z offered");
            t.Eq(flow.Plan.AppOrder, new List<string> { "q20", "carplay" }, "the plan carries it");
            t.True(flow.StartInstall(false), "install with the order");
            t.Ok(flow.State == FlowState.Done, "done again", flow.ErrorMessage);
            t.Eq(FS.ReadTextReplacing(orderFile), "{\n  \"order\": [\n    \"q20\",\n    \"carplay\"\n  ]\n}\n", ".order.json written and verified");

            flow.StartOver();
            flow.NextFromWelcome(true, false);
            t.True(flow.CustomAppOrder, "re-inspect loads the saved order");
            t.Eq(Ids(flow.AppOptions), new List<string> { "q20", "carplay" }, "and shows it");

            t.True(flow.StartRemove(false), "Remove Apps starts");
            t.Ok(flow.State == FlowState.Done, "removed: done", flow.ErrorMessage);
            t.Eq(FS.ReadTextReplacing(orderFile), "{\n  \"order\": [\n    \"q20\",\n    \"carplay\"\n  ]\n}\n", "Remove Apps keeps .order.json");

            flow.StartOver();
            flow.NextFromWelcome(true, false);
            t.True(flow.CustomAppOrder, "custom order after the removal");
            t.True(flow.ResetAppOrder(), "Reset A-Z changes the list");
            t.False(flow.CustomAppOrder, "Reset A-Z clears the custom order");
            t.Eq(Ids(flow.AppOptions), new List<string> { "carplay", "q20" }, "back to A-Z");
            t.True(flow.Plan.AppOrder == null, "the plan has no order");
            t.True(flow.StartInstall(false), "install after the reset");
            t.Ok(flow.State == FlowState.Done, "done after the reset", flow.ErrorMessage);
            t.False(FS.Exists(orderFile), "Reset A-Z: no .order.json after the next install");
        }

        // feature: card.factory_block
        static void FactoryBlock(T t, TestEnv env, string mapCard)
        {
            t.Section("flow: the factory update on the card is blocked");
            Rig r = Make(env, "block", "GENESIS_SD", mapCard, null);
            Flow flow = r.Flow;
            string xml = FS.Join(r.Card, Factory.Xml);
            string factoryXml = Hash.Sha256File(xml);
            flow.NextFromWelcome(true, false);
            t.True(flow.GetCardSummary().BlockFactory == true, "ticked by default");
            t.Eq(flow.GetCardSummary().BlockFactoryNote, T_("card_block_factory_on"), "and says what it does");
            for (int round = 1; round <= 2; round++)
            {
                t.True(flow.StartInstall(false), "install " + round);
                t.Ok(flow.State == FlowState.Done, "done " + round, flow.ErrorMessage);
                t.Eq(Recognize.ReadXmlVersion(xml), "DH.USA.SOP.10.032", "our own update is offered");
                t.Eq(Factory.State(r.Card), "blocked", "the card's own one is not");
                CarDisarms(t, r.Card);
                t.Eq(Recognize.ReadXmlVersion(xml), "DH.USA.SOP.10.000", "still blocked after the car");
                flow.StartOver();
                flow.NextFromWelcome(true, false);
                t.Eq(flow.CardInfo.CardSwVersion, "DH.USA.SOP.10.031", "the true version is shown");
            }
            flow.SetBlockFactoryUpdate(false);
            t.Eq(flow.GetCardSummary().BlockFactoryNote, T_("card_block_factory_off"), "unticked: a warning");
            t.True(flow.StartInstall(false), "install without the block");
            t.True(flow.DoneMessage.Contains(T_("done_factory_open")), "the done screen warns");
            CarDisarms(t, r.Card);
            t.Eq(Hash.Sha256File(xml), factoryXml, "the card's own manifest is back byte for byte");
            t.False(FS.Exists(FS.Join(r.Card, Factory.Backup)), "no copy left behind");
            Factory.Block(r.Card);
            FS.Remove(FS.Join(r.Card, Factory.Backup));
            bool refused = false;
            try { Factory.Unblock(r.Card); }
            catch (CardException) { refused = true; }
            t.True(refused, "a lost original is refused");
        }

        public static void Run(T t, TestEnv env)
        {
            string mapCard = FS.Join(env.Spec, "vectors", "card", "map_first_arm", "before");

            t.Section("flow: map card, welcome to done");
            Rig r = Make(env, "map", "GENESIS_SD", mapCard, null);
            Flow flow = r.Flow;
            string card = r.Card;
            t.True(flow.State == FlowState.Welcome, "starts on the welcome screen");
            flow.NextFromWelcome(true, false);
            t.Ok(flow.State == FlowState.Card, "the one drive is picked by itself", flow.State + " " + flow.ErrorMessage);
            CardSummary s = flow.GetCardSummary();
            t.Eq(s.Title, T_("card_title_map"), "called a map card");
            t.Eq(s.SwLine, T_("card_sw_line", "sw", "DH.USA.SOP.10.031"), "software version from the card's own XML");
            t.Eq(s.CarLine, T_("card_car_none"), "car not set up yet");
            t.Eq(Ids(flow.AppOptions), new List<string> { "carplay", "q20" }, "CarPlay first");
            t.Eq(SortedSel(flow), new List<string> { "carplay" }, "CarPlay ticked by default");
            t.True(s.CanContinue && s.BlockerText == null, "Continue enabled");
            t.True(s.CanRemove, "Remove Apps offered (a core is in the source)");
            flow.ToggleApp("q20", true);
            t.Eq(flow.Plan.ArmAction, "install", "the plan arms the card (car not set up)");
            t.True(flow.StartInstall(false), "Install starts");
            t.Ok(flow.State == FlowState.Done, "done screen", flow.ErrorMessage);
            t.Eq(flow.DoneMessage, T_("done_update_needed"), "done: the car needs the update");
            t.Eq(r.Ejected, new List<string> { card }, "ejected once, after the checks");
            t.Eq(flow.ApplyReport != null ? flow.ApplyReport.Apps : null, new List<string> { "carplay", "q20" }, "the card holds both apps");
            t.Ok(flow.ApplyReport != null && flow.ApplyReport.VerifiedFiles > 20, "every written file re-read", flow.ApplyReport == null ? "" : "" + flow.ApplyReport.VerifiedFiles);
            t.Eq(Card.State(card).State, "armed", "card armed");
            t.True(FS.IsFile(FS.Join(card, "Documents", "keep", "save.txt")), "Documents/ untouched");
            t.True(FS.ListDir(card).TrueForAll(delegate (string n) { return !n.StartsWith("._"); }), "no ._ files");

            t.Section("flow: the same card again (already armed with this core)");
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            t.True(flow.State == FlowState.Card, "card screen");
            t.Eq(SortedSel(flow), new List<string> { "carplay", "q20" }, "apps on the card are ticked");
            t.Eq(flow.Plan.ArmAction, null, "not armed again");
            flow.ToggleApp("q20", false);
            t.True(flow.StartInstall(false), "Install starts");
            t.True(flow.State == FlowState.Done, "done");
            t.Eq(flow.ApplyReport.ArmAction, null, "not armed again");
            t.Eq(Card.State(card).State, "armed", "the card is still armed from the first run");
            t.Eq(flow.DoneMessage, T_("done_update_needed"), "done: the car will still offer the update");
            t.Eq(Card.State(card).Apps, new List<string> { "carplay" }, "q20 removed, CarPlay kept");

            t.Section("flow: installed versions and the update offer");
            string recPath = FS.Join(card, "g80apps", "carplay", ".package.json");
            Dictionary<string, object> rec = TestUtil.LoadJson(recPath);
            t.Eq(Json.Str(rec, "version"), "1.2.0", "the card records CarPlay 1.2.0");
            // the car ran the update (the card's own root files back, STATE disarmed) and reports an older system;
            // the card holds an older CarPlay
            string inst = FS.Join(card, "g80apps", ".installer");
            foreach (string f in FS.ListDir(FS.Join(inst, "stash"))) FS.WritePlain(FS.Join(card, f), File.ReadAllBytes(FS.Join(inst, "stash", f)));
            string stp = FS.Join(inst, "STATE");
            FS.WriteText(stp, FS.ReadTextReplacing(stp).Replace("state armed", "state disarmed"));
            rec["version"] = "1.1.0";
            FS.WriteText(recPath, Json.DumpsPython(rec));
            string rd = FS.Join(card, "g80probe", "install_20261214_100000_1");
            FS.WriteText(FS.Join(rd, "RESULT_CODE"), "installed\n");
            FS.WriteText(FS.Join(rd, "REPORT.txt"), "this card installs shell 1.0.2, launcher 1.4.0\n");
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            s = flow.GetCardSummary();
            t.Eq(s.Updates, new List<string> {
                T_("card_update_line", "name", T_("card_update_system_name"), "old", "1.4.0", "new", "1.5.0"),
                T_("card_update_line", "name", "CarPlay", "old", "1.1.0", "new", "1.2.0") }, "updates offered: system and CarPlay");
            t.Eq(s.PrimaryText, T_("btn_update_card"), "the main button says Update this card");
            t.True(Opt(flow, "carplay") != null && Opt(flow, "carplay").IsUpdate, "CarPlay's row is an update");
            t.Eq(flow.Plan.ArmAction, "install", "the system update arms the card");
            t.True(flow.StartInstall(false), "Update starts");
            t.Eq(flow.DoneMessage, T_("done_update_needed"), "done: the car needs the update");
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            s = flow.GetCardSummary();
            t.Eq(s.Updates, new List<string>(), "after the update: the card carries the newest, nothing more to offer");
            t.Eq(s.PrimaryText, T_("btn_continue"), "and the button says Continue again");

            t.Section("flow: Remove Apps from my car");
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            t.True(flow.StartRemove(false), "Remove starts");
            t.Ok(flow.State == FlowState.Done, "done", flow.ErrorMessage);
            t.Eq(flow.ApplyReport.ArmAction, "restore", "armed for restore");
            t.Eq(flow.ApplyReport.Apps, new List<string> { "carplay" }, "apps kept on the card");
            t.True(FS.ReadTextReplacing(FS.Join(card, "g80apps", ".installer", "STATE")).Contains("action restore"), "STATE says restore");
            t.Eq(Recognize.InstalledVersion(FS.Join(card, "g80apps", "carplay")), "1.2.0", "Remove keeps the recorded version");

            t.Section("flow: backup and report");
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            flow.OpenBackup();
            t.True(flow.State == FlowState.Backup, "backup screen");
            t.False(flow.StartBackup(FS.Join(card, "inside", "deeper"), false), "a folder inside the card is refused");
            t.Eq(flow.BackupError, T_("backup_err_inside_card"), "with the plain reason");
            string bdir = FS.Join(env.Scratch("backup_out"), "G80 card backup");
            t.True(flow.StartBackup(bdir, false), "backup starts");
            t.Ok(flow.BackupDone && flow.BackupCount > 20, "backup done", flow.BackupCount + " files, " + flow.BackupError);
            t.Eq(CoreTests.Manifest(bdir), CoreTests.Manifest(card), "the backup is the card");
            string rep = FS.Join(env.Scratch("report"), "r.zip");
            try
            {
                flow.SaveReport(rep);
                ZipReader rz = new ZipReader(rep);
                t.True(rz.Entry("installer_log/installer.log") != null, "report has the installer log");
                t.True(rz.Entry("g80probe/install_20261214_100000_1/REPORT.txt") != null, "and the car's report folder");
            }
            catch (Exception e)
            {
                t.Ok(false, "report saved", e.Message);
            }
            flow.Back();

            t.Section("flow: blank USB stick and blank SD card");
            r = Make(env, "usb", "USB_STICK", null, null);
            flow = r.Flow;
            card = r.Card;
            flow.NextFromWelcome(true, false);
            s = flow.GetCardSummary();
            t.Eq(s.Title, T_("card_title_blank"), "called a USB stick or blank card");
            t.True(s.Notes.Contains(T_("card_usb_note")), "the USB warning is shown");
            AppOption cp = Opt(flow, "carplay");
            t.True(cp != null && cp.Allowed && cp.Reason == null, "CarPlay allowed on USB with a warning");
            t.True(flow.SelectedAppIds.Count == 0, "nothing ticked by default on USB");
            t.Eq(s.BlockerText, T_("card_select_one"), "asks to tick an app");
            flow.ToggleApp("carplay", true);
            t.True(flow.SelectedAppIds.Contains("carplay"), "CarPlay can be ticked");
            t.Eq(flow.Plan.Blockers.Count, 0, "no blocker when CarPlay is ticked on USB");
            t.True(flow.Plan.Warnings.Contains(T_("card_usb_note")), "USB warning recorded in plan");
            flow.ToggleApp("q20", true);
            t.True(flow.StartInstall(false), "Install starts");
            t.Ok(flow.State == FlowState.Done, "done", flow.ErrorMessage);
            t.True(FS.IsFile(FS.Join(card, ".lge.upgrade.xml")) && FS.IsFile(FS.Join(card, Card.DefaultVerName)), "root files from the templates");

            string sdCard = env.Scratch("blank_sd_card");
            Flow sdFlow = new Flow(env.Scratch("blank_sd_cfg"), delegate
            {
                Drive d = new Drive();
                d.Mount = sdCard;
                d.Label = "BLANK_SD";
                d.Fs = "FAT32";
                d.SizeBytes = 32000000000L;
                d.FreeBytes = 30000000000L;
                d.Device = "E:\\";
                d.KindHint = "sd";
                return new List<Drive> { d };
            }, delegate (string m) { }, FS.Join(env.Spec, "vectors", "source"), delegate { return "2026-12-17"; });
            sdFlow.NextFromWelcome(true, false);
            CardSummary sdSummary = sdFlow.GetCardSummary();
            t.Eq(sdSummary.Title, T_("card_title_blank_sd"), "blank SD card uses SD title");
            t.True(sdSummary.Notes.Contains(T_("card_sd_note")), "SD warning is shown");
            t.True(sdFlow.SelectedAppIds.Contains("carplay"), "CarPlay ticked by default on SD card");
            t.True(sdSummary.CanContinue && sdFlow.Plan.Blockers.Count == 0, "Continue enabled on blank SD card");
            t.True(sdFlow.Plan.Warnings.Contains(T_("card_sd_note")), "SD warning recorded in plan");
            t.True(sdFlow.StartInstall(false), "Install on blank SD card starts");
            t.Ok(sdFlow.State == FlowState.Done, "blank SD card install done", sdFlow.ErrorMessage);
            sdFlow.StartOver();
            sdFlow.NextFromWelcome(true, false);
            t.Eq(sdFlow.GetCardSummary().Title, T_("card_title_apps_sd"), "apps SD card uses SD title");
            t.True(sdFlow.GetCardSummary().Notes.Contains(T_("card_sd_note")), "apps SD card keeps SD warning");

            t.Section("flow: an empty source (the owner's published source before any release is listed)");
            EmptySource(t, env, mapCard);

            t.Section("flow: refusals and errors");
            string magic = env.Scratch("magic_src");
            TestUtil.CopyTree(mapCard, magic);
            FS.WriteText(FS.Join(magic, "AppUpgrade.oem"), "oem");
            r = Make(env, "magic", "MAGIC", magic, null);
            flow = r.Flow;
            flow.NextFromWelcome(true, false);
            t.True(flow.State == FlowState.Error, "a magic card goes to the error screen");
            t.Eq(flow.ErrorTitle, T_("refusal_magic_title"), "with the magic-card words");
            flow.Back();
            t.True(flow.State == FlowState.Insert, "Try again goes back to the card picker");

            string broken = env.Scratch("broken_source");
            TestUtil.CopyTree(FS.Join(env.Spec, "vectors", "source"), broken);
            FS.WriteText(FS.Join(broken, "q20-1.1.0.g80pkg"), "not a zip");
            r = Make(env, "dlfail", "USB_STICK", null, broken);
            flow = r.Flow;
            flow.NextFromWelcome(true, false);
            flow.ToggleApp("q20", true);
            flow.StartInstall(false);
            t.True(flow.State == FlowState.Error, "a bad download stops before the card is touched");
            t.Eq(flow.ErrorMessage, T_("err_download", "name", "Twenty Questions"), "in plain words");
            t.False(FS.Exists(FS.Join(r.Card, "g80apps")), "the stick is unchanged");
            t.Eq(r.Ejected.Count, 0, "not ejected");

            // The system refusing a write (a locked card says "The media is write protected") reaches the
            // person as err_write, which names the lock switch, not as "something unexpected". Stand-in: a file
            // where the card's Documents folder goes, so creating the folder fails inside the system call.
            string blockedSrc = env.Scratch("blocked_src");
            TestUtil.CopyTree(mapCard, blockedSrc);
            FS.Remove(FS.Join(blockedSrc, "Documents"));
            FS.WriteText(FS.Join(blockedSrc, "Documents"), "not a folder");
            r = Make(env, "blocked", "GENESIS_SD", blockedSrc, null);
            flow = r.Flow;
            flow.NextFromWelcome(true, false);
            flow.StartInstall(false);
            t.True(flow.State == FlowState.Error, "a write the system refuses goes to the error screen");
            t.Eq(flow.ErrorMessage, T_("err_write"), "with the lock-switch words (err_write)");
            t.True(T_("err_write").Contains("lock switch"), "err_write names the lock switch");
            t.Eq(r.Ejected.Count, 0, "not ejected");

            // feature: flow.fail_safe
            // While the person reads the card screen another card goes into the slot (here: a magic card):
            // nothing is written to it, and Try again goes back to picking the card.
            r = Make(env, "swap", "GENESIS_SD", mapCard, null);
            flow = r.Flow;
            flow.NextFromWelcome(true, false);
            FS.WriteText(FS.Join(r.Card, "AppUpgrade.oem"), "oem");
            t.True(flow.StartInstall(false), "Install starts on the swapped card");
            t.True(flow.State == FlowState.Error, "the swap is noticed before the first write");
            t.Eq(flow.ErrorMessage, T_("err_drive"), "asks to put the card in again (err_drive)");
            t.False(FS.Exists(FS.Join(r.Card, "g80apps")), "nothing written to the other card");
            t.Eq(r.Ejected.Count, 0, "not ejected");
            flow.Back();
            t.True(flow.State == FlowState.Insert, "Try again: pick the card again");

            // Something nobody planned for fails in the background: the error screen, not a stuck Preparing.
            r = Make(env, "boom", "GENESIS_SD", mapCard, null);
            Rig boom = r;
            r.Flow = new Flow(FS.Join(env.Scratch("boom_cfg"), "cfg"), delegate { return Drives.ListFake(FS.DirName(boom.Card)); },
                              delegate (string m) { throw new NullReferenceException("a bug nobody saw coming"); },
                              FS.Join(env.Spec, "vectors", "source"), delegate { return "2026-12-17"; });
            flow = r.Flow;
            flow.NextFromWelcome(true, false);
            t.True(flow.StartInstall(true), "Install starts (background)");
            t.True(flow.WaitIdle(60000), "the worker ends");
            t.True(flow.State == FlowState.Done && flow.EjectWarning == T_("done_eject_warning"), "any eject failure is only the eject warning");
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            flow.OnEvent = delegate (FlowEvent e) { if (e.Kind == "progress") throw new InvalidOperationException("the window choked on an event"); };
            t.True(flow.StartInstall(true), "Install starts again (background), the window failing on every progress event");
            t.True(flow.WaitIdle(60000), "the worker ends");
            t.Ok(flow.State == FlowState.Done, "the card is still written: a window problem never stops a write", flow.State + " " + flow.ErrorMessage);
            flow.OnEvent = null;
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            flow.BeforeWriteForTests = delegate { throw new InvalidOperationException("a bug nobody saw coming"); };
            t.True(flow.StartInstall(true), "Install starts again (background), a bug just before the write");
            t.True(flow.WaitIdle(60000), "the worker ends");
            t.True(flow.State == FlowState.Error, "an unexpected failure ends on the error screen, not stuck on Preparing");
            t.Eq(flow.ErrorMessage, T_("err_generic"), "in plain words (err_generic)");
            t.False(flow.IsBusy(), "the window can close again");
            flow.BeforeWriteForTests = null;

            t.Section("flow: background workers (the window's way)");
            r = Make(env, "bg", "GENESIS_SD", mapCard, null);
            flow = r.Flow;
            List<string> events = new List<string>();
            flow.OnEvent = delegate (FlowEvent e) { lock (events) events.Add(e.Kind); };
            flow.NextFromWelcome(true, true);
            t.True(flow.WaitIdle(30000), "the drive poll finishes");
            t.True(flow.State == FlowState.Card, "and loads the card");
            t.True(flow.StartInstall(true), "Install starts in the background");
            t.True(flow.IsBusy() || flow.State == FlowState.Done, "busy while it writes (the window will not close)");
            t.True(flow.WaitIdle(60000), "the worker finishes");
            t.Ok(flow.State == FlowState.Done, "done", flow.ErrorMessage);
            lock (events) t.True(events.Contains("progress") && events.Contains("state_changed"), "progress and state events reach the window");

            FactoryBlock(t, env, mapCard);
            AppOrder(t, env, mapCard);

            t.Section("flow: eject after install checkbox");
            r = Make(env, "noeject", "GENESIS_SD", mapCard, null);
            flow = r.Flow;
            t.True(flow.EjectAfterInstall, "eject after install is checked by default");
            flow.NextFromWelcome(true, false);
            flow.SetEjectAfterInstall(false);
            t.False(flow.EjectAfterInstall, "can be unchecked");
            bool sawEjectStep = false;
            flow.OnEvent = delegate (FlowEvent ev)
            {
                object txt;
                if (ev.Kind == "progress" && ev.Data.TryGetValue("text", out txt) && (txt as string) == T_("prep_step_eject"))
                    sawEjectStep = true;
            };
            t.True(flow.StartInstall(false), "Install starts without eject");
            t.True(flow.State == FlowState.Done, "done without eject");
            t.Eq(r.Ejected.Count, 0, "not ejected when unchecked");
            t.Eq(flow.EjectWarning, null, "no eject warning when skipped");
            t.False(sawEjectStep, "no eject progress step when skipped");
            flow.StartOver();
            t.False(flow.EjectAfterInstall, "stays unchecked across Start over");
            flow.NextFromWelcome(true, false);
            t.True(flow.StartRemove(false), "Remove starts without eject");
            t.True(flow.State == FlowState.Done, "remove done without eject");
            t.Eq(r.Ejected.Count, 0, "remove does not eject when unchecked");
            flow.SetEjectAfterInstall(true);
            flow.StartOver();
            flow.NextFromWelcome(true, false);
            t.True(flow.StartInstall(false), "Install starts with eject re-enabled");
            t.Eq(r.Ejected, new List<string> { r.Card }, "ejected once when checked again");

            t.Section("flow: sources (TOFU)");
            string cfgOnly = env.Scratch("flow_sources");
            Flow sf = new Flow(cfgOnly, delegate { return new List<Drive>(); }, delegate (string m) { }, null, delegate { return "2026-12-17"; });
            sf.OpenSources();
            t.Eq(sf.SourcesList.Count, 1, "only the default source");
            t.Eq(sf.SourcesList[0].Url, "https://VladislavEkimtcov.github.io/g80-source/", "the owner's source, spelled as on GitHub");
            sf.PreviewSource(FS.Join(env.Spec, "vectors", "source"), null, false);
            t.Eq(sf.PendingSource != null ? sf.PendingSource.Name : null, "G80 Test Source", "the source's name shown");
            t.Eq(sf.PendingSource != null ? sf.PendingSource.KeyId.Length : 0, 16, "with its key id");
            t.False(sf.ConfirmAddSource(false), "not added without the trust tick");
            t.Eq(sf.SourceError, T_("sources_need_trust"), "asks for the tick");
            t.True(sf.ConfirmAddSource(true), "added with it");
            t.Eq(sf.SourcesList.Count, 2, "listed");
            string saved = FS.ReadTextReplacing(FS.Join(cfgOnly, "sources.json"));
            t.Ok(saved.StartsWith("[\n  {\n    \"key_id\": \"") && saved.EndsWith("}\n]\n"), "sources.json in the reference's format", saved);
            Source added = sf.SourcesList[1];
            string line = Py.SplitLines(added.PubkeyText)[1];
            foreach (string eol in new string[] { "\n", "\r\n" })
                t.Eq(Sources.Add(added.Url, "untrusted comment: x" + eol + line + eol, null, cfgOnly).Url, added.Url, "the same key in other words is no key change");
            string listedKey = Json.Str(TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "vectors", "source", "community.json")), "sources")[0], "pubkey");
            t.Throws("another key is refused", "refusing key change", delegate { Sources.Add(added.Url, "untrusted comment: x\n" + listedKey + "\n", null, cfgOnly); });
            t.True(sf.RemoveConfiguredSource(added.Url), "removed");
            t.Eq(sf.SourcesList.Count, 1, "gone");
            sf.PreviewSource("https://", null, false);
            t.Ok(sf.SourceError != null, "a bad address says so in plain words", sf.SourceError);

            t.Section("flow: third-party sources");
            string vec = FS.Join(env.Spec, "vectors", "source");
            Flow lf = new Flow(env.Scratch("flow_listed"), delegate { return new List<Drive>(); }, delegate (string m) { }, vec, delegate { return "2026-12-17"; });
            lf.OpenSources(false);
            t.True(lf.ListedSources != null && lf.ListedSources.Count == 1 && lf.ListedSources[0].Name == "Sam's G80 Apps", "the list is shown");
            t.True(!lf.IsSourceOn(lf.ListedSources[0].Url) && lf.SourcesList.Count == 1, "and nothing on it is on");
            sf.OpenSources(false);
            t.True(sf.ListedSources == null && !sf.ListedLoading && sf.State == FlowState.Sources, "no list: only a line on the screen");

            string two = env.Scratch("flow_two"), one = env.Scratch("two_first"), other = env.Scratch("two_second"), drives = env.Scratch("two_drives");
            TestUtil.CopyTree(vec, one);
            TestUtil.CopyTree(vec, other);
            FS.Mkdirs(FS.Join(drives, "USB_STICK"));
            Sources.Add(one, null, "First", two);
            Sources.Add(other, null, "Second", two);
            Flow tf = new Flow(two, delegate { return Drives.ListFake(drives); }, delegate (string m) { }, null, delegate { return "2026-12-17"; });
            tf.NextFromWelcome(true, false);
            t.True(tf.AppOptions.Count == 2 && tf.AppOptions.TrueForAll(delegate (AppOption o) { return o.SourceName == "First"; }),
                   "the same apps in two added sources: the first one's");
            Directory.Delete(other, true);
            tf.SelectDrive(tf.Drives[0], false);
            t.Eq(tf.AppOptions.Count, 2, "an added source that is gone stops nothing");
            t.True(tf.GetCardSummary().Notes.Contains(Texts.T("card_source_failed", "name", "Second")), "and is named on the card screen");
            Directory.Delete(one, true);
            tf.SelectDrive(tf.Drives[0], false);
            t.True(tf.State == FlowState.Error, "no source left at all: the error screen");
        }

        static void EmptySource(T t, TestEnv env, string mapCard)
        {
            if (env.Platform == null)
            {
                t.Skip("no g80-platform for the TEST key");
                return;
            }
            string emptySrc = env.Scratch("empty_source");
            FS.WriteText(FS.Join(emptySrc, "index.json"), "{\"format\": 1, \"name\": \"Empty\", \"updated\": \"2026-12-14T06:46:00Z\", \"packages\": []}\n");
            // signed with the platform's TEST key by the reference (this port verifies, it never signs)
            string script = FS.Join(env.Tmp, "sign_empty.py");
            FS.WriteText(script,
                "import sys; sys.path.insert(0, sys.argv[1] + '/g80card'); import g80card\n" +
                "seed = bytes.fromhex([l.strip() for l in open(sys.argv[1] + '/tests/vectors/index/test.seed.hex') if l.strip() and not l.startswith('#')][0])\n" +
                "open(sys.argv[2] + '/key.pub', 'w').write(g80card.pubkey_text(seed))\n" +
                "open(sys.argv[2] + '/index.json.minisig', 'w').write(g80card.sign_minisig(seed, open(sys.argv[2] + '/index.json', 'rb').read()))\n");
            string output = "";
            int rc = -1;
            foreach (string py in new string[] { "python3", "python" })
            {
                rc = TestUtil.Run(py, "\"" + script + "\" \"" + env.Platform + "\" \"" + emptySrc + "\"", out output);
                if (rc == 0) break;
            }
            if (rc != 0)
            {
                t.Skip("signing the empty source needs Python (developer machines and CI): " + output.Trim());
                return;
            }
            Rig r = Make(env, "empty", "GENESIS_SD", mapCard, null);
            r.Flow.NextFromWelcome(true, false);
            r.Flow.StartInstall(false);
            string card = r.Card;
            Flow named = new Flow(env.Scratch("empty_cfg"), delegate
            {
                Drive d = new Drive();
                d.Mount = card;
                d.Label = "GENESIS_SD";
                d.Fs = "FAT32";
                d.Device = "x";
                d.KindHint = "sd";
                return new List<Drive> { d };
            }, delegate (string m) { }, emptySrc, delegate { return "2026-12-17"; });
            named.NextFromWelcome(true, false);
            CardSummary es = named.GetCardSummary();
            t.True(named.State == FlowState.Card, "the card screen");
            t.Eq(es.OnCardLine, Texts.T("card_on_card_apps", "apps", "CarPlay"), "apps on the card by their own names, not ids");
            t.Eq(es.BlockerText, Texts.T("card_no_apps_available"), "says no apps came from the sources");
            t.False(es.CanContinue, "Continue off");
        }
    }
}
