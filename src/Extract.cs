using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace IntraZip
{
    sealed class ArchiveEntry
    {
        public string Name; public long Size, PackedSize; public DateTime? Time;
        public bool IsDir, Encrypted; public string Method = ""; public object Tag;
    }

    /// <summary>압축 해제 대상 폴더에 안전하게 파일을 만든다. 대상 폴더 밖으로는 절대 쓰지 않는다.</summary>
    sealed class ExtractContext
    {
        public readonly Job Job; public readonly int Overwrite;   // 0 덮어쓰기, 1 건너뛰기, 2 새 이름
        public string Password;
        public int Ok, Skipped; public readonly List<string> Errors = new List<string>();
        readonly string destFull;
        FileStream cur; string curPath;

        public ExtractContext(Job job, string destDir, int overwrite, string password)
        {
            Job = job; Overwrite = overwrite; Password = string.IsNullOrEmpty(password) ? null : password;
            destFull = Path.GetFullPath(destDir).TrimEnd('\\', '/');
            Directory.CreateDirectory(destFull);
        }
        public string DestDir { get { return destFull; } }

        public bool Ask(bool wrong)
        {
            if (Job.PasswordPrompt == null) return false;
            string p = Job.PasswordPrompt(wrong);
            if (string.IsNullOrEmpty(p)) return false;
            Password = p; return true;
        }

        static readonly string[] Reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

        /// <summary>압축 파일 안의 이름을 대상 폴더 아래의 경로로 바꾼다. "..", 절대 경로, 드라이브 문자, 예약 이름을 모두 무력화한다.</summary>
        public string MapPath(string name)
        {
            var parts = new List<string>();
            char[] invalid = Path.GetInvalidFileNameChars();
            foreach (string seg in (name ?? "").Split('/', '\\'))
            {
                string s = seg.TrimEnd(' ', '.');
                if (s.Length == 0) continue;            // "", ".", ".." 는 여기서 모두 사라진다
                var c = s.ToCharArray();
                for (int i = 0; i < c.Length; i++) if (Array.IndexOf(invalid, c[i]) >= 0 || c[i] < 32) c[i] = '_';
                s = new string(c);
                string stem = s; int dot = s.IndexOf('.');
                if (dot >= 0) stem = s.Substring(0, dot);
                foreach (string r in Reserved) if (string.Equals(stem, r, StringComparison.OrdinalIgnoreCase)) { s = "_" + s; break; }
                parts.Add(s);
            }
            if (parts.Count == 0) parts.Add("_");
            string full = Path.GetFullPath(destFull + "\\" + string.Join("\\", parts.ToArray()));
            if (!full.StartsWith(destFull + "\\", StringComparison.OrdinalIgnoreCase))
                throw new ArchiveException("대상 폴더를 벗어나는 경로라서 건너뜁니다: " + name);
            return full;
        }

        public void MakeDir(ArchiveEntry e)
        {
            try { Directory.CreateDirectory(MapPath(e.Name)); }
            catch (Exception ex) { Errors.Add(e.Name + ": " + ex.Message); }
        }

        /// <summary>출력 파일을 연다. 건너뛰거나 만들 수 없으면 null.</summary>
        public Stream OpenOutput(ArchiveEntry e)
        {
            try
            {
                string p = MapPath(e.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                if (File.Exists(p) || Directory.Exists(p))
                {
                    if (Overwrite == 1) { Skipped++; return null; }
                    if (Overwrite == 2 || Directory.Exists(p))
                    {
                        string dir = Path.GetDirectoryName(p), stem = Path.GetFileNameWithoutExtension(p), ext = Path.GetExtension(p);
                        for (int i = 2; ; i++)
                        {
                            p = Path.Combine(dir, stem + " (" + i + ")" + ext);
                            if (!File.Exists(p) && !Directory.Exists(p)) break;
                        }
                    }
                    else
                    {
                        var a = File.GetAttributes(p);
                        if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(p, a & ~FileAttributes.ReadOnly);
                    }
                }
                cur = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                curPath = p;
                return cur;
            }
            catch (Exception ex)
            {
                Errors.Add(e.Name + ": " + ex.Message);
                return null;
            }
        }

        /// <param name="error">null이면 성공</param>
        /// <param name="discard">true면 조용히 지운다(암호 재시도, 취소)</param>
        public void CloseOutput(ArchiveEntry e, string error, bool discard)
        {
            if (cur == null) return;
            try { cur.Dispose(); } catch (Exception ex) { if (error == null) error = ex.Message; }
            cur = null;
            if (discard || error != null)
            {
                try { File.Delete(curPath); } catch { }
                if (!discard) Errors.Add(e.Name + ": " + error);
            }
            else
            {
                Ok++;
                if (e.Time.HasValue) { try { File.SetLastWriteTime(curPath, e.Time.Value); } catch { } }
            }
            curPath = null;
        }
    }

    abstract class ArchiveReader : IDisposable
    {
        public string Format = "";
        public string Comment;
        public readonly List<ArchiveEntry> Entries = new List<ArchiveEntry>();
        public List<string> VolumeFiles = new List<string>();
        protected Stream s;

        public abstract void ExtractAll(ExtractContext ctx);

        public long TotalSize { get { long t = 0; foreach (var e in Entries) t += e.Size; return t; } }

        /// <summary>항목 하나를 푼다. 암호 요청/재시도, 실패 시 부분 파일 삭제를 처리한다.</summary>
        protected void RunEntry(ExtractContext ctx, ArchiveEntry e, Action<CrcWriteStream> body)
        {
            ctx.Job.Current = e.Name;
            if (ctx.Job.Cancel) throw new OperationCanceledException();
            if (e.IsDir) { ctx.MakeDir(e); return; }
            if (e.Encrypted && ctx.Password == null && !ctx.Ask(false)) throw new OperationCanceledException();
            for (;;)
            {
                Stream o = ctx.OpenOutput(e);
                if (o == null) { ctx.Job.Add(e.Size); return; }
                var sink = new CrcWriteStream(o, ctx.Job);
                sink.Limit = e.Size;
                try
                {
                    body(sink);
                    ctx.CloseOutput(e, null, false);
                    return;
                }
                catch (WrongPasswordException)
                {
                    ctx.CloseOutput(e, null, true);
                    ctx.Job.Add(-sink.Written);
                    if (!ctx.Ask(true)) throw new OperationCanceledException();
                }
                catch (OperationCanceledException)
                {
                    ctx.CloseOutput(e, null, true);
                    throw;
                }
                catch (Exception ex)
                {
                    ctx.CloseOutput(e, ex.Message, false);
                    ctx.Job.Add(Math.Max(0, e.Size - sink.Written));
                    return;
                }
            }
        }

        public void Dispose() { if (s != null) { s.Dispose(); s = null; } }
    }

    static class ArchiveOpener
    {
        static string ExistingPath(string p)
        {
            return File.Exists(p) ? p : null;
        }

        public static ArchiveReader Open(string path)
        {
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) throw new ArchiveException("파일을 찾을 수 없습니다: " + path);
            var segs = new List<Segment>();
            bool spanned = false;
            Match m;

            if ((m = Regex.Match(path, @"^(.*)\.(\d{3,})$")).Success)
            {
                // name.zip.001, .002 ... : 단순 분할
                string b = m.Groups[1].Value; string fmt = new string('0', m.Groups[2].Length);
                for (int i = 1; ; i++)
                {
                    string p = b + "." + i.ToString(fmt);
                    if (!File.Exists(p)) break;
                    segs.Add(new Segment(p, 0, new FileInfo(p).Length));
                }
            }
            else if ((m = Regex.Match(path, @"^(.*)\.z(\d{2,})$", RegexOptions.IgnoreCase)).Success ||
                     (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.ChangeExtension(path, ".z01"))))
            {
                // name.z01, .z02 ... name.zip : ZIP 표준 분할
                string b = m.Success ? m.Groups[1].Value : path.Substring(0, path.Length - 4);
                for (int i = 1; ; i++)
                {
                    string p = b + ".z" + i.ToString("00");
                    if (!File.Exists(p)) break;
                    segs.Add(new Segment(p, 0, new FileInfo(p).Length));
                }
                string last = ExistingPath(b + ".zip");
                if (last == null) throw new ArchiveException("분할 압축의 마지막 파일(" + Path.GetFileName(b) + ".zip)이 같은 폴더에 있어야 합니다.");
                segs.Add(new Segment(last, 0, new FileInfo(last).Length));
                spanned = true;
            }
            else if ((m = Regex.Match(path, @"^(.*)\.vol(\d+)\.egg$", RegexOptions.IgnoreCase)).Success)
            {
                // name.vol1.egg, name.vol2.egg ... : 둘째 볼륨부터는 볼륨 헤더를 건너뛴다
                string b = m.Groups[1].Value;
                for (int i = 1; ; i++)
                {
                    string p = b + ".vol" + i + ".egg";
                    if (!File.Exists(p)) break;
                    long len = new FileInfo(p).Length;
                    long skip = segs.Count == 0 ? 0 : EggReader.VolumeHeaderLength(p);
                    segs.Add(new Segment(p, skip, len - skip));
                }
            }
            if (segs.Count == 0) segs.Add(new Segment(path, 0, new FileInfo(path).Length));

            var cs = new ConcatStream(segs);
            try
            {
                var head = new byte[8];
                int got = Bin.ReadFull(cs, head, 0, 8);
                cs.Position = 0;
                ArchiveReader r;
                if (got >= 4 && head[0] == 'E' && head[1] == 'G' && head[2] == 'G' && head[3] == 'A') r = new EggReader(cs);
                else if (got >= 4 && head[0] == 'A' && head[1] == 'L' && head[2] == 'Z' && head[3] == 1) r = new AlzReader(cs);
                else if (got >= 6 && head[0] == '7' && head[1] == 'z' && head[2] == 0xBC && head[3] == 0xAF) throw new UnsupportedException("7z 형식은 지원하지 않습니다.");
                else if (got >= 4 && head[0] == 'R' && head[1] == 'a' && head[2] == 'r' && head[3] == '!') throw new UnsupportedException("RAR 형식은 지원하지 않습니다.");
                else r = new ZipReader(cs, spanned);
                r.VolumeFiles = cs.Files;
                return r;
            }
            catch (ArchiveException ex)
            {
                cs.Dispose();
                if (segs.Count > 1 && !(ex is UnsupportedException))
                    throw new ArchiveException(ex.Message + "\n(분할 볼륨 " + segs.Count + "개를 찾았습니다. 일부 볼륨이 누락되지 않았는지 확인하세요.)");
                throw;
            }
            catch { cs.Dispose(); throw; }
        }
    }

    static class Ops
    {
        public static ExtractContext Extract(string archive, string dest, int overwrite, string password, Job job)
        {
            using (var r = ArchiveOpener.Open(archive))
            {
                job.Total = r.TotalSize; job.Done = 0;
                var ctx = new ExtractContext(job, dest, overwrite, password);
                r.ExtractAll(ctx);
                return ctx;
            }
        }

        /// <summary>파일 하나를 .001, .002 ... 로 나눈다.</summary>
        public static List<string> Split(string file, long volSize, Job job)
        {
            if (volSize < 65536) throw new ArchiveException("분할 크기는 64KB 이상이어야 합니다.");
            var w = new VolumeWriter(file, volSize);
            try
            {
                using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                {
                    job.Total = f.Length; job.Current = Path.GetFileName(file);
                    var buf = new byte[1 << 16]; int r;
                    while ((r = f.Read(buf, 0, buf.Length)) > 0) { w.Write(buf, 0, r); job.Add(r); }
                }
                w.Finish(false);
                return w.Files;
            }
            catch { w.Abort(); throw; }
        }

        /// <summary>.001 부터 이어지는 조각을 하나로 합친다.</summary>
        public static string Join(string firstPart, string outPath, Job job)
        {
            var m = Regex.Match(Path.GetFullPath(firstPart), @"^(.*)\.(\d{3,})$");
            if (!m.Success) throw new ArchiveException(".001 처럼 숫자로 끝나는 분할 파일을 지정하세요.");
            string b = m.Groups[1].Value; string fmt = new string('0', m.Groups[2].Length);
            var parts = new List<string>();
            for (int i = 1; ; i++)
            {
                string p = b + "." + i.ToString(fmt);
                if (!File.Exists(p)) break;
                parts.Add(p);
            }
            if (parts.Count == 0) throw new ArchiveException("첫 번째 조각(" + Path.GetFileName(b) + "." + 1.ToString(fmt) + ")을 찾을 수 없습니다.");
            if (string.IsNullOrEmpty(outPath)) outPath = b;
            outPath = Path.GetFullPath(outPath);
            long total = 0;
            foreach (string p in parts)
            {
                if (string.Equals(p, outPath, StringComparison.OrdinalIgnoreCase)) throw new ArchiveException("출력 파일이 조각 파일과 같습니다.");
                total += new FileInfo(p).Length;
            }
            job.Total = total;
            bool ok = false;
            try
            {
                using (var o = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    var buf = new byte[1 << 16];
                    foreach (string p in parts)
                    {
                        job.Current = Path.GetFileName(p);
                        using (var f = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                        {
                            int r;
                            while ((r = f.Read(buf, 0, buf.Length)) > 0) { o.Write(buf, 0, r); job.Add(r); }
                        }
                    }
                }
                ok = true;
                return outPath;
            }
            finally { if (!ok) { try { File.Delete(outPath); } catch { } } }
        }
    }
}
