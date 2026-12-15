using KrystalPlayout.Shared;

namespace KrystalPlayout.Core;

public interface IAudioProductionService : IDisposable
{
    IReadOnlyList<AudioInputDeviceDto> GetInputDevices();
    RecorderStatusDto GetStatus();
    RecorderStatusDto SetChaseMode(bool enabled);
    RecorderStatusDto StartCapture(int deviceIndex, bool armedOnly, double armedThresholdDb = -30.0, bool chaseEnabled = false);
    RecorderStatusDto StopCapture();
    NormalizeAudioResultDto NormalizeAudioFile(string sourceFilePath, double targetPeakDb = -1.0);
    AutoCueResultDto DetectCueInAndEom(string filePath, double thresholdDb = -45.0);
    SeguePreviewRenderResultDto RenderSeguePreviewWav(SeguePreviewRenderRequestDto request);
}
