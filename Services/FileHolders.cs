using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace PlumbobForge.Backend.Services;

// Which programs have a file open, from Windows' Restart Manager. Used to say who is in the way when a file can't be
// moved or deleted, instead of guessing that it's the game.
public static class FileHolders
{
    public enum Kind { None, Game, ThisApp, Other }

    public sealed record Holder(Kind Kind, string Name);

    // The program in the way: the game first, then PlumbobForge itself, then any other. None when nothing has it open
    // (or Windows can't tell).
    public static Holder Describe(string path)
    {
        var holders = Find(path);
        if (holders.Count == 0) return new Holder(Kind.None, string.Empty);
        int self = Environment.ProcessId;
        // TS3.exe, TS3W.exe and the TS3EPxx.exe expansion executables.
        var game = holders.FirstOrDefault(h => h.ProcessName.StartsWith("TS3", StringComparison.OrdinalIgnoreCase));
        if (game != null) return new Holder(Kind.Game, "The Sims 3");
        if (holders.Any(h => h.Pid == self)) return new Holder(Kind.ThisApp, "PlumbobForge");
        var other = holders[0];
        return new Holder(Kind.Other, string.IsNullOrWhiteSpace(other.AppName) ? other.ProcessName : other.AppName);
    }

    public sealed record OpenBy(int Pid, string ProcessName, string AppName);

    public static List<OpenBy> Find(string path)
    {
        var result = new List<OpenBy>();
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path) || !File.Exists(path)) return result;
        uint session = 0;
        try
        {
            if (RmStartSession(out session, 0, Guid.NewGuid().ToString("N")) != 0) return result;
            if (RmRegisterResources(session, 1, new[] { Path.GetFullPath(path) }, 0, null, 0, null) != 0) return result;

            uint count = 0;
            RM_PROCESS_INFO[]? infos = null;
            int rc;
            // The list can grow between the size query and the read: ask again with the new size.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint needed;
                uint reasons = 0;
                rc = RmGetList(session, out needed, ref count, infos, ref reasons);
                if (rc == 0) break;
                if (rc != ErrorMoreData) return result;
                infos = new RM_PROCESS_INFO[needed];
                count = needed;
            }
            if (infos == null) return result;
            for (int i = 0; i < count && i < infos.Length; i++)
            {
                int pid = infos[i].Process.dwProcessId;
                string processName = string.Empty;
                try { using var p = Process.GetProcessById(pid); processName = p.ProcessName; } catch { }
                result.Add(new OpenBy(pid, processName, infos[i].strAppName ?? string.Empty));
            }
        }
        catch
        {
        }
        finally
        {
            if (session != 0) try { RmEndSession(session); } catch { }
        }
        return result;
    }

    private const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);
}
