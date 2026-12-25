using System.Buffers;
using OneImage.Kernels;

namespace OneImage.Codecs.Jpeg;

/// <summary>Writes JPEG files: baseline or progressive, standard or optimized Huffman tables.</summary>
internal static class JpegEncoderCore
{
    public static void Encode(ImageEncodeRequest request, Stream destination, CancellationToken ct)
    {
        JpegEncoderOptions options = request.Options switch
        {
            null => new JpegEncoderOptions(),
            JpegEncoderOptions o => o,
            _ => throw new ArgumentException("JPEG encoding needs JpegEncoderOptions.", nameof(request)),
        };
        if (options.Quality is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "JPEG quality must be 1..100.");
        }

        if (options.RestartInterval is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "JPEG restart interval must be 0..65535.");
        }

        ImageFrameReader frame = request.Frames[0];
        if (frame.Width > 65535 || frame.Height > 65535)
        {
            throw new ImageOperationException("JPEG cannot represent images larger than 65535 pixels in either dimension.");
        }

        using var session = new JpegEncodeSession(frame, request.Metadata, options, destination, frame.Degree, ct);
        session.Run();
    }
}

internal sealed class JpegEncodeSession : IDisposable
{
    private sealed class Comp
    {
        public int H;
        public int V;
        public int Tq;
        public int BlocksPerLine;
        public int BlockRows;
        public int WidthInBlocks;
        public int HeightInBlocks;
        public int DcTable;
        public int AcTable;
        public short[] Blocks = [];
        public int Pred;
    }

    private sealed class ScanSpec
    {
        public int[] Comps = [];
        public int Ss;
        public int Se;
        public int Ah;
        public int Al;
    }

    private readonly ImageFrameReader _frame;
    private readonly ImageMetadata _meta;
    private readonly JpegEncoderOptions _o;
    private readonly Stream _dest;
    private readonly CancellationToken _ct;
    private readonly JpegBitWriter _w;
    private readonly JpegEntropyEncoder _enc;
    private readonly int _width;
    private readonly int _height;
    private readonly Comp[] _comps;
    private readonly int _hmax;
    private readonly int _vmax;
    private readonly int _mcusX;
    private readonly int _mcusY;
    private readonly int[][] _quant = new int[2][];
    private readonly uint[][] _recip = new uint[2][];
    private readonly JpegTableSet _tables = JpegTableSet.Rent();
    private readonly JpegHuffmanEncodeTable[] _dc;
    private readonly JpegHuffmanEncodeTable[] _ac;
    private readonly bool _color;
    private readonly bool _cmyk;
    private bool _storesAll;
    private readonly bool[] _sentDc = new bool[2];
    private readonly bool[] _sentAc = new bool[2];
    /// <summary>Baseline images with more pixels than this (about 4 MP) are transformed twice for optimized tables instead of holding every block.</summary>
    internal const long MaxStoredPixels = 1L << 22;

    /// <summary>Lowers the stored-pixel limit for the calling thread so tests can reach the two-pass path with small images; 0 means the default.</summary>
    [ThreadStatic]
    internal static long StoredPixelLimitForTests;

    private bool _countAc;
    private readonly long[][] _acFreq;
    private int _slot;
    private readonly int _degree;
    private bool _sentRestartInterval;
    private int _restartCounter;
    private int _restartIndex;

    /// <summary>Lets go of the scratch and tables kept for the next encode.</summary>
    public static void TrimPools()
    {
        RowScratch.Trim();
        JpegTableSet.Trim();
    }

    public JpegEncodeSession(ImageFrameReader frame, ImageMetadata meta, JpegEncoderOptions options, Stream dest, int degree, CancellationToken ct)
    {
        _dc = _tables.Dc;
        _ac = _tables.Ac;
        _acFreq = _tables.AcFreq;
        _frame = frame;
        _meta = meta;
        _degree = degree;
        _o = options;
        _dest = dest;
        _ct = ct;
        _w = new JpegBitWriter(dest);
        _enc = new JpegEntropyEncoder(_w);
        _width = frame.Width;
        _height = frame.Height;
        PixelFormat f = frame.Format;
        _cmyk = f.Model == ColorModel.Cmyk;
        _color = f.Model == ColorModel.Rgb;
        if (f.Sample != SampleType.U8 || f.HasAlpha || !(_cmyk || _color || f.Model == ColorModel.Gray))
        {
            throw new ImageOperationException($"The JPEG encoder cannot write {f} directly.");
        }

        int n = _cmyk ? 4 : _color ? 3 : 1;
        _comps = new Comp[n];
        for (int i = 0; i < n; i++)
        {
            _comps[i] = new Comp { H = 1, V = 1, Tq = (i == 1 || i == 2) && !_cmyk ? 1 : 0 };
        }

        if (_color)
        {
            (_comps[0].H, _comps[0].V) = o2(options.Subsampling);
        }

        _hmax = _comps[0].H;
        _vmax = _comps[0].V;
        _mcusX = (_width + (8 * _hmax) - 1) / (8 * _hmax);
        _mcusY = (_height + (8 * _vmax) - 1) / (8 * _vmax);
        foreach (Comp c in _comps)
        {
            c.BlocksPerLine = _mcusX * c.H;
            c.BlockRows = _mcusY * c.V;
            long dw = (((long)_width * c.H) + _hmax - 1) / _hmax;
            long dh = (((long)_height * c.V) + _vmax - 1) / _vmax;
            c.WidthInBlocks = (int)((dw + 7) / 8);
            c.HeightInBlocks = (int)((dh + 7) / 8);
            c.DcTable = c.Tq;
            c.AcTable = c.Tq;
        }

        BuildQuantTables(options.Quality);

        static (int, int) o2(JpegSubsampling s) => s switch
        {
            JpegSubsampling.Yuv444 => (1, 1),
            JpegSubsampling.Yuv422 => (2, 1),
            JpegSubsampling.Yuv440 => (1, 2),
            _ => (2, 2),
        };
    }

    public void Dispose()
    {
        _w.Dispose();
        if (_rowWriters is not null)
        {
            foreach (JpegBitWriter rw in _rowWriters)
            {
                rw.Dispose();
            }
        }

        _tables.Return(); // idempotent: a second call must not put the set in the pool twice
        foreach (Comp c in _comps)
        {
            if (c.Blocks.Length > 0)
            {
                Pools<short>.Pool.Return(c.Blocks);
                c.Blocks = [];
            }
        }
    }

    private void BuildQuantTables(int quality)
    {
        // The quality scale of the reference encoder (T.81 Annex K tables scaled, clamped to 8-bit baseline range).
        int scale = quality < 50 ? 5000 / quality : 200 - (quality * 2);
        for (int t = 0; t < 2; t++)
        {
            ReadOnlySpan<byte> basis = t == 0 ? JpegConstants.StdLuminanceQuant : JpegConstants.StdChrominanceQuant;
            int[] q = new int[64];
            uint[] r = new uint[64];
            for (int i = 0; i < 64; i++)
            {
                q[i] = Math.Clamp(((basis[i] * scale) + 50) / 100, 1, 255);
                r[i] = JpegFdct.Reciprocal(q[i]);
            }

            _quant[t] = q;
            _recip[t] = r;
        }
    }

