using System.Globalization;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using NAudio.Wave;
using KrystalPlayout.Shared;

namespace KrystalPlayout.Audio;

public sealed record GeneratedTimeAnnouncement(
    string FilePath,
    string SpokenText,
    long DurationMs,
    DateTime TargetTimeLocal);

/// <summary>
/// Broadcast Time Announcer Engine for Krystal Playout.
/// Supports:
/// 1. Pre-recorded studio voice bank files (HRC_{HH}_{MM}.wav / .mp3) in a configured VoiceFolderOverride.
/// 2. Greenwich Time Signal (GTS) broadcast pips (5x 100ms 1000Hz pips + 1x 500ms top-of-hour tone) or soft chime bed.
/// 3. Windows Speech Synthesizer (SAPI) spoken time synthesis rendered directly to broadcast-grade 44.1kHz 16-bit stereo WAV.
/// </summary>
public sealed class BroadcastTimeAnnouncer
{
    private readonly string _outputDirectory;

    public BroadcastTimeAnnouncer(string? outputDirectory = null)
    {
        _outputDirectory = outputDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "KrystalTechnologies",
            "KrystalPlayout",
            "TimeAnnouncements");
        Directory.CreateDirectory(_outputDirectory);
    }

    public static IReadOnlyList<string> GetInstalledVoices()
    {
        try
        {
            using var synth = new SpeechSynthesizer();
            return synth.GetInstalledVoices()
                .Where(v => v.Enabled)
                .Select(v => v.VoiceInfo.Name)
                .ToList();
        }
        catch
        {
            return new[] { "Default Broadcast Voice" };
        }
    }

    public static string BuildSpokenTimePhrase(DateTime targetTime, TimeAnnouncerConfigDto config)
    {
        string timeText;
        if (config.Use24HourFormat)
        {
            timeText = targetTime.Minute == 0
                ? $"{targetTime:HH} hundred hours"
                : $"{targetTime:HH:mm}";
        }
        else
        {
            int hour12 = targetTime.Hour % 12;
            if (hour12 == 0) hour12 = 12;
            string amPm = targetTime.Hour >= 12 ? "PM" : "AM";

            if (targetTime.Minute == 0)
            {
                timeText = $"{hour12} o'clock {amPm}";
            }
            else if (targetTime.Minute == 15)
            {
                timeText = $"quarter past {hour12} {amPm}";
            }
            else if (targetTime.Minute == 30)
            {
                timeText = $"half past {hour12} {amPm}";
            }
            else if (targetTime.Minute == 45)
            {
                int nextHour12 = (targetTime.Hour + 1) % 12;
                if (nextHour12 == 0) nextHour12 = 12;
                timeText = $"quarter to {nextHour12} ({hour12}:{targetTime.Minute:D2} {amPm})";
            }
            else
            {
                timeText = $"{hour12}:{targetTime.Minute:D2} {amPm}";
            }
        }

        string template = string.IsNullOrWhiteSpace(config.CustomPhraseTemplate)
            ? (config.IncludeStationName ? "The time is {TIME} on {STATION}." : "The time is {TIME}.")
            : config.CustomPhraseTemplate;

        string phrase = template
            .Replace("{TIME}", timeText, StringComparison.OrdinalIgnoreCase)
            .Replace("{STATION}", config.IncludeStationName ? config.StationName : "", StringComparison.OrdinalIgnoreCase)
            .Trim();

        return phrase;
    }

    public GeneratedTimeAnnouncement SynthesizeTimeAnnouncementFile(DateTime targetTime, TimeAnnouncerConfigDto config)
    {
        string spokenPhrase = BuildSpokenTimePhrase(targetTime, config);

        // 1. Check if the station has pre-recorded voice files in VoiceFolderOverride (e.g., HRC_14_00.wav or 14_00.mp3)
        if (!string.IsNullOrWhiteSpace(config.VoiceFolderOverride) && Directory.Exists(config.VoiceFolderOverride))
        {
            string[] candidateNames =
            {
                $"HRC_{targetTime:HH}_{targetTime:mm}.wav",
                $"HRC_{targetTime:HH}_{targetTime:mm}.mp3",
                $"{targetTime:HH}_{targetTime:mm}.wav",
                $"{targetTime:HH}_{targetTime:mm}.mp3",
                $"TIME_{targetTime:HH}{targetTime:mm}.wav"
            };

            foreach (var name in candidateNames)
            {
                string candidatePath = Path.Combine(config.VoiceFolderOverride, name);
                if (File.Exists(candidatePath))
                {
                    var inspect = BroadcastAudioDecoder.Inspect(candidatePath);
                    if (inspect.IsValid)
                    {
                        return new GeneratedTimeAnnouncement(candidatePath, spokenPhrase, inspect.DurationMs, targetTime);
                    }
                }
            }
        }

        // 2. Render broadcast pips/chime intro + spoken TTS voice into a 44.1kHz 16-bit Stereo WAV
        string fileName = $"time_check_{targetTime:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.wav";
        string outputPath = Path.Combine(_outputDirectory, fileName);

        CleanupOldGeneratedFiles();

        const int sampleRate = 44100;
        const int channels = 2;
        var combinedSamples = new List<short>(sampleRate * channels * 6);

        // Optional Greenwich Time Signal (GTS) Pips or Broadcast Chime Intro
        if (config.IncludePipsBeforeTopOfHour)
        {
            AppendBroadcastPipsOrChime(combinedSamples, sampleRate, isTopOfHour: targetTime.Minute == 0);
        }

        // Synthesize voice via System.Speech into 44.1kHz 16-bit Stereo PCM bytes
        byte[]? speechPcmBytes = TrySynthesizeSpeechPcm(spokenPhrase, config.SelectedVoiceName, sampleRate, channels);
        if (speechPcmBytes is { Length: >= 2 })
        {
            int shortCount = speechPcmBytes.Length / 2;
            var speechShorts = new short[shortCount];
            Buffer.BlockCopy(speechPcmBytes, 0, speechShorts, 0, shortCount * 2);
            combinedSamples.AddRange(speechShorts);
        }
        else
        {
            // Fallback harmonic chime if Windows Speech engine is unavailable on a stripped server OS
            AppendBroadcastPipsOrChime(combinedSamples, sampleRate, isTopOfHour: true);
        }

        var waveFormat = new WaveFormat(sampleRate, 16, channels);
        using (var writer = new WaveFileWriter(outputPath, waveFormat))
        {
            var array = combinedSamples.ToArray();
            writer.WriteSamples(array, 0, array.Length);
        }

        long durationMs = (long)combinedSamples.Count * 1000L / (sampleRate * channels);
        return new GeneratedTimeAnnouncement(outputPath, spokenPhrase, Math.Max(500, durationMs), targetTime);
    }

    private static byte[]? TrySynthesizeSpeechPcm(string text, string? preferredVoice, int sampleRate, int channels)
    {
        try
        {
            using var synth = new SpeechSynthesizer();
            if (!string.IsNullOrWhiteSpace(preferredVoice))
            {
                try { synth.SelectVoice(preferredVoice); } catch { }
            }
            synth.Rate = 0;
            synth.Volume = 100;

            using var ms = new MemoryStream();
            var formatInfo = new SpeechAudioFormatInfo(
                sampleRate,
                AudioBitsPerSample.Sixteen,
                channels == 2 ? AudioChannel.Stereo : AudioChannel.Mono);

            synth.SetOutputToAudioStream(ms, formatInfo);
            synth.Speak(text);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static void AppendBroadcastPipsOrChime(List<short> target, int sampleRate, bool isTopOfHour)
    {
        if (isTopOfHour)
        {
            // Classic Radio Top-of-Hour 3-pip + long tone stinger (concise 1.6s intro)
            for (int pip = 0; pip < 3; pip++)
            {
                AppendTone(target, sampleRate, frequencyHz: 1000.0, durationMs: 90, amplitude: 0.28);
                AppendSilence(target, sampleRate, durationMs: 210);
            }
            AppendTone(target, sampleRate, frequencyHz: 1000.0, durationMs: 380, amplitude: 0.32);
            AppendSilence(target, sampleRate, durationMs: 180);
        }
        else
        {
            // Soft 2-note broadcast time-check chime (C5 -> G5)
            AppendTone(target, sampleRate, frequencyHz: 523.25, durationMs: 120, amplitude: 0.24);
            AppendTone(target, sampleRate, frequencyHz: 783.99, durationMs: 180, amplitude: 0.24);
            AppendSilence(target, sampleRate, durationMs: 120);
        }
    }

    private static void AppendTone(List<short> target, int sampleRate, double frequencyHz, int durationMs, double amplitude)
    {
        int frames = (sampleRate * durationMs) / 1000;
        int fadeFrames = Math.Min(frames / 5, sampleRate / 100);
        for (int i = 0; i < frames; i++)
        {
            double env = 1.0;
            if (i < fadeFrames) env = (double)i / fadeFrames;
            else if (i > frames - fadeFrames) env = (double)(frames - i) / fadeFrames;

            short s = (short)(amplitude * env * short.MaxValue * Math.Sin(2 * Math.PI * i * frequencyHz / sampleRate));
            target.Add(s);
            target.Add(s);
        }
    }

    private static void AppendSilence(List<short> target, int sampleRate, int durationMs)
    {
        int samples = (sampleRate * durationMs / 1000) * 2;
        for (int i = 0; i < samples; i++) target.Add(0);
    }

    private void CleanupOldGeneratedFiles()
    {
        try
        {
            var files = new DirectoryInfo(_outputDirectory).GetFiles("time_check_*.wav");
            var cutoff = DateTime.UtcNow.AddMinutes(-30);
            foreach (var f in files)
            {
                if (f.CreationTimeUtc < cutoff)
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }
}

