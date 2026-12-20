using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EstreamAssistant.Core.Logging;
using EstreamAssistant.Core.Sharing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace EstreamAssistant.App.Services;

/// <summary>
/// Serves <see cref="MuseMcpServer"/> over HTTP (MCP "streamable HTTP", plain JSON answers) so Meta Muse can check
/// receipts from off-site over Tailscale (musemcp.txt). Off unless turned on in Settings. Every request needs the token;
/// browsers are refused. By default it listens on localhost only and Tailscale's HTTPS (tailscale serve) answers
/// https://&lt;pc&gt;.&lt;tailnet&gt;.ts.net for it: Muse won't send its key to a raw http IP address.
/// </summary>
public sealed class MuseMcpHost(AppLog log, TailscaleServe? tailscale = null) : IAsyncDisposable
{
    private readonly TailscaleServe _tailscale = tailscale ?? new TailscaleServe();
    private int? _servedPort; // the port tailscale serve forwards to, while it's ours
    public const string Path = "/mcp";
    private const int MaxBody = 256 * 1024;
    private WebApplication? _app;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>"Off.", "Listening on http://100.x.y.z:8765/mcp", or why it couldn't start.</summary>
    public string Status { get; private set; } = "Off.";
    public event EventHandler? StatusChanged;

    // ---------- token ----------

