// Texts, shared cases, index, packages and the byte-exact card vectors (mac: Tests/TestCore.swift).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using G80Apps.Crypto;

namespace G80Apps.Tests
{
    static class CoreTests
    {
        /// <summary>'d path' and 'f path sha256' lines, sorted: tools/parity.py's _manifest without the executable
        /// column (FAT and Windows keep no executable bit; the car's mount decides).</summary>
        public static string Manifest(string root)
        {
            List<string> lines = new List<string>();
            string top = root.TrimEnd(FS.Sep, '/');
            FS.Walk(top, delegate (string dir, List<string> dirs, List<string> files)
            {
                if (!string.Equals(dir, top, StringComparison.Ordinal)) lines.Add("d " + FS.Rel(top, dir));
                foreach (string f in files)
                {
                    string p = FS.Join(dir, f);
                    lines.Add("f " + FS.Rel(top, p) + " " + Hash.Sha256File(p));
                }
                return dirs;
            });
            lines.Sort(Py.CodePointCompare);
            return string.Join("\n", lines) + "\n";
        }

        /// <summary>after.txt / before.txt without the executable column.</summary>
        public static string WithoutExecBit(string manifest)
        {
            List<string> o = new List<string>();
            foreach (string l in manifest.Replace("\r\n", "\n").Split('\n'))
            {
                if (l.Length == 0) continue;
                if (l.StartsWith("f ") && (l.EndsWith(" x") || l.EndsWith(" -"))) o.Add(l.Substring(0, l.Length - 2));
                else o.Add(l);
            }
            o.Sort(Py.CodePointCompare);
            return string.Join("\n", o) + "\n";
        }

        static string Diff(string got, string want)
        {
            HashSet<string> g = new HashSet<string>(got.Split('\n')), w = new HashSet<string>(want.Split('\n'));
            List<string> d = new List<string>();
            foreach (string x in g) if (!w.Contains(x)) d.Add("+ " + x);
            foreach (string x in w) if (!g.Contains(x)) d.Add("- " + x);
            d.Sort(StringComparer.Ordinal);
            if (d.Count > 8) d = d.GetRange(0, 8);
            return string.Join("\n      ", d);
        }

