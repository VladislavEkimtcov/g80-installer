// Install / restore planning (SPLIT_PLAN section 6): g80installer/plan.py (mac: Plan.swift).
using System;
using System.Collections.Generic;

namespace G80Apps
{
    public sealed class Plan
    {
        public string Action;
        public List<Dictionary<string, object>> Packages = new List<Dictionary<string, object>>();
        public Dictionary<string, object> Core;
        public string ArmAction;
        public List<string> Warnings = new List<string>();
        public List<string> Blockers = new List<string>();
        public List<string> SummaryLines = new List<string>();
        public bool KeepExistingApps;
        public long RequiredBytes;
        /// <summary>block the card's own factory update afterwards; null: leave it as it was (Factory.cs)</summary>
        public bool? BlockFactory;
        /// <summary>the launcher tile order to write to g80apps/.order.json; null: none (card.app_order)</summary>
        public List<string> AppOrder;
    }

    // feature: plan.version_gate, plan.space
    public static class Planner
    {
        public static string NonMapMediaWarning(string driveKindHint)
        {
            if (driveKindHint == "sd") return Texts.T("card_sd_note");
            if (driveKindHint == "usb") return Texts.T("card_usb_note");
            return Texts.T("card_other_media_note");
        }

        public static long EntryWriteBytes(Dictionary<string, object> e)
        {
            long? kb = Json.IntValue(Json.Get(e, "size_kb"));
            if (kb != null) return kb.Value * 1024;
            long? size = Json.IntValue(Json.Get(e, "size"));
            return size ?? 0;
        }

        public static string CarSoftwareWarning(string sw, Dictionary<string, object> pkg)
        {
            List<string> cars = Json.StringList(Json.Get(pkg, "cars")) ?? new List<string>();
            if (cars.Count == 0 || cars.Contains(sw)) return null;
            string label = Json.Str(pkg, "name") ?? Json.Str(pkg, "id") ?? "This package";
            return "Your car's software is " + sw + "; " + label + " was tested on " + string.Join(", ", cars) + ". It will most likely work. The car checks every file before it changes anything.";
        }

        public static List<string> Media(Dictionary<string, object> pkg)
        {
            List<string> m = Json.StringList(Json.Get(pkg, "media"));
            return m == null || m.Count == 0 ? new List<string>(Package.AllowedMedia) : m;
        }

        public static string RequiresCore(Dictionary<string, object> pkg)
        {
            return Json.Str(Json.Obj(pkg, "requires"), "core");
        }

        static void Add(List<string> l, string s)
        {
            if (!l.Contains(s)) l.Add(s);
        }

        public static Plan Make(CardInfo info, List<Dictionary<string, object>> selected, Dictionary<string, object> core, string action)
        {
            return Make(info, selected, core, action, null, null);
        }

        public static Plan Make(CardInfo info, List<Dictionary<string, object>> selected, Dictionary<string, object> core, string action, string driveKindHint)
        {
            return Make(info, selected, core, action, driveKindHint, null);
        }

