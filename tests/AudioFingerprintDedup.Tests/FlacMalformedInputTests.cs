namespace AudioFingerprintDedup.Tests;

public class FlacMalformedInputTests
{
    private static int[] Pcm(float[] s) => TestAudio.ToInt16(s).Select(v => (int)v).ToArray();

    private static byte[] MonoOneSecond() =>
        FlacTestEncoder.Encode([Pcm(TestAudio.Melody(1, 1.0, 11025))], 11025, blockSize: 1000);

    [Fact]
    public void Decode_HugeTotalSamples_DoesNotPreallocate()
    {
        var flac = MonoOneSecond();
        flac[21] |= 0x0F;
        flac[22] = flac[23] = flac[24] = flac[25] = 0xFF;

        try
        {
            var audio = new FlacDecoder().Decode(new MemoryStream(flac));
            Assert.Equal(11025, audio.Samples.Length);
        }
        catch (AudioFormatException)
        {
        }
    }

    [Fact]
    public void Decode_ZeroSampleRate_ThrowsAudioFormatException()
    {
        var flac = MonoOneSecond();
        flac[18] = 0;
        flac[19] = 0;
        flac[20] &= 0x0F;

        Assert.Throws<AudioFormatException>(() => new FlacDecoder().Decode(new MemoryStream(flac)));
    }

    [Fact]
    public void Decode_32BitSideChannel_ThrowsAudioFormatException()
    {
        var left = Pcm(TestAudio.Sine(440, 0.1, 8000));
        var right = Pcm(TestAudio.Noise(0.1, 8000, 3, 0.4));
        var flac = FlacTestEncoder.Encode(
            [left, right],
            8000,
            bitsPerSample: 32,
            blockSize: 800,
            kind: FlacSubframeKind.Verbatim,
            stereo: FlacStereoMode.LeftSide);

        Assert.Throws<AudioFormatException>(() => new FlacDecoder().Decode(new MemoryStream(flac)));
    }

    [Fact]
    public void Decode_RandomMutations_OnlyThrowAudioFormatException()
    {
        var original = FlacTestEncoder.Encode(
            [Pcm(TestAudio.Melody(1, 1.0, 22050)), Pcm(TestAudio.Noise(1.0, 22050, 5, 0.3))],
            22050,
            blockSize: 1000);
        var rng = new Random(1234);

        for (var iteration = 0; iteration < 2000; iteration++)
        {
            var data = (byte[])original.Clone();
            var flips = rng.Next(1, 9);
            for (var f = 0; f < flips; f++)
            {
                var offset = rng.Next(8, data.Length);
                data[offset] ^= (byte)rng.Next(1, 256);
            }

            PcmAudio audio;
            try
            {
                audio = new FlacDecoder().Decode(new MemoryStream(data));
            }
            catch (AudioFormatException)
            {
                continue;
            }
            catch (Exception ex)
            {
                Assert.Fail($"Iteration {iteration} threw {ex.GetType().Name}: {ex.Message}");
                return;
            }

            Assert.True(audio.Samples.Length <= 4 * 22050, $"Iteration {iteration} returned {audio.Samples.Length} samples.");
        }
    }
}
