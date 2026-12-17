using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace FanLed.Desktop.Services;

/// <summary>
/// Inicialização elevada sem prompt do UAC a cada logon: tarefa do Agendador ("executar com privilégios mais altos")
/// disparada no logon do usuário atual. A chave Run do HKCU não serve para isso, porque o Windows não eleva
/// programas iniciados por ela, e sem elevação o LHM não lê CPU, placa e RAM.
/// Criar ou remover a tarefa exige que o app já esteja elevado.
/// </summary>
public static class ElevatedStartup
{
    public const string TaskName = "FanLedControl (elevado)";

    public static bool IsInstalled() => Run($"/Query /TN \"{TaskName}\"", out _) == 0;

    /// <summary>Caminho do executável registrado na tarefa (null se não houver tarefa).</summary>
    public static string? RegisteredPath()
    {
        if (Run($"/Query /TN \"{TaskName}\" /XML", out var xml) != 0) return null;
        var start = xml.IndexOf("<Command>", StringComparison.Ordinal);
        var end = xml.IndexOf("</Command>", StringComparison.Ordinal);
        return start >= 0 && end > start ? SecurityElement.FromString($"<c>{xml[(start + 9)..end]}</c>")?.Text : null;
    }

    public static string Install(string exePath)
    {
        var user = WindowsIdentity.GetCurrent().Name;
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Inicia o Fan &amp; LED Control elevado no logon (somente leitura de sensores; nenhum comando ao hardware).</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <Delay>PT10S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(exePath)}</Command>
                  <Arguments>--autostart</Arguments>
                  <WorkingDirectory>{SecurityElement.Escape(Path.GetDirectoryName(exePath) ?? "")}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), $"fanled-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(file, xml, Encoding.Unicode);
            if (Run($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", out var output) != 0)
                throw new InvalidOperationException("Agendador de Tarefas recusou a criação: " + output.Trim());
            return $"Tarefa \"{TaskName}\" criada: inicia elevado no logon de {user}.";
        }
        finally { try { File.Delete(file); } catch { } }
    }

    public static void Remove()
    {
        if (!IsInstalled()) return;
        if (Run($"/Delete /TN \"{TaskName}\" /F", out var output) != 0)
            throw new InvalidOperationException("Agendador de Tarefas recusou a remoção: " + output.Trim());
    }

    private static int Run(string args, out string output)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } output = "tempo esgotado"; return -1; }
        output = stdout.Result + stderr.Result;
        return p.ExitCode;
    }
}
