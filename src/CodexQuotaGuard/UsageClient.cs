using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Guard;

// This private app-server is for account/rateLimits/read only. It never opens a thread.
internal sealed class UsageClient : IDisposable
{
    public static string Cli => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Programs\OpenAI\Codex\bin\codex.exe");

    private readonly object sync = new();
    private readonly SemaphoreSlim oneReader = new(1, 1);
    private Process? server;
    private bool disposed;
    private long startedAt;
    private int requestId;
    private int pid;
    public int Pid => Volatile.Read(ref pid);

    public async Task<Reading> ReadAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(22));
        var cancel = deadline.Token;
        bool acquired = false;
        try
        {
            await oneReader.WaitAsync(cancel).ConfigureAwait(false);
            acquired = true;
            Process child;
            bool initialize;
            lock (sync)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (server != null && (server.HasExited ||
                    Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromMinutes(10)))
                    CloseLocked();
                cancel.ThrowIfCancellationRequested();
                initialize = server == null;
                child = server ?? StartLocked();
            }

            if (initialize)
            {
                await SendAsync(child,
                    """{"id":1,"method":"initialize","params":{"clientInfo":{"name":"codex_quota_guard","title":"Codex Quota Guard","version":"1.0"}}}""",
                    cancel).ConfigureAwait(false);
                using var hello = await ReceiveAsync(child, 1, cancel).ConfigureAwait(false);
                await SendAsync(child, """{"method":"initialized"}""", cancel).ConfigureAwait(false);
            }

            int id = ++requestId;
            await SendAsync(child, JsonSerializer.Serialize(new
            {
                id,
                method = "account/rateLimits/read",
                @params = new
                {
                    excludeResetCreditDetails = true
                }
            }), cancel).ConfigureAwait(false);
            using var response = await ReceiveAsync(child, id, cancel).ConfigureAwait(false);
            return Reading.Parse(response.RootElement.GetProperty("result"));
        }
        catch
        {
            if (acquired)
                lock (sync)
                    CloseLocked();
            token.ThrowIfCancellationRequested();
            if (cancel.IsCancellationRequested)
                throw new TimeoutException("Codex usage check timed out.");
            throw new IOException("Codex usage check unavailable.");
        }
        finally
        {
            if (acquired)
                oneReader.Release();
        }
    }

    private Process StartLocked()
    {
        var start = new ProcessStartInfo(Cli, "app-server --stdio")
        {
            WorkingDirectory = Path.GetDirectoryName(Cli)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        // Let the CLI select the locally signed-in account. Do not forward API keys,
        // auth tokens or a binding to the parent desktop session.
        foreach (var name in start.Environment.Keys.ToArray())
        {
            if (name.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) ||
                name.ToUpperInvariant() is "OPENAI_BASE_URL" or "OPENAI_API_BASE" or
                "CHATGPT_BASE_URL" or "CODEX_APP_TOOLS_PIPE_PATH" or "CODEX_MCP_PARENT_BINDING" or
                "CODEX_MCP_PARENT_PID" or "CODEX_THREAD_ID" or "CODEX_SESSION_ID" or "CODEX_TOOL_CALL_ID")
                start.Environment.Remove(name);
        }
        server = Process.Start(start) ?? throw new IOException();
        Volatile.Write(ref pid, server.Id);
        startedAt = Stopwatch.GetTimestamp();
        requestId = 1;
        _ = DrainAsync(server.StandardError.BaseStream);
        return server;
    }

    private static async Task DrainAsync(Stream stream)
    {
        try
        {
            await stream.CopyToAsync(Stream.Null).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static Task SendAsync(Process child, string message, CancellationToken token) =>
        child.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), token)
            .AsTask().WaitAsync(token);

    private static async Task<JsonDocument> ReceiveAsync(Process child, int id, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // A redirected anonymous pipe may have a synchronous native handle.
            // Bound the wait independently of the pipe driver's cancellation support.
            string? line = await child.StandardOutput.ReadLineAsync().WaitAsync(token).ConfigureAwait(false);
            if (line == null)
                throw new EndOfStreamException();
            var reply = JsonDocument.Parse(line);
            var root = reply.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("id", out var key) && key.ValueKind == JsonValueKind.Number &&
                key.TryGetInt32(out int received) && received == id &&
                !root.TryGetProperty("method", out _))
            {
                if (root.TryGetProperty("result", out _) && !root.TryGetProperty("error", out _))
                    return reply;
                reply.Dispose();
                throw new IOException();
            }
            reply.Dispose(); // Notifications are not fresh readings.
        }
    }

    private void CloseLocked()
    {
        if (server == null)
            return;
        var child = server;
        server = null;
        // Closing the input pipe sends EOF to our private stdio server. Never
        // target other Codex processes or terminate an entire process tree.
        try
        {
            child.StandardInput.Close();
        }
        catch { }
        try
        {
            if (!child.WaitForExit(500))
            {
                child.Kill(entireProcessTree: false);
                child.WaitForExit(500);
            }
        }
        catch { }
        child.Dispose();
        Volatile.Write(ref pid, 0);
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            CloseLocked();
        }
    }
}
