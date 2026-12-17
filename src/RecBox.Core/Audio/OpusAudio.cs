using Concentus;
using Concentus.Enums;
using NAudio.Wave;

namespace RecBox.Core.Audio;

/// <summary>
/// The compressed full-quality tracks (1.3.8): Ogg Opus, 48 kHz mono, 64 kbps. Encoded and decoded by Concentus
/// (managed C#, nothing native to install); the Ogg pages are RecBox's own (RFC 3533, RFC 7845). Speech at 64 kbps mono
/// is transparent: about 28 MB per hour instead of 691 MB for the 48 kHz stereo 16-bit WAV. The 16 kHz speech copies
/// the transcript reads stay WAV, byte for byte.
/// </summary>
public static class OpusAudio
{
    public const string Extension = ".opus";
    public const int Rate = 48000;
    public const int Bitrate = 64000;
    /// <summary>What session.json and the file list say about an Opus track.</summary>
    public const string Codec = "opus 64 kbps";

    private const int FrameSamples = Rate / 50; // 20 ms, the Opus default frame
    private const int MaxPacket = 1275 * 3;

    static OpusAudio() => OpusCodecFactory.AttemptToUseNativeLibrary = false;

    public static bool IsOpus(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>The encoder's delay at 48 kHz (2.5 ms window plus 4 ms delay compensation): the pre-skip a player drops.</summary>
    public const int LookaheadSamples = 312;

    /// <summary>
    /// Encodes <paramref name="source"/> (any rate, any channel count: folded to mono, resampled to 48 kHz) into an Ogg
    /// Opus file. The OpusHead carries the encoder's pre-skip and the last page's granule position ends the stream at the
    /// last source sample (RFC 7845 4.4), so a decoder returns exactly as many samples as went in, aligned with the source.
    /// Written to a .tmp first and moved into place, so a crash never leaves a half file under the real name.
    /// </summary>
    public static void Write(string target, ISampleProvider source, int bitrate = Bitrate)
    {
        var mono = Pipe.Shape(source, Rate, 1);
        var tmp = target + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
                encoder.Bitrate = bitrate;
                encoder.UseVBR = true;
                encoder.Complexity = 10;
                var preSkip = encoder.Lookahead;
                var ogg = new OggPageWriter(fs, (uint)Random.Shared.Next());
                ogg.WriteHeaderPage(OpusHead(preSkip), first: true);
                ogg.WriteHeaderPage(OpusTags("RecBox " + SessionFinalizer.AppVersion + " (Concentus)"), first: false);

                var frame = new float[FrameSamples];
                var packet = new byte[MaxPacket];
                long total = 0;
                var ended = false;
                var padLeft = 0;
                while (true)
                {
                    var got = 0;
                    if (!ended)
                    {
                        got = ReadFull(mono, frame);
                        total += got;
                        if (got < FrameSamples)
                        {
                            // the encoder holds back its lookahead: silence pushes the last real samples out
                            ended = true;
                            padLeft = preSkip;
                        }
                    }
                    if (ended)
                    {
                        if (got == 0 && padLeft <= 0) break;
                        Array.Clear(frame, got, FrameSamples - got);
                        padLeft -= FrameSamples - got;
                    }
                    var len = encoder.Encode(frame, FrameSamples, packet, packet.Length);
                    if (len <= 0) throw new InvalidOperationException($"Opus encoder returned {len}");
                    ogg.AddPacket(packet.AsSpan(0, len), FrameSamples);
                }
                // the padding is cut at the end: decoded length = granule - pre-skip = the source's sample count
                ogg.Finish(preSkip + total);
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static int ReadFull(ISampleProvider src, float[] buf)
    {
        var got = 0;
        while (got < buf.Length)
        {
            var n = src.Read(buf, got, buf.Length - got);
            if (n <= 0) break;
            got += n;
        }
        return got;
    }

    /// <summary>RFC 7845 5.1: version 1, mono, the pre-skip, input rate 48 kHz, gain 0, mapping family 0.</summary>
    private static byte[] OpusHead(int preSkip)
    {
        var b = new byte[19];
        "OpusHead"u8.CopyTo(b);
        b[8] = 1;
        b[9] = 1;
        BitConverter.TryWriteBytes(b.AsSpan(10, 2), (ushort)preSkip);
        BitConverter.TryWriteBytes(b.AsSpan(12, 4), (uint)Rate);
        return b;
    }

    /// <summary>RFC 7845 5.2: the vendor string and one ENCODER comment.</summary>
    private static byte[] OpusTags(string encoder)
    {
        var vendor = "Concentus"u8.ToArray();
        var comment = System.Text.Encoding.UTF8.GetBytes("ENCODER=" + encoder);
        var ms = new MemoryStream();
        ms.Write("OpusTags"u8);
        ms.Write(BitConverter.GetBytes((uint)vendor.Length));
        ms.Write(vendor);
        ms.Write(BitConverter.GetBytes(1u));
        ms.Write(BitConverter.GetBytes((uint)comment.Length));
        ms.Write(comment);
        return ms.ToArray();
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        var r = (uint)i << 24;
        for (var k = 0; k < 8; k++) r = (r & 0x80000000) != 0 ? (r << 1) ^ 0x04C11DB7 : r << 1;
        return r;
    }).ToArray();

    /// <summary>The Ogg page checksum: CRC-32, polynomial 0x04C11DB7, initial 0, no reflection.</summary>
    internal static uint OggCrc(ReadOnlySpan<byte> page)
    {
        uint crc = 0;
        foreach (var b in page) crc = (crc << 8) ^ CrcTable[((crc >> 24) & 0xFF) ^ b];
        return crc;
    }

    /// <summary>Encodes a WAV file (or any file <see cref="AudioFiles.Open"/> reads) into an Opus file.</summary>
    public static void Encode(string source, string target, int bitrate = Bitrate)
    {
        using var src = AudioFiles.Open(source);
        Write(target, src, bitrate);
    }
}

/// <summary>
/// Writes one Ogg logical stream (RFC 3533) of Opus packets: the two header pages, then audio pages of up to one second
/// (50 packets), each with the granule position of its last packet. The last page has the EOS flag and the end-trimmed
/// granule; no empty packet is ever written.
/// </summary>
internal sealed class OggPageWriter
{
    private const int PacketsPerPage = 50;
    private readonly Stream _out;
    private readonly uint _serial;
    private uint _seq;
    private readonly List<byte> _lacing = new();
    private readonly MemoryStream _body = new();
    private int _packets;
    private long _granule;

