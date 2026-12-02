using System.Diagnostics;
using System.ServiceProcess;

public class TorHostInstaller
{
    private const string DisplayName = "TorHost";
    private const string Description = "Tor hidden-service proxy for existing services";

    public static bool IsServiceInstalled(string serviceName)
    {
        return ServiceController.GetServices()
            .Any(service => service.ServiceName.Equals(serviceName, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsServiceRunning(string serviceName)
    {
        using var controller = new ServiceController(serviceName);
        try
        {
            return controller.Status == ServiceControllerStatus.Running;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static void StartService(string serviceName)
    {
        if (!IsServiceInstalled(serviceName))
            return;

        using var controller = new ServiceController(serviceName);
        try
        {
            if (controller.Status != ServiceControllerStatus.Running)
            {
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    public static void StopService(string serviceName)
    {
        if (!IsServiceInstalled(serviceName))
            return;

        using var controller = new ServiceController(serviceName);
        if (controller.Status == ServiceControllerStatus.Running)
        {
            controller.Stop();
            controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        }
    }

    public static void InstallService()
    {
        var exePath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot resolve the TorHost executable path.");

        // sc.exe expects each option and its value as separate arguments ("binPath=" "...").
        RunSc(
            "create", "TorHost",
            "binPath=", $"\"{exePath}\"",
            "start=", "auto",
            "DisplayName=", DisplayName);
        RunSc("description", "TorHost", Description);
    }

    public static void RemoveService()
    {
        RunSc("delete", "TorHost");
    }

    public static bool IsUserAdministrator()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    private static void RunSc(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start sc.exe.");

        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"sc.exe {string.Join(' ', arguments)} failed with exit code {process.ExitCode}: {output}{error}".Trim());
    }
}
