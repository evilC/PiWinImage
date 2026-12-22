using PiWinImage.Windows;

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
