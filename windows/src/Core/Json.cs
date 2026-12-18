// JSON with Python's json semantics where they matter: integers stay integers (long), floats are doubles,
// true/false are bools (never numbers), objects keep their order, and dumps(indent=2, sort_keys=True) writes
// what the reference writes (sources.json, package.json). No System.Web.Extensions: it reads 1.0 as an int.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace G80Apps
{
    public sealed class JsonException : G80Exception
    {
        public JsonException(string m) : base(m) { }
    }

    public static class Json
    {
        // ---- parse

        public static object Parse(byte[] data)
        {
            int start = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
            string s;
            try { s = FS.Utf8Strict.GetString(data, start, data.Length - start); }
            catch (Exception) { throw new JsonException("invalid UTF-8"); }
            return Parse(s);
        }

        public static object Parse(string s)
        {
            Parser p = new Parser(s);
            p.Ws();
            object v = p.Value(0);
            p.Ws();
            if (p.Pos != s.Length) throw p.Err("Extra data");
            return v;
        }

        public static Dictionary<string, object> ParseObject(byte[] data)
        {
            return Parse(data) as Dictionary<string, object>;
        }

        sealed class Parser
        {
            readonly string s;
            public int Pos;
            public Parser(string text) { s = text; }

            public JsonException Err(string what)
            {
                return new JsonException(what + ": char " + Pos);
            }

            public void Ws()
            {
                while (Pos < s.Length && (s[Pos] == ' ' || s[Pos] == '\t' || s[Pos] == '\n' || s[Pos] == '\r')) Pos++;
            }

            public object Value(int depth)
            {
                if (depth > 500) throw Err("too deeply nested");
                if (Pos >= s.Length) throw Err("Expecting value");
                char c = s[Pos];
                if (c == '{') return Obj(depth);
                if (c == '[') return Arr(depth);
                if (c == '"') return Str();
                if (Lit("true")) return true;
                if (Lit("false")) return false;
                if (Lit("null")) return null;
                if (Lit("NaN")) return double.NaN;
                if (Lit("Infinity")) return double.PositiveInfinity;
                if (Lit("-Infinity")) return double.NegativeInfinity;
                if (c == '-' || c >= '0' && c <= '9') return Num();
                throw Err("Expecting value");
            }

            bool Lit(string w)
            {
                if (string.CompareOrdinal(s, Pos, w, 0, w.Length) == 0)
                {
                    Pos += w.Length;
                    return true;
                }
                return false;
            }

            object Num()
            {
                int st = Pos;
                if (s[Pos] == '-') Pos++;
                if (Pos >= s.Length) throw Err("Expecting value");
                if (s[Pos] == '0') Pos++;
                else if (s[Pos] >= '1' && s[Pos] <= '9') { while (Pos < s.Length && char.IsDigit(s[Pos]) && s[Pos] < 128) Pos++; }
                else throw Err("Expecting value");
                bool isFloat = false;
                if (Pos < s.Length && s[Pos] == '.' && Pos + 1 < s.Length && s[Pos + 1] >= '0' && s[Pos + 1] <= '9')
                {
                    isFloat = true;
                    Pos++;
                    while (Pos < s.Length && s[Pos] >= '0' && s[Pos] <= '9') Pos++;
                }
                if (Pos < s.Length && (s[Pos] == 'e' || s[Pos] == 'E'))
                {
                    int save = Pos;
                    Pos++;
                    if (Pos < s.Length && (s[Pos] == '+' || s[Pos] == '-')) Pos++;
                    if (Pos < s.Length && s[Pos] >= '0' && s[Pos] <= '9')
                    {
                        isFloat = true;
                        while (Pos < s.Length && s[Pos] >= '0' && s[Pos] <= '9') Pos++;
                    }
                    else
                    {
                        Pos = save;
                    }
                }
                string t = s.Substring(st, Pos - st);
                if (!isFloat)
                {
                    long l;
                    if (long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l)) return l;
                }
                return double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            string Str()
            {
                Pos++;
                StringBuilder b = new StringBuilder();
                while (true)
                {
                    if (Pos >= s.Length) throw Err("Unterminated string");
                    char c = s[Pos++];
                    if (c == '"') return b.ToString();
                    if (c < 0x20) throw Err("Invalid control character");
                    if (c != '\\')
                    {
                        b.Append(c);
                        continue;
                    }
                    if (Pos >= s.Length) throw Err("Unterminated string");
                    char e = s[Pos++];
                    switch (e)
                    {
                        case '"': b.Append('"'); break;
                        case '\\': b.Append('\\'); break;
                        case '/': b.Append('/'); break;
                        case 'b': b.Append('\b'); break;
                        case 'f': b.Append('\f'); break;
                        case 'n': b.Append('\n'); break;
                        case 'r': b.Append('\r'); break;
                        case 't': b.Append('\t'); break;
                        case 'u':
                            if (Pos + 4 > s.Length) throw Err("Invalid \\uXXXX escape");
                            int v;
                            if (!int.TryParse(s.Substring(Pos, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out v))
                                throw Err("Invalid \\uXXXX escape");
                            b.Append((char)v);
                            Pos += 4;
                            break;
                        default:
                            throw Err("Invalid \\escape");
                    }
                }
            }

            List<object> Arr(int depth)
            {
                Pos++;
                List<object> l = new List<object>();
                Ws();
                if (Pos < s.Length && s[Pos] == ']') { Pos++; return l; }
                while (true)
                {
                    Ws();
                    l.Add(Value(depth + 1));
                    Ws();
                    if (Pos >= s.Length) throw Err("Expecting ',' delimiter");
                    if (s[Pos] == ',') { Pos++; continue; }
                    if (s[Pos] == ']') { Pos++; return l; }
                    throw Err("Expecting ',' delimiter");
                }
            }

            Dictionary<string, object> Obj(int depth)
            {
                Pos++;
                Dictionary<string, object> d = new Dictionary<string, object>();
                Ws();
                if (Pos < s.Length && s[Pos] == '}') { Pos++; return d; }
                while (true)
                {
                    Ws();
                    if (Pos >= s.Length || s[Pos] != '"') throw Err("Expecting property name enclosed in double quotes");
                    string k = Str();
                    Ws();
                    if (Pos >= s.Length || s[Pos] != ':') throw Err("Expecting ':' delimiter");
                    Pos++;
                    Ws();
                    object v = Value(depth + 1);
                    if (d.ContainsKey(k)) d.Remove(k);  // last one wins, as in Python
                    d[k] = v;
                    Ws();
                    if (Pos >= s.Length) throw Err("Expecting ',' delimiter");
                    if (s[Pos] == ',') { Pos++; continue; }
                    if (s[Pos] == '}') { Pos++; return d; }
                    throw Err("Expecting ',' delimiter");
                }
            }
        }

        // ---- type checks (isinstance as the reference uses it)

        /// <summary>isinstance(v, int) and not isinstance(v, bool)</summary>
        public static bool IsInt(object v) { return v is long || v is int; }

        public static long? IntValue(object v)
        {
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            return null;
        }

        public static bool IsNumber(object v) { return IsInt(v) || v is double; }

        public static double NumberValue(object v)
        {
            if (v is double) return (double)v;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            return 0;
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as string : null;
        }

        public static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            return Get(d, key) as Dictionary<string, object>;
        }

        public static List<object> List(Dictionary<string, object> d, string key)
        {
            return Get(d, key) as List<object>;
        }

        /// <summary>A list that holds only strings, or null.</summary>
        public static List<string> StringList(object v)
        {
            List<object> l = v as List<object>;
            if (l == null) return null;
            List<string> o = new List<string>();
            foreach (object x in l)
            {
                string s = x as string;
                if (s == null) return null;
                o.Add(s);
            }
            return o;
        }

        // ---- dumps

        /// <summary>json.dumps(v, indent=2, sort_keys=True) (ensure_ascii).</summary>
        public static string DumpsPython(object v) { return Dumps(v, 2, 0); }

        static string Dumps(object v, int indent, int level)
        {
            string pad = new string(' ', indent * (level + 1));
            string padEnd = new string(' ', indent * level);
            if (v == null) return "null";
            if (v is string) return Quote((string)v);
            if (v is bool) return (bool)v ? "true" : "false";
            if (v is long || v is int) return Convert.ToInt64(v).ToString(CultureInfo.InvariantCulture);
            if (v is double)
            {
                double d = (double)v;
                if (double.IsNaN(d)) return "NaN";
                if (double.IsPositiveInfinity(d)) return "Infinity";
                if (double.IsNegativeInfinity(d)) return "-Infinity";
                string r = d.ToString("R", CultureInfo.InvariantCulture);
                if (r.IndexOf('.') < 0 && r.IndexOf('E') < 0) r += ".0";
                return r;
            }
            System.Collections.IDictionary dict = v as System.Collections.IDictionary;
            if (dict != null)
            {
                if (dict.Count == 0) return "{}";
                List<string> keys = new List<string>();
                foreach (object k in dict.Keys) keys.Add((string)k);
                keys.Sort(Py.CodePointCompare);
                List<string> items = new List<string>();
                foreach (string k in keys) items.Add(pad + Quote(k) + ": " + Dumps(dict[k], indent, level + 1));
                return "{\n" + string.Join(",\n", items) + "\n" + padEnd + "}";
            }
            System.Collections.IEnumerable list = v as System.Collections.IEnumerable;
            if (list != null)
            {
                List<string> items = new List<string>();
                foreach (object x in list) items.Add(pad + Dumps(x, indent, level + 1));
                if (items.Count == 0) return "[]";
                return "[\n" + string.Join(",\n", items) + "\n" + padEnd + "]";
            }
            return "null";
        }

        /// <summary>json.dumps string quoting, ensure_ascii=True.</summary>
        public static string Quote(string s)
        {
            StringBuilder b = new StringBuilder("\"");
            foreach (char u in s)
            {
                switch (u)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    case '\b': b.Append("\\b"); break;
                    case '\f': b.Append("\\f"); break;
                    default:
                        if (u < 0x20 || u > 0x7E) b.Append("\\u").Append(((int)u).ToString("x4", CultureInfo.InvariantCulture));
                        else b.Append(u);
                        break;
                }
            }
            return b.Append('"').ToString();
        }
    }
}
