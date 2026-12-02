using System.ComponentModel;
using System.Runtime.InteropServices;

/// <summary>
/// Перехватывает события закрытия консоли Windows (крестик окна, logout, shutdown),
/// чтобы успеть корректно остановить дочерние процессы (tor.exe, sshd.exe и т.д.).
/// Ctrl+C / Ctrl+Break оставляем стандартному обработчику .NET (Console.CancelKeyPress).
/// </summary>
internal static class ConsoleExitHandler
{
    private enum CtrlTypes
    {
        CtrlC = 0,
        CtrlBreak = 1,
        CtrlClose = 2,
        CtrlLogoff = 5,
        CtrlShutdown = 6
    }

    private delegate bool ConsoleCtrlHandler(CtrlTypes ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handlerRoutine, bool add);

    private static ConsoleCtrlHandler? _handler;
    private static Action<string>? _callback;

    public static void Register(Action<string> callback)
    {
        if (!OperatingSystem.IsWindows())
            return;

        _callback = callback;

        // Делегат должен храниться в статическом поле, иначе GC его соберёт.
        _handler ??= Handle;

        if (!SetConsoleCtrlHandler(_handler, true))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static bool Handle(CtrlTypes ctrlType)
    {
        // Эти события .NET уже доставляет через Console.CancelKeyPress.
        if (ctrlType is CtrlTypes.CtrlC or CtrlTypes.CtrlBreak)
            return false;

        var reason = ctrlType switch
        {
            CtrlTypes.CtrlClose => "console window closed",
            CtrlTypes.CtrlLogoff => "user logoff",
            CtrlTypes.CtrlShutdown => "system shutdown",
            _ => $"console event {ctrlType}"
        };

        try
        {
            _callback?.Invoke(reason);
        }
        catch
        {
            // Исключение из managed-обработчика не должно привести к мгновенному завершению процесса.
        }

        // Возвращаем true, чтобы Windows дала время (обычно до 5 секунд)
        // на завершение работы до принудительного убийства процесса.
        return true;
    }
}
