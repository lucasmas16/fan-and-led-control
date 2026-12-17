using System.Text.Json;
using FanLed.Control;
using FanLed.Domain;
using Xunit;

namespace FanLed.Engine.Tests;

public class SensorFeedTests
{
    [Fact]
    public void Feed_round_trips_through_the_pipe_json()
    {
        var now = DateTimeOffset.UtcNow;
        var feed = new SensorFeed(now, "1.4.0",
            [new SensorDescriptor("/amdcpu/0/temperature/2", "/amdcpu/0", "lhm", "AMD Ryzen 5 9600X", "Core (Tctl/Tdie)", SensorKind.Temperature, "°C", TimeSpan.FromSeconds(1))],
            [new SensorSample("/amdcpu/0/temperature/2", 56.4, now, TimeSpan.FromSeconds(123), SensorQuality.Valid, 7)],
            [new FeedProvider("lhm", "LibreHardwareMonitor", "Ready", "66 sensores")]);
        var back = JsonSerializer.Deserialize<SensorFeed>(JsonSerializer.Serialize(feed, ControlProtocol.Json), ControlProtocol.Json)!;
        Assert.Equal(feed.Descriptors[0], back.Descriptors[0]);
        Assert.Equal(feed.Samples[0], back.Samples[0]);
        Assert.Equal("Ready", back.Providers[0].State);
    }

    [Fact]
    public void Old_service_status_is_not_mistaken_for_a_feed()
    {
        var status = new ControlServiceStatus(1, "1.3.2", DateTimeOffset.Now, null, true, ["lateral"], "Equilibrado", 56, "ok", []);
        var asFeed = JsonSerializer.Deserialize<SensorFeed>(JsonSerializer.Serialize(status, ControlProtocol.Json), ControlProtocol.Json);
        Assert.True(asFeed?.Descriptors is null || asFeed.Samples is null);
    }
}
