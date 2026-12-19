// Spotify Stretch Setup: installs the Spotify web player app window with the Faster / Slower
// extension for the current Windows user (no admin rights needed).
//
//   Setup.exe              install, with a window
//   Setup.exe /S           install silently
//   Uninstall.exe /uninstall [/S]   remove (the installed copy of Setup.exe; /S keeps saved data)
//
// Built by build-installer.ps1 with the C# compiler that ships with Windows (C# 5).
// SPOTIFY_STRETCH_TEST_ROOT=<folder> puts every file, shortcut and the uninstall entry under that
// folder / a test name, so the installer can be tried without touching a real install.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Setup
{
    const string AppName = "Spotify Stretch";
    const string AppUserModelId = "Chrome.open.spotify.com_/.ChromeProfle.Default";

    static string InstallDir, DesktopDir, ProgramsDir, PinnedDir, RegKey, ProfileDirOverride;
    static bool Silent;

    [STAThread]
    static int Main(string[] args)
    {
        Silent = args.Any(a => a.Equals("/S", StringComparison.OrdinalIgnoreCase));
        string testRoot = Environment.GetEnvironmentVariable("SPOTIFY_STRETCH_TEST_ROOT");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(testRoot))
        {
            InstallDir = Path.Combine(testRoot, "app");
            DesktopDir = Path.Combine(testRoot, "Desktop");
            ProgramsDir = Path.Combine(testRoot, "Programs");
            PinnedDir = Path.Combine(testRoot, "Pinned");
            RegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SpotifyStretchTest";
            ProfileDirOverride = Path.Combine(testRoot, @"data\Profile");
        }
        else
        {
            InstallDir = Path.Combine(local, @"Programs\Spotify Stretch");
            DesktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            ProgramsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            PinnedDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            RegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SpotifyStretch";
        }

        try
        {
            if (args.Any(a => a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase))) return StartUninstall(args);
            if (args.Any(a => a.Equals("/uninstall-run", StringComparison.OrdinalIgnoreCase))) return RunUninstall(args);
            if (Silent) { Install(true, false); return 0; }
            Application.EnableVisualStyles();
            Application.Run(new InstallForm());
            return 0;
        }
        catch (Exception e)
        {
            if (!Silent) MessageBox.Show(e.Message, AppName + " Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else Console.Error.WriteLine(e);
            return 1;
        }
    }

    // ---------- install ----------

    static string ProfileDir()
    {
        if (ProfileDirOverride != null) return ProfileDirOverride;
        string cfg = Path.Combine(InstallDir, "config.json");
        string raw = File.Exists(cfg) ? File.ReadAllText(cfg) : "";
        var m = System.Text.RegularExpressions.Regex.Match(raw, "\"profileDir\"\\s*:\\s*\"([^\"]*)\"");
        string p = m.Success ? m.Groups[1].Value.Replace("\\\\", "\\") : @"%LOCALAPPDATA%\Spotify Stretch\Profile";
        return Environment.ExpandEnvironmentVariables(p);
    }

    static string Launcher { get { return Path.Combine(InstallDir, "launch.ps1"); } }

    public static void Install(bool desktopShortcut, bool openAfter)
    {
        Directory.CreateDirectory(InstallDir);
        // An open window of an older version would hold the extension files.
        CloseProfileChrome(ProfileDir());

        string ext = Path.Combine(InstallDir, "extension");
        if (Directory.Exists(ext)) Directory.Delete(ext, true);

        using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
        using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
        {
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (e.FullName.EndsWith("/")) continue;
                string dest = Path.GetFullPath(Path.Combine(InstallDir, e.FullName.Replace('/', '\\')));
                if (!dest.StartsWith(Path.GetFullPath(InstallDir), StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                e.ExtractToFile(dest, true);
            }
        }
        if (ProfileDirOverride != null)
        {
            string cfg = Path.Combine(InstallDir, "config.json");
            string raw = File.ReadAllText(cfg);
            raw = System.Text.RegularExpressions.Regex.Replace(raw, "\"profileDir\"\\s*:\\s*\"[^\"]*\"",
                "\"profileDir\": \"" + ProfileDirOverride.Replace("\\", "\\\\") + "\"");
            File.WriteAllText(cfg, raw);
        }

        string self = Assembly.GetExecutingAssembly().Location;
        string uninstaller = Path.Combine(InstallDir, "Uninstall.exe");
        if (!self.Equals(uninstaller, StringComparison.OrdinalIgnoreCase)) File.Copy(self, uninstaller, true);

        string icon = Path.Combine(InstallDir, "app.ico");
        string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        string psArgs = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"" + Launcher + "\"";
        const string desc = "Spotify web player in its own window, with Faster / Slower";

        Directory.CreateDirectory(ProgramsDir);
        Shortcut.Create(Path.Combine(ProgramsDir, AppName + ".lnk"), ps, psArgs, icon, desc, InstallDir, AppUserModelId);
        string desktopLnk = Path.Combine(DesktopDir, AppName + ".lnk");
        if (desktopShortcut) { Directory.CreateDirectory(DesktopDir); Shortcut.Create(desktopLnk, ps, psArgs, icon, desc, InstallDir, AppUserModelId); }
        else if (File.Exists(desktopLnk)) File.Delete(desktopLnk);
        string pinned = Path.Combine(PinnedDir, AppName + ".lnk");
        if (File.Exists(pinned)) Shortcut.Create(pinned, ps, psArgs, icon, desc, InstallDir, AppUserModelId);
        // Left over from the hand-made setup this installer replaces.
        string oldSetupLnk = Path.Combine(ProgramsDir, AppName + " - setup.lnk");
        if (File.Exists(oldSetupLnk)) File.Delete(oldSetupLnk);

        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
            k.SetValue("Publisher", "Faster / Slower (not affiliated with Spotify)");
            k.SetValue("DisplayIcon", icon);
            k.SetValue("InstallLocation", InstallDir);
            k.SetValue("UninstallString", "\"" + uninstaller + "\" /uninstall");
            k.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /uninstall /S");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            long bytes = new DirectoryInfo(InstallDir).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            k.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
        }

        if (openAfter) Process.Start(new ProcessStartInfo(ps, psArgs) { UseShellExecute = false, CreateNoWindow = true });
    }

    // ---------- uninstall ----------

    // The installed Uninstall.exe can't delete its own folder, so it runs a copy from %TEMP%.
    static int StartUninstall(string[] args)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "SpotifyStretchUninstall.exe");
        File.Copy(Assembly.GetExecutingAssembly().Location, tmp, true);
        var psi = new ProcessStartInfo(tmp, "/uninstall-run /parent " + Process.GetCurrentProcess().Id + (Silent ? " /S" : "")) { UseShellExecute = false };
        Process.Start(psi);
        return 0;   // exit now so the copy can delete this file
    }

    static int RunUninstall(string[] args)
    {
        int i0 = Array.FindIndex(args, a => a.Equals("/parent", StringComparison.OrdinalIgnoreCase));
        if (i0 >= 0 && i0 + 1 < args.Length)
            try { Process.GetProcessById(int.Parse(args[i0 + 1])).WaitForExit(10000); } catch { }

        bool deleteData = false;
        if (!Silent)
        {
            if (MessageBox.Show("Remove " + AppName + " from this PC?", AppName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) { SelfDelete(); return 0; }
            deleteData = MessageBox.Show(
                "Also delete what the " + AppName + " window saved: your Spotify sign-in, speed settings and Recently played list?\n\nChoose No to keep them for a later reinstall.",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
        string profile = ProfileDir();
        CloseProfileChrome(profile);

        foreach (string lnk in new[] { Path.Combine(ProgramsDir, AppName + ".lnk"), Path.Combine(DesktopDir, AppName + ".lnk"), Path.Combine(PinnedDir, AppName + ".lnk") })
            if (File.Exists(lnk) && Shortcut.PointsInto(lnk, InstallDir)) File.Delete(lnk);

        for (int i = 0; i < 10 && Directory.Exists(InstallDir); i++)
        {
            try { Directory.Delete(InstallDir, true); } catch { Thread.Sleep(500); }
        }
        Registry.CurrentUser.DeleteSubKeyTree(RegKey, false);
        if (deleteData)
        {
            string dataRoot = Path.GetDirectoryName(profile);
            try { Directory.Delete(profile, true); } catch { }
            try { File.Delete(Path.Combine(dataRoot, "launch.log")); } catch { }
            try { if (!Directory.EnumerateFileSystemEntries(dataRoot).Any()) Directory.Delete(dataRoot); } catch { }
        }
        if (!Silent) MessageBox.Show(AppName + " was removed.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        SelfDelete();
        return 0;
    }

    static void SelfDelete()
    {
        string self = Assembly.GetExecutingAssembly().Location;
        if (!self.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) return;
        Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 3 >nul & del \"" + self + "\"")
            { UseShellExecute = false, CreateNoWindow = true });
    }

    // ---------- helpers ----------

    static void CloseProfileChrome(string profile)
    {
        Func<ManagementObject[]> procs = () =>
        {
            using (var q = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='chrome.exe'"))
                return q.Get().Cast<ManagementObject>()
                    .Where(o => { var c = o["CommandLine"] as string; return c != null && c.IndexOf(profile, StringComparison.OrdinalIgnoreCase) >= 0; })
                    .ToArray();
        };
        ManagementObject[] all = procs();
        if (all.Length == 0) return;
        foreach (var o in all.Where(o => !((string)o["CommandLine"]).Contains("--type=")))
            try { Process.GetProcessById(Convert.ToInt32(o["ProcessId"])).CloseMainWindow(); } catch { }
        for (int i = 0; i < 20 && procs().Length > 0; i++) Thread.Sleep(500);
        foreach (var o in procs())
            try { Process.GetProcessById(Convert.ToInt32(o["ProcessId"])).Kill(); } catch { }
        Thread.Sleep(1000);
    }
}

class InstallForm : Form
{
    float k = 1f;
    int S(int v) { return (int)Math.Round(v * k); }
    CheckBox desktop, open;
    Button install;
    Label status;

    public InstallForm()
    {
        // Layout below is in 100%-scale pixels; k scales it to the screen (fonts scale by themselves).
        AutoScaleMode = AutoScaleMode.None;
        using (Graphics g = CreateGraphics()) k = g.DpiX / 96f;
        Text = "Spotify Stretch Setup";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(S(460), S(270));
        Font = new Font("Segoe UI", 9.5f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var title = new Label { Text = "Spotify Stretch", Font = new Font("Segoe UI Semibold", 15f), AutoSize = true, Location = new Point(S(20), S(16)) };
        var body = new Label
        {
            Text = "Opens the Spotify web player in a window of its own, with the Faster / Slower extension: " +
                   "speed songs up or slow them down at the original pitch, plus a Recently played list.\n\n" +
                   "Needs Google Chrome. Not affiliated with Spotify.",
            Location = new Point(S(20), S(56)), Size = new Size(S(420), S(96))
        };
        desktop = new CheckBox { Text = "Put a shortcut on the desktop", Checked = true, AutoSize = true, Location = new Point(S(20), S(160)) };
        open = new CheckBox { Text = "Open Spotify Stretch when done", Checked = true, AutoSize = true, Location = new Point(S(20), S(186)) };
        status = new Label { Location = new Point(S(20), S(228)), Size = new Size(S(300), S(24)), ForeColor = Color.DimGray };
        install = new Button { Text = "Install", Location = new Point(S(350), S(222)), Size = new Size(S(90), S(30)) };
        install.Click += OnInstall;
        AcceptButton = install;
        Controls.AddRange(new Control[] { title, body, desktop, open, status, install });
    }

    void OnInstall(object sender, EventArgs e)
    {
        if (install.Text == "Close") { Close(); return; }
        install.Enabled = desktop.Enabled = open.Enabled = false;
        status.Text = "Installing...";
        UseWaitCursor = true;
        bool d = desktop.Checked, o = open.Checked;
        Exception err = null;
        var t = new Thread(() => { try { Setup.Install(d, o); } catch (Exception x) { err = x; } });
        t.Start();
        while (t.IsAlive) { Application.DoEvents(); Thread.Sleep(50); }
        UseWaitCursor = false;
        if (err != null)
        {
            status.Text = "";
            MessageBox.Show("Setup could not finish:\n\n" + err.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            install.Enabled = desktop.Enabled = open.Enabled = true;
            return;
        }
        status.Text = o ? "Installed. Opening Spotify Stretch..." : "Installed. Find it in the Start menu.";
        install.Text = "Close";
        install.Enabled = true;
        if (o) { var timer = new System.Windows.Forms.Timer { Interval = 2500 }; timer.Tick += (s, a) => Close(); timer.Start(); }
    }
}

static class Shortcut
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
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
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string s, int r);
        void Resolve(IntPtr hwnd, int flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string s);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore { int GetCount(out uint c); int GetAt(uint i, out PK k); int GetValue(ref PK k, out PV v); int SetValue(ref PK k, ref PV v); int Commit(); }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct PK { public Guid f; public uint p; }
    [StructLayout(LayoutKind.Sequential)] struct PV { public ushort vt, a, b, c; public IntPtr p; public IntPtr p2; }

    public static void Create(string lnk, string target, string args, string icon, string desc, string workDir, string appId)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(target);
        link.SetArguments(args);
        link.SetIconLocation(icon, 0);
        link.SetDescription(desc);
        link.SetWorkingDirectory(workDir);
        link.SetShowCmd(7); // minimized: the brief PowerShell host never flashes up
        var store = (IPropertyStore)link;
        PK key = new PK { f = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), p = 5 };
        PV val = new PV { vt = 31, p = Marshal.StringToCoTaskMemUni(appId) };
        try
        {
            Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref val));
            Marshal.ThrowExceptionForHR(store.Commit());
        }
        finally { Marshal.FreeCoTaskMem(val.p); }
        if (File.Exists(lnk)) File.Delete(lnk);
        ((IPersistFile)link).Save(lnk, true);
    }

    public static bool PointsInto(string lnk, string dir)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(lnk, 0);
        var sb = new StringBuilder(2048);
        link.GetArguments(sb, sb.Capacity);
        string a = sb.ToString();
        sb.Clear();
        link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
        return (a + " " + sb).IndexOf(dir, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}