    public void Run()
    {
        bool progressive = _o.Progressive;
        bool optimize = progressive || _o.OptimizeHuffman;

        // Optimized tables need the statistics of the whole image before the first byte of the scan. Keeping every quantized
        // block costs about 3 bytes per pixel, so very large baseline images are transformed twice instead (once to count,
        // once to write) and use memory proportional to the width. Progressive scans always keep the blocks.
        bool twoPass = optimize && !progressive && (long)_width * _height > (StoredPixelLimitForTests > 0 ? StoredPixelLimitForTests : MaxStoredPixels);
        _storesAll = optimize && !twoPass;
        WriteHeaders(progressive);

        // Without restart markers, the rows of an MCU row batch need no shared state besides the DC predictor chain, so rows are
        // claimed one at a time by whichever worker is free (see RunRows).
        bool rowParallel = !progressive && _o.RestartInterval == 0;
        if (!optimize)
        {
            _dc[0].Build(JpegConstants.DcLumaBits, JpegConstants.DcLumaVals);
            _dc[1].Build(JpegConstants.DcChromaBits, JpegConstants.DcChromaVals);
            _ac[0].Build(JpegConstants.AcLumaBits, JpegConstants.AcLumaVals);
            _ac[1].Build(JpegConstants.AcChromaBits, JpegConstants.AcChromaVals);
            var scan = new ScanSpec { Comps = Enumerable.Range(0, _comps.Length).ToArray(), Se = 63 };
            EmitScanTables(scan, false);
            WriteScanHeader(scan, false);
            BeginScan();
            if (rowParallel && _degree >= 2)
            {
                RunRows(code: true);
            }
            else if (_o.RestartInterval != 0 || _degree < 2)
            {
                ProduceBlocks(mcuRowDone: row => EncodeMcuRowSequential(row));
            }
            else
            {
                ProduceBlocks(mcuRowDone: null, batchDone: EncodeBatchParallel);
            }

            EndScan(null);
        }
        else
        {
            if (_storesAll)
            {
                foreach (Comp c in _comps)
                {
                    c.Blocks = Pools<short>.Pool.Rent(checked(c.BlocksPerLine * c.BlockRows * 64));
                }

                if (!rowParallel)
                {
                    ProduceBlocks(mcuRowDone: null);
                }
            }

            if (rowParallel)
            {
                // One pass gathers every symbol count (and keeps the blocks when they are stored).
                foreach (JpegHuffmanEncodeTable t in _dc)
                {
                    Array.Clear(t.Freq);
                }

                foreach (JpegHuffmanEncodeTable t in _ac)
                {
                    Array.Clear(t.Freq);
                }

                RunRows(code: false);
            }

            if (progressive)
            {
                foreach (ScanSpec s in ProgressiveScript())
                {
                    RunOptimizedScan(s, true, false);
                }
            }
            else
            {
                RunOptimizedScan(new ScanSpec { Comps = Enumerable.Range(0, _comps.Length).ToArray(), Se = 63 }, false, rowParallel);
            }
        }

        _w.WriteMarker(JpegConstants.Eoi);
        _w.Flush();
    }

    // ---- headers ----

    private void WriteHeaders(bool progressive)
    {
        _w.WriteMarker(JpegConstants.Soi);
        if (_cmyk)
        {
            // Adobe APP14: version 100, flags 0, transform 0 (CMYK). Adobe files store ink inverted.
            _w.WriteMarker(JpegConstants.App14);
            _w.WriteUInt16(14);
            _w.WriteBytes("Adobe"u8);
            _w.WriteUInt16(100);
            _w.WriteUInt16(0);
            _w.WriteUInt16(0);
            _w.WriteByte(0);
        }
        else
        {
            _w.WriteMarker(JpegConstants.App0);
            _w.WriteUInt16(16);
            _w.WriteBytes("JFIF\0"u8);
            _w.WriteUInt16(0x0101);
            _w.WriteByte(0);
            _w.WriteUInt16(1);
            _w.WriteUInt16(1);
            _w.WriteByte(0);
            _w.WriteByte(0);
        }

        WriteMetadata();
        int tables = _comps.Length == 3 ? 2 : 1;
        for (int t = 0; t < tables; t++)
        {
            _w.WriteMarker(JpegConstants.Dqt);
            _w.WriteUInt16(67);
            _w.WriteByte(t);
            for (int i = 0; i < 64; i++)
            {
                _w.WriteByte(_quant[t][JpegConstants.Zigzag[i]]);
            }
        }

        _w.WriteMarker(progressive ? JpegConstants.Sof2 : JpegConstants.Sof0);
        _w.WriteUInt16(8 + (3 * _comps.Length));
        _w.WriteByte(8);
        _w.WriteUInt16(_height);
        _w.WriteUInt16(_width);
        _w.WriteByte(_comps.Length);
        for (int i = 0; i < _comps.Length; i++)
        {
            _w.WriteByte(i + 1);
            _w.WriteByte((_comps[i].H << 4) | _comps[i].V);
            _w.WriteByte(_comps[i].Tq);
        }
    }

    private void WriteMetadata()
    {
        // The core has already corrected the dimension and orientation tags for the pixels being written.
        ReadOnlyMemory<byte> exif = _meta.Exif;
        if (exif.Length is > 0 and <= 65535 - 8)
        {
            _w.WriteMarker(JpegConstants.App1);
            _w.WriteUInt16(2 + 6 + exif.Length);
            _w.WriteBytes("Exif\0\0"u8);
            _w.WriteBytes(exif.Span);
        }

        ReadOnlySpan<byte> xmpId = "http://ns.adobe.com/xap/1.0/\0"u8;
        if (_meta.Xmp.Length > 0 && _meta.Xmp.Length <= 65535 - 2 - xmpId.Length)
        {
            _w.WriteMarker(JpegConstants.App1);
            _w.WriteUInt16(2 + xmpId.Length + _meta.Xmp.Length);
            _w.WriteBytes(xmpId);
            _w.WriteBytes(_meta.Xmp.Span);
        }

        if (_meta.IccProfile.Length > 0)
        {
            const int chunk = 65535 - 2 - 14;
            int count = (_meta.IccProfile.Length + chunk - 1) / chunk;
            if (count <= 255)
            {
                for (int i = 0; i < count; i++)
                {
                    ReadOnlySpan<byte> part = _meta.IccProfile.Span.Slice(i * chunk, Math.Min(chunk, _meta.IccProfile.Length - (i * chunk)));
                    _w.WriteMarker(JpegConstants.App2);
                    _w.WriteUInt16(2 + 14 + part.Length);
                    _w.WriteBytes("ICC_PROFILE\0"u8);
                    _w.WriteByte(i + 1);
                    _w.WriteByte(count);
                    _w.WriteBytes(part);
                }
            }
        }

        // IPTC-NAA records travel as Photoshop image resource 0x0404 inside an APP13 segment.
        if (_meta.Iptc.Length > 0 && _meta.Iptc.Length <= 65535 - 2 - 14 - 12 - 1)
        {
            int size = _meta.Iptc.Length;
            int padded = (size + 1) & ~1;
            _w.WriteMarker(JpegConstants.App13);
            _w.WriteUInt16(2 + 14 + 12 + padded);
            _w.WriteBytes("Photoshop 3.0\0"u8);
            _w.WriteBytes("8BIM"u8);
            _w.WriteUInt16(0x0404);
            _w.WriteUInt16(0);
            _w.WriteByte(size >> 24);
            _w.WriteByte((size >> 16) & 0xFF);
            _w.WriteByte((size >> 8) & 0xFF);
            _w.WriteByte(size & 0xFF);
            _w.WriteBytes(_meta.Iptc.Span);
            if (padded != size)
            {
                _w.WriteByte(0);
            }
        }
    }

