using System;

namespace hum2n.Services.Transcription.BasicPitch;

/// <summary>
/// Quick-and-correct 2:1 anti-aliased decimation for 44.1 kHz -> 22.05 kHz.
/// Uses a 31-tap windowed-sinc low-pass at 0.25 of the input rate (cutoff at
/// 11025 Hz when input is 44100 Hz), then drops every other sample.
/// For other source rates we fall back to linear-interpolation resampling;
/// this is not as clean but only matters for non-standard inputs.
/// </summary>
public static class AudioResampler
{
    private const int TargetSampleRate = 22050;

    public static float[] ResampleTo22050(float[] input, int sourceSampleRate)
        => ResampleToTarget(input, sourceSampleRate, TargetSampleRate);

    public static float[] ResampleToTarget(float[] input, int sourceSampleRate, int targetSampleRate)
    {
        if (sourceSampleRate == targetSampleRate) return input;

        // Power-of-two downsampling: chain anti-aliased 2:1 decimations. Best quality.
        if (sourceSampleRate > targetSampleRate)
        {
            var ratio = (double)sourceSampleRate / targetSampleRate;
            if (Math.Abs(ratio - Math.Round(ratio)) < 1e-6 && IsPowerOfTwo((int)Math.Round(ratio)))
            {
                var steps = (int)Math.Round(Math.Log2(ratio));
                var audio = input;
                for (var s = 0; s < steps; s++) audio = Decimate2X(audio);
                return audio;
            }
        }

        return LinearResample(input, sourceSampleRate, targetSampleRate);
    }

    private static bool IsPowerOfTwo(int n) => n > 0 && (n & (n - 1)) == 0;

    private static float[] Decimate2X(float[] input)
    {
        var coefs = BuildLowPassCoefficients(numTaps: 31);
        var center = coefs.Length / 2;
        var outLen = input.Length / 2;
        var output = new float[outLen];
        for (var i = 0; i < outLen; i++)
        {
            float acc = 0f;
            var srcCenter = i * 2 + center;
            for (var j = 0; j < coefs.Length; j++)
            {
                var idx = srcCenter - j;
                if ((uint)idx < (uint)input.Length)
                    acc += input[idx] * coefs[j];
            }
            output[i] = acc;
        }
        return output;
    }

    private static float[] BuildLowPassCoefficients(int numTaps)
    {
        var coefs = new float[numTaps];
        var center = numTaps / 2;
        for (var i = 0; i < numTaps; i++)
        {
            var k = i - center;
            // Ideal sinc for a low-pass at 0.5 of the new (post-decimation) Nyquist
            // = 0.25 of the original sample rate.
            float sinc = k == 0 ? 0.5f : MathF.Sin(0.5f * MathF.PI * k) / (MathF.PI * k);
            // Hamming window
            var window = 0.54f - 0.46f * MathF.Cos(2f * MathF.PI * i / (numTaps - 1));
            coefs[i] = sinc * window;
        }
        // Normalize so DC gain = 1.
        float sum = 0f;
        for (var i = 0; i < numTaps; i++) sum += coefs[i];
        if (sum != 0f) for (var i = 0; i < numTaps; i++) coefs[i] /= sum;
        return coefs;
    }

    private static float[] LinearResample(float[] input, int sourceRate, int targetRate)
    {
        if (input.Length == 0) return Array.Empty<float>();
        var ratio = (double)sourceRate / targetRate;
        var outLen = (int)Math.Round(input.Length / ratio);
        var output = new float[outLen];
        for (var i = 0; i < outLen; i++)
        {
            var srcPos = i * ratio;
            var i0 = (int)Math.Floor(srcPos);
            var frac = (float)(srcPos - i0);
            var i1 = Math.Min(i0 + 1, input.Length - 1);
            output[i] = input[i0] * (1f - frac) + input[i1] * frac;
        }
        return output;
    }
}
