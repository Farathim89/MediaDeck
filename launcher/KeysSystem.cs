// keys.exe: the Windows questions MediaDeck used to ask PowerShell. An antivirus distrusts a program that runs
// PowerShell scripts (most of all the updater's hidden "-ExecutionPolicy Bypass" one, started from a VBScript),
// so MediaDeck asks its own helper instead (no scripts or batch files anywhere):
//   keys haswindow <pid>        exit 0 when the program or one it started shows a main window
//   keys mainproc <exe>         the main process running from that exe (not one started by another of its own)
//   keys child <pid>            the first program that process started (a launcher's game)
//   keys version <file>         the version written into an .exe
//   keys drives                 the drives as JSON (letter, label, type, size, free, bus, remote)
//   keys icons                  stdin: "source<TAB>out.png" lines; saves each source's largest icon (up to 256 px)
//   keys elevate <file> [args]  runs it with Windows' "allow" question and waits: its exit code (1223 = No)
//   keys dxsetup <redist> <dir> DirectX June 2010: unpacks the package into dir, then runs its DXSETUP.exe /silent
//                               (MediaDeck runs it as "keys elevate keys.exe dxsetup ...": one "allow" for both)
//   keys pnp <regex>            "found:<driver>" for each plugged-in device whose id matches
//   keys gpu                    the graphics cards' names, "|" between them
//   keys sleep                  puts the PC to sleep (not hibernate)
//   keys swap <pid> <from> <to> <exe> <work>   MediaDeck's update: waits for MediaDeck to close, copies the new
//                               program files over the old ones (never Apps or data), starts it again, cleans up
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static partial class Keys
{
    // -1: not one of these commands
    static int Sys(string[] a)
    {
        if (a.Length == 0) return -1;
        switch (a[0])
        {
            case "haswindow": if (a.Length >= 2) return HasWindow(int.Parse(a[1])) ? 0 : 1; break;
            case "mainproc": if (a.Length >= 2) return MainProc(a[1]); break;
            case "child": if (a.Length >= 2) return Child(int.Parse(a[1])); break;
            case "version": if (a.Length >= 2) { Console.Out.Write(FileVersionInfo.GetVersionInfo(a[1]).FileVersion ?? ""); return 0; } break;
            case "drives": return Drives();
            case "icons": return Icons();
            case "elevate": if (a.Length >= 2) return Elevate(a[1], a.Skip(2).ToArray()); break;
            case "dxsetup": if (a.Length >= 3) return DxSetup(a[1], a[2]); break;
            case "pnp": if (a.Length >= 2) return Pnp(a[1]); break;
            case "gpu": return Gpu();
            case "sleep": System.Windows.Forms.Application.SetSuspendState(System.Windows.Forms.PowerState.Suspend, false, false); return 0;
            case "swap": if (a.Length >= 6) return Swap(int.Parse(a[1]), a[2], a[3], a[4], a[5]); break;
        }
        return -1;
    }

    struct Proc { public int Id, Parent; public string Name, Path; public DateTime Created; }

    // Running programs, from WMI (what PowerShell's Get-CimInstance Win32_Process gave)
    static List<Proc> Procs(string where)
    {
        var list = new List<Proc>();
        using (var s = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CreationDate FROM Win32_Process" + (where != null ? " WHERE " + where : "")))
            foreach (ManagementObject o in s.Get())
            {
                var p = new Proc { Id = (int)(uint)o["ProcessId"], Parent = (int)(uint)o["ParentProcessId"], Name = (string)o["Name"] ?? "", Path = (string)o["ExecutablePath"] ?? "" };
                try { p.Created = ManagementDateTimeConverter.ToDateTime((string)o["CreationDate"]); } catch { p.Created = DateTime.MaxValue; }
                list.Add(p);
            }
        return list;
    }
    static string Wql(string s) { return "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'"; }

    // The program, or one it started, still shows a window: it may be asking something (save?)
    static bool HasWindow(int pid)
    {
        var ids = new List<int> { pid };
        try { ids.AddRange(Procs("ParentProcessId=" + pid).Select(p => p.Id)); } catch { }
        foreach (int id in ids)
        {
            try { using (var p = Process.GetProcessById(id)) if (p.MainWindowHandle != IntPtr.Zero) return true; } catch { }
        }
        return false;
    }

    static int MainProc(string exe)
    {
        var all = Procs("Name=" + Wql(System.IO.Path.GetFileName(exe))).Where(p => string.Equals(p.Path, exe, StringComparison.OrdinalIgnoreCase)).ToList();
        var ids = new HashSet<int>(all.Select(p => p.Id));
        var main = all.Where(p => !ids.Contains(p.Parent)).OrderBy(p => p.Created).FirstOrDefault();
        if (main.Id == 0) return 2;
        Console.Out.Write(main.Id);
        return 0;
    }

    static int Child(int pid)
    {
        var skip = new Regex(@"^(conhost|WerFault)\.exe$", RegexOptions.IgnoreCase);
        var c = Procs("ParentProcessId=" + pid).Where(p => !skip.IsMatch(p.Name)).OrderBy(p => p.Created).FirstOrDefault();
        if (c.Id == 0) return 2;
        Console.Out.Write(c.Id);
        return 0;
    }

    // ---- drives ----  (CreateFile, CloseHandle: in Keys.cs)
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr overlapped);
    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    static extern int WNetGetConnection(string local, StringBuilder remote, ref int length);

    // The disk's connection (Get-Disk's BusType): USB for a stick or an external drive
    static string Bus(char letter)
    {
        IntPtr h = CreateFile(@"\\.\" + letter + ":", 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);   // no access needed; share read+write; OPEN_EXISTING
        if (h == new IntPtr(-1)) return null;
        try
        {
            var query = new byte[12];   // STORAGE_PROPERTY_QUERY: StorageDeviceProperty, PropertyStandardQuery
            var desc = new byte[1024];
            int got;
            if (!DeviceIoControl(h, 0x2D1400, query, query.Length, desc, desc.Length, out got, IntPtr.Zero) || got < 32) return null;   // IOCTL_STORAGE_QUERY_PROPERTY
            int bus = BitConverter.ToInt32(desc, 28);   // STORAGE_DEVICE_DESCRIPTOR.BusType
            switch (bus)
            {
                case 1: return "SCSI"; case 3: return "ATA"; case 7: return "USB"; case 8: return "RAID";
                case 10: return "SAS"; case 11: return "SATA"; case 12: return "SD"; case 14: return "Virtual"; case 17: return "NVMe";
                default: return bus.ToString();
            }
        }
        finally { CloseHandle(h); }
    }

    static int Drives()
    {
        var items = new List<string>();
        foreach (var d in DriveInfo.GetDrives())
        {
            char l = d.Name[0];
            int type = (int)d.DriveType;   // the same numbers as Win32_LogicalDisk's DriveType (2 USB stick, 3 disk, 4 network, 5 disc)
            string label = null; long size = 0, free = 0;
            // a network drive that isn't there can keep Windows busy for a long time: 5 s each
            var t = new Thread(() =>
            {
                try { if (d.IsReady) { label = d.VolumeLabel; size = d.TotalSize; free = d.TotalFreeSpace; } } catch { }
            }) { IsBackground = true };
            t.Start();
            if (!t.Join(5000)) { label = null; size = 0; free = 0; }
            string bus = null, remote = null;
            if (type == 2 || type == 3) { try { bus = Bus(l); } catch { } }
            if (type == 4)
            {
                var sb = new StringBuilder(512); int len = sb.Capacity;
                if (WNetGetConnection(l + ":", sb, ref len) == 0) remote = sb.ToString();
            }
            items.Add("{\"letter\":" + Json(l.ToString()) + ",\"label\":" + Json(label) + ",\"type\":" + type + ",\"size\":" + size + ",\"free\":" + free +
                ",\"bus\":" + (bus == null ? "null" : Json(bus)) + ",\"remote\":" + (remote == null ? "null" : Json(remote)) + "}");
        }
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.Out.Write("[" + string.Join(",", items) + "]");
        return 0;
    }

    // ---- icons ----
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[] ids, uint count, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    static int Icons()
    {
        Console.InputEncoding = new UTF8Encoding(false);   // paths with é, å, ö
        string line;
        while ((line = Console.In.ReadLine()) != null)
        {
            var parts = line.Split('\t');
            if (parts.Length < 2) continue;
            try
            {
                var h = new IntPtr[1]; var id = new uint[1];
                uint n = PrivateExtractIcons(parts[0], 0, 256, 256, h, id, 1, 0);
                if (n >= 1 && n != 0xFFFFFFFF && h[0] != IntPtr.Zero)
                {
                    using (var icon = System.Drawing.Icon.FromHandle(h[0]))
                    using (var bmp = icon.ToBitmap())
                        bmp.Save(parts[1], System.Drawing.Imaging.ImageFormat.Png);
                    DestroyIcon(h[0]);
                }
            }
            catch { }
        }
        return 0;
    }

    // ---- an installer that needs administrator rights ----
    static string Arg(string s) { return s.Length > 0 && s.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? s : "\"" + s.Replace("\"", "\\\"") + "\""; }

    static int Elevate(string file, string[] args)
    {
        try
        {
            var si = new ProcessStartInfo(file) { UseShellExecute = true, Verb = "runas", Arguments = string.Join(" ", args.Select(Arg)) };
            using (var p = Process.Start(si))
            {
                p.WaitForExit();
                return p.ExitCode;
            }
        }
        catch { return 1223; }   // the question was answered No (or it couldn't start)
    }

    // DirectX's package unpacks itself (/Q /T:<folder>) and its DXSETUP.exe installs: its exit code
    // (2: the package left no DXSETUP.exe; a program that couldn't start: Windows' error code, 740 = needs "allow")
    static int DxSetup(string redist, string dir)
    {
        Directory.CreateDirectory(dir);
        int code = RunWait(redist, "/Q /T:\"" + dir + "\"");
        if (code != 0) return code;
        string setup = Path.Combine(dir, "DXSETUP.exe");
        return File.Exists(setup) ? RunWait(setup, "/silent") : 2;
    }

    static int RunWait(string file, string args)
    {
        try
        {
            var si = new ProcessStartInfo(file, args) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file) };
            using (var p = Process.Start(si)) { p.WaitForExit(); return p.ExitCode; }
        }
        catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode; }
    }

    static int Pnp(string pattern)
    {
        var re = new Regex(pattern, RegexOptions.IgnoreCase);
        using (var s = new ManagementObjectSearcher("SELECT PNPDeviceID, Service FROM Win32_PnPEntity"))
            foreach (ManagementObject o in s.Get())
            {
                string id = (string)o["PNPDeviceID"] ?? "";
                if (re.IsMatch(id)) Console.Out.WriteLine("found:" + ((string)o["Service"] ?? ""));
            }
        return 0;
    }

    static int Gpu()
    {
        var names = new List<string>();
        using (var s = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
            foreach (ManagementObject o in s.Get()) names.Add((string)o["Name"] ?? "");
        Console.Out.Write(string.Join("|", names));
        return 0;
    }

    // ---- MediaDeck's update ----
    // Runs from a copy in the update's temp folder (the new keys.exe replaces this one in tools). Writes what it did to
    // data\update-log.txt.
    static string Dir(string p) { p = p.TrimEnd('\\'); return p.EndsWith(":") ? p + "\\." : p; }   // "E:\" would end the quotes

    static int Swap(int pid, string from, string to, string exe, string work)
    {
        string log = System.IO.Path.Combine(to, "data", "update-log.txt");
        Action<string> say = (s) => { try { File.AppendAllText(log, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s + "\r\n"); } catch { } };
        try { using (var p = Process.GetProcessById(pid)) if (!p.WaitForExit(60000)) say("MediaDeck still running after 60 s - copying anyway"); } catch (ArgumentException) { }
        Thread.Sleep(800);
        // /E: with sub folders; /XD: never the user's folders (the zip has no data; its Apps are skipped)
        string args = "\"" + Dir(from) + "\" \"" + Dir(to) + "\" /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP /XD \"" + System.IO.Path.Combine(from, "Apps") + "\" \"" + System.IO.Path.Combine(from, "data") + "\"";
        int code;
        using (var rc = Process.Start(new ProcessStartInfo("robocopy.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
        {
            string output = rc.StandardOutput.ReadToEnd();
            rc.WaitForExit();
            code = rc.ExitCode;
            if (code >= 8) say("copy failed (robocopy " + code + "): " + output.Trim());
        }
        say("updated from " + from + " (robocopy " + code + ")");
        try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = to, UseShellExecute = true }); }
        catch (Exception e) { say("could not start MediaDeck: " + e.Message); }
        // everything but this program (it is running; MediaDeck removes the folder at a later start)
        string self = Process.GetCurrentProcess().MainModule.FileName;
        try
        {
            foreach (var d in Directory.GetDirectories(work)) { try { Directory.Delete(d, true); } catch { } }
            foreach (var f in Directory.GetFiles(work)) { if (!string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) try { File.Delete(f); } catch { } }
        }
        catch { }
        return code < 8 ? 0 : 3;
    }
}