    /// <summary>Writes the Huffman tables a scan needs that the decoder does not have yet, in component order (DC then AC for each).</summary>
    private void EmitScanTables(ScanSpec s, bool progressive)
    {
        bool needDc = !progressive || (s.Ss == 0 && s.Ah == 0);
        bool needAc = !progressive || s.Ss > 0;
        foreach (int ci in s.Comps)
        {
            Comp c = _comps[ci];
            if (needDc && !_sentDc[c.DcTable])
            {
                WriteDht(c.DcTable, _dc[c.DcTable]);
                _sentDc[c.DcTable] = true;
            }

            if (needAc && !_sentAc[c.AcTable])
            {
                WriteDht(0x10 | c.AcTable, _ac[c.AcTable]);
                _sentAc[c.AcTable] = true;
            }
        }
    }

    private void WriteDht(int tcth, JpegHuffmanEncodeTable t)
    {
        _w.WriteMarker(JpegConstants.Dht);
        _w.WriteUInt16(2 + 1 + 16 + t.Count);
        _w.WriteByte(tcth);
        for (int i = 1; i <= 16; i++)
        {
            _w.WriteByte(t.Bits[i]);
        }

        _w.WriteBytes(t.Values.AsSpan(0, t.Count));
    }

    private void WriteScanHeader(ScanSpec s, bool progressive)
    {
        if (_o.RestartInterval > 0 && !_sentRestartInterval)
        {
            _w.WriteMarker(JpegConstants.Dri);
            _w.WriteUInt16(4);
            _w.WriteUInt16(_o.RestartInterval);
            _sentRestartInterval = true;
        }

        _w.WriteMarker(JpegConstants.Sos);
        _w.WriteUInt16(6 + (2 * s.Comps.Length));
        _w.WriteByte(s.Comps.Length);
        foreach (int ci in s.Comps)
        {
            _w.WriteByte(ci + 1);
            int td = _comps[ci].DcTable;
            int ta = _comps[ci].AcTable;
            if (progressive)
            {
                // A progressive scan uses only DC or only AC tables; the unused selector is written as zero.
                if (s.Ss == 0)
                {
                    td = s.Ah == 0 ? td : 0;
                    ta = 0;
                }
                else
                {
                    td = 0;
                }
            }

            _w.WriteByte((td << 4) | ta);
        }

        _w.WriteByte(s.Ss);
        _w.WriteByte(progressive ? s.Se : 63);
        _w.WriteByte((s.Ah << 4) | s.Al);
    }

    // ---- pixel pipeline: rows -> component planes -> quantized blocks ----

    /// <summary>Per-worker buffers for turning one MCU row of pixels into quantized blocks.</summary>
    private sealed class RowScratch
    {
        private static readonly System.Collections.Concurrent.ConcurrentBag<RowScratch> s_pool = [];

        public static void Trim() => s_pool.Clear();

        public byte[][] Full = [];
        public byte[][] Planes = [];
        public int[] Coef = new int[64];
        public long[][] AcFreq = [new long[257], new long[257]];
        public long[][] DcFreq = [new long[32], new long[32]];
        public short[][] Blocks = [];

        // Encoders run back to back in a service; the shells are tiny but they add up as garbage, so they are reused.
        public static RowScratch Rent(int components)
        {
            if (!s_pool.TryTake(out RowScratch? sc))
            {
                sc = new RowScratch();
            }

            if (sc.Full.Length != components)
            {
                sc.Full = new byte[components][];
                sc.Planes = new byte[components][];
            }

            Array.Clear(sc.AcFreq[0]);
            Array.Clear(sc.AcFreq[1]);
            Array.Clear(sc.DcFreq[0]);
            Array.Clear(sc.DcFreq[1]);
            return sc;
        }

        public void Return()
        {
            Array.Clear(Full);
            Array.Clear(Planes);
            Blocks = [];
            s_pool.Add(this);
        }
    }

