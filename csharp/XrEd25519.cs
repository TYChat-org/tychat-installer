using System;
using System.Numerics;
using System.Security.Cryptography;

namespace XprEd25519
{
    /// <summary>
    /// Ed25519 签名验证（RFC 8032 §5.1.7）。.NET 10 没有内置 Ed25519，这里用 BigInteger 实现，
    /// 只做 Verify（不做签名/密钥生成）；扩展坐标点运算 + 标量乘。
    /// </summary>
    public static class Ed25519
    {
        private static readonly BigInteger P = (BigInteger.One << 255) - 19;
        private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
        private static readonly BigInteger D = Mod(-121665 * Inv(121666));
        private static readonly BigInteger I = BigInteger.ModPow(2, (P - 1) / 4, P);
        private static readonly Point BasePoint = Decode(GetBasePointBytes());

        private struct Point
        {
            public BigInteger X, Y, Z, T;
        }

        private static byte[] GetBasePointBytes()
        {
            return ToBytes(Mod(4 * Inv(5)));
        }

        private static BigInteger Mod(BigInteger a) { a %= P; return a < 0 ? a + P : a; }
        private static BigInteger Inv(BigInteger a) { return BigInteger.ModPow(Mod(a), P - 2, P); }
        private static BigInteger Pow(BigInteger a, BigInteger e) { return BigInteger.ModPow(Mod(a), e, P); }

        private static byte[] ToBytes(BigInteger v)
        {
            byte[] raw = v.ToByteArray();
            byte[] b = new byte[32];
            Array.Copy(raw, b, Math.Min(32, raw.Length));
            return b;
        }

        private static BigInteger FromBytes(byte[] b, int offset, int length)
        {
            byte[] tmp = new byte[length];
            Array.Copy(b, offset, tmp, 0, length);
            return new BigInteger(tmp, true);
        }

        private static Point Decode(byte[] s, int offset = 0)
        {
            byte[] yb = new byte[32];
            Array.Copy(s, offset, yb, 0, 32);
            bool sign = (yb[31] & 0x80) != 0;
            yb[31] &= 0x7f;
            BigInteger y = new BigInteger(yb, false);
            if (y >= P) return default(Point);
            BigInteger y2 = Mod(y * y);
            BigInteger u = Mod(y2 - 1);
            BigInteger v = Mod(D * y2 + 1);
            BigInteger xx = Mod(u * Inv(v));
            BigInteger x = Pow(xx, (P + 3) / 8);
            if (Mod(x * x - xx) != 0)
            {
                x = Mod(x * I);
                if (Mod(x * x - xx) != 0) return default(Point);
            }
            if (x == 0 && sign) return default(Point);
            if (((x & 1) == 1) != sign) x = P - x;
            if (x >= P) return default(Point);
            return new Point { X = x, Y = y, Z = 1, T = Mod(x * y) };
        }

        private static Point Add(Point p, Point q)
        {
            BigInteger a = Mod((p.Y - p.X) * (q.Y - q.X));
            BigInteger b = Mod((p.Y + p.X) * (q.Y + q.X));
            BigInteger c = Mod(2 * p.T * D * q.T);
            BigInteger d = Mod(2 * p.Z * q.Z);
            BigInteger e = Mod(b - a);
            BigInteger f = Mod(d - c);
            BigInteger g = Mod(d + c);
            BigInteger h = Mod(b + a);
            return new Point
            {
                X = Mod(e * f),
                Y = Mod(g * h),
                Z = Mod(f * g),
                T = Mod(e * h),
            };
        }

        private static Point ScalarMul(BigInteger s, Point p)
        {
            Point q = new Point { X = 0, Y = 1, Z = 1, T = 0 };
            for (int i = 0; i < 256; i++)
            {
                if ((s & 1) == 1) q = Add(q, p);
                p = Add(p, p);
                s >>= 1;
                if (s == 0) break;
            }
            return q;
        }

        private static bool Equal(Point p, Point q)
        {
            return Mod(p.X * q.Z - q.X * p.Z) == 0 && Mod(p.Y * q.Z - q.Y * p.Z) == 0;
        }


        public static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
        {
            if (publicKey == null || message == null || signature == null) return false;
            if (publicKey.Length != 32 || signature.Length != 64) return false;
            Point a = Decode(publicKey);
            if (a.Z == 0) return false;
            Point r = Decode(signature, 0);
            if (r.Z == 0) return false;
            BigInteger s = FromBytes(signature, 32, 32);
            if (s >= L) return false;
            byte[] data = new byte[64 + message.Length];
            Array.Copy(signature, 0, data, 0, 32);
            Array.Copy(publicKey, 0, data, 32, 32);
            Array.Copy(message, 0, data, 64, message.Length);
            byte[] digest = SHA512.HashData(data);
            BigInteger h = FromBytes(digest, 0, 64) % L;
            Point lhs = ScalarMul(s, BasePoint);
            Point rhs = Add(r, ScalarMul(h, a));
            return Equal(lhs, rhs);
        }
    }
}
