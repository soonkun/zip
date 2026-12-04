using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("새싹이의 볏짚")]
[assembly: System.Reflection.AssemblyProduct("새싹이의 볏짚")]
[assembly: System.Reflection.AssemblyDescription("내부망용 압축/해제 도구 (ZIP, EGG, ALZ, 분할 압축)")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace IntraZip
{
    static class Program
    {
        // 명령줄로 실행했을 때 결과를 부모 콘솔 창에 출력하기 위한 용도로만 쓴다.
        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--uninstall")
            {
                // 설정 > 앱 에서 제거를 눌렀을 때
                Application.EnableVisualStyles();
                if (MessageBox.Show("새싹이의 볏짚 등록(바로 가기, 파일 연결)을 제거할까요?", "새싹이의 볏짚 제거", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 0;
                MessageBox.Show(string.Join("\r\n", Installer.Uninstall().ToArray()), "새싹이의 볏짚 제거", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            if (args.Length > 0 && Cli.IsCommand(args[0]))
            {
                AttachConsole(-1);
                return Cli.Run(args);
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args));
            return 0;
        }
    }

    static class Cli
    {
        public static bool IsCommand(string a)
        {
            switch (a.ToLowerInvariant())
            {
                case "x": case "l": case "a": case "split": case "join": case "install": case "uninstall": case "help": case "-h": case "--help": case "/?": return true;
            }
            return false;
        }

        const string Usage =
@"새싹이의 볏짚 - 내부망용 압축/해제 도구

  byeotzip l <압축파일>                         목록 보기
  byeotzip x <압축파일> [-o 폴더] [-p 암호] [-ow|-skip|-rename]
                                                압축 풀기 (ZIP, EGG, ALZ, 분할 볼륨)
  byeotzip a <결과.zip> <파일/폴더...> [-p 암호] [-v 크기] [-l 0|1|2]
                                                압축하기 (-v 100m 처럼 주면 .001 .002 로 분할)
  byeotzip split <파일> <크기>                  파일 나누기 (예: 700m, 1g)
  byeotzip join <파일.001> [결과파일]           나눈 파일 합치기
  byeotzip install [here]                       현재 사용자에게 설치(등록). here = 복사하지 않고 지금 위치 그대로
  byeotzip uninstall                            등록 제거

  인자 없이 실행하면 창이 열립니다.";

        public static int Run(string[] a)
        {
            var job = new Job();
            try
            {
                string cmd = a[0].ToLowerInvariant();
                var pos = new List<string>(); var opt = new Dictionary<string, string>();
                for (int i = 1; i < a.Length; i++)
                {
                    string s = a[i];
                    if (s == "-o" || s == "-p" || s == "-v" || s == "-l")
                    {
                        if (i + 1 >= a.Length) throw new ArchiveException(s + " 뒤에 값이 필요합니다.");
                        opt[s] = a[++i];
                    }
                    else if (s == "-ow" || s == "-skip" || s == "-rename") opt["mode"] = s;
                    else pos.Add(s);
                }
                string pw; opt.TryGetValue("-p", out pw);

                if (cmd == "install")
                {
                    var io = new Installer.Options();
                    if (pos.Contains("here")) io.Copy = false;
                    foreach (string line in Installer.Install(io)) Console.WriteLine(line);
                    return 0;
                }
                if (cmd == "uninstall")
                {
                    foreach (string line in Installer.Uninstall()) Console.WriteLine(line);
                    return 0;
                }
                if (cmd == "l" && pos.Count == 1)
                {
                    using (var r = ArchiveOpener.Open(pos[0]))
                    {
                        Console.WriteLine("형식: " + r.Format + (r.VolumeFiles.Count > 1 ? " (볼륨 " + r.VolumeFiles.Count + "개)" : ""));
                        foreach (var e in r.Entries)
                            Console.WriteLine(string.Format("{0,14} {1,-19} {2,-16} {3}", e.IsDir ? "<폴더>" : e.Size.ToString("N0"),
                                e.Time.HasValue ? e.Time.Value.ToString("yyyy-MM-dd HH:mm:ss") : "", e.Method, e.Name));
                        Console.WriteLine("항목 " + r.Entries.Count + "개, 전체 " + Bin.FormatSize(r.TotalSize));
                    }
                    return 0;
                }
                if (cmd == "x" && pos.Count == 1)
                {
                    string dest; if (!opt.TryGetValue("-o", out dest)) dest = ".";
                    string mode; opt.TryGetValue("mode", out mode);
                    int ow = mode == "-skip" ? 1 : mode == "-rename" ? 2 : 0;
                    bool asked = false;
                    job.PasswordPrompt = delegate (bool wrong) { if (wrong || asked) return null; asked = true; return pw; };
                    ExtractContext ctx;
                    try { ctx = Ops.Extract(pos[0], dest, ow, null, job); }
                    catch (OperationCanceledException) { Console.Error.WriteLine("오류: 암호가 필요하거나 올바르지 않습니다. (-p 암호)"); return 2; }
                    foreach (string er in ctx.Errors) Console.Error.WriteLine("실패: " + er);
                    Console.WriteLine("완료: 성공 " + ctx.Ok + ", 건너뜀 " + ctx.Skipped + ", 실패 " + ctx.Errors.Count + " -> " + ctx.DestDir);
                    return ctx.Errors.Count == 0 ? 0 : 1;
                }
                if (cmd == "a" && pos.Count >= 2)
                {
                    var zo = new ZipOptions();
                    zo.Password = pw;
                    string v; if (opt.TryGetValue("-v", out v)) zo.VolumeSize = Bin.ParseSize(v);
                    string l; if (opt.TryGetValue("-l", out l)) zo.Level = int.Parse(l);
                    var items = ZipCreator.Collect(pos.GetRange(1, pos.Count - 1), pos[0], job);
                    var files = ZipCreator.Create(pos[0], items, zo, job);
                    foreach (string wn in job.Warnings) Console.Error.WriteLine("경고: " + wn);
                    foreach (string f in files) Console.WriteLine("만듦: " + f);
                    return 0;
                }
                if (cmd == "split" && pos.Count == 2)
                {
                    foreach (string f in Ops.Split(pos[0], Bin.ParseSize(pos[1]), job)) Console.WriteLine("만듦: " + f);
                    return 0;
                }
                if (cmd == "join" && (pos.Count == 1 || pos.Count == 2))
                {
                    Console.WriteLine("만듦: " + Ops.Join(pos[0], pos.Count == 2 ? pos[1] : null, job));
                    return 0;
                }
                Console.WriteLine(Usage);
                return cmd == "help" || cmd == "-h" || cmd == "--help" || cmd == "/?" ? 0 : 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("오류: " + ex.Message);
                return 1;
            }
        }
    }
}
