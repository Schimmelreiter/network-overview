using System.Net;
using NetworkOverview.Core.Devices;
using NetworkOverview.Core.Discovery;
using NetworkOverview.Core.Layout;
using NetworkOverview.Core.Lltd;
using NetworkOverview.Core.Localization;
using NetworkOverview.Core.Model;
using NetworkOverview.Core.Platform;

namespace NetworkOverview.Core;

public sealed class ScanResult
{
    public NetworkModel Model { get; init; } = new();
    public LayoutResult Layout { get; init; } = new();
    public List<string> Log { get; init; } = new();
    public string Status { get; init; } = "";
    public List<string> Warnings { get; init; } = new();
    public AdapterInfo Adapter { get; init; } = new();
    /// <summary>The scan was cancelled, ran into the time limit or LLTD failed.</summary>
    public bool Incomplete { get; init; }
}

/// <summary>Runs a complete scan on a background thread. Progress texts are already localized.</summary>
public sealed class ScanController
{
    readonly List<string> log = new();
    MapperJob? job;
    volatile bool cancel;
    readonly CancellationTokenSource cts = new();
    readonly KnownDevices known = KnownDevices.Load();

    /// <summary>Store the device types found (devices.json). Switched off for test runs.</summary>
    public bool RememberDevices { get; init; } = true;

    public void Cancel()
    {
        cancel = true;
        cts.Cancel();
        if (job != null) job.Cancel = true;
    }

    static bool Reachable(string target)
    {
        var host = target.Contains('@') ? target[(target.LastIndexOf('@') + 1)..] : target;
        try
        {
            using var p = new System.Net.NetworkInformation.Ping();
            for (int i = 0; i < 2; i++)
                if (p.Send(host, 1000).Status == System.Net.NetworkInformation.IPStatus.Success) return true;
        }
        catch (Exception) { }
        return false;
    }

    static string Broadcast(string ip, int prefix)
    {
        var b = IPAddress.Parse(ip).GetAddressBytes();
        uint v = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        uint bc = v | ~mask;
        return $"{bc >> 24}.{(bc >> 16) & 255}.{(bc >> 8) & 255}.{bc & 255}";
    }

    void Log(string s) { lock (log) log.Add(DateTime.Now.ToString("HH:mm:ss") + " " + s); }

    /// <summary>Log lines of one discovery step. The steps run side by side; the lines of a step stay together.</summary>
    sealed class StepLog
    {
        readonly List<string> lines = new();
        public void Add(string s) { lock (lines) lines.Add(DateTime.Now.ToString("HH:mm:ss") + " " + s); }
        public void FlushTo(List<string> log)
        {
            lock (lines) lock (log) { log.AddRange(lines); lines.Clear(); }
        }
    }

