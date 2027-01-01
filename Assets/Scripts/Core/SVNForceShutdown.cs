using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;

// Twardy shutdown aplikacji.
//
// Zamkniecie okna ma konczyc proces NATYCHMIAST:
// 1. zabijamy wszystkie procesy potomne (svn, ssh i cokolwiek
//    jeszcze trwa), od najglebszych w drzewie,
// 2. w buildzie zabijamy wlasny proces (Process.Kill),
//    bez czekania na OnDestroy, taski w tle, paczki sciezek
//    grafu, pompy stdout/stderr ani locki SvnRunnera.
//
// W edytorze NIE zabijamy procesu (to ubiloby Unity).
// Zamiast tego przy wyjsciu z Play Mode zabijamy tylko procesy
// svn/ssh uruchomione przez edytor.
public static class SVNForceShutdown
{
    private static bool _hooked;
    private static bool _done;

    // SubsystemRegistration to najwczesniejszy mozliwy moment,
    // dzieki czemu handler wantsToQuit jest pierwszy w kolejce.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void Hook()
    {
        // Kazda sesja Play od nowa, takze bez domain reload w edytorze.
        // Zawsze odpinamy i podpinamy, bo Unity potrafi czyscic
        // subskrypcje Application miedzy sesjami Play.
        _done = false;
        _hooked = true;
        Application.wantsToQuit -= OnWantsToQuit;
        Application.wantsToQuit += OnWantsToQuit;
        Application.quitting -= OnQuitting;
        Application.quitting += OnQuitting;
    }

    private static bool OnWantsToQuit()
    {
        ShutdownNow();
        return true;
    }

    private static void OnQuitting()
    {
        ShutdownNow();
    }

    public static void ShutdownNow()
    {
        if (_done)
            return;

        _done = true;

        if (Application.isEditor)
        {
            // Edytora nie zabijamy. Anulujemy operacje svn i zabijamy
            // tylko procesy svn/ssh uruchomione przez edytor.
            try { SVN.Core.SvnRunner.ShutdownNow(); } catch { }
            try { KillDescendantProcesses(onlySvnAndSsh: true); } catch { }
            return;
        }

        // BUILD: najpierw procesy potomne, potem od razu wlasny proces.
        // Celowo NIE anulujemy tu tokenow SvnRunnera: Cancel() wykonuje
        // callbacki synchronicznie na tym watku i jeden blokujacy callback
        // zawiesilby zamykanie przed Kill().
        try { KillDescendantProcesses(onlySvnAndSsh: false); } catch { }

        // Kill, nie Environment.Exit. Exit uruchamia finalizery
        // i zamykanie runtime Mono, ktore potrafi czekac na watki
        // w tle (pompy svn, watcher) i samo sie zawiesic.
        // Kill konczy proces od razu, bez zadnego sprzatania.
        try
        {
            using (var self = Process.GetCurrentProcess())
                self.Kill();
        }
        catch
        {
        }

        Environment.Exit(0);
    }

    // Zabija procesy potomne biezacego procesu.
    // onlySvnAndSsh = true w edytorze, zeby nie ruszyc procesow
    // samego Unity (import workerow itd.).
    public static void KillDescendantProcesses(bool onlySvnAndSsh)
    {
        int currentPid;

        using (var current = Process.GetCurrentProcess())
            currentPid = current.Id;

        var all = SnapshotProcesses();
        if (all.Count == 0)
            return;

        var childrenByParent = new Dictionary<int, List<ProcessInfo>>();

        for (int i = 0; i < all.Count; i++)
        {
            var info = all[i];

            if (!childrenByParent.TryGetValue(info.ParentPid, out var list))
            {
                list = new List<ProcessInfo>();
                childrenByParent[info.ParentPid] = list;
            }

            list.Add(info);
        }

        // BFS od biezacego procesu w dol drzewa.
        var descendants = new List<ProcessInfo>();
        var queue = new Queue<int>();
        var visited = new HashSet<int> { currentPid };
        queue.Enqueue(currentPid);

        while (queue.Count > 0)
        {
            int parentPid = queue.Dequeue();

            if (!childrenByParent.TryGetValue(parentPid, out var children))
                continue;

            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];

                if (!visited.Add(child.Pid))
                    continue;

                descendants.Add(child);
                queue.Enqueue(child.Pid);
            }
        }

        // Najpierw najglebsze procesy (ssh), potem ich rodzice (svn).
        for (int i = descendants.Count - 1; i >= 0; i--)
        {
            var info = descendants[i];

            if (onlySvnAndSsh && !IsSvnOrSsh(info.Name))
                continue;

            try
            {
                using (var process = Process.GetProcessById(info.Pid))
                {
                    if (!process.HasExited)
                        process.Kill();
                }
            }
            catch
            {
                // Proces mogl juz sam sie zakonczyc.
            }
        }
    }

    private static bool IsSvnOrSsh(string processName)
    {
        if (string.IsNullOrEmpty(processName))
            return false;

        string name = processName.Trim().ToLowerInvariant();

        if (name.EndsWith(".exe", StringComparison.Ordinal))
            name = name.Substring(0, name.Length - 4);

        return name == "svn" ||
               name == "ssh" ||
               name == "plink" ||
               name == "tortoiseplink" ||
               name == "svnserve";
    }

    private struct ProcessInfo
    {
        public int Pid;
        public int ParentPid;
        public string Name;
    }

#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private static List<ProcessInfo> SnapshotProcesses()
    {
        var result = new List<ProcessInfo>();

        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandleValue)
            return result;

        try
        {
            var entry = new PROCESSENTRY32
            {
                dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32))
            };

            if (!Process32First(snapshot, ref entry))
                return result;

            do
            {
                result.Add(new ProcessInfo
                {
                    Pid = (int)entry.th32ProcessID,
                    ParentPid = (int)entry.th32ParentProcessID,
                    Name = entry.szExeFile ?? string.Empty
                });

                entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
            }
            while (Process32Next(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return result;
    }
#else
    private static List<ProcessInfo> SnapshotProcesses()
    {
        // Poza Windowsem nie mamy drzewa procesow, wiec nie zgadujemy
        // rodzicow i nie zabijamy cudzych procesow po nazwie.
        return new List<ProcessInfo>();
    }
#endif
}

#if UNITY_EDITOR
[UnityEditor.InitializeOnLoad]
public static class SVNForceShutdownEditor
{
    static SVNForceShutdownEditor()
    {
        UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
    }

    private static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange state)
    {
        if (state != UnityEditor.PlayModeStateChange.ExitingPlayMode)
            return;

        try
        {
            SVNForceShutdown.KillDescendantProcesses(onlySvnAndSsh: true);
        }
        catch
        {
        }
    }
}
#endif
