using System.Drawing;
using System.Text;
using NetworkOverview.Core;
using NetworkOverview.Core.Devices;
using NetworkOverview.Core.Discovery;
using NetworkOverview.Core.Layout;
using NetworkOverview.Core.Lltd;
using NetworkOverview.Core.Localization;
using NetworkOverview.Core.Model;
using NetworkOverview.Core.Platform;
using NetworkOverview.Tests;

// Minimal dependency-free test runner (NuGet is not required to build or run the tests).
var tests = new List<(string Name, Action Body)>
{
    ("Topology: lossless, wired mapper", () => TopologyTests.Run(0.0, true, 1)),
    ("Topology: 3% loss per hop", () => TopologyTests.Run(0.03, true, 2)),
    ("Topology: wireless mapper uses wired root", () => TopologyTests.Run(0.0, false, 3)),
    ("Topology: responder that cannot observe is not used as observer", TopologyTests.DeafResponder),
    ("Topology: responder behind an internal switch is not used as observer", TopologyTests.EmbeddedSwitchResponder),
    ("Topology: observer that drops probes from other responders is demoted", TopologyTests.PartlyDeafResponder),
    ("Topology: switch that floods frames to its management address", TopologyTests.FloodingManagement),
    ("Topology: silent management address is no flooding switch", TopologyTests.SilentManagement),
    ("Topology: unmanaged switch below a flooding switch", TopologyTests.FloodingWithSwitchBelow),
    ("Topology: inferred rounds, embedded switch (living room)", () => TopologyTests.InferredRounds(0.0, true, 11)),
    ("Topology: inferred rounds, deaf responder (living room)", () => TopologyTests.InferredRounds(0.0, false, 12)),
    ("Topology: inferred rounds with 3% loss per hop", () => TopologyTests.InferredRounds(0.03, true, 13)),
    ("Topology: Hello of a late responder during the session check", TopologyTests.LateHello),
    ("Stress: inferred rounds with 3% loss, seeds 21-26", () => { foreach (var sd in new[] { 21, 22, 23, 24, 25, 26 }) { try { TopologyTests.InferredRounds(0.03, sd % 2 == 0, sd); } catch (Exception e) { throw new Exception("seed " + sd + ": " + e.Message); } } }),
    ("Model + layout: merge sources, no crossings", ModelTests.MergeAndLayout),
    ("Model: OpenWrt AP connected via Wi-Fi becomes a repeater", ModelTests.WifiRepeater),
    ("Layout: wireless group below wired switch (issue screenshot)", ModelTests.WirelessBelowWired),
    ("mDNS: build and parse packets", MiscTests.MdnsRoundTrip),
    ("OpenWrt: parse script output", MiscTests.OpenWrtParse),
    ("Device classifier", MiscTests.Classifier),
    ("Device classifier: evidence before names", MiscTests.ClassifierEvidence),
    ("Device classifier: Echo models by comparison, Fire TV via Matter", MiscTests.EchoComparison),
    ("DHCP vendor classes from the OpenWrt log", MiscTests.DhcpVendorClasses),
    ("Known devices and map cache", MiscTests.KnownAndCache),
    ("Offline devices: not measured, last position", ModelTests.OfflineDevices),
    ("Router with its own picture (FRITZ!Box)", MiscTests.RouterPicture),
    ("Fingerprint: local web servers, motionEye streams, Tuya decoding", MiscTests.FingerprintLocal),
    ("Vendor database", MiscTests.Vendors),
    ("SSDP: headers and device description", MiscTests.SsdpParse),
    ("NSDP: response parsing", MiscTests.NsdpParse),
    ("TP-Link Easy Smart: packets and discovery answer", MiscTests.EasySmartPackets),
    ("mDNS model hints", MiscTests.MdnsModels),
    ("Localization complete", MiscTests.Localization),
};

if (args.Length > 0) tests = tests.Where(t => args.Any(a => t.Name.Contains(a, StringComparison.OrdinalIgnoreCase))).ToList();
else tests = tests.Where(t => !t.Name.StartsWith("Stress")).ToList();   // long-running, only on request
int failed = 0;
foreach (var (name, body) in tests)
{
    var sw = System.Diagnostics.Stopwatch.StartNew();
    try { body(); Console.WriteLine($"PASS  {name} ({sw.ElapsedMilliseconds} ms)"); }
    catch (Exception ex) { failed++; Console.WriteLine($"FAIL  {name}: {ex.Message}"); Console.WriteLine(ex.StackTrace); }
}
Console.WriteLine(failed == 0 ? $"All {tests.Count} tests passed." : $"{failed} of {tests.Count} tests failed.");
return failed == 0 ? 0 : 1;

static class Assert
{
    public static void True(bool cond, string msg) { if (!cond) throw new Exception(msg); }
    public static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected '{expected}', got '{actual}'");
    }
}

/// <summary>Network resembling the author's: router, big unmanaged switch, two Netgear switches, OpenWrt AP.</summary>
sealed class TestNet
{
    public SimNet Net = new();
    public Dictionary<string, SimNode> H = new();
    public SimNode R, U, N1, N2, AP;
    public SimNode? W;

    public TestNet(double loss, bool mapperWired, int seed, params string[] deaf) : this(loss, mapperWired, seed, false, deaf) { }

    // livingRoom: u2 sits alone (as the only responder) on an extra switch W below U, with two devices without LLTD
    public TestNet(double loss, bool mapperWired, int seed, bool livingRoom, params string[] deaf)
    {
        Net.Loss = loss;
        Net.Rnd = new Random(seed);
        R = Net.Switch("R", false); U = Net.Switch("U", false); N1 = Net.Switch("N1", false); N2 = Net.Switch("N2", false); AP = Net.Switch("AP", true);
        Net.Link(R, U); Net.Link(R, N1); Net.Link(U, N2); Net.Link(U, AP);
        Add("M", "02:00:00:00:00:01", false, mapperWired ? U : AP, !mapperWired);
        Add("GW", "02:00:00:00:00:10", false, R);
        Add("r1", "02:00:00:00:00:11", true, R);
        Add("u1", "02:00:00:00:00:21", true, U);
        if (livingRoom)
        {
            W = Net.Switch("W", false); Net.Link(U, W);
            Add("u2", "02:00:00:00:00:22", true, W);
            Add("x1", "02:00:00:00:00:71", false, W);
            Add("x2", "02:00:00:00:00:72", false, W);
        }
        else Add("u2", "02:00:00:00:00:22", true, U);
        Add("u3", "02:00:00:00:00:23", false, U);
        Add("n1a", "02:00:00:00:00:31", true, N1);
        Add("n1b", "02:00:00:00:00:32", true, N1);
        Add("N1mgmt", "02:00:00:00:00:3f", false, N1);
        Add("n2a", "02:00:00:00:00:41", true, N2);
        Add("N2mgmt", "02:00:00:00:00:4f", false, N2);
        Add("APcpu", "02:00:00:00:00:5f", false, AP);
        Add("apl1", "02:00:00:00:00:51", true, AP);
        Add("w1", "02:00:00:00:00:61", true, AP, true);
        Add("w2", "02:00:00:00:00:62", false, AP, true);
        foreach (var d in deaf) H[d].Deaf = true;
        // let every device talk once so that the switches know it
        double l = Net.Loss; Net.Loss = 0;
        foreach (var h in H.Values) Net.Send(h, Fr.Build(0, Fr.F_TRAIN, Fr.Bcast, Fr.Mac(h.Mac), Fr.Bcast, Fr.Mac(h.Mac), 0, 0));
        Net.Loss = l;
        H["M"].Inbox.Clear();
    }

    void Add(string name, string mac, bool resp, SimNode sw, bool wl = false) => H[name] = Net.Host(name, mac, resp, sw, wl);

    /// <summary>Names of further management addresses of switches (added with <see cref="AddHost"/>).</summary>
    public List<string> ExtraSwitches = new();

    /// <summary>Adds a device to the finished network. It talks once, so that the switches know it; a silent one
    /// (the management address of a switch) is known to its own switch only.</summary>
    public SimNode AddHost(string name, string mac, bool resp, SimNode sw, bool silent = false)
    {
        Add(name, mac, resp, sw);
        double l = Net.Loss; Net.Loss = 0;
        Net.Send(H[name], Fr.Build(0, Fr.F_TRAIN, Fr.Bcast, Fr.Mac(mac), Fr.Bcast, Fr.Mac(mac), 0, 0));
        Net.Loss = l;
        H["M"].Inbox.Clear();
        if (silent) foreach (var n in Net.Nodes) if (n.IsSwitch && n != sw) n.Fdb.Remove(mac);
        return H[name];
    }
    public string Mac(string name) => H[name].Mac;

    public MapperJob Map(bool wired)
    {
        var job = new MapperJob { MyMac = Mac("M"), MyWired = wired, DiscoverMs = 600, LearnPauseMs = 5, IO = new SimIO(Net, H["M"]) };
        foreach (var x in new[] { "GW", "u3", "N1mgmt", "N2mgmt", "APcpu", "x1", "x2" }) if (H.ContainsKey(x)) job.ExtraMacs.Add(Mac(x));
        job.WirelessMacs.Add(Mac("w1")); job.WirelessMacs.Add(Mac("w2"));
        job.SwitchMacs.Add(Mac("N1mgmt")); job.SwitchMacs.Add(Mac("N2mgmt"));
        foreach (var x in ExtraSwitches) { job.ExtraMacs.Add(Mac(x)); job.SwitchMacs.Add(Mac(x)); }
        job.Run();
        return job;
    }

    public string Describe(List<TNode> tree)
    {
        var byMac = H.Values.ToDictionary(h => h.Mac, h => h.Name);
        var sb = new StringBuilder();
        void Show(string id, string ind)
        {
            foreach (var t in tree.Where(t => t.Parent == id).OrderBy(t => t.IsSwitch ? 0 : 1).ThenBy(t => t.IsSwitch ? string.Join(",", t.Members.Select(m => byMac[m]).OrderBy(x => x, StringComparer.Ordinal)) : byMac[t.Mac], StringComparer.Ordinal))
            {
                if (t.IsSwitch) { sb.Append(ind).Append('{').Append(string.Join(",", t.Members.Select(m => byMac[m]).OrderBy(x => x, StringComparer.Ordinal))).Append("}\n"); Show(t.Id, ind + "  "); }
                else sb.Append(ind).Append(byMac[t.Mac]).Append('\n');
            }
        }
        Show("S0", "");
        return sb.ToString();
    }
}

/// <summary>Delivers the Hello of a responder that was not there during discovery when the mapper sends its
/// n-th Query (the first Queries check the sessions of the responders found).</summary>
sealed class LateHelloIO : IFrameIO
{
    readonly IFrameIO inner;
    readonly int atQuery;
    int queries;
    byte[]? late;
    public LateHelloIO(IFrameIO inner, int atQuery) { this.inner = inner; this.atQuery = atQuery; }
    public void Send(byte[] f)
    {
        if (Fr.IsLltd(f) && f[17] == Fr.F_QUERY && ++queries == atQuery)
        {
            var src = Fr.Mac("02:00:00:00:99:99");
            late = Fr.Build(Fr.TOS_TOPO, Fr.F_HELLO, Fr.Bcast, src, Fr.Bcast, src, 0, 20);
            late[46] = 0x03; late[47] = 4; late[51] = 6;     // medium: Ethernet
        }
        inner.Send(f);
    }
    public byte[] Receive(int timeoutMs)
    {
        if (late != null) { var l = late; late = null; return l; }
        return inner.Receive(timeoutMs);
    }
    public void Close() => inner.Close();
}

