using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Hn.Persistence;

/// <summary>
/// W5 更新清单 Ed25519 验签（纯 C#，.NET 运行库暂未提供公开 Ed25519 API；与 Python updater 的 raw 32-byte 公钥 / 64-byte 签名、
/// 对原始 canonical payload 字节验签协议兼容）。实现 RFC 8032 Verify：
///   · 公钥/签名按 RFC 编码（32/64 字节，小端）；S &lt; L；拒绝非规范 y 坐标/无效曲线点；
///   · k = SHA-512(R || A || message) mod L；验证 [S]B == R + [k]A（压缩编码与签名前 32 字节固定时间比较）；
///   · 曲线运算用仿射 twisted Edwards (a=-1) 公式，仅验证不签名，私钥不入库；异常一律返回 false 不抛。
/// </summary>
public static class Ed25519
{
    private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger L = BigInteger.Pow(2, 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D;
    private static readonly BigInteger SqrtM;
    private static readonly BigInteger BaseX = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202");
    private static readonly BigInteger BaseY = BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960");
    private static readonly Point BasePoint;
    private static readonly Point Identity = new(BigInteger.Zero, BigInteger.One, true);

    private readonly record struct Point(BigInteger X, BigInteger Y, bool IsIdentity);

    static Ed25519()
    {
        D = Mod(-121665 * Inv(121666));
        SqrtM = PowMod(2, (P - 1) / 4);
        BasePoint = new Point(BaseX, BaseY, false);
    }

    private static BigInteger Mod(BigInteger value)
    {
        var result = value % P;
        return result.Sign < 0 ? result + P : result;
    }

    private static BigInteger Inv(BigInteger value) => PowMod(Mod(value), P - 2);

    private static BigInteger PowMod(BigInteger value, BigInteger exponent)
    {
        var result = BigInteger.One;
        var b = Mod(value);
        var e = exponent;
        while (e > 0)
        {
            if (!e.IsEven) result = (result * b) % P;
            b = (b * b) % P;
            e >>= 1;
        }

        return result;
    }

    /// <summary>twisted Edwards a=-1 仿射加法/倍点统一公式：x=(x1y2+y1x2)/(1+d x1x2y1y2), y=(y1y2+x1x2)/(1-d x1x2y1y2)。</summary>
    private static Point Add(Point p, Point q)
    {
        if (p.IsIdentity) return q;
        if (q.IsIdentity) return p;
        var x1y2 = Mod(p.X * q.Y);
        var y1x2 = Mod(p.Y * q.X);
        var y1y2 = Mod(p.Y * q.Y);
        var x1x2 = Mod(p.X * q.X);
        var dTerm = Mod(D * Mod(x1y2 * y1x2));
        var denX = Mod(1 + dTerm);
        var denY = Mod(1 - dTerm);
        if (denX.IsZero || denY.IsZero) return Identity;
        return new Point(Mod(Mod(x1y2 + y1x2) * Inv(denX)), Mod(Mod(y1y2 + x1x2) * Inv(denY)), false);
    }

    private static Point ScalarMul(Point p, BigInteger scalar)
    {
        var result = Identity;
        var addend = p;
        var e = scalar;
        while (e > 0)
        {
            if (!e.IsEven) result = Add(result, addend);
            addend = Add(addend, addend);
            e >>= 1;
        }

        return result;
    }

    private static bool DecodePoint(byte[] bytes, out Point point)
    {
        point = default;
        if (bytes.Length != 32) return false;
        var copy = (byte[])bytes.Clone();
        var sign = copy[31] >> 7;
        copy[31] &= 0x7F;
        var y = new BigInteger(copy, isUnsigned: true, isBigEndian: false);
        if (y >= P) return false;
        var y2 = (y * y) % P;
        var u = Mod(y2 - 1);
        var v = Mod(D * y2 + 1);
        var x2 = (u * Inv(v)) % P;
        var x = PowMod(x2, (P + 3) / 8);
        if ((x * x) % P != x2)
        {
            x = Mod(x * SqrtM);
            if ((x * x) % P != x2) return false;
        }

        if ((int)(x & 1) != sign) x = Mod(-x);
        if (x.IsZero && sign == 1) return false;
        point = new Point(x, y, false);
        return true;
    }

    private static byte[] Compress(Point p)
    {
        var x = p.IsIdentity ? BigInteger.Zero : p.X;
        var y = p.IsIdentity ? BigInteger.One : p.Y;
        var bytes = y.ToByteArray(isUnsigned: true, isBigEndian: false);
        var result = new byte[32];
        Array.Copy(bytes, result, Math.Min(32, bytes.Length));
        if (!x.IsEven) result[31] |= 0x80;
        return result;
    }

    public static bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> publicKey)
    {
        try
        {
            if (signature.Length != 64 || publicKey.Length != 32) return false;
            var rBytes = signature[..32].ToArray();
            var sBytes = signature[32..].ToArray();
            var s = new BigInteger(sBytes, isUnsigned: true, isBigEndian: false);
            if (s >= L) return false;
            var publicKeyBytes = publicKey.ToArray();
            if (!DecodePoint(publicKeyBytes, out var a)) return false;
            if (!DecodePoint(rBytes, out var r)) return false;

            byte[] hash;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
            {
                sha.AppendData(rBytes);
                sha.AppendData(publicKeyBytes);
                sha.AppendData(message);
                hash = sha.GetHashAndReset();
            }

            var k = new BigInteger(hash, isUnsigned: true, isBigEndian: false) % L;
            var lhs = ScalarMul(BasePoint, s);
            var rhs = Add(r, ScalarMul(a, k));
            var compressedLhs = Compress(lhs);
            var compressedRhs = Compress(rhs);
            if (!CryptographicOperations.FixedTimeEquals(Compress(r), rBytes)) return false; // R 必须规范编码
            return CryptographicOperations.FixedTimeEquals(compressedLhs, compressedRhs);
        }
        catch (Exception exception) when (exception is FormatException or OverflowException or ArgumentException or CryptographicException)
        {
            return false;
        }
    }

    public static bool VerifyBase64(string message, string signatureBase64, string publicKeyBase64)
    {
        try
        {
            var signature = Convert.FromBase64String(signatureBase64);
            var publicKey = Convert.FromBase64String(publicKeyBase64);
            return Verify(Encoding.UTF8.GetBytes(message), signature, publicKey);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