        // feature: card.app_order
        public static Plan Make(CardInfo info, List<Dictionary<string, object>> selected, Dictionary<string, object> core, string action, string driveKindHint, List<string> appOrder)
        {
            Plan p = new Plan();
            p.Action = action;
            p.Core = core;
            p.AppOrder = appOrder != null && appOrder.Count > 0 ? new List<string>(appOrder) : null;
            if (info.Kind == "magic") Add(p.Blockers, "This is a magic card (AppUpgrade.oem / g80mod/oem_stock). Refused: one card, one job.");
            foreach (string pr in info.Problems)
                if (pr.Contains("root AppUpgrade is our installer without an armed STATE") || pr.Contains("multiple .ver files")) Add(p.Blockers, pr);
            p.KeepExistingApps = action == "restore";
            List<Dictionary<string, object>> toWrite = new List<Dictionary<string, object>>();
            if (action == "restore")
            {
                if (core == null) Add(p.Blockers, "Removing Apps from your car requires a core package (g80.core).");
                p.ArmAction = "restore";
                if (info.CardState == "disarming") Add(p.Warnings, "Card was half-disarmed (power cut during car disarm) and will be re-armed for restore.");
                if (info.Apps.Count > 0)
                    p.SummaryLines.Add("Arm card to restore factory SiriusXM Data (keeping existing apps: " + string.Join(", ", info.Apps) + ").");
                else
                    p.SummaryLines.Add("Arm card to restore factory SiriusXM Data.");
            }
            else
            {
                toWrite = selected;
                string carLauncher = info.CarReport != null ? info.CarReport.LauncherVersion : null;
                string carShell = info.CarReport != null ? info.CarReport.ShellVersion : null;
                string carStatus = info.CarReport != null ? info.CarReport.Status : "unknown";
                bool needsCore = false;
                if (info.CardState == "disarming")
                {
                    needsCore = true;
                    Add(p.Warnings, "Card was half-disarmed (power cut during car disarm) and will be re-armed.");
                }
                else if (carStatus == "unknown" || carStatus == "not_installed" || carStatus == "restored" || carLauncher == null)
                {
                    needsCore = true;
                }
                else if (core != null)
                {
                    Semver cv = Semver.Try(Json.Str(core, "version")), cl = Semver.Try(carLauncher);
                    if (cv != null && cl != null)
                    {
                        if (Semver.Less(cl, cv))
                        {
                            needsCore = true;
                        }
                        else
                        {
                            string cs = Json.Str(core, "shell");
                            Semver csv = string.IsNullOrEmpty(cs) ? null : Semver.Try(cs), carS = Semver.Try(carShell);
                            if (csv != null && carS != null && Semver.Less(carS, csv)) needsCore = true;
                        }
                    }
                }
                string effectiveCore;
                if (core == null)
                {
                    if (info.CardState == "disarming") Add(p.Blockers, "Card is half-disarmed and needs a re-arm, which requires a core package.");
                    else if (needsCore) Add(p.Warnings, "Car launcher state is unknown or not installed and no core package was supplied; only apps will be written.");
                    p.ArmAction = null;
                    effectiveCore = carLauncher;
                }
                else
                {
                    string coreVer = (string)core["version"];
                    string coreShell = Json.Str(core, "shell");
                    bool alreadyArmed = info.CardState == "armed" && info.Action == "install" && info.ArmedLauncherVersion == coreVer &&
                                        (string.IsNullOrEmpty(coreShell) || info.ArmedShellVersion == coreShell);
                    p.ArmAction = needsCore && !alreadyArmed ? "install" : null;
                    Semver cl = Semver.Try(carLauncher), cv = Semver.Try(coreVer);
                    if (needsCore) effectiveCore = coreVer;
                    else if (cl != null && cv != null && cl.CompareTo(cv) >= 0) effectiveCore = carLauncher;
                    else effectiveCore = coreVer;
                }
                HashSet<string> seen = new HashSet<string>();
                foreach (Dictionary<string, object> pkg in selected)
                {
                    string pid = Json.Str(pkg, "id") ?? "";
                    if (seen.Contains(pid))
                    {
                        Add(p.Blockers, "Duplicate package selected: " + pid);
                        continue;
                    }
                    seen.Add(pid);
                    List<string> media = Media(pkg);
                    if (!media.Contains(info.Medium))
                    {
                        if (media.Contains("sd") && info.Medium == "usb") Add(p.Warnings, NonMapMediaWarning(driveKindHint));
                        else Add(p.Blockers, "Package " + pid + " is not supported on medium '" + info.Medium + "'.");
                    }
                    string rc = RequiresCore(pkg);
                    if (rc != null && rc.StartsWith(">="))
                    {
                        string minCore = rc.Substring(2);
                        if (effectiveCore == null)
                        {
                            Add(p.Blockers, "Package " + pid + " requires core " + rc + ", but no core version is available.");
                        }
                        else
                        {
                            Semver e = Semver.Try(effectiveCore), m = Semver.Try(minCore);
                            if (e != null && m != null && Semver.Less(e, m))
                                Add(p.Blockers, "Package " + pid + " requires core " + rc + ", but the car will have " + effectiveCore + ".");
                        }
                    }
                    if (info.CardSwVersion != null)
                    {
                        string w = CarSoftwareWarning(info.CardSwVersion, pkg);
                        if (w != null) Add(p.Warnings, w);
                    }
                }
                if (p.ArmAction != null && core != null && info.CardSwVersion != null)
                {
                    string w = CarSoftwareWarning(info.CardSwVersion, core);
                    if (w != null) Add(p.Warnings, w);
                }
                List<string> removed = info.Apps.FindAll(delegate (string a) { return !seen.Contains(a); });
                List<string> ids = new List<string>();
                foreach (Dictionary<string, object> s in selected) ids.Add(Py.Str(Json.Get(s, "id")));
                string desc = selected.Count == 0 ? "(none)" : string.Join(", ", ids);
                p.SummaryLines.Add("Apps on card (" + info.Medium + "): " + desc + ". g80apps/ is replaced as a whole (only selected apps are kept; Documents/ is untouched).");
                if (removed.Count > 0) p.SummaryLines.Add("Existing unselected apps that will be removed: " + string.Join(", ", removed) + ".");
                if (p.ArmAction == "install" && core != null)
                    p.SummaryLines.Add("Card will be armed (install) with g80.core " + core["version"] + " — press Settings > Update in the car.");
                else if (info.CardState == "armed" && info.Action == "install")
                    p.SummaryLines.Add("Card is already armed with this core — existing installer payload is kept.");
                else
                    p.SummaryLines.Add("Core is already up to date on the car — card will not be armed (apps ready immediately).");
            }
            long total = 0;
            foreach (Dictionary<string, object> e in toWrite) total += EntryWriteBytes(e);
            if (p.ArmAction != null && core != null) total += EntryWriteBytes(core);
            long maxFree = 0;
            foreach (Dictionary<string, object> e in toWrite) maxFree = Math.Max(maxFree, Json.IntValue(Json.Get(e, "min_free_mb")) ?? 0);
            if (p.ArmAction != null && core != null) maxFree = Math.Max(maxFree, Json.IntValue(Json.Get(core, "min_free_mb")) ?? 0);
            long required = total + maxFree * 1024 * 1024;
            if (info.FreeBytes < required)
                Add(p.Blockers, "Not enough free space on card: need " + Py.Format1(required / 1048576.0) + " MB (packages + " + maxFree + " MB required free), only " + Py.Format1(info.FreeBytes / 1048576.0) + " MB free.");
            p.Packages = toWrite;
            p.RequiredBytes = required;
            return p;
        }
    }
}