static partial class TopologyTests
{
    public static void LateHello()
    {
        foreach (int atQuery in new[] { 1, 2, 3 })
        {
            var net = new SimNet();
            var s1 = net.Switch("S1", false); var s2 = net.Switch("S2", false); net.Link(s1, s2);
            var pc = net.Host("PC", "02:00:00:00:00:01", false, s1, false);
            net.Host("A", "02:00:00:00:00:02", true, s1, false);
            net.Host("B", "02:00:00:00:00:03", true, s2, false);
            net.Host("C", "02:00:00:00:00:04", true, s2, false);
            var job = new MapperJob { MyMac = pc.Mac, MyWired = true, DiscoverMs = 600, LearnPauseMs = 5 };
            job.IO = new LateHelloIO(new SimIO(net, pc), atQuery);
            job.Run();
            Assert.Equal("", job.Error, $"error (Hello at query {atQuery})");
            Assert.Equal(3, job.Rounds.Count, "rounds");
            Assert.True(job.Tree.Any(t => t.IsSwitch && t.Members.Count == 2), "switch with B and C found");
        }
    }

    public static void Run(double loss, bool wired, int seed)
    {
        var t = new TestNet(loss, wired, seed);
        var job = t.Map(wired);
        Assert.True(job.Error.Length == 0, "mapper error: " + job.Error);
        Assert.Equal(8, job.Hosts.Count, "responders found");
        string d = t.Describe(job.Tree);
        string expected = wired
            ? "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,r1}\n  {n1a,n1b}\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\nM\nu1\nu2\nu3\n"
            : "{apl1,n2a,u1,u2,w1}\n  {apl1,w1}\n    APcpu\n    apl1\n    w1\n  {n2a}\n    N2mgmt\n    n2a\n  u1\n  u2\n  u3\n{n1a,n1b}\n  N1mgmt\n  n1a\n  n1b\nGW\nr1\n";
        Assert.Equal(expected, d, "tree");
    }
}

static partial class TopologyTests
{
    public static void DeafResponder()
    {
        var t = new TestNet(0.0, true, 4, "u2");
        var job = t.Map(true);
        Assert.True(job.NonObservers.Contains(t.Mac("u2")), "u2 detected as non-observer");
        Assert.True(job.Rounds.Where(r => r.C == t.Mac("u2")).All(r => r.Inferred), "u2 only used in inferred rounds");
        Assert.True(job.Rounds.All(r => r.Valid || r.Confirmed || r.DIsExtra), "no invalid responder rounds: " +
            string.Join("; ", job.Rounds.Where(r => !r.Valid).Select(r => r.C + "/" + r.D)));
        string expected = "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,r1}\n  {n1a,n1b}\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\nM\nu1\nu2\nu3\n";
        Assert.Equal(expected, t.Describe(job.Tree), "tree with deaf responder");
    }

    // Like the Vu+ Ultimo4K: sees probes of the mapper to a fresh test address, but not the probes
    // of other responders in a real round (the internal switch learned X from the wire before).
    public static void EmbeddedSwitchResponder()
    {
        var t = new TestNet(0.0, true, 4);
        t.H["u2"].EmbeddedSwitch = true;
        var job = t.Map(true);
        Assert.True(job.NonObservers.Contains(t.Mac("u2")), "u2 detected as non-observer");
        Assert.True(job.Rounds.Where(r => r.C == t.Mac("u2")).All(r => r.Inferred), "u2 only used in inferred rounds");
        Assert.True(job.Rounds.Any(r => r.C == t.Mac("u2")), "u2 used as c");
        Assert.True(job.Rounds.All(r => r.Valid || r.Confirmed || r.DIsExtra), "no invalid responder rounds: " +
            string.Join("; ", job.Rounds.Where(r => !r.Valid).Select(r => r.C + "/" + r.D)));
        string expected = "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,r1}\n  {n1a,n1b}\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\nM\nu1\nu2\nu3\n";
        Assert.Equal(expected, t.Describe(job.Tree), "tree with embedded-switch responder");
    }

    const string LivingRoomTree = "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,r1}\n  {n1a,n1b}\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\n{u2}\n  u2\n  x1\n  x2\nM\nu1\nu3\n";

    // The only responder on a switch cannot observe (ultimo4k in the living room): inferred rounds find the switch.
    public static void InferredRounds(double loss, bool embedded, int seed)
    {
        var t = new TestNet(loss, true, seed, true);
        if (embedded) t.H["u2"].EmbeddedSwitch = true; else t.H["u2"].Deaf = true;
        var job = t.Map(true);
        Assert.True(job.Error.Length == 0, "mapper error: " + job.Error);
        Assert.True(job.NonObservers.Contains(t.Mac("u2")), "u2 detected as non-observer");
        var u2 = job.Rounds.Where(r => r.C == t.Mac("u2")).ToList();
        Assert.True(u2.Count > 0 && u2.All(r => r.Inferred), "u2 used as c, only inferred");
        if (loss == 0)
            Assert.True(u2.All(r => r.Valid), "all inferred rounds valid: " + string.Join("; ", u2.Where(r => !r.Valid).Select(r => r.D)));
        // ground truth for the devices behind W: nothing but u2 is on that side, so no prober may count as "at c"
        var wrong = u2.Where(r => r.Valid && (r.D == t.Mac("x1") || r.D == t.Mac("x2")) && r.AtC.Count > 0).ToList();
        Assert.True(wrong.Count == 0, "falsely valid inferred rounds: " + string.Join("; ", wrong.Select(r => r.D + " atC=" + r.AtC.Count)));
        Assert.Equal(LivingRoomTree, t.Describe(job.Tree), "tree with living-room switch");
    }

    // Netgear Plus switches flood frames addressed to their own management MAC (GS116Ev2 in the author's network):
    // without the flood test the management address lands on the parent switch.
    public static void FloodingManagement()
    {
        var t = new TestNet(0.0, true, 6);
        t.N1.FloodMac = t.Mac("N1mgmt");
        t.N2.FloodMac = t.Mac("N2mgmt");
        var job = t.Map(true);
        Assert.True(job.FloodHosts.TryGetValue(t.Mac("N1mgmt"), out var f1) && f1.Count == 2
            && f1.Contains(t.Mac("n1a")) && f1.Contains(t.Mac("n1b")), "N1 flood hosts");
        string expected = "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,r1}\n  {n1a,n1b}\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\nM\nu1\nu2\nu3\n";
        Assert.Equal(expected, t.Describe(job.Tree), "tree with flooding switches");
    }

    // A managed switch that keeps frames to its own address to itself, and that the other switches do not know
    // because it hardly ever sends (GS308E in the author's network, the switch the mapper is attached to): they
    // flood the test probe, which reaches every responder on the sender's side. That is no flooding switch.
    public static void SilentManagement()
    {
        var t = new TestNet(0.0, true, 6);
        t.AddHost("Umgmt", "02:00:00:00:00:2f", false, t.U, silent: true);
        t.ExtraSwitches.Add("Umgmt");
        var job = t.Map(true);
        Assert.True(job.Error.Length == 0, "mapper error: " + job.Error);
        Assert.True(!job.FloodHosts.ContainsKey(t.Mac("Umgmt")), "no flood hosts for a switch that does not flood: "
            + (job.FloodHosts.TryGetValue(t.Mac("Umgmt"), out var f) ? string.Join(",", f) : ""));
        string expected = "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,r1}\n  {n1a,n1b}\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\nM\nUmgmt\nu1\nu2\nu3\n";
        Assert.Equal(expected, t.Describe(job.Tree), "tree with a silent management address");
    }

    // An unmanaged switch below a flooding one does not know the management address either and passes the
    // flooded probe on to its own hosts: the management address still belongs to the flooding switch.
    public static void FloodingWithSwitchBelow()
    {
        var t = new TestNet(0.0, true, 6);
        t.N1.FloodMac = t.Mac("N1mgmt");
        var v = t.Net.Switch("V", false);
        t.Net.Link(t.N1, v);
        t.AddHost("n1c", "02:00:00:00:00:33", true, v);
        t.AddHost("n1d", "02:00:00:00:00:34", true, v);
        var job = t.Map(true);
        Assert.True(job.Error.Length == 0, "mapper error: " + job.Error);
        Assert.True(job.FloodHosts.TryGetValue(t.Mac("N1mgmt"), out var f1) && f1.Count == 4, "N1 flood hosts: "
            + (f1 == null ? "none" : string.Join(",", f1)));
        string expected = "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,n1c,n1d,r1}\n  {n1a,n1b,n1c,n1d}\n    {n1c,n1d}\n      n1c\n      n1d\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\nM\nu1\nu2\nu3\n";
        Assert.Equal(expected, t.Describe(job.Tree), "tree with an unmanaged switch below a flooding one");
    }

    // Passes the self-test but stops recording probes during the rounds: demoted while mapping.
    public static void PartlyDeafResponder()
    {
        var t = new TestNet(0.0, true, 5);
        t.H["u2"].ProbeBudget = 4;
        var job = t.Map(true);
        Assert.True(job.NonObservers.Contains(t.Mac("u2")), "u2 demoted");
        Assert.True(!job.Rounds.Any(r => r.C == t.Mac("u2")), "u2 rounds discarded");
        string expected = "{apl1,w1}\n  APcpu\n  apl1\n  w1\n{n1a,n1b,r1}\n  {n1a,n1b}\n    N1mgmt\n    n1a\n    n1b\n  GW\n  r1\n{n2a}\n  N2mgmt\n  n2a\nM\nu1\nu2\nu3\n";
        Assert.Equal(expected, t.Describe(job.Tree), "tree with partly deaf responder");
    }
}

static class ModelTests
{
    static ScanData SimData(TestNet t, MapperJob job)
    {
        Neighbor Nb(string n, string ip) => new() { Mac = t.Mac(n), IPv4 = ip };
        var ad = new AdapterInfo { Name = "Ethernet", Mac = t.Mac("M"), IPv4 = "192.168.75.60", Gateway = "192.168.75.1", SpeedBps = 1_000_000_000 };
        var router = new OpenWrtInfo { Target = "root@192.168.75.1", Name = "Link", MainMac = t.Mac("GW") };
        router.Interfaces["br-lan"] = t.Mac("GW");
        router.Fdb[t.Mac("r1")] = "lan1";
        foreach (var x in new[] { "n1a", "n1b", "N1mgmt" }) router.Fdb[t.Mac(x)] = "lan2";
        foreach (var x in new[] { "M", "u1", "u2", "u3", "n2a", "N2mgmt", "APcpu", "apl1", "w1", "w2" }) router.Fdb[t.Mac(x)] = "lan3";
        router.Leases[t.Mac("u3")] = new OpenWrtLease { IPv4 = "192.168.75.23", Name = "drucker" };
        router.Leases[t.Mac("w2")] = new OpenWrtLease { IPv4 = "192.168.75.62", Name = "Echo-WZ" };
        var ap = new OpenWrtInfo { Target = "root@192.168.75.6", Name = "AP-Flur", MainMac = t.Mac("APcpu") };
        ap.Interfaces["br-lan"] = t.Mac("APcpu"); ap.Interfaces["phy0-ap0"] = "02:00:00:00:00:5e"; ap.WifiSsid["phy0-ap0"] = "HomeNet";
        ap.Fdb[t.Mac("apl1")] = "lan1";
        foreach (var x in new[] { "M", "u1", "r1", "GW" }) ap.Fdb[t.Mac(x)] = "wan";
        ap.Stations[t.Mac("w1")] = new OpenWrtStation { Interface = "phy0-ap0", Signal = "-51" };
        ap.Stations[t.Mac("w2")] = new OpenWrtStation { Interface = "phy0-ap0", Signal = "-67" };
        var ns1 = new NsdpDevice { Mac = t.Mac("N1mgmt"), Model = "GS108Ev3", Name = "Buero", IPv4 = "192.168.75.3" };
        ns1.Ports.Add("1:1G");
        var ns2 = new NsdpDevice { Mac = t.Mac("N2mgmt"), Model = "GS105E", IPv4 = "192.168.75.4" };
        return new ScanData
        {
            Adapter = ad, ComputerName = "QUATTRO",
            Neighbors = new() { Nb("GW", "192.168.75.1"), Nb("u3", "192.168.75.23"), Nb("N1mgmt", "192.168.75.3"), Nb("N2mgmt", "192.168.75.4"), Nb("APcpu", "192.168.75.6") },
            OpenWrt = new() { router, ap }, Nsdp = new() { ns1, ns2 }, LltdHosts = job.Hosts, Tree = job.Tree,
        };
    }

