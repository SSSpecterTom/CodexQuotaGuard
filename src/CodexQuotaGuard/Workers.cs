using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
namespace Guard;

// One Windows 11 process state object per held backend. Closing the handle also
// undoes our own hold, including when the monitor unexpectedly terminates.
internal sealed class Hold : IDisposable
{
    [DllImport("kernel32", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("ntdll")] static extern int NtCreateProcessStateChange(out SafeFileHandle state, uint access, nint attrs, SafeProcessHandle process, uint reserved);
    [DllImport("ntdll")] static extern int NtChangeProcessState(SafeFileHandle state, SafeProcessHandle process, int op, nint data, nuint size, uint reserved);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetProcessTimes(SafeProcessHandle p, out long created, out long ended, out long kern, out long user);
    [DllImport("kernel32", SetLastError = true)] static extern uint WaitForSingleObject(SafeProcessHandle handle, uint ms);
    readonly SafeProcessHandle process;
    readonly SafeFileHandle state;
    bool held;
    public bool HasExited => WaitForSingleObject(process, 0) == 0;
    public Hold(int id, long created)
    {
        process = OpenProcess(0x100000 | 0x1000 | 0x800 | 0x200, false, id);
        if (process.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!GetProcessTimes(process, out long actual, out _, out _, out _) || created != actual)
                throw new InvalidOperationException("Process changed");
            int rc = NtCreateProcessStateChange(out state, 1, 0, process, 0);
            if (rc < 0)
                throw new InvalidOperationException("CreateState " + rc.ToString("X8"));
        }
        catch { process.Dispose(); throw; }
    }
    public void Pause()
    {
        if (held)
            return;
        int rc = NtChangeProcessState(state, process, 0, 0, 0, 0);
        if (rc < 0)
            throw new InvalidOperationException("Hold " + rc.ToString("X8"));
        held = true;
    }
    public void Dispose()
    {
        try
        {
            if (held)
            {
                held = false;
                NtChangeProcessState(state, process, 1, 0, 0, 0);
            }
        }
        finally { state.Dispose(); process.Dispose(); }
    }
}

