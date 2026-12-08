using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using RaceEngineer.Engine.Agents;

namespace RaceEngineer.Engine.Tools;

/// <summary>Something the engineer can do or look up. Run gets the arguments and returns text for the model.</summary>
public sealed record Tool(string Name, string Description, JsonObject Schema, Func<JsonObject, Task<string>> Run);

/// <summary>
/// The coach's tools as an MCP server on this PC (HTTP, loopback only, one random token per run).
/// MCP is the one tool protocol every agent CLI speaks, so the same server serves whichever agent
/// the engineer runs on, and a plugin is just one more server next to it.
/// </summary>
public sealed class McpServer : IDisposable
{
    private readonly HttpListener _http = new();
    private readonly Dictionary<string, Tool> _tools;
    private readonly string _name;
    public McpEndpoint Endpoint { get; }

    public McpServer(string name, IEnumerable<Tool> tools)
    {
        _name = name;
        _tools = tools.ToDictionary(t => t.Name);
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _http.Prefixes.Add($"http://127.0.0.1:{port}/");
        _http.Start();
        Endpoint = new McpEndpoint(name, $"http://127.0.0.1:{port}/mcp", token, _tools.Keys.ToList());
        _ = Task.Run(Accept);
    }

    private async Task Accept()
    {
        while (_http.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _http.GetContextAsync(); }
            catch { return; }
            _ = Task.Run(() => Serve(ctx));
        }
    }

    private async Task Serve(HttpListenerContext ctx)
    {
        try
        {
            if (ctx.Request.Headers["Authorization"] != "Bearer " + Endpoint.Token)
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            if (ctx.Request.HttpMethod != "POST")                    // no server-initiated stream is offered
            {
                ctx.Response.StatusCode = 405;
                ctx.Response.AddHeader("Allow", "POST");
                return;
            }
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8)) body = await reader.ReadToEndAsync();
            var message = JsonNode.Parse(body);
            JsonNode? reply;
            if (message is JsonArray batch)
            {
                var answers = new JsonArray();
                foreach (var m in batch)
                    if (await Handle(m as JsonObject) is { } one) answers.Add(one);
                reply = answers.Count > 0 ? answers : null;
            }
            else reply = await Handle(message as JsonObject);
            if (reply is null)
            {
                ctx.Response.StatusCode = 202;                       // notifications get no body
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }
        catch (Exception e)
        {
            Log.Debug($"mcp {_name}: {e.Message}");
            try { ctx.Response.StatusCode = 400; } catch { }
        }
        finally
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    private async Task<JsonObject?> Handle(JsonObject? m)
    {
        if (m is null) return null;
        var id = m["id"]?.DeepClone();
        var p = m["params"] as JsonObject;
        JsonObject Result(JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        switch (m.S("method"))
        {
            case "initialize":
                return Result(new JsonObject
                {
                    ["protocolVersion"] = p.S("protocolVersion") ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = _name, ["version"] = "1.0.0" },
                });
            case "ping":
                return Result(new JsonObject());
            case "tools/list":
                return Result(new JsonObject
                {
                    ["tools"] = new JsonArray(_tools.Values.Select(t => (JsonNode?)new JsonObject
                    {
                        ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = t.Schema.DeepClone(),
                    }).ToArray()),
                });
            case "tools/call":
                var (text, failed) = ("", false);
                if (!_tools.TryGetValue(p.S("name") ?? "", out var tool)) (text, failed) = ("unknown tool " + p.S("name"), true);
                else
                {
                    Log.Debug($"tool {tool.Name} {Json.Str(p?["arguments"])}");
                    try { text = await tool.Run(p?["arguments"] as JsonObject ?? new JsonObject()); }
                    catch (Exception e)
                    {
                        Log.Error($"tool {tool.Name} failed", e);
                        (text, failed) = ($"{tool.Name} failed: {e.Message}", true);
                    }
                }
                return Result(new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["isError"] = failed,
                });
            default:
                if (id is null) return null;                         // a notification we have no use for
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = id,
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "method not found: " + m.S("method") },
                };
        }
    }

    public void Dispose()
    {
        try { _http.Stop(); } catch { }
        _http.Close();
    }
}
