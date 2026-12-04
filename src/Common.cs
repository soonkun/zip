using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace IntraZip
{
    class ArchiveException : Exception { public ArchiveException(string m) : base(m) { } }
    class UnsupportedException : ArchiveException { public UnsupportedException(string m) : base(m) { } }
    class WrongPasswordException : ArchiveException { public WrongPasswordException() : base("암호가 올바르지 않습니다.") { } }

    /// <summary>작업 진행 상태(진행률, 취소, 암호 입력 요청)를 UI와 공유한다.</summary>
    class Job
    {
        public volatile bool Cancel;
        public long Done, Total;
        public volatile string Current = "";
        public Func<bool, string> PasswordPrompt;   // 인자: 직전 암호가 틀렸는지 여부
        public List<string> Warnings = new List<string>();

        public void Add(long n)
        {
            Interlocked.Add(ref Done, n);
            if (Cancel) throw new OperationCanceledException();
        }
    }

    static class Crc32
    {
        public static readonly uint[] Table = Make();
        static uint[] Make()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }
        public static uint Update(uint crc, byte[] b, int off, int n)
        {
            uint c = ~crc; var t = Table;
            for (int i = 0; i < n; i++) c = t[(c ^ b[off + i]) & 0xff] ^ (c >> 8);
            return ~c;
        }
    }

    static class Bin
    {
        public static int ReadFull(Stream s, byte[] b, int off, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, off + got, n - got);
                if (r <= 0) break;
                got += r;
            }
            return got;
        }
        public static byte[] ReadExact(Stream s, int n)
        {
            if (n < 0) throw new ArchiveException("잘못된 길이 값입니다.");
            var b = new byte[n];
            if (ReadFull(s, b, 0, n) != n) throw new ArchiveException("파일이 예상보다 일찍 끝났습니다(손상 또는 볼륨 누락).");
            return b;
        }
        public static int U16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
        public static uint U32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
        public static long U64(byte[] b, int o) { return (long)((ulong)U32(b, o) | ((ulong)U32(b, o + 4) << 32)); }
        public static void W16(byte[] b, int o, int v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        public static void W32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        public static void W64(byte[] b, int o, long v) { W32(b, o, (uint)v); W32(b, o + 4, (uint)((ulong)v >> 32)); }

        public static DateTime? DosTime(uint dt)
        {
            try
            {
                uint time = dt & 0xFFFF, date = dt >> 16;
                if (date == 0) return null;
                return new DateTime((int)((date >> 9) & 0x7f) + 1980, (int)((date >> 5) & 0xf), (int)(date & 0x1f),
                    (int)((time >> 11) & 0x1f), (int)((time >> 5) & 0x3f), (int)Math.Min(59, (time & 0x1f) * 2));
            }
            catch { return null; }
        }
        public static uint ToDos(DateTime t)
        {
            if (t.Year < 1980) t = new DateTime(1980, 1, 1);
            if (t.Year > 2107) t = new DateTime(2107, 12, 31);
            uint date = (uint)(((t.Year - 1980) << 9) | (t.Month << 5) | t.Day);
            uint time = (uint)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));
            return (date << 16) | time;
        }

        static Encoding kr;
        public static Encoding Kr
        {
            get
            {
                if (kr == null) { try { kr = Encoding.GetEncoding(949); } catch { kr = Encoding.Default; } }
                return kr;
            }
        }
        static readonly Encoding strictUtf8 = new UTF8Encoding(false, true);

        /// <summary>UTF-8 표시가 없는 이름: 유효한 UTF-8이면 UTF-8, 아니면 CP949로 해석.</summary>
        public static string DecodeName(byte[] raw, bool utf8)
        {
            if (!utf8)
            {
                try { return Normalize(strictUtf8.GetString(raw)); }
                catch { return Kr.GetString(raw); }
            }
            return Normalize(Encoding.UTF8.GetString(raw));
        }
        static string Normalize(string s)
        {
            try { return s.Normalize(NormalizationForm.FormC); } catch { return s; }   // 맥에서 만든 자소 분리 이름 보정
        }

        public static List<byte[]> PasswordBytes(string pw)
        {
            var l = new List<byte[]>();
            byte[] a = Encoding.UTF8.GetBytes(pw);
            l.Add(a);
            byte[] b = Kr.GetBytes(pw);
            if (!Same(a, b)) l.Add(b);
            return l;
        }
        public static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        public static string FormatSize(long n)
        {
            if (n < 1024) return n + " B";
            double v = n; string[] u = { "KB", "MB", "GB", "TB" }; int i = -1;
            do { v /= 1024; i++; } while (v >= 1024 && i < u.Length - 1);
            return v.ToString(v >= 100 ? "0" : "0.0") + " " + u[i];
        }

        /// <summary>"100m", "1.5g", "700k" 형식. 단위가 없으면 MB.</summary>
        public static long ParseSize(string text)
        {
            string s = text.Trim().ToLowerInvariant();
            int paren = s.IndexOf('(');
            if (paren >= 0) s = s.Substring(0, paren).Trim();
            if (s.EndsWith("b")) s = s.Substring(0, s.Length - 1);
            double mul = 1024.0 * 1024;
            if (s.EndsWith("k")) { mul = 1024; s = s.Substring(0, s.Length - 1); }
            else if (s.EndsWith("m")) { s = s.Substring(0, s.Length - 1); }
            else if (s.EndsWith("g")) { mul = 1024.0 * 1024 * 1024; s = s.Substring(0, s.Length - 1); }
            double v;
            if (!double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) || v <= 0)
                throw new ArchiveException("크기 값을 이해할 수 없습니다: " + text);
            return (long)(v * mul);
        }
    }

    abstract class ReadOnlyStream : Stream
    {
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int n) { throw new NotSupportedException(); }
    }

    abstract class WriteOnlyStream : Stream
    {
        public override bool CanRead { get { return false; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return true; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int n) { throw new NotSupportedException(); }
    }

    /// <summary>쓰면서 CRC와 길이를 계산하고 진행률을 보고한다. inner가 null이면 버린다.</summary>
    sealed class CrcWriteStream : WriteOnlyStream
    {
        readonly Stream inner; readonly Job job;
        public uint Crc; public long Written;
        public long Limit = -1;   // 헤더에 적힌 크기보다 많이 풀리면 중단(압축 폭탄 방지)
        public CrcWriteStream(Stream inner, Job job) { this.inner = inner; this.job = job; }
        public override void Write(byte[] b, int o, int n)
        {
            if (Limit >= 0 && Written + n > Limit) throw new ArchiveException("헤더에 기록된 크기보다 많은 데이터가 나왔습니다(손상된 파일).");
            if (inner != null) inner.Write(b, o, n);
            Crc = Crc32.Update(Crc, b, o, n);
            Written += n;
            if (job != null) job.Add(n);
        }
    }

    /// <summary>기반 스트림의 일부 구간만 읽는다.</summary>
    sealed class SubStream : ReadOnlyStream
    {
        readonly Stream b; readonly long start, len; long pos;
        public SubStream(Stream b, long start, long len) { this.b = b; this.start = start; this.len = Math.Max(0, len); }
        public override int Read(byte[] buf, int off, int n)
        {
            if (pos >= len) return 0;
            if (n > len - pos) n = (int)(len - pos);
            b.Position = start + pos;
            int r = b.Read(buf, off, n);
            pos += r;
            return r;
        }
        public void Drain()
        {
            pos = len;
        }
    }

    /// <summary>읽은 데이터에 변환(복호화)을 적용한다.</summary>
    sealed class CryptoReadStream : ReadOnlyStream
    {
        readonly Stream inner; readonly Action<byte[], int, int> f;
        public CryptoReadStream(Stream inner, Action<byte[], int, int> f) { this.inner = inner; this.f = f; }
        public override int Read(byte[] b, int o, int n)
        {
            int r = inner.Read(b, o, n);
            if (r > 0) f(b, o, r);
            return r;
        }
        public void DrainAll()
        {
            var t = new byte[8192];
            while (Read(t, 0, t.Length) > 0) { }
        }
    }

    sealed class CryptoWriteStream : WriteOnlyStream
    {
        readonly Stream inner; readonly Action<byte[], int, int> f; readonly byte[] tmp = new byte[65536];
        public CryptoWriteStream(Stream inner, Action<byte[], int, int> f) { this.inner = inner; this.f = f; }
        public override void Write(byte[] b, int o, int n)
        {
            while (n > 0)
            {
                int m = Math.Min(n, tmp.Length);
                Buffer.BlockCopy(b, o, tmp, 0, m);
                f(tmp, 0, m);
                inner.Write(tmp, 0, m);
                o += m; n -= m;
            }
        }
    }
}
