using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace IntraZip
{
    sealed class ZipItem
    {
        public string Path, Name; public bool IsDir; public long Size; public DateTime Time; public FileAttributes Attr;
    }

    sealed class ZipOptions
    {
        public int Level = 2;        // 0 저장, 1 빠르게, 2 보통(최적)
        public string Password;      // 있으면 AES-256(WinZip AE-2)
        public long VolumeSize;      // 0이면 분할 안 함
    }

    static class ZipCreator
    {
        /// <summary>입력 경로들을 압축 항목 목록으로 펼친다. 폴더는 하위까지 포함한다.</summary>
        public static List<ZipItem> Collect(IList<string> inputs, string outPath, Job job)
        {
            var items = new List<ZipItem>();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string outFull = Path.GetFullPath(outPath);
            foreach (string raw in inputs)
            {
                string p = Path.GetFullPath(raw);
                if (p.Length > 3) p = p.TrimEnd('\\', '/');
                string name = Path.GetFileName(p);
                if (string.IsNullOrEmpty(name)) name = p.Substring(0, 1);   // 드라이브 루트
                string unique = name;
                for (int i = 2; !used.Add(unique); i++) unique = name + " (" + i + ")";
                if (Directory.Exists(p)) AddDir(items, p, unique, outFull, job);
                else if (File.Exists(p)) AddFile(items, p, unique, outFull);
                else job.Warnings.Add("찾을 수 없음: " + p);
            }
            return items;
        }

        static bool IsOutput(string path, string outFull)
        {
            if (string.Equals(path, outFull, StringComparison.OrdinalIgnoreCase)) return true;
            if (path.Length == outFull.Length + 4 && path.StartsWith(outFull + ".", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = outFull.Length + 1; i < path.Length; i++) if (!char.IsDigit(path[i])) return false;
                return true;
            }
            return false;
        }

        static void AddFile(List<ZipItem> items, string path, string name, string outFull)
        {
            if (IsOutput(path, outFull)) return;   // 만들고 있는 압축 파일 자신은 넣지 않는다
            var fi = new FileInfo(path);
            var it = new ZipItem();
            it.Path = path; it.Name = name; it.Size = fi.Length; it.Time = fi.LastWriteTime; it.Attr = fi.Attributes;
            items.Add(it);
        }

        static void AddDir(List<ZipItem> items, string path, string name, string outFull, Job job)
        {
            if (job.Cancel) throw new OperationCanceledException();
            var di = new DirectoryInfo(path);
            var it = new ZipItem();
            it.Path = path; it.Name = name + "/"; it.IsDir = true; it.Time = di.LastWriteTime; it.Attr = di.Attributes;
            items.Add(it);
            try
            {
                foreach (var f in di.GetFiles()) AddFile(items, f.FullName, name + "/" + f.Name, outFull);
                foreach (var d in di.GetDirectories())
                {
                    if ((d.Attributes & FileAttributes.ReparsePoint) != 0) { job.Warnings.Add("링크 폴더 건너뜀: " + d.FullName); continue; }
                    AddDir(items, d.FullName, name + "/" + d.Name, outFull, job);
                }
            }
            catch (UnauthorizedAccessException) { job.Warnings.Add("접근 거부: " + path); }
            catch (IOException ex) { job.Warnings.Add(path + ": " + ex.Message); }
        }

        static byte[] LocalHeader(byte[] name, int ver, int flags, int method, uint dos, byte[] extra)
        {
            var h = new byte[30 + name.Length + extra.Length];
            Bin.W32(h, 0, 0x04034b50); Bin.W16(h, 4, ver); Bin.W16(h, 6, flags); Bin.W16(h, 8, method);
            Bin.W16(h, 10, (int)(dos & 0xFFFF)); Bin.W16(h, 12, (int)(dos >> 16));
            Bin.W16(h, 26, name.Length); Bin.W16(h, 28, extra.Length);
            Buffer.BlockCopy(name, 0, h, 30, name.Length);
            Buffer.BlockCopy(extra, 0, h, 30 + name.Length, extra.Length);
            return h;
        }

        static byte[] AesExtra(int method)
        {
            return new byte[] { 0x01, 0x99, 7, 0, 2, 0, (byte)'A', (byte)'E', 3, (byte)method, (byte)(method >> 8) };
        }

        static byte[] Concat(params byte[][] parts)
        {
            int n = 0; foreach (var p in parts) n += p.Length;
            var r = new byte[n]; int o = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
            return r;
        }

        /// <returns>만들어진 파일 목록(분할이면 여러 개)</returns>
        public static List<string> Create(string outPath, List<ZipItem> items, ZipOptions opt, Job job)
        {
            outPath = Path.GetFullPath(outPath);
            if (opt.VolumeSize != 0 && opt.VolumeSize < 65536) throw new ArchiveException("분할 크기는 64KB 이상이어야 합니다.");
            bool enc = !string.IsNullOrEmpty(opt.Password);
            byte[] pw = enc ? Encoding.UTF8.GetBytes(opt.Password) : null;
            long total = 0; foreach (var it in items) total += it.Size;
            job.Total = total; job.Done = 0;

            var w = new VolumeWriter(outPath, opt.VolumeSize);
            try
            {
                var cd = new MemoryStream(); long count = 0;
                var buf = new byte[1 << 16];
                foreach (var it in items)
                {
                    job.Current = it.Name;
                    if (job.Cancel) throw new OperationCanceledException();
                    byte[] name = Encoding.UTF8.GetBytes(it.Name);
                    if (name.Length > 0xFFFF) { job.Warnings.Add("이름이 너무 김: " + it.Name); job.Add(it.Size); continue; }
                    uint dos = Bin.ToDos(it.Time);
                    long hpos = w.Total;
                    uint crc = 0; long usize = 0, csize = 0; int method = 0, flags = 0x800, ver = 20; bool z64 = false;
                    byte[] aesExtra = new byte[0];

                    if (it.IsDir)
                    {
                        byte[] lh = LocalHeader(name, ver, flags, 0, dos, new byte[0]);
                        w.Write(lh, 0, lh.Length);
                    }
                    else
                    {
                        FileStream fs;
                        try { fs = new FileStream(it.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); }
                        catch (Exception ex)
                        {
                            job.Warnings.Add("읽을 수 없어 제외: " + it.Path + " (" + ex.Message + ")");
                            job.Add(it.Size); continue;
                        }
                        using (fs)
                        {
                            long flen = fs.Length;
                            z64 = flen >= 0xF0000000L;
                            int real = (opt.Level == 0 || flen == 0) ? 0 : 8;
                            method = enc ? 99 : real;
                            if (enc) { flags |= 1; ver = 51; aesExtra = AesExtra(real); }
                            if (z64) ver = Math.Max(ver, 45);
                            byte[] z64Extra = new byte[0];
                            if (z64) { z64Extra = new byte[20]; Bin.W16(z64Extra, 0, 1); Bin.W16(z64Extra, 2, 16); }
                            byte[] lh = LocalHeader(name, ver, flags, method, dos, Concat(z64Extra, aesExtra));
                            if (z64) { Bin.W32(lh, 18, 0xFFFFFFFF); Bin.W32(lh, 22, 0xFFFFFFFF); }
                            w.Write(lh, 0, lh.Length);
                            long dstart = w.Total;

                            Stream target = w; WinZipAes aes = null;
                            try
                            {
                                if (enc)
                                {
                                    byte[] salt = WinZipAes.RandomSalt(16);
                                    aes = new WinZipAes(pw, salt, 32);
                                    w.Write(salt, 0, 16); w.Write(aes.Verifier, 0, 2);
                                    target = new CryptoWriteStream(w, aes.Encrypt);
                                }
                                int r;
                                if (real == 8)
                                {
                                    using (var d = new DeflateStream(target, opt.Level == 1 ? CompressionLevel.Fastest : CompressionLevel.Optimal, true))
                                        while ((r = fs.Read(buf, 0, buf.Length)) > 0) { crc = Crc32.Update(crc, buf, 0, r); usize += r; d.Write(buf, 0, r); job.Add(r); }
                                }
                                else
                                {
                                    while ((r = fs.Read(buf, 0, buf.Length)) > 0) { crc = Crc32.Update(crc, buf, 0, r); usize += r; target.Write(buf, 0, r); job.Add(r); }
                                }
                                if (enc) { byte[] mac = aes.FinishMac(); w.Write(mac, 0, 10); crc = 0; }
                            }
                            finally { if (aes != null) aes.Dispose(); }
                            csize = w.Total - dstart;

                            var patch = new byte[4];
                            Bin.W32(patch, 0, crc); w.PatchAt(hpos + 14, patch);
                            if (z64)
                            {
                                var p16 = new byte[16];
                                Bin.W64(p16, 0, usize); Bin.W64(p16, 8, csize);
                                w.PatchAt(hpos + 30 + name.Length + 4, p16);
                            }
                            else
                            {
                                if (usize >= 0xFFFFFFFFL || csize >= 0xFFFFFFFFL) throw new ArchiveException("압축 중 파일 크기가 바뀌었습니다: " + it.Path);
                                var p8 = new byte[8];
                                Bin.W32(p8, 0, (uint)csize); Bin.W32(p8, 4, (uint)usize);
                                w.PatchAt(hpos + 18, p8);
                            }
                        }
                    }

                    // 중앙 디렉터리 항목
                    var zx = new MemoryStream();
                    bool offBig = hpos >= 0xFFFFFFFFL;
                    if (z64 || offBig)
                    {
                        var t = new byte[8];
                        int n = (z64 ? 16 : 0) + (offBig ? 8 : 0);
                        var hd = new byte[4]; Bin.W16(hd, 0, 1); Bin.W16(hd, 2, n); zx.Write(hd, 0, 4);
                        if (z64) { Bin.W64(t, 0, usize); zx.Write(t, 0, 8); Bin.W64(t, 0, csize); zx.Write(t, 0, 8); }
                        if (offBig) { Bin.W64(t, 0, hpos); zx.Write(t, 0, 8); }
                        ver = Math.Max(ver, 45);
                    }
                    byte[] cextra = Concat(zx.ToArray(), aesExtra);
                    var c = new byte[46];
                    Bin.W32(c, 0, 0x02014b50); Bin.W16(c, 4, ver); Bin.W16(c, 6, ver); Bin.W16(c, 8, flags); Bin.W16(c, 10, method);
                    Bin.W16(c, 12, (int)(dos & 0xFFFF)); Bin.W16(c, 14, (int)(dos >> 16));
                    Bin.W32(c, 16, crc);
                    Bin.W32(c, 20, z64 ? 0xFFFFFFFF : (uint)csize); Bin.W32(c, 24, z64 ? 0xFFFFFFFF : (uint)usize);
                    Bin.W16(c, 28, name.Length); Bin.W16(c, 30, cextra.Length);
                    Bin.W32(c, 38, (uint)((int)it.Attr & 0xFF) | (it.IsDir ? 0x10u : 0u));
                    Bin.W32(c, 42, offBig ? 0xFFFFFFFF : (uint)hpos);
                    cd.Write(c, 0, 46); cd.Write(name, 0, name.Length); cd.Write(cextra, 0, cextra.Length);
                    count++;
                }

                long cdStart = w.Total; byte[] cdBytes = cd.ToArray();
                w.Write(cdBytes, 0, cdBytes.Length);
                long cdSize = cdBytes.Length;
                if (count >= 0xFFFF || cdStart >= 0xFFFFFFFFL || cdSize >= 0xFFFFFFFFL)
                {
                    var z = new byte[56 + 20];
                    Bin.W32(z, 0, 0x06064b50); Bin.W64(z, 4, 44); Bin.W16(z, 12, 45); Bin.W16(z, 14, 45);
                    Bin.W64(z, 24, count); Bin.W64(z, 32, count); Bin.W64(z, 40, cdSize); Bin.W64(z, 48, cdStart);
                    Bin.W32(z, 56, 0x07064b50); Bin.W64(z, 64, cdStart + cdSize); Bin.W32(z, 72, 1);
                    w.Write(z, 0, z.Length);
                }
                var e = new byte[22];
                Bin.W32(e, 0, 0x06054b50);
                Bin.W16(e, 8, (int)Math.Min(count, 0xFFFF)); Bin.W16(e, 10, (int)Math.Min(count, 0xFFFF));
                Bin.W32(e, 12, (uint)Math.Min(cdSize, 0xFFFFFFFFL)); Bin.W32(e, 16, (uint)Math.Min(cdStart, 0xFFFFFFFFL));
                w.Write(e, 0, 22);
                w.Finish(true);
                return w.Files;
            }
            catch
            {
                w.Abort();
                throw;
            }
        }
    }
}
