using System.Net.Sockets;
using GlintBox.RelayServer;

var options = new RelayServerOptions
{
    ListenIp = Environment.GetEnvironmentVariable("GLINTBOX_RELAY_LISTEN_IP") ?? "::",
    TcpPort = ParseIntEnv("GLINTBOX_RELAY_PORT", 19790),
    UdpPort = ParseIntEnv("GLINTBOX_RELAY_UDP_PORT", 19790),
    AccessToken = Environment.GetEnvironmentVariable("GLINTBOX_RELAY_TOKEN") ?? string.Empty,
    MaxActiveTunnels = ParseIntEnv("GLINTBOX_RELAY_MAX_TUNNELS", 64),
    TlsCertPemPath = Environment.GetEnvironmentVariable("GLINTBOX_RELAY_TLS_CERT"),
    TlsKeyPemPath = Environment.GetEnvironmentVariable("GLINTBOX_RELAY_TLS_KEY")
};

var explicitUdpSet = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GLINTBOX_RELAY_UDP_PORT"));

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--listen" when i + 1 < args.Length:
            options.ListenIp = args[++i];
            break;
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
            i++;
            options.TcpPort = p;
            if (!explicitUdpSet) options.UdpPort = p;
            break;
        case "--udp-port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var up):
            i++;
            options.UdpPort = up;
            explicitUdpSet = true;
            break;
        case "--token" when i + 1 < args.Length:
            options.AccessToken = args[++i];
            break;
        case "--max-tunnels" when i + 1 < args.Length && int.TryParse(args[i + 1], out var mt):
            i++;
            options.MaxActiveTunnels = Math.Clamp(mt, 1, 1024);
            break;
        case "--tls-cert" when i + 1 < args.Length:
            options.TlsCertPemPath = args[++i];
            break;
        case "--tls-key" when i + 1 < args.Length:
            options.TlsKeyPemPath = args[++i];
            break;
        case "--help":
        case "-h":
            PrintUsage();
            return 0;
    }
}

if (options.UdpPort <= 0)
{
    options.EnableUdpReflector = false;
}

if (string.IsNullOrWhiteSpace(options.AccessToken))
{
    Console.Error.WriteLine("Error: relay access token is required (--token <secret> or GLINTBOX_RELAY_TOKEN).");
    PrintUsage();
    return 2;
}

await using var engine = new RelayServerEngine(options);
try
{
    engine.Start();
}
catch (SocketException ex)
{
    Console.Error.WriteLine($"Error starting relay listener: {ex.Message}");
    return 1;
}

using var stopSignal = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopSignal.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { stopSignal.Cancel(); } catch { }
};

try
{
    await Task.Delay(Timeout.Infinite, stopSignal.Token);
}
catch (OperationCanceledException)
{
}

return 0;

static int ParseIntEnv(string name, int fallback)
{
    var val = Environment.GetEnvironmentVariable(name);
    return int.TryParse(val, out var parsed) ? parsed : fallback;
}

static void PrintUsage()
{
    Console.WriteLine("GlintBox Remote Desktop Signaling & E2E Relay Server");
    Console.WriteLine("Usage:");
    Console.WriteLine("  glintbox-relay --token <shared-secret> [--port 19790] [--udp-port 19790] [--listen ::] [--max-tunnels 64]");
    Console.WriteLine("Environment variables:");
    Console.WriteLine("  GLINTBOX_RELAY_TOKEN        Shared access secret (required)");
    Console.WriteLine("  GLINTBOX_RELAY_PORT         TCP signaling & relay port (default 19790)");
    Console.WriteLine("  GLINTBOX_RELAY_UDP_PORT     UDP reflector port (default matches TCP port; 0 disables)");
    Console.WriteLine("  GLINTBOX_RELAY_LISTEN_IP    Bind address (default :: dual-stack)");
    Console.WriteLine("  GLINTBOX_RELAY_MAX_TUNNELS  Concurrent active relay tunnels (default 64)");
}
