using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FanLed.Control;

namespace FanLed.Service;

/// <summary>
/// Pipe local do serviço. ACL: SYSTEM e Administradores com controle total; usuário interativo com leitura/escrita
/// (sem criar instâncias). Uma linha JSON de pedido, uma linha JSON de resposta. Pedido desconhecido = só estado.
/// Duas instâncias atendem em paralelo (estado a cada 2 s e leituras a cada 1 s vindas do app).
/// </summary>
public sealed class PipeServer(ControlLoop loop, ServiceLog log) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task? _task;

    private const int Instances = 2;
    private static readonly TimeSpan ExchangeLimit = TimeSpan.FromSeconds(2);

    public void Start() => _task = Task.WhenAll(Enumerable.Range(0, Instances).Select(_ => Task.Run(() => RunAsync(_cts.Token))));

    private static PipeSecurity Security()
    {
        var sec = new PipeSecurity();
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return sec;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var pipe = NamedPipeServerStreamAcl.Create(ControlProtocol.PipeName, PipeDirection.InOut, Instances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, Security());
                await pipe.WaitForConnectionAsync(ct);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                // Um cliente que não escreve ou não lê não pode prender uma das duas instâncias.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(ExchangeLimit);
                var line = await reader.ReadLineAsync(limit.Token);
                ControlRequest request;
                try { request = JsonSerializer.Deserialize<ControlRequest>(line ?? "", ControlProtocol.Json) ?? new(ControlRequestKind.Status); }
                catch { request = new(ControlRequestKind.Status); }
                if (request.Command is not (ControlRequestKind.Sensors or ControlRequestKind.Status)) loop.Handle(request);
                var reply = request.Command == ControlRequestKind.Sensors
                    ? JsonSerializer.Serialize(loop.Feed(request.KnownDescriptors), ControlProtocol.Json)
                    : JsonSerializer.Serialize(loop.Status(), ControlProtocol.Json);
                limit.CancelAfter(ExchangeLimit);
                await writer.WriteLineAsync(reply.AsMemory(), limit.Token);
            }
            catch (OperationCanceledException) { if (ct.IsCancellationRequested) break; }
            catch (Exception ex) { log.Write("Pipe: " + ex.Message); await Task.Delay(500, CancellationToken.None); }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _task?.Wait(2000); } catch { }
    }
}
