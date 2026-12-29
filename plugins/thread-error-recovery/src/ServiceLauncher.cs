using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ThreadErrorRecovery;

internal static class ServiceLauncher
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(nint process, nint job, out bool assigned);

    internal static async Task LaunchAsync(string home)
    {
        if (!IsProcessInJob(new nint(-1), 0, out bool assigned))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (!assigned)
        {
            LaunchDirect(home);
            return;
        }

        // Desktop gives each stdio transport a job that ends with the connection.
        // Ask the local Windows process provider to start the per-session listener.
        // Only the installed executable and home are passed, never MCP tool input.
        const string launch = """
            $ErrorActionPreference = 'Stop'
            $startup = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property @{ ShowWindow = [uint16]0 }
            $command = '"{0}" --daemon --home "{1}"' -f $env:RECOVERY_EXE,$env:CODEX_HOME
            $result = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
                CommandLine = $command
                CurrentDirectory = $env:CODEX_HOME
                ProcessStartupInformation = $startup
            }
            exit $result.ReturnValue
            """;
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", launch },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["CODEX_HOME"] = home;
        start.Environment["RECOVERY_EXE"] = Environment.ProcessPath;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not request listener startup.");
        process.StandardInput.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw new TimeoutException("Listener startup timed out.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Windows listener startup failed ({process.ExitCode}).");
    }

    private static void LaunchDirect(string home)
    {
        // Give the daemon its own pipes and close our ends immediately. It must
        // neither write MCP messages nor keep the host's stdio session alive.
        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Missing executable path."),
            ArgumentList = { "--daemon" },
            WorkingDirectory = home,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["CODEX_HOME"] = home;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start recovery daemon.");
    }
}
