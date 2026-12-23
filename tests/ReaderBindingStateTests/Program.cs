using PiWinImage.Windows;
using System.Text.Json;

if (args is ["--live-config", var settingsPath, var expectedBusId])
{
    var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsPath))
        ?? throw new Exception("Settings are empty.");
    if (settings.ReaderInstanceId is not string instanceId || settings.ReaderVidPid is not string vidPid)
        throw new Exception("Settings do not contain the reader identity.");
    if (settings.ReaderBusId == expectedBusId)
        throw new Exception("The saved Bus ID must be stale for this test.");
    var actual = await new UsbDeviceService().GetReaderAsync(instanceId);
    if (actual?.BusId != expectedBusId || ReaderBindingStateEvaluator.Evaluate(actual, vidPid) != ReaderBindingState.ForceBound)
        throw new Exception("The saved reader identity did not resolve to the expected force-bound device.");
    Console.WriteLine("Saved reader identity resolved to the current Bus ID and force-bound state.");
    return;
}

var matching = new UsbDeviceSnapshot { InstanceId = "USB\\VID_21C4&PID_B060\\ONE", BusId = "5-3", VidPid = "21C4:B060", State = "Shared (forced)" };
var other = new UsbDeviceSnapshot { InstanceId = "USB\\VID_21C4&PID_B060\\TWO", BusId = "7-3", VidPid = "21C4:B060" };
if (ReaderBindingStateEvaluator.FindReader([other, matching], "usb\\vid_21c4&pid_b060\\one") != matching)
    throw new Exception("Reader lookup must use the instance ID, not a stale Bus ID or matching VID:PID.");
if (ReaderBindingStateEvaluator.FindReader([other], matching.InstanceId!) is not null)
    throw new Exception("A different instance must not be accepted as the reader.");
try
{
    ReaderBindingStateEvaluator.FindReader([matching, matching], matching.InstanceId!);
    throw new Exception("Duplicate reader identities must be rejected.");
}
catch (InvalidOperationException) { }

var reader = new UsbDeviceSnapshot { VidPid = "21C4:B060" };
foreach (var (reported, expected) in new[]
{
    ("Not shared", ReaderBindingState.NotShared),
    ("Shared", ReaderBindingState.Shared),
    ("Shared (forced)", ReaderBindingState.ForceBound),
    ("Attached", ReaderBindingState.Attached),
    ("unexpected", ReaderBindingState.Unknown)
})
{
    reader.State = reported;
    var actual = ReaderBindingStateEvaluator.Evaluate(reader, "21c4:b060");
    if (actual != expected) throw new Exception($"{reported}: expected {expected}, got {actual}.");
}

if (ReaderBindingStateEvaluator.Evaluate(null, "21C4:B060") != ReaderBindingState.Missing)
    throw new Exception("A missing reader must not be actionable.");
if (ReaderBindingStateEvaluator.Evaluate(reader, "0000:0000") != ReaderBindingState.DifferentDevice)
    throw new Exception("A different device must not be actionable.");

foreach (var (hasReader, state, expectedState, expectedMessage, expectedWarning) in new[]
{
    (false, ReaderBindingState.Unknown, "-", "Please select a reader", false),
    (true, ReaderBindingState.NotShared, "Unbound", "Reader must be bound to perform operations", false),
    (true, ReaderBindingState.ForceBound, "Force Bound", "Bound and ready (Reader hidden from Windows)", true),
    (true, ReaderBindingState.Shared, "Shared", "Reader is shared with usbipd.", false),
    (true, ReaderBindingState.Attached, "Attached", "Reader is attached.", false),
    (true, ReaderBindingState.Unknown, "Unknown", "Reader state is unknown.", false)
})
{
    var presentation = ReaderStatusPresentation.Create(hasReader, state);
    if (presentation != (expectedState, expectedMessage, expectedWarning))
        throw new Exception($"Unexpected presentation for {state}: {presentation}.");
}
var failed = ReaderStatusPresentation.Create(true, ReaderBindingState.Unknown, "Discovery failed.");
if (failed.Message != "Discovery failed.")
    throw new Exception("Discovery errors must remain visible.");

Console.WriteLine("Reader binding state tests passed.");
