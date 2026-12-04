using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;

namespace IntraZip
{
    /// <summary>
    /// 선택 기능: 현재 사용자 범위에만 설치(등록)한다.
    /// - 관리자 권한을 요구하지 않는다. HKEY_CURRENT_USER 와 사용자 폴더에만 쓴다.
    /// - 별도 설치 프로그램, 임시 폴더 풀기, 다른 실행 파일 호출이 없다.
    /// - 서비스, 시작 프로그램, 예약 작업을 등록하지 않는다.
    /// - 사용자가 [설치]를 눌렀을 때만 동작하고, [제거]로 모두 되돌린다.
    /// </summary>
    static class Installer
    {
        const string ProgId = "Byeotzip.Archive";
        const string Classes = @"Software\Classes\";
        const string UninstKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Byeotzip";
        const string ExeName = "byeotzip.exe";
        static readonly string[] AllExts = { ".zip", ".egg", ".alz" };
        static readonly string[] DefaultExts = { ".egg", ".alz" };   // .zip 기본 연결은 Windows 것을 건드리지 않는다

        public sealed class Options
        {
            public bool Copy = true, StartMenu = true, Desktop = true, Assoc = true, ContextMenu = true, SendTo = true;
        }

        [DllImport("shell32.dll")] static extern void SHChangeNotify(int eventId, int flags, IntPtr a, IntPtr b);

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }
        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
        interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder f, int cch, IntPtr pfd, int flags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetHotkey(out short k);
            void SetHotkey(short k);
            void GetShowCmd(out int c);
            void SetShowCmd(int c);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int cch, out int i);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string s, int i);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string s, int reserved);
            void Resolve(IntPtr hwnd, int flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string s);
        }

        public static string SelfPath { get { return Path.GetFullPath(System.Reflection.Assembly.GetExecutingAssembly().Location); } }
        public static string DefaultDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Byeotzip"); } }

        static string StartLnk { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "새싹이의 볏짚.lnk"); } }
        static string DesktopLnk { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "새싹이의 볏짚.lnk"); } }
        static string SendToLnk { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "새싹이의 볏짚으로 압축.lnk"); } }

        /// <summary>등록된 실행 파일 경로. 등록되어 있지 않으면 null.</summary>
        public static string InstalledExe()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(UninstKey))
                {
                    if (k == null) return null;
                    string dir = k.GetValue("InstallLocation") as string;
                    return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, ExeName);
                }
            }
            catch { return null; }
        }

        static void Step(List<string> log, string what, Action act)
        {
            try { act(); log.Add("[완료] " + what); }
            catch (Exception ex) { log.Add("[실패] " + what + " - " + ex.Message); }
        }

        static void SetValue(string key, string name, object value)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(key)) k.SetValue(name, value);
        }

        static void MakeShortcut(string lnk, string target, string description)
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                link.SetPath(target);
                link.SetWorkingDirectory(Path.GetDirectoryName(target));
                link.SetDescription(description);
                ((IPersistFile)link).Save(lnk, false);
            }
            finally { Marshal.ReleaseComObject(link); }
        }

        public static List<string> Install(Options o)
        {
            var log = new List<string>();
            string self = SelfPath, exe = self;

            if (o.Copy)
            {
                string dest = Path.Combine(DefaultDir, ExeName);
                if (!string.Equals(dest, self, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Directory.CreateDirectory(DefaultDir);
                        File.Copy(self, dest, true);
                        string guide = Path.Combine(Path.GetDirectoryName(self), "사용법.txt");
                        if (File.Exists(guide)) File.Copy(guide, Path.Combine(DefaultDir, "사용법.txt"), true);
                        log.Add("[완료] 프로그램 복사: " + dest);
                    }
                    catch (Exception ex)
                    {
                        log.Add("[실패] 프로그램 복사: " + dest + " - " + ex.Message);
                        log.Add("설치를 중단했습니다. '지금 위치 그대로 등록'을 선택해 다시 시도해 보세요.");
                        return log;
                    }
                }
                exe = dest;
            }
            string cmd = "\"" + exe + "\" \"%1\"";

            Step(log, "연결 프로그램 목록에 새싹이의 볏짚 추가 (.zip .egg .alz)", delegate
            {
                SetValue(Classes + ProgId, "", "압축 파일");
                SetValue(Classes + ProgId + @"\shell\open\command", "", cmd);
                SetValue(Classes + ProgId + @"\DefaultIcon", "", exe + ",0");
                SetValue(Classes + @"Applications\" + ExeName, "FriendlyAppName", "새싹이의 볏짚");
                SetValue(Classes + @"Applications\" + ExeName + @"\shell\open\command", "", cmd);
                foreach (string ext in AllExts)
                {
                    SetValue(Classes + @"Applications\" + ExeName + @"\SupportedTypes", ext, "");
                    SetValue(Classes + ext + @"\OpenWithProgids", ProgId, "");
                }
            });

            if (o.Assoc)
            {
                foreach (string ext in DefaultExts)
                {
                    string e = ext;
                    string current = null;
                    try { using (var k = Registry.ClassesRoot.OpenSubKey(e)) if (k != null) current = k.GetValue("") as string; } catch { }
                    if (string.IsNullOrEmpty(current) || current == ProgId)
                        Step(log, e + " 더블클릭 연결", delegate { SetValue(Classes + e, "", ProgId); });
                    else
                        log.Add("[그대로 둠] " + e + " 은(는) 이미 다른 프로그램(" + current + ")에 연결되어 있습니다. 바꾸려면 파일 우클릭 → 연결 프로그램 → 새싹이의 볏짚 → 항상.");
                }
            }

            if (o.ContextMenu)
                Step(log, "우클릭 메뉴 '새싹이의 볏짚으로 열기' (.zip .egg .alz)", delegate
                {
                    foreach (string ext in AllExts)
                    {
                        string k = Classes + @"SystemFileAssociations\" + ext + @"\shell\Byeotzip";
                        SetValue(k, "", "새싹이의 볏짚으로 열기");
                        SetValue(k + @"\command", "", cmd);
                    }
                });

            if (o.StartMenu) Step(log, "시작 메뉴 바로 가기", delegate { MakeShortcut(StartLnk, exe, "압축 풀기 / 압축 / 분할"); });
            if (o.Desktop) Step(log, "바탕화면 바로 가기", delegate { MakeShortcut(DesktopLnk, exe, "압축 풀기 / 압축 / 분할"); });
            if (o.SendTo) Step(log, "보내기 메뉴 '새싹이의 볏짚으로 압축'", delegate { MakeShortcut(SendToLnk, exe, "선택한 파일을 새싹이의 볏짚으로 압축"); });

            Step(log, "설정 > 앱 목록에 등록", delegate
            {
                SetValue(UninstKey, "DisplayName", "새싹이의 볏짚");
                SetValue(UninstKey, "DisplayVersion", "1.0");
                SetValue(UninstKey, "InstallLocation", Path.GetDirectoryName(exe));
                SetValue(UninstKey, "DisplayIcon", exe);
                SetValue(UninstKey, "UninstallString", "\"" + exe + "\" --uninstall");
                SetValue(UninstKey, "NoModify", 1);
                SetValue(UninstKey, "NoRepair", 1);
                SetValue(UninstKey, "Copied", o.Copy ? 1 : 0);
            });

            try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
            return log;
        }

        static void DeleteTree(string key)
        {
            Registry.CurrentUser.DeleteSubKeyTree(key, false);
        }

        static void PruneEmpty(string key)
        {
            bool empty;
            using (var k = Registry.CurrentUser.OpenSubKey(key))
            {
                if (k == null) return;
                empty = k.ValueCount == 0 && k.SubKeyCount == 0;
            }
            if (empty) Registry.CurrentUser.DeleteSubKey(key, false);
        }

        public static List<string> Uninstall()
        {
            var log = new List<string>();
            string dir = null; bool copied = false;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(UninstKey))
                    if (k != null) { dir = k.GetValue("InstallLocation") as string; copied = Convert.ToInt32(k.GetValue("Copied", 0)) == 1; }
            }
            catch { }

            Step(log, "바로 가기 삭제 (시작 메뉴, 바탕화면, 보내기)", delegate
            {
                foreach (string l in new[] { StartLnk, DesktopLnk, SendToLnk }) if (File.Exists(l)) File.Delete(l);
            });
            Step(log, "파일 연결과 우클릭 메뉴 삭제", delegate
            {
                foreach (string ext in AllExts)
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(Classes + ext + @"\OpenWithProgids", true))
                        if (k != null) k.DeleteValue(ProgId, false);
                    using (var k = Registry.CurrentUser.OpenSubKey(Classes + ext, true))
                        if (k != null && (k.GetValue("") as string) == ProgId) k.DeleteValue("", false);
                    DeleteTree(Classes + @"SystemFileAssociations\" + ext + @"\shell\Byeotzip");
                    // 설치 때 생긴 빈 키만 정리한다(값이나 하위 키가 남아 있으면 건드리지 않는다)
                    PruneEmpty(Classes + ext + @"\OpenWithProgids");
                    PruneEmpty(Classes + ext);
                    PruneEmpty(Classes + @"SystemFileAssociations\" + ext + @"\shell");
                    PruneEmpty(Classes + @"SystemFileAssociations\" + ext);
                }
                DeleteTree(Classes + ProgId);
                DeleteTree(Classes + @"Applications\" + ExeName);
            });
            Step(log, "설정 > 앱 목록에서 삭제", delegate { DeleteTree(UninstKey); });

            if (copied && !string.IsNullOrEmpty(dir) && string.Equals(Path.GetFullPath(dir), DefaultDir, StringComparison.OrdinalIgnoreCase))
            {
                string exe = Path.Combine(dir, ExeName);
                if (string.Equals(exe, SelfPath, StringComparison.OrdinalIgnoreCase))
                    log.Add("[안내] 지금 실행 중인 파일은 스스로 지울 수 없습니다. 창을 닫은 뒤 이 폴더를 직접 지우세요: " + dir);
                else
                    Step(log, "프로그램 파일 삭제: " + dir, delegate
                    {
                        if (File.Exists(exe)) File.Delete(exe);
                        string guide = Path.Combine(dir, "사용법.txt");
                        if (File.Exists(guide)) File.Delete(guide);
                        if (Directory.Exists(dir) && Directory.GetFileSystemEntries(dir).Length == 0) Directory.Delete(dir);
                    });
            }
            try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } catch { }
            return log;
        }
    }
}
