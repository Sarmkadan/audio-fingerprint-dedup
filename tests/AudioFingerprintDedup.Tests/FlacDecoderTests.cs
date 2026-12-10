namespace AudioFingerprintDedup.Tests;

public class FlacDecoderTests
{
    private static int[] Pcm(float[] s) => TestAudio.ToInt16(s).Select(v => (int)v).ToArray();

    [Theory]
    [InlineData(FlacSubframeKind.Verbatim)]
    [InlineData(FlacSubframeKind.Fixed2)]
    public void Decode_Mono_IsLossless(FlacSubframeKind kind)
    {
        var pcm = Pcm(TestAudio.Melody(1, 0.5, 22050));
        var flac = FlacTestEncoder.Encode([pcm], 22050, kind: kind, blockSize: 1000);

        var audio = new FlacDecoder().Decode(new MemoryStream(flac));

        Assert.Equal(22050, audio.SampleRate);
        Assert.Equal(pcm.Length, audio.Samples.Length);
        for (var i = 0; i < pcm.Length; i++)
        {
            Assert.Equal(pcm[i], (int)Math.Round(audio.Samples[i] * 32768));
        }
    }

    [Theory]
    [InlineData(FlacStereoMode.Independent)]
    [InlineData(FlacStereoMode.LeftSide)]
    [InlineData(FlacStereoMode.SideRight)]
    [InlineData(FlacStereoMode.MidSide)]
    public void Decode_StereoModes_RestoreChannelsBeforeDownmix(FlacStereoMode mode)
    {
        var left = Pcm(TestAudio.Sine(330, 0.2, 16000, 0.6));
        var right = Pcm(TestAudio.Noise(0.2, 16000, 7, 0.4));
        var flac = FlacTestEncoder.Encode([left, right], 16000, stereo: mode, blockSize: 777);

        var audio = new FlacDecoder().Decode(new MemoryStream(flac));

        Assert.Equal(2, audio.SourceChannels);
        Assert.Equal(left.Length, audio.Samples.Length);
        for (var i = 0; i < left.Length; i++)
        {
            var expected = (left[i] + right[i]) / 2.0 / 32768.0;
            Assert.InRange(audio.Samples[i] - expected, -1e-6, 1e-6);
        }
    }

    [Fact]
    public void Decode_ConstantSubframes_ProduceSilence()
    {
        var flac = FlacTestEncoder.Encode([new int[5000]], 44100, kind: FlacSubframeKind.Constant);
        var audio = new FlacDecoder().Decode(new MemoryStream(flac));

        Assert.Equal(5000, audio.Samples.Length);
        Assert.All(audio.Samples, s => Assert.Equal(0f, s));
    }

    [Fact]
    public void Decode_SameAudioAsWav_GivesIdenticalSamples()
    {
        var src = TestAudio.Sweep(100, 3000, 0.3, 11025);
        var wav = TestAudio.Decode(TestAudio.Wav16(11025, src));
        var flac = new FlacDecoder().Decode(new MemoryStream(FlacTestEncoder.Encode([Pcm(src)], 11025)));

        Assert.Equal(wav.Samples.Length, flac.Samples.Length);
        for (var i = 0; i < wav.Samples.Length; i++)
        {
            Assert.InRange(wav.Samples[i] - flac.Samples[i], -1e-4f, 1e-4f);
        }
    }

    [Fact]
    public void Decode_BadMagic_Throws()
    {
        Assert.Throws<AudioFormatException>(() => new FlacDecoder().Decode(new MemoryStream(new byte[64])));
    }

    [Fact]
    public void Decode_CorruptedHeaderCrc_InFirstFrame_Throws()
    {
        var flac = FlacTestEncoder.Encode([Pcm(TestAudio.Sine(440, 0.1, 8000))], 8000);
        var firstFrame = 4 + 4 + 34;
        flac[firstFrame + 4] ^= 0xFF;
        Assert.Throws<AudioFormatException>(() => new FlacDecoder().Decode(new MemoryStream(flac)));
    }

    [Fact]
    public void Decode_ValidStream_HasNoWarnings()
    {
        var pcm = Pcm(TestAudio.Melody(1, 0.5, 22050));
        var flac = FlacTestEncoder.Encode([pcm], 22050, blockSize: 1000);

        var audio = new FlacDecoder().Decode(new MemoryStream(flac));

        Assert.Empty(audio.Warnings);
        Assert.Equal(pcm.Length, audio.Samples.Length);
    }

    [Fact]
    public void Decode_FlippedResidualByte_SkipsFrameAndWarns()
    {
        var pcm = Pcm(TestAudio.Melody(1, 0.5, 22050));
        var flac = FlacTestEncoder.Encode([pcm], 22050, blockSize: 1000);
        var secondFrame = FindSync(flac, 4 + 4 + 34 + 1);
        flac[secondFrame + 20] ^= 0x10;

        var audio = new FlacDecoder().Decode(new MemoryStream(flac));

        var warning = Assert.Single(audio.Warnings);
        Assert.Contains("CRC-16", warning);
        Assert.Equal(pcm.Length - 1000, audio.Samples.Length);
    }

    [Fact]
    public void Decode_Md5Mismatch_IsReported()
    {
        var pcm = Pcm(TestAudio.Melody(1, 0.5, 22050));
        var flac = FlacTestEncoder.Encode([pcm], 22050, blockSize: 1000);
        var streamInfoMd5 = 4 + 4 + 18;
        flac[streamInfoMd5] ^= 0xFF;

        var audio = new FlacDecoder().Decode(new MemoryStream(flac));

        var warning = Assert.Single(audio.Warnings);
        Assert.Contains("MD5", warning);
        Assert.Equal(pcm.Length, audio.Samples.Length);
    }

    private static int FindSync(byte[] data, int from)
    {
        for (var p = from; p + 1 < data.Length; p++)
        {
            if (data[p] == 0xFF && (data[p + 1] & 0xFE) == 0xF8)
            {
                return p;
            }
        }

        throw new InvalidOperationException("No frame sync found.");
    }
}