    /// <summary>The token Muse sends (Authorization: Bearer …), made once and kept in the app's folder.</summary>
    public static string GetOrCreateToken(string file)
    {
        try
        {
            if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: >= 32 } t) return t;
        }
        catch (IOException) { }
        return NewToken(file);
    }

    public static string NewToken(string file)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, token);
        return token;
    }

    // ---------- address ----------

    /// <summary>This PC's Tailscale address (100.64.0.0/10), or null when Tailscale isn't running.</summary>
    public static IPAddress? TailscaleAddress()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [100, var b, _, _] && (b & 0xC0) == 64);
        }
        catch (NetworkInformationException) { return null; }
    }

    /// <summary>
    /// The address to listen on, or why not. Empty = localhost behind Tailscale HTTPS (<paramref name="https"/> true);
    /// "localhost" = this PC only; "tailscale" = plain http on the 100.x address; or one IP of this PC.
    /// </summary>
    public static (IPAddress? Ip, bool Https, string? Problem) Resolve(string setting)
    {
        var (ip, problem) = ResolvePlain(setting);
        return (ip, setting.Trim().Length == 0 && ip is not null, problem);
    }

    private static (IPAddress? Ip, string? Problem) ResolvePlain(string setting)
    {
        var s = setting.Trim();
        if (s.Length == 0) return (IPAddress.Loopback, null);
        if (s.Equals("tailscale", StringComparison.OrdinalIgnoreCase))
            return TailscaleAddress() is { } ts ? (ts, null) : (null, "Tailscale isn't connected on this PC, so Muse's check is off. Connect Tailscale, then Save settings again.");
        if (s.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return (IPAddress.Loopback, null);
        if (!IPAddress.TryParse(s, out var ip)) return (null, $"\"{s}\" isn't an IP address. Leave it empty for the Tailscale address.");
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return (null, "Listening on every network isn't allowed (the store data would be open to the whole LAN). Leave it empty for Tailscale.");
        return (ip, null);
    }

    // ---------- start / stop ----------

    public async Task StartAsync(MuseMcpServer server, string address, int port, string token)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            var (ip, https, problem) = Resolve(address);
            if (_servedPort is { } old && (!https || old != port))
            {
                // The https address still points at the old setup: take it off first.
                if (await _tailscale.StopAsync(old).ConfigureAwait(false) is { } p) log.Warn("Muse MCP: " + p);
                _servedPort = null;
            }
            if (ip is null) { SetStatus(problem!); log.Warn("Muse MCP not started: " + problem); return; }
            if (port is < 1024 or > 65535) { SetStatus($"Port {port} isn't allowed: use 1024-65535."); return; }

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = MaxBody;
                k.Listen(ip, port);
            });
            var app = builder.Build();
            var tokenBytes = Encoding.UTF8.GetBytes(token);
            // Both https://<pc>.ts.net and https://<pc>.ts.net/mcp answer, whichever Muse is given.
            foreach (var path in new[] { Path, "/" })
            {
                app.MapPost(path, ctx => HandleAsync(ctx, server, tokenBytes));
                app.MapMethods(path, ["GET", "DELETE", "PUT", "PATCH"], ctx =>
                {
                    // No server-sent event stream: every answer comes back on the POST.
                    ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                    ctx.Response.Headers.Allow = "POST";
                    return Task.CompletedTask;
                });
            }
            await app.StartAsync().ConfigureAwait(false);
            _app = app;
            var local = $"http://{(ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString())}:{port}{Path}";
            log.Info($"Muse MCP listening on {local} (read-only, token required).");
            if (!https)
            {
                SetStatus($"On: Muse can connect to {local} with the token below.");
                return;
            }

            SetStatus("Turning on Tailscale's https address…");
            var (url, tsProblem) = await _tailscale.StartAsync(port).ConfigureAwait(false);
            if (url is null)
            {
                log.Warn("Muse MCP: tailscale serve failed: " + tsProblem);
                await StopCoreAsync().ConfigureAwait(false);
                SetStatus(tsProblem!);
                return;
            }
            _servedPort = port;
            SetStatus($"On: Muse can connect to {url}{Path} with the token below (Tailscale HTTPS, tailnet only).");
            log.Info($"Muse MCP: Tailscale HTTPS {url}{Path} -> {local}.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or Microsoft.AspNetCore.Connections.AddressInUseException)
        {
            log.Error("Starting the Muse MCP failed", ex);
            SetStatus($"Couldn't start on port {port}: {ex.Message}");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stops listening. <paramref name="removeHttps"/>: also take the Tailscale https address off (unticked);
    /// left on when the app just closes, so it's there again on the next start.</summary>
    public async Task StopAsync(int port = 0, bool removeHttps = true)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            string? problem = null;
            // Also the saved port: the https address may be left from an earlier start of the app.
            // TailscaleServe only takes it off when it still points at the check.
            if (removeHttps)
                foreach (var p in new[] { _servedPort ?? 0, port }.Where(p => p > 0).Distinct())
                {
                    problem = await _tailscale.StopAsync(p).ConfigureAwait(false);
                    if (problem is not null) { log.Warn("Muse MCP: " + problem); break; }
                }
            if (problem is null) _servedPort = null;
            SetStatus(problem is null ? "Off." : "Off. " + problem);
        }
        finally { _gate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (_app is null) return;
        var app = _app;
        _app = null;
        try
        {
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3))) await app.StopAsync(cts.Token).ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
            log.Info("Muse MCP stopped.");
        }
        catch (Exception ex) { log.Warn("Stopping the Muse MCP: " + ex.Message); }
    }

    public async ValueTask DisposeAsync() => await StopAsync(removeHttps: false).ConfigureAwait(false);

    private void SetStatus(string s)
    {
        Status = s;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------- one request ----------

    private async Task HandleAsync(HttpContext ctx, MuseMcpServer server, byte[] token)
    {
        var who = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
        // Through tailscale serve the connection is from localhost; Tailscale says who it really is.
        if (ctx.Connection.RemoteIpAddress is { } rip && IPAddress.IsLoopback(rip))
        {
            var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString();
            var login = ctx.Request.Headers["Tailscale-User-Login"].ToString();
            if (fwd.Length > 0 || login.Length > 0) who = $"{(fwd.Length > 0 ? fwd : who)}{(login.Length > 0 ? $" ({login})" : "")} via Tailscale HTTPS";
        }
        // A web page can't reach it from someone's browser (DNS rebinding): Muse's client sends no Origin.
        if (ctx.Request.Headers.Origin.Count > 0)
        {
            log.Warn($"Muse MCP: refused a browser request from {who} (Origin {ctx.Request.Headers.Origin}).");
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var auth = ctx.Request.Headers.Authorization.ToString();
        var given = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8.GetBytes(auth[7..].Trim()) : [];
        if (given.Length != token.Length || !CryptographicOperations.FixedTimeEquals(given, token))
        {
            log.Warn($"Muse MCP: refused a request from {who} without the right token.");
            await Task.Delay(1000, ctx.RequestAborted).ConfigureAwait(false); // slows guessing
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            return;
        }

        JsonNode? message;
        try { message = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted).ConfigureAwait(false); }
        catch (JsonException)
        {
            await WriteAsync(ctx, StatusCodes.Status400BadRequest, new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "Parse error: the body isn't JSON." },
            }).ConfigureAwait(false);
            return;
        }
        if (message is JsonArray)
        {
            await WriteAsync(ctx, StatusCodes.Status400BadRequest, new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = new JsonObject { ["code"] = -32600, ["message"] = "Batches aren't supported: send one message at a time." },
            }).ConfigureAwait(false);
            return;
        }

        var answer = await server.HandleAsync(message, ctx.RequestAborted).ConfigureAwait(false);
        if (answer is null) { ctx.Response.StatusCode = StatusCodes.Status202Accepted; return; }
        await WriteAsync(ctx, StatusCodes.Status200OK, answer).ConfigureAwait(false);
    }

    private static async Task WriteAsync(HttpContext ctx, int status, JsonObject body)
    {
        ctx.Response.StatusCode = status;
        // Hand-off 10: without a charset, PowerShell read "·" as "Â·".
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(body.ToJsonString(MuseMcpServer.Plain), ctx.RequestAborted).ConfigureAwait(false);
    }
}
