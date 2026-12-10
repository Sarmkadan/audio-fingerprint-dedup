# audio-fingerprint-dedup

Offline acoustic fingerprinting CLI and .NET library that finds duplicate and near-duplicate audio files across large
libraries regardless of format, bitrate or trimming.

## What

`afdedup` decodes every audio file in a directory, computes a chroma-based acoustic fingerprint, stores it in a local
SQLite database with an inverted hash index and then reports which files contain the same audio - even when one copy
is a 16-bit WAV at 44.1 kHz and the other a FLAC at 22.05 kHz with the first seven seconds cut off.

It only reports. Nothing is ever moved or deleted.

## Why

Archivists, podcasters and sample-library owners accumulate the same recording many times: exports at different
bitrates, trimmed edits, re-encodes, renamed copies. Byte hashes miss all of these. Online services such as AcoustID
need network access and only know commercial releases. This tool runs fully offline on your own material.

## How it works

1. **Decode** - pure managed WAV (8/16/24/32-bit PCM, 32/64-bit float) and FLAC readers; any other format through an
   optional `ffmpeg` pipe. Channels are averaged to mono.
2. **Resample** to 11025 Hz with a windowed-sinc low-pass.
3. **Fingerprint** - 4096-sample Hann STFT frames every 1024 samples (~93 ms). Each frame is folded into 12 chroma
   classes and 9 log-spaced energy bands, smoothed over 4 frames and hashed into 32 bits (24 chroma bits, 8 band bits).
   Silent frames get hash 0 and are ignored.
4. **Index** - fingerprints go to SQLite; the 24 chroma bits of each frame are written to an indexed `hash_index`
   table. Re-indexing skips files whose size and mtime are unchanged and only refreshes the stat when the SHA-256
   is unchanged.
5. **Match** - exact key hits vote in an offset histogram per candidate file; the strongest offsets are verified frame
   by frame (up to 6 differing bits allowed). Confidence is the share of audible frames of the shorter file that agree,
   so a trimmed excerpt scores close to 1.0 against its source.

## Install

Requires the .NET 10 SDK.

```bash
git clone <this repository>
cd audio-fingerprint-dedup
dotnet build -c Release
dotnet run --project src/AudioFingerprintDedup.Cli -- --help
```

## Quick start

```bash
# index a library (incremental; re-run any time)
afdedup index ~/Music --db library.db

# report duplicate groups as JSON or CSV
afdedup find-dupes --db library.db --threshold 0.8 --format json
afdedup find-dupes --db library.db --format csv --output dupes.csv

# which indexed files contain this clip?
afdedup match ~/Downloads/clip.wav --db library.db

# also index mp3/m4a/ogg via ffmpeg
afdedup index ~/Podcasts --db library.db --ffmpeg
```

The database defaults to `$AFDEDUP_DB` or `./afdedup.db`. `match` exits with 1 when nothing matches, 2 on usage errors.

## Library use

```csharp
using AudioFingerprintDedup;

using var store = SqliteFingerprintStore.OpenFile("library.db");
IFingerprinter fingerprinter = new ChromaFingerprinter();
var indexer = new LibraryIndexer(store, AudioDecoder.CreateDefault(), fingerprinter);
indexer.Index("/data/audio");

var report = DuplicateReport.Build(store, new Matcher(store), threshold: 0.8);
Console.WriteLine(report.ToJson());
```

`IFingerprinter`, `IFingerprintStore` and `IPcmDecoder` are the extension points for embedding the engine in other
applications.

## Development

```bash
dotnet test
```

Tests generate their own signals (melodies, sine sweeps, noise, trimmed and resampled copies), encode WAV and FLAC
in memory and use in-memory SQLite. No fixtures and no network.

## Roadmap

- v0.1 (this release): WAV/FLAC decoding, ffmpeg fallback, 11025 Hz resampling, chroma fingerprints, SQLite inverted
  index, trim/offset tolerant matching, incremental re-indexing, JSON/CSV reports.
- v0.2: parallel indexing, partial-overlap reports (A contains B), pitch/tempo-shift tolerance, FLAC MD5 and CRC-16
  verification, faster bulk duplicate search, progress output.
- Later: MP3/Ogg managed decoders, HTML report, watch mode.

Out of scope: AcoustID/Chromaprint wire compatibility, online lookup, GUI, automatic deletion.

## License

MIT - see [LICENSE](LICENSE).
