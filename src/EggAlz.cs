using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IntraZip
{
    /// <summary>EGG(알집) 형식 판독기. 공개된 EGG 규격을 따른다.</summary>
    sealed class EggReader : ArchiveReader
    {
        const uint M_EGG = 0x41474745, M_FILE = 0x0A8590E3, M_BLOCK = 0x02B50C13, M_END = 0x08E28222,
            M_SPLIT = 0x24F5A262, M_SOLID = 0x24E5A060, M_GENC = 0x08D144A8, M_NAME = 0x0A8591AC,
            M_COMMENT = 0x04C63672, M_WIN = 0x2C86950B, M_POSIX = 0x1EE922E5, M_ENC = 0x08D1470F, M_DUMMY = 0x07463307;

        sealed class Block { public int Method; public long USize, CSize, DataPos; public uint Crc; }
        sealed class FileInfoEx
        {
            public readonly List<Block> Blocks = new List<Block>();
            public int EncMethod = -1; public byte[] EncData;
        }

        bool solid;
        readonly List<Block> solidBlocks = new List<Block>();

        public EggReader(Stream stream)
        {
            s = stream; Format = "EGG";
            Parse();
        }

        uint U32() { return Bin.U32(Bin.ReadExact(s, 4), 0); }
        int U8() { return Bin.ReadExact(s, 1)[0]; }

        static bool Known(uint m)
        {
            return m == M_FILE || m == M_BLOCK || m == M_END || m == M_SPLIT || m == M_SOLID || m == M_GENC || m == M_NAME ||
                   m == M_COMMENT || m == M_WIN || m == M_POSIX || m == M_ENC || m == M_DUMMY;
        }
        bool KnownAt(long pos)
        {
            if (pos + 4 > s.Length) return false;
            long save = s.Position;
            s.Position = pos;
            uint m = U32();
            s.Position = save;
            return Known(m);
        }

        /// <summary>부가 필드 공통 형식: 플래그(1) + 크기(2 또는 4) + 데이터.</summary>
        static byte[] Extra(Stream st, out int flag)
        {
            flag = Bin.ReadExact(st, 1)[0];
            long size = (flag & 1) != 0 ? Bin.U32(Bin.ReadExact(st, 4), 0) : (long)Bin.U16(Bin.ReadExact(st, 2), 0);
            if (size > 16 * 1024 * 1024) throw new ArchiveException("EGG 헤더가 손상되었습니다.");
            return Bin.ReadExact(st, (int)size);
        }

        /// <summary>EGG 헤더(+부가 필드)를 읽고 solid/split 여부를 돌려준다. 스트림은 헤더 바로 뒤에 놓인다.</summary>
        static void ReadHeader(Stream st, out bool isSolid, out bool isSplit)
        {
            isSolid = false; isSplit = false;
            byte[] h = Bin.ReadExact(st, 14);
            if (Bin.U32(h, 0) != M_EGG) throw new ArchiveException("EGG 파일이 아닙니다.");
            for (;;)
            {
                uint m = Bin.U32(Bin.ReadExact(st, 4), 0);
                if (m == M_END) return;
                if (!Known(m)) throw new ArchiveException("EGG 헤더가 손상되었습니다.");
                int flag; Extra(st, out flag);
                if (m == M_SOLID) isSolid = true;
                if (m == M_SPLIT) isSplit = true;
            }
        }

        public static long VolumeHeaderLength(string path)
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool a, b;
                ReadHeader(f, out a, out b);
                return f.Position;
            }
        }

        static string MethodName(int m)
        {
            switch (m)
            {
                case 0: return "저장";
                case 1: return "Deflate";
                case 2: return "BZip2";
                case 3: return "AZO";
                case 4: return "LZMA";
                default: return "방식 " + m;
            }
        }

        void Parse()
        {
            bool split;
            ReadHeader(s, out solid, out split);
            var cs = s as ConcatStream;
            if (split && (cs == null || cs.SegmentCount < 2))
                throw new ArchiveException("분할된 EGG입니다. 모든 볼륨(이름.vol1.egg, 이름.vol2.egg ...)을 같은 폴더에 두고 vol1 파일을 여세요.");

            ArchiveEntry cur = null; FileInfoEx curInfo = null;
            while (s.Position + 4 <= s.Length)
            {
                uint m = U32();
                if (m == M_END) break;
                if (m == M_FILE)
                {
                    byte[] fh = Bin.ReadExact(s, 12);
                    cur = new ArchiveEntry(); curInfo = new FileInfoEx();
                    cur.Size = Bin.U64(fh, 4); cur.Tag = curInfo; cur.Name = "";
                    if (cur.Size < 0) throw new ArchiveException("EGG 파일 헤더가 손상되었습니다.");
                    ReadFileExtras(cur, curInfo);
                    Entries.Add(cur);
                }
                else if (m == M_BLOCK)
                {
                    byte[] bh = Bin.ReadExact(s, 14);
                    var b = new Block();
                    b.Method = bh[0]; b.USize = Bin.U32(bh, 2); b.CSize = Bin.U32(bh, 6); b.Crc = Bin.U32(bh, 10);
                    for (;;)
                    {
                        long p = s.Position;
                        uint x = U32();
                        if (x == M_END) break;
                        if (Known(x) && x != M_FILE && x != M_BLOCK) { int fl; Extra(s, out fl); continue; }
                        s.Position = p; break;
                    }
                    b.DataPos = s.Position;
                    if (b.DataPos + b.CSize > s.Length) throw new ArchiveException("EGG 데이터가 파일 끝을 넘어갑니다(손상 또는 볼륨 누락).");
                    s.Position = b.DataPos + b.CSize;
                    if (solid) solidBlocks.Add(b);
                    else
                    {
                        if (curInfo == null) throw new ArchiveException("EGG 구조가 올바르지 않습니다.");
                        curInfo.Blocks.Add(b);
                        cur.PackedSize += b.CSize;
                        if (cur.Method.Length == 0 || cur.Method.StartsWith("+")) cur.Method = MethodName(b.Method) + cur.Method;
                    }
                }
                else if (m == M_COMMENT || m == M_DUMMY || m == M_GENC || m == M_SPLIT || m == M_SOLID)
                {
                    int fl; byte[] d = Extra(s, out fl);
                    if (m == M_COMMENT && (fl & 0x04) == 0) Comment = Encoding.UTF8.GetString(d);
                }
                else
                {
                    if (Entries.Count == 0) throw new ArchiveException("EGG 구조를 이해할 수 없습니다.");
                    break;
                }
            }
            if (solid)
            {
                var names = new List<string>();
                foreach (var b in solidBlocks) { string n = MethodName(b.Method); if (!names.Contains(n)) names.Add(n); }
                string mn = string.Join("/", names.ToArray()) + " (솔리드)";
                foreach (var e in Entries) if (!e.IsDir) e.Method = mn + e.Method;
            }
        }

        void ReadFileExtras(ArchiveEntry e, FileInfoEx info)
        {
            for (;;)
            {
                uint m = U32();
                if (m == M_END) return;
                if (m == M_NAME) { ReadName(e); continue; }
                if (!Known(m) || m == M_FILE || m == M_BLOCK) throw new ArchiveException("EGG 파일 헤더가 손상되었습니다.");
                int flag; byte[] d = Extra(s, out flag);
                if (m == M_WIN && d.Length >= 9)
                {
                    try { e.Time = DateTime.FromFileTime(Bin.U64(d, 0)); } catch { }
                    if ((d[8] & 0x80) != 0) e.IsDir = true;
                }
                else if (m == M_POSIX && d.Length >= 20)
                {
                    if ((Bin.U32(d, 0) & 0xF000) == 0x4000) e.IsDir = true;
                    try { e.Time = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Bin.U64(d, 12)).ToLocalTime(); } catch { }
                }
                else if (m == M_ENC && d.Length >= 1)
                {
                    info.EncMethod = d[0]; info.EncData = d; e.Encrypted = true;
                    e.Method += d[0] == 0 ? "+암호" : (d[0] == 1 || d[0] == 2 ? "+AES" : "+LEA");
                }
            }
        }

        void ReadName(ArchiveEntry e)
        {
            int flag = U8();
            int size = (flag & 1) != 0 ? (int)U32() : Bin.U16(Bin.ReadExact(s, 2), 0);
            int pre = ((flag & 0x08) != 0 ? 2 : 0) + ((flag & 0x10) != 0 ? 4 : 0);
            long dataPos = s.Position;
            // 로케일/상위 경로 ID가 크기에 포함되는지는 뒤따르는 표식으로 판단한다
            bool included = pre == 0 || (size >= pre && KnownAt(dataPos + size));
            byte[] head = Bin.ReadExact(s, pre);
            byte[] raw = Bin.ReadExact(s, included ? size - pre : size);
            if ((flag & 0x04) != 0) { e.Name = "(암호화된 이름)"; return; }
            if ((flag & 0x08) != 0)
            {
                Encoding enc;
                try { enc = Encoding.GetEncoding(Bin.U16(head, 0)); } catch { enc = Bin.Kr; }
                e.Name = enc.GetString(raw);
            }
            else e.Name = Bin.DecodeName(raw, true);
            e.Name = e.Name.Replace('\\', '/');
            if (e.Name.EndsWith("/")) e.IsDir = true;
        }

        static void DecodeBlock(Block b, Stream src, Stream dst)
        {
            switch (b.Method)
            {
                case 0: Codec.Store(src, dst); break;
                case 1: Codec.Deflate(src, dst); break;
                case 2: Codec.BZip2(src, dst); break;
                case 3: throw new UnsupportedException("EGG의 AZO 압축 방식은 지원하지 않습니다.");
                case 4: Codec.LzmaWithHeader(src, dst, b.USize); break;
                default: throw new UnsupportedException("지원하지 않는 EGG 압축 방식입니다(" + b.Method + ").");
            }
        }

        public override void ExtractAll(ExtractContext ctx)
        {
            if (solid) { ExtractSolid(ctx); return; }
            foreach (var e in Entries)
            {
                var entry = e;
                RunEntry(ctx, entry, delegate (CrcWriteStream sink) { ExtractOne(ctx, entry, sink); });
            }
        }

        static byte[] Slice(byte[] b, int off, int n)
        {
            if (off + n > b.Length) throw new ArchiveException("EGG 암호화 헤더가 손상되었습니다.");
            var r = new byte[n]; Buffer.BlockCopy(b, off, r, 0, n); return r;
        }

        void ExtractOne(ExtractContext ctx, ArchiveEntry e, CrcWriteStream sink)
        {
            var info = (FileInfoEx)e.Tag;
            Action<byte[], int, int> transform = null; WinZipAes aes = null;
            bool enc = info.EncMethod >= 0;
            try
            {
                if (enc)
                {
                    var pws = Bin.PasswordBytes(ctx.Password ?? "");
                    byte[] d = info.EncData;
                    if (info.EncMethod == 0)
                    {
                        // 검증값 12바이트 + CRC 4바이트
                        byte[] verify = Slice(d, 1, 12); uint crc = Bin.U32(Slice(d, 13, 4), 0);
                        ZipCryptoKeys keys = null;
                        foreach (byte[] pw in pws)
                        {
                            var k = new ZipCryptoKeys(pw);
                            byte[] t = (byte[])verify.Clone();
                            k.Decrypt(t, 0, 12);
                            if (t[11] == (byte)(crc >> 24)) { keys = k; break; }
                        }
                        if (keys == null)
                        {
                            // 검증 규칙이 다를 가능성에 대비해 첫 후보로 시도하고 CRC로 판정한다
                            keys = new ZipCryptoKeys(pws[0]);
                            byte[] t = (byte[])verify.Clone();
                            keys.Decrypt(t, 0, 12);
                        }
                        transform = keys.Decrypt;
                    }
                    else if (info.EncMethod == 1 || info.EncMethod == 2)
                    {
                        int saltLen = info.EncMethod == 1 ? 8 : 16, keyLen = info.EncMethod == 1 ? 16 : 32;
                        byte[] salt = Slice(d, 1, saltLen), pv = Slice(d, 1 + saltLen, 2);
                        foreach (byte[] pw in pws)
                        {
                            var a = new WinZipAes(pw, salt, keyLen);
                            if (a.Verifier[0] == pv[0] && a.Verifier[1] == pv[1]) { aes = a; break; }
                            a.Dispose();
                        }
                        if (aes == null) throw new WrongPasswordException();
                        transform = aes.Decrypt;
                    }
                    else throw new UnsupportedException("EGG의 LEA 암호화는 지원하지 않습니다.");
                }

                try
                {
                    foreach (var b in info.Blocks)
                    {
                        Stream src = new SubStream(s, b.DataPos, b.CSize);
                        CryptoReadStream crs = null;
                        if (transform != null) { crs = new CryptoReadStream(src, transform); src = crs; }
                        var bs = new CrcWriteStream(sink, null);
                        bs.Limit = b.USize;
                        DecodeBlock(b, src, bs);
                        if (crs != null) crs.DrainAll();
                        if (bs.Written != b.USize) throw new ArchiveException("풀린 크기가 헤더와 다릅니다(손상된 파일).");
                        if (bs.Crc != b.Crc) throw new ArchiveException("CRC 오류: 파일이 손상되었습니다.");
                    }
                    if (sink.Written != e.Size) throw new ArchiveException("풀린 크기가 헤더와 다릅니다(손상된 파일).");
                }
                catch (UnsupportedException) { throw; }
                catch (ArchiveException) { if (enc) throw new WrongPasswordException(); throw; }
            }
            finally { if (aes != null) aes.Dispose(); }
        }

        /// <summary>솔리드: 모든 블록을 이어 푼 결과를 파일 크기대로 순서대로 나눈다.</summary>
        sealed class SolidSink : WriteOnlyStream
        {
            readonly ExtractContext ctx; readonly List<ArchiveEntry> files; int idx = -1;
            Stream cur; long remain; ArchiveEntry curEntry;
            public SolidSink(ExtractContext ctx, List<ArchiveEntry> files) { this.ctx = ctx; this.files = files; }

            bool Advance()
            {
                while (remain == 0)
                {
                    if (curEntry != null) { ctx.CloseOutput(curEntry, null, false); curEntry = null; cur = null; }
                    idx++;
                    if (idx >= files.Count) return false;
                    var e = files[idx];
                    ctx.Job.Current = e.Name;
                    if (e.IsDir) { ctx.MakeDir(e); continue; }
                    cur = ctx.OpenOutput(e);
                    curEntry = e; remain = e.Size;
                }
                return true;
            }
            public override void Write(byte[] b, int o, int n)
            {
                while (n > 0)
                {
                    if (!Advance()) throw new ArchiveException("EGG 데이터가 파일 목록보다 깁니다.");
                    int m = (int)Math.Min(n, remain);
                    if (cur != null) cur.Write(b, o, m);
                    ctx.Job.Add(m);
                    o += m; n -= m; remain -= m;
                }
            }
            public void Finish()
            {
                if (remain > 0) { Fail("EGG 데이터가 부족합니다(손상된 파일)."); return; }
                Advance();
            }
            public void Fail(string msg)
            {
                if (curEntry != null) { ctx.CloseOutput(curEntry, msg, false); curEntry = null; }
                for (int i = idx + 1; i < files.Count; i++) if (!files[i].IsDir) ctx.Errors.Add(files[i].Name + ": " + msg);
            }
            public void Discard() { if (curEntry != null) { ctx.CloseOutput(curEntry, null, true); curEntry = null; } }
        }

        void ExtractSolid(ExtractContext ctx)
        {
            foreach (var e in Entries) if (e.Encrypted) throw new UnsupportedException("암호가 걸린 솔리드 EGG는 지원하지 않습니다.");
            var sink = new SolidSink(ctx, Entries);
            try
            {
                foreach (var b in solidBlocks)
                {
                    var bs = new CrcWriteStream(sink, null);
                    DecodeBlock(b, new SubStream(s, b.DataPos, b.CSize), bs);
                    if (bs.Written != b.USize || bs.Crc != b.Crc) throw new ArchiveException("CRC 오류: 파일이 손상되었습니다.");
                }
                sink.Finish();
            }
            catch (OperationCanceledException) { sink.Discard(); throw; }
            catch (Exception ex) { sink.Fail(ex.Message); }
        }
    }

    /// <summary>ALZ(구형 알집) 형식 판독기.</summary>
    sealed class AlzReader : ArchiveReader
    {
        sealed class Info { public int Method; public long DataPos, CSize; public uint Crc; public bool Enc; }

        public AlzReader(Stream stream)
        {
            s = stream; Format = "ALZ";
            Parse();
        }

        void Parse()
        {
            Bin.ReadExact(s, 8);
            while (s.Position + 4 <= s.Length)
            {
                uint m = Bin.U32(Bin.ReadExact(s, 4), 0);
                if (m != 0x015A4C42) break;   // 파일 헤더가 아니면(중앙 디렉터리 등) 끝
                byte[] h = Bin.ReadExact(s, 9);
                int nameLen = Bin.U16(h, 0); int attr = h[2]; uint dos = Bin.U32(h, 3); int desc = h[7];
                int bl = desc >> 4;
                var inf = new Info(); var e = new ArchiveEntry();
                if (bl != 0)
                {
                    if (bl != 1 && bl != 2 && bl != 4 && bl != 8) throw new ArchiveException("ALZ 헤더가 손상되었습니다.");
                    byte[] f = Bin.ReadExact(s, 6 + bl * 2);
                    inf.Method = f[0]; inf.Crc = Bin.U32(f, 2);
                    inf.CSize = Num(f, 6, bl); e.Size = Num(f, 6 + bl, bl);
                    if (inf.CSize < 0 || e.Size < 0) throw new ArchiveException("ALZ 헤더가 손상되었습니다.");
                }
                e.Name = Bin.Kr.GetString(Bin.ReadExact(s, nameLen)).Replace('\\', '/');
                inf.Enc = (desc & 1) != 0;
                inf.DataPos = s.Position;
                if (inf.DataPos + inf.CSize > s.Length) throw new ArchiveException("ALZ 데이터가 파일 끝을 넘어갑니다(손상 또는 분할 볼륨).");
                s.Position = inf.DataPos + inf.CSize;
                e.PackedSize = inf.CSize; e.Time = Bin.DosTime(dos);
                e.IsDir = (attr & 0x10) != 0 || e.Name.EndsWith("/");
                e.Encrypted = inf.Enc && !e.IsDir;
                e.Method = (inf.Method == 0 ? "저장" : inf.Method == 1 ? "BZip2(ALZ)" : inf.Method == 2 ? "Deflate" : "방식 " + inf.Method) + (e.Encrypted ? " +암호" : "");
                e.Tag = inf;
                Entries.Add(e);
            }
            if (Entries.Count == 0) throw new ArchiveException("ALZ 목록을 읽을 수 없습니다.");
        }

        static long Num(byte[] b, int off, int n)
        {
            long v = 0;
            for (int i = 0; i < n; i++) v |= (long)b[off + i] << (8 * i);
            return v;
        }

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
            Stream src;
            if (inf.Enc)
            {
                if (inf.CSize < 12) throw new ArchiveException("ALZ 암호화 헤더가 손상되었습니다.");
                s.Position = inf.DataPos;
                byte[] hd = Bin.ReadExact(s, 12);
                var pws = Bin.PasswordBytes(ctx.Password ?? "");
                ZipCryptoKeys keys = null;
                foreach (byte[] pw in pws)
                {
                    var k = new ZipCryptoKeys(pw);
                    byte[] t = (byte[])hd.Clone();
                    k.Decrypt(t, 0, 12);
                    if (t[11] == (byte)(inf.Crc >> 24)) { keys = k; break; }
                }
                if (keys == null) { keys = new ZipCryptoKeys(pws[0]); byte[] t = (byte[])hd.Clone(); keys.Decrypt(t, 0, 12); }
                src = new CryptoReadStream(new SubStream(s, inf.DataPos + 12, inf.CSize - 12), keys.Decrypt);
            }
            else src = new SubStream(s, inf.DataPos, inf.CSize);
            try
            {
                if (inf.Method == 0) Codec.Store(src, sink);
                else if (inf.Method == 2) Codec.Deflate(src, sink);
                else if (inf.Method == 1) throw new UnsupportedException("ALZ의 변형 BZip2 압축 방식은 지원하지 않습니다.");
                else throw new UnsupportedException("지원하지 않는 ALZ 압축 방식입니다(" + inf.Method + ").");
                if (sink.Written != e.Size) throw new ArchiveException("풀린 크기가 헤더와 다릅니다(손상된 파일).");
                if (sink.Crc != inf.Crc) throw new ArchiveException("CRC 오류: 파일이 손상되었습니다.");
            }
            catch (UnsupportedException) { throw; }
            catch (ArchiveException) { if (inf.Enc) throw new WrongPasswordException(); throw; }
        }
    }
}
