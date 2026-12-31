// Block the factory software update a map card carries: g80installer/factory.py (the reasons are there; mac:
// Factory.swift).
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace G80Apps
{
    // feature: card.factory_block
    public static class Factory
    {
        public const string Xml = ".lge.upgrade.xml";
        public const string Backup = ".g80_factory_upgrade.xml";
        // Latin-1 maps every byte to one character and back, so whatever else is in the file is kept as it is.
        static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        /// <summary>The manifest with a version older than any car's; every other byte is kept.</summary>
        public static byte[] BlockedManifest(byte[] data)
        {
            string s = Latin1.GetString(data);
            if (!Regex.IsMatch(s, "<version>[^<]*\\.[0-9]+</version>")) throw new CardException("no usable <version> in " + Xml);
            s = Regex.Replace(s, "(<(version|versionCountry)>[^<]*\\.)([0-9]+)(</\\2>)", delegate (Match m)
            {
                return m.Groups[1].Value + new string('0', m.Groups[3].Length) + m.Groups[4].Value;
            });
            s = Regex.Replace(s, "<build-date>[^<]*</build-date>", "<build-date>2000-01-01</build-date>");
            return Latin1.GetBytes(s);
        }

        public static bool IsBlockedManifest(byte[] data)
        {
            return Regex.IsMatch(Latin1.GetString(data), "<version>[^<]*\\.0+</version>");
        }

        static byte[] Read(string p)
        {
            try { return FS.IsFile(p) ? FS.ReadBytes(p) : null; }
            catch (Exception) { return null; }
        }

        static bool Same(byte[] a, byte[] b)
        {
            return a != null && b != null && a.Length == b.Length && Hash.Sha256Hex(a) == Hash.Sha256Hex(b);
        }

        static string Stashed(string root) { return FS.Join(root, "g80apps", ".installer", "stash", Xml); }
        static string StatePath(string root) { return FS.Join(root, "g80apps", ".installer", "STATE"); }

        /// <summary>Where the card's own manifest is now: the stash of an armed card, else the root; null when it has
        /// none.</summary>
        public static string OwnManifest(string root)
        {
            string st = Card.State(root).State;
            string atRoot = FS.Join(root, Xml);
            if (st == "armed" || st == "disarming")
            {
                if (FS.IsFile(Stashed(root))) return Stashed(root);
                // a disarm cut off after its first step: the card's own manifest is back at the root
                byte[] data = Read(atRoot);
                if (data == null) return null;
                string sha = Hash.Sha256Hex(data);
                foreach (Pair<string, string> h in Card.ParseStateFile(StatePath(root)).Stash)
                    if (h.First == Xml && h.Second == sha) return atRoot;
                byte[] saved = Read(FS.Join(root, Backup));
                if (Same(saved, data)) return atRoot;
                try { if (saved != null && Same(BlockedManifest(saved), data)) return atRoot; }
                catch (CardException) { }
                return null;
            }
            return FS.IsFile(atRoot) && !Card.IsOurs(FS.Join(root, "AppUpgrade")) ? atRoot : null;
        }

        /// <summary>"open": the car can offer the card's factory update; "blocked": it cannot; "none": the card has
        /// none.</summary>
        public static string State(string root)
        {
            string own = OwnManifest(root);
            byte[] data = own == null ? null : Read(own);
            if (data == null) return "none";
            return IsBlockedManifest(data) ? "blocked" : "open";
        }

        /// <summary>The card's own manifest went from old to new: a second copy left in the stash and STATE
        /// follow.</summary>
        static void Follow(string root, string own, byte[] old, byte[] now)
        {
            string left = Stashed(root);
            if (left != own && Same(Read(left), old)) FS.WritePlain(left, now);
            byte[] data = Read(StatePath(root));
            if (data == null) return;
            string s = Latin1.GetString(data);
            string changed = Regex.Replace(s, "^(stash \\.lge\\.upgrade\\.xml )[0-9a-f]{64}", "${1}" + Hash.Sha256Hex(now), RegexOptions.Multiline);
            if (changed != s) FS.WritePlain(StatePath(root), Latin1.GetBytes(changed));
        }

        static Pair<string, string> Sum(string p, byte[] data) { return new Pair<string, string>(p, Hash.Sha256Hex(data)); }

        /// <summary>Block the card's factory update. Returns (path, sha256) to verify; empty when the card has
        /// none.</summary>
        public static List<Pair<string, string>> Block(string root)
        {
            List<Pair<string, string>> o = new List<Pair<string, string>>();
            string own = OwnManifest(root), bak = FS.Join(root, Backup);
            if (own == null) return o;
            byte[] data = FS.ReadBytes(own);
            if (IsBlockedManifest(data))
            {
                byte[] saved = Read(bak);
                if (saved == null || !Same(BlockedManifest(saved), data)) throw new CardException(Backup + " does not belong to the card's " + Xml);
                Follow(root, own, saved, data);
                o.Add(Sum(own, data));
                o.Add(Sum(bak, saved));
                return o;
            }
            byte[] now = BlockedManifest(data);
            // the original first: from here on it is never the only copy that is being replaced
            FS.WritePlain(bak, data);
            FS.WritePlain(own, now);
            Follow(root, own, data, now);
            o.Add(Sum(own, now));
            o.Add(Sum(bak, data));
            return o;
        }

        /// <summary>Put the card's own manifest back byte for byte (also after a block that was cut off half
        /// way).</summary>
        public static void Unblock(string root)
        {
            string own = OwnManifest(root), bak = FS.Join(root, Backup);
            if (own == null) return;
            byte[] saved = Read(bak), data = FS.ReadBytes(own);
            if (IsBlockedManifest(data))
            {
                if (saved == null || !Same(BlockedManifest(saved), data))
                    throw new CardException("the card's own " + Xml + " is blocked and its original (" + Backup + ") is lost; restore it from a card backup");
                FS.WritePlain(own, saved);
                data = saved;
            }
            if (saved == null) return;
            if (Same(saved, data)) Follow(root, own, BlockedManifest(saved), saved);
            FS.Remove(bak);      // not needed any more, or left from another map package
        }
    }
}