    /// <summary>
    /// Produces the quantized blocks of every MCU row. Pixels are read in order, a batch of MCU rows at a time; the batch's rows
    /// are transformed in parallel (each row is independent) and handed to <paramref name="mcuRowDone"/> in order. The bytes
    /// produced do not depend on the degree of parallelism.
    /// </summary>
    private void ProduceBlocks(Action<int>? mcuRowDone, Action<int, int>? batchDone = null)
    {
        // Symbol statistics are gathered here, on the transforming workers, whenever the blocks are produced for the counting
        // pass (stored blocks, or the first of two passes); the coding pass only codes.
        _countAc = !_o.Progressive && (_storesAll || _w.Counting);
        int rowsPerMcu = 8 * _vmax;
        int fw = _mcusX * 8 * _hmax;
        int channels = _frame.Format.ChannelCount;
        // MCU rows are transformed a few at a time (a power of two, so it divides the read chunk below); each worker takes one row of
        // a batch. Memory grows with the batch, so it is no larger than the degree.
        int workers = Math.Max(1, Math.Min(_degree, _mcusY));
        workers = 1 << (31 - System.Numerics.BitOperations.LeadingZeroCount((uint)workers));
        int batch = workers;

        // Pixels are read a tile row or more at a time straight into the input buffer: the source renders whole tile rows once
        // and nothing is copied through a band.
        int chunkMcus = Math.Max(Tile.Size / rowsPerMcu, batch);
        int inputBytes = Math.Max(1, _width * channels * rowsPerMcu);
        byte[]? input = null;
        int chunkStart = 0;
        int chunkEnd = 0;
        var scratch = new RowScratch[workers];
        short[][] streamBlocks = new short[_comps.Length][];
        try
        {
            // A tile row of pixels is a few MB, over the shared array pool's 1 MiB limit, so the tile store (which pools up to 4 MiB) supplies it:
            // from the shared pool every encode would allocate it afresh on the large object heap.
            input = PooledTileStore.Instance.Rent(checked(inputBytes * chunkMcus), clear: false);

            for (int w = 0; w < workers; w++)
            {
                RowScratch sc = RowScratch.Rent(_comps.Length);
                scratch[w] = sc;
                for (int i = 0; i < _comps.Length; i++)
                {
                    sc.Full[i] = Pools<byte>.Pool.Rent(fw * rowsPerMcu);
                    sc.Planes[i] = Pools<byte>.Pool.Rent(_comps[i].BlocksPerLine * 8 * 8 * _comps[i].V);
                }
            }

            // The streaming path holds one batch of MCU rows of blocks.
            if (!_storesAll)
            {
                for (int i = 0; i < _comps.Length; i++)
                {
                    streamBlocks[i] = Pools<short>.Pool.Rent(checked(_comps[i].BlocksPerLine * _comps[i].V * 64 * batch));
                    _comps[i].Blocks = streamBlocks[i];
                }
            }

            for (int first = 0; first < _mcusY; first += batch)
            {
                _ct.ThrowIfCancellationRequested();
                int count = Math.Min(batch, _mcusY - first);
                if (first >= chunkEnd)
                {
                    chunkStart = first;
                    chunkEnd = Math.Min(first + chunkMcus, _mcusY);
                    int y0 = chunkStart * rowsPerMcu;
                    _frame.ReadRegion(new ImageRect(0, y0, _width, Math.Min(chunkEnd * rowsPerMcu, _height) - y0), input, 0);
                }

                void DoRow(int k, RowScratch sc)
                {
                    int my = first + k;
                    int avail = Math.Min(rowsPerMcu, _height - (my * rowsPerMcu));
                    int groups = (avail + _vmax - 1) / _vmax;
                    int usable = groups * _vmax;
                    ConvertRows(input.AsSpan((first - chunkStart + k) * inputBytes, inputBytes), avail, usable, sc.Full, fw);
                    for (int ci = 0; ci < _comps.Length; ci++)
                    {
                        Downsample(sc.Full[ci], fw, usable, _comps[ci], sc.Planes[ci], groups);
                        QuantizeRow(_comps[ci], _comps[ci].Blocks, my, k, sc.Planes[ci], sc.Coef);
                        if (_countAc)
                        {
                            CountRowAc(_comps[ci], _comps[ci].Blocks, my, k, sc.AcFreq[_comps[ci].Tq]);
                        }
                    }
                }

                if (workers == 1 || count == 1)
                {
                    for (int k = 0; k < count; k++)
                    {
                        DoRow(k, scratch[0]);
                    }
                }
                else
                {
                    int used = Math.Min(workers, count);
                    Parallel.For(0, used, new ParallelOptions { MaxDegreeOfParallelism = used, CancellationToken = _ct }, w =>
                    {
                        for (int k = w; k < count; k += used)
                        {
                            DoRow(k, scratch[w]);
                        }
                    });
                }

                if (batchDone is not null)
                {
                    batchDone(first, count);
                }
                else if (mcuRowDone is not null)
                {
                    for (int k = 0; k < count; k++)
                    {
                        _slot = k;
                        mcuRowDone(first + k);
                    }
                }
            }

            if (_countAc)
            {
                foreach (RowScratch sc in scratch)
                {
                    for (int t = 0; t < 2; t++)
                    {
                        for (int i = 0; i < 257; i++)
                        {
                            _acFreq[t][i] += sc.AcFreq[t][i];
                        }
                    }
                }
            }
        }
        finally
        {
            if (input is not null)
            {
                PooledTileStore.Instance.Return(input);
            }

            foreach (RowScratch? sc in scratch)
            {
                if (sc is null)
                {
                    continue;
                }

                foreach (byte[]? b in sc.Full)
                {
                    if (b is not null)
                    {
                        Pools<byte>.Pool.Return(b);
                    }
                }

                foreach (byte[]? b in sc.Planes)
                {
                    if (b is not null)
                    {
                        Pools<byte>.Pool.Return(b);
                    }
                }

                sc.Return();
            }

            if (!_storesAll)
            {
                for (int i = 0; i < _comps.Length; i++)
                {
                    if (streamBlocks[i] is not null)
                    {
                        Pools<short>.Pool.Return(streamBlocks[i]);
                    }

                    _comps[i].Blocks = [];
                }
            }
        }
    }

    /// <summary>Converts input pixels to full-resolution component rows, replicating the last pixel to the padded width and the last row to a whole row group.</summary>
    private void ConvertRows(ReadOnlySpan<byte> input, int avail, int usable, byte[][] full, int fw)
    {
        int ch = _frame.Format.ChannelCount;
        for (int y = 0; y < usable; y++)
        {
            ReadOnlySpan<byte> src = input.Slice(Math.Min(y, avail - 1) * _width * ch, _width * ch);
            if (_color)
            {
                Span<byte> yy = full[0].AsSpan(y * fw, fw);
                Span<byte> cb = full[1].AsSpan(y * fw, fw);
                Span<byte> cr = full[2].AsSpan(y * fw, fw);
                JpegEncodeKernels.RgbToYCbCr(src, yy, cb, cr, _width);

                yy[_width..].Fill(yy[_width - 1]);
                cb[_width..].Fill(cb[_width - 1]);
                cr[_width..].Fill(cr[_width - 1]);
            }
            else if (_cmyk)
            {
                for (int k = 0; k < 4; k++)
                {
                    Span<byte> p = full[k].AsSpan(y * fw, fw);
                    for (int x = 0; x < _width; x++)
                    {
                        p[x] = (byte)(255 - src[(4 * x) + k]);
                    }

                    p[_width..].Fill(p[_width - 1]);
                }
            }
            else
            {
                Span<byte> p = full[0].AsSpan(y * fw, fw);
                src.CopyTo(p);
                p[_width..].Fill(p[_width - 1]);
            }
        }
    }

    /// <summary>Box-averages a full-resolution component into <paramref name="plane"/> (width BlocksPerLine * 8, V * 8 rows), then pads rows below the data by replication.</summary>
    private void Downsample(byte[] src, int fw, int usableRows, Comp c, byte[] plane, int groups)
    {
        int hx = _hmax / c.H;
        int vx = _vmax / c.V;
        int pw = c.BlocksPerLine * 8;
        int outRows = groups * c.V;
        for (int oy = 0; oy < outRows; oy++)
        {
            Span<byte> dst = plane.AsSpan(oy * pw, pw);
            if (hx == 1 && vx == 1)
            {
                src.AsSpan(oy * fw, pw).CopyTo(dst);
            }
            else if (hx == 2 && vx == 2)
            {
                JpegEncodeKernels.Average2x2(src.AsSpan(2 * oy * fw, fw), src.AsSpan(((2 * oy) + 1) * fw, fw), dst, pw);
            }
            else if (hx == 2)
            {
                JpegEncodeKernels.Average2x1(src.AsSpan(oy * fw, fw), dst, pw);
            }
            else
            {
                JpegEncodeKernels.Average1x2(src.AsSpan(2 * oy * fw, fw), src.AsSpan(((2 * oy) + 1) * fw, fw), dst, pw);
            }
        }

        for (int oy = outRows; oy < c.V * 8; oy++)
        {
            plane.AsSpan((outRows - 1) * pw, pw).CopyTo(plane.AsSpan(oy * pw, pw));
        }
    }

