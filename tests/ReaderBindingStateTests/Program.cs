using PiWinImage.Windows;

var reader = new UsbDeviceSnapshot { VidPid = "21C4:B060" };
foreach (var (reported, expected) in new[]
{
    ("Not shared", ReaderBindingState.NotShared),
    ("Shared", ReaderBindingState.Shared),
    ("Shared (forced)", ReaderBindingState.Shared),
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

Console.WriteLine("Reader binding state tests passed.");
