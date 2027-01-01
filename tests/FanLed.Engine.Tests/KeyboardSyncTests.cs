using System.Collections.Concurrent;
using System.Diagnostics;
using FanLed.Control;
using FanLed.Domain;
using Xunit;

namespace FanLed.Engine.Tests;

public class KeyboardSyncTests
{
    private sealed class FakeKeyboard : ILightOutput, IDisposable
    {
        public ConcurrentQueue<string> Calls { get; } = new();
        public volatile bool Fail;
        public ManualResetEventSlim? Block;
        public bool Disposed;
        private void Do(string call)
        {
            Block?.Wait();
            if (Fail) throw new IOException("teclado não encontrado");
            Calls.Enqueue(call);
        }
        public void TakeControl() => Do("take");
        public void Reassert() => Do("reassert");
        public void SetColor(Rgb c) => Do($"color {c.R},{c.G},{c.B}");
        public void Release() => Do("release");
        public void Dispose() => Disposed = true;
    }

    private static readonly Rgb Red = new(200, 0, 0), Blue = new(0, 0, 200);
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    private static (KeyboardSync sync, FakeKeyboard kb, List<string> log) Create(bool held = false)
    {
        var kb = new FakeKeyboard();
        var log = new List<string>();
        return (new KeyboardSync(kb, log.Add, held), kb, log);
    }

    private static void WaitFor(Func<bool> condition)
    {
        var w = Stopwatch.StartNew();
        while (!condition()) { Assert.True(w.Elapsed < S(10), "tempo esgotado"); Thread.Sleep(5); }
    }

    [Fact]
    public void Off_never_writes()
    {
        var (sync, kb, _) = Create();
        sync.Step(S(0), null, reassert: true);
        Assert.Empty(kb.Calls);
    }

    [Fact]
    public void Repeated_color_is_only_resent_after_the_refresh_interval()
    {
        var (sync, kb, _) = Create();
        for (int t = 0; t <= 10; t++) sync.Step(S(t), Red, false);
        sync.Step(S(11), Blue, false);
        Assert.Equal(["take", "color 200,0,0", "color 200,0,0", "color 0,0,200"], kb.Calls);
    }

    [Fact]
    public void Reassert_takes_over_again_and_resends_the_color()
    {
        var (sync, kb, _) = Create();
        sync.Step(S(0), Red, false);
        sync.Step(S(1), Red, true);
        Assert.Equal(["take", "color 200,0,0", "reassert", "color 200,0,0"], kb.Calls);
    }

    [Fact]
    public void Missing_keyboard_retries_slowly_logs_once_and_comes_back()
    {
        var (sync, kb, log) = Create();
        kb.Fail = true;
        for (int t = 0; t < 100; t++) sync.Step(S(t), Red, false);
        Assert.Single(log);
        Assert.Contains("sem resposta", sync.Message);
        kb.Fail = false;
        sync.Step(S(125), Red, false);
        Assert.Equal(["take", "color 200,0,0"], kb.Calls);
        Assert.Equal("com a cor do gabinete", sync.Message);
    }

    [Fact]
    public void Turning_off_releases_once_even_after_a_failure()
    {
        var (sync, kb, _) = Create();
        sync.Step(S(0), Red, false);
        kb.Fail = true;
        sync.Step(S(1), Blue, false);
        sync.Step(S(2), null, false);          // devolução falha
        kb.Fail = false;
        sync.Step(S(3), null, false);          // ainda no intervalo
        Assert.DoesNotContain("release", kb.Calls);
        sync.Step(S(33), null, false);
        sync.Step(S(34), null, false);
        Assert.Single(kb.Calls, "release");
        Assert.False(sync.Holding);
    }

    [Fact]
    public void Release_gives_up_after_the_limit()
    {
        var (sync, kb, _) = Create(held: true);
        kb.Fail = true;
        for (int i = 0; i < KeyboardSync.MaxReleaseAttempts; i++) sync.Step(S(i * 31), null, false);
        Assert.False(sync.Holding);
    }

    [Fact]
    public void Killed_previous_run_is_released_even_with_sync_off()
    {
        var kb = new FakeKeyboard();
        using var worker = new KeyboardWorker(kb, _ => { }, heldBefore: true);
        worker.Configure(enabled: false, brightness: 1);
        WaitFor(() => kb.Calls.Contains("release"));
    }

    [Fact]
    public void Stuck_keyboard_never_blocks_the_caller_and_only_the_latest_color_goes_out()
    {
        using var block = new ManualResetEventSlim(false);
        var kb = new FakeKeyboard { Block = block };
        using var worker = new KeyboardWorker(kb, _ => { });
        var w = Stopwatch.StartNew();
        worker.Configure(true, 1);
        for (int i = 0; i < 100; i++) worker.SetColor(new Rgb((byte)i, 0, 0));
        worker.Reassert();
        Assert.True(w.Elapsed < S(1), $"bloqueou {w.ElapsedMilliseconds} ms");
        block.Set();
        WaitFor(() => kb.Calls.Contains("color 99,0,0"));
        Assert.True(kb.Calls.Count(c => c.StartsWith("color")) <= 3);
    }

    [Fact]
    public void Brightness_scales_the_color_and_dispose_releases_then_can_restart()
    {
        var kb = new FakeKeyboard();
        var worker = new KeyboardWorker(kb, _ => { });
        worker.Configure(true, 0.5);
        worker.SetColor(Red);
        WaitFor(() => kb.Calls.Contains("color 100,0,0"));
        worker.Dispose();
        Assert.Equal("release", kb.Calls.Last());
        Assert.True(kb.Disposed);

        worker.Configure(true, 1);             // retomada da suspensão reaproveita o mesmo objeto
        worker.SetColor(Blue);
        WaitFor(() => kb.Calls.Contains("color 0,0,200"));
        worker.Dispose();
    }

    [Fact]
    public void Old_control_json_keeps_the_keyboard_off_at_full_brightness()
    {
        var cfg = System.Text.Json.JsonSerializer.Deserialize<ControlConfig>("""{"Enabled":true,"LightingEnabled":true}""")!;
        Assert.False(cfg.KeyboardEnabled);
        Assert.Equal(1, cfg.KeyboardBrightness);
    }
}
