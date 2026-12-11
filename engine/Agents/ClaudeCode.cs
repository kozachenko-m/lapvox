using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace RaceEngineer.Engine.Agents;

/// <summary>
/// Claude Code as the engineer's agent: the user's own install, on their own login. A session is one
/// `claude` process that reads prompts and writes events as JSON lines for as long as the coach runs.
/// </summary>
public sealed class ClaudeCodeBackend : IAgentBackend
{
    public string Id => "claude";
    public string DisplayName => "Claude Code";

    /// <summary>Path of claude: on PATH first, then the places its installers use.</summary>
    public static string? FindCli()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string>();
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
                candidates.Add(Path.Combine(dir.Trim(), name));
        candidates.Add(Path.Combine(home, ".local", "bin", "claude.exe"));
        candidates.Add(Path.Combine(home, ".claude", "local", "claude.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd"));
        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    /// <summary>A Claude child uses its own login, not a session this process may have been started from.</summary>
    public static void CleanEnvironment(ProcessStartInfo psi)
    {
        foreach (var k in psi.Environment.Keys.Where(k =>
                     k.StartsWith("ANTHROPIC_") || k.StartsWith("CLAUDE_CODE_") || k.StartsWith("CLAUDECODE")).ToList())
            psi.Environment.Remove(k);
    }

