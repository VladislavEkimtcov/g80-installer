// Crypto checks: published test values plus g80-platform/tests/vectors/index (the same cases test_index.py runs).
using System;
using System.IO;
using System.Text;
using G80Apps.Crypto;

namespace G80Apps.Tests
{
    static class CryptoTests
    {
        static byte[] FromHex(string h)
        {
            byte[] b = new byte[h.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(h.Substring(2 * i, 2), 16);
            return b;
        }

        public static void Run(T t, string vectorsDir)
        {
            t.Section("BLAKE2b-512 (RFC 7693)");
            t.Eq(Bytes.Hex(Blake2b.Hash512(new byte[0])),
                 "786a02f742015903c6c6fd852552d272912f4740e15847618a86e217f71f5419d25e1031afee585313896444934eb04b903a685b1448b755d56f701afe9be2ce", "empty input");
            t.Eq(Bytes.Hex(Blake2b.Hash512(Encoding.ASCII.GetBytes("abc"))),
                 "ba80a53f981c4d0d6a2797b69f12f6e94c212f14685ac4b74b12bb6fdbffa2d17d87c5392aab792dc252d5de4533cc9518d38aa8dbf1925ab92386edd4009923", "\"abc\"");
            byte[] big = new byte[1000];
            for (int i = 0; i < big.Length; i++) big[i] = (byte)i;
            t.Eq(Bytes.Hex(Blake2b.Hash512(big)).Substring(0, 16), Bytes.Hex(Blake2b.Hash512((byte[])big.Clone())).Substring(0, 16), "multi-block input is deterministic");

            t.Section("Ed25519 (RFC 8032 section 7.1)");
            byte[] pub1 = FromHex("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
            byte[] sig1 = FromHex("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
            t.True(Ed25519.Verify(pub1, new byte[0], sig1), "test 1 (empty message) verifies");
            byte[] pub2 = FromHex("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
            byte[] sig2 = FromHex("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
            t.True(Ed25519.Verify(pub2, new byte[] { 0x72 }, sig2), "test 2 (one byte) verifies");
            t.False(Ed25519.Verify(pub2, new byte[] { 0x73 }, sig2), "test 2 with a changed message fails");
            byte[] bad = (byte[])sig2.Clone(); bad[10] ^= 1;
            t.False(Ed25519.Verify(pub2, new byte[] { 0x72 }, bad), "test 2 with a changed signature fails");
            t.False(Ed25519.Verify(pub1, new byte[0], new byte[63]), "a short signature fails without throwing");

            t.Section("minisign index vectors (spec 91 section 4)");
            Case(t, vectorsDir, "good", true);
            Case(t, vectorsDir, "good_ed", true);
            Case(t, vectorsDir, "unknown_field", true);
            Case(t, vectorsDir, "bad_entry", true);      // signature valid; the index parser refuses it (later)
            Case(t, vectorsDir, "format2", true);        // same
            Case(t, vectorsDir, "bad_sig", false);
            Case(t, vectorsDir, "wrong_key", false);
        }

        static void Case(T t, string dir, string name, bool good)
        {
            string d = Path.Combine(dir, name);
            byte[] idx = File.ReadAllBytes(Path.Combine(d, "index.json"));
            string sig = File.ReadAllText(Path.Combine(d, "index.json.minisig"), Encoding.UTF8);
            string pub = File.ReadAllText(Path.Combine(d, "key.pub"), Encoding.UTF8);
            string err = null;
            try { Minisign.Verify(idx, sig, pub); }
            catch (MinisignException e) { err = e.Message; }
            if (good) t.True(err == null, name + " verifies" + (err == null ? "" : " (" + err + ")"));
            else t.True(err != null, name + " is refused" + (err == null ? "" : " (" + err + ")"));
        }
    }
}
