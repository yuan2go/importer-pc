using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

public partial class SupplyStationWindow
{
    readonly Dictionary<string, OperatorCuePlayer> cuePlayers = [];
    int cueVolume;
    void InitializeAudio()
    {
        try { ApplyCueVolume(PresentationPreferences.ReadCueVolume("sportmaster")); }
        catch (Exception error) when (error is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { ApplyCueVolume(0); ViewModel.SetPreferenceNotice("audio", "提示音设置无法读取，已静音并保留原文件。"); }
        void Changed(string application, int volume)
        {
            if (application != "sportmaster") return;
            Dispatcher.InvokeAsync(() => { ViewModel.SetPreferenceNotice("audio", null); ApplyCueVolume(volume); });
        }
        PresentationPreferences.CueVolumeChanged += Changed;
        Closed += (_, _) => { PresentationPreferences.CueVolumeChanged -= Changed; foreach (var player in cuePlayers.Values) player.Dispose(); cuePlayers.Clear(); };
    }
    void ApplyCueVolume(int volume)
    {
        cueVolume = volume;
        foreach (var player in cuePlayers.Values) player.SetVolume(volume);
    }
    internal void PlayCue(OperatorCue cue, string position)
    {
        if (closed || position is not ("left" or "right")) return;
        if (!cuePlayers.TryGetValue(position, out var player)) cuePlayers.Add(position, player = new(message => ViewModel.Message = message));
        player.Play(cue, cueVolume);
    }
}