    private static (int Code, string Out, string Err) RunCli(string cli, params string[] args)
    {
        var psi = new ProcessStartInfo(cli)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        CleanEnvironment(psi);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var (o, e) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
        if (!p.WaitForExit(20000))
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException("claude did not answer in 20 s");
        }
        return (p.ExitCode, o.Result, e.Result);
    }

    public AgentStatus Probe()
    {
        var cli = FindCli();
        if (cli is null) return new AgentStatus(false, "", "", false, "");
        try
        {
            var v = RunCli(cli, "--version");
            if (v.Code != 0)
            {
                var why = (v.Err.Trim() is { Length: > 0 } err ? err : v.Out.Trim()) is { Length: > 0 } msg ? msg : "claude --version failed";
                return new AgentStatus(true, cli, "", false, why.Length > 200 ? why[..200] : why);
            }
            var version = v.Out.Trim().Split(' ', '\n').FirstOrDefault() ?? "";
            var auth = RunCli(cli, "auth", "status");
            bool loggedIn;
            try { loggedIn = JsonNode.Parse(auth.Out)?["loggedIn"]?.GetValue<bool>() ?? false; }
            catch { loggedIn = auth.Code == 0 && !auth.Out.Contains("false", StringComparison.OrdinalIgnoreCase); }
            return new AgentStatus(true, cli, version, loggedIn, "");
        }
        catch (Exception e)
        {
            return new AgentStatus(true, cli, "", false, e.Message.Length > 200 ? e.Message[..200] : e.Message);
        }
    }

    public IAgentSession Open(AgentSessionOptions options) => new Session(options);

    // Keep only the built-in tools a race engineer actually uses: omitting notebook/todo/plan/skill tools trims
    // thousands of schema tokens from the prompt and keeps every turn under 3 seconds.
    private static readonly string[] BuiltInTools =
    {
        "Read", "Edit", "Write", "Glob", "Grep", "WebSearch", "WebFetch", "Bash",
    };

    private sealed class Session : IAgentSession
    {
        private readonly AgentSessionOptions _o;
        private readonly Channel<JsonNode> _lines = Channel.CreateUnbounded<JsonNode>();
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "RaceEngineer-" + Guid.NewGuid().ToString("N")[..12]);
        private Process? _process;
        private int _requests;

        public Session(AgentSessionOptions options) => _o = options;

        public Task Start(CancellationToken ct)
        {
            var cli = FindCli() ?? throw new InvalidOperationException("Claude Code is not installed");
            Directory.CreateDirectory(_dir);
            var promptFile = Path.Combine(_dir, "system-prompt.md");
            File.WriteAllText(promptFile, _o.SystemPrompt, new UTF8Encoding(false));

            var psi = new ProcessStartInfo(cli)
            {
                WorkingDirectory = _o.WorkingDir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            var args = psi.ArgumentList;
            foreach (var a in new[] { "-p", "--output-format", "stream-json", "--input-format", "stream-json", "--verbose",
                         "--include-partial-messages", "--system-prompt-file", promptFile, "--model=" + _o.Model,
                         "--permission-mode=acceptEdits", "--setting-sources=", "--thinking=disabled", "--effort=" + _o.Effort,
                         "--strict-mcp-config" })                    // only the coach's own tool servers
                args.Add(a);
            var allowed = new List<string>();
            if (_o.Tools == ToolAccess.None) args.Add("--tools=");
            else
            {
                args.Add("--tools=" + string.Join(",", BuiltInTools));
                allowed.AddRange(BuiltInTools);
            }
            if (_o.Mcp.Count > 0)
            {
                var servers = new JsonObject();
                foreach (var m in _o.Mcp)
                {
                    servers[m.Name] = new JsonObject
                    {
                        ["type"] = "http", ["url"] = m.Url,
                        ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + m.Token },
                    };
                    allowed.AddRange(m.Tools.Select(t => $"mcp__{m.Name}__{t}"));
                }
                var mcpFile = Path.Combine(_dir, "mcp.json");
                File.WriteAllText(mcpFile, new JsonObject { ["mcpServers"] = servers }.ToJsonString(), new UTF8Encoding(false));
                args.Add("--mcp-config");
                args.Add(mcpFile);
            }
            if (allowed.Count > 0) args.Add("--allowedTools=" + string.Join(",", allowed));

            CleanEnvironment(psi);
            psi.Environment["DISABLE_AUTOUPDATER"] = "1";
            psi.Environment["DISABLE_AUTO_COMPACT"] = "1";               // a compaction stalls a turn ~20 s
            psi.Environment["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
            psi.Environment["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false";    // no Gmail/Slack/... connectors in the engineer

            var p = Process.Start(psi) ?? throw new InvalidOperationException("claude did not start");
            _process = p;
            ChildProcesses.Adopt(p);
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }   // stay out of the sim's way
            _ = Task.Run(() => ReadOutput(p));
            _ = Task.Run(async () =>
            {
                while (await p.StandardError.ReadLineAsync() is { } line) Log.Debug($"{_o.Name}: {line}");
            });
            return Task.CompletedTask;
        }

        private async Task ReadOutput(Process p)
        {
            try
            {
                while (await p.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (line.Length == 0) continue;
                    try
                    {
                        if (JsonNode.Parse(line) is { } node) _lines.Writer.TryWrite(node);
                    }
                    catch { Log.Debug($"{_o.Name}: not JSON: {line}"); }
                }
                _lines.Writer.TryComplete(new InvalidOperationException("claude exited" + (p.HasExited ? $" with code {p.ExitCode}" : "")));
            }
            catch (Exception e)
            {
                _lines.Writer.TryComplete(e);
            }
        }

        private readonly SemaphoreSlim _writing = new(1, 1);

        private async Task Send(JsonObject message)
        {
            var p = _process ?? throw new InvalidOperationException("session is not started");
            await _writing.WaitAsync();
            try
            {
                await p.StandardInput.WriteAsync(message.ToJsonString() + "\n");
                await p.StandardInput.FlushAsync();
            }
            finally
            {
                _writing.Release();
            }
        }

        public async IAsyncEnumerable<AgentEvent> Turn(string prompt,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Send(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = prompt },
                ["parent_tool_use_id"] = null, ["session_id"] = "default",
            });
            await foreach (var m in _lines.Reader.ReadAllAsync(ct))
            {
                switch (m.S("type"))
                {
                    case "stream_event" when m["parent_tool_use_id"] is null:
                        var ev = m["event"];
                        var kind = ev.S("type");
                        if (kind == "content_block_delta" && ev!["delta"].S("type") == "text_delta")
                            yield return new AgentEvent.Text(ev["delta"].S("text") ?? "");
                        else if (kind is "content_block_stop" or "content_block_start" or "message_delta" or "message_stop")
                            yield return new AgentEvent.BlockEnd();
                        break;
                    case "assistant" when m["error"] is { } error:
                        yield return new AgentEvent.Notice("assistant error " + error.ToJsonString(), true);
                        break;
                    case "result":
                        var usage = m["usage"];
                        var tokens = (long)((usage.D("input_tokens") ?? 0) + (usage.D("cache_read_input_tokens") ?? 0) +
                                            (usage.D("cache_creation_input_tokens") ?? 0));
                        yield return new AgentEvent.TurnEnd(m.B("is_error"), m.S("subtype") ?? "", tokens);
                        yield break;
                    case "system":
                        var sub = m.S("subtype") ?? "";
                        if (sub.Contains("compact") || sub.Contains("retry"))
                            yield return new AgentEvent.Notice($"{sub} {Head(m.ToJsonString(), 300)}", false);
                        break;
                    case "rate_limit_event" when m["rate_limit_info"].S("status") is { } status and not "allowed":
                        yield return new AgentEvent.Notice("rate limit " + Head(m.ToJsonString(), 300), false);
                        break;
                    case "control_request":                          // nothing here asks the host for a decision
                        await Send(new JsonObject
                        {
                            ["type"] = "control_response",
                            ["response"] = new JsonObject
                            {
                                ["subtype"] = "error", ["request_id"] = m.S("request_id"), ["error"] = "not supported by this host",
                            },
                        });
                        break;
                }
            }
        }

        private static string Head(string s, int n) => s.Length > n ? s[..n] : s;

        public Task Interrupt() => _process is { HasExited: false }
            ? Send(new JsonObject
            {
                ["type"] = "control_request", ["request_id"] = $"req_{Interlocked.Increment(ref _requests)}",
                ["request"] = new JsonObject { ["subtype"] = "interrupt" },
            })
            : Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            try
            {
                if (_process is { HasExited: false } p) p.Kill(true);
            }
            catch { }
            _process?.Dispose();
            try { Directory.Delete(_dir, true); } catch { }
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Child processes die with this one, even if it crashes: they all join one kill-on-close job.</summary>
internal static class ChildProcesses
{
    private static readonly IntPtr Job = Create();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    private static IntPtr Create()
    {
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION with LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            var size = IntPtr.Size == 8 ? 144 : 112;
            var info = Marshal.AllocHGlobal(size);
            for (var i = 0; i < size; i++) Marshal.WriteByte(info, i, 0);
            Marshal.WriteInt32(info, 16, 0x2000);
            SetInformationJobObject(job, 9, info, (uint)size);
            Marshal.FreeHGlobal(info);
            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public static void Adopt(Process p)
    {
        try
        {
            if (Job != IntPtr.Zero) AssignProcessToJobObject(Job, p.Handle);
        }
        catch { }
    }
}
