using System.Collections.Concurrent;
using PiWinImage.Windows;

if (args is ["--wsl", var distro])
{
    var monitorStopped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using (await WslDeviceMonitor.StartAsync(distro, (_, _, _) => { },
        message => monitorStopped.TrySetResult(message)))
    {
        await Task.Delay(1000);
        if (monitorStopped.Task.IsCompleted) throw new Exception(await monitorStopped.Task);
    }
    Console.WriteLine("WSL device monitor startup and shutdown passed.");
    return;
}

if (args.Length != 0)
{
    if (args[1] == "invalid")
    {
        Console.WriteLine("unexpected output");
        return;
    }

    Console.WriteLine("monitor will print the received events for:");
    Console.WriteLine("UDEV - the event which udev sends out after rule processing");
    Console.WriteLine();
    Console.Out.Flush();
    if (args[1] == "incomplete")
    {
        Console.WriteLine("DEVPATH=/devices/reader");
        Console.WriteLine("SUBSYSTEM=usb");
        Console.WriteLine();
        Console.Out.Flush();
        await Task.Delay(TimeSpan.FromSeconds(30));
        return;
    }
    if (args[1] == "events")
    {
        Console.WriteLine("UDEV event");
        Console.WriteLine("DEVPATH=/devices/reader/block/sda");
        Console.WriteLine("SUBSYSTEM=block");
        Console.WriteLine("ACTION=change");
        Console.WriteLine();
        Console.WriteLine("DEVPATH=/devices/unrelated");
        Console.WriteLine("SUBSYSTEM=net");
        Console.WriteLine();
        Console.WriteLine("DEVPATH=/devices/reader");
        Console.WriteLine("SUBSYSTEM=usb");
        Console.WriteLine("ACTION=remove");
        Console.WriteLine();
        Console.Out.Flush();
        Console.Error.Write("simulated failure");
        return;
    }
    await Task.Delay(TimeSpan.FromSeconds(30));
    return;
}

if (!RestoreDeviceEvents.IsExpected("/devices/reader/block/sda/sda1", "block", "remove", "/dev/sda") ||
    !RestoreDeviceEvents.IsExpected("/devices/reader/block/sda", "block", "change", "/dev/sda") ||
    !RestoreDeviceEvents.IsExpected("/devices/reader/block/mmcblk0/mmcblk0p2", "block", "add", "/dev/mmcblk0") ||
    RestoreDeviceEvents.IsExpected("/devices/reader/block/sda", "block", "remove", "/dev/sda") ||
    RestoreDeviceEvents.IsExpected("/devices/reader/block/sdb/sdb1", "block", "add", "/dev/sda") ||
    RestoreDeviceEvents.IsExpected("/devices/reader", "usb", "remove", "/dev/sda") ||
    RestoreDeviceEvents.IsExpected("/devices/reader/block/sda/sda1", "block", "remove", null))
    throw new Exception("Only partition-table events for the restore target may be treated as expected.");

var executable = Environment.ProcessPath ?? throw new Exception("Test executable path unavailable.");
var events = new ConcurrentQueue<(string, string, string)>();
var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
await using (await WslDeviceMonitor.StartAsync("events", (path, subsystem, action) => events.Enqueue((path, subsystem, action)),
    message => failure.TrySetResult(message), executable))
{
    var message = await failure.Task.WaitAsync(TimeSpan.FromSeconds(10));
    if (!message.Contains("stopped unexpectedly")) throw new Exception("Monitor failure was not reported.");
}
if (!events.SequenceEqual(new[] { ("/devices/reader/block/sda", "block", "change"), ("/devices/reader", "usb", "remove") }))
    throw new Exception("Device event framing or subsystem filtering failed.");

var stoppedFailure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
var stopped = await WslDeviceMonitor.StartAsync("stop", (_, _, _) => { },
    message => stoppedFailure.TrySetResult(message), executable);
await stopped.DisposeAsync();
if (stoppedFailure.Task.IsCompleted) throw new Exception("An intentional stop must not report a monitor failure.");

var malformedFailure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
await using (await WslDeviceMonitor.StartAsync("incomplete", (_, _, _) => { },
    message => malformedFailure.TrySetResult(message), executable))
{
    var message = await malformedFailure.Task.WaitAsync(TimeSpan.FromSeconds(10));
    if (!message.Contains("incomplete event")) throw new Exception("Malformed device events must fail monitoring.");
}

try
{
    await WslDeviceMonitor.StartAsync("invalid", (_, _, _) => { }, _ => { }, executable);
    throw new Exception("Invalid monitor startup must fail.");
}
catch (InvalidOperationException ex) when (ex.Message.Contains("readiness")) { }

Console.WriteLine("Device monitor tests passed.");
