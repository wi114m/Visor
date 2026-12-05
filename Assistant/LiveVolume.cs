using NAudio.Wave;

namespace Visor.Assistant;

/// <summary>Scales audio by <see cref="VoiceEngine.Volume"/> as it plays, so moving the slider is heard at once.</summary>
internal sealed class LiveVolume(ISampleProvider source) : ISampleProvider
{
    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int n = source.Read(buffer, offset, count);
        float v = VoiceEngine.Volume;
        if (v < 0.999f)
        {
            float gain = v * v; // the ear hears loudness roughly logarithmically: squaring makes the slider feel even
            for (int i = offset; i < offset + n; i++) buffer[i] *= gain;
        }
        return n;
    }
}
