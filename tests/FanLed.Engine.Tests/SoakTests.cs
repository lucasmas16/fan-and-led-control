using FanLed.Control;
using Xunit;

namespace FanLed.Engine.Tests;

public class SoakTests
{
    private static ChannelStatus Lat(ChannelState state, double? cmd, double? rpm) =>
        new("/lpc/it8696e/0/control/1", "SYS_FAN1 (hub EZ120)", "lateral", state, cmd, cmd, rpm, "");

    private static ChannelStatus Fw(string header) =>
        new("/x", header, "base", ChannelState.Firmware, null, null, 1400, "firmware no controle");

    [Fact]
    public void Recorder_flushes_one_minute_with_system_line_and_only_active_channels()
    {
        var rec = new SoakRecorder();
        var t = new DateTime(2026, 12, 4, 20, 0, 0);
        for (int i = 0; i < 60; i++)
            Assert.Empty(rec.Add(t.AddSeconds(i), 55 + i % 3, [Lat(ChannelState.Controlled, 40 + i % 2, 1060 + i), Fw("SYS_FAN2")]));

        var lines = rec.Add(t.AddMinutes(1), 56, [Lat(ChannelState.Controlled, 41, 1070), Fw("SYS_FAN2")]);
        Assert.Equal(2, lines.Count);
        Assert.Equal("2026-12-04 20:00;_sistema;;60;;;;;;;;57;56", lines[0]);
        Assert.StartsWith("2026-12-04 20:00;SYS_FAN1 (hub EZ120);lateral;60;60;0;40;41;1060;", lines[1]);
        Assert.DoesNotContain(lines, l => l.Contains("SYS_FAN2"));
    }

    [Fact]
    public void Recorder_keeps_channel_that_faulted_during_the_minute()
    {
        var rec = new SoakRecorder();
        var t = new DateTime(2026, 12, 4, 20, 0, 0);
        rec.Add(t, 60, [Lat(ChannelState.Controlled, 45, 1150)]);
        rec.Add(t.AddSeconds(1), 60, [Lat(ChannelState.Faulted, null, 404)]);
        rec.Add(t.AddSeconds(2), 60, [Lat(ChannelState.Firmware, null, 404)]);
        var lines = rec.Flush();
        Assert.Contains(lines, l => l.StartsWith("2026-12-04 20:00;SYS_FAN1 (hub EZ120);lateral;3;1;1;45;45;404;"));
        Assert.Empty(rec.Flush());
    }

    [Fact]
    public void Report_summarizes_coverage_channels_and_counts_only_unplanned_releases_as_faults()
    {
        var from = new DateTime(2026, 12, 4, 20, 0, 0);
        var to = from.AddMinutes(10);
        var csv = new List<string> { SoakRecorder.Header };
        for (int m = 0; m < 10; m++)
        {
            if (m is 4 or 5 or 6) continue; // serviço fora do ar por 3 min
            var ts = from.AddMinutes(m).ToString("yyyy-MM-dd HH:mm");
            csv.Add($"{ts};_sistema;;60;;;;;;;;{60 + m};58");
            csv.Add($"{ts};SYS_FAN1 (hub EZ120);lateral;60;60;0;40;{42 + m};1050;1070;{1090 + m};;");
        }
        var log = new[]
        {
            "2026-12-04 20:03:59 SYS_FAN1 (hub EZ120): devolvido ao firmware (serviço encerrado)",
            "2026-12-04 20:07:00 Serviço iniciado (Windows, dados em X)",
            "2026-12-04 20:08:10 SYS_FAN1 (hub EZ120): devolvido ao firmware (outro programa reescreveu o canal)",
            "2026-12-04 20:08:11 Programa de ventoinha aberto: GCC (pode reescrever os canais controlados)",
            "2026-12-04 19:00:00 Serviço iniciado (fora do período)",
        };

        var text = SoakReport.Build(csv, log, from, to);

        Assert.Contains("Serviço com ciclos em 7 de 10 minutos (70 %)", text);
        Assert.Contains("Maior lacuna: 3 min a partir de 04/12 20:04", text);
        Assert.Contains("CPU (Tctl/Tdie): média 58,0 °C, máxima 69,0 °C.".Replace(",", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator), text);
        Assert.Contains("Inícios do serviço: 1 · encerramentos: 0", text);
        Assert.Contains("SYS_FAN1 (hub EZ120) (lateral): controlado 7 min, em falha 0 min; duty 40–51 %; RPM mín 1050, médio 1070, máx 1099", text);
        Assert.Contains("Devoluções por falha: 1", text);
        Assert.Contains("outro programa reescreveu o canal", text);
        Assert.Contains("GCC", text);
        Assert.Contains("Resultado: ATENÇÃO", text);
    }

    [Fact]
    public void Report_without_faults_says_so()
    {
        var from = new DateTime(2026, 12, 4, 20, 0, 0);
        var csv = new[] { $"{from:yyyy-MM-dd HH:mm};_sistema;;60;;;;;;;;60;58", $"{from:yyyy-MM-dd HH:mm};SYS_FAN1 (hub EZ120);lateral;60;60;0;40;41;1050;1060;1070;;" };
        var log = new[] { "2026-12-04 20:00:30 SYS_FAN1 (hub EZ120): devolvido ao firmware (suspensão)" };
        var text = SoakReport.Build(csv, log, from, from);
        Assert.Contains("Devoluções por falha: nenhuma.", text);
        Assert.Contains("Resultado: sem falhas no período.", text);
    }

    [Theory]
    [InlineData("(pedido pelo app)", true)]
    [InlineData("(retomada: reabrindo o hardware)", true)]
    [InlineData("(controle desligado para este canal)", true)]
    [InlineData("(ventoinha parada (120 RPM com 40 %))", false)]
    [InlineData("(sem decisão recente do motor)", false)]
    public void Planned_release_classification(string reason, bool planned) =>
        Assert.Equal(planned, SoakReport.IsPlannedRelease("SYS_FAN1: devolvido ao firmware " + reason));

    [Fact]
    public void Detects_known_fan_writers_case_insensitively()
    {
        Assert.Equal(["GCC"], FanSoftware.Detect(["explorer", "gcc", "GCC", "MSI.CentralServer"]));
        Assert.Empty(FanSoftware.Detect(["explorer", "EasyTuneEngineService"]));
    }
}

public class SoakReportPeriodTests
{
    [Fact]
    public void Period_starts_at_first_minute_with_data()
    {
        var first = new DateTime(2026, 12, 4, 19, 47, 0);
        var csv = new[] { $"{first:yyyy-MM-dd HH:mm};_sistema;;60;;;;;;;;60;58", $"{first.AddMinutes(1):yyyy-MM-dd HH:mm};_sistema;;60;;;;;;;;60;58" };
        var log = new[]
        {
            "2026-12-04 19:04:34 SYS_FAN1 (hub EZ120): devolvido ao firmware (outro programa reescreveu o canal)",
            "2026-12-04 19:04:35 SYS_FAN1 (hub EZ120): devolvido ao firmware (serviço reiniciando o hardware)",
        };
        var text = SoakReport.Build(csv, log, first.AddHours(-24), first.AddMinutes(2));
        Assert.Contains("só existem a partir de 04/12 19:47", text);
        Assert.Contains("Serviço com ciclos em 2 de 2 minutos (100 %)", text);
        Assert.Contains("Devoluções por falha: nenhuma.", text);
        Assert.True(SoakReport.IsPlannedRelease("x: devolvido ao firmware (serviço reiniciando o hardware)"));
    }
}
