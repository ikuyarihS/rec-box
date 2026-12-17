using System.Security.Cryptography;
using NAudio.Wave;

namespace RecBox.Core.Audio;

/// <summary>
/// The optional lossless tracks (1.3.8): FLAC, mono, 16-bit, at the capture rate. RecBox writes FLAC itself (fixed
/// predictors of order 0 to 4, partitioned Rice residuals, STREAMINFO with the sample count and MD5, CRC-8 and CRC-16
/// per frame: RFC 9639); files are read with NAudio.Flac. Nothing native, nothing to install.
/// </summary>
public static class FlacAudio
{
    public const string Extension = ".flac";
    /// <summary>What session.json says about a FLAC track.</summary>
    public const string Codec = "flac 16-bit";
    public const int BlockSize = 4096;
    /// <summary>NAudio.Flac drops (or leaves out of its length) a final frame of 16 bytes or less: a last frame that small is written larger (same samples).</summary>
    private const int MinLastFrameBytes = 17;

    public static bool IsFlac(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Encodes <paramref name="source"/> (any channel count: folded to mono, at its own rate) into a 16-bit FLAC file.
    /// A sample read from a 16-bit WAV (s / 32768) is stored as exactly s. Written to a .tmp first and moved into place.
    /// A source without a sample throws (and writes nothing): an empty FLAC is not read by every decoder.
    /// </summary>
    public static void Write(string target, ISampleProvider source)
    {
        var mono = Pipe.Shape(source, source.WaveFormat.SampleRate, 1);
        var rate = mono.WaveFormat.SampleRate;
        var tmp = target + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16))
            using (var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5))
            {
                var info = new byte[4 + 4 + 34];
                fs.Write(info); // STREAMINFO written once the sample count and MD5 are known
                var floats = new float[BlockSize];
                var block = new int[BlockSize];
                var next = new int[BlockSize];
                var le = new byte[BlockSize * 2];
                var w = new BitWriter();
                var scratch = NewScratch();
                long total = 0, frame = 0;
                int Fill(int[] into)
                {
                    var got = ReadBlock(mono, floats);
                    for (var i = 0; i < got; i++)
                        into[i] = (short)Math.Clamp((int)Math.Round(floats[i] * 32768.0), short.MinValue, short.MaxValue);
                    return got;
                }
                // one block ahead, so the last frame is known: NAudio.Flac drops a final frame of 16 bytes or less, so the
                // last one is never CONSTANT, and a last frame still that small (a block of 1 or 2 samples) is written
                // again as a predictor whose warm-up holds the samples: the same samples, no more, and a larger frame
                var n = Fill(block);
                while (n > 0)
                {
                    var after = Fill(next);
                    var last = after == 0;
                    for (var i = 0; i < n; i++)
                    {
                        le[2 * i] = (byte)block[i];
                        le[2 * i + 1] = (byte)(block[i] >> 8);
                    }
                    md5.AppendData(le, 0, n * 2);
                    w.Reset();
                    EncodeFrame(w, block, n, frame, scratch, last);
                    if (last && w.Length < MinLastFrameBytes)
                    {
                        w.Reset();
                        EncodeFrame(w, block, n, frame, scratch, last, larger: true);
                        if (w.Length < MinLastFrameBytes) throw new InvalidOperationException($"last FLAC frame of {n} samples is {w.Length} bytes");
                    }
                    frame++;
                    fs.Write(w.Buffer, 0, w.Length);
                    total += n;
                    (block, next) = (next, block);
                    n = after;
                }
                // a FLAC file without a frame (STREAMINFO only) is valid but libsndfile cannot open it: none is written
                if (total == 0) throw new InvalidOperationException("no samples to encode: an empty FLAC file is not written");
                WriteStreamInfo(info, rate, total, md5.GetHashAndReset());
                fs.Position = 0;
                fs.Write(info);
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Opens a FLAC file with NAudio.Flac. Its reader throws from its finalizer (ending the process) when its constructor
    /// failed, so a missing file or one that is no FLAC is turned down here first, with a plain exception.
    /// </summary>
    internal static NAudio.Flac.FlacReader OpenReader(string path)
    {
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var head = new byte[8];
            if (f.Read(head, 0, 8) < 8 || !head.AsSpan(0, 4).SequenceEqual("fLaC"u8) || (head[4] & 0x7F) != 0)
                throw new InvalidDataException($"{Path.GetFileName(path)} is not a FLAC file");
        }
        return new NAudio.Flac.FlacReader(path);
    }

    private static int ReadBlock(ISampleProvider src, float[] buf)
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

    private static void WriteStreamInfo(byte[] b, int rate, long total, byte[] md5)
    {
        b[0] = (byte)'f'; b[1] = (byte)'L'; b[2] = (byte)'a'; b[3] = (byte)'C';
        // metadata block header: last block, type 0 (STREAMINFO), length 34
        b[4] = 0x80; b[5] = 0; b[6] = 0; b[7] = 34;
        var w = new BitWriter();
        w.Write(BlockSize, 16); // min block size (the last block may be shorter)
        w.Write(BlockSize, 16); // max block size
        w.Write(0, 24);         // min frame size: unknown
        w.Write(0, 24);         // max frame size: unknown
        w.Write((uint)rate, 20);
        w.Write(0, 3);          // channels - 1
        w.Write(15, 5);         // bits per sample - 1
        w.Write((uint)(total >> 32) & 0xF, 4);
        w.Write((uint)total, 32);
        Array.Copy(w.Buffer, 0, b, 8, 18);
        Array.Copy(md5, 0, b, 26, 16);
    }

    /// <summary>Residuals of the five fixed predictors for one block (one set per writer, so tracks encode in parallel).</summary>
    internal static int[][] NewScratch() => Enumerable.Range(0, 5).Select(_ => new int[BlockSize]).ToArray();

    /// <summary>
    /// One frame. <paramref name="larger"/> (a last block of 1 or 2 samples only): FIXED order 0 with one escaped Rice
    /// partition, each sample stored as a raw 31-bit value, instead of VERBATIM (16 bits each). Decoded the same; the
    /// frame is then over 16 bytes. The header is the same as every other frame's.
    /// </summary>
    internal static void EncodeFrame(BitWriter w, int[] s, int n, long frame, int[][] scratch, bool last = false, bool larger = false)
    {
        // frame header: sync + fixed blocking, block size, rate from STREAMINFO, mono, 16-bit
        w.Write(0xFFF8, 16);
        var sizeCode = n == BlockSize ? 12u : 7u;
        w.Write(sizeCode, 4);
        w.Write(0, 4);          // sample rate: from STREAMINFO
        w.Write(0, 4);          // mono
        w.Write(4, 3);          // 16 bits per sample
        w.Write(0, 1);
        WriteUtf8(w, frame);
        if (sizeCode == 7) w.Write((uint)(n - 1), 16);
        w.Write(Crc8(w.Buffer, 0, w.Length), 8);

        if (larger && n <= 2)
        {
            w.Write(0x10, 8);                    // FIXED, order 0: the residual is the sample
            w.Write(0, 2);                       // Rice, 4-bit parameter
            w.Write(0, 4);                       // partition order 0
            w.Write(0xF, 4);                     // escape: raw values follow
            w.Write(31, 5);                      // 31 bits each
            for (var i = 0; i < n; i++) w.Write((uint)s[i] & 0x7FFFFFFF, 31);
        }
        else WriteSubframe(w, s, n, scratch, last);
        w.AlignByte();
        w.Write(Crc16(w.Buffer, 0, w.Length), 16);
    }

    private static void WriteUtf8(BitWriter w, long v)
    {
        if (v < 0x80) { w.Write((uint)v, 8); return; }
        var bytes = v < 0x800 ? 2 : v < 0x10000 ? 3 : v < 0x200000 ? 4 : v < 0x4000000 ? 5 : 6;
        var lead = (uint)(0xFF00 >> bytes) & 0xFF;
        w.Write(lead | (uint)(v >> (6 * (bytes - 1))), 8);
        for (var i = bytes - 2; i >= 0; i--) w.Write(0x80u | (uint)((v >> (6 * i)) & 0x3F), 8);
    }

    private static void WriteSubframe(BitWriter w, int[] s, int n, int[][] Residuals, bool last)
    {
        // the last frame is never CONSTANT, and a short last block is VERBATIM: over 16 bytes from 3 samples up (see Write)
        if (last && n < 64)
        {
            w.Write(0x02, 8);
            for (var i = 0; i < n; i++) w.Write((uint)s[i] & 0xFFFF, 16);
            return;
        }
        var constant = !last;
        for (var i = 1; i < n && constant; i++) constant = s[i] == s[0];
        if (constant)
        {
            w.Write(0, 8); // zero pad, type CONSTANT, no wasted bits
            w.Write((uint)s[0] & 0xFFFF, 16);
            return;
        }

        {
            // the fixed predictor of the smallest total residual
            var bestOrder = 0;
            var bestSum = long.MaxValue;
            for (var order = 0; order <= Math.Min(4, n - 1); order++)
            {
                var r = Residuals[order];
                long sum = 0;
                for (var i = order; i < n; i++)
                {
                    var e = order switch
                    {
                        0 => s[i],
                        1 => s[i] - s[i - 1],
                        2 => s[i] - 2 * s[i - 1] + s[i - 2],
                        3 => s[i] - 3 * s[i - 1] + 3 * s[i - 2] - s[i - 3],
                        _ => s[i] - 4 * s[i - 1] + 6 * s[i - 2] - 4 * s[i - 3] + s[i - 4],
                    };
                    r[i] = e;
                    sum += Math.Abs((long)e);
                }
                if (sum < bestSum) (bestSum, bestOrder) = (sum, order);
            }

            var res = Residuals[bestOrder];
            var (porder, ks, riceBits) = PlanRice(res, n, bestOrder);
            var fixedBits = 8 + 16L * bestOrder + 6 + riceBits;
            if (fixedBits >= 8 + 16L * n)
            {
                w.Write(0x02, 8); // VERBATIM
                for (var i = 0; i < n; i++) w.Write((uint)s[i] & 0xFFFF, 16);
                return;
            }
            w.Write((uint)(0x10 | (bestOrder << 1)), 8); // FIXED, order
            for (var i = 0; i < bestOrder; i++) w.Write((uint)s[i] & 0xFFFF, 16);
            w.Write(0, 2);              // Rice, 4-bit parameters
            w.Write((uint)porder, 4);
            var parts = 1 << porder;
            var size = n >> porder;
            var at = bestOrder;
            for (var p = 0; p < parts; p++)
            {
                var k = ks[p];
                w.Write((uint)k, 4);
                var end = (p + 1) * size;
                for (; at < end; at++)
                {
                    var e = res[at];
                    var u = (uint)((e << 1) ^ (e >> 31));
                    w.WriteUnary(u >> k);
                    if (k > 0) w.Write(u & ((1u << k) - 1), k);
                }
            }
        }
    }

    /// <summary>Partition order and Rice parameters of the fewest bits (sum estimate per partition, as libFLAC does).</summary>
    private static (int Order, int[] Ks, long Bits) PlanRice(int[] res, int n, int predOrder)
    {
        var maxOrder = 0;
        while (maxOrder < 8 && n % (2 << maxOrder) == 0 && (n >> (maxOrder + 1)) > predOrder) maxOrder++;
        var best = (Order: 0, Ks: Array.Empty<int>(), Bits: long.MaxValue);
        // sums of the folded residuals in the finest partitions, merged for coarser orders
        var fine = 1 << maxOrder;
        var fineSize = n >> maxOrder;
        var sums = new long[fine];
        var counts = new int[fine];
        for (var p = 0; p < fine; p++)
        {
            var start = p == 0 ? predOrder : p * fineSize;
            for (var i = start; i < (p + 1) * fineSize; i++)
            {
                var e = res[i];
                sums[p] += (uint)((e << 1) ^ (e >> 31));
            }
            counts[p] = (p + 1) * fineSize - start;
        }
        for (var order = maxOrder; order >= 0; order--)
        {
            var parts = 1 << order;
            var ks = new int[parts];
            long bits = 0;
            for (var p = 0; p < parts; p++)
            {
                var (sum, count) = (sums[p], counts[p]);
                var (k, b) = BestK(sum, count);
                ks[p] = k;
                bits += 4 + b;
            }
            if (bits < best.Bits) best = (order, ks, bits);
            if (order > 0)
                for (var p = 0; p < parts / 2; p++)
                {
                    sums[p] = sums[2 * p] + sums[2 * p + 1];
                    counts[p] = counts[2 * p] + counts[2 * p + 1];
                }
        }
        return best;
    }

    private static (int K, long Bits) BestK(long sum, int count)
    {
        var bestK = 0;
        var bestBits = long.MaxValue;
        for (var k = 0; k <= 14; k++)
        {
            // each value: k low bits + a stop bit + about (u >> k) unary zeros
            var bits = (long)count * (k + 1) + (sum >> k);
            if (bits < bestBits) (bestBits, bestK) = (bits, k);
        }
        return (bestK, bestBits);
    }

    private static readonly byte[] Crc8Table = Enumerable.Range(0, 256).Select(i =>
    {
        var c = (byte)i;
        for (var k = 0; k < 8; k++) c = (byte)((c & 0x80) != 0 ? (c << 1) ^ 0x07 : c << 1);
        return c;
    }).ToArray();

    private static readonly ushort[] Crc16Table = Enumerable.Range(0, 256).Select(i =>
    {
        var c = (ushort)(i << 8);
        for (var k = 0; k < 8; k++) c = (ushort)((c & 0x8000) != 0 ? (c << 1) ^ 0x8005 : c << 1);
        return c;
    }).ToArray();

    internal static uint Crc8(byte[] b, int start, int end)
    {
        byte c = 0;
        for (var i = start; i < end; i++) c = Crc8Table[c ^ b[i]];
        return c;
    }

    internal static uint Crc16(byte[] b, int start, int end)
    {
        ushort c = 0;
        for (var i = start; i < end; i++) c = (ushort)((c << 8) ^ Crc16Table[(c >> 8) ^ b[i]]);
        return c;
    }
}

