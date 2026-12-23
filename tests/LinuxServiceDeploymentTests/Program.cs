using PiWinImage.Windows;

if (args is ["--prepare", var binaryPath])
{
    Console.WriteLine(LinuxServiceDeployment.Create(binaryPath).BinaryPath);
    return;
}

var directory = Path.Combine(Path.GetTempPath(), "piwinimage-deployment-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
LinuxServiceDeployment? first = null;
LinuxServiceDeployment? second = null;
try
{
    var binary = Path.Combine(directory, "PiWinImage.Linux");
    File.WriteAllText(binary, "host");
    File.WriteAllText(binary + ".dll", "original");
    Directory.CreateDirectory(Path.Combine(directory, "assets"));
    File.WriteAllText(Path.Combine(directory, "assets", "style.css"), "style");
    first = LinuxServiceDeployment.Create(binary);
    File.WriteAllText(binary + ".dll", "updated");
    second = LinuxServiceDeployment.Create(binary);
    if (first.BinaryPath == second.BinaryPath ||
        File.ReadAllText(first.BinaryPath + ".dll") != "original" ||
        File.ReadAllText(second.BinaryPath + ".dll") != "updated" ||
        File.ReadAllText(second.CoordinatorPath) != "host" ||
        File.ReadAllText(Path.Combine(second.DirectoryPath, "assets", "style.css")) != "style")
        throw new Exception("Each deployment must be a complete, independent copy.");

    try
    {
        LinuxServiceDeployment.Create(Path.Combine(directory, "missing"));
        throw new Exception("A missing service must be reported.");
    }
    catch (FileNotFoundException) { }

    var hostDirectory = Path.Combine(directory, "host");
    var packagedDirectory = Path.Combine(hostDirectory, "linux-x64");
    var developmentDirectory = Path.Combine(directory, "artifacts", "linux-x64");
    Directory.CreateDirectory(packagedDirectory);
    Directory.CreateDirectory(developmentDirectory);
    File.WriteAllText(Path.Combine(directory, "PiWinImage.slnx"), "");
    var packagedBinary = Path.Combine(packagedDirectory, "PiWinImage.Linux");
    var developmentBinary = Path.Combine(developmentDirectory, "PiWinImage.Linux");
    File.WriteAllText(packagedBinary, "release");
    File.WriteAllText(developmentBinary, "debug");
    if (LinuxServiceDeployment.FindPublishedBinary(hostDirectory, true) != packagedBinary ||
        LinuxServiceDeployment.FindPublishedBinary(hostDirectory, false) != packagedBinary)
        throw new Exception("The packaged service must take precedence over a development publish.");
    File.Delete(packagedBinary);
    if (LinuxServiceDeployment.FindPublishedBinary(hostDirectory, true) != developmentBinary)
        throw new Exception("A development build must find the repository's Linux publish.");
    try
    {
        LinuxServiceDeployment.FindPublishedBinary(hostDirectory, false);
        throw new Exception("A release must not fall back to a development service.");
    }
    catch (FileNotFoundException) { }
    Console.WriteLine("Linux service deployment tests passed.");
}
finally
{
    first?.Delete();
    second?.Delete();
    Directory.Delete(directory, recursive: true);
}
