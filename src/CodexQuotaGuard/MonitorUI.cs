using System.Diagnostics;
using System.Text;
using System.Text.Json;
using static Guard.Program;
namespace Guard;

internal sealed class MonitorUI : ApplicationContext
{
    readonly EventWaitHandle show = new(false, EventResetMode.AutoReset, @"Local\CodexQuotaGuard.Show");
    readonly System.Windows.Forms.Timer timer = new() { Interval = 900 };
    readonly UsageClient client = new();
    readonly Workers workers = new();
    readonly NotifyIcon tray = new();
    readonly ContextMenuStrip menu = new();
    readonly ToolStripMenuItem headline = new() { Enabled = false };
    readonly ToolStripMenuItem subline = new() { Enabled = false };
    readonly CancellationTokenSource stop = new();
    readonly string logFile = Path.Combine(Home, "events.log");
    readonly string statusFile = Path.Combine(Home, "status.txt");
    Policy policy = new();
    int failures, previousFound = -1;
    long nextRead, nextScan, nextStatus, lastTick, lastRetry;
    bool failedSafe, scanProblem, closed, lastHeld, writingError, confirming;
    string lastStatus = "";
    Task<Reading>? query;
    Form? notice;
    bool Blocking => policy.Locked || failedSafe;
    string Percent => policy.Remaining < 0 ? "等待查询" : $"剩余 {policy.Remaining}%";
    string Mode => scanProblem ? "部分进程无法检查" : policy.Locked ? "已进入暂停保护" : failedSafe ? "额度未确认，临时暂停" :
        failures > 0 ? "查询失败，正在重试" : policy.Checked == 0 ? "正在核实额度" : policy.Remaining <= 10 ? "额度预警" : "保护中";
    public MonitorUI()
    {
        try
        {
            if (File.Exists(State))
                policy = JsonSerializer.Deserialize<Policy>(File.ReadAllText(State)) ?? throw new InvalidDataException();
            if (policy.Account.Length is not (0 or 64) || policy.Reset > 253402300799L || policy.Checked > 253402300799L || policy.HoldReset > 253402300799L)
                throw new InvalidDataException();
        }
        catch { policy = new Policy(); failedSafe = true; }
        // Do not let a previously low or unknown allowance slip through on restart.
        if (policy.Remaining is >= 0 and <= 10 && Now - policy.Checked > 30)
            failedSafe = true;
        if (policy.Checked == 0 || Now - policy.Checked > 180 || Now < policy.Checked || Now >= policy.Reset)
            failedSafe = true;
        menu.Items.Add(headline);
        menu.Items.Add(subline);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("查看状态", null, (_, _) => ShowStatus());
        menu.Items.Add("立即检查额度", null, (_, _) => { nextRead = 0; nextScan = 0; });
        menu.Items.Add("查看记录", null, (_, _) => { try { Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { logFile }, UseShellExecute = false }); } catch { } });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出并解除本次保护…", null, (_, _) => ConfirmExit(false));
        menu.Items.Add("取消登录自启并退出…", null, (_, _) => ConfirmExit(true));
        tray.Icon = SystemIcons.Shield;
        tray.Text = Title;
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowStatus();
        tray.BalloonTipClicked += (_, _) => ShowStatus();
        tray.Visible = true;
        Log("已启动。剩余 10% 提醒，5% 暂停。");
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Tick();
        if (policy.Locked)
            Announce("暂停保护仍生效", Information());
    }
    void Log(string text)
    {
        try
        {
            if (File.Exists(logFile) && new FileInfo(logFile).Length > 262144)
                File.Move(logFile, logFile + ".old", true);
            File.AppendAllText(logFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}\r\n", new UTF8Encoding(true));
        }
        catch { }
    }
    void Announce(string what, string body, bool popup = true)
    {
        Log(what + "  " + body);
        try
        {
            tray.ShowBalloonTip(15000, Title + " · " + what, body, popup ? ToolTipIcon.Warning : ToolTipIcon.Info);
            if (popup)
                Display(what, body);
        }
        catch { }
    }
    void Display(string what, string body)
    {
        notice?.Close();
        var f = new Form
        {
            Text = Title,
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = true,
            Icon = SystemIcons.Shield,
            ClientSize = new Size(460, 292),
            AutoScaleMode = AutoScaleMode.Dpi,
            BackColor = Color.White,
            TopMost = true
        };
        var title = new Label { Text = what, Location = new Point(24, 18), Size = new Size(416, 38), Font = new Font("Microsoft YaHei UI", 13, FontStyle.Bold), ForeColor = Color.FromArgb(18, 57, 76) };
        var text = new Label { Text = body, Location = new Point(24, 68), Size = new Size(412, 162), Font = new Font("Microsoft YaHei UI", 10), ForeColor = Color.FromArgb(26, 39, 49) };
        var close = new Button { Text = "知道了", Location = new Point(332, 242), Size = new Size(102, 32) };
        close.Click += (_, _) => f.Close();
        f.AcceptButton = close;
        f.CancelButton = close;
        f.Controls.AddRange([title, text, close]);
        f.FormClosed += (_, _) => { if (notice == f) notice = null; };
        notice = f;
        f.Show();
        f.TopMost = false;
    }
    string Information() => $"套餐{Percent}    ·    重置 {Local(policy.Reset)}（本机时间）\r\n上次核实    {Local(policy.Checked)}\r\n检测到 {workers.Found} 个任务进程，已挂起 {workers.Count} 个\r\n\r\n剩余 10% 提醒，5% 暂停。重置并核实后自动恢复仍在运行的进程。无法拦截已发送的请求、云端或其他设备的用量。";
    void ShowStatus() => Display(Mode, Information());
    void ConfirmExit(bool disable)
    {
        if (confirming)
            return;
        confirming = true;
        try
        {
            string title = disable ? "取消自动启动并退出" : "退出本次保护";
            if (MessageBox.Show("退出将立即解除本程序的暂停，继续运行可能消耗已有积分。" + (disable ? "下次登录也不会自动启动。" : "下次登录会按原设置启动。") + "\r\n\r\n确定退出吗？", title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            if (disable && File.Exists(StartLink))
            {
                try
                {
                    File.Delete(StartLink);
                }
                catch { MessageBox.Show("无法移除登录快捷方式，保护将继续运行。", Title); return; }
            }
            ExitThread();
        }
        finally { confirming = false; }
    }
    void Save()
    {
        try
        {
            Write(State, JsonSerializer.Serialize(policy));
            writingError = false;
        }
        catch { if (!writingError) Announce("保存状态失败", "本次保护仍在运行，请检查本地磁盘空间。"); writingError = true; }
    }
    void RefreshView(long now)
    {
        string summary = $"{Mode} · {Percent} · {workers.Count}/{workers.Found}";
        if (lastStatus != summary || now >= nextStatus)
        {
            headline.Text = $"{Mode}   {Percent}";
            subline.Text = $"暂停 {workers.Count}/{workers.Found} 个任务进程";
            tray.Text = Title + " · " + summary;
            tray.Icon = Blocking ? SystemIcons.Warning : scanProblem || failures > 0 ? SystemIcons.Error : SystemIcons.Shield;
            try
            {
                Write(statusFile, $"{Title} · {Mode}\r\n{Information()}\r\n\r\n运行时间戳    {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}    进程 {Environment.ProcessId}\r\n");
            }
            catch { }
            lastStatus = summary;
            nextStatus = now + 30;
        }
    }
    void Tick()
    {
        if (closed)
            return;
        try
        {
            Step(Now);
        }
        catch (Exception ex) { if (!scanProblem) Log("监控异常 " + ex.GetType().Name); scanProblem = true; nextScan = 0; }
    }
    void Step(long now)
    {
        bool warn = false, paused = false, resumed = false, recovered = false, stale = false;
        if (lastTick > 0 && (now - lastTick > 20 || now < lastTick))
        {
            nextRead = nextScan = 0;
            if (now - policy.Checked > 180 || policy.Remaining <= 10 || now < lastTick)
                failedSafe = true;
        }
        lastTick = now;
        if (query != null && query.IsCompleted)
        {
            var done = query;
            query = null;
            try
            {
                var data = done.GetAwaiter().GetResult();
                // Discard answers to requests that spanned a prolonged sleep.
                if (now - lastRetry > 35)
                    throw new TimeoutException();
                (warn, paused, resumed) = policy.Apply(data, now);
                recovered = failedSafe;
                failures = 0;
                failedSafe = false;
                Save();
                nextScan = nextStatus = 0;
                int interval = policy.Locked ? 120 : workers.Found == 0 ? 120 : policy.Remaining <= 10 ? 10 : policy.Remaining <= 20 ? 25 : 90;
                nextRead = now + interval;
                long reset = policy.Locked ? policy.HoldReset : policy.Reset;
                if (reset > now)
                    nextRead = Math.Min(nextRead, reset + 1);
            }
            catch (Exception e)
            {
                failures++;
                if (failures == 1)
                    Log("额度读取未通过，正在重试。" + e.GetType().Name);
                nextRead = now + (failures < 3 ? 8 : 30);
            }
        }
        if (failures > 0 && !Blocking && (failures >= 3 || (policy.Remaining <= 10 && failures >= 2) ||
             (policy.Checked > 0 && (now - policy.Checked > 180 || now >= policy.Reset))))
        {
            failedSafe = true;
            stale = true;
        }
        if (Blocking != lastHeld)
            nextScan = 0;
        if (now >= nextScan)
        {
            workers.Scan(Blocking, client.Pid);
            if (previousFound == 0 && workers.Found > 0 && !Blocking &&
                (now - policy.Checked > 90 || (policy.Remaining <= 10 && now - policy.Checked > 15)))
            {
                failedSafe = true;
                workers.Scan(true, client.Pid);
            }
            lastHeld = Blocking;
            nextScan = now + (Blocking ? 1 : 5);
            if (workers.Errors > 0 && !scanProblem)
                Announce("部分进程无法检查", "有本机进程暂时无法识别或挂起，请检查任务状态。" + workers.LastError);
            scanProblem = workers.Errors > 0;
            if (previousFound <= 0 && workers.Found > 0)
                nextRead = 0;
            previousFound = workers.Found;
        }
        if (query == null && now >= nextRead)
        {
            lastRetry = now;
            query = Task.Run(() => client.ReadAsync(stop.Token));
        }
        RefreshView(now);
        if (paused)
            Announce("已启动暂停保护", $"套餐{Percent}。已挂起 {workers.Count} 个本机 Codex 任务进程。\r\n预计重置时间为 {Local(policy.HoldReset)}（本机时间）。核实额度恢复后会自动解除暂停。\r\n\r\n请保持程序运行。已发出的请求仍可能计费。");
        else if (stale)
            Announce("正在核实额度", "暂时无法确认当前账户的套餐额度，已临时暂停可识别的本机 Codex 任务。核实可用后自动解除。可从托盘查看状态。");
        else if (warn)
            Announce("套餐额度提醒", $"套餐{Percent}，降至 5% 时将暂停本机 Codex 任务。\r\n预计重置时间为 {Local(policy.Reset)}（本机时间）。\r\n\r\n长任务可能在两次检查之间耗尽余额，建议暂缓提交大任务。");
        else if ((resumed || recovered) && !Blocking)
        {
            notice?.Close();
            Announce(resumed ? "套餐额度已重置" : "已核实可用额度", $"套餐{Percent}，已解除本机保护暂停。请检查长时间暂停后可能断开的任务。", false);
        }
        if (show.WaitOne(0))
            ShowStatus();
    }
    protected override void ExitThreadCore()
    {
        Cleanup();
        base.ExitThreadCore();
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Cleanup();
        base.Dispose(disposing);
    }
    void Cleanup()
    {
        if (closed)
            return;
        closed = true;
        timer.Stop();
        stop.Cancel();
        workers.Dispose();
        try
        {
            Write(statusFile, $"{Title}已退出。{DateTime.Now:yyyy-MM-dd HH:mm:ss}\r\n");
        }
        catch { }
        Log("已退出，已解除本程序的暂停。");
        tray.Visible = false;
        notice?.Close();
        tray.Dispose();
        menu.Dispose();
        timer.Dispose();
        show.Dispose();
        client.Dispose();
        stop.Dispose();
    }
}