/// <summary>MSB-first bit writer for FLAC frames.</summary>
internal sealed class BitWriter
{
    private byte[] _buf = new byte[1 << 16];
    private ulong _acc;
    private int _bits;

    public byte[] Buffer => _buf;
    /// <summary>Whole bytes written so far.</summary>
    public int Length { get; private set; }

    public void Reset()
    {
        Length = 0;
        _acc = 0;
        _bits = 0;
    }

    public void Write(uint value, int bits)
    {
        if (bits == 0) return;
        var v = bits == 32 ? value : value & ((1u << bits) - 1);
        _acc = (_acc << bits) | v;
        _bits += bits;
        while (_bits >= 8)
        {
            _bits -= 8;
            Put((byte)(_acc >> _bits));
        }
        _acc &= (1UL << _bits) - 1;
    }

    public void Write(int value, int bits) => Write((uint)value, bits);

    public void WriteUnary(uint zeros)
    {
        while (zeros >= 32)
        {
            Write(0u, 32);
            zeros -= 32;
        }
        Write(1u, (int)zeros + 1);
    }

    public void AlignByte()
    {
        if (_bits > 0) Write(0u, 8 - _bits);
    }

    private void Put(byte b)
    {
        if (Length == _buf.Length) Array.Resize(ref _buf, _buf.Length * 2);
        _buf[Length++] = b;
    }
}
