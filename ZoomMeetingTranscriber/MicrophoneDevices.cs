using NAudio.CoreAudioApi;

namespace ZoomMeetingTranscriber;

public sealed record MicrophoneDeviceChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

public static class MicrophoneDevices
{
    public const string WindowsDefaultInput = "@windows-default-input";

    public static IReadOnlyList<MicrophoneDeviceChoice> List()
    {
        var choices = new List<MicrophoneDeviceChoice>
        {
            new("", "Automatic - Windows communications microphone"),
            new(WindowsDefaultInput, "Automatic - Windows default input")
        };

        using var enumerator = new MMDeviceEnumerator();
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device)
            {
                choices.Add(new(device.ID, device.FriendlyName));
            }
        }

        return choices;
    }

    public static MMDevice Resolve(string selectedId)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice device;
        if (string.IsNullOrEmpty(selectedId))
        {
            try
            {
                device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            }
        }
        else if (selectedId == WindowsDefaultInput)
        {
            device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
        }
        else
        {
            device = enumerator.GetDevice(selectedId);
        }

        if (device.State != DeviceState.Active || device.DataFlow != DataFlow.Capture)
        {
            device.Dispose();
            throw new InvalidOperationException("The selected microphone is disconnected or disabled.");
        }

        return device;
    }
}

public sealed record MicrophoneStatus(string Message, bool IsCapturing, bool NeedsAttention);
