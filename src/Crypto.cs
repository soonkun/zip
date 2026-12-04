using System;
using System.Security.Cryptography;

namespace IntraZip
{
    /// <summary>전통적인 ZIP 암호(ZipCrypto). 읽기 전용으로만 쓴다.</summary>
    sealed class ZipCryptoKeys
    {
        uint k0 = 0x12345678, k1 = 0x23456789, k2 = 0x34567890;
        public ZipCryptoKeys(byte[] pw) { foreach (byte b in pw) Update(b); }
        void Update(byte c)
        {
            var t = Crc32.Table;
            k0 = t[(k0 ^ c) & 0xff] ^ (k0 >> 8);
            k1 = (k1 + (k0 & 0xff)) * 134775813u + 1;
            k2 = t[(k2 ^ (k1 >> 24)) & 0xff] ^ (k2 >> 8);
        }
        public void Decrypt(byte[] b, int off, int n)
        {
            for (int i = off; i < off + n; i++)
            {
                uint t = k2 | 2;
                byte p = (byte)(b[i] ^ (byte)((t * (t ^ 1)) >> 8));
                b[i] = p;
                Update(p);
            }
        }
    }

    /// <summary>WinZip AES(AE-1/AE-2): PBKDF2-HMAC-SHA1 1000회, AES-CTR, HMAC-SHA1 인증값 10바이트.</summary>
    sealed class WinZipAes : IDisposable
    {
        public readonly byte[] Verifier = new byte[2];
        readonly Aes aes; readonly ICryptoTransform ecb; readonly HMACSHA1 mac;
        readonly byte[] ctr = new byte[4096], ks = new byte[4096];
        int ksPos = 4096; ulong counter = 1;

        public WinZipAes(byte[] pw, byte[] salt, int keyLen)
        {
            byte[] k;
            using (var kdf = new Rfc2898DeriveBytes(pw, salt, 1000)) k = kdf.GetBytes(keyLen * 2 + 2);
            var key = new byte[keyLen]; var mk = new byte[keyLen];
            Buffer.BlockCopy(k, 0, key, 0, keyLen);
            Buffer.BlockCopy(k, keyLen, mk, 0, keyLen);
            Verifier[0] = k[keyLen * 2]; Verifier[1] = k[keyLen * 2 + 1];
            aes = new AesCryptoServiceProvider();
            aes.Mode = CipherMode.ECB; aes.Padding = PaddingMode.None; aes.KeySize = keyLen * 8; aes.Key = key;
            ecb = aes.CreateEncryptor();
            mac = new HMACSHA1(mk);
        }

        void Xor(byte[] b, int off, int n)
        {
            while (n > 0)
            {
                if (ksPos == ks.Length)
                {
                    Array.Clear(ctr, 0, ctr.Length);
                    for (int i = 0; i < ctr.Length; i += 16)
                    {
                        ulong c = counter++;
                        for (int j = 0; j < 8; j++) ctr[i + j] = (byte)(c >> (8 * j));
                    }
                    ecb.TransformBlock(ctr, 0, ctr.Length, ks, 0);
                    ksPos = 0;
                }
                int m = Math.Min(n, ks.Length - ksPos);
                for (int i = 0; i < m; i++) b[off + i] ^= ks[ksPos + i];
                ksPos += m; off += m; n -= m;
            }
        }
        public void Decrypt(byte[] b, int off, int n) { mac.TransformBlock(b, off, n, null, 0); Xor(b, off, n); }
        public void Encrypt(byte[] b, int off, int n) { Xor(b, off, n); mac.TransformBlock(b, off, n, null, 0); }
        public byte[] FinishMac()
        {
            mac.TransformFinalBlock(new byte[0], 0, 0);
            var r = new byte[10];
            Buffer.BlockCopy(mac.Hash, 0, r, 0, 10);
            return r;
        }
        public static byte[] RandomSalt(int n)
        {
            var s = new byte[n];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(s);
            return s;
        }
        public void Dispose() { ecb.Dispose(); aes.Dispose(); mac.Dispose(); }
    }
}
