namespace PiWinImage.Linux;

public sealed class PrerequisiteReport
{
    private static readonly string[] Tools =
        ["partclone.ext4", "partclone.vfat", "zstd", "sfdisk", "lsblk", "blkid",
         "blockdev", "partprobe", "udevadm", "sync"];

    public string OperatingSystem { get; } = ReadOperatingSystem();

    public IReadOnlyList<ToolStatus> Dependencies { get; } = Tools
        .Select(name => new ToolStatus(name, FindExecutable(name)))
        .ToArray();

    private static string ReadOperatingSystem()
    {
        const string path = "/etc/os-release";
        if (!File.Exists(path)) return "Unknown Linux distribution (/etc/os-release missing)";
        var line = File.ReadLines(path).FirstOrDefault(line => line.StartsWith("PRETTY_NAME="));
        return line?["PRETTY_NAME=".Length..].Trim('"') ?? "Unknown Linux distribution";
    }

    private static bool FindExecutable(string name)
    {
        if (System.OperatingSystem.IsWindows()) return false;
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, name);
            if (!File.Exists(candidate)) continue;
            var mode = File.GetUnixFileMode(candidate);
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                return true;
        }
        return false;
    }
}

public sealed record ToolStatus(string Name, bool Available);
