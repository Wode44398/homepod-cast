using System.Buffers.Binary;
using System.Net;
using HomePodCast.App.Contracts;
using HomePodCast.App.Services;
using HomePodCast.Audio.Capture;

namespace HomePodCast.App.Discovery.Tests;

public class CalibrationTests
{
    private static readonly NetworkProbeResult Wired = new(4, 0, true);
    private static readonly DiscoveredDevice Device = new("stable", "home", "model", IPAddress.Loopback,
        7000, AirPlayGeneration.AirPlay2, false, false, "v1");

    [Theory]
    [InlineData(-153, -152)]
    [InlineData(-208, -208)]
    [InlineData(-112, -112)]
    [InlineData(-39, -32)]
    [InlineData(27, 32)]
    [InlineData(120, 120)]
    public async Task SearchUsesSuccessfulPointAndRechecksIt(int limit, int expected)
    {
        var steps = new List<(int ms, int count)>();
        int? result = await LatencyScan.SearchAsync((ms, n, reference) =>
        {
            steps.Add((ms, n));
            return Task.FromResult(new AcousticEvidence(ms < limit ? 0 : n, n, 315));
        });
        Assert.Equal(expected, result);
        Assert.Equal((expected, 12), steps[^1]);
        Assert.InRange(steps.Count, 3, 15);
    }

    [Fact]
    public async Task UnstableBoundaryNeedsLongerConfirmationAndSilenceNeverPasses()
    {
        int? result = await LatencyScan.SearchAsync((ms, n, _) =>
            Task.FromResult(new AcousticEvidence(ms >= (n == 12 ? -120 : -152) ? n : 0, n, 315)));
        Assert.Equal(-120, result);
        Assert.Null(await LatencyScan.SearchAsync((_, _, _) => Task.FromResult(default(AcousticEvidence))));
        Assert.Null(await LatencyScan.SearchAsync((_, n, _) =>
            Task.FromResult(new AcousticEvidence(n == 12 ? 0 : n, n, 300))));
    }

    [Fact]
    public async Task FixedDirectSoundDoesNotTrackChangingLead()
    {
        int? found = await LatencyScan.SearchAsync((lead, count, reference) =>
        {
            var sent = Enumerable.Range(0, count).Select(i => i * 400d + i * i * 3).ToArray();
            var fixedSound = sent.Select(t => (int)t + 220).ToList();
            return Task.FromResult(AcousticTrial.Match(sent.Select(t => t + lead).ToArray(), fixedSound, reference));
        });
        Assert.Null(found);
    }

    private static readonly double[] Schedule = [550,1330,1860,2750,3550,4150,4810,5610,6240,6880,7760,8490];

    [Theory]
    [InlineData(195, 0, true)]
    [InlineData(1020, 0, true)]
    [InlineData(195, 5, false)]
    [InlineData(195, 12, false)]
    public void MatchesRandomSequenceWithMissingAndLongDelays(int lag, int lost, bool success)
    {
        var data = new float[48000 * 10];
        var rng = new Random(123);
        foreach (int onset in Schedule.SkipLast(lost).Select(t => (int)t))
            for (int i = 0; i < 88 * 48; i++)
                data[(onset + lag) * 48 + i] = (float)((rng.NextDouble() * 2 - 1) * .05);
        var evidence = AcousticTrial.Analyze(data, Schedule, null);
        Assert.Equal(success, evidence.Passed);
        if (success) Assert.InRange(evidence.Offset, lag - 2, lag + 2);
        if (lost == 5) Assert.Equal((7, 12), (evidence.Heard, evidence.Sent));
    }

    [Fact]
    public void RejectsInterruptedBodiesAndHighNoise()
    {
        var data = new float[48000 * 10];
        foreach (int onset in Schedule.Select(t => (int)t))
        {
            Array.Fill(data, .03f, (onset + 300) * 48, 88 * 48);
            Array.Clear(data, (onset + 324) * 48, 16 * 48);
        }
        Assert.False(AcousticTrial.Analyze(data, Schedule, null).Passed);
        Array.Fill(data, .1f);
        Assert.False(AcousticTrial.Analyze(data, Schedule, null).Passed);
    }

