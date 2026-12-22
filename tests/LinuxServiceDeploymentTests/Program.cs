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
    Console.WriteLine("Linux service deployment tests passed.");
}
finally
{
    first?.Delete();
    second?.Delete();
    Directory.Delete(directory, recursive: true);
}
