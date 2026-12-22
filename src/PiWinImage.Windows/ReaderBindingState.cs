namespace PiWinImage.Windows;

internal enum ReaderBindingState
{
    Unknown,
    Missing,
    DifferentDevice,
    NotShared,
    Shared,
    Attached
}

internal static class ReaderBindingStateEvaluator
{
    public static ReaderBindingState Evaluate(UsbDeviceSnapshot? reader, string expectedVidPid)
    {
        if (reader is null) return ReaderBindingState.Missing;
        if (!string.Equals(reader.VidPid, expectedVidPid, StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.DifferentDevice;
        if (string.Equals(reader.State, "Not shared", StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.NotShared;
        if (string.Equals(reader.State, "Shared", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(reader.State, "Shared (forced)", StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.Shared;
        if (string.Equals(reader.State, "Attached", StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.Attached;
        return ReaderBindingState.Unknown;
    }
}
