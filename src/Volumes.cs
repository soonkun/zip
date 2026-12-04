using System;
using System.Collections.Generic;
using System.IO;

namespace IntraZip
{
    sealed class Segment
    {
        public string Path; public long Offset, Length, Start;
        public Segment(string path, long offset, long length) { Path = path; Offset = offset; Length = length; }
    }

    /// <summary>여러 볼륨 파일을 하나의 연속된 읽기 전용 스트림으로 보여준다.</summary>
    sealed class ConcatStream : Stream
    {
        readonly List<Segment> segs; readonly long length; long pos;
        FileStream cur; int curIdx = -1;

        public ConcatStream(List<Segment> s)
        {
            segs = s; long st = 0;
            foreach (var g in segs) { g.Start = st; st += g.Length; }
            length = st;
        }
        public int SegmentCount { get { return segs.Count; } }
        public long SegmentStart(int i) { return segs[i].Start; }
        public List<string> Files { get { var l = new List<string>(); foreach (var g in segs) l.Add(g.Path); return l; } }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return length; } }
        public override long Position { get { return pos; } set { pos = value; } }
        public override void Flush() { }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int n) { throw new NotSupportedException(); }
        public override long Seek(long o, SeekOrigin so)
        {
            if (so == SeekOrigin.Begin) pos = o; else if (so == SeekOrigin.Current) pos += o; else pos = length + o;
            return pos;
        }

        int Find(long p)
        {
            if (curIdx >= 0 && p >= segs[curIdx].Start && p < segs[curIdx].Start + segs[curIdx].Length) return curIdx;
            int lo = 0, hi = segs.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (segs[mid].Start <= p) lo = mid; else hi = mid - 1;
            }
            return lo;
        }

        public override int Read(byte[] buf, int off, int n)
        {
            if (pos < 0) throw new IOException("잘못된 위치입니다.");
            if (pos >= length || n <= 0) return 0;
            int idx = Find(pos);
            while (segs[idx].Length == 0 || pos >= segs[idx].Start + segs[idx].Length) idx++;
            var g = segs[idx];
            if (idx != curIdx)
            {
                if (cur != null) cur.Dispose();
                cur = new FileStream(g.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
                curIdx = idx;
            }
            long inSeg = pos - g.Start;
            long target = g.Offset + inSeg;
            if (cur.Position != target) cur.Position = target;
            if (n > g.Length - inSeg) n = (int)(g.Length - inSeg);
            int r = cur.Read(buf, off, n);
            if (r <= 0) throw new IOException("볼륨 파일을 읽을 수 없습니다: " + g.Path);
            pos += r;
            return r;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && cur != null) { cur.Dispose(); cur = null; curIdx = -1; }
            base.Dispose(disposing);
        }
    }

    /// <summary>일정 크기마다 다음 파일(.001, .002 ...)로 넘어가며 쓰는 스트림. 이미 쓴 위치를 고쳐 쓸 수 있다.</summary>
    sealed class VolumeWriter : WriteOnlyStream
    {
        readonly string basePath; readonly long volSize; readonly bool split;
        readonly List<string> files = new List<string>();
        FileStream cur; long curLen; long total;

        public VolumeWriter(string basePath, long volSize)
        {
            this.basePath = basePath; this.volSize = volSize; split = volSize > 0;
        }
        public long Total { get { return total; } }
        public List<string> Files { get { return files; } }
        public static string VolumeName(string basePath, int index) { return basePath + "." + (index + 1).ToString("000"); }

        void Next()
        {
            if (cur != null) cur.Dispose();
            string p = split ? VolumeName(basePath, files.Count) : basePath;
            cur = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            files.Add(p); curLen = 0;
        }

        public override void Write(byte[] b, int off, int n)
        {
            while (n > 0)
            {
                if (cur == null || (split && curLen >= volSize)) Next();
                int m = n;
                if (split && m > volSize - curLen) m = (int)(volSize - curLen);
                cur.Write(b, off, m);
                curLen += m; total += m; off += m; n -= m;
            }
        }

        public void PatchAt(long pos, byte[] data)
        {
            int off = 0;
            while (off < data.Length)
            {
                int vi = split ? (int)(pos / volSize) : 0;
                long inVol = split ? pos % volSize : pos;
                int m = data.Length - off;
                if (split && m > volSize - inVol) m = (int)(volSize - inVol);
                if (vi == files.Count - 1)
                {
                    long save = cur.Position;
                    cur.Position = inVol; cur.Write(data, off, m); cur.Position = save;
                }
                else
                {
                    using (var f = new FileStream(files[vi], FileMode.Open, FileAccess.Write, FileShare.None))
                    {
                        f.Position = inVol; f.Write(data, off, m);
                    }
                }
                off += m; pos += m;
            }
        }

        /// <summary>마무리. 이전 실행에서 남은 뒷번호 볼륨을 지우고, 볼륨이 하나뿐이면(옵션) 원래 이름으로 바꾼다.</summary>
        public void Finish(bool collapseSingle)
        {
            if (cur == null && !split) Next();
            if (cur != null) { cur.Dispose(); cur = null; }
            if (!split) return;
            for (int i = files.Count; ; i++)
            {
                string stale = VolumeName(basePath, i);
                if (!File.Exists(stale)) break;
                File.Delete(stale);
            }
            if (collapseSingle && files.Count == 1)
            {
                if (File.Exists(basePath)) File.Delete(basePath);
                File.Move(files[0], basePath);
                files[0] = basePath;
            }
        }

        public void Abort()
        {
            if (cur != null) { cur.Dispose(); cur = null; }
            foreach (var f in files) { try { File.Delete(f); } catch { } }
            files.Clear();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && cur != null) { cur.Dispose(); cur = null; }
            base.Dispose(disposing);
        }
    }
}
