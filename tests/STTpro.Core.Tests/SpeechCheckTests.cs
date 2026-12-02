using STTpro.Core.Audio;

namespace STTpro.Core.Tests;

public class SpeechCheckTests
{
    private static byte[] Wav(params (double Seconds, double Amplitude)[] parts)
    {
        var samples = new List<short>();
        var rng = new Random(1);
        foreach (var (seconds, amplitude) in parts)
            for (int i = 0; i < (int)(seconds * 16000); i++)
                samples.Add((short)(Math.Sin(i * 2 * Math.PI * 220 / 16000) * amplitude * 32767 * (0.9 + 0.2 * rng.NextDouble())));

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int data = samples.Count * 2;
        w.Write("RIFF"u8); w.Write(36 + data); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(16000); w.Write(32000); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(data);
        foreach (var s in samples) w.Write(s);
        return ms.ToArray();
    }

    [Fact] public void PureSilence_HasNoSound() => Assert.False(SpeechCheck.HasSound(Wav((3, 0))));

    [Fact] public void FaintHiss_HasNoSound() => Assert.False(SpeechCheck.HasSound(Wav((3, 0.002))));

    [Fact] public void Empty_HasNoSound() => Assert.False(SpeechCheck.HasSound(Wav()));

    [Fact] public void BriefTick_HasNoSound() => Assert.False(SpeechCheck.HasSound(Wav((1, 0), (0.05, 0.5), (1, 0))));

    [Fact] public void KeyClickLength_IsStillSent() => Assert.True(SpeechCheck.HasSound(Wav((1, 0), (0.18, 0.5), (1, 0))));

    [Fact] public void QuietSpeech_HasSound() => Assert.True(SpeechCheck.HasSound(Wav((1, 0), (0.6, 0.02), (1, 0))));

    [Fact] public void NormalSpeech_HasSound() => Assert.True(SpeechCheck.HasSound(Wav((2, 0.08))));
}
