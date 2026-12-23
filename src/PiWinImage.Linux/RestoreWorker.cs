using System.Diagnostics;

namespace PiWinImage.Linux;

internal sealed class RestoreWorker
{
    private readonly RestoreRequest request;
    private readonly string source;
    private readonly CardInspection inspection;

    public RestoreWorker(RestoreRequest request, string source) : this(request, source, new CardInspection()) { }

    internal RestoreWorker(RestoreRequest request, string source, CardInspection inspection)
    {
        this.request = request;
        this.source = source;
        this.inspection = inspection;
    }

    public async Task RunAsync(Func<CancellationToken, Task> allowWrite, CancellationToken cancellationToken)
    {
        var plan = RestorePlan.Load(source, request.Partitions);
        if (request.DiskSize < plan.SourceSize)
            throw new InvalidOperationException("The destination card is smaller than the original card.");
        foreach (var command in plan.Images.Select(image => image.Tool).Distinct()
                     .Concat(["zstd", "sfdisk", "lsblk", "blockdev", "partprobe", "udevadm", "sync"]))
            EnsureAvailable(command);

        var disk = await ValidateCardAsync(beforeWrite: true, cancellationToken);
        var sectorSize = (await RunAsync("blockdev", ["--getss", disk.Path], null, cancellationToken)).Trim();
        if (sectorSize != "512")
            throw new InvalidOperationException("The destination card must have 512-byte logical sectors.");

        Console.WriteLine("Verifying backup checksums...");
        await plan.VerifyAsync(source, cancellationToken);
        disk = await ValidateCardAsync(beforeWrite: true, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        Console.WriteLine("PIWINIMAGE_PARTITIONING");
        await allowWrite(cancellationToken);
        disk = await ValidateCardAsync(beforeWrite: true, cancellationToken);
        Console.WriteLine("Writing the saved partition table...");
        await RunAsync("sfdisk", ["--force", "--no-reread", disk.Path], plan.Table, cancellationToken);
        await RunAsync("partprobe", [disk.Path], null, cancellationToken);
        await RunAsync("udevadm", ["settle", "--timeout=15"], null, cancellationToken);
        foreach (var image in plan.Images)
        {
            disk = await ValidateCardAsync(beforeWrite: false, cancellationToken);
            var partition = FindPartition(disk, image);
            Console.WriteLine($"Restoring partition {image.Number}...");
            await RestoreImageAsync(image, partition.Path, cancellationToken);
        }
        await ValidateCardAsync(beforeWrite: false, cancellationToken);
        await RunAsync("sync", [], null, cancellationToken);
    }

    private async Task<BlockDevice> ValidateCardAsync(bool beforeWrite, CancellationToken cancellationToken)
    {
        var response = await inspection.InspectAsync(
            new CardInspectionRequest(request.VidPid, request.Before, request.UsbAddress), cancellationToken);
        if (response.Mounted || response.ReaderPath != request.ReaderPath || response.UsbAddress != request.UsbAddress)
            throw new InvalidOperationException("The reader changed or a filesystem is mounted.");
        inspection.Publish();
        var disks = inspection.Snapshot!.Devices.Where(device => device.Size > 0).ToArray();
        if (disks.Length != 1 || disks[0].Path != request.DiskPath || disks[0].Size != request.DiskSize)
            throw new InvalidOperationException("The destination card no longer matches the displayed card.");
        var disk = disks[0];
        if (beforeWrite)
        {
            var children = (disk.Children ?? []).Where(part => part.Type == "part").ToArray();
            if (disk.PtType != request.PartitionTable || request.ExistingPartitions is null ||
                children.Length != request.ExistingPartitions.Length ||
                request.ExistingPartitions.Any(expected => !children.Any(part =>
                    part.Path == expected.Path && part.Size == expected.Size && part.Start == expected.Start &&
                    part.FsType == expected.FsType && part.Uuid == expected.Uuid)))
                throw new InvalidOperationException("The destination partition layout changed since it was displayed.");
        }
        return disk;
    }

    private static BlockDevice FindPartition(BlockDevice disk, RestoreImage image)
    {
        var expectedPath = disk.Path + (char.IsDigit(disk.Path[^1]) ? "p" : "") + image.Number;
        var part = (disk.Children ?? []).SingleOrDefault(item => item.Path == expectedPath && item.Type == "part");
        if (part is null || part.Start != image.Start || part.Size != image.Size)
            throw new InvalidOperationException($"The destination partition {image.Number} does not match the saved layout.");
        return part;
    }

    private static void EnsureAvailable(string name)
    {
        if (!(Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
                .Any(directory => File.Exists(Path.Combine(directory, name))))
            throw new InvalidOperationException($"Required Linux tool is missing: {name}.");
    }

    private static Process Start(string name, string[] arguments, bool input = false)
    {
        var info = new ProcessStartInfo(name)
        {
            UseShellExecute = false, RedirectStandardInput = input,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {name}.");
    }

    private static async Task<string> RunAsync(string name, string[] arguments, string? input, CancellationToken cancellationToken)
    {
        using var process = Start(name, arguments, input is not null);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(cancellationToken);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{name} failed: {(await error).Trim()}");
            return await output;
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    private async Task RestoreImageAsync(RestoreImage image, string target, CancellationToken cancellationToken)
    {
        using var decompressor = Start("zstd", ["-d", "-c", Path.Combine(source, image.FileName)]);
        Process? clone = null;
        var decompressorError = decompressor.StandardError.ReadToEndAsync();
        try
        {
            clone = Start(image.Tool, ["-r", "-L", "/dev/null", "-s", "-", "-o", target], input: true);
            var cloneError = clone.StandardError.ReadToEndAsync();
            var cloneOutput = clone.StandardOutput.ReadToEndAsync();
            try
            {
                await decompressor.StandardOutput.BaseStream.CopyToAsync(clone.StandardInput.BaseStream, cancellationToken);
                clone.StandardInput.Close();
                await Task.WhenAll(decompressor.WaitForExitAsync(cancellationToken), clone.WaitForExitAsync(cancellationToken));
            }
            catch (IOException ex)
            {
                if (!decompressor.HasExited) decompressor.Kill(entireProcessTree: true);
                if (!clone.HasExited) clone.Kill(entireProcessTree: true);
                await Task.WhenAll(decompressor.WaitForExitAsync(), clone.WaitForExitAsync());
                throw new InvalidOperationException($"Could not restore partition {image.Number}: {(await cloneError).Trim()} {(await decompressorError).Trim()}", ex);
            }
            await cloneOutput;
            if (decompressor.ExitCode != 0 || clone.ExitCode != 0)
                throw new InvalidOperationException($"Could not restore partition {image.Number}: {(await cloneError).Trim()} {(await decompressorError).Trim()}");
        }
        finally
        {
            if (!decompressor.HasExited) decompressor.Kill(entireProcessTree: true);
            if (clone is not null && !clone.HasExited) clone.Kill(entireProcessTree: true);
            await decompressor.WaitForExitAsync();
            if (clone is not null)
            {
                await clone.WaitForExitAsync();
                clone.Dispose();
            }
        }
    }
}
