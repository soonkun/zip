using System;
using System.IO;
using System.Text;

namespace IntraZip
{
    sealed class ZipReader : ArchiveReader
    {
        sealed class Info
        {
            public int Flags, Method, Disk; public uint Crc, DosTime; public long CSize, USize, Offset;
            public bool Aes; public int AesVersion, AesStrength, AesMethod;
        }

        readonly ConcatStream cs; readonly bool spanned; long delta;

        public ZipReader(ConcatStream cs, bool spanned)
        {
            this.cs = cs; s = cs; this.spanned = spanned; Format = "ZIP";
            Parse();
        }

        long Global(int disk, long off)
        {
            if (spanned && disk >= 0 && disk < cs.SegmentCount) return cs.SegmentStart(disk) + off;
            return off + delta;
        }
        byte[] TryRead(long pos, int n)
        {
            if (pos < 0 || pos + n > s.Length) return null;
            s.Position = pos;
            var b = new byte[n];
            return Bin.ReadFull(s, b, 0, n) == n ? b : null;
        }
        bool SigAt(long pos, uint sig)
        {
            byte[] b = TryRead(pos, 4);
            return b != null && Bin.U32(b, 0) == sig;
        }

        static string MethodName(int m)
        {
            switch (m)
            {
                case 0: return "저장";
                case 8: return "Deflate";
                case 9: return "Deflate64";
                case 12: return "BZip2";
                case 14: return "LZMA";
                default: return "방식 " + m;
            }
        }

