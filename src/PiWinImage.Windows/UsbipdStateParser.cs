using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiWinImage.Windows;

internal static class UsbipdStateParser
{
    public static List<UsbDeviceSnapshot> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("Devices", out var devices) || devices.ValueKind != JsonValueKind.Array)
            throw new JsonException("usbipd state did not contain a device list.");

        var result = new List<UsbDeviceSnapshot>();
        var busIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var instanceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices.EnumerateArray())
        {
            if (device.ValueKind != JsonValueKind.Object)
                throw new JsonException("usbipd state contained an invalid device.");
            var busId = ReadNullableString(device, "BusId");
            if (busId is null) continue;
            var instanceId = ReadNullableString(device, "InstanceId");
            var match = Regex.Match(instanceId ?? "", @"^USB\\VID_(?<vid>[0-9A-F]{4})&PID_(?<pid>[0-9A-F]{4})\\.+$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!Regex.IsMatch(busId, @"^\d+-[\d.]+$") || !match.Success ||
                !busIds.Add(busId) || !instanceIds.Add(instanceId!))
                throw new JsonException("usbipd state contained an invalid or duplicate device identity.");
            var persisted = ReadNullableString(device, "PersistedGuid");
            if (persisted is not null && !Guid.TryParse(persisted, out _))
                throw new JsonException("usbipd state contained an invalid binding identity.");
            var client = ReadNullableString(device, "ClientIPAddress");
            if (client is not null && !System.Net.IPAddress.TryParse(client, out _))
                throw new JsonException("usbipd state contained an invalid client address.");
            if (!device.TryGetProperty("IsForced", out var forced) ||
                forced.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("usbipd state did not contain the reader's forced-binding state.");
            var description = ReadNullableString(device, "Description");
            result.Add(new UsbDeviceSnapshot
            {
                BusId = busId,
                InstanceId = instanceId,
                VidPid = $"{match.Groups["vid"].Value}:{match.Groups["pid"].Value}".ToUpperInvariant(),
                Description = description ?? "",
                State = client is not null ? "Attached"
                    : persisted is null ? "Not shared"
                    : forced.GetBoolean() ? "Shared (forced)" : "Shared"
            });
        }
        return result;
    }

    private static string? ReadNullableString(JsonElement device, string name)
    {
        if (!device.TryGetProperty(name, out var value) ||
            value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new JsonException($"usbipd state contained an invalid {name}.");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetString();
    }
}
