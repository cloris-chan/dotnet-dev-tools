using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CSharpTools;

// The lower-integrity host owns the pipe. Only the process returned by ShellExecute
// can open its DAP channel. The elevated peer uses identification-only impersonation.
internal static class Program
{
    private static readonly string Self = Environment.ProcessPath!;
    private static bool Admin => new WindowsPrincipal(WindowsIdentity.GetCurrent())
        .IsInRole(WindowsBuiltInRole.Administrator);

    public static async Task<int> Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["manifest", var executable]:
                    Console.WriteLine(Manifest.ExecutionLevel(executable));
                    return 0;
                case ["relay", var adapter]:
                    return await Relay(RequireGlobalAdapter(adapter));
                case ["worker", var channel, var pid, var adapter]:
                    return await Worker(channel, int.Parse(pid), RequireGlobalAdapter(adapter));
                default:
                    return 2;
            }
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            Console.Error.WriteLine("UAC cancelled by user (1223). No debugger was started.");
            return 1223;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    // Check independently on both sides of UAC. The argument is a consistency
    // check only. Never select the elevated executable from PATH or the workspace.
    private static string RequireGlobalAdapter(string requested)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string expected = Path.Combine(profile, ".dotnet", "tools", "sharpdbg.exe");
        if (!Path.IsPathFullyQualified(expected) || !string.Equals(requested, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Elevation requires the same user-global SharpDbg installation.");
        if (!File.Exists(expected) || (File.GetAttributes(expected) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Install SharpDbg.Cli as a global .NET tool before elevating.");
        return expected;
    }

    private static async Task<int> Relay(string adapter)
    {
        var channel = "CodexSharpDbg-" + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        await using var pipe = NamedPipeServerStreamAcl.Create(channel, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            65536, 65536, security);
        var start = new ProcessStartInfo(Self)
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            ArgumentList = { "worker", channel, Environment.ProcessId.ToString(), adapter }
        };
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("UAC launch failed.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var connected = pipe.WaitForConnectionAsync(timeout.Token);
        if (await Task.WhenAny(connected, worker.WaitForExitAsync()) != connected)
            throw new IOException("Elevated helper exited before connecting. Check the .NET 11 runtime.");
        await connected;
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != worker.Id)
            throw new IOException("Unexpected debugger client.");
        await Forward(Console.OpenStandardInput(), Console.OpenStandardOutput(), pipe, pipe);
        return 0;
    }

    private static async Task<int> Worker(string channel, int pid, string adapter)
    {
        if (!Admin || !channel.StartsWith("CodexSharpDbg-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(channel["CodexSharpDbg-".Length..], "N", out _))
            return 3;
        using var parent = Process.GetProcessById(pid);
        if (!string.Equals(Self, parent.MainModule?.FileName, StringComparison.OrdinalIgnoreCase)) return 4;
        await using var pipe = new NamedPipeClientStream(".", channel, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(10000);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != pid || parent.HasExited)
            return 5;

        var start = new ProcessStartInfo(adapter)
        {
            WorkingDirectory = Path.GetDirectoryName(adapter)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--interpreter=vscode" }
        };
        using var debugger = Process.Start(start) ?? throw new IOException("Could not start SharpDbg.");
        var drain = debugger.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            await Forward(pipe, pipe, debugger.StandardOutput.BaseStream, debugger.StandardInput.BaseStream);
        }
        finally
        {
            debugger.StandardInput.Close();
            if (!debugger.WaitForExit(3500)) debugger.Kill(entireProcessTree: false);
        }
        await drain;
        return 0;
    }

    private static async Task Forward(Stream input, Stream output, Stream readPeer, Stream writePeer)
    {
        // Console streams can perform synchronous reads on Windows.
        var downstream = Task.Run(() => input.CopyToAsync(writePeer));
        var upstream = Task.Run(() => readPeer.CopyToAsync(output));
        await await Task.WhenAny(downstream, upstream);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
