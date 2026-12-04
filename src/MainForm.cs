using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace IntraZip
{
    sealed class PasswordDialog : Form
    {
        readonly TextBox box = new TextBox();
        PasswordDialog(bool wrong)
        {
            Text = "암호 입력"; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent; ClientSize = new Size(340, 120); ShowInTaskbar = false;
            Font = new Font("맑은 고딕", 9f);
            var lb = new Label(); lb.SetBounds(12, 12, 316, 20);
            lb.Text = wrong ? "암호가 올바르지 않습니다. 다시 입력하세요." : "암호가 걸린 파일입니다. 암호를 입력하세요.";
            if (wrong) lb.ForeColor = Color.Firebrick;
            box.SetBounds(12, 38, 240, 23); box.UseSystemPasswordChar = true;
            var show = new CheckBox(); show.Text = "표시"; show.SetBounds(262, 38, 70, 23);
            show.CheckedChanged += delegate { box.UseSystemPasswordChar = !show.Checked; };
            var ok = new Button(); ok.Text = "확인"; ok.SetBounds(166, 80, 78, 28); ok.DialogResult = DialogResult.OK;
            var cancel = new Button(); cancel.Text = "취소"; cancel.SetBounds(250, 80, 78, 28); cancel.DialogResult = DialogResult.Cancel;
            Controls.AddRange(new Control[] { lb, box, show, ok, cancel });
            AcceptButton = ok; CancelButton = cancel;
        }
        public static string Ask(IWin32Window owner, bool wrong)
        {
            using (var d = new PasswordDialog(wrong))
                return d.ShowDialog(owner) == DialogResult.OK && d.box.Text.Length > 0 ? d.box.Text : null;
        }
    }

    sealed class MainForm : Form
    {
        readonly TabControl tabs = new TabControl();
        readonly ProgressBar bar = new ProgressBar();
        readonly Label status = new Label();
        readonly Button cancelBtn = new Button();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        Job job; Thread worker;

        // 풀기
        TextBox exPath, exDest; ListView exList; ComboBox exOver; CheckBox exOpen; Label exInfo; Button exRun;
        // 압축
        ListBox cpList; TextBox cpOut, cpPw; ComboBox cpLevel, cpSplit; Button cpRun;
        // 분할/합치기
        TextBox spFile, jnFile; ComboBox spSize;

        const AnchorStyles L = AnchorStyles.Left, T = AnchorStyles.Top, R = AnchorStyles.Right, B = AnchorStyles.Bottom;
        const int W = 740, H = 440;

        static C Put<C>(Control parent, C c, string text, int x, int y, int w, int h, AnchorStyles a) where C : Control
        {
            c.Text = text; c.SetBounds(x, y, w, h); c.Anchor = a; parent.Controls.Add(c);
            return c;
        }
        static Label Lbl(Control parent, string text, int x, int y, int w, AnchorStyles a)
        {
            var l = Put(parent, new Label(), text, x, y, w, 20, a);
            l.TextAlign = ContentAlignment.MiddleLeft;
            return l;
        }
        Panel Page(string title)
        {
            var tp = new TabPage(title); tp.UseVisualStyleBackColor = true;
            var p = new Panel(); p.Size = new Size(W, H);
            tabs.TabPages.Add(tp);
            tp.Tag = p;
            return p;
        }
        void Attach()
        {
            foreach (TabPage tp in tabs.TabPages) { var p = (Panel)tp.Tag; tp.Controls.Add(p); p.Dock = DockStyle.Fill; }
        }

        public MainForm(string[] openPaths)
        {
            Text = "새싹이의 볏짚 - 압축 풀기 / 압축 / 분할";
            Font = new Font("맑은 고딕", 9f);
            try { using (var st = typeof(MainForm).Assembly.GetManifestResourceStream("app.ico")) if (st != null) Icon = new Icon(st); } catch { }
            ClientSize = new Size(W + 16, H + 110); MinimumSize = new Size(640, 480);
            StartPosition = FormStartPosition.CenterScreen;
            AllowDrop = true;
            DragEnter += delegate (object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += OnDrop;

            var bottom = new Panel(); bottom.Dock = DockStyle.Bottom; bottom.Height = 62; bottom.Size = new Size(W + 16, 62);
            Put(bottom, bar, "", 10, 8, W - 100, 20, L | T | R); bar.Maximum = 1000;
            Put(bottom, cancelBtn, "취소", W - 80, 5, 86, 26, T | R); cancelBtn.Enabled = false;
            cancelBtn.Click += delegate { if (job != null) job.Cancel = true; };
            Put(bottom, status, "압축 파일이나 압축할 파일을 창에 끌어다 놓아도 됩니다.", 10, 34, W - 4, 20, L | T | R);
            status.AutoEllipsis = true;
            tabs.Dock = DockStyle.Fill;

            BuildExtract(Page("압축 풀기"));
            BuildCompress(Page("압축하기"));
            BuildSplit(Page("파일 분할 / 합치기"));
            BuildInstall(Page("설치 / 연결"));
            Controls.Add(tabs); Controls.Add(bottom);
            Attach();

            timer.Interval = 100; timer.Tick += Tick;
            FormClosing += delegate (object s, FormClosingEventArgs e)
            {
                if (worker != null && worker.IsAlive)
                {
                    if (MessageBox.Show(this, "작업이 진행 중입니다. 취소하고 닫을까요?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    { job.Cancel = true; worker.Join(5000); }
                    else e.Cancel = true;
                }
            };
            if (openPaths != null && openPaths.Length > 0) Shown += delegate { HandlePaths(openPaths, true); };
        }

        // ───────── 압축 풀기 ─────────
        void BuildExtract(Panel p)
        {
            Lbl(p, "압축 파일", 10, 12, 70, L | T);
            exPath = Put(p, new TextBox(), "", 84, 11, W - 200, 23, L | T | R); exPath.ReadOnly = true;
            Put(p, new Button(), "열기...", W - 108, 9, 98, 27, T | R).Click += delegate
            {
                using (var d = new OpenFileDialog())
                {
                    d.Filter = "압축 파일|*.zip;*.egg;*.alz;*.001;*.z01|모든 파일|*.*";
                    if (d.ShowDialog(this) == DialogResult.OK) LoadArchive(d.FileName);
                }
            };
            exList = Put(p, new ListView(), "", 10, 44, W - 20, H - 150, L | T | R | B);
            exList.View = View.Details; exList.FullRowSelect = true; exList.GridLines = true;
            exList.Columns.Add("이름", 360); exList.Columns.Add("크기", 90, HorizontalAlignment.Right);
            exList.Columns.Add("압축 크기", 90, HorizontalAlignment.Right); exList.Columns.Add("수정한 날짜", 130); exList.Columns.Add("방식", 110);
            exInfo = Lbl(p, "", 10, H - 102, W - 20, L | R | B);
            Lbl(p, "풀 위치", 10, H - 74, 70, L | B);
            exDest = Put(p, new TextBox(), "", 84, H - 75, W - 200, 23, L | R | B);
            Put(p, new Button(), "찾아보기...", W - 108, H - 77, 98, 27, R | B).Click += delegate
            {
                using (var d = new FolderBrowserDialog())
                {
                    d.Description = "압축을 풀 폴더";
                    if (Directory.Exists(exDest.Text)) d.SelectedPath = exDest.Text;
                    if (d.ShowDialog(this) == DialogResult.OK) exDest.Text = d.SelectedPath;
                }
            };
            Lbl(p, "같은 이름", 10, H - 40, 70, L | B);
            exOver = Put(p, new ComboBox(), "", 84, H - 41, 190, 23, L | B); exOver.DropDownStyle = ComboBoxStyle.DropDownList;
            exOver.Items.AddRange(new object[] { "덮어쓰기", "건너뛰기", "새 이름으로 저장 (2)" }); exOver.SelectedIndex = 2;
            exOpen = Put(p, new CheckBox(), "끝나면 폴더 열기", 290, H - 40, 150, 22, L | B); exOpen.Checked = true;
            exRun = Put(p, new Button(), "압축 풀기", W - 150, H - 46, 140, 34, R | B);
            exRun.Click += delegate { RunExtract(); };
            exRun.Enabled = false;
        }

        void LoadArchive(string path)
        {
            tabs.SelectedIndex = 0;
            exList.Items.Clear(); exInfo.Text = ""; exRun.Enabled = false;
            try
            {
                Cursor = Cursors.WaitCursor;
                using (var r = ArchiveOpener.Open(path))
                {
                    exPath.Text = path;
                    exList.BeginUpdate();
                    int shown = 0, enc = 0, files = 0;
                    foreach (var e in r.Entries)
                    {
                        if (e.Encrypted) enc++;
                        if (!e.IsDir) files++;
                        if (shown >= 5000) continue;
                        var it = new ListViewItem(e.Name);
                        it.SubItems.Add(e.IsDir ? "" : Bin.FormatSize(e.Size));
                        it.SubItems.Add(e.IsDir ? "" : Bin.FormatSize(e.PackedSize));
                        it.SubItems.Add(e.Time.HasValue ? e.Time.Value.ToString("yyyy-MM-dd HH:mm") : "");
                        it.SubItems.Add(e.IsDir ? "폴더" : e.Method);
                        exList.Items.Add(it); shown++;
                    }
                    exList.EndUpdate();
                    string info = r.Format + " · 파일 " + files + "개 · " + Bin.FormatSize(r.TotalSize);
                    if (r.VolumeFiles.Count > 1) info += " · 분할 볼륨 " + r.VolumeFiles.Count + "개";
                    if (enc > 0) info += " · 암호 걸림";
                    if (r.Entries.Count > shown) info += " · (목록은 앞의 " + shown + "개만 표시)";
                    exInfo.Text = info;

                    string first = r.VolumeFiles.Count > 0 ? r.VolumeFiles[0] : path;
                    string stem = Path.GetFileName(first);
                    foreach (string suf in new[] { ".001", ".z01" }) if (stem.EndsWith(suf, StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - suf.Length);
                    stem = Path.GetFileNameWithoutExtension(stem);
                    if (stem.EndsWith(".vol1", StringComparison.OrdinalIgnoreCase)) stem = stem.Substring(0, stem.Length - 5);
                    if (stem.Length == 0) stem = "압축풀기";
                    exDest.Text = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), stem);
                    exRun.Enabled = true;
                }
            }
            catch (Exception ex)
            {
                exPath.Text = "";
                MessageBox.Show(this, ex.Message, "열 수 없음", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { Cursor = Cursors.Default; }
        }

        void RunExtract()
        {
            string path = exPath.Text, dest = exDest.Text.Trim(); int ow = exOver.SelectedIndex; bool open = exOpen.Checked;
            if (path.Length == 0 || dest.Length == 0) return;
            ExtractContext ctx = null;
            Start(delegate (Job j) { ctx = Ops.Extract(path, dest, ow, null, j); }, delegate
            {
                var sb = new StringBuilder();
                sb.AppendLine("성공 " + ctx.Ok + "개" + (ctx.Skipped > 0 ? ", 건너뜀 " + ctx.Skipped + "개" : "") + (ctx.Errors.Count > 0 ? ", 실패 " + ctx.Errors.Count + "개" : ""));
                sb.AppendLine(ctx.DestDir);
                AppendList(sb, "실패한 항목", ctx.Errors);
                MessageBox.Show(this, sb.ToString(), "압축 풀기 완료", MessageBoxButtons.OK, ctx.Errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                // 탐색기로 결과 폴더만 연다. 풀린 파일을 실행하지 않는다.
                if (open && ctx.Ok > 0 && Directory.Exists(ctx.DestDir))
                {
                    try { System.Diagnostics.Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),"\"" + ctx.DestDir + "\""); } catch { }
                }
            });
        }

        static void AppendList(StringBuilder sb, string title, List<string> items)
        {
            if (items.Count == 0) return;
            sb.AppendLine(); sb.AppendLine("[" + title + "]");
            for (int i = 0; i < items.Count && i < 12; i++) sb.AppendLine("· " + items[i]);
            if (items.Count > 12) sb.AppendLine("... 외 " + (items.Count - 12) + "개");
        }

        // ───────── 압축하기 ─────────
        void BuildCompress(Panel p)
        {
            Lbl(p, "압축할 파일과 폴더 (끌어다 놓기 가능)", 10, 10, 400, L | T);
            cpList = Put(p, new ListBox(), "", 10, 34, W - 130, H - 180, L | T | R | B);
            cpList.SelectionMode = SelectionMode.MultiExtended; cpList.HorizontalScrollbar = true; cpList.IntegralHeight = false;
            Put(p, new Button(), "파일 추가...", W - 112, 34, 102, 28, T | R).Click += delegate
            {
                using (var d = new OpenFileDialog())
                {
                    d.Multiselect = true; d.Filter = "모든 파일|*.*";
                    if (d.ShowDialog(this) == DialogResult.OK) AddInputs(d.FileNames);
                }
            };
            Put(p, new Button(), "폴더 추가...", W - 112, 66, 102, 28, T | R).Click += delegate
            {
                using (var d = new FolderBrowserDialog())
                    if (d.ShowDialog(this) == DialogResult.OK) AddInputs(new[] { d.SelectedPath });
            };
            Put(p, new Button(), "선택 제거", W - 112, 98, 102, 28, T | R).Click += delegate
            {
                for (int i = cpList.SelectedIndices.Count - 1; i >= 0; i--) cpList.Items.RemoveAt(cpList.SelectedIndices[i]);
            };
            Put(p, new Button(), "모두 제거", W - 112, 130, 102, 28, T | R).Click += delegate { cpList.Items.Clear(); };

            Lbl(p, "저장 위치", 10, H - 134, 70, L | B);
            cpOut = Put(p, new TextBox(), "", 84, H - 135, W - 200, 23, L | R | B);
            Put(p, new Button(), "찾아보기...", W - 108, H - 137, 98, 27, R | B).Click += delegate
            {
                using (var d = new SaveFileDialog())
                {
                    d.Filter = "ZIP 파일|*.zip"; d.OverwritePrompt = false;
                    if (cpOut.Text.Length > 0) { try { d.InitialDirectory = Path.GetDirectoryName(cpOut.Text); d.FileName = Path.GetFileName(cpOut.Text); } catch { } }
                    if (d.ShowDialog(this) == DialogResult.OK) cpOut.Text = d.FileName;
                }
            };
            Lbl(p, "압축 수준", 10, H - 102, 70, L | B);
            cpLevel = Put(p, new ComboBox(), "", 84, H - 103, 150, 23, L | B); cpLevel.DropDownStyle = ComboBoxStyle.DropDownList;
            cpLevel.Items.AddRange(new object[] { "저장만 (압축 안 함)", "빠르게", "보통" }); cpLevel.SelectedIndex = 2;
            Lbl(p, "분할 크기", 256, H - 102, 64, L | B);
            cpSplit = Put(p, new ComboBox(), "", 322, H - 103, 150, 23, L | B);
            cpSplit.Items.AddRange(new object[] { "분할 안 함", "10MB", "100MB", "650MB (CD)", "1GB", "2GB", "4095MB (FAT32)" }); cpSplit.SelectedIndex = 0;
            Lbl(p, "← 직접 입력 가능 (예: 50MB)", 478, H - 102, 220, L | B).ForeColor = SystemColors.GrayText;
            Lbl(p, "암호", 10, H - 70, 70, L | B);
            cpPw = Put(p, new TextBox(), "", 84, H - 71, 150, 23, L | B); cpPw.UseSystemPasswordChar = true;
            var show = Put(p, new CheckBox(), "표시", 244, H - 70, 60, 22, L | B);
            show.CheckedChanged += delegate { cpPw.UseSystemPasswordChar = !show.Checked; };
            Lbl(p, "비워 두면 암호 없음 · 입력하면 AES-256", 310, H - 70, 280, L | B).ForeColor = SystemColors.GrayText;
            cpRun = Put(p, new Button(), "압축하기", W - 150, H - 46, 140, 34, R | B);
            cpRun.Click += delegate { RunCompress(); };
        }

        void AddInputs(IEnumerable<string> paths)
        {
            foreach (string s in paths)
            {
                if (!cpList.Items.Contains(s)) cpList.Items.Add(s);
            }
            if (cpOut.Text.Length == 0 && cpList.Items.Count > 0)
            {
                string first = ((string)cpList.Items[0]).TrimEnd('\\');
                string dir = Path.GetDirectoryName(first);
                if (!string.IsNullOrEmpty(dir)) cpOut.Text = Path.Combine(dir, Path.GetFileNameWithoutExtension(first) + ".zip");
            }
        }

        void RunCompress()
        {
            if (cpList.Items.Count == 0) { MessageBox.Show(this, "압축할 파일이나 폴더를 추가하세요.", Text); return; }
            string outPath = cpOut.Text.Trim();
            if (outPath.Length == 0) { MessageBox.Show(this, "저장 위치를 지정하세요.", Text); return; }
            if (!outPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) outPath += ".zip";
            var zo = new ZipOptions();
            zo.Level = cpLevel.SelectedIndex; zo.Password = cpPw.Text.Length > 0 ? cpPw.Text : null;
            try
            {
                outPath = Path.GetFullPath(outPath);
                string sp = cpSplit.Text.Trim();
                if (sp.Length > 0 && !sp.StartsWith("분할")) zo.VolumeSize = Bin.ParseSize(sp);
                if (zo.VolumeSize != 0 && zo.VolumeSize < 65536) throw new ArchiveException("분할 크기는 64KB 이상이어야 합니다.");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            string probe = zo.VolumeSize > 0 ? outPath + ".001" : outPath;
            if ((File.Exists(outPath) || File.Exists(probe)) &&
                MessageBox.Show(this, "같은 이름의 압축 파일이 이미 있습니다. 덮어쓸까요?\n" + probe, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            var inputs = new List<string>(); foreach (object o in cpList.Items) inputs.Add((string)o);
            List<string> files = null; int count = 0;
            Start(delegate (Job j)
            {
                j.Current = "파일 목록을 만드는 중...";
                var items = ZipCreator.Collect(inputs, outPath, j);
                count = items.Count;
                files = ZipCreator.Create(outPath, items, zo, j);
            }, delegate
            {
                long size = 0; foreach (string f in files) size += new FileInfo(f).Length;
                var sb = new StringBuilder();
                sb.AppendLine("항목 " + count + "개 → " + Bin.FormatSize(size) + (files.Count > 1 ? " (분할 " + files.Count + "개)" : ""));
                sb.AppendLine(files[0]);
                if (files.Count > 1) sb.AppendLine("~ " + Path.GetFileName(files[files.Count - 1]));
                if (files.Count > 1) { sb.AppendLine(); sb.AppendLine("풀 때는 모든 조각을 한 폴더에 두고 .001 파일을 여세요."); }
                AppendList(sb, "경고", job.Warnings);
                MessageBox.Show(this, sb.ToString(), "압축 완료", MessageBoxButtons.OK, job.Warnings.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            });
        }

        // ───────── 분할 / 합치기 ─────────
        void BuildSplit(Panel p)
        {
            var g1 = Put(p, new GroupBox(), "파일 나누기 (어떤 파일이든 .001, .002 ... 로 자릅니다)", 10, 10, W - 20, 120, L | T | R);
            Lbl(g1, "파일", 12, 28, 60, L | T);
            spFile = Put(g1, new TextBox(), "", 76, 27, W - 220, 23, L | T | R);
            Put(g1, new Button(), "찾아보기...", W - 136, 25, 98, 27, T | R).Click += delegate
            {
                using (var d = new OpenFileDialog()) if (d.ShowDialog(this) == DialogResult.OK) spFile.Text = d.FileName;
            };
            Lbl(g1, "조각 크기", 12, 66, 60, L | T);
            spSize = Put(g1, new ComboBox(), "", 76, 65, 150, 23, L | T);
            spSize.Items.AddRange(new object[] { "10MB", "100MB", "650MB (CD)", "1GB", "2GB", "4095MB (FAT32)" }); spSize.SelectedIndex = 1;
            Put(g1, new Button(), "나누기", W - 176, 74, 138, 34, T | R).Click += delegate { RunSplit(); };

            var g2 = Put(p, new GroupBox(), "파일 합치기 (.001 부터 이어지는 조각을 하나로)", 10, 144, W - 20, 100, L | T | R);
            Lbl(g2, "첫 조각", 12, 28, 60, L | T);
            jnFile = Put(g2, new TextBox(), "", 76, 27, W - 220, 23, L | T | R);
            Put(g2, new Button(), "찾아보기...", W - 136, 25, 98, 27, T | R).Click += delegate
            {
                using (var d = new OpenFileDialog())
                {
                    d.Filter = "첫 번째 조각 (*.001)|*.001|모든 파일|*.*";
                    if (d.ShowDialog(this) == DialogResult.OK) jnFile.Text = d.FileName;
                }
            };
            Put(g2, new Button(), "합치기", W - 176, 58, 138, 34, T | R).Click += delegate { RunJoin(); };
            Lbl(p, "※ 분할된 압축 파일(.zip.001)은 합치지 않고도 '압축 풀기' 탭에서 바로 풀 수 있습니다.", 12, 256, W - 30, L | T | R).ForeColor = SystemColors.GrayText;
        }

        void RunSplit()
        {
            string f = spFile.Text.Trim(); long size;
            try
            {
                if (!File.Exists(f)) throw new ArchiveException("나눌 파일을 지정하세요.");
                size = Bin.ParseSize(spSize.Text);
                if (size < 65536) throw new ArchiveException("조각 크기는 64KB 이상이어야 합니다.");
                if (new FileInfo(f).Length / size > 9999) throw new ArchiveException("조각이 너무 많아집니다. 크기를 키우세요.");
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            if (File.Exists(f + ".001") && MessageBox.Show(this, "이미 조각 파일이 있습니다. 덮어쓸까요?\n" + f + ".001", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            List<string> files = null;
            Start(delegate (Job j) { files = Ops.Split(f, size, j); }, delegate
            {
                MessageBox.Show(this, "조각 " + files.Count + "개를 만들었습니다.\n" + files[0] + "\n~ " + Path.GetFileName(files[files.Count - 1]), "나누기 완료", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }

        void RunJoin()
        {
            string f = jnFile.Text.Trim();
            if (!File.Exists(f)) { MessageBox.Show(this, "첫 번째 조각(.001)을 지정하세요.", Text); return; }
            var m = System.Text.RegularExpressions.Regex.Match(Path.GetFullPath(f), @"^(.*)\.(\d{3,})$");
            if (!m.Success) { MessageBox.Show(this, ".001 처럼 숫자로 끝나는 조각 파일을 지정하세요.", Text); return; }
            string outPath = m.Groups[1].Value;
            if (File.Exists(outPath) && MessageBox.Show(this, "결과 파일이 이미 있습니다. 덮어쓸까요?\n" + outPath, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            string result = null;
            Start(delegate (Job j) { result = Ops.Join(f, outPath, j); }, delegate
            {
                MessageBox.Show(this, "합쳤습니다.\n" + result, "합치기 완료", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });
        }

        // ───────── 설치 / 연결 (선택 기능) ─────────
        Label inStatus; TextBox inLog;
        void BuildInstall(Panel p)
        {
            inStatus = Lbl(p, "", 12, 10, W - 24, L | T | R);
            inStatus.Font = new Font(Font, FontStyle.Bold);
            var note = Lbl(p, "설치하지 않아도 byeotzip.exe 만으로 모든 기능을 쓸 수 있습니다. 설치는 바로 가기와 파일 연결을 만들어 주는 선택 기능입니다.\r\n관리자 권한이 필요 없고, 현재 사용자 범위에만 기록합니다. [제거]를 누르면 모두 되돌립니다.", 12, 34, W - 24, L | T | R);
            note.Height = 40; note.ForeColor = SystemColors.GrayText;

            var g = Put(p, new GroupBox(), "설치 위치", 10, 80, W - 20, 78, L | T | R);
            var rCopy = Put(g, new RadioButton(), "사용자 프로그램 폴더에 복사해서 설치  (" + Installer.DefaultDir + ")", 14, 22, W - 60, 22, L | T | R);
            var rHere = Put(g, new RadioButton(), "지금 위치 그대로 등록  (" + Path.GetDirectoryName(Installer.SelfPath) + ")", 14, 46, W - 60, 22, L | T | R);
            rCopy.Checked = true;

            var cStart = Put(p, new CheckBox(), "시작 메뉴 바로 가기", 24, 168, 200, 22, L | T);
            var cDesk = Put(p, new CheckBox(), "바탕화면 바로 가기", 240, 168, 200, 22, L | T);
            var cAssoc = Put(p, new CheckBox(), ".egg / .alz 더블클릭하면 새싹이의 볏짚으로 열기", 24, 194, 400, 22, L | T);
            var cMenu = Put(p, new CheckBox(), ".zip / .egg / .alz 우클릭 메뉴에 '새싹이의 볏짚으로 열기' 추가", 24, 220, 500, 22, L | T);
            var cSend = Put(p, new CheckBox(), "우클릭 → 보내기 메뉴에 '새싹이의 볏짚으로 압축' 추가", 24, 246, 500, 22, L | T);
            foreach (var c in new[] { cStart, cDesk, cAssoc, cMenu, cSend }) c.Checked = true;
            Lbl(p, "※ .zip 더블클릭은 Windows 기본 동작을 바꾸지 않습니다. 바꾸려면 .zip 우클릭 → 연결 프로그램 → 새싹이의 볏짚 → 항상.", 24, 272, W - 40, L | T | R).ForeColor = SystemColors.GrayText;

            var bInst = Put(p, new Button(), "설치", W - 300, 300, 140, 34, T | R);
            var bUn = Put(p, new Button(), "제거", W - 150, 300, 140, 34, T | R);
            inLog = Put(p, new TextBox(), "", 10, 344, W - 20, H - 354, L | T | R | B);
            inLog.Multiline = true; inLog.ReadOnly = true; inLog.ScrollBars = ScrollBars.Vertical;

            bInst.Click += delegate
            {
                var o = new Installer.Options();
                o.Copy = rCopy.Checked; o.StartMenu = cStart.Checked; o.Desktop = cDesk.Checked;
                o.Assoc = cAssoc.Checked; o.ContextMenu = cMenu.Checked; o.SendTo = cSend.Checked;
                inLog.Text = string.Join("\r\n", Installer.Install(o).ToArray());
                RefreshInstall();
            };
            bUn.Click += delegate
            {
                if (MessageBox.Show(this, "새싹이의 볏짚 등록(바로 가기, 파일 연결)을 제거할까요?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                inLog.Text = string.Join("\r\n", Installer.Uninstall().ToArray());
                RefreshInstall();
            };
            RefreshInstall();
        }

        void RefreshInstall()
        {
            string exe = Installer.InstalledExe();
            inStatus.Text = exe == null ? "현재 상태: 설치(등록)되어 있지 않습니다." : "현재 상태: 설치됨 - " + exe + (File.Exists(exe) ? "" : "  (파일이 없습니다. 다시 설치하세요)");
        }

        // ───────── 공통 ─────────
        void OnDrop(object sender, DragEventArgs e)
        {
            if (worker != null && worker.IsAlive) return;
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0) return;
            HandlePaths(paths, false);
        }

        /// <summary>끌어다 놓았거나 더블클릭(연결 프로그램)으로 넘어온 경로를 처리한다.</summary>
        void HandlePaths(string[] paths, bool startup)
        {
            if (!startup && tabs.SelectedIndex == 1) { AddInputs(paths); return; }
            if (!startup && tabs.SelectedIndex == 2 && File.Exists(paths[0]))
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(paths[0], @"\.\d{3,}$")) jnFile.Text = paths[0]; else spFile.Text = paths[0];
                return;
            }
            string lower = paths[0].ToLowerInvariant();
            bool looksArchive = paths.Length == 1 && File.Exists(paths[0]) &&
                (lower.EndsWith(".zip") || lower.EndsWith(".egg") || lower.EndsWith(".alz") || System.Text.RegularExpressions.Regex.IsMatch(lower, @"\.(\d{3,}|z\d\d)$"));
            if (looksArchive) LoadArchive(paths[0]);
            else { tabs.SelectedIndex = 1; AddInputs(paths); }
        }

        void SetBusy(bool busy)
        {
            tabs.Enabled = !busy; cancelBtn.Enabled = busy;
            if (busy) timer.Start(); else timer.Stop();
        }

        void Tick(object sender, EventArgs e)
        {
            if (job == null) return;
            long total = Interlocked.Read(ref job.Total), done = Interlocked.Read(ref job.Done);
            int v = total > 0 ? (int)Math.Max(0, Math.Min(1000, done * 1000 / total)) : 0;
            if (bar.Value != v) bar.Value = v;
            string cur = job.Current;
            status.Text = (total > 0 ? (v / 10) + "%  " : "") + cur;
        }

        void Start(Action<Job> work, Action done)
        {
            if (worker != null && worker.IsAlive) return;
            job = new Job();
            job.PasswordPrompt = delegate (bool wrong) { return (string)Invoke(new Func<string>(delegate { return PasswordDialog.Ask(this, wrong); })); };
            bar.Value = 0; SetBusy(true);
            var j = job;
            worker = new Thread(delegate ()
            {
                Exception err = null;
                try { work(j); } catch (Exception ex) { err = ex; }
                try { BeginInvoke(new Action(delegate { Finish(err, done); })); } catch { }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        void Finish(Exception err, Action done)
        {
            SetBusy(false);
            if (err == null)
            {
                bar.Value = 1000; status.Text = "완료";
                try { done(); } catch (Exception ex) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
            }
            else if (err is OperationCanceledException) { bar.Value = 0; status.Text = "취소했습니다."; }
            else
            {
                bar.Value = 0; status.Text = "실패";
                MessageBox.Show(this, err.Message, "오류", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