    // the steps block while they wait for answers: own threads instead of pool threads
    static Task<T> Start<T>(Func<T> step) => Task.Factory.StartNew(step, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    /// <summary>Queries one OpenWrt device; null if it is switched off (no answer to ping).</summary>
    static OpenWrtInfo? QueryOpenWrt(string target, StepLog l)
    {
        // devices that are switched off (e.g. a rarely used AP) are skipped without a warning
        if (!Reachable(target)) { l.Add($"OpenWrt {target}: no answer to ping, skipped"); return null; }
        var o = OpenWrtClient.Query(target);
        l.Add(o.Ok ? $"OpenWrt {target}: {o.Name}, {o.Interfaces.Count} interfaces, {o.Fdb.Count} FDB, {o.Stations.Count} Wi-Fi clients, {o.Leases.Count} leases, {o.DhcpVendor.Count} DHCP vendor classes"
                   : $"OpenWrt {target}: {o.Error}");
        if (o.Ok && o.DhcpServer && !o.LogDhcp)
            l.Add($"OpenWrt {target}: DHCP vendor classes are not logged (uci set dhcp.@dnsmasq[0].logdhcp=1; uci commit dhcp; /etc/init.d/dnsmasq restart)");
        return o;
    }

    /// <summary>IPv4 addresses in the own subnet that the OpenWrt devices know (DHCP leases, ARP tables).
    /// Windows lists only devices it has talked to, so these are contacted before the neighbor table is read.</summary>
    public static List<string> RouterKnownAddresses(IEnumerable<OpenWrtInfo> owrt, AdapterInfo ad)
    {
        var ips = new HashSet<string>();
        foreach (var o in owrt.Where(o => o.Ok))
        {
            foreach (var l in o.Leases.Values) ips.Add(l.IPv4);
            foreach (var ip in o.Arp.Values) ips.Add(ip);
        }
        ips.RemoveWhere(i => i.Length == 0 || i == ad.IPv4 || !MacUtil.SameSubnet(i, ad.IPv4, ad.Prefix));
        return ips.OrderBy(MacUtil.IpKey).ToList();
    }

    public Task<ScanResult> RunAsync(AdapterInfo ad, AppConfig cfg, bool npcapAvailable, IProgress<(string Text, int Done, int Total)> progress)
        => Task.Run(() => Run(ad, cfg, npcapAvailable, progress));

    ScanResult Run(AdapterInfo initial, AppConfig cfg, bool npcap, IProgress<(string Text, int Done, int Total)> progress)
    {
        void P(string text) => progress.Report((text, 0, 0));
        var warnings = new List<string>();

        // addresses can change at any time (DHCP): read the adapter again, wait briefly for a valid IPv4 address
        var ad = Refresh(initial);
        for (int i = 0; i < 10 && ad.IPv4.Length == 0 && !cancel; i++)
        {
            P(L.T("StatusWaitIp", ad.Name));
            Thread.Sleep(1000);
            ad = Refresh(initial);
        }
        Log($"Adapter {ad.Name} {ad.Mac} {(ad.IPv4.Length > 0 ? ad.IPv4 : "no IPv4")}/{ad.Prefix} GW {ad.Gateway} wireless={ad.Wireless} npcap={npcap}");
        if (ad.IPv4.Length == 0) warnings.Add(L.T("WarnNoIPv4", ad.Name));

        if (cfg.PingSweep && ad.IPv4.Length > 0)
        {
            P(L.T("StatusPing"));
            WindowsNet.PingAll(WindowsNet.SubnetHosts(ad.IPv4, ad.Prefix).Where(i => i != ad.IPv4), 6000);
        }

        // The discovery steps do not depend on each other (own sockets and ports) and mostly wait for answers,
        // so they run side by side. Each step collects its log lines, which are written in a fixed order.
        bool net = ad.IPv4.Length > 0 && !cancel;
        if (net) P(L.T("StatusDiscovery"));
        string bcast = net ? Broadcast(ad.IPv4, ad.Prefix) : "";
        var owrtSteps = (net ? cfg.Targets() : Enumerable.Empty<string>()).Distinct().Select(t =>
        {
            var l = new StepLog();
            return (Log: l, Task: Start(() => QueryOpenWrt(t, l)));
        }).ToList();
        var nsdpLog = new StepLog();
        var nsdpTask = net && cfg.Nsdp ? Start(() =>
        {
            var found = new List<NsdpDevice>();
            try { found = Nsdp.Discover(ad.IPv4, ad.Mac, 1500, nsdpLog.Add); } catch (Exception ex) { nsdpLog.Add("NSDP: " + ex.Message); }
            if (found.Count == 0) nsdpLog.Add("NSDP: no answer");
            foreach (var d in found) nsdpLog.Add($"NSDP: {d.Model} '{d.Name}' {d.Mac} {d.IPv4} ports: {string.Join(" ", d.Ports)}");
            return found;
        }) : null;
        var easyLog = new StepLog();
        var easyTask = net && cfg.EasySmart ? Start(() =>
        {
            var found = new List<NsdpDevice>();
            try { found = EasySmart.Discover(ad.IPv4, ad.Mac, bcast, 1500, easyLog.Add); } catch (Exception ex) { easyLog.Add("Easy Smart: " + ex.Message); }
            if (found.Count == 0) easyLog.Add("Easy Smart: no answer");
            foreach (var d in found) easyLog.Add($"Easy Smart: {d.Model} '{d.Name}' {d.Mac} {d.IPv4} firmware {d.Firmware}, {d.PortCount} ports");
            return found;
        }) : null;
        var mdnsLog = new StepLog();
        List<DnsRecord> CollectMdns(StepLog l)
        {
            try { return Mdns.Collect(IPAddress.Parse(ad.IPv4), 3000, l.Add, cts.Token); }
            catch (Exception ex) { l.Add("mDNS: " + ex.Message); return new List<DnsRecord>(); }
        }
        static string MdnsLine(MdnsHost h) =>
            $"mDNS: {h.IPv4} {h.HostName} ({string.Join(", ", h.HostStems())}) [{string.Join(", ", h.Services.Select(s => s.Type.Replace(".local", "")).Distinct())}] {h.Model()}";
        var mdnsTask = net && cfg.Mdns ? Start(() => CollectMdns(mdnsLog)) : null;
        var ssdpLog = new StepLog();
        var ssdpTask = net && cfg.Ssdp ? Start(() =>
        {
            var found = new List<SsdpDevice>();
            try { found = Ssdp.Discover(IPAddress.Parse(ad.IPv4), 2500, ssdpLog.Add, cts.Token); } catch (Exception ex) { ssdpLog.Add("SSDP: " + ex.Message); }
            foreach (var x in found.Where(x => x.FriendlyName.Length > 0 || x.Model.Length > 0))
                ssdpLog.Add($"SSDP: {x.IPv4} '{x.FriendlyName}' {x.Manufacturer} {x.Model}");
            return found;
        }) : null;

        // OpenWrt first: leases and ARP tables tell which addresses to contact before the neighbor table is read
        var owrt = new List<OpenWrtInfo>();
        foreach (var step in owrtSteps)
        {
            if (step.Task.Result is { } o) owrt.Add(o);
            step.Log.FlushTo(log);
        }
        Task? contact = null;
        var routerIps = RouterKnownAddresses(owrt, ad);
        if (routerIps.Count > 0 && !cancel)
        {
            Log($"Contacting {routerIps.Count} addresses known to the router");
            contact = Task.Run(() => { try { WindowsNet.PingAll(routerIps, 1500); } catch (Exception ex) { Log("Ping: " + ex.Message); } });
        }

        var nsdp = nsdpTask?.Result ?? new List<NsdpDevice>();
        nsdpLog.FlushTo(log);
        foreach (var d in easyTask?.Result ?? new List<NsdpDevice>())
            if (!nsdp.Any(x => MacUtil.Normalize(x.Mac) == MacUtil.Normalize(d.Mac))) nsdp.Add(d);
        easyLog.FlushTo(log);
        var mdnsRecords = mdnsTask?.Result ?? new List<DnsRecord>();
        var mdns = Mdns.Assemble(mdnsRecords);
        mdnsLog.FlushTo(log);
        foreach (var h in mdns) Log(MdnsLine(h));
        var ssdp = ssdpTask?.Result ?? new List<SsdpDevice>();
        ssdpLog.FlushTo(log);

        P(L.T("StatusArp"));
        contact?.Wait();
        var neighbors = WindowsNet.GetNeighbors(ad.Index);
        var wlan = ad.Wireless ? WindowsNet.GetWlanInfo(ad.Name) : null;

        // the neighbor table also holds devices that were switched off meanwhile
        var stations = new HashSet<string>(owrt.Where(o => o.Ok).SelectMany(o => o.Stations.Keys));
        var silentTask = Start(() =>
        {
            try { return WindowsNet.FindSilent(neighbors.Where(n => !stations.Contains(n.Mac)), ad.Index); }
            catch (Exception ex) { Log("ARP: " + ex.Message); return new HashSet<string>(); }
        });
        var routerTask = cfg.Ssdp && net ? Start(() =>
        {
            var fritz = neighbors.Where(n => Ssdp.IsFritzVendor(Devices.VendorDb.Lookup(n.Mac)) && MacUtil.SameSubnet(n.IPv4, ad.IPv4, ad.Prefix)).Select(n => n.IPv4);
            try { Ssdp.CompleteRouters(ssdp, fritz.ToList(), Log, cts.Token); }
            catch (Exception ex) { Log("UPnP: " + ex.Message); }
            return true;
        }) : null;

        // Wi-Fi clients (cannot send foreign source addresses) and devices to place additionally
        var wireless = new HashSet<string>(owrt.Where(o => o.Ok).SelectMany(o => o.Stations.Keys));
        var extra = new HashSet<string>();
        var pingIps = new HashSet<string>();
        foreach (var nb in neighbors)
        {
            // infrastructure is always placed: gateway and Netgear devices (possible switches without NSDP)
            bool infra = nb.IPv4 == ad.Gateway || Devices.VendorDb.Lookup(nb.Mac).StartsWith("Netgear", StringComparison.OrdinalIgnoreCase);
            if (infra || cfg.PlaceOthers) { extra.Add(nb.Mac); pingIps.Add(nb.IPv4); }
        }
        foreach (var o in owrt.Where(o => o.Ok))
        {
            extra.Add(o.MainMac);
            if (IPAddress.TryParse(o.Host, out _)) pingIps.Add(o.Host);
        }
        foreach (var d in nsdp)
        {
            extra.Add(MacUtil.Normalize(d.Mac));
            if (d.IPv4.Length > 0 && d.IPv4 != "0.0.0.0") pingIps.Add(d.IPv4);
        }
        extra.ExceptWith(wireless);
        extra.Remove(ad.Mac);
        extra.Remove("");

        // A switch that does not know an address floods the test frames for it, which looks like a device on the
        // topmost switch: devices that do not answer must not be measured.
        routerTask?.Wait();
        var silent = silentTask.Result;
        // switches that answered their own protocol are on, whatever their IP address
        silent.ExceptWith(nsdp.Select(x => MacUtil.Normalize(x.Mac)));
        silent.ExceptWith(owrt.Where(o => o.Ok).Select(o => o.MainMac));
        if (silent.Count > 0)
        {
            Log("No answer to ARP: " + string.Join(", ", neighbors.Where(n => silent.Contains(n.Mac)).Select(n => n.IPv4 + " " + n.Mac)));
            extra.ExceptWith(silent);
            pingIps.ExceptWith(neighbors.Where(n => silent.Contains(n.Mac)).Select(n => n.IPv4));
        }

        // fingerprinting runs in parallel with the LLTD rounds
        var fingerprints = new Dictionary<string, FingerprintInfo>();
        // Devices on Wi-Fi miss the multicast questions now and then: they are asked a second time, a while
        // after the first pass and while the scan is busy with other things anyway.
        var mdnsLog2 = new StepLog();
        bool busy = cfg.Fingerprint || npcap && cfg.Topology;
        Task<List<DnsRecord>>? mdnsTask2 = mdnsTask != null && busy && !cancel ? Start(() =>
        {
            if (cts.Token.WaitHandle.WaitOne(6000)) return new List<DnsRecord>();
            return CollectMdns(mdnsLog2);
        }) : null;
        Task? fpTask = null;
        if (cfg.Fingerprint && ad.IPv4.Length > 0 && !cancel)
        {
            var fpIps = new HashSet<string>(neighbors.Select(n => n.IPv4));
            foreach (var o in owrt.Where(o => o.Ok)) foreach (var l in o.Leases.Values) if (l.IPv4.Length > 0) fpIps.Add(l.IPv4);
            fpIps.UnionWith(mdns.Select(h => h.IPv4));
            fpIps.UnionWith(ssdp.Select(x => x.IPv4));
            fpIps.RemoveWhere(i => i.Length == 0 || !MacUtil.SameSubnet(i, ad.IPv4, ad.Prefix));
            // Magic Home lamps (Zengge MAC) are asked directly as well
            var ipOfMac = new Dictionary<string, string>();
            foreach (var nb in neighbors) ipOfMac.TryAdd(nb.Mac, nb.IPv4);
            foreach (var o in owrt.Where(o => o.Ok)) foreach (var (mac, l) in o.Leases) if (l.IPv4.Length > 0) ipOfMac.TryAdd(mac, l.IPv4);
            var zenggeIps = ipOfMac.Where(kv => Devices.VendorDb.Lookup(kv.Key).StartsWith("JM Zengge", StringComparison.OrdinalIgnoreCase))
                                   .Select(kv => kv.Value).Where(fpIps.Contains).ToList();
            fpTask = Task.Run(() =>
            {
                try { fingerprints = Fingerprint.Run(IPAddress.Parse(ad.IPv4), bcast, fpIps, 500, Log, cts.Token, zenggeIps); }
                catch (Exception ex) { Log("Fingerprint: " + ex.Message); }
            });
            if (!npcap) { P(L.T("StatusFingerprint")); fpTask.Wait(); }
        }

        var lltdHosts = new List<LltdHost>();
        var tree = new List<TNode>();
        string status = "";
        bool lltdIncomplete = false;
        if (npcap && !cancel)
        {
            // talk to every device once so that all switches know its address
            WindowsNet.PingAll(pingIps, 1500);
            job = new MapperJob
            {
                Device = ad.NpcapDevice, MyMac = ad.Mac, MyWired = !ad.Wireless, DoTopology = cfg.Topology,
                MaxSeconds = Math.Max(1, cfg.MaxMinutes) * 60,
            };
            job.ExtraMacs.AddRange(extra);
            job.WirelessMacs.AddRange(wireless);
            job.SwitchMacs.AddRange(nsdp.Select(x => MacUtil.Normalize(x.Mac)));
            job.SwitchMacs.AddRange(extra.Where(x => Devices.VendorDb.Lookup(x).StartsWith("Netgear", StringComparison.OrdinalIgnoreCase)));
            // A switch answers a ping or a discovery request by unicast: that renews its management address in the
            // switches between it and this computer, which its flood test relies on.
            var refreshed = new System.Diagnostics.Stopwatch();
            job.RefreshSwitch = mac =>
            {
                string ip = neighbors.FirstOrDefault(n => MacUtil.Normalize(n.Mac) == MacUtil.Normalize(mac))?.IPv4 ?? "";
                if (ip.Length > 0) WindowsNet.PingAll(new[] { ip }, 300);
                if (refreshed.IsRunning && refreshed.Elapsed.TotalSeconds < 20) return;
                refreshed.Restart();
                if (cfg.Nsdp) try { Nsdp.Discover(ad.IPv4, ad.Mac, 400); } catch (Exception) { }
                if (cfg.EasySmart) try { EasySmart.Discover(ad.IPv4, ad.Mac, bcast, 400); } catch (Exception) { }
            };
            Log($"LLTD: {job.ExtraMacs.Count} extra devices, {job.WirelessMacs.Count} known Wi-Fi clients");
            if (cancel) job.Cancel = true;
            job.Start();
            while (!job.Done)
            {
                Thread.Sleep(300);
                if (job.RoundsTotal > 0) progress.Report((L.T("StatusRound", job.RoundsDone, job.RoundsTotal), job.RoundsDone, job.RoundsTotal));
                else P(L.T("StatusDiscover"));
            }
            lock (job.Log) foreach (var l in job.Log) Log("LLTD " + l);
            lltdHosts = job.Hosts;
            tree = job.Tree;
            if (job.Error.Length > 0)
            {
                status = L.T("LltdError", job.Error);
                if (job.Error.Contains("denied", StringComparison.OrdinalIgnoreCase) || job.Error.Contains("verweigert", StringComparison.OrdinalIgnoreCase))
                    status += " " + L.T("RunAsAdmin");
            }
            else if (job.Partial) status = L.T("Partial");
            if (job.NonObservers.Count > 0)
            {
                var names = job.NonObservers.Select(mac => lltdHosts.FirstOrDefault(h => h.Mac == mac) is { Name.Length: > 0 } h ? h.Name : mac);
                warnings.Add(L.T("WarnNonObservers", string.Join(", ", names)));
            }
            if (job.Partial) warnings.Add(L.T("Partial"));
            lltdIncomplete = job.Partial || job.Error.Length > 0;
        }
        else if (!npcap) { status = L.T("NpcapMissingShort"); warnings.Add(L.T("NpcapMissingShort")); }

        if (fpTask != null && !fpTask.IsCompleted)
        {
            P(L.T("StatusFingerprint"));
            if (cancel) cts.Cancel();
            fpTask.Wait();
        }
        foreach (var f in fingerprints.Values.OrderBy(f => MacUtil.IpKey(f.IPv4)))
        {
            var info = new List<string>();
            if (f.Open.Count > 0) info.Add("ports " + string.Join(",", f.Open.Keys));
            if (f.Model().Length > 0) info.Add("model " + f.Model());
            if (f.Servers.Count > 0) info.Add("server " + string.Join(" / ", f.Servers));
            if (f.Realms.Count > 0) info.Add("realm " + string.Join(" / ", f.Realms));
            if (f.Certs.Count > 0) info.Add("cert " + string.Join(" / ", f.Certs));
            if (f.Onvif) info.Add("ONVIF");
            if (f.TuyaVersion.Length > 0) info.Add("Tuya " + f.TuyaVersion);
            if (f.SpotifyModel.Length > 0) info.Add("Spotify Connect " + f.SpotifyBrand + " " + f.SpotifyModel);
            if (f.Streams.Count > 0) info.Add("streams " + string.Join(" ", f.Streams));
            if (info.Count > 0) Log($"Fingerprint {f.IPv4}: {string.Join("; ", info)}");
        }

        if (mdnsTask2 != null)
        {
            if (cancel) cts.Cancel();
            var more = mdnsTask2.Result;
            mdnsLog2.FlushTo(log);
            if (more.Count > 0)
            {
                var before = mdns.ToDictionary(h => h.IPv4, MdnsLine);
                mdnsRecords.AddRange(more);
                mdns = Mdns.Assemble(mdnsRecords);
                foreach (var h in mdns)
                    if (!before.TryGetValue(h.IPv4, out var old) || old != MdnsLine(h)) Log(MdnsLine(h) + " (second pass)");
            }
        }

        P(L.T("StatusEvaluate"));
        var ips = neighbors.Select(n => n.IPv4).Concat(lltdHosts.Select(h => h.IPv4)).Where(i => i.Length > 0);
        var reverse = WindowsNet.ReverseLookup(ips, 3000);
        var data = new ScanData
        {
            Adapter = ad, Neighbors = neighbors, OpenWrt = owrt, Nsdp = nsdp, Mdns = mdns, Ssdp = ssdp, Wlan = wlan,
            LltdHosts = lltdHosts, Tree = tree, ReverseNames = reverse,
            Fingerprints = fingerprints, Known = known, UseNames = cfg.UseNames,
            Silent = silent, PositionsReliable = tree.Count > 1 && !lltdIncomplete && !cancel,
        };
        var model = ModelBuilder.Build(data);
        if (RememberDevices) known.Save();
        var layout = TreeLayout.Run(model);

        int cntL = model.All.Count(n => n.Lltd);
        int cntS = model.All.Count(n => n.Kind == NodeKind.Switch);
        int cntO = model.All.Count(n => n.Parent == null && !n.Offline && n.Kind is NodeKind.Device or NodeKind.ManagedSwitch && !n.IsSelf);
        var summary = L.T("Summary", cntL, cntS, cntO);
        int cntOff = model.All.Count(n => n.Offline);
        if (cntOff > 0) summary += " " + L.T("SummaryOffline", cntOff);
        var bad = owrt.Where(o => !o.Ok).ToList();
        if (bad.Count > 0)
        {
            summary += " " + L.T("OpenWrtUnreachable", bad.Count);
            warnings.Add(L.T("WarnOpenWrt", string.Join(", ", bad.Select(o => o.Target))));
        }
        status = (status.Length > 0 ? status + " – " : "") + summary;
        Log(status);
        List<string> logCopy;
        lock (log) logCopy = new List<string>(log);
        return new ScanResult
        {
            Model = model, Layout = layout, Log = logCopy, Status = status, Warnings = warnings, Adapter = ad,
            Incomplete = cancel || lltdIncomplete,
        };
    }

    static AdapterInfo Refresh(AdapterInfo ad)
    {
        try
        {
            var all = WindowsNet.GetAdapters();
            return all.FirstOrDefault(a => a.Id == ad.Id) ?? all.FirstOrDefault(a => a.Mac == ad.Mac) ?? ad;
        }
        catch (Exception) { return ad; }
    }
}