    /// <summary>Two switches with a responder each; "tv" hangs off the second one and is switched off later.</summary>
    public static void OfflineDevices()
    {
        const string me = "02:00:00:00:00:01", gw = "02:00:00:00:00:10", a = "02:00:00:00:00:0a", b = "02:00:00:00:00:0b", c = "02:00:00:00:00:0c",
                     tv = "78:5d:c8:00:00:01", ghost = "ec:2b:eb:00:00:02", phone = "30:ab:6a:00:00:03";
        var known = new KnownDevices();
        L.SetLanguage("en");
        NetworkModel Scan(bool tvOn, bool tvInTable, string upper, string lower, params string[] silent)
        {
            TNode H(string mac, string parent) => new() { Id = "H:" + mac, Mac = mac, Parent = parent };
            TNode S(string id, string parent, params string[] members) => new() { Id = id, IsSwitch = true, Parent = parent, Members = members.ToList() };
            var tree = new List<TNode> { S(upper, "", a, b, c), S(lower, upper, b, c), H(me, upper), H(a, upper), H(gw, upper), H(b, lower), H(c, lower) };
            if (tvOn) tree.Add(H(tv, lower));
            var d = new ScanData
            {
                Adapter = new AdapterInfo { Name = "Ethernet", Mac = me, IPv4 = "192.168.75.60", Gateway = "192.168.75.1" },
                Tree = tree, Known = known, PositionsReliable = true, Silent = silent.ToHashSet(),
                ReverseNames = { ["192.168.75.20"] = "LG-TV", ["192.168.75.103"] = "Fossil-5e", ["192.168.75.101"] = "Note20" },
            };
            foreach (var (mac, ip) in new[] { (gw, "192.168.75.1"), (a, "192.168.75.10"), (b, "192.168.75.11"), (c, "192.168.75.103") })
                d.Neighbors.Add(new Neighbor { Mac = mac, IPv4 = ip });
            // a second address outside the own network does not replace the own one, whatever the order
            d.Neighbors.Add(new Neighbor { Mac = b, IPv4 = "203.0.113.69" });
            if (tvInTable) d.Neighbors.Add(new Neighbor { Mac = tv, IPv4 = "192.168.75.20" });
            if (silent.Contains(ghost)) d.Neighbors.Add(new Neighbor { Mac = ghost, IPv4 = "192.168.75.181" });
            if (silent.Contains(phone)) d.Neighbors.Add(new Neighbor { Mac = phone, IPv4 = "192.168.75.101" });
            return ModelBuilder.Build(d);
        }

        // off and never measured: no position, no guess that an Amazon device on a "cable" is a Fire TV
        var m = Scan(false, true, "S0", "S1", tv, ghost, phone);
        foreach (var x in new[] { tv, ghost, phone })
            Assert.True(m[x].Offline && m[x].Parent == null, "off, never measured: no position (" + x + ")");
        Assert.Equal(DeviceType.AmazonDevice, m[ghost].DeviceType, "silent Amazon device is not called a Fire TV");
        Assert.True(!known.Positions.ContainsKey(tv), "an offline device is not remembered");
        Assert.Equal("192.168.75.11", m[b].IPv4, "address in the own network");
        Assert.Equal(DeviceType.Watch, m[c].DeviceType, "smartwatch by name");

        m = Scan(true, true, "S0", "S1");
        Assert.True(!m[tv].Offline && m[tv].Parent == "#S1", "on: measured");
        Assert.True(known.Positions.ContainsKey(tv), "position remembered");

        // off again; the numbering of the switches differs from scan to scan
        m = Scan(false, true, "S0", "S7", tv);
        Assert.True(m[tv].Offline, "off");
        Assert.Equal("#S7", m[tv].Parent ?? "", "last position by its former neighbors");
        Assert.True(NodeText.Subtitle(m[tv]).Contains("offline"), "offline in the subtitle");
        Assert.True(TreeLayout.Run(m).OthersY == 0, "no device without position");
        // gone from the neighbor table as well
        m = Scan(false, false, "S0", "S7");
        Assert.True(m.Contains(tv) && m[tv].Offline && m[tv].Parent == "#S7", "remembered device that is in no table");
        Assert.Equal("LG-TV", m[tv].Name, "its name"); Assert.Equal("192.168.75.20", m[tv].IPv4, "its address");
        // remembered for a limited time, and it can be forgotten
        var pos = known.Positions[tv];
        pos.Seen = DateTime.Now - KnownDevices.KeepPosition - TimeSpan.FromHours(1);
        Assert.True(!Scan(false, false, "S0", "S7").Contains(tv), "expired");
        pos.Seen = DateTime.Now; known.Positions[tv] = pos;
        Assert.True(known.Forget(tv) && !Scan(false, false, "S0", "S7").Contains(tv), "forgotten");
        // another network: none of its former neighbors is there
        known.Positions[tv] = new KnownPosition { Name = "LG-TV", Seen = DateTime.Now, Neighbors = { "02:00:00:00:00:99" } };
        Assert.True(!Scan(false, false, "S0", "S7").Contains(tv), "other network");

        var path = Path.Combine(Path.GetTempPath(), "no-pos-" + Guid.NewGuid() + ".json");
        known.Save(path);
        Assert.Equal("LG-TV", KnownDevices.Load(path).Positions[tv.ToUpperInvariant()].Name, "positions stored");
        File.WriteAllText(path, "{\"Devices\":{}}");
        Assert.Equal(0, KnownDevices.Load(path).Positions.Count, "file of an older version");
        File.Delete(path);
    }

    public static void WifiRepeater()
    {
        var ad = new AdapterInfo { Name = "Ethernet", Mac = "02:00:00:00:00:01", IPv4 = "192.168.75.60", Prefix = 24, Gateway = "192.168.75.1" };
        var gw = new OpenWrtInfo { Target = "root@192.168.75.1", Name = "Link", MainMac = "02:00:00:00:00:10" };
        gw.Interfaces["br-lan"] = gw.MainMac;
        var sz = new OpenWrtInfo { Target = "root@192.168.75.6", Name = "WLAN-AP-SZ", MainMac = "80:af:ca:26:b7:b2" };
        sz.Interfaces["br-lan"] = sz.MainMac; sz.Interfaces["phy1-ap0"] = "82:af:ca:26:b7:b4"; sz.WifiSsid["phy1-ap0"] = "HomeNet";
        sz.Stations["82:af:ca:26:b7:70"] = new OpenWrtStation { Interface = "phy1-ap0", Signal = "-60" };   // repeater uplink
        sz.Stations["02:00:00:00:00:77"] = new OpenWrtStation { Interface = "phy1-ap0", Signal = "-50" };   // phone
        var ku = new OpenWrtInfo { Target = "root@192.168.75.7", Name = "WLAN-AP-Kueche", MainMac = "80:af:ca:26:b7:6e" };
        ku.Interfaces["br-lan"] = ku.MainMac; ku.Interfaces["phy1-sta0"] = "80:af:ca:26:b7:6f"; ku.WifiSsid["phy0-ap0"] = "HomeNet";
        ku.Stations["02:00:00:00:00:88"] = new OpenWrtStation { Interface = "phy0-ap0", Signal = "-40" };
        // WDS/mesh: both sides list each other; only the forwarding table tells the direction
        ku.Stations["82:af:ca:26:b7:b4"] = new OpenWrtStation { Interface = "phy1-sta0", Signal = "-60" };
        ku.Fdb[gw.MainMac] = "phy1-sta0";
        sz.Fdb[gw.MainMac] = "lan1";
        var data = new ScanData
        {
            Adapter = ad, OpenWrt = { gw, sz, ku },
            Neighbors = { new Neighbor { Mac = gw.MainMac, IPv4 = "192.168.75.1" }, new Neighbor { Mac = sz.MainMac, IPv4 = "192.168.75.6" },
                          new Neighbor { Mac = ku.MainMac, IPv4 = "192.168.75.7" } },
        };
        L.SetLanguage("en");
        var m = ModelBuilder.Build(data);
        var k = m.All.First(n => n.Name == "WLAN-AP-Kueche");
        Assert.Equal(m.All.First(n => n.Name == "WLAN-AP-SZ").Key, k.Parent ?? "", "repeater hangs off its AP");
        Assert.True(k.Wireless && k.Dashed, "repeater link is wireless");
        var szn = m.All.First(n => n.Name == "WLAN-AP-SZ");
        Assert.True(!szn.Wireless && szn.Parent != k.Key, "the wired AP is not a repeater of its repeater");
        Assert.Equal("Wi-Fi repeater", NodeText.TypeName(k), "type name");
        Assert.Equal(k.Key, m.All.First(n => n.Mac == "02:00:00:00:00:88").Parent ?? "", "repeater keeps its own clients");
    }

    public static void MergeAndLayout()
    {
        var t = new TestNet(0, true, 1);
        var job = t.Map(true);
        var m = ModelBuilder.Build(SimData(t, job));
        var lay = TreeLayout.Run(m);
        Node N(string name) => m[t.Mac(name)];
        Assert.Equal("#internet", N("GW").Parent, "gateway parent");
        var lanSwitch = m.ParentOf(N("r1"))!;
        Assert.Equal(N("GW").Key, lanSwitch.Parent, "router LAN switch hangs off gateway");
        Assert.True(lanSwitch.Name.Contains("Link"), "router LAN switch named after router: " + lanSwitch.Name);
        var netgear = m.ParentOf(N("n1a"))!;
        Assert.Equal("Buero", netgear.Name, "Netgear merged into inferred switch");
        Assert.True(netgear.Managed, "managed flag");
        Assert.Equal("GS105E", m.ParentOf(N("n2a"))!.Name, "second Netgear");
        Assert.Equal(N("APcpu").Key, N("w1").Parent, "LLTD Wi-Fi client hangs off AP");
        Assert.True(N("w2").Dashed && N("w2").Parent == N("APcpu").Key, "non-LLTD Wi-Fi client via station list");
        Assert.Equal(DeviceType.EchoDot, N("w2").DeviceType, "Echo by name");
        Assert.Equal(NodeKind.AccessPoint, N("APcpu").Kind, "OpenWrt AP kind");
        Assert.True(N("u3").Parent != null, "non-LLTD wired device placed");
        Assert.True(m.All.All(n => n.Placed), "all nodes placed");
        CheckSegments(lay);
    }

