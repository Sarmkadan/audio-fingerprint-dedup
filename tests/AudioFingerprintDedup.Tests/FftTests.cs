namespace AudioFingerprintDedup.Tests;

public sealed class FftTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(64)]
    [InlineData(1024)]
    public void Transform_MatchesNaiveDft_ForRandomInput(int n)
    {
        var random = new Random(1000 + n);
        var re = RandomArray(random, n);
        var im = RandomArray(random, n);

        var (expectedRe, expectedIm) = NaiveDft(re, im);

        Fft.Transform(re, im);

        AssertSpectrumClose(expectedRe, expectedIm, re, im, 1e-9);
    }

    [Fact]
    public void Transform_Impulse_GivesFlatSpectrum()
    {
        const int n = 16;
        var re = new double[n];
        var im = new double[n];
        re[0] = 1.0;

        Fft.Transform(re, im);

        for (var k = 0; k < n; k++)
        {
            Assert.Equal(1.0, re[k], precision: 12);
            Assert.Equal(0.0, im[k], precision: 12);
        }
    }

    [Fact]
    public void Transform_DcSignal_ConcentratesInBinZero()
    {
        const int n = 64;
        var re = Enumerable.Repeat(1.0, n).ToArray();
        var im = new double[n];

        Fft.Transform(re, im);

        Assert.Equal(n, re[0], precision: 9);
        Assert.Equal(0.0, im[0], precision: 9);
        for (var k = 1; k < n; k++)
        {
            Assert.True(Math.Abs(re[k]) < 1e-9, $"re[{k}] = {re[k]}");
            Assert.True(Math.Abs(im[k]) < 1e-9, $"im[{k}] = {im[k]}");
        }
    }

    [Fact]
    public void Transform_PureCosineAtBinK_PeaksAtKAndNMinusK()
    {
        const int n = 4096;
        const int k = 100;
        var re = new double[n];
        var im = new double[n];
        for (var i = 0; i < n; i++)
        {
            re[i] = Math.Cos(2 * Math.PI * k * i / n);
        }

        Fft.Transform(re, im);

        var magnitude = Math.Sqrt((re[k] * re[k]) + (im[k] * im[k]));
        var mirrorMagnitude = Math.Sqrt((re[n - k] * re[n - k]) + (im[n - k] * im[n - k]));
        Assert.Equal(n / 2.0, magnitude, precision: 6);
        Assert.Equal(n / 2.0, mirrorMagnitude, precision: 6);

        for (var b = 0; b < n; b++)
        {
            if (b == k || b == n - k)
            {
                continue;
            }

            var mag = Math.Sqrt((re[b] * re[b]) + (im[b] * im[b]));
            Assert.True(mag < 1e-6, $"bin {b} magnitude {mag}");
        }
    }

    [Fact]
    public void Transform_IsLinear()
    {
        const int n = 256;
        var random = new Random(4242);
        var xRe = RandomArray(random, n);
        var xIm = RandomArray(random, n);
        var yRe = RandomArray(random, n);
        var yIm = RandomArray(random, n);
        const double a = 2.5;
        const double b = -0.75;

        var combinedRe = new double[n];
        var combinedIm = new double[n];
        for (var i = 0; i < n; i++)
        {
            combinedRe[i] = (a * xRe[i]) + (b * yRe[i]);
            combinedIm[i] = (a * xIm[i]) + (b * yIm[i]);
        }

        Fft.Transform(xRe, xIm);
        Fft.Transform(yRe, yIm);
        Fft.Transform(combinedRe, combinedIm);

        var expectedRe = new double[n];
        var expectedIm = new double[n];
        for (var k = 0; k < n; k++)
        {
            expectedRe[k] = (a * xRe[k]) + (b * yRe[k]);
            expectedIm[k] = (a * xIm[k]) + (b * yIm[k]);
        }

        AssertSpectrumClose(expectedRe, expectedIm, combinedRe, combinedIm, 1e-9);
    }

    [Fact]
    public void Transform_Parseval_EnergyPreserved()
    {
        const int n = 1024;
        var random = new Random(777);
        var re = RandomArray(random, n);
        var im = RandomArray(random, n);

        var timeEnergy = 0.0;
        for (var i = 0; i < n; i++)
        {
            timeEnergy += (re[i] * re[i]) + (im[i] * im[i]);
        }

        Fft.Transform(re, im);

        var freqEnergy = 0.0;
        for (var k = 0; k < n; k++)
        {
            freqEnergy += (re[k] * re[k]) + (im[k] * im[k]);
        }

        Assert.True(Math.Abs((n * timeEnergy) - freqEnergy) <= 1e-9 * freqEnergy);
    }

    [Fact]
    public void Transform_RealInput_HasConjugateSymmetry()
    {
        const int n = 128;
        var random = new Random(31337);
        var re = RandomArray(random, n);
        var im = new double[n];

        Fft.Transform(re, im);

        var scale = 0.0;
        for (var k = 0; k < n; k++)
        {
            scale = Math.Max(scale, Math.Sqrt((re[k] * re[k]) + (im[k] * im[k])));
        }

        for (var k = 1; k < n; k++)
        {
            var mirror = n - k;
            Assert.True(Math.Abs(re[k] - re[mirror]) <= 1e-9 * scale, $"re symmetry at {k}");
            Assert.True(Math.Abs(im[k] + im[mirror]) <= 1e-9 * scale, $"im symmetry at {k}");
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(4095)]
    public void Transform_NonPowerOfTwo_Throws(int n)
    {
        var re = new double[n];
        var im = new double[n];

        Assert.Throws<ArgumentException>(() => Fft.Transform(re, im));
    }

    [Fact]
    public void Transform_LengthMismatch_Throws()
    {
        var re = new double[8];
        var im = new double[4];

        Assert.Throws<ArgumentException>(() => Fft.Transform(re, im));
    }

    [Fact]
    public void Transform_ZeroLength_IsNoOp()
    {
        // n = 0 passes the power-of-two check ((0 & -1) == 0) and no stage runs,
        // so empty input is accepted and left untouched.
        var re = Array.Empty<double>();
        var im = Array.Empty<double>();

        var ex = Record.Exception(() => Fft.Transform(re, im));

        Assert.Null(ex);
        Assert.Empty(re);
        Assert.Empty(im);
    }

    [Fact]
    public void Transform_LargeMagnitude_NoPrecisionBlowup()
    {
        const int n = 4096;
        const double amplitude = 1e6;
        var random = new Random(9001);
        var re = RandomArray(random, n).Select(v => v * amplitude).ToArray();
        var im = RandomArray(random, n).Select(v => v * amplitude).ToArray();

        var (expectedRe, expectedIm) = NaiveDft(re, im);

        Fft.Transform(re, im);

        AssertSpectrumClose(expectedRe, expectedIm, re, im, 1e-9);
    }

    private static double[] RandomArray(Random random, int n)
    {
        var values = new double[n];
        for (var i = 0; i < n; i++)
        {
            values[i] = (random.NextDouble() * 2.0) - 1.0;
        }

        return values;
    }

    // Reference transform: X[k] = sum_n x[n] * exp(-2 pi i k n / N), evaluated directly in O(N^2).
    // The exponent index is reduced modulo N so the angle stays small and accurate.
    private static (double[] Re, double[] Im) NaiveDft(double[] re, double[] im)
    {
        var n = re.Length;
        var outRe = new double[n];
        var outIm = new double[n];
        for (var k = 0; k < n; k++)
        {
            double sumRe = 0;
            double sumIm = 0;
            for (var t = 0; t < n; t++)
            {
                var angle = -2 * Math.PI * ((long)k * t % n) / n;
                var c = Math.Cos(angle);
                var s = Math.Sin(angle);
                sumRe += (re[t] * c) - (im[t] * s);
                sumIm += (re[t] * s) + (im[t] * c);
            }

            outRe[k] = sumRe;
            outIm[k] = sumIm;
        }

        return (outRe, outIm);
    }

    private static void AssertSpectrumClose(
        double[] expectedRe,
        double[] expectedIm,
        double[] actualRe,
        double[] actualIm,
        double relativeTolerance)
    {
        var scale = 0.0;
        for (var k = 0; k < expectedRe.Length; k++)
        {
            scale = Math.Max(scale, Math.Sqrt((expectedRe[k] * expectedRe[k]) + (expectedIm[k] * expectedIm[k])));
        }

        var limit = relativeTolerance * scale;
        for (var k = 0; k < expectedRe.Length; k++)
        {
            var error = Math.Sqrt(
                Math.Pow(actualRe[k] - expectedRe[k], 2) + Math.Pow(actualIm[k] - expectedIm[k], 2));
            Assert.True(error <= limit, $"bin {k}: error {error} exceeds {limit} (scale {scale})");
        }
    }
}