    public OggPageWriter(Stream output, uint serial)
    {
        _out = output;
        _serial = serial;
    }

    /// <summary>A header packet on a page of its own, granule 0 (the first one with the BOS flag).</summary>
    public void WriteHeaderPage(ReadOnlySpan<byte> packet, bool first)
    {
        Lace(packet);
        Flush(first ? (byte)0x02 : (byte)0, 0);
    }

    public void AddPacket(ReadOnlySpan<byte> packet, int samples)
    {
        if (packet.Length == 0) throw new ArgumentException("an empty Opus packet", nameof(packet));
        if (_packets >= PacketsPerPage || _lacing.Count + packet.Length / 255 + 1 > 255) Flush(0, _granule);
        Lace(packet);
        _packets++;
        _granule += samples;
    }

    /// <summary>The last page: EOS, its granule set to <paramref name="endGranule"/> (pre-skip plus the real samples).</summary>
    public void Finish(long endGranule)
    {
        if (_packets == 0) throw new InvalidOperationException("an Ogg Opus stream needs at least one audio packet");
        Flush(0x04, Math.Min(endGranule, _granule));
    }

    private void Lace(ReadOnlySpan<byte> packet)
    {
        var left = packet.Length;
        while (left >= 255)
        {
            _lacing.Add(255);
            left -= 255;
        }
        _lacing.Add((byte)left);
        _body.Write(packet);
    }

