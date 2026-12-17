// Console test runner for the Windows installer core (no NuGet, no test framework: compiled by the in-box csc).
//   g80tests.exe <g80-platform folder>
using System;
using System.IO;

namespace G80Apps.Tests
{
    public sealed class T
    {
        public int Pass, Fail;
        public void Section(string name) { Console.WriteLine("== " + name); }
        public void True(bool ok, string what)
        {
            if (ok) { Pass++; Console.WriteLine("  PASS " + what); }
            else { Fail++; Console.WriteLine("  FAIL " + what); }
        }
        public void False(bool v, string what) { True(!v, what); }
        public void Eq(string got, string want, string what)
        {
            True(got == want, what + (got == want ? "" : ": got " + got + ", want " + want));
        }
    }

    static class TestMain
    {
        static int Main(string[] args)
        {
            string platform = args.Length > 0 ? args[0] : Path.Combine("..", "..", "g80-platform");
            string vectors = Path.Combine(platform, "tests", "vectors");
            if (!Directory.Exists(vectors))
            {
                Console.WriteLine("no vectors at " + vectors + " (pass the g80-platform folder)");
                return 2;
            }
            T t = new T();
            CryptoTests.Run(t, Path.Combine(vectors, "index"));
            Console.WriteLine(string.Format("{0} passed, {1} failed", t.Pass, t.Fail));
            return t.Fail == 0 ? 0 : 1;
        }
    }
}