    /// <summary>Router with many wireless clients and a wired switch: the case from the issue screenshot.</summary>
    public static void WirelessBelowWired()
    {
        var m = new NetworkModel();
        m.Add(new Node { Key = "#internet", Kind = NodeKind.Internet, Name = "Internet" });
        m.Add(new Node { Key = "gw", Kind = NodeKind.Gateway, IsGateway = true, Name = "Link", IPv4 = "192.168.75.1", Parent = "#internet", HasWifiClients = true });
        for (int i = 0; i < 8; i++)
            m.Add(new Node { Key = "w" + i, Name = "Phone" + i, IPv4 = "192.168.75." + (100 + i), Wireless = true, Dashed = true, Parent = "gw" });
        m.Add(new Node { Key = "sw", Kind = NodeKind.Switch, Name = "Switch", Parent = "gw" });
        m.Add(new Node { Key = "self", Name = "QUATTRO", IsSelf = true, IPv4 = "192.168.75.60", Parent = "sw" });
        m.Add(new Node { Key = "sw2", Kind = NodeKind.Switch, Name = "Switch", Parent = "sw" });
        m.Add(new Node { Key = "pc", Name = "PC", IPv4 = "192.168.75.61", Parent = "sw2" });
        m.Add(new Node { Key = "pc2", Name = "PC2", IPv4 = "192.168.75.62", Parent = "sw2" });
        var lay = TreeLayout.Run(m);
        Assert.True(m["sw"].Y < m["w0"].Y, "wired subtree above wireless clients");
        Assert.True(m["w7"].Y > m["pc2"].Y, "wireless clients last");
        CheckSegments(lay);
        var dashedVertical = lay.Segments.Where(s => s.Dashed && Math.Abs(s.A.X - s.B.X) < 0.5f).ToList();
        Assert.Equal(1, dashedVertical.Count, "exactly one dashed bus segment");
    }

    /// <summary>No two segments may cross, and dashed segments must not overlap (overlapping dashes look solid).</summary>
    public static void CheckSegments(LayoutResult lay)
    {
        var s = lay.Segments;
        for (int i = 0; i < s.Count; i++)
            for (int j = i + 1; j < s.Count; j++)
            {
                if (ProperCross(s[i], s[j])) throw new Exception($"segments cross: {Fmt(s[i])} x {Fmt(s[j])}");
                if (s[i].Dashed && s[j].Dashed && Overlap(s[i], s[j])) throw new Exception($"dashed segments overlap: {Fmt(s[i])} / {Fmt(s[j])}");
                if (s[i].Dashed != s[j].Dashed && Overlap(s[i], s[j])) throw new Exception($"wired and wireless overlap: {Fmt(s[i])} / {Fmt(s[j])}");
            }
    }

    static string Fmt(Segment g) => $"({g.A.X},{g.A.Y})-({g.B.X},{g.B.Y}){(g.Dashed ? " dashed" : "")}";

    static bool IsH(Segment g) => Math.Abs(g.A.Y - g.B.Y) < 0.5f;
    static (float lo, float hi) Range(float a, float b) => (Math.Min(a, b), Math.Max(a, b));

    // a horizontal and a vertical segment crossing strictly inside both (touching endpoints is a junction)
    static bool ProperCross(Segment a, Segment b)
    {
        if (IsH(a) == IsH(b)) return false;
        var h = IsH(a) ? a : b; var v = IsH(a) ? b : a;
        var (hx0, hx1) = Range(h.A.X, h.B.X); var (vy0, vy1) = Range(v.A.Y, v.B.Y);
        float x = v.A.X, y = h.A.Y;
        return x > hx0 + 0.5f && x < hx1 - 0.5f && y > vy0 + 0.5f && y < vy1 - 0.5f;
    }

    // collinear segments sharing more than a point
    static bool Overlap(Segment a, Segment b)
    {
        if (IsH(a) != IsH(b)) return false;
        if (IsH(a))
        {
            if (Math.Abs(a.A.Y - b.A.Y) > 0.5f) return false;
            var (a0, a1) = Range(a.A.X, a.B.X); var (b0, b1) = Range(b.A.X, b.B.X);
            return Math.Min(a1, b1) - Math.Max(a0, b0) > 0.5f;
        }
        if (Math.Abs(a.A.X - b.A.X) > 0.5f) return false;
        var (c0, c1) = Range(a.A.Y, a.B.Y); var (d0, d1) = Range(b.A.Y, b.B.Y);
        return Math.Min(c1, d1) - Math.Max(c0, d0) > 0.5f;
    }
}

