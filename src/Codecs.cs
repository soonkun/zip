using System;
using System.IO;
using System.IO.Compression;

namespace IntraZip
{
    /// <summary>Deflate / Deflate64 해제기. (Deflate64는 .NET Framework에 없어서 직접 구현)</summary>
    sealed class Inflater
    {
        sealed class Huff
        {
            public readonly int[] Count = new int[16]; public readonly int[] Symbol;
            public Huff(int[] len, int off, int n)
            {
                Symbol = new int[n];
                for (int i = 0; i < n; i++) Count[len[off + i]]++;
                Count[0] = 0;
                var offs = new int[16];
                for (int i = 1; i < 15; i++) offs[i + 1] = offs[i] + Count[i];
                for (int i = 0; i < n; i++) if (len[off + i] != 0) Symbol[offs[len[off + i]]++] = i;
            }
        }

        static readonly int[] LBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        static readonly int[] LExt = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        static readonly int[] DBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577, 32769, 49153 };
        static readonly int[] DExt = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13, 14, 14 };
        static readonly int[] Order = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };

        readonly Stream inp, outp; readonly bool d64;
        readonly byte[] ibuf = new byte[32768]; int ipos, ilen;
        uint bb; int bc;
        readonly byte[] win = new byte[65536]; int wpos; long total;

        public Inflater(Stream inp, Stream outp, bool deflate64) { this.inp = inp; this.outp = outp; d64 = deflate64; }

        int NextByte()
        {
            if (ipos >= ilen)
            {
                ilen = inp.Read(ibuf, 0, ibuf.Length); ipos = 0;
                if (ilen <= 0) throw new ArchiveException("압축 데이터가 중간에 끝났습니다.");
            }
            return ibuf[ipos++];
        }
        int Bits(int n)
        {
            while (bc < n) { bb |= (uint)NextByte() << bc; bc += 8; }
            int v = (int)(bb & ((1u << n) - 1));
            bb >>= n; bc -= n;
            return v;
        }
        int Decode(Huff h)
        {
            int code = 0, first = 0, index = 0;
            for (int len = 1; len <= 15; len++)
            {
                code |= Bits(1);
                int count = h.Count[len];
                if (code - count < first) return h.Symbol[index + (code - first)];
                index += count; first += count; first <<= 1; code <<= 1;
            }
            throw new ArchiveException("압축 데이터가 손상되었습니다(허프만 코드).");
        }
        void Put(byte b)
        {
            win[wpos++] = b; total++;
            if (wpos == win.Length) { outp.Write(win, 0, wpos); wpos = 0; }
        }

        public void Run()
        {
            var fl = new int[288];
            for (int i = 0; i < 144; i++) fl[i] = 8;
            for (int i = 144; i < 256; i++) fl[i] = 9;
            for (int i = 256; i < 280; i++) fl[i] = 7;
            for (int i = 280; i < 288; i++) fl[i] = 8;
            var fd = new int[32];
            for (int i = 0; i < 32; i++) fd[i] = 5;
            Huff fixedL = new Huff(fl, 0, 288), fixedD = new Huff(fd, 0, 32);

            bool last;
            do
            {
                last = Bits(1) == 1;
                int type = Bits(2);
                if (type == 0) Stored();
                else if (type == 1) Codes(fixedL, fixedD);
                else if (type == 2) Dynamic();
                else throw new ArchiveException("압축 데이터가 손상되었습니다(블록 종류).");
            } while (!last);
            if (wpos > 0) outp.Write(win, 0, wpos);
        }

        void Stored()
        {
            bb = 0; bc = 0;
            int len = NextByte() | (NextByte() << 8);
            int nlen = NextByte() | (NextByte() << 8);
            if ((len ^ 0xFFFF) != nlen) throw new ArchiveException("압축 데이터가 손상되었습니다(저장 블록).");
            while (len-- > 0) Put((byte)NextByte());
        }

        void Dynamic()
        {
            int nlen = Bits(5) + 257, ndist = Bits(5) + 1, ncode = Bits(4) + 4;
            var cl = new int[19];
            for (int i = 0; i < ncode; i++) cl[Order[i]] = Bits(3);
            var clh = new Huff(cl, 0, 19);
            var lens = new int[nlen + ndist];
            int idx = 0;
            while (idx < nlen + ndist)
            {
                int sym = Decode(clh);
                if (sym < 16) { lens[idx++] = sym; continue; }
                int prev = 0, rep;
                if (sym == 16)
                {
                    if (idx == 0) throw new ArchiveException("압축 데이터가 손상되었습니다(코드 길이).");
                    prev = lens[idx - 1]; rep = 3 + Bits(2);
                }
                else if (sym == 17) rep = 3 + Bits(3);
                else rep = 11 + Bits(7);
                if (idx + rep > nlen + ndist) throw new ArchiveException("압축 데이터가 손상되었습니다(코드 길이).");
                while (rep-- > 0) lens[idx++] = prev;
            }
            Codes(new Huff(lens, 0, nlen), new Huff(lens, nlen, ndist));
        }

        void Codes(Huff l, Huff d)
        {
            int maxDist = d64 ? 32 : 30;
            for (;;)
            {
                int sym = Decode(l);
                if (sym < 256) { Put((byte)sym); continue; }
                if (sym == 256) return;
                sym -= 257;
                if (sym >= 29) throw new ArchiveException("압축 데이터가 손상되었습니다(길이 코드).");
                int len;
                if (d64 && sym == 28) len = 3 + Bits(16);
                else len = LBase[sym] + Bits(LExt[sym]);
                int ds = Decode(d);
                if (ds >= maxDist) throw new ArchiveException("압축 데이터가 손상되었습니다(거리 코드).");
                int dist = DBase[ds] + Bits(DExt[ds]);
                if (dist > total) throw new ArchiveException("압축 데이터가 손상되었습니다(거리 범위).");
                while (len-- > 0) Put(win[(wpos - dist) & 0xFFFF]);
            }
        }
    }

    /// <summary>BZip2 해제기.</summary>
    sealed class BZip2Decoder
    {
        readonly Stream inp, outp;
        readonly byte[] ibuf = new byte[32768]; int ipos, ilen;
        uint bb; int bc;
        readonly byte[] obuf = new byte[65536]; int opos;

        public BZip2Decoder(Stream inp, Stream outp) { this.inp = inp; this.outp = outp; }

        static ArchiveException Bad() { return new ArchiveException("BZip2 데이터가 손상되었습니다."); }

        uint NextByte()
        {
            if (ipos >= ilen)
            {
                ilen = inp.Read(ibuf, 0, ibuf.Length); ipos = 0;
                if (ilen <= 0) throw new ArchiveException("압축 데이터가 중간에 끝났습니다.");
            }
            return ibuf[ipos++];
        }
        int Bits(int n)
        {
            while (bc < n) { bb = (bb << 8) | NextByte(); bc += 8; }
            int v = (int)((bb >> (bc - n)) & ((1u << n) - 1));
            bc -= n;
            return v;
        }
        void Out(byte b)
        {
            obuf[opos++] = b;
            if (opos == obuf.Length) { outp.Write(obuf, 0, opos); opos = 0; }
        }

        public void Run()
        {
            if (Bits(8) != 'B' || Bits(8) != 'Z' || Bits(8) != 'h') throw Bad();
            int lvl = Bits(8) - '0';
            if (lvl < 1 || lvl > 9) throw Bad();
            int max = lvl * 100000;
            var tt = new int[max];
            for (;;)
            {
                int m1 = Bits(24), m2 = Bits(24);
                if (m1 == 0x314159 && m2 == 0x265359) Block(tt, max);
                else if (m1 == 0x177245 && m2 == 0x385090) { Bits(16); Bits(16); break; }
                else throw Bad();
            }
            if (opos > 0) outp.Write(obuf, 0, opos);
        }

        void Block(int[] tt, int max)
        {
            Bits(16); Bits(16);
            if (Bits(1) != 0) throw new UnsupportedException("구형 BZip2(randomized) 블록은 지원하지 않습니다.");
            int origPtr = Bits(24);
            int used16 = Bits(16);
            var seq = new byte[256]; int nInUse = 0;
            for (int i = 0; i < 16; i++)
                if ((used16 & (0x8000 >> i)) != 0)
                {
                    int m = Bits(16);
                    for (int j = 0; j < 16; j++) if ((m & (0x8000 >> j)) != 0) seq[nInUse++] = (byte)(i * 16 + j);
                }
            if (nInUse == 0) throw Bad();
            int alpha = nInUse + 2;
            int nGroups = Bits(3);
            if (nGroups < 2 || nGroups > 6) throw Bad();
            int nSel = Bits(15);
            if (nSel < 1) throw Bad();
            var sel = new byte[nSel];
            var pos = new byte[] { 0, 1, 2, 3, 4, 5 };
            for (int i = 0; i < nSel; i++)
            {
                int j = 0;
                while (Bits(1) == 1) { j++; if (j >= nGroups) throw Bad(); }
                byte tmp = pos[j];
                while (j > 0) { pos[j] = pos[j - 1]; j--; }
                pos[0] = tmp; sel[i] = tmp;
            }

            var limit = new int[nGroups][]; var bas = new int[nGroups][]; var perm = new int[nGroups][];
            var minLens = new int[nGroups]; var maxLens = new int[nGroups];
            var len = new int[258];
            for (int t = 0; t < nGroups; t++)
            {
                int curr = Bits(5);
                for (int i = 0; i < alpha; i++)
                {
                    for (;;)
                    {
                        if (curr < 1 || curr > 20) throw Bad();
                        if (Bits(1) == 0) break;
                        if (Bits(1) == 0) curr++; else curr--;
                    }
                    len[i] = curr;
                }
                int minLen = 32, maxLen = 0;
                for (int i = 0; i < alpha; i++) { if (len[i] > maxLen) maxLen = len[i]; if (len[i] < minLen) minLen = len[i]; }
                var lim = new int[24]; var bs = new int[24]; var pm = new int[258];
                int pp = 0;
                for (int i = minLen; i <= maxLen; i++)
                    for (int j = 0; j < alpha; j++) if (len[j] == i) pm[pp++] = j;
                for (int i = 0; i < alpha; i++) bs[len[i] + 1]++;
                for (int i = 1; i < 23; i++) bs[i] += bs[i - 1];
                int vec = 0;
                for (int i = minLen; i <= maxLen; i++)
                {
                    vec += bs[i + 1] - bs[i];
                    lim[i] = vec - 1;
                    vec <<= 1;
                }
                for (int i = minLen + 1; i <= maxLen; i++) bs[i] = ((lim[i - 1] + 1) << 1) - bs[i];
                limit[t] = lim; bas[t] = bs; perm[t] = pm; minLens[t] = minLen; maxLens[t] = maxLen;
            }

            var mtf = new byte[256];
            for (int i = 0; i < 256; i++) mtf[i] = (byte)i;
            var unz = new int[256];
            int eob = nInUse + 1, nblock = 0, groupNo = -1, groupPos = 0;
            int[] gLim = null, gBase = null, gPerm = null; int gMin = 0, gMax = 0;

            int es = 0, runN = 0; bool inRun = false;
            for (;;)
            {
                if (groupPos == 0)
                {
                    groupNo++;
                    if (groupNo >= nSel) throw Bad();
                    groupPos = 50;
                    int g = sel[groupNo];
                    gLim = limit[g]; gBase = bas[g]; gPerm = perm[g]; gMin = minLens[g]; gMax = maxLens[g];
                }
                groupPos--;
                int zn = gMin, zvec = Bits(zn);
                while (zvec > gLim[zn])
                {
                    zn++;
                    if (zn > gMax) throw Bad();
                    zvec = (zvec << 1) | Bits(1);
                }
                int pi = zvec - gBase[zn];
                if (pi < 0 || pi >= 258) throw Bad();
                int sym = gPerm[pi];

                if (sym <= 1)
                {
                    if (!inRun) { inRun = true; es = 0; runN = 1; }
                    if (runN > 0x200000) throw Bad();
                    es += (sym == 0 ? 1 : 2) * runN;
                    runN <<= 1;
                    continue;
                }
                if (inRun)
                {
                    inRun = false;
                    byte uc = seq[mtf[0]];
                    if (nblock + es > max) throw Bad();
                    unz[uc] += es;
                    while (es-- > 0) tt[nblock++] = uc;
                }
                if (sym == eob) break;
                {
                    int nn = sym - 1;
                    byte t = mtf[nn];
                    for (int k = nn; k > 0; k--) mtf[k] = mtf[k - 1];
                    mtf[0] = t;
                    byte uc = seq[t];
                    if (nblock >= max) throw Bad();
                    unz[uc]++;
                    tt[nblock++] = uc;
                }
            }
            if (nblock == 0) return;
            if (origPtr >= nblock) throw Bad();

            var cf = new int[257];
            for (int i = 0; i < 256; i++) cf[i + 1] = cf[i] + unz[i];
            for (int i = 0; i < nblock; i++)
            {
                int uc = tt[i] & 0xff;
                tt[cf[uc]] |= i << 8;
                cf[uc]++;
            }
            int tPos = (int)((uint)tt[origPtr] >> 8);
            int count = 0, prev = -1;
            for (int i = 0; i < nblock; i++)
            {
                int e = tt[tPos];
                int ch = e & 0xff;
                tPos = (int)((uint)e >> 8);
                if (count == 4)
                {
                    for (int k = 0; k < ch; k++) Out((byte)prev);
                    count = 0; prev = -1;
                }
                else
                {
                    if (ch == prev) count++; else { prev = ch; count = 1; }
                    Out((byte)ch);
                }
            }
        }
    }

    /// <summary>LZMA 해제기(LZMA 규격의 참조 구현 구조를 따름).</summary>
    sealed class LzmaDecoder
    {
        readonly Stream inp;
        readonly byte[] ibuf = new byte[65536]; int ipos, ilen;
        uint range, code;
        byte[] dic; int dicPos; bool full; long total;
        Stream outp;

        public LzmaDecoder(Stream inp) { this.inp = inp; }

        static ArchiveException Bad() { return new ArchiveException("LZMA 데이터가 손상되었습니다."); }

        uint NextByte()
        {
            if (ipos >= ilen)
            {
                ilen = inp.Read(ibuf, 0, ibuf.Length); ipos = 0;
                if (ilen <= 0) throw new ArchiveException("압축 데이터가 중간에 끝났습니다.");
            }
            return ibuf[ipos++];
        }
        int Bit(ushort[] p, int i)
        {
            uint v = p[i];
            uint bound = (range >> 11) * v;
            int r;
            if (code < bound) { range = bound; p[i] = (ushort)(v + ((2048 - v) >> 5)); r = 0; }
            else { range -= bound; code -= bound; p[i] = (ushort)(v - (v >> 5)); r = 1; }
            if (range < 0x1000000) { range <<= 8; code = (code << 8) | NextByte(); }
            return r;
        }
        uint Direct(int n)
        {
            uint res = 0;
            while (n-- > 0)
            {
                range >>= 1;
                code -= range;
                uint t = 0 - (code >> 31);
                code += range & t;
                if (range < 0x1000000) { range <<= 8; code = (code << 8) | NextByte(); }
                res = (res << 1) + t + 1;
            }
            return res;
        }
        int Tree(ushort[] p, int off, int bits)
        {
            int m = 1;
            for (int i = 0; i < bits; i++) m = (m << 1) + Bit(p, off + m);
            return m - (1 << bits);
        }
        int RevTree(ushort[] p, int off, int bits)
        {
            int m = 1, sym = 0;
            for (int i = 0; i < bits; i++)
            {
                int b = Bit(p, off + m);
                m = (m << 1) + b;
                sym |= b << i;
            }
            return sym;
        }
        static ushort[] Probs(int n)
        {
            var p = new ushort[n];
            for (int i = 0; i < n; i++) p[i] = 1024;
            return p;
        }
        void Put(byte b)
        {
            dic[dicPos++] = b; total++;
            if (dicPos == dic.Length) { outp.Write(dic, 0, dicPos); dicPos = 0; full = true; }
        }
        byte Get(uint dist)
        {
            long i = dicPos - (long)dist;
            if (i < 0) i += dic.Length;
            return dic[i];
        }
        // 길이 디코더: [0]=choice, [1]=choice2, low 2.., mid 2+128.., high 2+256..
        int Len(ushort[] p, int posState)
        {
            if (Bit(p, 0) == 0) return Tree(p, 2 + (posState << 3), 3);
            if (Bit(p, 1) == 0) return 8 + Tree(p, 130 + (posState << 3), 3);
            return 16 + Tree(p, 258, 8);
        }

        /// <param name="outSize">알 수 없으면 -1 (끝 표식까지 읽음)</param>
        public void Run(byte[] props, Stream output, long outSize)
        {
            outp = output;
            if (props.Length < 5) throw Bad();
            int d = props[0];
            if (d >= 9 * 5 * 5) throw Bad();
            int lc = d % 9; d /= 9; int lp = d % 5; int pb = d / 5;
            uint dictSize = Bin.U32(props, 1);
            long want = Math.Max(4096, (long)dictSize);
            if (outSize >= 0 && outSize < want) want = Math.Max(4096, outSize);
            if (want > 0x7FFFFFC0) throw new UnsupportedException("LZMA 사전 크기가 너무 큽니다.");
            try { dic = new byte[want]; }
            catch (OutOfMemoryException) { throw new ArchiveException("메모리가 부족합니다(LZMA 사전 " + Bin.FormatSize(want) + ")."); }

            ushort[] lit = Probs(0x300 << (lc + lp));
            ushort[] isMatch = Probs(12 << 4), isRep = Probs(12), isRepG0 = Probs(12), isRepG1 = Probs(12), isRepG2 = Probs(12), isRep0Long = Probs(12 << 4);
            ushort[] posSlot = Probs(4 << 6), posDec = Probs(128), align = Probs(16);
            ushort[] lenDec = Probs(2 + 256 + 256), repLenDec = Probs(2 + 256 + 256);

            if (NextByte() != 0) throw Bad();
            code = 0; range = 0xFFFFFFFF;
            for (int i = 0; i < 4; i++) code = (code << 8) | NextByte();

            uint rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0; int state = 0;
            long remain = outSize;
            int pbMask = (1 << pb) - 1, lpMask = (1 << lp) - 1;
            for (;;)
            {
                if (outSize >= 0 && remain == 0) break;
                int posState = (int)(total & pbMask);
                if (Bit(isMatch, (state << 4) + posState) == 0)
                {
                    int prevByte = total > 0 ? Get(1) : 0;
                    int off = 0x300 * ((((int)total & lpMask) << lc) + (prevByte >> (8 - lc)));
                    int symbol = 1;
                    if (state >= 7)
                    {
                        int matchByte = Get(rep0 + 1);
                        do
                        {
                            int matchBit = (matchByte >> 7) & 1;
                            matchByte <<= 1;
                            int bit = Bit(lit, off + ((1 + matchBit) << 8) + symbol);
                            symbol = (symbol << 1) | bit;
                            if (matchBit != bit) break;
                        } while (symbol < 0x100);
                    }
                    while (symbol < 0x100) symbol = (symbol << 1) | Bit(lit, off + symbol);
                    Put((byte)symbol);
                    state = state < 4 ? 0 : (state < 10 ? state - 3 : state - 6);
                    remain--;
                    continue;
                }
                int len;
                if (Bit(isRep, state) != 0)
                {
                    if (total == 0) throw Bad();
                    if (Bit(isRepG0, state) == 0)
                    {
                        if (Bit(isRep0Long, (state << 4) + posState) == 0)
                        {
                            state = state < 7 ? 9 : 11;
                            Put(Get(rep0 + 1));
                            remain--;
                            continue;
                        }
                    }
                    else
                    {
                        uint dist;
                        if (Bit(isRepG1, state) == 0) dist = rep1;
                        else
                        {
                            if (Bit(isRepG2, state) == 0) dist = rep2;
                            else { dist = rep3; rep3 = rep2; }
                            rep2 = rep1;
                        }
                        rep1 = rep0; rep0 = dist;
                    }
                    len = Len(repLenDec, posState);
                    state = state < 7 ? 8 : 11;
                }
                else
                {
                    rep3 = rep2; rep2 = rep1; rep1 = rep0;
                    len = Len(lenDec, posState);
                    state = state < 7 ? 7 : 10;
                    int lenState = len > 3 ? 3 : len;
                    int slot = Tree(posSlot, lenState << 6, 6);
                    if (slot < 4) rep0 = (uint)slot;
                    else
                    {
                        int nd = (slot >> 1) - 1;
                        uint dist = (uint)(2 | (slot & 1)) << nd;
                        if (slot < 14) dist += (uint)RevTree(posDec, (int)dist - slot, nd);
                        else
                        {
                            dist += Direct(nd - 4) << 4;
                            dist += (uint)RevTree(align, 0, 4);
                        }
                        rep0 = dist;
                    }
                    if (rep0 == 0xFFFFFFFF) break;   // 끝 표식
                }
                if (rep0 >= dic.Length) throw Bad();
                if (!(rep0 < (uint)dicPos || full)) throw Bad();
                len += 2;
                if (outSize >= 0 && len > remain) throw Bad();
                uint back = rep0 + 1;
                for (int i = 0; i < len; i++) Put(Get(back));
                remain -= len;
            }
            if (dicPos > 0) outp.Write(dic, 0, dicPos);
        }
    }

    static class Codec
    {
        public static void Store(Stream i, Stream o)
        {
            var buf = new byte[1 << 16]; int r;
            while ((r = i.Read(buf, 0, buf.Length)) > 0) o.Write(buf, 0, r);
        }
        public static void Deflate(Stream i, Stream o)
        {
            try
            {
                using (var d = new DeflateStream(i, CompressionMode.Decompress, true)) Store(d, o);
            }
            catch (InvalidDataException) { throw new ArchiveException("압축 데이터가 손상되었습니다."); }
        }
        public static void Deflate64(Stream i, Stream o) { new Inflater(i, o, true).Run(); }
        public static void BZip2(Stream i, Stream o) { new BZip2Decoder(i, o).Run(); }
        /// <summary>ZIP/EGG 방식: 버전(2) + 속성 길이(2) + 속성 + 데이터.</summary>
        public static void LzmaWithHeader(Stream i, Stream o, long usize)
        {
            byte[] h = Bin.ReadExact(i, 4);
            int plen = Bin.U16(h, 2);
            if (plen < 5 || plen > 64) throw new ArchiveException("LZMA 헤더가 올바르지 않습니다.");
            byte[] props = Bin.ReadExact(i, plen);
            new LzmaDecoder(i).Run(props, o, usize);
        }
    }
}
