// Minisign public keys and signatures (spec 91 section 3): parse and verify, as g80card/minisign.py does.
using System;
using System.Collections.Generic;
using System.Text;

// feature: crypto.minisign
namespace G80Apps.Crypto
{
    public class MinisignException : Exception
    {
        public MinisignException(string message) : base(message) { }
    }

    public sealed class MinisignPublicKey
    {
        public byte[] KeyId;          // 8 bytes, as stored (the comment shows them reversed)
        public byte[] PublicKey;      // 32 bytes
        public string UntrustedComment;
        public string KeyIdHex { get { return Bytes.Hex(KeyId); } }
    }

    public sealed class MinisignSignature
    {
        public string Algorithm;      // "Ed" (raw) or "ED" (BLAKE2b-512 prehashed)
        public byte[] KeyId;
        public byte[] Signature;
        public string TrustedComment;
        public byte[] GlobalSignature;
        public string UntrustedComment;
    }

    public static class Minisign
    {
        public const string UntrustedPrefix = "untrusted comment: ";
        public const string TrustedPrefix = "trusted comment: ";

        static List<string> Lines(string text)
        {
            List<string> lines = new List<string>(text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'));
            while (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
            return lines;
        }

        static byte[] B64(string line, string label)
        {
            try { return Convert.FromBase64String(line.Trim()); }
            catch (FormatException e) { throw new MinisignException("invalid base64 in " + label + ": " + e.Message); }
        }

        static byte[] Slice(byte[] b, int off, int len)
        {
            byte[] o = new byte[len];
            Buffer.BlockCopy(b, off, o, 0, len);
            return o;
        }

        public static MinisignPublicKey ParsePublicKey(string text)
        {
            if (text == null) throw new MinisignException("public key text must be a string");
            List<string> lines = Lines(text);
            if (lines.Count != 2) throw new MinisignException("minisign public key must have 2 lines, got " + lines.Count);
            if (!lines[0].StartsWith(UntrustedPrefix, StringComparison.Ordinal))
                throw new MinisignException("minisign public key line 1 must start with 'untrusted comment: '");
            byte[] raw = B64(lines[1], "public key");
            if (raw.Length != 42) throw new MinisignException("minisign public key payload must be 42 bytes, got " + raw.Length);
            if (raw[0] != (byte)'E' || raw[1] != (byte)'d') throw new MinisignException("unsupported minisign public key algorithm");
            MinisignPublicKey k = new MinisignPublicKey();
            k.KeyId = Slice(raw, 2, 8);
            k.PublicKey = Slice(raw, 10, 32);
            k.UntrustedComment = lines[0].Substring(UntrustedPrefix.Length);
            return k;
        }

        public static MinisignSignature ParseSignature(string text)
        {
            if (text == null) throw new MinisignException("signature text must be a string");
            List<string> lines = Lines(text);
            if (lines.Count != 4) throw new MinisignException("minisign signature must have 4 lines, got " + lines.Count);
            if (!lines[0].StartsWith(UntrustedPrefix, StringComparison.Ordinal))
                throw new MinisignException("minisign signature line 1 must start with 'untrusted comment: '");
            if (!lines[2].StartsWith(TrustedPrefix, StringComparison.Ordinal))
                throw new MinisignException("minisign signature line 3 must start with 'trusted comment: '");
            byte[] blob = B64(lines[1], "signature");
            if (blob.Length != 74) throw new MinisignException("minisign signature payload must be 74 bytes, got " + blob.Length);
            string alg = Encoding.ASCII.GetString(blob, 0, 2);
            if (alg != "Ed" && alg != "ED") throw new MinisignException("unsupported minisign signature algorithm " + alg);
            byte[] global = B64(lines[3], "global signature");
            if (global.Length != 64) throw new MinisignException("minisign global signature must be 64 bytes, got " + global.Length);
            MinisignSignature s = new MinisignSignature();
            s.Algorithm = alg;
            s.KeyId = Slice(blob, 2, 8);
            s.Signature = Slice(blob, 10, 64);
            s.TrustedComment = lines[2].Substring(TrustedPrefix.Length);
            s.GlobalSignature = global;
            s.UntrustedComment = lines[0].Substring(UntrustedPrefix.Length);
            return s;
        }

        /// <summary>Verify data; returns the trusted comment, throws MinisignException on any failure.</summary>
        public static string Verify(byte[] data, string minisigText, string pubText)
        {
            if (data == null) throw new MinisignException("data must be bytes");
            MinisignPublicKey pub = ParsePublicKey(pubText);
            MinisignSignature sig = ParseSignature(minisigText);
            if (!Bytes.Equal(sig.KeyId, pub.KeyId))
                throw new MinisignException("key id mismatch: signature has " + Bytes.Hex(sig.KeyId) + ", public key has " + Bytes.Hex(pub.KeyId));
            byte[] payload = sig.Algorithm == "ED" ? Blake2b.Hash512(data) : data;
            if (!Ed25519.Verify(pub.PublicKey, payload, sig.Signature))
                throw new MinisignException("invalid file signature");
            byte[] tc = Encoding.UTF8.GetBytes(sig.TrustedComment);
            byte[] global = new byte[64 + tc.Length];
            Buffer.BlockCopy(sig.Signature, 0, global, 0, 64);
            Buffer.BlockCopy(tc, 0, global, 64, tc.Length);
            if (!Ed25519.Verify(pub.PublicKey, global, sig.GlobalSignature))
                throw new MinisignException("invalid global signature (trusted comment check failed)");
            return sig.TrustedComment;
        }
    }
}