    /// <summary>
    /// Transforms and quantizes one MCU row of a component. Blocks wholly outside the component's real extent are
    /// "dummy" blocks: no AC data and the DC of the block before them, so they cost almost nothing to code.
    /// </summary>
    private void QuantizeRow(Comp c, short[] blocks, int my, int slot, byte[] plane, int[] coef)
    {
        int table = c.Tq;
        int pw = c.BlocksPerLine * 8;
        for (int by = 0; by < c.V; by++)
        {
            int absRow = (my * c.V) + by;
            int rowIndex = _storesAll ? absRow : (slot * c.V) + by;
            Span<short> row = blocks.AsSpan(rowIndex * c.BlocksPerLine * 64, c.BlocksPerLine * 64);
            bool realRow = absRow < c.HeightInBlocks;
            for (int bx = 0; bx < c.BlocksPerLine; bx++)
            {
                Span<short> blk = row.Slice(bx * 64, 64);
                if (realRow && bx < c.WidthInBlocks)
                {
                    JpegFdct.ForwardQuantize(plane.AsSpan((by * 8 * pw) + (bx * 8)), pw, _quant[table], _recip[table], JpegConstants.Zigzag, blk);
                }
                else
                {
                    blk.Clear();
                    if (realRow)
                    {
                        // Right-edge dummy block: repeat the DC of the block before it.
                        blk[0] = row[(bx - 1) * 64];
                    }
                    else if (by > 0)
                    {
                        // Bottom dummy row: DC of the last block of the row above within the same MCU.
                        int srcCol = ((bx / c.H) * c.H) + c.H - 1;
                        blk[0] = blocks[(((rowIndex - 1) * c.BlocksPerLine) + srcCol) * 64];
                    }
                }
            }
        }

    }

    /// <summary>Adds the AC symbol counts of one MCU row of freshly quantized blocks (the same blocks, in any order, that the scan will code).</summary>
    private void CountRowAc(Comp c, short[] blocks, int my, int slot, long[] freq)
    {
        for (int by = 0; by < c.V; by++)
        {
            int absRow = (my * c.V) + by;
            if (_comps.Length == 1 && absRow >= c.HeightInBlocks)
            {
                continue;
            }

            int cols = _comps.Length == 1 ? c.WidthInBlocks : c.BlocksPerLine;
            int rowIndex = _storesAll ? absRow : (slot * c.V) + by;
            Span<short> row = blocks.AsSpan(rowIndex * c.BlocksPerLine * 64, c.BlocksPerLine * 64);
            for (int bx = 0; bx < cols; bx++)
            {
                JpegEntropyEncoder.CountAc(row.Slice(bx * 64, 64), freq);
            }
        }
    }

