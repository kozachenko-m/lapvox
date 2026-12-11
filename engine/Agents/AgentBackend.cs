using System.Threading.Channels;

namespace RaceEngineer.Engine.Agents;

/// <summary>Can this PC run a session of this agent right now.</summary>
public sealed record AgentStatus(bool Found, string Path, string Version, bool LoggedIn, string Error)
{
    public bool Ok => Found && LoggedIn && Error == "";
}

/// <summary>What the agent may use besides the tools the coach gives it.</summary>
public enum ToolAccess
{
    /// <summary>Words only: no files, shell or web.</summary>
    None,
    /// <summary>The agent's whole toolset: files in its working folder, shell, web, subagents.</summary>
    Full,
}

/// <summary>A tool server the session connects to (MCP over HTTP on this PC).</summary>
public sealed record McpEndpoint(string Name, string Url, string Token, IReadOnlyList<string> Tools);

public sealed record AgentSessionOptions(string Name, string SystemPrompt, string Model, string Effort,
    string WorkingDir, ToolAccess Tools, IReadOnlyList<McpEndpoint> Mcp);

public abstract record AgentEvent
{
    /// <summary>A piece of the answer, as it is being written.</summary>
    public sealed record Text(string Delta) : AgentEvent;
    /// <summary>The text so far is complete (a tool call or the end of the message follows).</summary>
    public sealed record BlockEnd : AgentEvent;
    /// <summary>Something worth a log line: a retry, a compaction, a rate limit.</summary>
    public sealed record Notice(string Message, bool IsError) : AgentEvent;
    /// <summary>The turn is over; always the last event of a turn.</summary>
    public sealed record TurnEnd(bool Failed, string Detail, long ContextTokens) : AgentEvent;
}

/// <summary>
/// One long-lived conversation with an agent CLI. The radio needs four things from any agent: a session
/// that stays warm for the whole drive, text streamed as it is written, a way to cut a turn short, and
/// the coach's tools. Everything else about a CLI stays behind this interface.
/// </summary>
public interface IAgentSession : IAsyncDisposable
{
    Task Start(CancellationToken ct);
    IAsyncEnumerable<AgentEvent> Turn(string prompt, CancellationToken ct);
    Task Interrupt();
}

/// <summary>An agent CLI the engineer can run on: Claude Code today; Codex, OpenCode and others plug in here.</summary>
public interface IAgentBackend
{
    string Id { get; }
    string DisplayName { get; }
    AgentStatus Probe();
    IAgentSession Open(AgentSessionOptions options);
}

/// <summary>
/// A session owned by one task; the rest of the coach talks to it through Ask. Turns run one at a time,
/// and a session that dies is started again.
/// </summary>
public sealed class AgentSession
{
    private readonly record struct Job(string? Prompt, SpeechSink? Sink, TaskCompletionSource<string> Done, bool Reset = false);
    private readonly IAgentBackend _backend;
    private readonly AgentSessionOptions _options;
    private readonly Channel<Job> _jobs = Channel.CreateUnbounded<Job>();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IAgentSession? _live;
    private volatile bool _interrupted;

    public string Name => _options.Name;
    public bool Busy { get; private set; }
    public long ContextTokens { get; private set; }
    public Task Ready => _ready.Task;

    public AgentSession(IAgentBackend backend, AgentSessionOptions options) => (_backend, _options) = (backend, options);

    public Task<string> Ask(string prompt, SpeechSink? sink = null)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Writer.TryWrite(new Job(prompt, sink, done));
        return done.Task;
    }

    /// <summary>Gracefully close the current agent process and spin up a fresh one (used for long-session context rollover).</summary>
    public Task Reset()
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Writer.TryWrite(new Job(null, null, done, Reset: true));
        return done.Task;
    }

    public Task Interrupt()
    {
        _interrupted = true;
        return _live?.Interrupt() ?? Task.CompletedTask;
    }

    public async Task Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TaskCompletionSource<string>? pending = null;
            try
            {
                await using var session = _backend.Open(_options);
                await session.Start(ct);
                _live = session;
                ContextTokens = 0;
                Log.Info($"{Name} session up");
                _ready.TrySetResult();
                while (true)
                {
                    var job = await _jobs.Reader.ReadAsync(ct);
                    if (job.Reset)
                    {
                        Log.Info($"{Name} session rolling over");
                        job.Done.TrySetResult("");
                        break;
                    }
                    var (prompt, sink, done) = (job.Prompt!, job.Sink, job.Done);
                    pending = done;
                    _interrupted = false;
                    Busy = true;
                    var (t0, first, text, context) = (Clock.Now, (double?)null, new System.Text.StringBuilder(), 0L);
                    await foreach (var ev in session.Turn(prompt, ct))
                    {
                        switch (ev)
                        {
                            case AgentEvent.Text t:
                                first ??= Clock.Now - t0;
                                text.Append(t.Delta);
                                sink?.Feed(t.Delta);
                                break;
                            case AgentEvent.BlockEnd:
                                sink?.EndBlock();                    // speak what is pending before any tool call
                                break;
                            case AgentEvent.Notice n:
                                if (n.IsError) Log.Error($"{Name}: {n.Message}");
                                else Log.Warn($"{Name} +{Clock.Now - t0:0.0}s: {n.Message}");
                                break;
                            case AgentEvent.TurnEnd end:
                                context = end.ContextTokens;
                                if (context > 0) ContextTokens = context;
                                if (end.Failed)
                                {
                                    if (_interrupted) Log.Info($"{Name}: turn interrupted");
                                    else Log.Error($"{Name}: turn failed: {end.Detail}");
                                }
                                break;
                        }
                    }
                    Busy = false;
                    Log.Info($"{Name} turn {Clock.Now - t0:0.00}s (first text {(first is { } f ? $"{f:0.00}s" : "-")}, context {context} tok)");
                    done.TrySetResult(text.ToString());
                    pending = null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                pending?.TrySetCanceled();
                return;
            }
            catch (Exception e)
            {
                Log.Error($"{Name} session crashed; restarting", e);
                Busy = false;
                pending?.TrySetException(e);
                try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { return; }
            }
            finally
            {
                _live = null;
            }
        }
    }
}
