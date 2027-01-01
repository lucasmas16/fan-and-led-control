using System.Runtime.InteropServices;

namespace FanLed.Service;

/// <summary>
/// Host mínimo de serviço Windows via advapi32 (sem pacotes extras): registra o despachante, informa estados ao SCM
/// e repassa parada, desligamento, eventos de energia (suspensão/retomada) e trocas de sessão para o laço de controle.
/// </summary>
internal static class WindowsServiceHost
{
    public const string ServiceName = "FanLedControl";

    private const int SERVICE_WIN32_OWN_PROCESS = 0x10;
    private const int SERVICE_START_PENDING = 2, SERVICE_RUNNING = 4, SERVICE_STOP_PENDING = 3, SERVICE_STOPPED = 1;
    private const int SERVICE_ACCEPT_STOP = 0x1, SERVICE_ACCEPT_SHUTDOWN = 0x4, SERVICE_ACCEPT_POWEREVENT = 0x40, SERVICE_ACCEPT_SESSIONCHANGE = 0x80;
    private const int SERVICE_CONTROL_STOP = 1, SERVICE_CONTROL_INTERROGATE = 4, SERVICE_CONTROL_SHUTDOWN = 5, SERVICE_CONTROL_POWEREVENT = 0xD, SERVICE_CONTROL_SESSIONCHANGE = 0xE;
    private const int PBT_APMSUSPEND = 0x4, PBT_APMRESUMESUSPEND = 0x7, PBT_APMRESUMEAUTOMATIC = 0x12;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public IntPtr lpServiceProc;
    }

    private delegate void ServiceMainProc(int argc, IntPtr argv);
    private delegate int HandlerEx(int control, int eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRY[] table);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string name, HandlerEx handler, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr handle, ref SERVICE_STATUS status);

    private static ServiceMainProc? _main;
    private static HandlerEx? _handler;
    private static IntPtr _statusHandle;
    private static SERVICE_STATUS _status;
    private static readonly ManualResetEventSlim Stop = new();
    private static Action<string>? _onPower;
    private static Action<string>? _onSession;

    /// <summary>Bloqueia até o SCM parar o serviço. <paramref name="run"/> recebe o sinal de parada e registra os callbacks de energia e de sessão.</summary>
    public static bool Run(Func<ManualResetEventSlim, Action<Action<string>>, Action<Action<string>>, int> run, Action<Exception> onError)
    {
        _main = (_, _) =>
        {
            _handler = Handler;
            _statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, _handler, IntPtr.Zero);
            Report(SERVICE_START_PENDING, 0, 10000);
            var code = 0;
            try
            {
                Report(SERVICE_RUNNING, 0, 0);
                code = run(Stop, cb => _onPower = cb, cb => _onSession = cb);
            }
            catch (Exception ex)
            {
                code = 1;
                try { onError(ex); } catch { }
            }
            Report(SERVICE_STOPPED, code, 0);
        };
        var table = new[]
        {
            new SERVICE_TABLE_ENTRY { lpServiceName = ServiceName, lpServiceProc = Marshal.GetFunctionPointerForDelegate(_main) },
            new SERVICE_TABLE_ENTRY(),
        };
        return StartServiceCtrlDispatcherW(table);
    }

    private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                Report(SERVICE_STOP_PENDING, 0, 15000);
                Stop.Set();
                return 0;
            case SERVICE_CONTROL_POWEREVENT:
                if (eventType == PBT_APMSUSPEND) _onPower?.Invoke("suspend");
                else if (eventType is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND) _onPower?.Invoke("resume");
                return 0;
            case SERVICE_CONTROL_SESSIONCHANGE:
                _onSession?.Invoke(SessionEvent(eventType));
                return 0;
            case SERVICE_CONTROL_INTERROGATE:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static string SessionEvent(int type) => type switch // WTS_*
    {
        1 => "console conectado", 2 => "console desconectado", 3 => "acesso remoto conectado", 4 => "acesso remoto desconectado",
        5 => "logon", 6 => "logoff", 7 => "bloqueio", 8 => "desbloqueio", _ => $"evento {type}",
    };

    private static void Report(int state, int exitCode, int waitHint)
    {
        _status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
        _status.dwCurrentState = state;
        _status.dwControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_POWEREVENT | SERVICE_ACCEPT_SESSIONCHANGE : 0;
        _status.dwWin32ExitCode = exitCode;
        _status.dwWaitHint = waitHint;
        _status.dwCheckPoint = state is SERVICE_START_PENDING or SERVICE_STOP_PENDING ? _status.dwCheckPoint + 1 : 0;
        if (_statusHandle != IntPtr.Zero) SetServiceStatus(_statusHandle, ref _status);
    }
}
