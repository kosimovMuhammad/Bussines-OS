namespace BusinessOS.Application.Services;

public static class AudioWaveform
{
    public const int Bars = 64;

    // Mono signed 16-bit little-endian PCM -> 64 peak-amplitude bars scaled to 0-255 (relative to the loudest bar).
    public static string FromPcm16(byte[] pcm)
    {
        var samples = pcm.Length / 2;
        var bars = new int[Bars];
        if (samples > 0)
        {
            for (var i = 0; i < samples; i++)
            {
                var value = Math.Abs(BitConverter.ToInt16(pcm, i * 2));
                var bar = (int)((long)i * Bars / samples);
                bars[bar] = Math.Max(bars[bar], value);
            }
        }

        var max = Math.Max(1, bars.Max());
        return Convert.ToBase64String(bars.Select(b => (byte)(b * 255L / max)).ToArray());
    }
}
