namespace STTpro.Core.Audio;

/// <summary>
/// Decides locally whether a recording has any sound worth sending for transcription, so silent
/// audio (typically the tail after the last pause) costs no network round trip. It is deliberately
/// conservative: anything with a fraction of a second of sound is still sent.
/// Expects the app's recording format: 16 kHz, mono, 16-bit PCM WAV.
/// </summary>
public static class SpeechCheck
{
    private const int FrameSamples = 480; // 30 ms at 16 kHz
    private const int FrameMs = 30;
    // Measured on real dictation: speech frames have RMS 0.02-0.1, the noise floor 0-0.003.
    private const double LevelThreshold = 0.004;
    // A key click is about 180 ms of sound and is still sent; only near-total silence is skipped.
    private const int MinSoundMs = 100;

    public static bool HasSound(byte[] wav)
    {
        int start = DataOffset(wav);
        int samples = (wav.Length - start) / 2;
        int loudFrames = 0;
        for (int frame = 0; frame + FrameSamples <= samples; frame += FrameSamples)
        {
            double sum = 0;
            for (int i = 0; i < FrameSamples; i++)
            {
                int at = start + 2 * (frame + i);
                short sample = (short)(wav[at] | (wav[at + 1] << 8));
                sum += (double)sample * sample;
            }
            if (Math.Sqrt(sum / FrameSamples) / 32768.0 > LevelThreshold && ++loudFrames * FrameMs >= MinSoundMs)
                return true;
        }
        return false;
    }

    private static int DataOffset(byte[] wav)
    {
        if (wav.Length >= 12 && wav[0] == 'R' && wav[1] == 'I' && wav[2] == 'F' && wav[3] == 'F')
        {
            int pos = 12;
            while (pos + 8 <= wav.Length)
            {
                if (wav[pos] == 'd' && wav[pos + 1] == 'a' && wav[pos + 2] == 't' && wav[pos + 3] == 'a')
                    return pos + 8;
                int size = BitConverter.ToInt32(wav, pos + 4);
                if (size < 0) break;
                pos += 8 + size + (size & 1);
            }
        }
        return Math.Min(44, wav.Length);
    }
}