internal sealed class Workers : IDisposable
{
    [DllImport("shell32", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CommandLineToArgvW(string line, out int argc);
    [DllImport("kernel32")] static extern nint LocalFree(nint p);
    [DllImport("advapi32", SetLastError = true)] static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int n);
    [DllImport("kernel32", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    readonly string sid = WindowsIdentity.GetCurrent().User!.Value;
    readonly int session = Process.GetCurrentProcess().SessionId;
    readonly Dictionary<(int pid, long started), string> known = new();
    readonly Dictionary<(int pid, long started), Hold> paused = new();
    public int Count => paused.Count;
    public int Found
    {
        get; private set;
    }
    public int Desktop
    {
        get; private set;
    }
    public int Errors
    {
        get; private set;
    }
    public string LastError { get; private set; } = "";
    static bool OfficialPath(string path)
    {
        if (path.Equals(UsageClient.Cli, StringComparison.OrdinalIgnoreCase))
            return true;
        var prog = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string rel = Path.GetRelativePath(Path.Combine(prog, "WindowsApps"), path);
        if (Regex.IsMatch(rel, @"^OpenAI\.(Codex|ChatGPT)_[\w.]+__2p2nqsd0c76g0\\app\\resources\\codex\.exe$", RegexOptions.IgnoreCase))
            return true;
        string ext = Path.GetRelativePath(profile, path);
        return Regex.IsMatch(ext, @"^\.(vscode|vscode-insiders|cursor)\\extensions\\openai\.chatgpt-[\w.\-]+\\bin\\(windows-(x64|arm64)|win32-(x64|arm64))\\codex\.exe$", RegexOptions.IgnoreCase);
    }
    // Restrict inspection to an installed Codex executable, this SID and this
    // logon session. Do not persist command lines or inspect prompt text.
    string Role(int pid)
    {
        using var p = OpenProcess(0x1000, false, pid);
        if (p.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        int n = 2048;
        var path = new StringBuilder(n);
        if (!QueryFullProcessImageName(p, 0, path, ref n))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!OfficialPath(path.ToString()))
            return "";
        if (!OpenProcessToken(p, 8, out var tok))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (tok)
        using (var who = new WindowsIdentity(tok.DangerousGetHandle()))
            if (who.User?.Value != sid)
                return "";
        dynamic? locator = null, service = null, instance = null, props = null, entry = null;
        try
        {
            locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!)!;
            service = locator.ConnectServer(".", @"root\cimv2");
            instance = service.Get("Win32_Process.Handle=\"" + pid + "\"");
            props = instance.Properties_;
            entry = props.Item("CommandLine");
            string cmd = (string)entry.Value;
            return Classify(cmd);
        }
        finally
        {
            foreach (object? obj in new object?[] { entry, props, instance, service, locator })
                if (obj != null && Marshal.IsComObject(obj))
                    Marshal.FinalReleaseComObject(obj);
        }
    }
    internal static string Classify(string cmd)
    {
        nint args = CommandLineToArgvW(cmd, out int count);
        if (args == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            string Arg(int i) => Marshal.PtrToStringUni(Marshal.ReadIntPtr(args, i * IntPtr.Size)) ?? "";
            if (count == 0 || !Path.GetFileNameWithoutExtension(Arg(0)).Equals("codex", StringComparison.OrdinalIgnoreCase))
                return "";
            for (int i = 1; i < count; i++)
            {
                string a = Arg(i);
                if (a is "-c" or "--config" or "--enable" or "--disable" or "--remote" or "--remote-auth-token-env"
                    or "-i" or "--image" or "-m" or "--model" or "--local-provider" or "-p" or "--profile" or "-s"
                    or "--sandbox" or "-C" or "--cd" or "--add-dir" or "-a" or "--ask-for-approval")
                {
                    i++;
                    continue;
                }
                if (a == "app-server")
                {
                    for (int j = i + 1; j < count; j++)
                    {
                        string x = Arg(j);
                        if (x is "--analytics-default-enabled" or "--plugin-mcp-launch-cwd" or "--mcp-launch-cwd")
                            return "desktop";
                        if (x is "daemon" or "proxy" or "generate-ts" or "generate-json-schema" or "help")
                            return "";
                    }
                    return ""; // independent stdio quota probes must remain responsive
                }
                if (a is "exec" or "e" or "review" or "fork" or "resume")
                    return "cli";
                if (a is "exec-server" or "login" or "logout" or "agents" or "mcp" or "mcp-server" or "plugin"
                    or "remote-control" or "app" or "completion" or "update" or "doctor" or "sandbox" or "debug"
                    or "apply" or "a" or "queue" or "archive" or "delete" or "unarchive" or "migrate-rollouts"
                    or "cloud" or "features" or "help" or "-h" or "--help" or "-V" or "--version")
                    return "";
                if (a.StartsWith("--") && (a.Contains('=') || a is "--strict-config" or "--no-alt-screen" or "--approve-for-me" or "--search" or "--worktree"))
                    continue;
                if (a.StartsWith('-'))
                    return "";
                return "cli";
            }
            return "cli";
        }
        finally { LocalFree(args); }
    }
    public void Scan(bool stop, int skip, bool probe = false)
    {
        if (!stop)
            Release();
        int found = 0, desk = 0, errors = 0;
        var alive = new HashSet<(int pid, long started)>();
        foreach (var proc in Process.GetProcessesByName("codex"))
            using (proc)
            {
                if (proc.Id == skip)
                    continue;
                try
                {
                    if (proc.SessionId != session)
                        continue;
                    var key = (proc.Id, proc.StartTime.ToFileTimeUtc());
                    alive.Add(key);
                    if (!known.TryGetValue(key, out string? role))
                        known[key] = role = Role(proc.Id);
                    if (role == "")
                        continue;
                    found++;
                    if (role == "desktop")
                        desk++;
                    if ((stop || probe) && !paused.ContainsKey(key))
                    {
                        var obj = new Hold(key.Item1, key.Item2);
                        if (probe)
                        {
                            obj.Dispose();
                            continue;
                        }
                        try
                        {
                            obj.Pause();
                            paused.Add(key, obj);
                        }
                        catch { obj.Dispose(); throw; }
                    }
                }
                catch (Exception ex)
                {
                    try
                    {
                        if (proc.HasExited)
                            continue;
                    }
                    catch { }
                    errors++;
                    LastError = ex.GetType().Name + " " + ex.HResult.ToString("X8") + (ex is InvalidOperationException && ex.Message.StartsWith("CreateState ") ? " " + ex.Message : "");
                }
            }
        // A transient failure to enumerate a live process must not release it.
        foreach (var key in known.Keys.Where(k => !alive.Contains(k)).ToArray())
        {
            if (paused.TryGetValue(key, out var keep) && !keep.HasExited)
                continue;
            known.Remove(key);
            if (paused.Remove(key, out var obj))
                obj.Dispose();
        }
        Found = found;
        Desktop = desk;
        Errors = errors;
    }
    public void Release()
    {
        foreach (var obj in paused.Values)
            obj.Dispose();
        paused.Clear();
    }
    public void Dispose() => Release();
}
