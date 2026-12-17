// Ed25519 signature verification (RFC 8032), C# 5 / .NET Framework 4.8 (no Ed25519 in the framework).
// A port of g80-platform/g80card/g80card/ed25519.py; verify only (the installer never signs).
using System;
using System.Numerics;
using System.Security.Cryptography;

namespace G80Apps.Crypto
{
    public static class Ed25519
    {
        static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        static readonly BigInteger D = Mod(-121665 * Inv(121666));
        static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);
        static readonly BigInteger[] G = MakeBase();

        static BigInteger Mod(BigInteger a)
        {
            BigInteger r = BigInteger.Remainder(a, P);
            return r.Sign < 0 ? r + P : r;
        }

        static BigInteger Inv(BigInteger a)
        {
            return BigInteger.ModPow(Mod(a), P - 2, P);
        }

        static BigInteger LeInt(byte[] b, int offset, int len)
        {
            byte[] t = new byte[len + 1];               // trailing 0: always non-negative
            Buffer.BlockCopy(b, offset, t, 0, len);
            return new BigInteger(t);
        }

        static byte[] IntLe(BigInteger n, int len)
        {
            byte[] raw = n.ToByteArray();               // little-endian two's complement
            byte[] o = new byte[len];
            Buffer.BlockCopy(raw, 0, o, 0, Math.Min(len, raw.Length));
            return o;
        }

        static bool RecoverX(BigInteger y, int sign, out BigInteger x)
        {
            x = BigInteger.Zero;
            if (y >= P) return false;
            BigInteger x2 = Mod((y * y - 1) * Inv(D * y * y + 1));
            if (x2.IsZero) return sign == 0;
            x = BigInteger.ModPow(x2, (P + 3) / 8, P);
            if (!Mod(x * x - x2).IsZero) x = Mod(x * SqrtM1);
            if (!Mod(x * x - x2).IsZero) return false;
            if ((int)(x & 1) != sign) x = P - x;
            return true;
        }

        static BigInteger[] MakeBase()
        {
            BigInteger gy = Mod(4 * Inv(5));
            BigInteger gx;
            if (!RecoverX(gy, 0, out gx)) throw new InvalidOperationException("ed25519 base point");
            return new BigInteger[] { gx, gy, 1, Mod(gx * gy) };
        }

        static BigInteger[] Add(BigInteger[] p, BigInteger[] q)
        {
            BigInteger a = Mod((p[1] - p[0]) * (q[1] - q[0]));
            BigInteger b = Mod((p[1] + p[0]) * (q[1] + q[0]));
            BigInteger c = Mod(2 * p[3] * q[3] * D);
            BigInteger d = Mod(2 * p[2] * q[2]);
            BigInteger e = b - a, f = d - c, g = d + c, h = b + a;
            return new BigInteger[] { Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h) };
        }

        static BigInteger[] Mul(BigInteger s, BigInteger[] p)
        {
            BigInteger[] q = new BigInteger[] { 0, 1, 1, 0 };
            while (s.Sign > 0)
            {
                if (!s.IsEven) q = Add(q, p);
                p = Add(p, p);
                s >>= 1;
            }
            return q;
        }

        static byte[] Encode(BigInteger[] p)
        {
            BigInteger zi = Inv(p[2]);
            BigInteger x = Mod(p[0] * zi), y = Mod(p[1] * zi);
            return IntLe(y | ((x & 1) << 255), 32);
        }

        static BigInteger[] Decode(byte[] s, int offset)
        {
            BigInteger val = LeInt(s, offset, 32);
            BigInteger y = val & ((BigInteger.One << 255) - 1);
            BigInteger x;
            if (!RecoverX(y, (int)(val >> 255), out x)) return null;
            return new BigInteger[] { x, y, 1, Mod(x * y) };
        }

        static byte[] Sha512(params byte[][] parts)
        {
            using (SHA512 h = SHA512.Create())
            {
                for (int i = 0; i < parts.Length - 1; i++) h.TransformBlock(parts[i], 0, parts[i].Length, null, 0);
                byte[] last = parts[parts.Length - 1];
                h.TransformFinalBlock(last, 0, last.Length);
                return h.Hash;
            }
        }

        /// <summary>True when sig (64 bytes) is a valid signature of msg by public (32 bytes). Never throws.</summary>
        public static bool Verify(byte[] publicKey, byte[] msg, byte[] sig)
        {
            try
            {
                if (publicKey == null || msg == null || sig == null) return false;
                if (sig.Length != 64 || publicKey.Length != 32) return false;
                BigInteger[] a = Decode(publicKey, 0);
                BigInteger[] r = Decode(sig, 0);
                BigInteger s = LeInt(sig, 32, 32);
                if (a == null || r == null || s >= L) return false;
                byte[] rBytes = new byte[32];
                Buffer.BlockCopy(sig, 0, rBytes, 0, 32);
                BigInteger k = BigInteger.Remainder(LeInt(Sha512(rBytes, publicKey, msg), 0, 64), L);
                byte[] left = Encode(Mul(s, G));
                byte[] right = Encode(Add(r, Mul(k, a)));
                return Bytes.Equal(left, right);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    public static class Bytes
    {
        /// <summary>Constant-time comparison of two byte arrays (false when lengths differ).</summary>
        public static bool Equal(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        public static string Hex(byte[] b)
        {
            char[] c = new char[b.Length * 2];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < b.Length; i++) { c[2 * i] = digits[b[i] >> 4]; c[2 * i + 1] = digits[b[i] & 15]; }
            return new string(c);
        }
    }
}
