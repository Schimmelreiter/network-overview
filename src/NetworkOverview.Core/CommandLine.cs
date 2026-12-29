using System.Diagnostics;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkOverview.Core.Lltd;
using NetworkOverview.Core.Localization;
using NetworkOverview.Core.Model;
using NetworkOverview.Core.Platform;

namespace NetworkOverview.Core;

/// <summary>
/// Scan without the user interface, for scripts and tests:
/// <c>NetworkOverview.exe --scan result.json [--adapter name] [--no-topology] [--no-fingerprint] [--max-minutes n] [--no-remember]</c>.
/// Uses the saved settings and writes the map (nodes with their parent), status, warnings and the scan log as JSON.
/// </summary>
public static class CommandLine
{
    public const string ScanOption = "--scan";

    sealed class NoProgress : IProgress<(string Text, int Done, int Total)>
    {
        public void Report((string Text, int Done, int Total) value) { }
    }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Runs the scan; returns the process exit code (0 = result written, 1 = error, 2 = wrong arguments).</summary>
    public static int Scan(string[] args)
    {
        if (args.Length < 2 || args[0] != ScanOption) return 2;
        string output = args[1];
        try
        {
            var cfg = AppConfig.Load();
            string adapterName = cfg.Adapter;
            bool remember = true;
            for (int i = 2; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--adapter" when i + 1 < args.Length: adapterName = args[++i]; break;
                    case "--max-minutes" when i + 1 < args.Length && int.TryParse(args[i + 1], out int m): cfg.MaxMinutes = m; i++; break;
                    case "--no-topology": cfg.Topology = false; break;
                    case "--no-fingerprint": cfg.Fingerprint = false; break;
                    case "--no-remember": remember = false; break;
                    default: return Fail(output, "unknown option: " + args[i], 2);
                }
            }
            L.SetLanguage("en");
            var adapters = WindowsNet.GetAdapters();
            var ad = adapters.FirstOrDefault(a => string.Equals(a.Name, adapterName, StringComparison.OrdinalIgnoreCase)) ?? adapters.FirstOrDefault();
            if (ad == null) return Fail(output, "no active network adapter", 1);

            bool npcap = PcapIO.IsAvailable();
            var sw = Stopwatch.StartNew();
            var result = new ScanController { RememberDevices = remember }.RunAsync(ad, cfg, npcap, new NoProgress()).GetAwaiter().GetResult();
            File.WriteAllText(output, ToJson(result, sw.Elapsed.TotalSeconds, npcap));
            return 0;
        }
        catch (Exception ex) { return Fail(output, ex.ToString(), 1); }
    }

    static int Fail(string output, string message, int code)
    {
        try { File.WriteAllText(output, JsonSerializer.Serialize(new { Error = message }, Json)); } catch (Exception) { }
        return code;
    }

    public static string ToJson(ScanResult r, double seconds, bool npcap)
    {
        var version = (Assembly.GetEntryAssembly() ?? typeof(CommandLine).Assembly)
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var nodes = MapCache.NodeSnapshot(r.Model, Json);
        // pictures would only blow up the export
        foreach (var n in nodes) n.Remove(nameof(Node.Icon));
        return JsonSerializer.Serialize(new
        {
            Version = version,
            Time = DateTime.Now,
            Seconds = Math.Round(seconds, 1),
            Adapter = new { r.Adapter.Name, r.Adapter.IPv4, r.Adapter.Prefix, r.Adapter.Gateway, r.Adapter.Mac, r.Adapter.Wireless },
            Npcap = npcap,
            r.Status,
            r.Incomplete,
            r.Warnings,
            Nodes = nodes,
            r.Log,
        }, Json);
    }
}