        void Parse()
        {
            long len = s.Length;
            if (len < 22) throw new ArchiveException("지원하지 않는 형식이거나 손상된 파일입니다.");
            int tail = (int)Math.Min(len, 65557);
            byte[] buf = TryRead(len - tail, tail);
            int p = -1;
            for (int i = tail - 22; i >= 0; i--)
                if (buf[i] == 0x50 && buf[i + 1] == 0x4b && buf[i + 2] == 5 && buf[i + 3] == 6 && i + 22 + Bin.U16(buf, i + 20) <= tail) { p = i; break; }
            if (p < 0) throw new ArchiveException("지원하지 않는 형식이거나 손상된 파일입니다(ZIP 끝 표식 없음).");
            long eocdPos = len - tail + p;
            int cdDisk = Bin.U16(buf, p + 6);
            long entries = Bin.U16(buf, p + 10), cdSize = Bin.U32(buf, p + 12), cdOff = Bin.U32(buf, p + 16);
            int cl = Bin.U16(buf, p + 20);
            if (cl > 0) { var cb = new byte[cl]; Buffer.BlockCopy(buf, p + 22, cb, 0, cl); Comment = Bin.DecodeName(cb, false); }

            long cdEnd = eocdPos;
            byte[] loc = TryRead(eocdPos - 20, 20);
            if (loc != null && Bin.U32(loc, 0) == 0x07064b50)
            {
                long zpos = Global((int)Bin.U32(loc, 4), Bin.U64(loc, 8));
                byte[] z = TryRead(zpos, 56);
                if (z == null || Bin.U32(z, 0) != 0x06064b50) { zpos = eocdPos - 20 - 56; z = TryRead(zpos, 56); }
                if (z != null && Bin.U32(z, 0) == 0x06064b50)
                {
                    cdDisk = (int)Bin.U32(z, 20); entries = Bin.U64(z, 32); cdSize = Bin.U64(z, 40); cdOff = Bin.U64(z, 48);
                    cdEnd = zpos;
                }
            }
            if (cdSize < 0 || cdSize > int.MaxValue - 64 || cdSize > len) throw new ArchiveException("중앙 디렉터리 크기가 올바르지 않습니다.");

            long cdPos = Global(cdDisk, cdOff);
            if (entries > 0 && !SigAt(cdPos, 0x02014b50))
            {
                long alt = cdEnd - cdSize;
                if (alt >= 0 && SigAt(alt, 0x02014b50))
                {
                    if (!spanned) delta = alt - cdOff;
                    cdPos = alt;
                }
                else throw new ArchiveException("ZIP 중앙 디렉터리를 찾을 수 없습니다(손상 또는 볼륨 누락).");
            }
            byte[] cd = TryRead(cdPos, (int)cdSize);
            if (cd == null) throw new ArchiveException("ZIP 중앙 디렉터리를 읽을 수 없습니다.");

            int q = 0;
            while (q + 46 <= cd.Length && Bin.U32(cd, q) == 0x02014b50)
            {
                var inf = new Info();
                inf.Flags = Bin.U16(cd, q + 8); inf.Method = Bin.U16(cd, q + 10);
                inf.DosTime = (uint)(Bin.U16(cd, q + 12) | (Bin.U16(cd, q + 14) << 16));
                inf.Crc = Bin.U32(cd, q + 16); inf.CSize = Bin.U32(cd, q + 20); inf.USize = Bin.U32(cd, q + 24);
                int nl = Bin.U16(cd, q + 28), el = Bin.U16(cd, q + 30), cml = Bin.U16(cd, q + 32);
                inf.Disk = Bin.U16(cd, q + 34);
                uint extAttr = Bin.U32(cd, q + 38);
                inf.Offset = Bin.U32(cd, q + 42);
                if (q + 46 + nl + el + cml > cd.Length) break;
                var rawName = new byte[nl];
                Buffer.BlockCopy(cd, q + 46, rawName, 0, nl);
                string name = null;

                int x = q + 46 + nl, xe = x + el;
                while (x + 4 <= xe)
                {
                    int id = Bin.U16(cd, x), sz = Bin.U16(cd, x + 2), d = x + 4;
                    if (d + sz > xe) break;
                    if (id == 0x0001)
                    {
                        if (inf.USize == 0xFFFFFFFF && d + 8 <= x + 4 + sz) { inf.USize = Bin.U64(cd, d); d += 8; }
                        if (inf.CSize == 0xFFFFFFFF && d + 8 <= x + 4 + sz) { inf.CSize = Bin.U64(cd, d); d += 8; }
                        if (inf.Offset == 0xFFFFFFFF && d + 8 <= x + 4 + sz) { inf.Offset = Bin.U64(cd, d); d += 8; }
                        if (inf.Disk == 0xFFFF && d + 4 <= x + 4 + sz) inf.Disk = (int)Bin.U32(cd, d);
                    }
                    else if (id == 0x9901 && sz >= 7)
                    {
                        inf.Aes = true; inf.AesVersion = Bin.U16(cd, d); inf.AesStrength = cd[d + 4]; inf.AesMethod = Bin.U16(cd, d + 5);
                    }
                    else if (id == 0x7075 && sz > 5 && (inf.Flags & 0x800) == 0)
                    {
                        name = Bin.DecodeName(Slice(cd, d + 5, sz - 5), true);
                    }
                    x += 4 + sz;
                }
                if (name == null) name = Bin.DecodeName(rawName, (inf.Flags & 0x800) != 0);

                var e = new ArchiveEntry();
                e.Name = name.Replace('\\', '/');
                e.Size = inf.USize; e.PackedSize = inf.CSize; e.Time = Bin.DosTime(inf.DosTime);
                e.IsDir = e.Name.EndsWith("/") || ((extAttr & 0x10) != 0 && inf.USize == 0 && inf.CSize == 0);
                e.Encrypted = (inf.Flags & 1) != 0;
                e.Method = MethodName(inf.Aes ? inf.AesMethod : inf.Method) + (e.Encrypted ? (inf.Aes ? " +AES" : " +암호") : "");
                e.Tag = inf;
                Entries.Add(e);
                q += 46 + nl + el + cml;
            }
            if (Entries.Count == 0 && entries > 0) throw new ArchiveException("ZIP 목록을 읽을 수 없습니다.");
        }

        static byte[] Slice(byte[] b, int off, int n) { var r = new byte[n]; Buffer.BlockCopy(b, off, r, 0, n); return r; }

        public override void ExtractAll(ExtractContext ctx)
        {
            foreach (var e in Entries)
            {
                var entry = e;
                RunEntry(ctx, entry, delegate (CrcWriteStream sink) { ExtractOne(ctx, entry, sink); });
            }
        }