        public static void Run(T t, TestEnv env)
        {
            t.Section("texts (spec/texts.json, exported from texts.py)");
            Dictionary<string, object> texts = TestUtil.LoadJson(FS.Join(env.Spec, "texts.json"));
            t.Ok(texts.Count > 100, "spec/texts.json has every string (" + texts.Count + ")", "");
            t.Eq(Texts.Table.Count, texts.Count, "the app's table is that file");
            bool same = true;
            foreach (KeyValuePair<string, object> kv in texts) if (Texts.T(kv.Key) != (string)kv.Value) same = false;
            t.True(same, "every string word for word");
            t.Eq(Texts.T("insert_drive_btn", "label", "G", "kind", "SD card", "size", "1.0 GB"), "G (SD card, 1.0 GB)", "placeholders fill in");
            t.Eq(Texts.T("card_sw_warning", "sw", "A", "tested", "B"),
                 "Your car's software is A; this was tested on B. It will most likely work. The car checks every file before it changes anything.",
                 "a long text fills in");
            string embedded = Resources.Text("texts.json");
            if (embedded != null)
                t.Eq(embedded.Replace("\r\n", "\n"), FS.ReadTextReplacing(FS.Join(env.Spec, "texts.json")).Replace("\r\n", "\n"), "the exe carries spec/texts.json as built");
            else
                t.Skip("texts.json is not built into this test runner");

            t.Section("spec/cases");
            string[][] lists = {
                new[] { "format_bytes.json", "cases" }, new[] { "semver.json", "valid" }, new[] { "semver.json", "compare" },
                new[] { "update.json", "version_from_location" }, new[] { "update.json", "is_newer" },
                new[] { "update_offer.json", "cases" }, new[] { "source_key.json", "cases" },
                new[] { "package_owners.json", "cases" }, new[] { "card_kind.json", "cases" },
                new[] { "factory_block.json", "cases" }, new[] { "app_order.json", "cases" },
            };
            foreach (string[] fk in lists)
            {
                int n = TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "cases", fk[0])), fk[1]).Count;
                t.Ok(n > 0, "spec/cases/" + fk[0] + " has " + fk[1] + " cases (" + n + ")", "");
            }
            foreach (Dictionary<string, object> c in TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "cases", "format_bytes.json")), "cases"))
            {
                long n = Json.IntValue(c["in"]).Value;
                t.Eq(FlowText.FormatBytes(n), (string)c["expect"], "format_bytes(" + n + ")");
            }
            Dictionary<string, object> sem = TestUtil.LoadJson(FS.Join(env.Spec, "cases", "semver.json"));
            foreach (Dictionary<string, object> c in TestUtil.Cases(sem, "valid"))
                t.Eq(Semver.IsValid(c["in"]), (bool)c["valid"], "is_valid_semver('" + Py.Str(c["in"]) + "')");
            foreach (Dictionary<string, object> c in TestUtil.Cases(sem, "compare"))
            {
                int cmp = Semver.Parse((string)c["a"]).CompareTo(Semver.Parse((string)c["b"]));
                t.Eq(Math.Sign(cmp), Json.IntValue(c["expect"]).Value, "compare " + c["a"] + " " + c["b"]);
            }
            Dictionary<string, object> upd = TestUtil.LoadJson(FS.Join(env.Spec, "cases", "update.json"));
            foreach (Dictionary<string, object> c in TestUtil.Cases(upd, "version_from_location"))
                t.Eq(Updater.VersionFromLocation(Json.Str(c, "in")), Json.Str(c, "expect"), "update: " + c["name"]);
            foreach (Dictionary<string, object> c in TestUtil.Cases(upd, "is_newer"))
                t.Eq(Updater.IsNewer((string)c["remote"], (string)c["local"]), (bool)c["expect"], "update: " + c["name"]);

            // the update offer, from the reference's update_lines
            foreach (Dictionary<string, object> c in TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "cases", "update_offer.json")), "cases"))
            {
                CardInfo info = new CardInfo();
                info.Mount = "/card";
                info.Kind = "map_card";
                info.Medium = "sd";
                info.CardState = (string)c["card_state"];
                info.Action = (string)c["action"];
                info.ArmedLauncherVersion = Json.Str(c, "armed_launcher");
                if (Json.Str(c, "car_status") != null)
                {
                    info.CarReport = new CarReport();
                    info.CarReport.Folder = "g80probe/x";
                    info.CarReport.Status = Json.Str(c, "car_status");
                    info.CarReport.LauncherVersion = Json.Str(c, "car_launcher");
                }
                List<AppOption> opts = new List<AppOption>();
                List<string> ids = new List<string>();
                foreach (Dictionary<string, object> a in TestUtil.Cases(c, "apps"))
                {
                    string id = (string)a["id"];
                    ids.Add(id);
                    if (Json.Str(a, "installed") != null) info.AppVersions[id] = Json.Str(a, "installed");
                    AppOption o = new AppOption();
                    o.Id = id;
                    o.Name = (string)a["name"];
                    o.Version = (string)a["offered"];
                    o.Allowed = (bool)a["allowed"];
                    o.InstalledVersion = Json.Str(a, "installed");
                    opts.Add(o);
                }
                info.Apps = Py.Sorted(ids);
                Dictionary<string, object> core = null;
                if (Json.Str(c, "core") != null)
                {
                    core = new Dictionary<string, object>();
                    core["id"] = "g80.core";
                    core["version"] = Json.Str(c, "core");
                }
                t.Eq(FlowText.UpdateLines(info, core, opts), Json.StringList(Json.Get(c, "expect")) ?? new List<string>(), "update offer: " + c["name"]);
            }

            Dictionary<string, object> sk = TestUtil.LoadJson(FS.Join(env.Spec, "cases", "source_key.json"));
            t.Eq(Sources.DefaultUrl, Json.Str(sk, "default"), "the default source address, spelled as the reference spells it");
            List<Dictionary<string, object>> skc = TestUtil.Cases(sk, "cases");
            for (int i = 0; i < skc.Count; i++)
            {
                string a = (string)skc[i]["in"];
                string first = (string)skc[(int)Json.IntValue(skc[i]["same_as"]).Value]["in"];
                t.True(Sources.Key(a) == Sources.Key(first), "same source as " + first + ": " + a);
                t.Eq(Sources.IsDefault(a), (bool)skc[i]["is_default"], "is the default source: " + a);
            }
            for (int i = 0; i < skc.Count; i++)
            {
                if (Json.IntValue(skc[i]["same_as"]).Value != i) continue;
                for (int k = 0; k < i; k++)
                {
                    if (Json.IntValue(skc[k]["same_as"]).Value != k) continue;
                    t.True(Sources.Key((string)skc[i]["in"]) != Sources.Key((string)skc[k]["in"]), "different sources: " + skc[i]["in"] + " / " + skc[k]["in"]);
                }
            }
            string realKey = FS.Join(env.Repo, "g80installer", "keys", "default.pub");
            string builtIn = Resources.Text("default.pub");
            if (builtIn != null && FS.IsFile(realKey))
            {
                t.Eq(builtIn.Replace("\r\n", "\n"), FS.ReadTextReplacing(realKey).Replace("\r\n", "\n"), "the exe carries the owner's key (g80installer/keys/default.pub)");
                t.Eq(Minisign.ParsePublicKey(builtIn).KeyIdHex, "52d3cc1ba7b5a54c", "its key id");
            }
            else
            {
                t.Skip("default.pub is not built into this test runner");
            }

            t.Section("JSON (Python's json where it matters)");
            object parsed = Json.Parse("{\"a\": 1, \"b\": 1.0, \"c\": true, \"d\": [null, \"\\u00e9\"], \"a\": 2}");
            Dictionary<string, object> pd = (Dictionary<string, object>)parsed;
            t.True(pd["a"] is long && (long)pd["a"] == 2, "an integer stays an integer; the last duplicate key wins");
            t.True(pd["b"] is double, "1.0 is a float");
            t.True(pd["c"] is bool && !Json.IsInt(pd["c"]), "true is a bool, not an int");
            t.Eq(Json.DumpsPython(pd), "{\n  \"a\": 2,\n  \"b\": 1.0,\n  \"c\": true,\n  \"d\": [\n    null,\n    \"\\u00e9\"\n  ]\n}", "dumps(indent=2, sort_keys=True)");
            t.Throws("trailing garbage is refused", "Extra data", delegate { Json.Parse("{} x"); });
            t.Eq(Py.Format1(0.05), "0.1", "{:.1f} rounds the binary value (0.05 is a little over)");
            t.Eq(Py.Format1(0.25), "0.2", "{:.1f} rounds half to even");
            t.Eq(Py.Format1(1234.0 / 1048576.0), "0.0", "{:.1f} of a small fraction");

            t.Section("CRC-32");
            t.Eq((long)Crc32.Checksum(Encoding.ASCII.GetBytes("123456789")), 0xCBF43926L, "CRC-32 check value");

            t.Section("the list of third-party sources (g80-platform tests/vectors/community)");
            if (env.Platform != null)
            {
                string[] names = { "good", "empty", "unknown_field", "bad_sig", "bad_url", "bad_key", "listed_twice", "format2" };
                int[] counts = { 2, 0, 2, -1, -1, -1, -1, -1 };
                for (int i = 0; i < names.Length; i++)
                {
                    string d = FS.Join(env.Platform, "tests", "vectors", "community", names[i]);
                    int got = -1;
                    string why = "";
                    try
                    {
                        got = SourceList.VerifyAndParse(FS.ReadBytes(FS.Join(d, "community.json")),
                                                        FS.ReadTextReplacing(FS.Join(d, "community.json.minisig")),
                                                        FS.ReadTextReplacing(FS.Join(d, "key.pub"))).Count;
                    }
                    catch (Exception e) { why = e.Message; }
                    t.Eq(got, counts[i], names[i] + ": " + (counts[i] < 0 ? "refused (" + why + ")" : counts[i] + " sources"));
                }
            }
            else
            {
                t.Skip("no g80-platform checkout (set G80_PLATFORM)");
            }
            foreach (Dictionary<string, object> c in TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "cases", "package_owners.json")), "cases"))
            {
                List<Dictionary<string, object>> ixs = new List<Dictionary<string, object>>();
                foreach (object x in Json.List(c, "indexes")) ixs.Add((Dictionary<string, object>)x);
                Dictionary<string, int> got = Sources.PackageOwners(ixs);
                Dictionary<string, object> want = (Dictionary<string, object>)c["expect"];
                bool agree = got.Count == want.Count;
                foreach (KeyValuePair<string, object> kv in want)
                    if (!got.ContainsKey(kv.Key) || got[kv.Key] != Json.IntValue(kv.Value)) agree = false;
                t.True(agree, "which source a package comes from: " + c["name"]);
            }

            foreach (Dictionary<string, object> c in TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "cases", "factory_block.json")), "cases"))
            {
                byte[] d = FS.Utf8.GetBytes((string)c["in"]);
                t.Eq(FS.Utf8.GetString(Factory.BlockedManifest(d)), (string)c["expect"], "blocked manifest: " + c["name"]);
                t.Eq(Factory.IsBlockedManifest(d), (bool)c["blocked_before"], "is it blocked: " + c["name"]);
            }

            // feature: card.app_order
            t.Section("card.app_order: spec/cases/app_order.json (sort_app_order)");
            foreach (Dictionary<string, object> c in TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "cases", "app_order.json")), "cases"))
            {
                List<Pair<string, string>> items = new List<Pair<string, string>>();
                foreach (object pair in Json.List(c, "items"))
                {
                    List<object> pl = (List<object>)pair;
                    items.Add(new Pair<string, string>((string)pl[0], (string)pl[1]));
                }
                List<string> order = new List<string>();
                foreach (object id in Json.List(c, "order")) order.Add((string)id);
                List<string> want = new List<string>();
                foreach (object id in Json.List(c, "expect")) want.Add((string)id);
                t.Eq(Flow.SortAppOrder(items, order), want, "sort: " + c["name"]);
            }

            t.Section("card.app_order: g80apps/.order.json on the card (write, read back, invalid)");
            string orderRoot = env.Scratch("app_order_card");
            FS.Mkdirs(FS.Join(orderRoot, "g80apps"));
            t.Eq(Recognize.ReadAppOrder(orderRoot).Count, 0, "no file: no order");
            List<Pair<string, string>> wrote = Applier.WriteAppOrder(orderRoot, new List<string> { "q20", "", "carplay" });
            string orderFile = FS.Join(orderRoot, "g80apps", ".order.json");
            t.Eq(FS.ReadTextReplacing(orderFile), "{\n  \"order\": [\n    \"q20\",\n    \"carplay\"\n  ]\n}\n", "the file is what json.dumps(indent=2) writes");
            t.Eq(wrote.Count, 1, "one file to verify");
            t.Eq(wrote[0].Second, Hash.Sha256File(orderFile), "its hash is verified");
            t.Eq(Applier.WriteAppOrder(orderRoot, new List<string>()).Count, 0, "an empty order writes nothing");
            t.Eq(string.Join(",", Recognize.ReadAppOrder(orderRoot).ToArray()), "q20,carplay", "read back");
            FS.WriteText(orderFile, "{\"order\": [\"bb\", \"BAD!\", 123, \"aa\", \"bb\", \"../x\"]}");
            t.Eq(string.Join(",", Recognize.ReadAppOrder(orderRoot).ToArray()), "bb,aa", "invalid and repeated ids are dropped");
            FS.WriteText(orderFile, "{not json");
            t.Eq(Recognize.ReadAppOrder(orderRoot).Count, 0, "a broken file is no order");

            int kindNo = 0;
            foreach (Dictionary<string, object> c in TestUtil.Cases(TestUtil.LoadJson(FS.Join(env.Spec, "cases", "card_kind.json")), "cases"))
            {
                string kindCard = env.Scratch("card_kind_" + (kindNo++));
                foreach (object rel in Json.List(c, "files"))
                {
                    string kindFile = FS.Join(kindCard, (string)rel);
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(kindFile));
                    System.IO.File.WriteAllText(kindFile, "x");
                }
                CardInfo kindGot = Recognize.Inspect(kindCard);
                Dictionary<string, object> kindWant = (Dictionary<string, object>)c["expect"];
                t.Eq(kindGot.Kind + " " + kindGot.Medium, (string)kindWant["kind"] + " " + (string)kindWant["medium"], "what this card is: " + c["name"]);
            }

            t.Section("the signed TEST source (spec/vectors/source)");
            string src = FS.Join(env.Spec, "vectors", "source");
            string cfg = env.Scratch("cfg_core");
            try
            {
                Pair<Dictionary<string, object>, string> r = Sources.FetchLocalFolder(src, cfg);
                List<Dictionary<string, object>> pkgs = SourceIndex.Packages(r.First);
                t.Eq(pkgs.Count, 3, "verified, three packages");
                foreach (Dictionary<string, object> p in pkgs)
                {
                    string path = Download.Get(p, FS.Join(cfg, "cache"), r.Second);
                    t.True(FS.IsFile(path), p["id"] + " " + p["version"] + ": copied into the cache, size, sha256 and package rules hold");
                }
            }
            catch (Exception e)
            {
                t.Ok(false, "local source verifies", e.Message);
            }
            string tampered = env.Scratch("tampered_source");
            TestUtil.CopyTree(src, tampered);
            byte[] idx = File.ReadAllBytes(FS.Join(tampered, "index.json"));
            idx[idx.Length - 3] ^= 0x01;
            FS.WritePlain(FS.Join(tampered, "index.json"), idx);
            t.Throws("a changed index.json is refused", "verification failed", delegate { Sources.FetchLocalFolder(tampered, cfg); });

            t.Section("zip + packages");
            ZipWriter w = new ZipWriter();
            w.Add("payload/a.txt", Encoding.ASCII.GetBytes("hello hello hello hello"));
            w.Add("payload/empty", new byte[0]);
            w.Add("package.json", Encoding.ASCII.GetBytes("{}"), 0x81ED);
            ZipReader zr = new ZipReader(w.Finish());
            t.Eq(zr.Entries.Count, 3, "zip round trip: three entries");
            t.Eq(Encoding.ASCII.GetString(zr.Read("payload/a.txt")), "hello hello hello hello", "deflated entry reads back");
            t.Eq(zr.Read("payload/empty").Length, 0, "empty entry reads back");
            t.Eq((long)zr.Entry("package.json").UnixMode, 0x81EDL, "unix mode kept");
            string q20 = FS.Join(src, "q20-1.1.0.g80pkg");
            Dictionary<string, object> meta = null;
            try { meta = Package.Read(q20); }
            catch (Exception e) { t.Ok(false, "q20 reads", e.Message); }
            t.Eq(Json.Str(meta, "id"), "q20", "a reference-made package reads");
            string ex = env.Scratch("extract_q20");
            try
            {
                Card.ExtractAppPkg(q20, FS.Join(ex, "q20"));
                Dictionary<string, object> m2 = Package.PackApp(FS.Join(ex, "q20"), FS.Join(ex, "q20.g80pkg"), null);
                t.Eq(Json.DumpsPython(m2["files"]), Json.DumpsPython(Json.Get(meta, "files")), "pack_app of the extracted app: the same payload hashes");
                t.Eq(Json.Str(m2, "version"), "1.0.0", "pack_app reads app.json's version 1 as 1.0.0 (as the reference)");
                Dictionary<string, object> m3 = Package.PackApp(FS.Join(ex, "q20"), FS.Join(ex, "q20b.g80pkg"), "1.1.0");
                t.Eq(Json.Str(m3, "version"), "1.1.0", "pack_app keeps a recorded version");
            }
            catch (Exception e)
            {
                t.Ok(false, "pack_app", e.Message);
            }
            string bad = env.Scratch("bad_pkg");
            ZipWriter bw = new ZipWriter();
            bw.Add("../evil", Encoding.ASCII.GetBytes("x"));
            FS.WritePlain(FS.Join(bad, "bad.g80pkg"), bw.Finish());
            t.Throws("a '..' entry is refused", "'..'", delegate { Package.Read(FS.Join(bad, "bad.g80pkg")); });

            t.Section(".ver and .lge.upgrade.xml");
            string[] b = Card.BumpUpgradeVersionText("<a>\r\n<version>DH.USA.SOP.10.099</version>\r\n<versionCountry>DH.USA.SOP.10.099</versionCountry>\r\n");
            t.Eq(b[1], "DH.USA.SOP.10.099", "old version");
            t.Eq(b[2], "DH.USA.SOP.10.100", "bumped, width kept");
            t.True(b[0].Contains("<versionCountry>DH.USA.SOP.10.100</versionCountry>\r\n"), "versionCountry follows, CRLF kept");
            t.Eq(Card.BumpVerStr("X.009"), "X.010", "zero padding kept");
            string vd = env.Scratch("ver");
            string ver = FS.Join(vd, "x.ver");
            FS.WritePlain(ver, Encoding.ASCII.GetBytes("d|.lge.upgrade.xml|1|111|222|1\r\nd|AppUpgrade|2|333|444|1\nlast|no|end"));
            FS.WritePlain(FS.Join(vd, "AppUpgrade"), Encoding.ASCII.GetBytes("123456789"));
            Card.PatchVerFile(ver, "AppUpgrade", FS.Join(vd, "AppUpgrade"));
            t.Eq(Encoding.ASCII.GetString(File.ReadAllBytes(ver)), "d|.lge.upgrade.xml|1|111|222|1\r\nd|AppUpgrade|2|-873187034|9|1\nlast|no|end",
                 "signed CRC and size patched, every line end kept");
        }

        // feature: card.copy_first
        public static void CopyFirst(T t, TestEnv env)
        {
            t.Section("copy first: nothing moved or deleted before its copy reads back the same");
            string b = FS.Join(env.Spec, "vectors", "card");
            string src = FS.Join(env.Spec, "vectors", "source");
            string stamp = Json.Str(TestUtil.LoadJson(FS.Join(b, "cases.json")), "stamp");
            string d = env.Scratch("copy_first");

            string f = FS.Join(d, "a.bin");
            FS.WritePlain(f, Encoding.ASCII.GetBytes("old"));
            FS.WritePlain(f, Encoding.ASCII.GetBytes("new contents"));
            t.Eq(Encoding.ASCII.GetString(File.ReadAllBytes(f)), "new contents", "a write replaces the file whole");
            t.True(FS.ListDir(d).Count == 1, "and leaves no temp file beside it");
            string to = FS.Join(d, "sub", "b.bin");
            FS.MoveVerified(f, to);
            t.True(!FS.Exists(f) && Encoding.ASCII.GetString(File.ReadAllBytes(to)) == "new contents", "a move is a checked copy, then the original goes");

            // a run cut off between the two renames of the g80apps/ swap: the old folder is the only copy left
            string card = FS.Join(d, "cut_swap");
            TestUtil.CopyTree(FS.Join(b, "map_apps_only", "before"), card);
            Directory.Move(FS.Join(card, "g80apps"), FS.Join(card, "g80apps.old"));
            List<string> said = new List<string>();
            Card.Install(card, null, null, null, new List<string> { FS.Join(src, "carplay-1.2.0.g80pkg") }, stamp, said.Add);
            t.Eq(Manifest(card), WithoutExecBit(FS.ReadTextReplacing(FS.Join(b, "map_apps_only", "after.txt"))),
                 "g80apps.old is put back, not deleted: the card ends as if the run had never been cut");
            t.True(said.Exists(delegate (string l) { return l.Contains("put back from g80apps.old"); }), "and says so");

            // a disarmed card whose old stash holds a file that is not at the card root: refused, card unchanged
            card = FS.Join(d, "lone_stash");
            TestUtil.CopyTree(FS.Join(b, "map_first_arm", "before"), card);
            FS.WriteText(FS.Join(card, "g80apps", ".installer", "STATE"), "state disarmed\naction install\n");
            FS.WriteText(FS.Join(card, "g80apps", ".installer", "stash", "AppUpgrade"), "the only copy of something");
            string before = Manifest(card);
            string err = null;
            try { Card.Install(card, FS.Join(src, "g80.core-1.5.0.g80pkg"), "install", null, new List<string>(), stamp, null); }
            catch (CardException e) { err = e.Message; }
            t.True(err != null && err.Contains("stash/AppUpgrade is not at the card root"), "an old stash that is not at the root is never deleted: refused (" + err + ")");
            t.Eq(Manifest(card), before, "and the card is unchanged");
        }

        /// <summary>This PC's real drives (Windows only): whatever is plugged in, never the system drive.</summary>
        public static void RealDrives(T t)
        {
            t.Section("drives on this PC (DriveInfo + the storage bus)");
            if (!FS.IsWindows)
            {
                t.Skip("not Windows");
                return;
            }
            string sys = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)).ToUpperInvariant();
            List<Drive> found = Drives.List();
            foreach (Drive d in found) Console.WriteLine("    " + d.Mount + " '" + d.Label + "' " + d.Fs + " " + d.KindHint + " " + d.SizeBytes);
            t.True(found.TrueForAll(delegate (Drive d) { return d.Mount.ToUpperInvariant() != sys; }), "the Windows drive is never offered (" + found.Count + " drive(s) listed)");
        }

        public static void CardVectors(T t, TestEnv env)
        {
            t.Section("card layouts, byte for byte against g80card (spec/vectors/card)");
            string b = FS.Join(env.Spec, "vectors", "card");
            Dictionary<string, object> doc = TestUtil.LoadJson(FS.Join(b, "cases.json"));
            List<Dictionary<string, object>> cases = TestUtil.Cases(doc, "cases");
            t.Ok(cases.Count >= 14, "spec/vectors/card/cases.json lists the cases (" + cases.Count + ")", "");
            string stamp = Json.Str(doc, "stamp") ?? "";
            string src = FS.Join(env.Spec, "vectors", "source");
            foreach (Dictionary<string, object> c in cases)
            {
                string name = (string)c["name"];
                string card = FS.Join(env.Scratch("card_" + name), "card");
                TestUtil.CopyTree(FS.Join(b, name, "before"), card);
                string beforeWant = WithoutExecBit(FS.ReadTextReplacing(FS.Join(b, name, "before.txt")));
                string gotBefore = Manifest(card);
                t.Ok(gotBefore == beforeWant, name + ": before/ is the exported card", Diff(gotBefore, beforeWant));
                string err = "none";
                try
                {
                    List<string> apps = new List<string>();
                    foreach (string a in Json.StringList(Json.Get(c, "apps")) ?? new List<string>()) apps.Add(FS.Join(src, a));
                    string core = Json.Str(c, "core");
                    Card.Install(card, core == null ? null : FS.Join(src, core), Json.Str(c, "arm"), null, apps, stamp, null);
                }
                catch (Exception e)
                {
                    err = e.Message.Replace(card, "<card>");
                }
                t.Eq(err, Json.Str(c, "error") ?? "none", name + ": outcome");
                string want = WithoutExecBit(FS.ReadTextReplacing(FS.Join(b, name, "after.txt")));
                string got = Manifest(card);
                t.Ok(got == want, name + ": every file and folder as g80card leaves it", Diff(got, want));
            }
        }
    }
}
