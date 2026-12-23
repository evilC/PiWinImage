namespace PiWinImage.Windows;

internal enum ReaderBindingState
{
    Unknown,
    Missing,
    DifferentDevice,
    NotShared,
    Shared,
    ForceBound,
    Attached
}

internal static class ReaderBindingStateEvaluator
{
    public static UsbDeviceSnapshot? FindReader(IEnumerable<UsbDeviceSnapshot> devices, string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            throw new InvalidOperationException("The saved reader instance ID is missing.");
        var matches = devices.Where(device =>
            string.Equals(device.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("Multiple USB devices have the configured reader instance ID.");
        return matches.SingleOrDefault();
    }

    public static ReaderBindingState Evaluate(UsbDeviceSnapshot? reader, string expectedVidPid)
    {
        if (reader is null) return ReaderBindingState.Missing;
        if (!string.Equals(reader.VidPid, expectedVidPid, StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.DifferentDevice;
        if (string.Equals(reader.State, "Not shared", StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.NotShared;
        if (string.Equals(reader.State, "Shared", StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.Shared;
        if (string.Equals(reader.State, "Shared (forced)", StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.ForceBound;
        if (string.Equals(reader.State, "Attached", StringComparison.OrdinalIgnoreCase))
            return ReaderBindingState.Attached;
        return ReaderBindingState.Unknown;
    }

}

internal static class ReaderStatusPresentation
{
    public static (string State, string Message, bool ShowWarning) Create(
        bool hasReader, ReaderBindingState state, string? stateMessage = null)
    {
        if (!hasReader) return ("-", "Please select a reader", false);

        var stateText = state switch
        {
            ReaderBindingState.NotShared => "Unbound",
            ReaderBindingState.ForceBound => "Force Bound",
            ReaderBindingState.Shared => "Shared",
            ReaderBindingState.Attached => "Attached",
            ReaderBindingState.Missing => "Unavailable",
            ReaderBindingState.DifferentDevice => "Changed",
            _ => "Unknown"
        };
        var message = stateMessage ?? state switch
        {
            ReaderBindingState.NotShared => "Reader must be bound to perform operations",
            ReaderBindingState.ForceBound => "Bound and ready (Reader hidden from Windows)",
            ReaderBindingState.Shared => "Reader is shared with usbipd.",
            ReaderBindingState.Attached => "Reader is attached.",
            _ => "Reader state is unknown."
        };
        return (stateText, message, state == ReaderBindingState.ForceBound && stateMessage is null);
    }
}