    /// <summary>
    /// Baseline pass over all MCU rows without restart markers, either gathering symbol statistics (<paramref name="code"/> false)
    /// or writing the entropy-coded data. Source pixels are read a chunk of rows at a time; inside a chunk each worker claims the
    /// next unclaimed row and does all of its work (color conversion, downsampling, transform, and counting or coding), so
    /// there is no barrier between stages. Only the DC predictor links rows: the first block of a row is coded against the last
    /// block of the row before it, which its owner publishes as soon as the row is quantized. Rows are claimed in order, so the
    /// owner of the row before is always running and the wait cannot deadlock. Coded rows go to private bit buffers and are
    /// appended in row order, so the bytes do not depend on the degree of parallelism.
    /// </summary>
    private void RunRows(bool code)
    {
        int n = _comps.Length;
        int rowsPerMcu = 8 * _vmax;
        int fw = _mcusX * 8 * _hmax;
        int channels = _frame.Format.ChannelCount;
        int workers = Math.Max(1, Math.Min(_degree, _mcusY));
        workers = 1 << (31 - System.Numerics.BitOperations.LeadingZeroCount((uint)workers));
        int chunkMcus = Math.Max(Tile.Size / rowsPerMcu, workers);
        int inputBytes = Math.Max(1, _width * channels * rowsPerMcu);

        // DC chain: the first and last DC of every component in every row, and whether a row's last DCs are published.
        int[] firstDc = new int[_mcusY * n];
        int[] lastDc = new int[_mcusY * n];
        int[] published = new int[_mcusY];
        int[] rowDone = new int[code ? chunkMcus : 0];
        object appendLock = new();
        int failed = 0;

        byte[]? input = null;
        var scratch = new RowScratch[workers];
        var rowWriters = new JpegBitWriter?[code ? chunkMcus : 0];
        var rowEncoders = new JpegEntropyEncoder?[code ? chunkMcus : 0];
        try
        {
            input = PooledTileStore.Instance.Rent(checked(inputBytes * chunkMcus), clear: false);
            for (int w = 0; w < workers; w++)
            {
                RowScratch sc = RowScratch.Rent(n);
                scratch[w] = sc;
                for (int i = 0; i < n; i++)
                {
                    sc.Full[i] = Pools<byte>.Pool.Rent(fw * rowsPerMcu);
                    sc.Planes[i] = Pools<byte>.Pool.Rent(_comps[i].BlocksPerLine * 8 * 8 * _comps[i].V);
                }

                if (!_storesAll)
                {
                    sc.Blocks = new short[n][];
                    for (int i = 0; i < n; i++)
                    {
                        sc.Blocks[i] = Pools<short>.Pool.Rent(checked(_comps[i].BlocksPerLine * _comps[i].V * 64));
                    }
                }
            }

            for (int k = 0; k < rowWriters.Length; k++)
            {
                rowWriters[k] = new JpegBitWriter();
                rowEncoders[k] = new JpegEntropyEncoder(rowWriters[k]!);
            }

            for (int chunkStart = 0; chunkStart < _mcusY; chunkStart += chunkMcus)
            {
                _ct.ThrowIfCancellationRequested();
                int chunkEnd = Math.Min(chunkStart + chunkMcus, _mcusY);
                int y0 = chunkStart * rowsPerMcu;
                _frame.ReadRegion(new ImageRect(0, y0, _width, Math.Min(chunkEnd * rowsPerMcu, _height) - y0), input, 0);

                int chunkFirst = chunkStart;
                int next = chunkStart;
                int nextAppend = chunkStart;
                Array.Clear(rowDone);
                void Work(int w)
                {
                    RowScratch sc = scratch[w];
                    try
                    {
                        int my;
                        while ((my = Interlocked.Increment(ref next) - 1) < chunkEnd)
                        {
                            DoRow(my, sc);
                        }
                    }
                    catch
                    {
                        Volatile.Write(ref failed, 1);
                        throw;
                    }
                }

                void DoRow(int my, RowScratch sc)
                {
                    int avail = Math.Min(rowsPerMcu, _height - (my * rowsPerMcu));
                    int groups = (avail + _vmax - 1) / _vmax;
                    int usable = groups * _vmax;
                    ConvertRows(input.AsSpan((my - chunkFirst) * inputBytes, inputBytes), avail, usable, sc.Full, fw);
                    for (int ci = 0; ci < n; ci++)
                    {
                        Comp c = _comps[ci];
                        short[] blocks = _storesAll ? c.Blocks : sc.Blocks[ci];
                        Downsample(sc.Full[ci], fw, usable, c, sc.Planes[ci], groups);
                        QuantizeRow(c, blocks, my, 0, sc.Planes[ci], sc.Coef);
                        if (!code)
                        {
                            CountRowAc(c, blocks, my, 0, sc.AcFreq[c.Tq]);
                        }

                        // The last block of the row in coding order is the bottom-right one of the row's last MCU.
                        int lr = _storesAll ? (my * c.V) + c.V - 1 : c.V - 1;
                        lastDc[(my * n) + ci] = blocks[((lr * c.BlocksPerLine) + c.BlocksPerLine - 1) * 64];
                    }

                    if (!code)
                    {
                        CountRowDc(my, sc, firstDc);
                        return;
                    }

                    Volatile.Write(ref published[my], 1);
                    JpegBitWriter wr = rowWriters[my - chunkFirst]!;
                    JpegEntropyEncoder enc = rowEncoders[my - chunkFirst]!;
                    wr.Reset();
                    enc.Reset();
                    Span<int> pred = stackalloc int[n];
                    if (my > 0)
                    {
                        var spin = new SpinWait();
                        while (Volatile.Read(ref published[my - 1]) == 0)
                        {
                            if (Volatile.Read(ref failed) != 0)
                            {
                                return;
                            }

                            spin.SpinOnce();
                        }

                        for (int ci = 0; ci < n; ci++)
                        {
                            pred[ci] = lastDc[((my - 1) * n) + ci];
                        }
                    }

                    for (int mx = 0; mx < _mcusX; mx++)
                    {
                        for (int ci = 0; ci < n; ci++)
                        {
                            Comp c = _comps[ci];
                            short[] blocks = _storesAll ? c.Blocks : sc.Blocks[ci];
                            for (int by = 0; by < c.V; by++)
                            {
                                int lr = _storesAll ? (my * c.V) + by : by;
                                for (int bx = 0; bx < c.H; bx++)
                                {
                                    int idx = ((lr * c.BlocksPerLine) + (mx * c.H) + bx) * 64;
                                    enc.EncodeBaseline(blocks.AsSpan(idx, 64), ref pred[ci], _dc[c.DcTable], _ac[c.AcTable]);
                                }
                            }
                        }
                    }

                    Volatile.Write(ref rowDone[my - chunkFirst], 1);
                    DrainRows();
                }

                // Whoever finishes a row appends every row that is ready, in order, to the output; a worker that finds the lock
                // taken leaves it to the holder, which looks again before it leaves. Appending (which byte-stuffs) thus overlaps
                // the work of the other workers instead of following it.
                void DrainRows()
                {
                    while (true)
                    {
                        if (!Monitor.TryEnter(appendLock))
                        {
                            return;
                        }

                        try
                        {
                            while (nextAppend < chunkEnd && Volatile.Read(ref rowDone[nextAppend - chunkFirst]) != 0)
                            {
                                _w.AppendRaw(rowWriters[nextAppend - chunkFirst]!);
                                nextAppend++;
                            }
                        }
                        finally
                        {
                            Monitor.Exit(appendLock);
                        }

                        if (Volatile.Read(ref nextAppend) >= chunkEnd || Volatile.Read(ref rowDone[Volatile.Read(ref nextAppend) - chunkFirst]) == 0)
                        {
                            return;
                        }
                    }
                }

                int used = Math.Min(workers, chunkEnd - chunkStart);
                if (used == 1)
                {
                    Work(0);
                }
                else
                {
                    Parallel.For(0, used, new ParallelOptions { MaxDegreeOfParallelism = used, CancellationToken = _ct }, Work);
                }

                if (code)
                {
                    DrainRows();
                }
            }

            if (!code)
            {
                // The DC difference across each row boundary was left out of the per-row counts.
                for (int my = 0; my < _mcusY; my++)
                {
                    for (int ci = 0; ci < n; ci++)
                    {
                        int diff = firstDc[(my * n) + ci] - (my == 0 ? 0 : lastDc[((my - 1) * n) + ci]);
                        _dc[_comps[ci].DcTable].Freq[32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Abs(diff))]++;
                    }
                }

                foreach (RowScratch sc in scratch)
                {
                    for (int t = 0; t < 2; t++)
                    {
                        for (int i = 0; i < 257; i++)
                        {
                            _ac[t].Freq[i] += sc.AcFreq[t][i];
                        }

                        for (int i = 0; i < sc.DcFreq[t].Length; i++)
                        {
                            _dc[t].Freq[i] += sc.DcFreq[t][i];
                        }
                    }
                }
            }
        }
        finally
        {
            if (input is not null)
            {
                PooledTileStore.Instance.Return(input);
            }

            foreach (JpegBitWriter? rw in rowWriters)
            {
                rw?.Dispose();
            }

            foreach (RowScratch? sc in scratch)
            {
                if (sc is null)
                {
                    continue;
                }

                foreach (byte[]? b in sc.Full)
                {
                    if (b is not null)
                    {
                        Pools<byte>.Pool.Return(b);
                    }
                }

                foreach (byte[]? b in sc.Planes)
                {
                    if (b is not null)
                    {
                        Pools<byte>.Pool.Return(b);
                    }
                }

                foreach (short[]? b in sc.Blocks)
                {
                    if (b is not null)
                    {
                        Pools<short>.Pool.Return(b);
                    }
                }

                sc.Return();
            }
        }
    }

    /// <summary>
    /// Counts the DC difference categories of one freshly quantized MCU row in coding order, leaving out the first block of
    /// each component (its predictor is the previous row's last block, known only later) and recording that block's DC.
    /// </summary>
    private void CountRowDc(int my, RowScratch sc, int[] firstDc)
    {
        int n = _comps.Length;
        for (int ci = 0; ci < n; ci++)
        {
            Comp c = _comps[ci];
            short[] blocks = _storesAll ? c.Blocks : sc.Blocks[ci];
            long[] freq = sc.DcFreq[c.DcTable];
            int first = (_storesAll ? my * c.V * c.BlocksPerLine : 0) * 64;
            int p = blocks[first];
            firstDc[(my * n) + ci] = p;
            for (int mx = 0; mx < _mcusX; mx++)
            {
                for (int by = 0; by < c.V; by++)
                {
                    int lr = _storesAll ? (my * c.V) + by : by;
                    for (int bx = 0; bx < c.H; bx++)
                    {
                        if (mx == 0 && by == 0 && bx == 0)
                        {
                            continue;
                        }

                        int dc = blocks[((lr * c.BlocksPerLine) + (mx * c.H) + bx) * 64];
                        int diff = dc - p;
                        p = dc;
                        freq[32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Abs(diff))]++;
                    }
                }
            }
        }
    }

    // ---- entropy coding ----

    private void BeginScan()
    {
        foreach (Comp c in _comps)
        {
            c.Pred = 0;
        }

        _enc.Reset();
        _restartCounter = 0;
        _restartIndex = 0;
    }

    private void EndScan(JpegHuffmanEncodeTable? ac)
    {
        if (ac is not null)
        {
            _enc.EmitEobRun(ac);
        }

        _w.AlignWithOnes();
    }

    private void RestartIfDue(JpegHuffmanEncodeTable? acForEob)
    {
        int ri = _o.RestartInterval;
        if (ri == 0)
        {
            return;
        }

        if (_restartCounter == ri)
        {
            if (acForEob is not null)
            {
                _enc.EmitEobRun(acForEob);
            }

            _w.AlignWithOnes();
            if (!_w.Counting)
            {
                _w.WriteMarker(0xD0 + (_restartIndex & 7));
            }

            _restartIndex++;
            _restartCounter = 0;
            foreach (Comp c in _comps)
            {
                c.Pred = 0;
            }
        }

        _restartCounter++;
    }

    private void EncodeMcuRowSequential(int my)
    {
        // Streaming: blocks of this MCU row are in each component's buffer, row 'by' at offset by.
        for (int mx = 0; mx < _mcusX; mx++)
        {
            RestartIfDue(null);
            for (int ci = 0; ci < _comps.Length; ci++)
            {
                Comp c = _comps[ci];
                for (int by = 0; by < c.V; by++)
                {
                    for (int bx = 0; bx < c.H; bx++)
                    {
                        int idx = ((((_slot * c.V) + by) * c.BlocksPerLine) + (mx * c.H) + bx) * 64;
                        _enc.EncodeBaseline(c.Blocks.AsSpan(idx, 64), ref c.Pred, _dc[c.DcTable], _ac[c.AcTable]);
                    }
                }
            }
        }

        _ = my;
    }

    private JpegBitWriter[]? _rowWriters;
    private JpegEntropyEncoder[]? _rowEncoders;

    /// <summary>
    /// Codes a batch of freshly transformed MCU rows in parallel, one row per task, into private raw bit buffers that are then
    /// appended in order. Only the first DC predictor of a row depends on the row before it: it is the DC of that row's last
    /// block, which is already in the batch (or in <see cref="Comp.Pred"/> for the first row). The bytes equal those of the
    /// sequential coder.
    /// </summary>
    private void EncodeBatchParallel(int first, int count)
    {
        if (_rowWriters is null || _rowWriters.Length < count)
        {
            if (_rowWriters is not null)
            {
                foreach (JpegBitWriter w in _rowWriters)
                {
                    w.Dispose();
                }
            }

            _rowWriters = new JpegBitWriter[count];
            _rowEncoders = new JpegEntropyEncoder[count];
            for (int k = 0; k < count; k++)
            {
                _rowWriters[k] = new JpegBitWriter();
                _rowEncoders[k] = new JpegEntropyEncoder(_rowWriters[k]);
            }
        }

        JpegBitWriter[] writers = _rowWriters;
        JpegEntropyEncoder[] encoders = _rowEncoders!;
        int comps = _comps.Length;
        int[] startPred = new int[comps];
        for (int ci = 0; ci < comps; ci++)
        {
            startPred[ci] = _comps[ci].Pred;
        }

        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = count, CancellationToken = _ct }, k =>
        {
            writers[k].Reset();
            JpegEntropyEncoder enc = encoders[k];
            enc.Reset();
            var pred = new int[comps];
            for (int ci = 0; ci < comps; ci++)
            {
                Comp c = _comps[ci];
                pred[ci] = k == 0 ? startPred[ci] : c.Blocks[((((((k - 1) * c.V) + c.V) - 1) * c.BlocksPerLine) + c.BlocksPerLine - 1) * 64];
            }

            for (int mx = 0; mx < _mcusX; mx++)
            {
                for (int ci = 0; ci < comps; ci++)
                {
                    Comp c = _comps[ci];
                    for (int by = 0; by < c.V; by++)
                    {
                        for (int bx = 0; bx < c.H; bx++)
                        {
                            int idx = ((((k * c.V) + by) * c.BlocksPerLine) + (mx * c.H) + bx) * 64;
                            enc.EncodeBaseline(c.Blocks.AsSpan(idx, 64), ref pred[ci], _dc[c.DcTable], _ac[c.AcTable]);
                        }
                    }
                }
            }
        });

        for (int k = 0; k < count; k++)
        {
            _w.AppendRaw(writers[k]);
        }

        for (int ci = 0; ci < comps; ci++)
        {
            Comp c = _comps[ci];
            c.Pred = c.Blocks[((((((count - 1) * c.V) + c.V) - 1) * c.BlocksPerLine) + c.BlocksPerLine - 1) * 64];
        }
    }

    /// <summary>Runs one scan over the stored coefficients: a statistics pass, table output, then the coding pass.</summary>
    private void RunOptimizedScan(ScanSpec s, bool progressive, bool countsDone)
    {
        bool needDc = !progressive || (s.Ss == 0 && s.Ah == 0);
        bool needAc = !progressive || s.Ss > 0;

        // Component-to-table mapping: luma uses table 0, the others table 1.
        foreach (int ci in s.Comps)
        {
            _comps[ci].DcTable = _comps[ci].Tq;
            _comps[ci].AcTable = _comps[ci].Tq;
        }

        if (!countsDone)
        {
            foreach (JpegHuffmanEncodeTable t in _dc)
            {
                Array.Clear(t.Freq);
            }

            foreach (JpegHuffmanEncodeTable t in _ac)
            {
                Array.Clear(t.Freq);
            }

            _w.Counting = true;
            _enc.DcOnly = !_o.Progressive;
            EncodeStoredScan(s, progressive);
            _enc.DcOnly = false;
            _w.Counting = false;
        }

        if (_countAc && !countsDone)
        {
            // The AC symbols were counted while the blocks were produced.
            for (int t = 0; t < 2; t++)
            {
                for (int i = 0; i < 257; i++)
                {
                    _ac[t].Freq[i] += _acFreq[t][i];
                }
            }
        }

        bool dc0 = false, dc1 = false, ac0 = false, ac1 = false;
        foreach (int ci in s.Comps)
        {
            if (needDc)
            {
                if (_comps[ci].DcTable == 0)
                {
                    dc0 = true;
                }
                else
                {
                    dc1 = true;
                }
            }

            if (needAc)
            {
                if (_comps[ci].AcTable == 0)
                {
                    ac0 = true;
                }
                else
                {
                    ac1 = true;
                }
            }
        }

        if (dc0)
        {
            _dc[0].BuildOptimal();
        }

        if (dc1)
        {
            _dc[1].BuildOptimal();
        }

        if (ac0)
        {
            _ac[0].BuildOptimal();
        }

        if (ac1)
        {
            _ac[1].BuildOptimal();
        }

        Array.Clear(_sentDc);
        Array.Clear(_sentAc);
        EmitScanTables(s, progressive);
        WriteScanHeader(s, progressive);
        if (!progressive && _storesAll && _comps.Length > 1 && _o.RestartInterval == 0 && _degree > 1 && _mcusY >= 8)
        {
            EncodeStoredScanParallel();
        }
        else
        {
            EncodeStoredScan(s, progressive);
        }
    }

    /// <summary>
    /// Codes the stored blocks of a baseline interleaved scan in parallel: bands of MCU rows are coded into private raw bit
    /// buffers (the first DC predictor of a band is the DC of the block coded just before it) and appended in order, where
    /// byte stuffing is applied. The bytes equal those of the sequential coder.
    /// </summary>
    private void EncodeStoredScanParallel()
    {
        BeginScan();
        int bands = Math.Min(_mcusY, _degree * 4);
        var raw = new JpegBitWriter[bands];
        try
        {
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = _degree, CancellationToken = _ct }, b =>
            {
                int my0 = (int)((long)_mcusY * b / bands);
                int my1 = (int)((long)_mcusY * (b + 1) / bands);
                var w = new JpegBitWriter();
                raw[b] = w;
                var enc = new JpegEntropyEncoder(w);
                var pred = new int[_comps.Length];
                if (my0 > 0)
                {
                    for (int ci = 0; ci < _comps.Length; ci++)
                    {
                        Comp c = _comps[ci];
                        pred[ci] = c.Blocks[((((my0 * c.V) - 1) * c.BlocksPerLine) + c.BlocksPerLine - 1) * 64];
                    }
                }

                for (int my = my0; my < my1; my++)
                {
                    for (int mx = 0; mx < _mcusX; mx++)
                    {
                        for (int ci = 0; ci < _comps.Length; ci++)
                        {
                            Comp c = _comps[ci];
                            for (int by = 0; by < c.V; by++)
                            {
                                for (int bx = 0; bx < c.H; bx++)
                                {
                                    int idx = ((((my * c.V) + by) * c.BlocksPerLine) + (mx * c.H) + bx) * 64;
                                    enc.EncodeBaseline(c.Blocks.AsSpan(idx, 64), ref pred[ci], _dc[c.DcTable], _ac[c.AcTable]);
                                }
                            }
                        }
                    }
                }
            });

            for (int b = 0; b < bands; b++)
            {
                _w.AppendRaw(raw[b]);
                raw[b].Dispose();
                raw[b] = null!;
            }
        }
        finally
        {
            foreach (JpegBitWriter? w in raw)
            {
                w?.Dispose();
            }
        }

        EndScan(null);
    }

    private void EncodeStoredScan(ScanSpec s, bool progressive)
    {
        BeginScan();
        if (!_storesAll)
        {
            if (!_w.Counting && !progressive && _o.RestartInterval == 0 && _degree >= 2)
            {
                RunRows(code: true);
            }
            else if (_w.Counting || _o.RestartInterval != 0 || _degree < 2)
            {
                ProduceBlocks(mcuRowDone: EncodeMcuRowSequential);
            }
            else
            {
                ProduceBlocks(mcuRowDone: null, batchDone: EncodeBatchParallel);
            }

            EndScan(null);
            return;
        }

        bool interleaved = s.Comps.Length > 1;
        JpegHuffmanEncodeTable? lastAc = null;
        int rows;
        int cols;
        if (interleaved)
        {
            rows = _mcusY;
            cols = _mcusX;
        }
        else
        {
            Comp only = _comps[s.Comps[0]];
            rows = only.HeightInBlocks;
            cols = only.WidthInBlocks;
        }

        for (int my = 0; my < rows; my++)
        {
            _ct.ThrowIfCancellationRequested();
            for (int mx = 0; mx < cols; mx++)
            {
                RestartIfDue(progressive && s.Ss > 0 ? _ac[_comps[s.Comps[0]].AcTable] : null);
                if (interleaved)
                {
                    foreach (int ci in s.Comps)
                    {
                        Comp c = _comps[ci];
                        for (int by = 0; by < c.V; by++)
                        {
                            for (int bx = 0; bx < c.H; bx++)
                            {
                                int idx = ((((my * c.V) + by) * c.BlocksPerLine) + (mx * c.H) + bx) * 64;
                                EncodeBlock(s, progressive, c, idx, ref lastAc);
                            }
                        }
                    }
                }
                else
                {
                    Comp c = _comps[s.Comps[0]];
                    EncodeBlock(s, progressive, c, ((my * c.BlocksPerLine) + mx) * 64, ref lastAc);
                }
            }
        }

        EndScan(progressive && s.Ss > 0 ? _ac[_comps[s.Comps[0]].AcTable] : null);
    }

    private void EncodeBlock(ScanSpec s, bool progressive, Comp c, int idx, ref JpegHuffmanEncodeTable? lastAc)
    {
        ReadOnlySpan<short> blk = c.Blocks.AsSpan(idx, 64);
        if (!progressive)
        {
            _enc.EncodeBaseline(blk, ref c.Pred, _dc[c.DcTable], _ac[c.AcTable]);
        }
        else if (s.Ss == 0)
        {
            if (s.Ah == 0)
            {
                _enc.EncodeDcFirst(blk, ref c.Pred, _dc[c.DcTable], s.Al);
            }
            else
            {
                _enc.EncodeDcRefine(blk, s.Al);
            }
        }
        else
        {
            lastAc = _ac[c.AcTable];
            if (s.Ah == 0)
            {
                _enc.EncodeAcFirst(blk, lastAc, s.Ss, s.Se, s.Al);
            }
            else
            {
                _enc.EncodeAcRefine(blk, lastAc, s.Ss, s.Se, s.Al);
            }
        }
    }

    /// <summary>Test and tooling switch: write progressive files with spectral selection only, to exercise decoders on files without refinement scans.</summary>
    internal static bool SpectralOnlyScript;

    /// <summary>The scan sequence of the reference encoder's default progression (low-frequency detail first, then refinement).</summary>
    private List<ScanSpec> ProgressiveScript()
    {
        int n = _comps.Length;
        int[] all = Enumerable.Range(0, n).ToArray();
        if (SpectralOnlyScript)
        {
            // No successive approximation: DC for all components, then each component's whole AC band in one scan.
            var plain = new List<ScanSpec> { new() { Comps = all, Ss = 0, Se = 0, Ah = 0, Al = 0 } };
            for (int i = 0; i < n; i++)
            {
                plain.Add(new ScanSpec { Comps = [i], Ss = 1, Se = 63, Ah = 0, Al = 0 });
            }

            return plain;
        }

        var list = new List<ScanSpec>
        {
            new() { Comps = all, Ss = 0, Se = 0, Ah = 0, Al = 1 },
            new() { Comps = [0], Ss = 1, Se = 5, Ah = 0, Al = 2 },
        };
        for (int i = n - 1; i >= 1; i--)
        {
            list.Add(new ScanSpec { Comps = [i], Ss = 1, Se = 63, Ah = 0, Al = 1 });
        }

        list.Add(new ScanSpec { Comps = [0], Ss = 6, Se = 63, Ah = 0, Al = 2 });
        list.Add(new ScanSpec { Comps = [0], Ss = 1, Se = 63, Ah = 2, Al = 1 });
        list.Add(new ScanSpec { Comps = all, Ss = 0, Se = 0, Ah = 1, Al = 0 });
        for (int i = n - 1; i >= 1; i--)
        {
            list.Add(new ScanSpec { Comps = [i], Ss = 1, Se = 63, Ah = 1, Al = 0 });
        }

        list.Add(new ScanSpec { Comps = [0], Ss = 1, Se = 63, Ah = 1, Al = 0 });
        return list;
    }
}

/// <summary>The Huffman tables and AC symbol counters of one encode, pooled so back-to-back encodes do not allocate them again.</summary>
internal sealed class JpegTableSet
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<JpegTableSet> s_pool = [];

    public static void Trim() => s_pool.Clear();

    private int _returned;

    public JpegHuffmanEncodeTable[] Dc { get; } = [new(), new()];

    public JpegHuffmanEncodeTable[] Ac { get; } = [new(), new()];

    public long[][] AcFreq { get; } = [new long[257], new long[257]];

    public static JpegTableSet Rent() => s_pool.TryTake(out JpegTableSet? t) ? t : new JpegTableSet();

    public void Return()
    {
        if (Interlocked.Exchange(ref _returned, 1) != 0)
        {
            return;
        }

        foreach (JpegHuffmanEncodeTable d in Dc)
        {
            d.Reset();
        }

        foreach (JpegHuffmanEncodeTable a in Ac)
        {
            a.Reset();
        }

        Array.Clear(AcFreq[0]);
        Array.Clear(AcFreq[1]);
        Volatile.Write(ref _returned, 0);
        s_pool.Add(this);
    }
}
