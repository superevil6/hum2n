using System;

namespace hum2n.Services.Transcription;

/// <summary>
/// YIN fundamental-frequency estimator
/// (de Cheveigne &amp; Kawahara, 2002 — "YIN, a fundamental frequency estimator for speech and music").
/// Returns a frequency in Hz, or -1 if no confident pitch could be found.
/// </summary>
public static class Yin
{
    public const float DefaultThreshold = 0.15f;

    public static float EstimatePitch(
        ReadOnlySpan<float> buffer,
        int sampleRate,
        float threshold = DefaultThreshold,
        int? minPeriod = null,
        int? maxPeriod = null)
    {
        var n = buffer.Length;
        var tauMax = Math.Min(maxPeriod ?? n / 2, n / 2);
        var tauMin = Math.Max(minPeriod ?? 2, 2);
        if (tauMax <= tauMin + 2) return -1f;

        // Step 1 + 2 combined: difference function then cumulative-mean normalize.
        var dPrimeArr = new float[tauMax];
        dPrimeArr[0] = 1f;

        float running = 0f;
        for (var tau = 1; tau < tauMax; tau++)
        {
            float sum = 0f;
            var limit = n - tau;
            for (var j = 0; j < limit; j++)
            {
                var d = buffer[j] - buffer[j + tau];
                sum += d * d;
            }
            running += sum;
            // d'(tau) = d(tau) / (running_mean_of_d up to tau)
            // running_mean = running / tau  →  d / (running/tau) = d * tau / running
            dPrimeArr[tau] = running > 0f ? sum * tau / running : 1f;
        }

        // Step 3: absolute threshold — find first tau (>= tauMin) where d' dips below threshold,
        // then descend to its local minimum.
        var chosenTau = -1;
        for (var tau = tauMin; tau < tauMax; tau++)
        {
            if (dPrimeArr[tau] < threshold)
            {
                while (tau + 1 < tauMax && dPrimeArr[tau + 1] < dPrimeArr[tau]) tau++;
                chosenTau = tau;
                break;
            }
        }
        if (chosenTau < 0) return -1f;

        // Step 4: parabolic interpolation around the chosen tau for sub-sample accuracy.
        float betterTau = chosenTau;
        if (chosenTau > 0 && chosenTau < tauMax - 1)
        {
            var s0 = dPrimeArr[chosenTau - 1];
            var s1 = dPrimeArr[chosenTau];
            var s2 = dPrimeArr[chosenTau + 1];
            var denom = 2f * (2f * s1 - s2 - s0);
            if (MathF.Abs(denom) > 1e-9f)
                betterTau = chosenTau + (s2 - s0) / denom;
        }

        return sampleRate / betterTau;
    }
}
