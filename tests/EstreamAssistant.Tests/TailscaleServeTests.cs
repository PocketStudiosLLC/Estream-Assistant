using EstreamAssistant.Core.Sharing;
using Xunit;

namespace EstreamAssistant.Tests;

/// <summary>Muse's receipt check behind Tailscale HTTPS (tailscale serve): Muse won't send its key to a raw http IP.</summary>
public class TailscaleServeTests
{
    private const string Status = """
        {"BackendState":"Running","Self":{"DNSName":"estreamserver.tail1234.ts.net.","TailscaleIPs":["100.112.57.32"]}}
        """;
    private const string Ours = """
        {"TCP":{"443":{"HTTPS":true}},"Web":{"estreamserver.tail1234.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:8765"}}}}}
        """;
    private const string Other = """
        {"TCP":{"443":{"HTTPS":true}},"Web":{"estreamserver.tail1234.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:3000"}}}}}
        """;

    /// <summary>A fake tailscale command: answers by the first two arguments and records every call.</summary>
    private sealed class FakeCli
    {
        public readonly List<string> Calls = [];
        public string ServeStatus = "{}";
        public TailscaleServe.CliResult ServeResult = new(0, "Available within your tailnet", false);
        public string StatusJson = Status;
        public bool Missing;

        public Task<TailscaleServe.CliResult> Run(string[] args, TimeSpan _, CancellationToken __)
        {
            var cmd = string.Join(" ", args);
            Calls.Add(cmd);
            if (Missing) return Task.FromResult(new TailscaleServe.CliResult(-1, "not found", false));
            return Task.FromResult(cmd switch
            {
                "status --json" => new TailscaleServe.CliResult(0, StatusJson, false),
                "serve status --json" => new TailscaleServe.CliResult(0, ServeStatus, false),
                "serve --https=443 off" => new TailscaleServe.CliResult(0, "", false),
                _ when cmd.StartsWith("serve --bg", StringComparison.Ordinal) => ServeResult,
                _ => new TailscaleServe.CliResult(1, "unknown", false),
            });
        }
    }

    [Fact]
    public async Task Start_gives_the_ts_net_https_address_and_forwards_to_localhost()
    {
        var cli = new FakeCli();
        var (url, problem) = await new TailscaleServe(cli.Run).StartAsync(8765);
        Assert.Null(problem);
        Assert.Equal("https://estreamserver.tail1234.ts.net", url);
        Assert.Contains("serve --bg --https=443 http://127.0.0.1:8765", cli.Calls);
    }

    [Fact]
    public async Task Start_never_replaces_something_else_on_the_https_address()
    {
        var cli = new FakeCli { ServeStatus = Other };
        var (url, problem) = await new TailscaleServe(cli.Run).StartAsync(8765);
        Assert.Null(url);
        Assert.Contains("http://127.0.0.1:3000", problem);
        Assert.DoesNotContain(cli.Calls, c => c.StartsWith("serve --bg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Start_again_over_its_own_setting_is_fine()
    {
        var cli = new FakeCli { ServeStatus = Ours };
        var (url, _) = await new TailscaleServe(cli.Run).StartAsync(8765);
        Assert.Equal("https://estreamserver.tail1234.ts.net", url);
    }

    [Fact]
    public async Task Https_not_allowed_yet_gives_the_admin_link()
    {
        var cli = new FakeCli
        {
            ServeResult = new(-2, "Serve is not enabled on your tailnet.\nTo enable, visit:\n\n         https://login.tailscale.com/f/serve?node=nABC123\n", true),
        };
        var (url, problem) = await new TailscaleServe(cli.Run).StartAsync(8765);
        Assert.Null(url);
        Assert.Contains("https://login.tailscale.com/f/serve?node=nABC123", problem);
    }

    [Theory]
    [InlineData("""{"BackendState":"Stopped","Self":{"DNSName":"estreamserver.tail1234.ts.net."}}""", "Stopped")]
    [InlineData("""{"BackendState":"Running","Self":{"DNSName":""}}""", "MagicDNS")]
    public async Task Not_connected_or_no_name_says_why(string statusJson, string expected)
    {
        var cli = new FakeCli { StatusJson = statusJson };
        var (url, problem) = await new TailscaleServe(cli.Run).StartAsync(8765);
        Assert.Null(url);
        Assert.Contains(expected, problem);
    }

    [Fact]
    public async Task Not_installed_says_so()
    {
        var (url, problem) = await new TailscaleServe(new FakeCli { Missing = true }.Run).StartAsync(8765);
        Assert.Null(url);
        Assert.Contains("isn't installed", problem);
    }

    [Fact]
    public async Task Stop_only_takes_off_its_own_https_address()
    {
        var ours = new FakeCli { ServeStatus = Ours };
        Assert.Null(await new TailscaleServe(ours.Run).StopAsync(8765));
        Assert.Contains("serve --https=443 off", ours.Calls);

        var other = new FakeCli { ServeStatus = Other };
        Assert.Null(await new TailscaleServe(other.Run).StopAsync(8765));
        Assert.DoesNotContain("serve --https=443 off", other.Calls);
    }

    [Theory]
    [InlineData("""{"Web":{"x.ts.net:443":{"Handlers":{"/":{"Proxy":"http://localhost:8765/"}}}}}""", "http://127.0.0.1:8765")]
    [InlineData("""{"Web":{"x.ts.net:443":{"Handlers":{"/":{"Proxy":"127.0.0.1:8765"}}}}}""", "http://127.0.0.1:8765")]
    [InlineData("""{"Web":{"x.ts.net:8443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:1"}}}}}""", null)]
    [InlineData("{}", null)]
    [InlineData("not json", null)]
    public void Root_handler_is_read_from_serve_status(string json, string? expected) =>
        Assert.Equal(expected, TailscaleServe.RootHandler(json));
}
