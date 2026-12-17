using Microsoft.Win32;

namespace FanLed.Hardware.Lhm;

/// <summary>
/// O LHM 0.9.6 só usa o driver PawnIO quando encontra a instalação oficial em
/// HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO. Cópias embutidas por outros
/// aplicativos (ex.: Flydigi Space Station) registram o serviço, mas não são reconhecidas.
/// </summary>
public static class PawnIoDiagnostics
{
    public sealed record Result(bool OfficialInstalled, string? Version, string? ServiceImagePath, bool ServiceFileExists, string Summary);

    public static Result Inspect()
    {
        string? version = null;
        bool official = false;
        string? image = null;
        bool fileExists = false;
        try
        {
            using var un = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
            if (un is not null) { official = true; version = un.GetValue("DisplayVersion") as string; }
            using var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            image = svc?.GetValue("ImagePath") as string;
            if (image is not null)
            {
                var path = image.Replace(@"\??\", "").Replace(@"\SystemRoot\", Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\");
                fileExists = File.Exists(path);
            }
        }
        catch { /* diagnóstico é best-effort */ }

        string summary = (official, image, fileExists) switch
        {
            (true, _, _) => $"PawnIO oficial instalado ({version ?? "versão desconhecida"}).",
            (false, null, _) => "PawnIO não instalado: instale o PawnIO oficial (pawnio.eu / winget namazso.PawnIO) para ler CPU, VRM, RAM e RPM.",
            (false, not null, false) => $"Serviço PawnIO órfão (aponta para arquivo inexistente: {image}). Instale o PawnIO oficial (winget namazso.PawnIO).",
            (false, not null, true) => $"PawnIO de terceiro ({image}) não é reconhecido pelo LHM. Instale o PawnIO oficial (winget namazso.PawnIO).",
        };
        return new Result(official, version, image, fileExists, summary);
    }
}
