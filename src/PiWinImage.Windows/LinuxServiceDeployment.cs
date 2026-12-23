namespace PiWinImage.Windows;

internal sealed class LinuxServiceDeployment
{
    private LinuxServiceDeployment(string directory, string binaryName)
    {
        DirectoryPath = directory;
        BinaryPath = Path.Combine(directory, binaryName);
        CoordinatorPath = Path.Combine(directory, "PiWinImage.Start");
    }

    public string DirectoryPath { get; }
    public string BinaryPath { get; }
    public string CoordinatorPath { get; }

    public static string FindPublishedBinary(string baseDirectory, bool allowDevelopmentFallback)
    {
        var packagedBinary = Path.Combine(baseDirectory, "linux-x64", "PiWinImage.Linux");
        if (File.Exists(packagedBinary)) return packagedBinary;

        if (allowDevelopmentFallback)
        {
            var directory = new DirectoryInfo(baseDirectory);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "PiWinImage.slnx")))
                {
                    var binary = Path.Combine(directory.FullName, "artifacts", "linux-x64", "PiWinImage.Linux");
                    if (File.Exists(binary)) return binary;
                    break;
                }
                directory = directory.Parent;
            }
        }

        throw new FileNotFoundException("The published Linux service was not found. See README.md for build instructions.", packagedBinary);
    }

    public static LinuxServiceDeployment Create(string binaryPath)
    {
        var source = Path.GetDirectoryName(binaryPath)
            ?? throw new ArgumentException("The Linux binary must have a parent directory.", nameof(binaryPath));
        if (!File.Exists(binaryPath) || !File.Exists(binaryPath + ".dll"))
            throw new FileNotFoundException("The published Linux service or its assembly was not found.", binaryPath);

        var directory = Path.Combine(Path.GetTempPath(), "PiWinImage", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            // A unique path avoids stale WSL mappings when an earlier service still has the publish open.
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(directory, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
            var deployment = new LinuxServiceDeployment(directory, Path.GetFileName(binaryPath));
            File.Copy(deployment.BinaryPath, deployment.CoordinatorPath);
            return deployment;
        }
        catch
        {
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    public void Delete() => Directory.Delete(DirectoryPath, recursive: true);
}
