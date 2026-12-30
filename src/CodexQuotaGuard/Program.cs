using System.Diagnostics;
using System.Text;
using System.Text.Json;
namespace Guard;

internal static class Program
{
    internal const string Title = "Codex 额度保护";
    internal static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexQuotaGuard");
    internal static readonly string StartLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Codex 额度保护.lnk");
    internal static readonly string State = Path.Combine(Home, "quota.json");
    internal static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal static string Local(long sec) => sec <= 0 ? "待查询" : DateTimeOffset.FromUnixTimeSeconds(sec).ToLocalTime().ToString("MM-dd HH:mm:ss");
    internal static void Write(string file, string data)
    {
        File.WriteAllText(file + ".new", data, new UTF8Encoding(true));
        File.Move(file + ".new", file, true);
    }
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            Console.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString(3));
            return 0;
        }
        if (args.Length == 1 && args[0] == "--test-workload")
        {
            // Disposable heartbeat process. Ends on its own, even if its parent disappears.
            for (int i = 0; i < 220; i++)
            {
                Console.WriteLine(i);
                Console.Out.Flush();
                Thread.Sleep(60);
            }
            return 0;
        }
        if (args.Length == 1 && args[0] is "--test" or "--probe" or "--enroll")
        {
            try
            {
                if (args[0] == "--test")
                    Test();
                else
                {
                    using var client = new UsageClient();
                    var reading = client.ReadAsync(default).GetAwaiter().GetResult();
                    var p = new Policy();
                    p.Apply(reading, Now);
                    using var list = new Workers();
                    list.Scan(false, client.Pid, probe: true);
                    Console.WriteLine($"Remaining={p.Remaining}%, allowed={reading.Allowed}, reset={Local(p.Reset)}, found={list.Found}, desktop={list.Desktop}, scanErrors={list.Errors}, detail={list.LastError}");
                    if (list.Errors > 0 || list.Desktop < 1)
                        return 4;
                    var check = client.ReadAsync(default).GetAwaiter().GetResult();
                    p.Apply(check, Now);
                    Console.WriteLine("Repeated read OK, permission test only. No live tasks suspended.");
                    if (args[0] == "--enroll")
                    {
                        if (File.Exists(State))
                            throw new IOException("Already enrolled");
                        Directory.CreateDirectory(Home);
                        p.WarnReset = 0;
                        Write(State, JsonSerializer.Serialize(p));
                    }
                }
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e.ToString()); return 2; }
        }
        if (args.Length != 0)
        {
            Console.Error.WriteLine("CodexQuotaGuard [--version | --test | --probe | --enroll]");
            return 1;
        }
        ApplicationConfiguration.Initialize();
        using var single = new Mutex(true, @"Local\CodexQuotaGuard.10.5", out bool first);
        if (!first)
        {
            try
            {
                using var show = EventWaitHandle.OpenExisting(@"Local\CodexQuotaGuard.Show");
                show.Set();
            }
            catch { }
            return 0;
        }
        // Downloading the release and opening the EXE directly must not pause
        // processes before the setup program has verified prerequisites.
        if (!File.Exists(State))
        {
            MessageBox.Show("尚未完成账户预检。请打开 Codex 桌面端并从发布包运行 Install.ps1。", Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 3;
        }
        using var ui = new MonitorUI();
        Application.Run(ui);
        return 0;
    }
    static void Test()
    {
        Policy.Test();
        Console.WriteLine("Policy: 10%, 5%, duplicate, persistence, stale, permissions, account, reset OK");
        void Expect(string cmd, string value)
        {
            if (Workers.Classify(cmd) != value)
                throw new Exception("Worker role: " + cmd);
        }
        Expect(@"""C:\Program Files\test\codex.exe"" -c ""test=ABC"" app-server --analytics-default-enabled", "desktop");
        Expect("codex.exe app-server --stdio", "");
        Expect("codex.exe -c test=1 --enable hello exec-server --remote https://example.invalid", "");
        Expect("codex-windows-sandbox.exe test", "");
        Expect("codex.exe app-server generate-ts --out tests", "");
        Expect("codex.exe exec --json test", "cli");
        Expect("codex.exe -m demo", "cli");
        Console.WriteLine("Process filters OK");
        var psi = new ProcessStartInfo(Environment.ProcessPath!, "--test-workload") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var proc = Process.Start(psi)!;
        try
        {
            var current = new Stopwatch();
            current.Start();
            if (proc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(4)).Result == null)
                throw new Exception("Missing heartbeat");
            var key = proc.StartTime.ToFileTimeUtc();
            var limits = new Policy();
            limits.Apply(new Reading("lab", 10, 1500, true), 900);
            using (var hold = new Hold(proc.Id, key))
            {
                if (!limits.Apply(new Reading("lab", 5, 1500, true), 901).pause)
                    throw new Exception("No threshold hold");
                hold.Pause();
                Task<string?> task;
                do
                {
                    task = proc.StandardOutput.ReadLineAsync();
                } while (task.Wait(140) && task.Result != null && current.ElapsedMilliseconds < 3000);
                if (task.Wait(600) || proc.HasExited || hold.HasExited)
                    throw new Exception("Heartbeat did not pause");
                if (!limits.Apply(new Reading("lab", 99, 2500, true), 1501).resume)
                    throw new Exception("Reset failed");
                hold.Dispose();
                if (!task.Wait(2000) || task.Result == null)
                    throw new Exception("Heartbeat not resumed");
            }
            Console.WriteLine("Real process test (temporary helper only): suspend and resume OK");
        }
        finally { if (!proc.HasExited) proc.Kill(); proc.WaitForExit(1500); }
    }
}
