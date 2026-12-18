// Every user-visible string. They are not retyped here: spec/texts.json is exported from the reference's
// texts.py (tools/parity.py --export) and built into the exe, so the wording is the same in every port by
// construction. The tests check the table is that file.
using System;
using System.Collections.Generic;

namespace G80Apps
{
    // feature: texts.all
    public static class Texts
    {
        /// <summary>Tests point this at spec/texts.json before the first use.</summary>
        public static string OverridePath;
        static Dictionary<string, string> table;
        static readonly object Gate = new object();

        public static Dictionary<string, string> Table
        {
            get
            {
                lock (Gate)
                {
                    if (table == null) table = Load();
                    return table;
                }
            }
        }

        static Dictionary<string, string> Load()
        {
            Dictionary<string, string> o = new Dictionary<string, string>();
            try
            {
                string text = OverridePath != null ? FS.ReadTextReplacing(OverridePath) : Resources.Text("texts.json");
                Dictionary<string, object> d = Json.Parse(text) as Dictionary<string, object>;
                if (d != null) foreach (KeyValuePair<string, object> kv in d) if (kv.Value is string) o[kv.Key] = (string)kv.Value;
            }
            catch (Exception) { }
            return o;
        }

        /// <summary>t(key, name=...): Python str.format with named fields only. Pairs: "name", value, ...</summary>
        public static string T(string key, params string[] args)
        {
            string s;
            if (!Table.TryGetValue(key, out s)) s = key;
            for (int i = 0; i + 1 < args.Length; i += 2) s = s.Replace("{" + args[i] + "}", args[i + 1]);
            return s;
        }
    }
}
