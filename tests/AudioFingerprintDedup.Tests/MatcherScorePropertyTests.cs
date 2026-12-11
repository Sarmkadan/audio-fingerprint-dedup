using System.Numerics;

namespace AudioFingerprintDedup.Tests;

public sealed class MatcherScorePropertyTests
{
    private const int Seed = 1234;
    private const int PairCount = 200;
    private const int MaxLength = 60;
    private const double SilenceShare = 0.2;

    [Fact]
    public void Score_IsAlwaysInUnitInterval()
    {
        var rng = new Random(Seed);
        for (var i = 0; i < PairCount; i++)
        {
            var query = RandomFingerprint(rng);
            var stored = RandomFingerprint(rng);
            var offset = rng.Next(-MaxLength - 1, MaxLength + 2);
            var maxBitErrors = rng.Next(0, 33);

            var score = Matcher.Score(query, stored, offset, maxBitErrors);

            Assert.InRange(score, 0.0, 1.0);
        }
    }

    [Fact]
    public void Score_IdenticalArraysAtOffsetZero_IsOne_WhenAnyAudible()
    {
        var rng = new Random(Seed);
        for (var i = 0; i < PairCount; i++)
        {
            var fingerprint = RandomFingerprint(rng);
            var copy = (uint[])fingerprint.Clone();
            var maxBitErrors = rng.Next(0, 33);
            var expected = fingerprint.Any(h => h != 0) ? 1.0 : 0.0;

            Assert.Equal(expected, Matcher.Score(fingerprint, copy, 0, maxBitErrors));
        }
    }

    [Fact]
    public void Score_AllSilentEitherSide_IsZero()
    {
        var rng = new Random(Seed);
        for (var i = 0; i < PairCount; i++)
        {
            var audible = RandomFingerprint(rng);
            var silent = new uint[rng.Next(0, MaxLength + 1)];
            var offset = rng.Next(-MaxLength, MaxLength + 1);

            Assert.Equal(0.0, Matcher.Score(silent, audible, offset, 32));
            Assert.Equal(0.0, Matcher.Score(audible, silent, offset, 32));
            Assert.Equal(0.0, Matcher.Score(silent, silent, offset, 32));
        }
    }

    [Fact]
    public void Score_FlippingBitsWithinTolerance_StillAgrees()
    {
        var rng = new Random(Seed);
        for (var i = 0; i < PairCount; i++)
        {
            var stored = RandomFingerprint(rng);
            var maxBitErrors = rng.Next(0, 33);
            var query = new uint[stored.Length];
            for (var j = 0; j < stored.Length; j++)
            {
                query[j] = stored[j] == 0 ? 0 : FlipWithin(stored[j], rng.Next(0, maxBitErrors + 1), rng);
            }

            var expected = Matcher.Score(stored, stored, 0, maxBitErrors);

            Assert.Equal(expected, Matcher.Score(query, stored, 0, maxBitErrors));
        }
    }

    [Fact]
    public void Score_ShiftedCopy_ScoresOneAtTheShiftAndLowerElsewhere()
    {
        const int shift = 5;
        var rng = new Random(Seed);
        for (var i = 0; i < PairCount; i++)
        {
            var stored = RandomFingerprint(rng, shift + 1);
            var query = stored[shift..];
            var expected = query.Any(h => h != 0) ? 1.0 : 0.0;

            Assert.Equal(expected, Matcher.Score(query, stored, shift, 0));

            for (var offset = -query.Length; offset <= stored.Length; offset++)
            {
                if (offset != shift)
                {
                    Assert.True(Matcher.Score(query, stored, offset, 0) < 1.0, $"offset {offset} scored 1.0");
                }
            }
        }
    }

    [Fact]
    public void Score_IntMinAndIntMaxOffsets_ReturnZeroWithoutThrowing()
    {
        var rng = new Random(Seed);
        for (var i = 0; i < PairCount; i++)
        {
            var query = RandomFingerprint(rng);
            var stored = RandomFingerprint(rng);
            var maxBitErrors = rng.Next(0, 33);

            Assert.Equal(0.0, Matcher.Score(query, stored, int.MinValue, maxBitErrors));
            Assert.Equal(0.0, Matcher.Score(query, stored, int.MaxValue, maxBitErrors));
        }
    }

    [Fact]
    public void Score_OffsetBeyondLengths_ReturnsZero()
    {
        var rng = new Random(Seed);
        for (var i = 0; i < PairCount; i++)
        {
            var query = RandomFingerprint(rng);
            var stored = RandomFingerprint(rng);
            var maxBitErrors = rng.Next(0, 33);

            Assert.Equal(0.0, Matcher.Score(query, stored, stored.Length, maxBitErrors));
            Assert.Equal(0.0, Matcher.Score(query, stored, -query.Length, maxBitErrors));
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(33)]
    public void Score_InvalidMaxBitErrors_Throws(int maxBitErrors)
    {
        uint[] fingerprint = [1u, 2u, 3u];

        Assert.Throws<ArgumentOutOfRangeException>(() => Matcher.Score(fingerprint, fingerprint, 0, maxBitErrors));
    }

    private static uint[] RandomFingerprint(Random rng, int minLength = 0)
    {
        var hashes = new uint[rng.Next(minLength, MaxLength + 1)];
        for (var i = 0; i < hashes.Length; i++)
        {
            hashes[i] = rng.NextDouble() < SilenceShare ? 0 : NonZeroHash(rng);
        }

        return hashes;
    }

    private static uint NonZeroHash(Random rng)
    {
        uint hash;
        do
        {
            hash = (uint)rng.NextInt64(1L << 32);
        }
        while (hash == 0);

        return hash;
    }

    private static uint FlipWithin(uint hash, int bits, Random rng)
    {
        uint mask = 0;
        while (BitOperations.PopCount(mask) < bits)
        {
            mask |= 1u << rng.Next(32);
        }

        var flipped = hash ^ mask;
        return flipped == 0 ? hash : flipped;
    }
}
