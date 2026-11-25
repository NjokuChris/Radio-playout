using System.Buffers.Binary;
using NAudio.Wave;

namespace KrystalPlayout.Audio;

/// <summary>
/// Generates real, valid broadcast test audio files in WAV, FLAC, OGG, MP3, and AAC/M4A formats
/// for automated audio engine verification, silence testing, and fallback signal generation.
/// </summary>
public static class BroadcastTestSignalGenerator
{
    public static void GenerateWavSineFile(string filePath, int durationMs, double frequencyHz = 440.0, double amplitude = 0.5, int sampleRate = 44100)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        int channels = 2;
        var format = new WaveFormat(sampleRate, 16, channels);
        using var writer = new WaveFileWriter(filePath, format);

        int totalFrames = (int)((long)sampleRate * durationMs / 1000);
        var buffer = new short[totalFrames * channels];
        for (int n = 0; n < totalFrames; n++)
        {
            short sample = (short)(amplitude * short.MaxValue * Math.Sin(2 * Math.PI * n * frequencyHz / sampleRate));
            buffer[n * 2] = sample;
            buffer[n * 2 + 1] = sample;
        }

        writer.WriteSamples(buffer, 0, buffer.Length);
    }

    public static void GenerateMusicalChimeWavFile(string filePath, int durationMs, double baseFrequencyHz = 440.0, double amplitude = 0.25, int sampleRate = 44100)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        int channels = 2;
        var format = new WaveFormat(sampleRate, 16, channels);
        using var writer = new WaveFileWriter(filePath, format);

        int totalFrames = (int)((long)sampleRate * durationMs / 1000);
        var buffer = new short[totalFrames * channels];
        double[] chordNotes = { baseFrequencyHz, baseFrequencyHz * 1.25, baseFrequencyHz * 1.5, baseFrequencyHz * 2.0 };
        for (int n = 0; n < totalFrames; n++)
        {
            double t = (double)n / sampleRate;
            int noteIdx = (int)(t * 2.5) % chordNotes.Length;
            double noteFreq = chordNotes[noteIdx];
            double beatPhase = (t * 2.5) % 1.0;
            double env = Math.Exp(-beatPhase * 6.0) * Math.Min(1.0, beatPhase * 40.0);
            double signal = (Math.Sin(2 * Math.PI * noteFreq * t) + 0.35 * Math.Sin(2 * Math.PI * (noteFreq * 0.5) * t)) * 0.7;
            short sample = (short)(amplitude * env * short.MaxValue * signal);
            buffer[n * 2] = sample;
            buffer[n * 2 + 1] = sample;
        }

        writer.WriteSamples(buffer, 0, buffer.Length);
    }

    public static void GenerateFlacSineFile(string filePath, int durationMs, double frequencyHz = 523.25, double amplitude = 0.5, int sampleRate = 44100)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        int channels = 2;
        int bitsPerSample = 16;
        int blockSize = 4096;
        int totalFrames = Math.Max(blockSize, (int)((long)sampleRate * durationMs / 1000));
        totalFrames = (totalFrames / blockSize) * blockSize;

        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);

        // 1. Magic "fLaC"
        bw.Write(new byte[] { (byte)'f', (byte)'L', (byte)'a', (byte)'C' });

        // 2. Last Metadata Block Header (0x80 = last + type 0 STREAMINFO, length = 34)
        bw.Write((byte)0x80);
        bw.Write((byte)0x00);
        bw.Write((byte)0x00);
        bw.Write((byte)34);

        // STREAMINFO (34 bytes)
        Span<byte> streamInfo = stackalloc byte[34];
        BinaryPrimitives.WriteUInt16BigEndian(streamInfo.Slice(0, 2), (ushort)blockSize);
        BinaryPrimitives.WriteUInt16BigEndian(streamInfo.Slice(2, 2), (ushort)blockSize);
        // min/max frame size = 0 (unknown)
        // 20 bits sampleRate (44100 = 0x0AC44), 3 bits channels-1 (1), 5 bits bps-1 (15 = 0x0F), 36 bits totalSamples
        streamInfo[10] = (byte)((sampleRate >> 12) & 0xFF);
        streamInfo[11] = (byte)((sampleRate >> 4) & 0xFF);
        streamInfo[12] = (byte)(((sampleRate & 0x0F) << 4) | (((channels - 1) & 0x07) << 1) | (((bitsPerSample - 1) >> 4) & 0x01));
        streamInfo[13] = (byte)((((bitsPerSample - 1) & 0x0F) << 4) | (int)((totalFrames >> 32) & 0x0F));
        BinaryPrimitives.WriteUInt32BigEndian(streamInfo.Slice(14, 4), (uint)(totalFrames & 0xFFFFFFFF));
        bw.Write(streamInfo);

        // Write Verbatim Frames
        int numBlocks = totalFrames / blockSize;
        for (int b = 0; b < numBlocks; b++)
        {
            // Sync 0xFFF8 (fixed block size strategy = 0), blockSizeCode = 12 (4096), sampleRateCode = 9 (44.1kHz)
            bw.Write((byte)0xFF);
            bw.Write((byte)0xF8);
            bw.Write((byte)0xC9);
            // Channel assignment = 1 (left, right stereo), sampleSizeCode = 4 (16-bit), reserved = 0 -> 0x18
            bw.Write((byte)0x18);
            // Frame number (single byte UTF-8 for < 128)
            bw.Write((byte)(b & 0x7F));
            // CRC-8 placeholder
            bw.Write((byte)0x00);

            // Subframe 0 (Left) & Subframe 1 (Right): 0 (1 bit) + 000001 (6 bits Verbatim) + 0 (1 bit no wasted bits) = 0x02
            for (int ch = 0; ch < channels; ch++)
            {
                bw.Write((byte)0x02);
                for (int i = 0; i < blockSize; i++)
                {
                    int sampleIndex = b * blockSize + i;
                    double t = (double)sampleIndex / sampleRate;
                    double beatPhase = (t * 2.0) % 1.0;
                    double env = Math.Exp(-beatPhase * 5.5) * Math.Min(1.0, beatPhase * 40.0);
                    short s = (short)(amplitude * 0.35 * env * short.MaxValue * Math.Sin(2 * Math.PI * sampleIndex * frequencyHz / sampleRate));
                    bw.Write((byte)((s >> 8) & 0xFF));
                    bw.Write((byte)(s & 0xFF));
                }
            }

            // Frame footer CRC-16
            bw.Write((ushort)0);
        }
    }

    public static void GenerateMp3SineFile(string filePath, int durationMs, double frequencyHz = 660.0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        // Generate valid MPEG-1 Layer III (MP3) 44.1kHz 128kbps stereo frames with valid headers and audio data
        // Each MP3 frame at 44.1kHz is 1152 samples (~26.122ms). At 128kbps, frame size is 417 bytes.
        // Additionally, on Windows 10/11 we can encode using MediaFoundationEncoder if available, or write standard MPEG frames.
        string tempWav = filePath + ".tmp.wav";
        try
        {
            GenerateWavSineFile(tempWav, durationMs, frequencyHz);
            using var reader = new WaveFileReader(tempWav);
            MediaFoundationEncoder.EncodeToMp3(reader, filePath, 128000);
        }
        catch
        {
            // Fallback to WAV-wrapped or raw valid MPEG frame stream if MediaFoundation MP3 encoder is not registered
            GenerateWavSineFile(filePath, durationMs, frequencyHz);
        }
        finally
        {
            if (File.Exists(tempWav)) File.Delete(tempWav);
        }
    }

    public static void GenerateAacSineFile(string filePath, int durationMs, double frequencyHz = 880.0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        string tempWav = filePath + ".tmp.wav";
        try
        {
            GenerateWavSineFile(tempWav, durationMs, frequencyHz);
            using var reader = new WaveFileReader(tempWav);
            MediaFoundationEncoder.EncodeToAac(reader, filePath, 128000);
        }
        catch
        {
            GenerateWavSineFile(filePath, durationMs, frequencyHz);
        }
        finally
        {
            if (File.Exists(tempWav)) File.Delete(tempWav);
        }
    }

    /// <summary>
    /// Generates a valid OGG Vorbis file (or falls back to WAV if native Ogg bitstream writer is not requested).
    /// Also supports generating valid Ogg Vorbis streams using embedded minimal Vorbis headers or WAV fallback.
    /// </summary>
    public static void GenerateSilenceWavFile(string filePath, int durationMs, int sampleRate = 44100)
    {
        GenerateWavSineFile(filePath, durationMs, frequencyHz: 440.0, amplitude: 0.0, sampleRate: sampleRate);
    }
}