static class MiscTests
{
    public static void MdnsRoundTrip()
    {
        // response from 192.168.75.244: Cast device with model and friendly name
        var b = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 4, 0, 0, 0, 0 };
        void Name(string n) { foreach (var l in n.Split('.')) { b.Add((byte)l.Length); b.AddRange(Encoding.UTF8.GetBytes(l)); } b.Add(0); }
        void Rr(string n, ushort type, byte[] rdata) { Name(n); b.Add((byte)(type >> 8)); b.Add((byte)type); b.Add(0x80); b.Add(1); b.AddRange(new byte[] { 0, 0, 0, 120 }); b.Add((byte)(rdata.Length >> 8)); b.Add((byte)rdata.Length); b.AddRange(rdata); }
        byte[] N(string n) { var x = new List<byte>(); foreach (var l in n.Split('.')) { x.Add((byte)l.Length); x.AddRange(Encoding.UTF8.GetBytes(l)); } x.Add(0); return x.ToArray(); }
        byte[] Txt(params string[] kv) { var x = new List<byte>(); foreach (var s in kv) { var e = Encoding.UTF8.GetBytes(s); x.Add((byte)e.Length); x.AddRange(e); } return x.ToArray(); }
        Rr("_googlecast._tcp.local", Mdns.TypePtr, N("Google-Home-Mini-abc._googlecast._tcp.local"));
        Rr("Google-Home-Mini-abc._googlecast._tcp.local", Mdns.TypeSrv, new byte[] { 0, 0, 0, 0, 0x1F, 0x49 }.Concat(N("abc.local")).ToArray());
        Rr("Google-Home-Mini-abc._googlecast._tcp.local", Mdns.TypeTxt, Txt("md=Google Home Mini", "fn=Küche"));
        Rr("abc.local", Mdns.TypeA, new byte[] { 192, 168, 75, 244 });
        var recs = Mdns.Parse(b.ToArray(), "192.168.75.244");
        Assert.Equal(4, recs.Count, "records");
        var hosts = Mdns.Assemble(recs);
        Assert.Equal(1, hosts.Count, "hosts");
        Assert.Equal("Google Home Mini", hosts[0].Model(), "model");
        Assert.Equal("Küche", hosts[0].FriendlyName(), "friendly name");
        Assert.Equal(DeviceType.GoogleSpeaker, DeviceClassifier.Classify("", "", hosts[0], false), "cast classification");
        // query packets: compression-free labels
        var q = Mdns.BuildQueries(new List<(string, ushort)> { ("_services._dns-sd._udp.local", Mdns.TypePtr) });
        Assert.Equal(1, q.Count, "one packet");
        int p = 12;
        Assert.Equal("_services._dns-sd._udp.local", Mdns.ReadName(q[0], ref p), "query name");
    }

    public static void OpenWrtParse()
    {
        string output = string.Join("\n",
            "##HOST Link",
            "##IF br-lan 3c:84:6a:aa:bb:01", "##IF lan1 3c:84:6a:aa:bb:01", "##IF lo 00:00:00:00:00:00", "##IF phy0-ap0 3c:84:6a:aa:bb:02",
            "##PORT br-lan lan1 0x1", "##PORT br-lan lan2 0x2", "##PORT br-lan phy0-ap0 0x3",
            "##FDB br-lan 3c 84 6a aa bb 01 01 01 00 00 00 00 00 00 00 00",
            "##FDB br-lan 02 11 22 33 44 55 02 00 0a 00 00 00 00 00 00 00",
            "##WIF phy0-ap0 HomeNet",
            "##STA phy0-ap0 aa:bb:cc:dd:ee:ff -55",
            "##LEASE 1731000000 aa:bb:cc:dd:ee:ff 192.168.75.101 Note20-Ultra-von-Eva 01:aa",
            "##LEASE 1731000000 02:11:22:33:44:55 192.168.75.20 * *",
            "##ARP 192.168.75.20 02:11:22:33:44:55 br-lan");
        var o = new OpenWrtInfo { Target = "root@192.168.75.1" };
        OpenWrtClient.Parse(output, o);
        Assert.Equal("Link", o.Name, "hostname");
        Assert.Equal("3c:84:6a:aa:bb:01", o.MainMac, "main MAC");
        Assert.Equal("192.168.75.1", o.Host, "host");
        Assert.Equal(1, o.Fdb.Count, "local FDB entry skipped");
        Assert.Equal("lan2", o.Fdb["02:11:22:33:44:55"], "FDB port");
        Assert.Equal("-55", o.Stations["aa:bb:cc:dd:ee:ff"].Signal, "station");
        Assert.Equal("Note20-Ultra-von-Eva", o.Leases["aa:bb:cc:dd:ee:ff"].Name, "lease name");
        Assert.Equal("", o.Leases["02:11:22:33:44:55"].Name, "lease without name");
        Assert.True(!o.Interfaces.ContainsKey("lo"), "loopback ignored");

        // addresses the router knows are contacted before the neighbor table is read:
        // without the own address and without addresses of other subnets
        o.Arp["02:00:00:00:00:77"] = "10.0.0.5";
        o.Leases["02:00:00:00:00:88"] = new OpenWrtLease { IPv4 = "192.168.75.7" };
        var ips = ScanController.RouterKnownAddresses(new[] { o }, new AdapterInfo { IPv4 = "192.168.75.20", Prefix = 24 });
        Assert.Equal("192.168.75.7,192.168.75.101", string.Join(",", ips), "addresses known to the router");
        Assert.Equal(0, ScanController.RouterKnownAddresses(new[] { new OpenWrtInfo { Error = "timeout" } }, new AdapterInfo { IPv4 = "192.168.75.20" }).Count, "unreachable router");
    }

    public static void ClassifierEvidence()
    {
        Classification K(string mac, string name, FingerprintInfo? fp = null, SsdpDevice? sd = null, bool useNames = true, bool? wireless = true) =>
            DeviceClassifier.Classify(new DeviceEvidence { Mac = mac, Vendor = VendorDb.Lookup(mac), Name = name, Fingerprint = fp, Ssdp = sd, UseNames = useNames, Wireless = wireless });
        FingerprintInfo F(params int[] ports) { var f = new FingerprintInfo(); foreach (var p in ports) f.Open[p] = ""; return f; }

        // Enigma2 via OpenWebif, even without vendor or name
        var e2 = F(21, 22, 80, 443, 8001); e2.Realms.Add("OpenWebif");
        var c = K("02:00:00:00:00:01", "", e2);
        Assert.Equal(DeviceType.Receiver, c.Type, "OpenWebif"); Assert.Equal("Src_Fingerprint", c.Source, "OpenWebif source");
        // Tapo camera: TP-Link certificate + RTSP, name ignored
        var tapo = F(443, 554, 2020, 8800); tapo.Certs.Add("C=US, O=TPRI, CN=TPRI-DEVICE");
        Assert.Equal(DeviceType.Camera, K("6c:4c:bc:9c:cd:16", "Haustuer", tapo).Type, "Tapo");
        // Wansview via ONVIF
        var onvif = F(80, 554, 8899); onvif.Onvif = true; onvif.OnvifManufacturer = "WVC"; onvif.OnvifModel = "Q5";
        Assert.Equal(DeviceType.Camera, K("02:00:00:00:00:02", "", onvif).Type, "ONVIF");
        Assert.Equal("WVC Q5", onvif.Model(), "ONVIF model");
        // ems-esp via its web server, Magic Home lamp
        var ems = F(23, 80); ems.Servers.Add("ems-esp");
        Assert.Equal(DeviceType.HeatingController, K("88:57:21:ec:7a:29", "", ems).Type, "ems-esp");
        var mh = F(5577); mh.MagicHomeModel = "AK001-ZJ21412";
        Assert.Equal(DeviceType.Lamp, K("08:65:f0:a7:81:64", "", mh).Type, "Magic Home");
        Assert.Equal(DeviceType.Lamp, K("08:65:f0:a7:81:64", "", F(5577)).Type, "Magic Home port without discovery answer");
        // Fire TV via SSDP USN, without vendor (LAN adapter MAC) and without name
        var sd = new SsdpDevice(); sd.Usns.Add("uuid:NFANDROID2-PRV-FIRETVSTICK2021-AMAZOAFTKA-20778-6B9B::upnp:rootdevice");
        Assert.Equal(DeviceType.FireTv, K("3c:18:a0:cd:35:86", "", null, sd, wireless: false).Type, "Fire TV SSDP");
        // Echo: Amazon MAC + ports, model only from the name
        var echo = F(4070, 5541, 55443);
        Assert.Equal(DeviceType.EchoSpot, K("18:0b:1b:53:15:2d", "Echo-Spot-Kueche", echo).Type, "Echo Spot by name");
        Assert.Equal(DeviceType.EchoDot, K("18:0b:1b:53:15:2d", "Echo-Spot-Kueche", echo, useNames: false).Type, "Echo without names");
        Assert.Equal(DeviceType.FireTv, K("a4:02:b7:29:e2:5b", "", F(8009, 9080, 55443)).Type, "Amazon with Netflix/Cast ports");
        // Echo: the model told by the Spotify Connect service counts, whatever the name says
        var spot = F(4070, 5541, 55443); spot.SpotifyBrand = "Amazon"; spot.SpotifyModel = "Echo_Spot";
        c = K("18:0b:1b:53:15:2d", "Echo-Schlafzimmer", spot);
        Assert.Equal(DeviceType.EchoSpot, c.Type, "Echo Spot by Spotify Connect"); Assert.Equal("Src_Fingerprint", c.Source, "Echo Spot source");
        Assert.Equal("Amazon Echo Spot", spot.Model(), "Echo model text");
        var dot = F(4070, 5541, 55443); dot.SpotifyBrand = "Amazon"; dot.SpotifyModel = "Echo_Dot";
        Assert.Equal(DeviceType.EchoDot, K("18:0b:1b:53:15:2d", "Echo-Spot-Kueche", dot).Type, "Echo Dot by Spotify Connect, misleading name");
        var show = F(4070, 5541, 55443); show.SpotifyBrand = "Amazon"; show.SpotifyModel = "Echo_Show_8";
        Assert.Equal(DeviceType.EchoShow, K("18:0b:1b:53:15:2d", "", show).Type, "Echo Show by Spotify Connect");
        // Echo devices announce a service instance "SpotifyConnect #19": neither a name nor an Echo Spot
        var sc = new MdnsHost { IPv4 = "192.168.1.9", HostName = "none-22.local" };
        sc.Services.Add(new MdnsService { Type = "_spotify-connect._tcp.local", Instance = "SpotifyConnect #19._spotify-connect._tcp.local" });
        sc.Services.Add(new MdnsService { Type = "_matter._tcp.local", Instance = "0123456789ABCDEF-0000000000000001._matter._tcp.local" });
        Assert.Equal("none-22", sc.FriendlyName() ?? "", "service names and Matter IDs are no device names");
        var byMdns = DeviceClassifier.Classify(new DeviceEvidence { Mac = "18:0b:1b:53:15:2d", Vendor = VendorDb.Lookup("18:0b:1b:53:15:2d"), Name = "Echo-Dot-Office", Mdns = sc, Fingerprint = echo, Wireless = true });
        Assert.Equal(DeviceType.EchoDot, byMdns.Type, "Echo Dot with Spotify Connect service is no Echo Spot");
        Assert.Equal(("Amazon", "Echo_Spot"), Fingerprint.ParseSpotifyInfo("{\"status\": 101, \"brandDisplayName\": \"Amazon\", \"modelDisplayName\": \"Echo_Spot\", \"aliases\": []}"), "Spotify Connect info");
        Assert.Equal(("", ""), Fingerprint.ParseSpotifyInfo("Error 404: Not Found"), "no Spotify Connect info");
        // names off: a Samsung phone stays a computer, names on: phone
        Assert.Equal(DeviceType.Computer, K("8c:b8:4a:22:58:ca", "Galaxy-Note10-von-Jan", null, null, false).Type, "names off");
        c = K("8c:b8:4a:22:58:ca", "Galaxy-Note10-von-Jan");
        Assert.Equal(DeviceType.Phone, c.Type, "names on"); Assert.Equal("Src_Name", c.Source, "name source");
        // a name never overrides strong evidence
        Assert.Equal(DeviceType.Receiver, K("02:00:00:00:00:01", "Drucker", e2).Type, "name does not override");
        // Tuya by its port
        Assert.Equal(DeviceType.Iot, K("02:00:00:00:00:03", "", F(6668)).Type, "Tuya port");
    }

    // An Echo without Spotify Connect does not name its model: it is compared with the Echos that do, by the stems
    // of their mDNS host names. A Fire TV announces itself as a Matter video player.
    public static void EchoComparison()
    {
        const string amazon = "18:0b:1b:53:15:2d";
        MdnsHost Host(string ip, params string[] targets)
        {
            var h = new MdnsHost { IPv4 = ip, HostName = "0200000000AB.local" };
            h.Services.Add(new MdnsService { Type = "_matter._tcp.local", Instance = "0123456789ABCDEF-0011223344556677._matter._tcp.local", Target = "0200000000AB.local", Port = 5541 });
            foreach (var t in targets)
                h.Services.Add(new MdnsService { Type = "_occam._udp.local", Instance = "6f1e2d3c-0000-4000-8000-00000000000" + h.Services.Count + "._occam._udp.local", Target = t });
            return h;
        }
        Assert.Equal("amazon", string.Join(",", Host("192.168.75.2", "amazon-2.local").HostStems()), "stem without the conflict number");
        Assert.Equal("Android,none", string.Join(",", Host("192.168.75.3", "Android-7.local", "none-10.local").HostStems()), "two stems");
        Assert.Equal("", string.Join(",", Host("192.168.75.4").HostStems()), "names made of an address are no stems");
        // a subtype PTR alone still tells the service type
        var subOnly = Mdns.Assemble(new List<DnsRecord>
        {
            new("_V65521._sub._matterd._udp.local", Mdns.TypePtr, "0123456789ABCDEF._matterd._udp.local", 0, Array.Empty<string>(), "192.168.75.40"),
            new("0123456789ABCDEF._matterd._udp.local", Mdns.TypeTxt, "", 0, new[] { "DT=35", "DN=Fire TV Bedroom" }, "192.168.75.40"),
        });
        Assert.True(subOnly.Count == 1 && subOnly[0].HasType("_matterd") && subOnly[0].TxtValue("DT") == "35", "service type from a subtype");

        EchoCandidate E(string name, DeviceType t, string detail, bool known, params string[] stems) => new()
        {
            Name = name, Class = new Classification(t, known ? "Src_Fingerprint" : t == DeviceType.EchoDot ? "Src_Fingerprint" : "Src_Name", detail),
            Model = known ? "Amazon " + detail : "", Known = known, Stems = stems,
        };
        var spot = E("u-spot", DeviceType.EchoDot, DeviceClassifier.UnnamedEcho, false, "amazon");
        var shared = E("u-shared", DeviceType.EchoDot, DeviceClassifier.UnnamedEcho, false, "none");
        var show = E("u-show", DeviceType.EchoDot, DeviceClassifier.UnnamedEcho, false, "android", "none");
        var conflict = E("u-conflict", DeviceType.EchoSpot, DeviceClassifier.UnnamedEcho, false, "amazon", "Android");
        var noStem = E("u-nostem", DeviceType.EchoDot, DeviceClassifier.UnnamedEcho, false);
        DeviceClassifier.CompareEchos(new List<EchoCandidate>
        {
            E("spot-b", DeviceType.EchoSpot, "Echo Spot", true, "amazon"), E("spot-a", DeviceType.EchoSpot, "Echo Spot", true, "amazon"),
            E("dot-a", DeviceType.EchoDot, "Echo Dot", true, "none"), E("show-a", DeviceType.EchoShow, "Echo Show 8", true, "Android", "none"),
            spot, shared, show, conflict, noStem,
        });
        Assert.Equal(DeviceType.EchoSpot, spot.Class.Type, "same stem as the Echo Spots");
        Assert.Equal("Src_Similar", spot.Class.Source, "source of a compared Echo");
        Assert.Equal("Echo Spot: spot-a, spot-b", spot.Class.Detail, "detail names the devices it was compared with");
        Assert.Equal("Amazon Echo Spot", spot.Model, "model of a compared Echo");
        Assert.True(!spot.Class.Strong, "a comparison is not remembered as evidence");
        Assert.Equal(DeviceClassifier.UnnamedEcho, shared.Class.Detail, "a stem that Echos of different models share decides nothing");
        Assert.Equal(DeviceType.EchoShow, show.Class.Type, "the stem only the Echo Show carries decides");
        Assert.Equal("Echo Show 8: show-a", show.Class.Detail, "Echo Show detail");
        Assert.Equal("Src_Name", conflict.Class.Source, "stems that point to different models decide nothing");
        Assert.Equal(DeviceClassifier.UnnamedEcho, noStem.Class.Detail, "no stem, no comparison");
        var alone = E("u-alone", DeviceType.EchoDot, DeviceClassifier.UnnamedEcho, false, "amazon");
        DeviceClassifier.CompareEchos(new List<EchoCandidate> { alone });
        Assert.Equal(DeviceClassifier.UnnamedEcho, alone.Class.Detail, "nothing to compare with");

        // the whole way through the model: two Echos name their model, the third one does not
        FingerprintInfo Fp(string model) { var f = new FingerprintInfo(); foreach (var p in new[] { 4070, 5541, 55443 }) f.Open[p] = ""; if (model.Length > 0) { f.SpotifyBrand = "Amazon"; f.SpotifyModel = model; } return f; }
        var data = new ScanData
        {
            Adapter = new AdapterInfo { Name = "Ethernet", Mac = "02:00:00:00:00:01", IPv4 = "192.168.75.60", Gateway = "192.168.75.1" },
            Neighbors =
            {
                new Neighbor { Mac = "18:0b:1b:00:00:01", IPv4 = "192.168.75.31" }, new Neighbor { Mac = "18:0b:1b:00:00:02", IPv4 = "192.168.75.32" },
                new Neighbor { Mac = "18:0b:1b:00:00:03", IPv4 = "192.168.75.33" }, new Neighbor { Mac = "18:0b:1b:00:00:04", IPv4 = "192.168.75.34" },
            },
            Mdns = { Host("192.168.75.31", "amazon-8.local"), Host("192.168.75.32", "amazon.local"), Host("192.168.75.33", "amazon-2.local"), Host("192.168.75.34", "none-7.local") },
            Fingerprints = { ["192.168.75.31"] = Fp("Echo_Spot"), ["192.168.75.32"] = Fp("Echo_Spot"), ["192.168.75.33"] = Fp(""), ["192.168.75.34"] = Fp("Echo_Dot") },
            ReverseNames = { ["192.168.75.31"] = "echo-a", ["192.168.75.32"] = "echo-b", ["192.168.75.33"] = "echo-c", ["192.168.75.34"] = "echo-d" },
        };
        L.SetLanguage("en");
        var m = ModelBuilder.Build(data);
        var n = m.All.First(x => x.IPv4 == "192.168.75.33");
        Assert.Equal(DeviceType.EchoSpot, n.DeviceType, "compared Echo in the model");
        Assert.Equal("Src_Similar", n.Source, "compared Echo: source in the model");
        Assert.Equal("Echo Spot: echo-a, echo-b", n.SourceDetail, "compared Echo: detail in the model");
        Assert.Equal("Amazon Echo Spot", n.Model, "compared Echo: model in the model");
        Assert.Equal("Src_Fingerprint", m.All.First(x => x.IPv4 == "192.168.75.31").Source, "an Echo that names its model keeps its source");
        Assert.Equal(DeviceType.EchoDot, m.All.First(x => x.IPv4 == "192.168.75.34").DeviceType, "the Echo Dot stays one");

        // Fire TV: Matter casting video player (device type 35) with the name its owner gave it
        MdnsHost Player(string name)
        {
            var h = new MdnsHost { IPv4 = "192.168.75.40" };
            var svc = new MdnsService { Type = "_matterd._udp.local", Instance = "0123456789ABCDEF._matterd._udp.local", Target = "0200000000CD.local", Port = 5550 };
            svc.Txt["VP"] = "65521+32769"; svc.Txt["DT"] = "35"; svc.Txt["DN"] = name;
            h.Services.Add(svc);
            return h;
        }
        Classification C(string mac, MdnsHost h, FingerprintInfo? fp = null) =>
            DeviceClassifier.Classify(new DeviceEvidence { Mac = mac, Vendor = VendorDb.Lookup(mac), Mdns = h, Fingerprint = fp, Wireless = false });
        var tv = C(amazon, Player("Bedroom"));
        Assert.Equal(DeviceType.FireTv, tv.Type, "Fire TV by Matter"); Assert.Equal("Src_Mdns", tv.Source, "Fire TV by Matter: source");
        Assert.Equal(DeviceType.FireTv, C("02:00:00:00:00:21", Player("Fire TV Living Room")).Type, "Fire TV on a LAN adapter, by its own name");
        Assert.True(C("02:00:00:00:00:22", Player("Living Room TV")).Type != DeviceType.FireTv, "a video player of another vendor is no Fire TV");
        Assert.Equal("Fire TV Living Room", Player("Fire TV Living Room").FriendlyName() ?? "", "Matter device name as friendly name");
        Assert.Equal(DeviceType.EchoShow, C(amazon, Player("Kitchen"), Fp("Echo_Show_15")).Type, "an Echo Show that is a video player stays an Echo Show");
    }

    static System.Net.Sockets.TcpListener Serve(int port, string response)
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
        l.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                System.Net.Sockets.TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        var st = c.GetStream();
                        var buf = new byte[2048];
                        // HTTP servers wait for the request: answer only after reading it (a passive banner read gets nothing)
                        try { st.ReadTimeout = 3000; if (await st.ReadAsync(buf) <= 0) return; } catch (Exception) { return; }
                        var b = Encoding.ASCII.GetBytes(response);
                        try { await st.WriteAsync(b); } catch (Exception) { }
                    }
                });
            }
        });
        return l;
    }

    public static void FingerprintLocal()
    {
        var web = Serve(8080, "HTTP/1.0 401 Unauthorized\r\nServer: TwistedWeb/25.5.0\r\nWWW-Authenticate: Basic realm=\"OpenWebif\"\r\n\r\n<html><title>401 - Unauthorized</title></html>");
        var me = Serve(8765, "HTTP/1.1 200 OK\r\nServer: motionEye/0.42\r\nContent-Type: text/html\r\n\r\n<title>cams</title>");
        var stream = Serve(9081, "HTTP/1.0 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=BoundaryString\r\n\r\n--BoundaryString\r\n");
        var spotify = Serve(4070, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n{\"status\": 101, \"brandDisplayName\": \"Amazon\", \"modelDisplayName\": \"Echo_Spot\"}");
        try
        {
            var r = Fingerprint.Run(System.Net.IPAddress.Parse("127.0.0.2"), "127.255.255.255", new[] { "127.0.0.1" }, 400);
            Assert.True(r.TryGetValue("127.0.0.1", out var f), "fingerprint for 127.0.0.1");
            Assert.True(f!.Has(8080) && f.Has(8765), "open ports: " + string.Join(",", f.Open.Keys));
            Assert.True(f.Realm("OpenWebif"), "realm: " + string.Join("/", f.Realms));
            Assert.True(f.Server("motionEye"), "server: " + string.Join("/", f.Servers));
            Assert.Equal("http://127.0.0.1:9081/", string.Join(" ", f.Streams), "motionEye stream");
            Assert.Equal("Amazon/Echo_Spot", f.SpotifyBrand + "/" + f.SpotifyModel, "Spotify Connect model");
            Assert.Equal(DeviceType.Receiver, DeviceClassifier.Classify(new DeviceEvidence { Fingerprint = f }).Type, "classified via OpenWebif");
        }
        finally { web.Stop(); me.Stop(); stream.Stop(); spotify.Stop(); }

        // Tuya 3.3 announcement, AES-ECB with the public UDP key
        var key = System.Security.Cryptography.MD5.HashData(Encoding.ASCII.GetBytes("yGAdlopoPVldABfn"));
        var plain = Encoding.ASCII.GetBytes("{\"ip\":\"192.168.75.33\",\"gwId\":\"bf1\",\"version\":\"3.3\"}");
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = key;
        var enc = aes.EncryptEcb(plain, System.Security.Cryptography.PaddingMode.PKCS7);
        int len = enc.Length + 12;
        var pkt = new List<byte> { 0, 0, 0x55, 0xAA, 0, 0, 0, 0, 0, 0, 0, 0x13, (byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len, 0, 0, 0, 0 };
        pkt.AddRange(enc); pkt.AddRange(new byte[] { 1, 2, 3, 4, 0, 0, 0xAA, 0x55 });
        var d = pkt.ToArray();
        Assert.True(Fingerprint.TuyaDecode(d, d.Length).Contains("\"version\":\"3.3\""), "Tuya decoded");
        Assert.Equal("3.3", Fingerprint.TuyaAnnouncement(d, d.Length), "Tuya version");
        // other datagrams on the Tuya ports do not make their sender a Tuya device
        var other = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\n\r\n");
        Assert.Equal("", Fingerprint.TuyaAnnouncement(other, other.Length), "foreign datagram");
        Assert.Equal("", Fingerprint.TuyaAnnouncement(new byte[] { 0, 0, 0x55, 0xAA }, 4), "too short");
        var v35 = new byte[40]; v35[2] = 0x66; v35[3] = 0x99;
        Assert.Equal("3.5", Fingerprint.TuyaAnnouncement(v35, v35.Length), "Tuya 3.5 frame");
        var unreadable = new byte[40]; unreadable[2] = 0x55; unreadable[3] = 0xAA;
        Assert.Equal("?", Fingerprint.TuyaAnnouncement(unreadable, unreadable.Length), "Tuya frame that cannot be read");
    }

    public static void EasySmartPackets()
    {
        // known first bytes of the TP-Link key stream: an all-zero packet encrypts to the key stream itself
        var ks = EasySmart.Crypt(new byte[4]);
        Assert.True(ks.Length == 4 && EasySmart.Crypt(ks).All(b => b == 0), "RC4 is symmetric");
        var host = new byte[] { 0xd8, 0x43, 0xae, 0x6e, 0x92, 0x5b };
        var probe = EasySmart.Build(0, new byte[6], host, 42, Array.Empty<(ushort, byte[])>());
        Assert.Equal(36, probe.Length, "probe length");
        Assert.True(probe[0] == 1 && probe[1] == 0 && probe[21] == 36 && probe[15] == 42, "probe header");
        Assert.True(EasySmart.Parse(probe) == null, "own probe is no answer");

        var sw = new byte[] { 0x50, 0xd4, 0xf7, 0x11, 0x22, 0x33 };
        var answer = EasySmart.Build(2, sw, host, 42, new (ushort, byte[])[]
        {
            (1, Encoding.ASCII.GetBytes("TL-SG108E\0")), (2, Encoding.ASCII.GetBytes("Switch-Flur\0")), (3, sw),
            (4, new byte[] { 192, 168, 75, 8 }), (7, Encoding.ASCII.GetBytes("1.0.0 Build 20230218 Rel.50633\0")),
            (8, Encoding.ASCII.GetBytes("TL-SG108E 6.0\0")), (10, new byte[] { 8 }),
        });
        var d = EasySmart.Parse(EasySmart.Crypt(EasySmart.Crypt(answer)));
        Assert.True(d != null, "answer parsed");
        Assert.Equal("TL-SG108E 6.0", d!.Model, "model with hardware version");
        Assert.Equal("Switch-Flur", d.Name, "name");
        Assert.Equal("50:d4:f7:11:22:33", d.Mac, "mac");
        Assert.Equal("192.168.75.8", d.IPv4, "ip");
        Assert.Equal(8, d.PortCount, "ports");
        Assert.Equal("TP-Link", d.Vendor, "vendor");
    }

    public static void DhcpVendorClasses()
    {
        var o = new OpenWrtInfo();
        OpenWrtClient.Parse(string.Join("\n", new[]
        {
            "##HOST Link", "##IF br-lan 14:91:82:62:f0:4e", "##LOGDHCP 1",
            "##DHCP Wed Nov 11 10:00:01 2026 daemon.info dnsmasq-dhcp[1234]: 3542124876 vendor class: android-dhcp-14",
            "##DHCP Wed Nov 11 10:00:01 2026 daemon.info dnsmasq-dhcp[1234]: 3542124876 DHCPREQUEST(br-lan) 192.168.75.105 8c:b8:4a:22:58:ca",
            "##DHCP Wed Nov 11 10:00:01 2026 daemon.info dnsmasq-dhcp[1234]: 3542124876 DHCPACK(br-lan) 192.168.75.105 8c:b8:4a:22:58:ca Galaxy",
            "##DHCP Wed Nov 11 10:05:00 2026 daemon.info dnsmasq-dhcp[1234]: 99 vendor class: MSFT 5.0",
            "##DHCP Wed Nov 11 10:05:00 2026 daemon.info dnsmasq-dhcp[1234]: 99 DHCPDISCOVER(br-lan) d8:43:ae:6e:92:5b",
            "##DHCP Wed Nov 11 10:06:00 2026 daemon.info dnsmasq-dhcp[1234]: 100 vendor class: udhcp 1.36.1",
        }), o);
        Assert.Equal("android-dhcp-14", o.DhcpVendor.GetValueOrDefault("8c:b8:4a:22:58:ca") ?? "", "android");
        Assert.Equal("MSFT 5.0", o.DhcpVendor.GetValueOrDefault("d8:43:ae:6e:92:5b") ?? "", "windows");
        Assert.Equal(2, o.DhcpVendor.Count, "transaction without MAC ignored");
        Assert.True(o.LogDhcp, "logdhcp");

        Classification K(string mac, string dhcp, string name = "", bool? wireless = true) =>
            DeviceClassifier.Classify(new DeviceEvidence { Mac = mac, Vendor = VendorDb.Lookup(mac), Name = name, DhcpVendor = dhcp, Wireless = wireless });
        var c = K("8c:b8:4a:22:58:ca", "android-dhcp-14");
        Assert.Equal(DeviceType.Phone, c.Type, "Android phone"); Assert.Equal("Src_Dhcp", c.Source, "source"); Assert.Equal("Android 14", c.Detail, "detail");
        Assert.Equal(DeviceType.Tablet, K("8c:83:e1:20:0d:eb", "android-dhcp-13", "quattrotab").Type, "tablet by name");
        Assert.Equal(DeviceType.Phone, K("00:50:b6:98:3c:52", "android-dhcp-14", "", false).Type, "Android phone on a USB-C dock");
        Assert.Equal(DeviceType.Tv, DeviceClassifier.Classify(new DeviceEvidence { Vendor = "TP Vision Belgium NV", DhcpVendor = "android-dhcp-11", Wireless = false }).Type, "Android TV by vendor");
        // multi-boot PC: the OS from DHCP is not remembered
        var kd = new KnownDevices();
        kd.Apply("d8:43:ae:6e:92:5b", new Classification(DeviceType.Computer, "Src_Dhcp", "Windows"), "", out _);
        Assert.True(kd.Devices.Count == 0, "Windows not remembered");
        Assert.Equal(DeviceType.EchoDot, DeviceClassifier.Classify(new DeviceEvidence { Mac = "18:0b:1b:53:15:2d", Vendor = VendorDb.Lookup("18:0b:1b:53:15:2d"),
            DhcpVendor = "android-dhcp-9", Fingerprint = new FingerprintInfo { Open = { [4070] = "" } }, Wireless = true }).Type, "Fire OS Echo stays Echo");
        Assert.Equal(DeviceType.Computer, K("d8:43:ae:6e:92:5b", "MSFT 5.0").Type, "Windows");
        Assert.Equal("Src_Dhcp", K("d8:43:ae:6e:92:5b", "MSFT 5.0").Source, "Windows source");
    }

    public static void KnownAndCache()
    {
        var path = Path.Combine(Path.GetTempPath(), "no-known-" + Guid.NewGuid() + ".json");
        var k = new KnownDevices();
        var strong = new Classification(DeviceType.Tv, "Src_Ssdp", "");
        k.Apply("24:fc:e5:bc:01:15", strong, "Samsung TV", out _);
        k.Save(path);
        var k2 = KnownDevices.Load(path);
        var weak = k2.Apply("24:FC:E5:BC:01:15", new Classification(DeviceType.Computer, "Src_Default"), "", out var model);
        Assert.Equal(DeviceType.Tv, weak.Type, "remembered type"); Assert.Equal("Src_Previous", weak.Source, "remembered source"); Assert.Equal("Samsung TV", model, "remembered model");
        // a type refined by name is not replaced by the remembered one
        var named = k2.Apply("24:fc:e5:bc:01:15", new Classification(DeviceType.Phone, "Src_Name"), "", out _);
        Assert.Equal(DeviceType.Phone, named.Type, "named type kept");
        // a wrong remembered type can be dropped
        Assert.True(k2.Forget("24:FC:E5:BC:01:15"), "forget");
        Assert.True(!k2.Forget("24:fc:e5:bc:01:15"), "forget twice");
        Assert.Equal("Src_Default", k2.Apply("24:fc:e5:bc:01:15", new Classification(DeviceType.Computer, "Src_Default"), "", out _).Source, "forgotten");
        // an Echo keeps the model it named or got by comparison when it says nothing the next time
        var unnamed = new Classification(DeviceType.EchoDot, "Src_Fingerprint", DeviceClassifier.UnnamedEcho);
        Assert.Equal("Src_Fingerprint", k2.Apply("18:0b:1b:00:00:07", unnamed, "", out _).Source, "unnamed Echo, nothing remembered");
        k2.Apply("18:0b:1b:00:00:07", new Classification(DeviceType.EchoSpot, "Src_Similar", "Echo Spot: echo-a"), "Amazon Echo Spot", out _);
        var kept = k2.Apply("18:0b:1b:00:00:07", unnamed, "", out model);
        Assert.Equal(DeviceType.EchoSpot, kept.Type, "compared Echo remembered"); Assert.Equal("Src_Previous", kept.Source, "compared Echo: remembered source");
        Assert.Equal("Amazon Echo Spot", model, "compared Echo: remembered model");
        kept = k2.Apply("18:0b:1b:00:00:07", unnamed, "", out _);
        Assert.Equal(DeviceType.EchoSpot, kept.Type, "an unnamed Echo does not overwrite what is remembered");
        Assert.Equal(DeviceType.EchoShow, k2.Apply("18:0b:1b:00:00:07", new Classification(DeviceType.EchoShow, "Src_Fingerprint", "Echo Show 8"), "Amazon Echo Show 8", out _).Type, "a named model replaces it");
        Assert.Equal(DeviceType.EchoShow, k2.Apply("18:0b:1b:00:00:07", unnamed, "", out _).Type, "the named model is remembered");
        File.Delete(path);

        var m = new NetworkModel();
        m.Add(new Node { Key = "#internet", Kind = NodeKind.Internet, Name = "Internet", Virtual = true });
        var gw = m.Add(new Node { Key = "gw", Kind = NodeKind.Gateway, IPv4 = "192.168.75.1", Parent = "#internet", IsGateway = true });
        var cam = m.Add(new Node { Key = "cam", Name = "Orwell", IPv4 = "192.168.75.12", Mac = "68:1d:ef:8a:83:b6", Parent = "gw", DeviceType = DeviceType.Camera, Source = "Src_Fingerprint" });
        cam.Streams.Add("http://192.168.75.12:9081/");
        cam.Notes.Add("note");
        var mp = Path.Combine(Path.GetTempPath(), "no-map-" + Guid.NewGuid() + ".json");
        MapCache.Save(new ScanResult { Model = m, Status = "ok" }, mp);
        var r = MapCache.Load(out var when, mp);
        Assert.True(r != null && (DateTime.Now - when).TotalMinutes < 1, "map loaded");
        var c2 = r!.Model["cam"];
        Assert.Equal(DeviceType.Camera, c2.DeviceType, "type restored");
        Assert.Equal("gw", c2.Parent ?? "", "parent restored");
        Assert.Equal("http://192.168.75.12:9081/", c2.Streams.FirstOrDefault() ?? "", "streams restored");
        Assert.True(r.Layout.Width > 0, "layout computed");
        // command line export: readable names instead of numbers, the tree through "Parent"
        using (var doc = System.Text.Json.JsonDocument.Parse(CommandLine.ToJson(new ScanResult { Model = m, Status = "ok", Log = new() { "line" } }, 1.52, true)))
        {
            var root = doc.RootElement;
            Assert.Equal("ok", root.GetProperty("Status").GetString() ?? "", "export status");
            Assert.Equal(1.5, root.GetProperty("Seconds").GetDouble(), "export duration");
            var camNode = root.GetProperty("Nodes").EnumerateArray().First(x => x.GetProperty("Key").GetString() == "cam");
            Assert.Equal("Camera", camNode.GetProperty("DeviceType").GetString() ?? "", "export device type");
            Assert.Equal("Device", camNode.GetProperty("Kind").GetString() ?? "", "export kind");
            Assert.Equal("gw", camNode.GetProperty("Parent").GetString() ?? "", "export parent");
            Assert.Equal(1, root.GetProperty("Log").GetArrayLength(), "export log");
        }
        Assert.Equal(2, CommandLine.Scan(new[] { "--scan" }), "scan without a file name");
        // a cancelled or failed scan does not replace a complete map, a complete one always does
        var incomplete = new ScanResult { Model = m, Status = "cancelled", Incomplete = true };
        Assert.True(!MapCache.ShouldReplace(incomplete, mp), "incomplete result keeps the complete map");
        Assert.True(MapCache.ShouldReplace(new ScanResult { Model = m, Status = "ok" }, mp), "complete result replaces");
        MapCache.Save(incomplete, mp);
        Assert.True(MapCache.ShouldReplace(incomplete, mp), "incomplete result replaces an incomplete map");
        File.Delete(mp);
        Assert.True(MapCache.ShouldReplace(incomplete, mp), "no map yet");
    }

    public static void Classifier()
    {
        void C(DeviceType exp, string vendor, string name) => Assert.Equal(exp, DeviceClassifier.Classify(vendor, name, null, false), $"'{name}' / '{vendor}'");
        C(DeviceType.EchoDot, "", "Echo-WZ");
        C(DeviceType.EchoShow, "Amazon Technologies Inc.", "Echo-Show-Kueche");
        C(DeviceType.EchoSpot, "Amazon Technologies Inc.", "echo-spot-sz");
        C(DeviceType.FireTv, "Amazon Technologies Inc.", "Fire-TV-Stick");
        C(DeviceType.AmazonDevice, "Amazon Technologies Inc.", "");
        C(DeviceType.GoogleSpeaker, "Google, Inc.", "Google-Home-Mini");
        C(DeviceType.GoogleDisplay, "Google, Inc.", "Nest-Hub-Kueche");
        C(DeviceType.Chromecast, "Google, Inc.", "Chromecast-WZ");
        C(DeviceType.Phone, "", "Galaxy-Note10-von-Jan");
        C(DeviceType.Phone, "", "S24-Ultra-von-Jan");
        C(DeviceType.Phone, "", "A30s-von-Beate");
        C(DeviceType.Phone, "", "Note20-Ultra-von-Eva");
        C(DeviceType.HeatingController, "Espressif Inc.", "ems-esp");
        C(DeviceType.HeatingController, "ROBERT BOSCH GmbH", "Buderus");
        C(DeviceType.HeatingController, "", "TC100-Wohnzimmer");
        C(DeviceType.Iot, "Espressif Inc.", "shelly-plug");
        C(DeviceType.Tv, "LG Electronics", "LGwebOSTV");
        C(DeviceType.MediaPlayer, "", "Yamaha");
        C(DeviceType.Printer, "Brother Industries, LTD.", "BRW123");
        C(DeviceType.Computer, "", "QUATTRO");
        C(DeviceType.AirConditioner, "", "Klima-SZ");
        // cameras are not detected by name (too ambiguous across languages)
        C(DeviceType.Computer, "", "Cam-SZ");
        C(DeviceType.Iot, "Espressif Inc.", "Cam-Gaszaehler");
        C(DeviceType.Computer, "TP-Link Systems Inc", "C211");
        C(DeviceType.Computer, "", "wansview-q5");
        C(DeviceType.Computer, "", "Camino-PC");
        DeviceType M(string mac, string name) => DeviceClassifier.Classify(VendorDb.Lookup(mac), name, null, false, null, true, mac);
        Assert.Equal(DeviceType.Camera, M("4c:2f:7b:f3:62:36", "Wichs-Cam"), "Wansview (AltoBeam)");
        Assert.Equal(DeviceType.Camera, M("e0:09:bf:92:b5:2c", ""), "Wansview (Tong Bo Wei) without name");
        Assert.Equal(DeviceType.AirConditioner, M("3c:e1:a1:c5:df:c1", "Klima-Buero"), "Fujitsu General Wi-Fi adapter");
        Assert.Equal(DeviceType.Iot, M("00:1c:c2:e0:54:04", "Luefter-Bad"), "Dreo fan heater");
        Assert.Equal(DeviceType.Lamp, M("08:65:f0:a7:81:64", "X-Buero-Mitte"), "Zengge smart lamp");
        Assert.Equal(DeviceType.Iot, M("1c:69:20:5a:02:79", "X-Sense-Basis"), "X-Sense base station");
        Assert.Equal(DeviceType.Iot, M("7c:fa:80:42:ec:c2", ""), "Worx Landroid without name");
        Assert.Equal(DeviceType.FireTv, DeviceClassifier.Classify("", "Amazon-WZ", null, false, null, false), "wired Amazon device");
        Assert.Equal(DeviceType.AmazonDevice, DeviceClassifier.Classify("", "Amazon-WZ", null, false, null, true), "Amazon device via Wi-Fi");
        C(DeviceType.AirConditioner, "Espressif Inc.", "Klima-WZ");
        C(DeviceType.AirConditioner, "GD Midea Air-Conditioning Equipment Co.,Ltd.", "");
        C(DeviceType.Receiver, "Marusys", "duo2");
        C(DeviceType.Receiver, "Marusys", "ultimo4k");
        C(DeviceType.Receiver, "Impex-Sat GmbH&Co KG", "quad4k");
        C(DeviceType.Receiver, "Iffu", "quadbox");
        C(DeviceType.Receiver, "", "dm920");
        C(DeviceType.Computer, "", "pi-zero");
        C(DeviceType.MediaPlayer, "", "AV-Receiver-Yamaha");
    }

    public static void Vendors()
    {
        Assert.Equal("ROBERT BOSCH GmbH", VendorDb.Lookup("00:60:34:5f:92:ca"), "Bosch (entry with aligned columns)");
        Assert.Equal("Netgear", VendorDb.Lookup("bc:a5:11:60:c7:3c"), "Netgear GS308E");
        Assert.True(VendorDb.Lookup("00:17:32:00:00:01").Contains("\"RISSA\""), "escaped quotes");
        Assert.True(VendorDb.Lookup("00:71:47:12:34:56").Contains("Amazon"), "Amazon OUI");
        Assert.Equal("", VendorDb.Lookup("02:71:47:12:34:56"), "randomized MAC has no vendor");
    }

    public static void SsdpParse()
    {
        var h = Ssdp.ParseHeaders("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: http://192.168.75.30:80/desc.xml\r\nST: upnp:rootdevice\r\n\r\n");
        Assert.Equal("http://192.168.75.30:80/desc.xml", h["location"], "location header");
        var d = new SsdpDevice();
        Ssdp.ParseDescription("""
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0"><specVersion><major>1</major></specVersion>
              <device><deviceType>urn:schemas-upnp-org:device:Basic:1</deviceType><friendlyName>Switch-Router</friendlyName>
                <manufacturer>NETGEAR</manufacturer><modelName>GS308E</modelName><modelNumber>GS308E</modelNumber></device></root>
            """, d);
        Assert.Equal("Switch-Router", d.FriendlyName, "friendly name");
        Assert.Equal("GS308E", d.Model, "model without duplicate number");
        Assert.Equal("NETGEAR", d.Manufacturer, "manufacturer");
    }

    public static void RouterPicture()
    {
        var png = new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 1, 2, 3 };
        string Desc(string type, string icons) => $"""
            <?xml version="1.0"?>
            <root xmlns="urn:dslforum-org:device-1-0"><device><deviceType>{type}</deviceType><friendlyName>FRITZ!Box 7590</friendlyName>
              <manufacturer>FRITZ! GmbH</manufacturer><modelName>FRITZ!Box 7590</modelName><modelNumber>7590 - avm</modelNumber>
              <iconList>{icons}</iconList></device></root>
            """;
        string Icon(string mime, int size, string url) => $"<icon><mimetype>{mime}</mimetype><width>{size}</width><height>{size}</height><depth>24</depth><url>{url}</url></icon>";
        string all = Icon("image/png", 48, "/s.png") + Icon("image/jpeg", 120, "/b.jpg") + Icon("image/png", 120, "/b.png");
        const string igd = "urn:dslforum-org:device:InternetGatewayDevice:1";

        int port;
        using (var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)) { free.Start(); port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port; }
        using var web = new System.Net.HttpListener();
        web.Prefixes.Add($"http://127.0.0.1:{port}/");
        web.Start();
        var asked = new List<string>();
        _ = Task.Run(async () =>
        {
            while (web.IsListening)
            {
                System.Net.HttpListenerContext c;
                try { c = await web.GetContextAsync(); } catch (Exception) { return; }
                var p = c.Request.Url!.AbsolutePath;
                lock (asked) asked.Add(p);
                var body = p == "/tr64desc.xml" ? Encoding.UTF8.GetBytes(Desc(igd, all)) : p == "/b.png" ? png : null;
                if (body == null) c.Response.StatusCode = 404; else c.Response.OutputStream.Write(body);
                c.Response.Close();
            }
        });
        var found = new List<SsdpDevice>();
        // CI machines stall for seconds now and then
        Ssdp.CompleteRouters(found, new[] { "127.0.0.1" }, port: port, timeoutMs: 60000);
        Assert.Equal(1, found.Count, "asked directly");
        Assert.Equal("FRITZ!Box 7590", found[0].Model, "model"); Assert.True(found[0].IsRouter, "router");
        Assert.Equal(Convert.ToBase64String(png), found[0].Icon, "picture");
        Assert.True(!asked.Contains("/s.png") && !asked.Contains("/b.jpg"), "only the best picture");
        web.Stop();

        // a picture on another host is not fetched, and only pictures are accepted
        var foreign = new SsdpDevice { IPv4 = "192.168.75.2", Location = "http://192.168.75.2:49000/tr64desc.xml" };
        Ssdp.ParseDescription(Desc(igd, Icon("image/png", 120, "http://203.0.113.1/x.png")), foreign);
        Assert.True(Ssdp.BestIcon(foreign) == null, "picture of another host");
        Assert.True(!Ssdp.IsPicture(Encoding.ASCII.GetBytes("<html>no picture</html>")), "no picture");

        const string mac = "44:4e:6d:00:00:02";
        Assert.True(Ssdp.IsFritzVendor(VendorDb.Lookup(mac)), "vendor: " + VendorDb.Lookup(mac));
        found[0].IPv4 = "192.168.75.2";
        var data = new ScanData
        {
            Adapter = new AdapterInfo { Name = "Ethernet", Mac = "02:00:00:00:00:01", IPv4 = "192.168.75.60", Gateway = "192.168.75.1" },
            Neighbors = { new Neighbor { Mac = mac, IPv4 = "192.168.75.2" } }, Ssdp = found,
        };
        var n = ModelBuilder.Build(data).All.First(x => x.Mac == mac);
        Assert.Equal(DeviceType.Router, n.DeviceType, "type"); Assert.Equal("Src_Ssdp", n.Source, "source");
        Assert.True(n.Icon.Length > 0, "picture in the model");
        Assert.True(!CommandLine.ToJson(new ScanResult { Model = ModelBuilder.Build(data) }, 1, true).Contains(n.Icon), "no pictures in the export");
        Assert.Equal(DeviceType.Router, DeviceClassifier.Classify(new DeviceEvidence { Mac = mac, Vendor = VendorDb.Lookup(mac) }).Type, "by vendor alone");
    }

    public static void NsdpParse()
    {
        var found = new Dictionary<string, NsdpDevice>();
        var r = new List<byte> { 0x01, 0x02, 0, 0, 0, 0, 0, 0 };
        r.AddRange(new byte[] { 0xd8, 0x43, 0xae, 0x6e, 0x92, 0x5b });   // host
        r.AddRange(new byte[] { 0x38, 0x94, 0xed, 0x5a, 0x84, 0xbe });   // device
        r.AddRange(new byte[] { 0, 0, 0, 1 });
        r.AddRange(Encoding.ASCII.GetBytes("NSDP"));
        r.AddRange(new byte[4]);
        void Tlv(int t, byte[] v) { r.Add((byte)(t >> 8)); r.Add((byte)t); r.Add((byte)(v.Length >> 8)); r.Add((byte)v.Length); r.AddRange(v); }
        Tlv(0x0001, Encoding.ASCII.GetBytes("GS116Ev2"));
        Tlv(0x0003, Encoding.ASCII.GetBytes("Switch-Recv"));
        Tlv(0x0006, new byte[] { 192, 168, 75, 3 });
        Tlv(0x0C00, new byte[] { 1, 5, 0 });
        Tlv(0x0C00, new byte[] { 2, 0, 0 });
        r.AddRange(new byte[] { 0xFF, 0xFF, 0, 0 });
        Assert.Equal("38:94:ed:5a:84:be", Nsdp.ParseResponse(r.ToArray(), found), "device MAC");
        var d = found["38:94:ed:5a:84:be"];
        Assert.Equal("GS116Ev2", d.Model, "model");
        Assert.Equal("Switch-Recv", d.Name, "name");
        Assert.Equal("192.168.75.3", d.IPv4, "ip");
        Assert.Equal("1:1G 2:-", string.Join(" ", d.Ports), "ports");
        var req = Nsdp.BuildReadRequest(new byte[6], new byte[6], new ushort[] { 0x0001 });
        Assert.Equal("NSDP", Encoding.ASCII.GetString(req, 24, 4), "signature");
    }

    public static void MdnsModels()
    {
        MdnsHost H(string ip, string host, params (string Type, string Txt)[] svc)
        {
            var h = new MdnsHost { IPv4 = ip, HostName = host };
            foreach (var (type, txt) in svc)
            {
                var s = new MdnsService { Type = type + ".local", Instance = "x." + type + ".local" };
                foreach (var kv in txt.Split(';', StringSplitOptions.RemoveEmptyEntries)) { var p = kv.Split('='); s.Txt[p[0]] = p.Length > 1 ? p[1] : ""; }
                h.Services.Add(s);
            }
            return h;
        }
        var samba = H("192.168.75.11", "abc.local", ("_smb._tcp", ""), ("_device-info._tcp", "model=MacSamba"), ("_home-assistant._tcp", ""));
        Assert.Equal("Home Assistant", samba.Model(), "MacSamba ignored, Home Assistant shown");
        var yamaha = H("192.168.75.24", "Yamaha.local", ("_raop._tcp", "md=0,1,2"), ("_spotify-connect._tcp", ""));
        Assert.Equal(null, yamaha.Model(), "AirPlay md is not a model");
        Assert.Equal(DeviceType.MediaPlayer, DeviceClassifier.Classify("", "Yamaha", yamaha, false), "Yamaha");
        var lg = H("192.168.75.20", "LGwebOSTV.local", ("_hap._tcp", ""), ("_airplay._tcp", "model=WEBOS"));
        Assert.Equal(DeviceType.Tv, DeviceClassifier.Classify("", "", lg, false), "LG TV with HomeKit");
        var echo = H("192.168.75.28", "Android-2.local", ("_spotify-connect._tcp", ""), ("_matter._tcp", ""));
        Assert.Equal(DeviceType.EchoDot, DeviceClassifier.Classify("", "", echo, false), "Echo via Spotify+Matter");
        var none = H("192.168.75.230", "none.local", ("_spotify-connect._tcp", ""), ("_matter._tcp", ""));
        Assert.Equal(DeviceType.EchoDot, DeviceClassifier.Classify("Amazon Technologies Inc.", "", none, false), "Echo none.local");
        var pilot = H("192.168.75.243", "HomePilot.local", ("_homepilot._tcp", ""));
        Assert.Equal(DeviceType.Iot, DeviceClassifier.Classify("", "", pilot, false), "HomePilot");
        var matter = H("192.168.75.238", "446A5812394D.local", ("_matter._tcp", ""));
        Assert.Equal(DeviceType.Iot, DeviceClassifier.Classify("", "", matter, false), "Matter device");
        var ha = H("192.168.75.10", "himbeere.local", ("_smb._tcp", ""), ("_home-assistant._tcp", ""), ("_matter._tcp", ""));
        Assert.Equal(DeviceType.Computer, DeviceClassifier.Classify("Raspberry Pi Trading Ltd", "himbeere", ha, false), "Home Assistant host");
    }

    public static void Localization()
    {
        foreach (var (key, v) in L.Table)
        {
            Assert.Equal(4, v.Length, "languages for " + key);
            Assert.True(v.All(s => !string.IsNullOrWhiteSpace(s)), "empty translation for " + key);
        }
        foreach (var dt in Enum.GetValues<DeviceType>()) Assert.True(L.Table.ContainsKey("DT_" + dt), "device type name " + dt);
        L.SetLanguage("fr");
        Assert.Equal("Paramètres", L.T("SettingsTitle"), "French");
        L.SetLanguage("es");
        Assert.Equal("Configuración", L.T("SettingsTitle"), "Spanish");
        L.SetLanguage("en");
    }
}