    private void Flush(byte type, long granule)
    {
        var body = _body.ToArray();
        var page = new byte[27 + _lacing.Count + body.Length];
        "OggS"u8.CopyTo(page);
        page[4] = 0;
        page[5] = type;
        BitConverter.TryWriteBytes(page.AsSpan(6, 8), granule);
        BitConverter.TryWriteBytes(page.AsSpan(14, 4), _serial);
        BitConverter.TryWriteBytes(page.AsSpan(18, 4), _seq++);
        page[26] = (byte)_lacing.Count;
        _lacing.CopyTo(page, 27);
        body.CopyTo(page, 27 + _lacing.Count);
        BitConverter.TryWriteBytes(page.AsSpan(22, 4), OpusAudio.OggCrc(page));
        _out.Write(page);
        _lacing.Clear();
        _body.SetLength(0);
        _packets = 0;
    }
}
/// <summary>How the full-quality tracks are stored: Opus (default) or FLAC (lossless). Both mono.</summary>
public sealed record TrackFormat(string Name, string Extension, string Codec, bool Lossless, Action<string, ISampleProvider> Write)
{
    public static readonly TrackFormat Opus = new("Opus", OpusAudio.Extension, OpusAudio.Codec, false, (t, s) => OpusAudio.Write(t, s));
    public static readonly TrackFormat Flac = new("FLAC", FlacAudio.Extension, FlacAudio.Codec, true, FlacAudio.Write);

    public static TrackFormat For(bool lossless) => lossless ? Flac : Opus;
}

/// <summary>Reads a track file whatever it is: a WAV (any format NAudio reads), an Opus file (decoded to mono) or a FLAC file.</summary>
public static class AudioFiles
{
    public static AudioFileSamples Open(string path) =>
        OpusAudio.IsOpus(path) ? new OpusFileSamples(path)
        : FlacAudio.IsFlac(path) ? FlacSamples(FlacAudio.OpenReader(path))
        : new WavFileSamples(new WaveFileReader(path));

    // NAudio.Flac's FlacReader closes its file only in its own Dispose (it hides, not overrides, the Stream one): called
    // through a WaveStream reference the file stayed open, so the folder could not be moved or deleted
    private static WavFileSamples FlacSamples(NAudio.Flac.FlacReader reader) => new(reader, () => reader.Dispose());

    /// <summary>What a track file holds, for session.json's file list.</summary>
    public static string Describe(string path) =>
        OpusAudio.IsOpus(path) ? "Opus 64 kbps (compressed, transparent for speech)"
        : FlacAudio.IsFlac(path) ? "FLAC 16-bit (lossless)"
        : "16-bit";

    /// <summary>Length in seconds of a WAV, Opus or FLAC file.</summary>
    public static double Seconds(string path)
    {
        using var r = Open(path);
        return r.TotalSeconds;
    }
}

/// <summary>Samples of an audio file, as 32-bit float.</summary>
public abstract class AudioFileSamples : ISampleProvider, IDisposable
{
    public abstract WaveFormat WaveFormat { get; }
    public abstract double TotalSeconds { get; }
    public abstract int Read(float[] buffer, int offset, int count);
    public abstract void Dispose();
}

internal sealed class WavFileSamples : AudioFileSamples
{
    private readonly WaveStream _reader;
    private readonly ISampleProvider _samples;
    private readonly Action _dispose;

    public WavFileSamples(WaveStream reader, Action? dispose = null)
    {
        _reader = reader;
        _samples = _reader.ToSampleProvider();
        _dispose = dispose ?? reader.Dispose;
    }

    public override WaveFormat WaveFormat => _samples.WaveFormat;
    public override double TotalSeconds => _reader.TotalTime.TotalSeconds;
    public override int Read(float[] buffer, int offset, int count) => _samples.Read(buffer, offset, count);
    public override void Dispose() => _dispose();
}

/// <summary>
/// An Ogg Opus file decoded to 48 kHz mono (RecBox writes mono; a stereo file is folded by the decoder). The encoder's
/// pre-skip (in the OpusHead) is dropped and the output ends at the last page's granule position (RFC 7845 4.4), so the
/// decoded track has the source's length and time 00:42 is the same instant as in the WAV it came from.
/// </summary>
internal sealed class OpusFileSamples : AudioFileSamples
{
    private readonly FileStream _fs;
    private readonly IOpusDecoder _decoder;
    private readonly int _preSkip;
    private readonly long _total;
    private readonly short[] _pcm = new short[5760];
    private int _pending;
    private int _pos;
    private int _skip;
    private long _given;
    private readonly List<byte> _lacing = new();
    private int _lace;
    private byte[] _pageBody = Array.Empty<byte>();
    private int _bodyAt;
    private int _audioPackets = -1; // OpusTags comes first (the OpusHead is read by the constructor)
    private bool _end;

