using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PiWinImage.Linux;

internal sealed class BackupWorker
{
    private readonly BackupRequest request;
    private readonly string destination;
    private readonly CardInspection inspection;

    public BackupWorker(BackupRequest request, string destination) : this(request, destination, new CardInspection()) { }

    internal BackupWorker(BackupRequest request, string destination, CardInspection inspection)
    {
        this.request = request;
        this.destination = destination;
        this.inspection = inspection;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (request.Partitions is not { Length: > 0 } ||
            request.Partitions.Select(part => part.Path).Distinct(StringComparer.Ordinal).Count() != request.Partitions.Length)
            throw new InvalidOperationException("Select at least one distinct partition.");
        if (!Path.IsPathFullyQualified(destination) || destination == "/" ||
            !Directory.Exists(Path.GetDirectoryName(destination)))
            throw new InvalidOperationException("The backup destination must have an existing parent folder.");

        var disk = await ValidateSourceAsync(cancellationToken);
        var selected = SelectPartitions(disk);
        foreach (var command in selected.Select(part => ToolFor(part.FsType)).Distinct()
                     .Concat(["zstd", "sfdisk", "lsblk", "blkid"]))
            EnsureAvailable(command);

        cancellationToken.ThrowIfCancellationRequested();
        if (mkdir(destination, Convert.ToUInt32("755", 8)) != 0)
            throw new IOException($"Could not create a new backup folder: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

        var marker = Path.Combine(destination, "INCOMPLETE.txt");
        await File.WriteAllTextAsync(marker, "This backup is incomplete and must not be restored.\n", CancellationToken.None);
        Console.WriteLine("Recording partition table...");
        var table = await RunCaptureAsync("sfdisk", ["--dump", disk.Path], cancellationToken);
        await WriteNewAsync("partitions.sfdisk", table, cancellationToken);
        var listing = await RunCaptureAsync("lsblk", ["-o", "NAME,SIZE,FSTYPE,LABEL,PARTUUID", disk.Path], cancellationToken);
        await WriteNewAsync("lsblk.txt", listing, cancellationToken);
        var ids = await RunCaptureAsync("blkid", [disk.Path], cancellationToken, allowNoResult: true);
        await WriteNewAsync("blkid.txt", ids, cancellationToken);

        var manifest = new StringBuilder()
            .AppendLine("# sd-backup manifest")
            .AppendLine($"# source device : {disk.Path}")
            .AppendLine($"# model         : {CleanField(disk.Model)}")
            .AppendLine("# serial        : noserial")
            .AppendLine($"# size_bytes    : {disk.Size}")
            .AppendLine($"# created       : {DateTimeOffset.Now:O}")
            .AppendLine("# format        : pN|fstype|label|image|tool")
            .AppendLine();
        var images = new List<string>();
        foreach (var part in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await ValidateSourceAsync(cancellationToken);
            SelectPartitions(current);
            var number = PartitionNumber(part.Path);
            var label = CleanField(part.Label).Replace(' ', '_');
            var fileLabel = SafeFileLabel(label);
            var fs = part.FsType!;
            var image = $"p{number}-{(fileLabel.Length == 0 ? "nolabel" : fileLabel)}-{fs}.img.zst";
            var tool = ToolFor(fs);
            Console.WriteLine($"Backing up partition {number} ({fs})...");
            await CloneAsync(tool, part.Path, image, $"p{number}.partclone.log", cancellationToken);
            images.Add(image);
            manifest.AppendLine($"p{number}|{fs}|{label}|{image}|{tool}");
        }

        Console.WriteLine("Calculating checksums...");
        var sums = new StringBuilder();
        foreach (var image in images)
        {
            await using var stream = File.OpenRead(Path.Combine(destination, image));
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            sums.Append(Convert.ToHexStringLower(hash)).Append("  ./").AppendLine(image);
        }
        await WriteNewAsync("SHA256SUMS", sums.ToString(), cancellationToken);
        SelectPartitions(await ValidateSourceAsync(cancellationToken));
        if (await RunCaptureAsync("sfdisk", ["--dump", disk.Path], cancellationToken) != table)
            throw new InvalidOperationException("The partition table changed during the backup.");
        cancellationToken.ThrowIfCancellationRequested();
        await WriteNewAsync("manifest.txt", manifest.ToString(), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        Console.WriteLine("Backup data written; checking reader...");
    }

    private async Task<BlockDevice> ValidateSourceAsync(CancellationToken cancellationToken)
    {
        var response = await inspection.InspectAsync(
            new CardInspectionRequest(request.VidPid, request.Before, request.UsbAddress), cancellationToken);
        if (response.Mounted || response.ReaderPath != request.ReaderPath || response.UsbAddress != request.UsbAddress)
            throw new InvalidOperationException("The reader changed or a filesystem is mounted.");
        inspection.Publish();
        var disks = inspection.Snapshot!.Devices.Where(device => device.Size > 0).ToArray();
        if (disks.Length != 1)
            throw new InvalidOperationException("Exactly one card must be present in the reader.");
        var disk = disks[0];
        if (disk.Path != request.DiskPath || disk.Size != request.DiskSize || disk.PtType != request.PartitionTable)
            throw new InvalidOperationException("The card no longer matches the displayed card.");
        return disk;
    }

    private List<BlockDevice> SelectPartitions(BlockDevice disk)
    {
        var children = disk.Children ?? [];
        var selected = new List<BlockDevice>();
        foreach (var requested in request.Partitions)
        {
            var part = children.SingleOrDefault(item => item.Path == requested.Path && item.Type == "part")
                ?? throw new InvalidOperationException("A selected partition is no longer present.");
            if (requested.Start is null || part.Start != requested.Start ||
                part.Size != requested.Size || part.FsType != requested.FsType || part.Uuid != requested.Uuid)
                throw new InvalidOperationException("A selected partition changed since it was displayed.");
            _ = PartitionNumber(part.Path);
            _ = ToolFor(part.FsType);
            selected.Add(part);
        }
        return selected;
    }

    private static int PartitionNumber(string path)
    {
        var match = Regex.Match(path, @"(\d+)$", RegexOptions.CultureInvariant);
        if (!match.Success || !int.TryParse(match.Value, out var number) || number <= 0)
            throw new InvalidOperationException($"Could not determine the partition number for {path}.");
        return number;
    }

    private static string ToolFor(string? fs) => fs switch
    {
        "ext2" or "ext3" or "ext4" => "partclone.ext4",
        "vfat" or "fat" or "fat12" or "fat16" or "fat32" => "partclone.vfat",
        "exfat" => "partclone.exfat",
        "ntfs" => "partclone.ntfs",
        _ => throw new InvalidOperationException($"Unsupported filesystem: {fs ?? "unknown"}.")
    };

    private static string CleanField(string? value) =>
        new((value ?? "").Select(character => char.IsControl(character) || character == '|' ? '_' : character).ToArray());

    private static string SafeFileLabel(string value) =>
        new(value.Take(80).Select(character =>
            char.IsControl(character) || "<>:\"/\\|?*".Contains(character) ? '_' : character).ToArray());

    private static void EnsureAvailable(string name)
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (!directories.Any(directory => File.Exists(Path.Combine(directory, name))))
            throw new InvalidOperationException($"Required Linux tool is missing: {name}.");
    }

    private async Task WriteNewAsync(string file, string content, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(Path.Combine(destination, file), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
    }

    private static Process Start(string name, IEnumerable<string> arguments, bool input = false)
    {
        var info = new ProcessStartInfo(name)
        {
            UseShellExecute = false,
            RedirectStandardInput = input,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {name}.");
    }

    private static async Task<string> RunCaptureAsync(string name, string[] arguments, CancellationToken cancellationToken, bool allowNoResult = false)
    {
        using var process = Start(name, arguments);
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0 && !(allowNoResult && process.ExitCode == 2))
            throw new InvalidOperationException($"{name} failed: {(await error).Trim()}");
        return await output;
    }

    private async Task CloneAsync(string tool, string partition, string image, string log, CancellationToken cancellationToken)
    {
        await using var logFile = new FileStream(Path.Combine(destination, log), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var clone = Start(tool, ["-c", "-a1", "-L", "/dev/null", "-s", partition, "-o", "-"]);
        var logTask = clone.StandardError.BaseStream.CopyToAsync(logFile);
        Process? compressor = null;
        try
        {
            compressor = Start("zstd", ["-3", "-T0", "-q", "-o", Path.Combine(destination, image)], input: true);
            var compressorError = compressor.StandardError.ReadToEndAsync(cancellationToken);
            var compressorOutput = compressor.StandardOutput.ReadToEndAsync(cancellationToken);
            var copy = clone.StandardOutput.BaseStream.CopyToAsync(compressor.StandardInput.BaseStream, cancellationToken);
            if (await Task.WhenAny(copy, logTask) == logTask) await logTask;
            await copy;
            compressor.StandardInput.Close();
            var exits = Task.WhenAll(clone.WaitForExitAsync(cancellationToken), compressor.WaitForExitAsync(cancellationToken));
            if (await Task.WhenAny(exits, logTask) == logTask) await logTask;
            await exits;
            await logTask;
            var error = await compressorError;
            await compressorOutput;
            if (clone.ExitCode != 0 || compressor.ExitCode != 0)
            {
                await logFile.FlushAsync(cancellationToken);
                var details = new List<string>();
                if (clone.ExitCode != 0)
                {
                    var tail = await ReadLogTailAsync(Path.Combine(destination, log), cancellationToken);
                    details.Add($"partclone failed for {partition} (exit {clone.ExitCode}; see {log})" +
                        (tail.Length == 0 ? "." : $": {tail}"));
                }
                if (compressor.ExitCode != 0)
                    details.Add($"zstd failed (exit {compressor.ExitCode})" +
                        (string.IsNullOrWhiteSpace(error) ? "." : $": {error.Trim()}"));
                throw new InvalidOperationException(string.Join(" ", details));
            }
        }
        finally
        {
            if (!clone.HasExited) clone.Kill(true);
            if (compressor is not null && !compressor.HasExited) compressor.Kill(true);
            await clone.WaitForExitAsync();
            try { await logTask; }
            finally
            {
                if (compressor is not null)
                {
                    await compressor.WaitForExitAsync();
                    compressor.Dispose();
                }
            }
        }
    }

    private static async Task<string> ReadLogTailAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(Math.Max(0, stream.Length - 8192), SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(cancellationToken);
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(" ", lines.TakeLast(4));
    }

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);
}
