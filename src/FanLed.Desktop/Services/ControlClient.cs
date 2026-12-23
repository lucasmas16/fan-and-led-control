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
    private const int ReplyTimeoutMs = 3000;

    public static ControlServiceStatus? Send(ControlRequestKind command, int timeoutMs = 600) =>
        Exchange<ControlServiceStatus>(new ControlRequest(command), timeoutMs);

    /// <summary>Um pedido e uma resposta. Tem limite de tempo nos dois sentidos: serviço travado não trava o app.</summary>
    internal static T? Exchange<T>(ControlRequest request, int connectTimeoutMs) where T : class
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", ControlProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(connectTimeoutMs);
            using var limit = new CancellationTokenSource(ReplyTimeoutMs);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, ControlProtocol.Json) + "\n");
            pipe.WriteAsync(bytes, limit.Token).AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            var line = Task.Run(() => reader.ReadLineAsync(limit.Token).AsTask()).GetAwaiter().GetResult();
            return line is null ? null : JsonSerializer.Deserialize<T>(line, ControlProtocol.Json);
        }
        catch { return null; }
    }

    public static string ConfigPath => Path.Combine(AppPaths.Root, ControlConfig.FileName);

    public static ControlConfig LoadConfig()
    {
        try { return File.Exists(ConfigPath) ? Json.Read<ControlConfig>(ConfigPath) ?? new() : new(); }
        catch (JsonException) { return new ControlConfig(); }
    }

    public static void SaveConfig(ControlConfig config) => Json.WriteAtomic(ConfigPath, config);
}
