using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using FanLed.Control;
using FanLed.Storage;

namespace FanLed.Desktop.Services;

/// <summary>Cliente do pipe do serviço de controle. Sem serviço instalado, devolve null (o app continua só observando).</summary>
public static class ControlClient
{
    public static ControlServiceStatus? Send(ControlRequestKind command, int timeoutMs = 600)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", ControlProtocol.PipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(timeoutMs);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            writer.WriteLine(JsonSerializer.Serialize(new ControlRequest(command), ControlProtocol.Json));
            var line = reader.ReadLine();
            return line is null ? null : JsonSerializer.Deserialize<ControlServiceStatus>(line, ControlProtocol.Json);
        }
        catch { return null; }
    }

    public static string ConfigPath => Path.Combine(AppPaths.Root, ControlConfig.FileName);

    public static ControlConfig LoadConfig()
    {
        try { return File.Exists(ConfigPath) ? JsonSerializer.Deserialize<ControlConfig>(File.ReadAllText(ConfigPath), Json.Options) ?? new() : new(); }
        catch { return new ControlConfig(); }
    }

    public static void SaveConfig(ControlConfig config) => Json.WriteAtomic(ConfigPath, config);
}