    [Fact]
    public void GeneratedSignalIsBoundedAndRoundTripsThroughPacketAndMicCode()
    {
        var trial = new AcousticTrial(12, new Random(7));
        byte[] packet = new byte[1408];
        var received = new float[48000 * 8];
        const int lag = 315, lead = -120;
        for (int i = 0; i < 900; i++)
        {
            trial.FillAt(packet, (long)Math.Round(lead * 44.1), 1000 + i * 352 / 44.1);
            for (int f = 0; f < 352; f++)
            {
                int sample = BinaryPrimitives.ReadInt16BigEndian(packet.AsSpan(f * 4));
                Assert.InRange(sample, -2600, 2600);
                int pos = (int)((i * 352 + f) * 48000d / 44100) + (lag + lead) * 48;
                received[pos] = sample / 32768f;
            }
        }
        Assert.True(trial.Sent);
        trial.Record(received, new CapturedAudioInfo { Qpc100ns = 10000000 });
        var evidence = trial.Assess(null);
        Assert.True(evidence.Passed);
        Assert.InRange(evidence.Offset, 313, 321);
        Assert.False(trial.Assess(410).Passed);
    }

    [Fact]
    public void NetworkAndCaptureAffectAllFiveTiers()
    {
        var clean = LatencyPlan.Combine(-152, 85, Wired, 4, 3, 0, 0);
        var loaded = LatencyPlan.Combine(-152, 85, new(35, 4, false), 70, 20, 4, 1);
        var unknown = LatencyPlan.Combine(null, null, new(double.NaN, double.NaN, false), 0, 0, 0, 0);
        Assert.True(clean.Acoustic);
        Assert.False(unknown.Acoustic);
        Assert.True(unknown.Resolve(-5513) > 0);
        foreach (var p in LatencyPresets.All)
            Assert.True(loaded.Resolve(p.Frames) > clean.Resolve(p.Frames));
        foreach (var plan in new[] { clean, loaded, unknown, new LatencyPlan(false, 320, 240, DateTimeOffset.UtcNow) })
        {
            var frames = LatencyPresets.All.Select(p => plan.Resolve(p.Frames, 160)).ToArray();
            Assert.True(frames.Zip(frames.Skip(1)).All(pair => pair.First < pair.Second));
            Assert.InRange(frames.Last(), 0, 88200);
            Assert.Equal(12345, plan.Resolve(12345));
        }
    }

    [Fact]
    public void NeedsSustainedPressureAndLongerRecovery()
    {
        var g = new LiveGuard();
        Assert.Equal(0, g.Update(true));
        Assert.Equal(0, g.Update(false));
        Assert.Equal(0, g.Update(true));
        Assert.Equal(32, g.Update(true));
        for (int i = 0; i < 5; i++) Assert.Equal(32, g.Update(false));
        Assert.Equal(16, g.Update(false));
        for (int i = 0; i < 40; i++) g.Update(true);
        Assert.Equal(160, g.ExtraMs);
        for (int i = 0; i < 100; i++) g.Update(false);
        Assert.Equal(0, g.ExtraMs);
    }