    static OpusFileSamples() => OpusCodecFactory.AttemptToUseNativeLibrary = false;

    public OpusFileSamples(string path)
    {
        _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            var name = Path.GetFileName(path);
            var head = NextPacket() ?? throw new InvalidDataException($"{name}: not an Ogg file");
            if (head.Length < 19 || !head.AsSpan(0, 8).SequenceEqual("OpusHead"u8)) throw new InvalidDataException($"{name}: no OpusHead");
            _preSkip = BitConverter.ToUInt16(head, 10);
            var last = LastGranule(_fs);
            _total = Math.Max(0, last - _preSkip);
            TotalSeconds = (double)_total / OpusAudio.Rate;
            _skip = _preSkip;
            _decoder = OpusCodecFactory.CreateDecoder(OpusAudio.Rate, 1);
        }
        catch
        {
            _fs.Dispose();
            throw;
        }
    }

    /// <summary>The granule position of the last complete page (a crash-cut file ends at its last whole page).</summary>
    private static long LastGranule(FileStream fs)
    {
        var keep = fs.Position;
        try
        {
            fs.Position = 0;
            long granule = 0;
            var hdr = new byte[27];
            while (fs.Read(hdr, 0, 27) == 27 && hdr.AsSpan(0, 4).SequenceEqual("OggS"u8))
            {
                int segs = hdr[26];
                var lacing = new byte[segs];
                if (fs.Read(lacing, 0, segs) < segs) break;
                var body = 0;
                foreach (var l in lacing) body += l;
                if (fs.Position + body > fs.Length) break;
                fs.Position += body;
                var g = BitConverter.ToInt64(hdr, 6);
                if (g != -1) granule = g;
            }
            return granule;
        }
        finally
        {
            fs.Position = keep;
        }
    }

    /// <summary>Reads the next page's header and body; false at the end (or at a cut-off page).</summary>
    private bool NextPage()
    {
        var hdr = new byte[27];
        if (_fs.Read(hdr, 0, 27) < 27 || !hdr.AsSpan(0, 4).SequenceEqual("OggS"u8)) return false;
        int segs = hdr[26];
        var lacing = new byte[segs];
        if (_fs.Read(lacing, 0, segs) < segs) return false;
        var body = 0;
        foreach (var l in lacing) body += l;
        var bytes = new byte[body];
        if (_fs.Read(bytes, 0, body) < body) return false;
        _lacing.Clear();
        _lacing.AddRange(lacing);
        _lace = 0;
        _pageBody = bytes;
        _bodyAt = 0;
        return true;
    }

    /// <summary>The next whole packet (it may span pages), or null at the end of the stream.</summary>
    private byte[]? NextPacket()
    {
        if (_end) return null;
        var packet = new MemoryStream();
        while (true)
        {
            if (_lace >= _lacing.Count)
            {
                if (!NextPage())
                {
                    _end = true;
                    return null;
                }
                continue;
            }
            int l = _lacing[_lace++];
            packet.Write(_pageBody, _bodyAt, l);
            _bodyAt += l;
            if (l < 255) return packet.ToArray();
        }
    }

    public override WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(OpusAudio.Rate, 1);
    public override double TotalSeconds { get; }

    public override int Read(float[] buffer, int offset, int count)
    {
        var written = 0;
        while (written < count && _given < _total)
        {
            if (_pos >= _pending)
            {
                var packet = NextPacket();
                if (packet is null) break;
                if (_audioPackets++ < 0 || packet.Length == 0) continue; // OpusTags; an empty packet holds no audio
                _pending = _decoder.Decode(packet, _pcm, _pcm.Length, false);
                _pos = Math.Min(_skip, Math.Max(0, _pending));
                _skip -= _pos;
                continue;
            }
            var take = (int)Math.Min(Math.Min(count - written, _pending - _pos), _total - _given);
            for (var i = 0; i < take; i++) buffer[offset + written + i] = _pcm[_pos + i] / 32768f;
            _pos += take;
            written += take;
            _given += take;
        }
        return written;
    }

    public override void Dispose() => _fs.Dispose();
}