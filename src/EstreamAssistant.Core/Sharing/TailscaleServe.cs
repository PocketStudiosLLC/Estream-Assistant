using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace EstreamAssistant.Core.Sharing;

/// <summary>
/// Puts Muse's receipt check behind Tailscale's HTTPS (<c>tailscale serve</c>): Muse can't send its key to a raw
/// http://100.x address, so the app listens on localhost and Tailscale answers https://&lt;pc&gt;.&lt;tailnet&gt;.ts.net
/// with a real certificate, for the tailnet only (Serve, not Funnel). The serve setting is kept by Tailscale.
/// </summary>
public sealed class TailscaleServe(Func<string[], TimeSpan, CancellationToken, Task<TailscaleServe.CliResult>>? run = null)
{
    public sealed record CliResult(int ExitCode, string Output, bool TimedOut);

    private readonly Func<string[], TimeSpan, CancellationToken, Task<CliResult>> _run = run ?? RunCliAsync;

    /// <summary>What <c>tailscale serve</c> forwards to: this PC only.</summary>
    public static string Target(int port) => $"http://127.0.0.1:{port}";

    /// <summary>
    /// Turns the https address on (forwarding to localhost:<paramref name="port"/>) and returns it, e.g.
    /// https://estreamserver.tail1234.ts.net, or the problem in the owner's words.
    /// </summary>
    public async Task<(string? Url, string? Problem)> StartAsync(int port, CancellationToken ct = default)
    {
        var status = await _run(["status", "--json"], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (status.ExitCode == -1)
            return (null, "Tailscale isn't installed on this PC (tailscale.exe wasn't found), so Muse's check is off.");
        var (host, statusProblem) = ParseDnsName(status.Output);
        if (host is null) return (null, statusProblem ?? "Tailscale isn't connected on this PC. Connect Tailscale, then Save settings again.");

        var current = await _run(["serve", "status", "--json"], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var other = OtherRootHandler(current.Output, Target(port));
        if (other is not null)
            return (null, $"Tailscale's https address on this PC is already used for something else ({other}). " +
                          "Nothing was changed. Ask Chase before replacing it.");

        // --bg keeps it after this command ends (and after restarts). Root, so https://<pc>.ts.net and …/mcp both work.
        var serve = await _run(["serve", "--bg", "--https=443", Target(port)], TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
        if (serve.TimedOut || serve.ExitCode != 0)
        {
            var link = FindLink(serve.Output);
            if (link is not null)
                return (null, $"Tailscale HTTPS isn't turned on for this tailnet yet. Open {link} (Tailscale admin), allow HTTPS, then Save settings again.");
            var said = OneLine(serve.Output);
            return (null, serve.TimedOut
                ? "Tailscale didn't answer in time when turning on its https address." + (said.Length > 0 ? " It said: " + said : "")
                : "Tailscale couldn't turn on its https address: " + (said.Length > 0 ? said : $"exit code {serve.ExitCode}") +
                  $" (by hand, in a Command Prompt: tailscale serve --bg --https=443 {Target(port)})");
        }
        return ($"https://{host}", null);
    }

    /// <summary>Takes the https address off again, only when it still points at the check.</summary>
    public async Task<string?> StopAsync(int port, CancellationToken ct = default)
    {
        var current = await _run(["serve", "status", "--json"], TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        if (current.ExitCode != 0 || RootHandler(current.Output) != Target(port)) return null; // not ours: leave it alone
        var off = await _run(["serve", "--https=443", "off"], TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        return off.ExitCode == 0 ? null : "Tailscale's https address couldn't be turned off: " + OneLine(off.Output);
    }

    // ---------- parsing (tested) ----------

    /// <summary>Self.DNSName from <c>tailscale status --json</c>, without the trailing dot, or why not.</summary>
    public static (string? Host, string? Problem) ParseDnsName(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("BackendState", out var state) && state.GetString() is { } s && s != "Running")
                return (null, $"Tailscale isn't connected on this PC (it says \"{s}\"). Connect Tailscale, then Save settings again.");
            if (root.TryGetProperty("Self", out var self) && self.TryGetProperty("DNSName", out var dns)
                && dns.GetString()?.TrimEnd('.') is { Length: > 0 } host)
                return (host, null);
            return (null, "Tailscale has no name for this PC. Turn on MagicDNS in the Tailscale admin, then Save settings again.");
        }
        catch (JsonException) { return (null, null); }
    }

    /// <summary>Where https://&lt;pc&gt;/ is forwarded now (e.g. http://127.0.0.1:8765), or null.</summary>
    public static string? RootHandler(string serveStatusJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(serveStatusJson);
            if (!doc.RootElement.TryGetProperty("Web", out var web) || web.ValueKind != JsonValueKind.Object) return null;
            foreach (var site in web.EnumerateObject())
            {
                if (!site.Name.EndsWith(":443", StringComparison.Ordinal)) continue;
                if (site.Value.TryGetProperty("Handlers", out var handlers) && handlers.ValueKind == JsonValueKind.Object
                    && handlers.TryGetProperty("/", out var h))
                {
                    if (h.TryGetProperty("Proxy", out var proxy)) return Normalize(proxy.GetString());
                    if (h.TryGetProperty("Path", out var path)) return "files " + path.GetString();
                    if (h.TryGetProperty("Text", out _)) return "a text page";
                }
            }
            return null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The root handler when it's something other than <paramref name="ours"/>, else null.</summary>
    public static string? OtherRootHandler(string serveStatusJson, string ours) =>
        RootHandler(serveStatusJson) is { } h && h != ours ? h : null;

    private static string? Normalize(string? proxy)
    {
        if (string.IsNullOrWhiteSpace(proxy)) return null;
        var p = proxy.Trim().TrimEnd('/');
        p = p.Replace("://localhost:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase);
        return p.Contains("://", StringComparison.Ordinal) ? p : "http://127.0.0.1:" + p.Split(':')[^1];
    }

    /// <summary>The login.tailscale.com link Tailscale prints when HTTPS has to be allowed first.</summary>
    public static string? FindLink(string output)
    {
        var i = output.IndexOf("https://login.tailscale.com/", StringComparison.Ordinal);
        if (i < 0) return null;
        var end = i;
        while (end < output.Length && !char.IsWhiteSpace(output[end])) end++;
        return output[i..end];
    }

    private static string OneLine(string s)
    {
        var line = string.Join(" ", s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    // ---------- the tailscale command ----------

    /// <summary>tailscale.exe from Program Files, or "tailscale" on the PATH.</summary>
    public static string Exe()
    {
        foreach (var dir in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramW6432") })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            var p = Path.Combine(dir, "Tailscale", "tailscale.exe");
            if (File.Exists(p)) return p;
        }
        return "tailscale";
    }

    /// <summary>Runs tailscale with <paramref name="args"/>. Exit code -1 = not installed.</summary>
    public static async Task<CliResult> RunCliAsync(string[] args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Exe())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // nothing to answer a prompt with: it can't wait on the owner
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return new CliResult(-1, ex.Message, false); }
        using (p)
        {
            p.StandardInput.Close();
            var output = new StringBuilder();
            var outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            bool timedOut = false;
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            try
            {
                output.Append(await outTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false));
                output.Append('\n').Append(await errTask.WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false));
            }
            catch (TimeoutException) { }
            return new CliResult(timedOut ? -2 : p.ExitCode, output.ToString().Trim(), timedOut);
        }
    }
}