    [Fact]
    public void CacheIsIsolatedAndInvalidDataIsIgnored()
    {
        static string Key(DiscoveredDevice d, string route = "net", string endpoint = "ep", int rate = 48000)
            => LatencyProfiles.Fingerprint(d, AudioSourceKind.SystemMix, endpoint, "loopback", rate, route);
        string key = Key(Device);
        Assert.NotEqual(key, Key(Device with { Id = "other" }));
        Assert.NotEqual(key, Key(Device with { Firmware = "v2" }));
        Assert.NotEqual(key, Key(Device, "other"));
        Assert.NotEqual(key, Key(Device, endpoint: "hdmi"));
        Assert.NotEqual(key, Key(Device, rate: 44100));
        Assert.Equal(key, Key(Device with { Name = "renamed" }));
        var dir = Directory.CreateTempSubdirectory("calibration-tests-");
        try
        {
            var store = new LatencyProfiles(dir.FullName);
            var plan = LatencyPlan.Combine(-136, 87, Wired, 5, 4, 0, 0);
            Assert.True(store.Save(key, plan));
            Assert.Equal(plan, store.Load(key));
            Assert.False(store.Save(key, plan with { FloorMs = -999 }));
            Assert.False(store.Save(key, plan with { Created = DateTimeOffset.UtcNow.AddDays(-40) }));
            File.WriteAllText(Path.Combine(dir.FullName, key + ".json"), "broken");
            Assert.Null(store.Load(key));
            Assert.True(store.Save(key, null));
            Assert.Null(store.Load(key));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LiveTargetsFollowAllFivePresetsAndNeverLeakIntoOtherRoutes()
    {
        string route = "route-a";
        long time = 1000;
        int pressure = 0;
        DiagnosticsSnapshot Read() => new DiagnosticsSnapshot() with
        {
            PacketsSent = time, RetransmitRequests = pressure, Elapsed = TimeSpan.FromMilliseconds(time)
        };
        var dir = Directory.CreateTempSubdirectory("profile-tests-");
        try
        {
            var profiles = new LatencyProfiles(dir.FullName);
            var plan = LatencyPlan.Combine(-136, 85, Wired, 5, 6, 0, 0);
            Assert.True(profiles.Save(route, plan));
            RecentGuard? prior = null;
            foreach (var item in LatencyPresets.All)
            {
                var t = new LatencyTuning(() => route, item.Frames, 0, Read, null, prior, profiles);
                Assert.Equal(plan.Resolve(item.Frames, prior?.Milliseconds ?? 0), t.Target);
                if (prior == null)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        time += 10000;
                        pressure += 5;
                        t.Tick(time);
                    }
                }
                Assert.Equal(plan.Resolve(item.Frames, 32), t.Target);
                Assert.Equal(t.View.Resolve(item.Frames), t.Target);
                prior = t.Close();
            }
            var switched = new LatencyTuning(() => route, -3308, 0, Read, null, prior, profiles);
            route = "route-b";
            switched.Tick(time + 10000);
            Assert.Null(switched.View.Plan);
            Assert.Equal(-3308, switched.Target);
            route = "route-a";
            switched.Tick(time + 20000);
            Assert.Equal(plan.Resolve(-3308), switched.Target);
            switched.Reset();
            Assert.Null(profiles.Load(route));
            Assert.Equal(-3308, switched.Target);
        }
        finally { dir.Delete(true); }
    }

    private sealed class NoPing : INetworkProbe
    {
        public Task<NetworkProbeResult> ProbeAsync(DiscoveredDevice device, CancellationToken ct = default)
            => Task.FromResult(new NetworkProbeResult(double.NaN, double.NaN, false));
    }

    [Fact]
    public async Task SilentFallbackUsesRealStreamCountersAndNoTestAudio()
    {
        long packets = 0;
        DiagnosticsSnapshot Read() => new DiagnosticsSnapshot() with
        {
            PacketsSent = packets += 6, EstimatedLatencyMs = 270, RtspRoundTripMs = 10
        };
        var scan = new LatencyScan(Read, null, CancellationToken.None, new NoPing());
        for (int i = 0; i < 1000; i++) scan.ObserveRaw(i < 15 ? 38 : 4);
        Assert.Equal(38, scan.RawP99());
        var result = await scan.Run(Device, 85, false, null);
        Assert.False(scan.BlockingAudio);
        Assert.Null(scan.TargetFrames);
        Assert.False(result.Acoustic);
        Assert.True(result.ReserveMs >= 140);
        Assert.True(packets > 200);
    }

    [Fact]
    public async Task CancelledScanNeverTouchesOtherDevicesOrCommits()
    {
        var t = new LatencyTuning(() => null, -3308, 0, () => default, null);
        var task = t.Calibrate(Device, 85, false, null);
        t.Close();
        await task;
        Assert.False(t.View.Running);
        Assert.Null(t.View.Plan);
        Assert.Equal(-3308, t.Target);
    }
}
