using System.Diagnostics;
using System.Text.Json;
using PiWinImage.Linux;

if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Run these tests on Linux.");
var root = Path.Combine(Path.GetTempPath(), "piwinimage-backup-test-" + Guid.NewGuid().ToString("N"));
var outputParent = Environment.GetEnvironmentVariable("PIWINIMAGE_TEST_OUTPUT");
var output = outputParent is null ? root : Path.Combine(outputParent, "piwinimage-backup-test-" + Guid.NewGuid().ToString("N"));
var originalPath = Environment.GetEnvironmentVariable("PATH");
Directory.CreateDirectory(root);
try
{
    Directory.CreateDirectory(output);
    var usb = Path.Combine(root, "usb");
    var block = Path.Combine(root, "block");
    var reader = Path.Combine(root, "vhci_hcd.0", "usb1", "1-1");
    var disk = Path.Combine(root, "disk");
    var partition = disk + "1";
    var bin = Path.Combine(root, "bin");
    Directory.CreateDirectory(usb);
    Directory.CreateDirectory(block);
    Directory.CreateDirectory(reader);
    Directory.CreateDirectory(bin);
    foreach (var (name, value) in new[] { ("idVendor", "21c4"), ("idProduct", "b060"), ("busnum", "1"), ("devnum", "2") })
        File.WriteAllText(Path.Combine(reader, name), value);
    var sysDisk = Path.Combine(reader, "block", "sda");
    Directory.CreateDirectory(sysDisk);
    Directory.CreateSymbolicLink(Path.Combine(usb, "1-1"), reader);
    Directory.CreateSymbolicLink(Path.Combine(block, "sda"), sysDisk);

    await using (var file = File.Create(disk)) file.SetLength(64L * 1024 * 1024);
    await using (var file = File.Create(partition)) file.SetLength(48L * 1024 * 1024);
    await Run("sfdisk", [disk], "label: dos\n,48M,L\n");
    await Run("mkfs.ext4", ["-q", "-F", partition]);
    var content = Path.Combine(root, "contents.txt");
    await File.WriteAllTextAsync(content, "PiWinImage disposable backup test\n");
    await Run("debugfs", ["-w", "-R", $"write {content} /test.txt", partition]);

    var data = JsonSerializer.Serialize(new
    {
        blockdevices = new[] { new {
            name = "sda", path = disk, size = 64L * 1024 * 1024, type = "disk", pttype = "dos",
            mountpoints = new string?[] { null },
            children = new[] { new { name = "sda1", path = partition, size = 48L * 1024 * 1024,
                type = "part", start = 2048, fstype = "ext4", label = "rootfs", uuid = "test-uuid", mountpoints = new string?[] { null } } }
        } }
    });
    var lsblk = Path.Combine(bin, "lsblk");
    await File.WriteAllTextAsync(lsblk, $"#!/bin/sh\ncase \"$*\" in *--json*) printf '%s\\n' '{data}' ;; *) echo 'test disk' ;; esac\n");
    File.SetUnixFileMode(lsblk, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    Environment.SetEnvironmentVariable("PATH", bin + ":" + originalPath);
    var request = new BackupRequest("21C4:B060", [], reader, "1:2", disk, 64L * 1024 * 1024,
        "dos", [new(partition, 48L * 1024 * 1024, 2048, "ext4", "test-uuid")]);
    CardInspection Inspection() => new(usb, block, lsblk);
    var changed = request with { Partitions = [request.Partitions[0] with { Start = 4096 }] };
    var changedDestination = Path.Combine(output, "changed");
    try
    {
        await new BackupWorker(changed, changedDestination, Inspection()).RunAsync(CancellationToken.None);
        throw new Exception("Changed partition geometry must be rejected.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("partition changed", StringComparison.Ordinal)) { }
    if (Directory.Exists(changedDestination)) throw new Exception("Validation failure created a backup folder.");
    var destination = Path.Combine(output, "backup");
    await new BackupWorker(request, destination, Inspection()).RunAsync(CancellationToken.None);
    if (!File.Exists(Path.Combine(destination, "INCOMPLETE.txt"))) throw new Exception("The worker must leave finalization to the host.");
    var manifest = await File.ReadAllTextAsync(Path.Combine(destination, "manifest.txt"));
    if (!manifest.Contains("# size_bytes    : 67108864\n", StringComparison.Ordinal) ||
        !manifest.Contains("p1|ext4|rootfs|p1-rootfs-ext4.img.zst|partclone.ext4", StringComparison.Ordinal))
        throw new Exception("The backup manifest is not compatible with the legacy format.");
    await Run("sha256sum", ["-c", "SHA256SUMS"], workingDirectory: destination);
    var image = Path.Combine(root, "image");
    await Run("zstd", ["-d", "-q", Path.Combine(destination, "p1-rootfs-ext4.img.zst"), "-o", image]);
    var restored = Path.Combine(root, "restored");
    await using (var file = File.Create(restored)) file.SetLength(48L * 1024 * 1024);
    await Run("partclone.ext4", ["-r", "-L", Path.Combine(root, "restore.log"), "-s", image, "-O", restored]);
    var restoredContent = await Run("debugfs", ["-R", "cat /test.txt", restored]);
    var expectedContent = await File.ReadAllTextAsync(content);
    if (restoredContent != expectedContent)
        throw new Exception($"Restored file contents differ: {JsonSerializer.Serialize(restoredContent)} instead of {JsonSerializer.Serialize(expectedContent)}.");

    File.Delete(Path.Combine(destination, "INCOMPLETE.txt"));
    var target = Path.Combine(root, "target");
    var targetPartition = target + "1";
    await using (var file = File.Create(target)) file.SetLength(64L * 1024 * 1024);
    await using (var file = File.Create(targetPartition)) file.SetLength(48L * 1024 * 1024);
    var targetData = JsonSerializer.Serialize(new
    {
        blockdevices = new[] { new {
            name = "sda", path = target, size = 64L * 1024 * 1024, type = "disk", pttype = "dos",
            mountpoints = new string?[] { null },
            children = new[] { new { name = "sda1", path = targetPartition, size = 48L * 1024 * 1024,
                type = "part", start = 2048, fstype = "ext4", label = "rootfs", uuid = "target-uuid", mountpoints = new string?[] { null } } }
        } }
    });
    await File.WriteAllTextAsync(lsblk, $"#!/bin/sh\ncase \"$*\" in *--json*) printf '%s\\n' '{targetData}' ;; *) echo 'test disk' ;; esac\n");
    foreach (var (name, body) in new[] { ("blockdev", "echo 512"), ("partprobe", "exit 0"), ("udevadm", "exit 0") })
    {
        var executable = Path.Combine(bin, name);
        await File.WriteAllTextAsync(executable, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
    var cloneWrapper = Path.Combine(bin, "partclone.ext4");
    var realClone = (await Run("which", ["partclone.ext4"])).Trim();
    await File.WriteAllTextAsync(cloneWrapper, $"#!/bin/sh\nexec '{realClone}' -r -L /dev/null -s - -O \"$7\"\n");
    File.SetUnixFileMode(cloneWrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var restoreRequest = new RestoreRequest("21C4:B060", [], reader, "1:2", target, 64L * 1024 * 1024,
        "dos", [new(targetPartition, 48L * 1024 * 1024, 2048, "ext4", "target-uuid")], [1]);
    var before = await File.ReadAllBytesAsync(target);
    var permissionRequested = false;
    var imagePath = Path.Combine(destination, "p1-rootfs-ext4.img.zst");
    var goodImage = await File.ReadAllBytesAsync(imagePath);
    await File.WriteAllTextAsync(imagePath, "corrupt");
    try
    {
        await new RestoreWorker(restoreRequest, destination, Inspection()).RunAsync(_ =>
        {
            permissionRequested = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        throw new Exception("A corrupt backup must not be restored.");
    }
    catch (InvalidDataException ex) when (ex.Message.Contains("Checksum mismatch", StringComparison.Ordinal)) { }
    if (permissionRequested || !File.ReadAllBytes(target).SequenceEqual(before))
        throw new Exception("A corrupt backup must fail before any target writes.");
    await File.WriteAllBytesAsync(imagePath, goodImage);
    try
    {
        await new RestoreWorker(restoreRequest with { DiskSize = 1024 }, destination, Inspection())
            .RunAsync(_ => throw new Exception("An undersized target must not be written."), CancellationToken.None);
        throw new Exception("An undersized target must be rejected.");
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("smaller", StringComparison.Ordinal)) { }
    try
    {
        await new RestoreWorker(restoreRequest, destination, Inspection()).RunAsync(
            _ => Task.FromCanceled(new CancellationToken(canceled: true)), CancellationToken.None);
        throw new Exception("Restore must stop if write permission is cancelled.");
    }
    catch (OperationCanceledException) { }
    if (!File.ReadAllBytes(target).SequenceEqual(before))
        throw new Exception("Cancelling write permission must leave the target untouched.");
    await new RestoreWorker(restoreRequest, destination, Inspection()).RunAsync(_ =>
    {
        permissionRequested = true;
        if (!File.ReadAllBytes(target).SequenceEqual(before))
            throw new Exception("The target was modified before permission was requested.");
        return Task.CompletedTask;
    }, CancellationToken.None);
    if (!permissionRequested || !File.Exists(targetPartition))
        throw new Exception("Restore must request write permission and produce the partition.");
    var restoredByWorker = await Run("debugfs", ["-R", "cat /test.txt", targetPartition]);
    if (restoredByWorker != expectedContent)
        throw new Exception("Restore worker did not restore the expected file contents.");
    File.Delete(cloneWrapper);
    await File.WriteAllTextAsync(lsblk, $"#!/bin/sh\ncase \"$*\" in *--json*) printf '%s\\n' '{data}' ;; *) echo 'test disk' ;; esac\n");

    try
    {
        await new BackupWorker(request, destination, Inspection()).RunAsync(CancellationToken.None);
        throw new Exception("An existing destination must be rejected.");
    }
    catch (IOException) { }

    await Run("debugfs", ["-w", "-R", "set_super_value state 2", partition]);
    var filesystemErrorDestination = Path.Combine(output, "filesystem-error");
    try
    {
        await new BackupWorker(request, filesystemErrorDestination, Inspection()).RunAsync(CancellationToken.None);
        throw new Exception("A filesystem marked as containing errors must be rejected.");
    }
    catch (InvalidOperationException ex) when (
        ex.Message.Contains("FS contains a file system with errors", StringComparison.Ordinal) &&
        ex.Message.Contains("p1.partclone.log", StringComparison.Ordinal)) { }
    if (!File.Exists(Path.Combine(filesystemErrorDestination, "INCOMPLETE.txt")))
        throw new Exception("A failed backup must retain its incomplete marker.");
    await Run("debugfs", ["-w", "-R", "set_super_value state 1", partition]);

    var fakeZstd = Path.Combine(bin, "zstd");
    await File.WriteAllTextAsync(fakeZstd, "#!/bin/sh\nexit 1\n");
    if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("Run these tests on Linux.");
    File.SetUnixFileMode(fakeZstd, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    var failedDestination = Path.Combine(output, "failed");
    try
    {
        await new BackupWorker(request, failedDestination, Inspection()).RunAsync(CancellationToken.None);
        throw new Exception("A compressor failure must fail the backup.");
    }
    catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
    if (!File.Exists(Path.Combine(failedDestination, "INCOMPLETE.txt")))
        throw new Exception("A failed backup must retain its incomplete marker.");

    await File.WriteAllTextAsync(fakeZstd, "#!/nonexistent-piwinimage-interpreter\n");
    var launchFailureDestination = Path.Combine(output, "launch-failed");
    try
    {
        await new BackupWorker(request, launchFailureDestination, Inspection()).RunAsync(CancellationToken.None);
        throw new Exception("A compressor startup failure must fail the backup.");
    }
    catch (System.ComponentModel.Win32Exception) { }
    if (!File.Exists(Path.Combine(launchFailureDestination, "INCOMPLETE.txt")))
        throw new Exception("A compressor startup failure must retain its incomplete marker.");

    await File.WriteAllTextAsync(fakeZstd, "#!/bin/sh\nsleep 30\n");
    var cancelledDestination = Path.Combine(output, "cancelled");
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    try
    {
        await new BackupWorker(request, cancelledDestination, Inspection()).RunAsync(cancellation.Token);
        throw new Exception("Backup should have been cancelled.");
    }
    catch (OperationCanceledException) { }
    if (!File.Exists(Path.Combine(cancelledDestination, "INCOMPLETE.txt")))
        throw new Exception("A cancelled backup must retain its incomplete marker.");
    Console.WriteLine("Backup worker disposable-image tests passed.");
}
finally
{
    Environment.SetEnvironmentVariable("PATH", originalPath);
    if (output != root && Directory.Exists(output)) Directory.Delete(output, recursive: true);
    Directory.Delete(root, recursive: true);
}

static async Task<string> Run(string command, string[] arguments, string? input = null, string? workingDirectory = null)
{
    var info = new ProcessStartInfo(command)
    {
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory
    };
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    using var process = Process.Start(info) ?? throw new Exception($"Could not start {command}.");
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    if (input is not null) await process.StandardInput.WriteAsync(input);
    process.StandardInput.Close();
    await process.WaitForExitAsync();
    var text = await output;
    var errorText = await error;
    if (process.ExitCode != 0) throw new Exception($"{command} failed ({process.ExitCode}): {errorText}");
    if (command == "debugfs" && arguments[0] == "-R" && string.IsNullOrEmpty(text))
        throw new Exception($"debugfs produced no file content: {errorText}");
    return text;
}
