using Microsoft.Win32;

namespace FanLed.Desktop.Services;

/// <summary>Identificação da máquina e inicialização com o Windows (somente o próprio app, HKCU).</summary>
public static class MachineInfo
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "FanLedControl";

    /// <summary>Modelo da placa-mãe via SMBIOS (sem elevação), ex.: "X870E AORUS MASTER".</summary>
    public static string? Board { get; } = ReadBoard();

    private static string? ReadBoard()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return (k?.GetValue("BaseBoardProduct") as string)?.Trim();
        }
        catch { return null; }
    }

    /// <summary>Inicia com o Windows (sessão do usuário). Sem elevação: CPU/placa/RAM exigem "Reiniciar como administrador".</summary>
    public static bool StartWithWindows
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(RunValue) is string;
            }
            catch { return false; }
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue(RunValue, throwOnMissingValue: false);
        }
    }
}