        void ExtractOne(ExtractContext ctx, ArchiveEntry e, CrcWriteStream sink)
        {
            var inf = (Info)e.Tag;
            long hpos = Global(inf.Disk, inf.Offset);
            byte[] lh = TryRead(hpos, 30);
            if (lh == null || Bin.U32(lh, 0) != 0x04034b50) throw new ArchiveException("파일 헤더를 찾을 수 없습니다(손상 또는 볼륨 누락).");
            long data = hpos + 30 + Bin.U16(lh, 26) + Bin.U16(lh, 28);
            long csize = inf.CSize;
            if (data + csize > s.Length) throw new ArchiveException("데이터가 파일 끝을 넘어갑니다(손상 또는 볼륨 누락).");
            int method = inf.Method;
            Stream src; WinZipAes aes = null; CryptoReadStream crs = null;
            bool enc = (inf.Flags & 1) != 0;
            try
            {
                if (!enc) src = new SubStream(s, data, csize);
                else
                {
                    if ((inf.Flags & 0x40) != 0) throw new UnsupportedException("이 ZIP의 '강력한 암호화(PKWARE)' 방식은 지원하지 않습니다.");
                    var pws = Bin.PasswordBytes(ctx.Password ?? "");
                    if (inf.Aes)
                    {
                        if (inf.AesStrength < 1 || inf.AesStrength > 3) throw new ArchiveException("AES 정보가 올바르지 않습니다.");
                        int saltLen = 4 + 4 * inf.AesStrength, keyLen = 8 + 8 * inf.AesStrength;
                        byte[] hd = TryRead(data, saltLen + 2);
                        if (hd == null || csize < saltLen + 12) throw new ArchiveException("AES 데이터가 손상되었습니다.");
                        byte[] salt = Slice(hd, 0, saltLen);
                        foreach (byte[] pw in pws)
                        {
                            var a = new WinZipAes(pw, salt, keyLen);
                            if (a.Verifier[0] == hd[saltLen] && a.Verifier[1] == hd[saltLen + 1]) { aes = a; break; }
                            a.Dispose();
                        }
                        if (aes == null) throw new WrongPasswordException();
                        crs = new CryptoReadStream(new SubStream(s, data + saltLen + 2, csize - saltLen - 12), aes.Decrypt);
                        method = inf.AesMethod;
                    }
                    else
                    {
                        byte[] hd = TryRead(data, 12);
                        if (hd == null || csize < 12) throw new ArchiveException("암호화 헤더가 손상되었습니다.");
                        ZipCryptoKeys keys = null;
                        byte c1 = (byte)(inf.Crc >> 24), c2 = (byte)(inf.DosTime >> 8);
                        foreach (byte[] pw in pws)
                        {
                            var k = new ZipCryptoKeys(pw);
                            byte[] t = Slice(hd, 0, 12);
                            k.Decrypt(t, 0, 12);
                            if (t[11] == c1 || t[11] == c2) { keys = k; break; }
                        }
                        if (keys == null) throw new WrongPasswordException();
                        crs = new CryptoReadStream(new SubStream(s, data + 12, csize - 12), keys.Decrypt);
                    }
                    src = crs;
                }

                try
                {
                    switch (method)
                    {
                        case 0: Codec.Store(src, sink); break;
                        case 8: Codec.Deflate(src, sink); break;
                        case 9: Codec.Deflate64(src, sink); break;
                        case 12: Codec.BZip2(src, sink); break;
                        case 14: Codec.LzmaWithHeader(src, sink, e.Size); break;
                        default: throw new UnsupportedException("지원하지 않는 압축 방식입니다(" + MethodName(method) + ").");
                    }
                    if (sink.Written != e.Size) throw new ArchiveException("풀린 크기가 헤더와 다릅니다(손상된 파일).");
                    bool skipCrc = inf.Aes && inf.AesVersion == 2;
                    if (!skipCrc && sink.Crc != inf.Crc) throw new ArchiveException("CRC 오류: 파일이 손상되었습니다.");
                }
                catch (UnsupportedException) { throw; }
                catch (ArchiveException)
                {
                    // ZipCrypto는 암호 검사가 1바이트뿐이라 틀린 암호가 통과할 수 있다
                    if (enc && !inf.Aes) throw new WrongPasswordException();
                    throw;
                }

                if (aes != null)
                {
                    crs.DrainAll();
                    byte[] mac = TryRead(data + csize - 10, 10);
                    if (mac == null || !Bin.Same(mac, aes.FinishMac())) throw new ArchiveException("AES 인증값이 맞지 않습니다(파일 손상 또는 변조).");
                }
            }
            finally { if (aes != null) aes.Dispose(); }
        }
    }
}
