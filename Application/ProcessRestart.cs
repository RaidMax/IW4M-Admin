using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace IW4MAdmin.Application;

/// <summary>
/// Restarts IW4MAdmin as a new process. Building everything again in the same one can't pick up a new version
/// of a plugin, because .NET keeps an assembly it has loaded for as long as the process lives.
/// </summary>
internal static class ProcessRestart
{
    /// <summary>Set for a process that has <see cref="Supervise"/> above it, which starts the next one.</summary>
    internal const string SupervisedVariable = "IW4MADMIN_SUPERVISED";

    /// <summary>How a supervised process asks to be started again.</summary>
    internal const int RestartExitCode = 75;

    /// <summary>
    /// Doesn't return when it works. False means nothing has changed and the caller should carry on in this
    /// process. Call it only once everything has shut down.
    /// </summary>
    public static bool TryRestart(ILogger logger)
    {
        // A debugger would lose the process it is attached to.
        if (Debugger.IsAttached)
        {
            return false;
        }

        try
        {
            var (file, arguments) = GetCommandLine(Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location,
                Environment.GetCommandLineArgs());

            if (!OperatingSystem.IsWindows())
            {
                // Takes over this process, id and terminal included, so Docker, systemd and shell scripts see
                // one that never stopped.
                execv(file, [file, .. arguments, null]);
                throw new IOException($"execv failed with error {Marshal.GetLastPInvokeError()}");
            }

            if (Environment.GetEnvironmentVariable(SupervisedVariable) is not null)
            {
                Environment.Exit(RestartExitCode);
            }

            Environment.Exit(Supervise(file, arguments));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not restart as a new process, so restarting inside this one. Updated plugins will not load until IW4MAdmin is closed and started again");
        }

        return false;
    }

    /// <summary>
    /// Windows can't replace a running process, and whatever started this one is waiting for it, so it stays
    /// behind to run the next ones in the same console.
    /// </summary>
    private static int Supervise(string file, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(file, arguments) { UseShellExecute = false };
        start.Environment[SupervisedVariable] = "1";

        // It only waits from here on, so hand its memory back.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1);

        while (true)
        {
            using var process = Process.Start(start)!;
            process.WaitForExit();

            if (process.ExitCode != RestartExitCode)
            {
                return process.ExitCode;
            }
        }
    }

    /// <summary>
    /// The program to run and its arguments. Under <c>dotnet IW4MAdmin.dll</c> the program is dotnet and the
    /// dll has to be named again; otherwise it is IW4MAdmin's own executable.
    /// </summary>
    internal static (string File, List<string> Arguments) GetCommandLine(string processPath, string entryAssembly,
        string[] commandLine)
    {
        ArgumentException.ThrowIfNullOrEmpty(processPath);
        var arguments = new List<string>();

        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            ArgumentException.ThrowIfNullOrEmpty(entryAssembly);
            arguments.Add(entryAssembly);
        }

        // the first is the program itself
        arguments.AddRange(commandLine[1..]);
        return (processPath, arguments);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int execv(string path, string[] arguments);

    [DllImport("kernel32")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);
}
