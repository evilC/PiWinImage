using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PiWinImage.Linux;

[SupportedOSPlatform("linux")]
internal sealed class ServiceInstance : IDisposable
{
    private const int NoSuchProcess = 3;
    private const int Interrupted = 4;
    private const int Terminate = 15;
    private const long PidfdSendSignal = 424;
    private const long PidfdOpen = 434;
    private readonly SafeFileHandle runningLock;

    private ServiceInstance(SafeFileHandle runningLock) => this.runningLock = runningLock;

    public static async Task StartServiceAsync(CancellationToken cancellationToken)
    {
        var distro = Environment.GetEnvironmentVariable("WSL_DISTRO_NAME")
            ?? throw new InvalidOperationException("The WSL instance identity is unavailable.");
        var published = Environment.GetEnvironmentVariable("PIWINIMAGE_PUBLISHED_APP")
            ?? throw new InvalidOperationException("The published Linux service path is unavailable.");
        var deploymentRoot = Environment.GetEnvironmentVariable("PIWINIMAGE_DEPLOYMENT_ROOT")
            ?? throw new InvalidOperationException("The Linux service deployment directory is unavailable.");
        var home = Environment.GetEnvironmentVariable("HOME")
            ?? throw new InvalidOperationException("The Linux home directory is unavailable.");
        var stateDirectory = Path.Combine(home, ".cache", "piwinimage");
        Directory.CreateDirectory(stateDirectory);

        using var startupLock = OpenLock(Path.Combine(stateDirectory, "startup.lock"));
        await AcquireLockAsync(startupLock, "Another PiWinImage startup did not finish.", cancellationToken);
        using var runningLock = OpenLock(Path.Combine(stateDirectory, "running.lock"));
        await StopExistingAsync(distro, published, deploymentRoot, cancellationToken);
        await AcquireLockAsync(runningLock, "Another PiWinImage service is still running.", cancellationToken);

        var binary = Environment.GetEnvironmentVariable("PIWINIMAGE_LINUX_APP")
            ?? throw new InvalidOperationException("The Linux service executable is unavailable.");
        var startupDescriptor = PreserveForExec(startupLock);
        var runningDescriptor = PreserveForExec(runningLock);
        Execute(binary, binary, "--serve", startupDescriptor.ToString(), runningDescriptor.ToString(), IntPtr.Zero);
        throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not start the Linux service.");
    }

    public static ServiceInstance AcceptInheritedLocks(string startupArgument, string runningArgument)
    {
        if (!int.TryParse(startupArgument, out var startup) || startup < 3 ||
            !int.TryParse(runningArgument, out var running) || running < 3 ||
            startup == running)
            throw new InvalidOperationException("The Linux service must be started by its coordinator.");
        var runningLock = new SafeFileHandle((IntPtr)running, ownsHandle: true);
        using var startupLock = new SafeFileHandle((IntPtr)startup, ownsHandle: true);
        return new ServiceInstance(runningLock);
    }

    private static int PreserveForExec(FileStream file)
    {
        var descriptor = file.SafeFileHandle.DangerousGetHandle().ToInt32();
        var flags = FileControl(descriptor, 1, 0);
        if (flags < 0 || FileControl(descriptor, 2, flags & ~1) < 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not preserve the service lock.");
        return descriptor;
    }

    private static FileStream OpenLock(string path) =>
        new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);

    private static async Task AcquireLockAsync(FileStream file, string failure, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                file.Lock(0, 1);
                return;
            }
            catch (IOException) when (attempt < 199)
            {
                await Task.Delay(50, cancellationToken);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(failure, ex);
            }
        }
    }

    private static async Task StopExistingAsync(
        string distro, string published, string deploymentRoot, CancellationToken cancellationToken)
    {
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out var pid) || pid == Environment.ProcessId) continue;
            string name;
            try { name = (await File.ReadAllTextAsync(Path.Combine(directory, "comm"), cancellationToken)).Trim(); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if (name != "PiWinImage.Linu") continue;

            var descriptor = OpenProcess(PidfdOpen, pid, 0);
            if (descriptor < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == NoSuchProcess) continue;
                throw new Win32Exception(error, $"Could not verify PiWinImage process {pid}.");
            }
            using var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
            string? executable;
            try
            {
                executable = new FileInfo(Path.Combine(directory, "exe")).ResolveLinkTarget(true)?.FullName;
            }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if (executable is null || !MatchesExecutable(executable, published, deploymentRoot)) continue;
            string environment;
            try { environment = await File.ReadAllTextAsync(Path.Combine(directory, "environ"), cancellationToken); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if (!environment.Split('\0').Contains("WSL_DISTRO_NAME=" + distro, StringComparer.Ordinal)) continue;

            if (SendSignal(PidfdSendSignal, (int)descriptor, Terminate, IntPtr.Zero, 0) < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == NoSuchProcess) continue;
                throw new Win32Exception(error, $"Could not stop the previous PiWinImage process {pid}.");
            }
            var poll = new PollDescriptor { FileDescriptor = (int)descriptor, Events = 1 };
            int result;
            do { result = Poll(ref poll, 1, 15000); }
            while (result < 0 && Marshal.GetLastPInvokeError() == Interrupted);
            if (result == 0) throw new InvalidOperationException($"Previous PiWinImage process {pid} did not exit.");
            if (result < 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Could not wait for PiWinImage process {pid}.");
        }
    }

    private static bool MatchesExecutable(string executable, string published, string deploymentRoot)
    {
        if (executable == published) return true;
        var relative = Path.GetRelativePath(deploymentRoot, executable).Split('/');
        return relative.Length == 2 && Guid.TryParseExact(relative[0], "N", out _) &&
            relative[1] == "PiWinImage.Linux";
    }

    public void Dispose() => runningLock.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int FileDescriptor;
        public short Events;
        public short ReturnedEvents;
    }

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long OpenProcess(long number, int pid, uint flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long SendSignal(long number, int descriptor, int signal, IntPtr info, uint flags);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollDescriptor descriptors, uint count, int timeout);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FileControl(int descriptor, int command, int argument);

    [DllImport("libc", EntryPoint = "execl", SetLastError = true)]
    private static extern int Execute(string path, string arg0, string arg1, string arg2, string arg3, IntPtr terminator);
}
