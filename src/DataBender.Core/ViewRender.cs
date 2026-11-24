using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>Ce que dessine une fenêtre de temps : les deux enveloppes, la diff d'octets et le spectrogramme du détruit.</summary>
public sealed record ViewRendering(WaveformData Original, WaveformData Current, float[] Diff, SpectrogramData Spectro);

/// <summary>
/// Les enveloppes de l'original déjà calculées, par fenêtre et nombre de
/// colonnes. L'original ne change jamais : après une passe, une annulation ou
/// un rétablissement, le front redemande la même fenêtre, et son enveloppe
/// d'origine n'a pas à être recalculée. Borné aux <see cref="Capacity"/>
/// fenêtres les plus récentes, quelques dizaines de Ko par fichier.
/// </summary>
public sealed class EnvelopeCache
{
    public const int Capacity = 16;

    private readonly Lock _lock = new();
    private readonly LinkedList<(ViewWindow View, int Buckets, WaveformData Data)> _entries = new();

    public int Count
    {
        get
        {
            lock (_lock) return _entries.Count;
        }
    }

    public bool TryGet(ViewWindow view, int buckets, out WaveformData data)
    {
        lock (_lock)
        {
            for (var node = _entries.First; node is not null; node = node.Next)
            {
                if (node.Value.View != view || node.Value.Buckets != buckets) continue;
                // le plus récemment servi passe devant
                _entries.Remove(node);
                _entries.AddFirst(node);
                data = node.Value.Data;
                return true;
            }
        }
        data = null!;
        return false;
    }

    public void Add(ViewWindow view, int buckets, WaveformData data)
    {
        lock (_lock)
        {
            for (var node = _entries.First; node is not null; node = node.Next)
            {
                if (node.Value.View != view || node.Value.Buckets != buckets) continue;
                _entries.Remove(node);
                break;
            }
            _entries.AddFirst((view, buckets, data));
            while (_entries.Count > Capacity) _entries.RemoveLast();
        }
    }

    public void Clear()
    {
        lock (_lock) _entries.Clear();
    }
}

/// <summary>
/// Le rendu d'une fenêtre de temps, au bit près celui de
/// <see cref="Waveform.Extract"/> sur les deux états, de
/// <see cref="DiffMap.Compute(FileBuffer, int, long, long)"/> et de
/// <see cref="Spectrogram.Compute"/> sur l'état courant, mais lu une seule
/// fois :
/// <list type="bullet">
/// <item>une fenêtre où rien n'a changé (<see cref="OperationJournal.ChangedBytes"/>
/// à 0) ne lit que l'original : l'enveloppe du courant est la sienne, la diff est
/// nulle ;</item>
/// <item>sinon, chaque état est lu une fois, par fenêtres d'1 Mio, pour les deux
/// enveloppes, la diff et les colonnes du spectrogramme, au lieu de quatre
/// lectures de la fenêtre et d'une par colonne ;</item>
/// <item>l'enveloppe de l'original vient du cache quand la fenêtre a déjà été
/// rendue.</item>
/// </list>
/// Repli sur les calculs séparés quand les colonnes de l'enveloppe se
/// chevauchent (moins de frames que de colonnes, à très fort zoom).
/// </summary>
public static class ViewRender
{
    /// <summary>Le seuil de <see cref="DiffMap.Compute(FileBuffer, int, long, long)"/> : en deçà, il compare les octets ; au-delà, il lit ses compteurs.</summary>
    private const long DirectDiffBucketBytes = 4L << 20;

    private const int WindowBytes = 1024 * 1024;

    /// <exception cref="OperationCanceledException"><paramref name="ct"/> annulé : la vue n'est plus attendue.</exception>
    public static ViewRendering Render(FileBuffer buffer, OperationJournal journal, WavFormat wav, ViewWindow view,
                                       int buckets, int spectroColumns, int spectroRows,
                                       EnvelopeCache? originals = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(wav);
        if (view.Span <= 0) view = ViewWindow.Full;
        buckets = Math.Max(1, buckets);
        spectroColumns = Math.Max(1, spectroColumns);
        spectroRows = Math.Max(1, spectroRows);

        var layout = Layout.Of(buffer.Length, wav, view, buckets, spectroColumns, spectroRows);

        // rien de changé dans tout ce que la vue lit : l'original suffit
        if (layout.ReadEnd <= layout.ReadStart || journal.ChangedBytes(layout.ReadStart, layout.ReadEnd - layout.ReadStart) == 0)
        {
            var same = Original(buffer, wav, view, buckets, originals, ct);
            var spectro = layout.Plan is null
                ? SpectrogramData.Empty(spectroColumns, spectroRows)
                : Spectrogram.Compute(buffer.Original, wav, spectroColumns, spectroRows, view, ct);
            return new ViewRendering(same, same, new float[buckets], spectro);
        }

        if (!layout.SinglePass)
        {
            return new ViewRendering(
                Original(buffer, wav, view, buckets, originals, ct),
                Waveform.Extract(buffer.Current, wav, buckets, view, ct),
                DiffMap.Compute(buffer, buckets, layout.DiffFrom, layout.DiffLength),
                Spectrogram.Compute(buffer.Current, wav, spectroColumns, spectroRows, view, ct));
        }

        WaveformData? cached = null;
        if (originals is not null && originals.TryGet(view, buckets, out var hit)) cached = hit;
        var rendering = SinglePass(buffer, wav, layout, cached, ct);
        if (cached is null) originals?.Add(view, buckets, rendering.Original);
        return rendering;
    }

    private static WaveformData Original(FileBuffer buffer, WavFormat wav, ViewWindow view, int buckets, EnvelopeCache? originals, CancellationToken ct)
    {
        if (originals is not null && originals.TryGet(view, buckets, out var hit)) return hit;
        var data = Waveform.Extract(buffer.Original, wav, buckets, view, ct);
        originals?.Add(view, buckets, data);
        return data;
    }

    /// <summary>
    /// Ce que lit chaque rendu, en octets du fichier, avec les mêmes bornes que
    /// les calculs séparés.
    /// </summary>
    private sealed class Layout
    {
        public int Buckets, Columns, Rows, FrameSize;
        public long DataOffset, FromFrame, Frames;          // enveloppe : frames [FromFrame, FromFrame + Frames)
        public long[] F0 = [], F1 = [];                    // colonnes de l'enveloppe, en frames depuis FromFrame
        public long DiffFrom, DiffLength;                  // ce que l'API demande à DiffMap
        public long DiffStart, DiffEnd;                    // la même plage, bornée comme DiffMap la borne
        public long[] O0 = [], O1 = [];                    // cases de la diff, en octets
        public SpectrogramPlan? Plan;
        public long ReadStart, ReadEnd;                    // tout ce que la vue lit
        public bool SinglePass;

        public static Layout Of(long length, WavFormat wav, ViewWindow view, int buckets, int columns, int rows)
        {
            var l = new Layout { Buckets = buckets, Columns = columns, Rows = rows, FrameSize = PcmCodec.FrameSize(wav), DataOffset = wav.DataOffset };
            long lo = long.MaxValue, hi = long.MinValue;
            void Cover(long start, long end)
            {
                if (end <= start) return;
                lo = Math.Min(lo, start);
                hi = Math.Max(hi, end);
            }

            // enveloppe, comme Waveform.Extract
            long available = Math.Max(0, Math.Min(wav.DataLength, length - wav.DataOffset));
            long total = l.FrameSize > 0 ? available / l.FrameSize : 0;
            bool contiguous = false;
            if (total > 0)
            {
                l.FromFrame = (long)Math.Clamp(view.Start * total, 0, total - 1);
                long to = (long)Math.Clamp(Math.Ceiling(view.End * total), l.FromFrame + 1, total);
                l.Frames = to - l.FromFrame;
                Cover(wav.DataOffset + l.FromFrame * l.FrameSize, wav.DataOffset + to * l.FrameSize);

                l.F0 = new long[buckets];
                l.F1 = new long[buckets];
                double framesPerBucket = (double)l.Frames / buckets;
                contiguous = true;
                for (int b = 0; b < buckets; b++)
                {
                    long f0 = (long)(b * framesPerBucket);
                    long f1 = b == buckets - 1 ? l.Frames : (long)((b + 1) * framesPerBucket);
                    if (f1 <= f0) f1 = Math.Min(f0 + 1, l.Frames);
                    l.F0[b] = f0;
                    l.F1[b] = f1;
                    // une lecture d'un seul passage veut des colonnes qui se suivent sans se chevaucher
                    if (f1 <= f0 || f0 != (b == 0 ? 0 : l.F1[b - 1])) contiguous = false;
                }
                if (l.F1[^1] != l.Frames) contiguous = false;
            }

            // diff, comme l'API la demande et comme DiffMap.Compute la borne
            l.DiffFrom = wav.DataOffset + (long)(view.Start * wav.DataLength);
            l.DiffLength = Math.Max(1, (long)(view.Span * wav.DataLength));
            l.DiffStart = Math.Clamp(l.DiffFrom, 0, length);
            long span = Math.Clamp(l.DiffLength, 0, length - l.DiffStart);
            l.DiffEnd = l.DiffStart + span;
            bool direct = (double)span / buckets < DirectDiffBucketBytes;
            if (span > 0)
            {
                Cover(l.DiffStart, l.DiffEnd);
                l.O0 = new long[buckets];
                l.O1 = new long[buckets];
                double perBucket = (double)span / buckets;
                for (int k = 0; k < buckets; k++)
                {
                    long o0 = l.DiffStart + (long)(k * perBucket);
                    long o1 = k == buckets - 1 ? l.DiffEnd : l.DiffStart + (long)((k + 1) * perBucket);
                    if (o1 <= o0) o1 = Math.Min(o0 + 1, l.DiffEnd);
                    l.O0[k] = o0;
                    l.O1[k] = o1;
                }
            }

            // spectrogramme, comme Spectrogram.Compute : une fenêtre d'analyse par colonne
            l.Plan = SpectrogramPlan.For(wav, length, columns, rows, view);
            if (l.Plan is { } plan)
                Cover(wav.DataOffset + plan.Start(0) * l.FrameSize, wav.DataOffset + (plan.Start(columns - 1) + Spectrogram.FftSize) * l.FrameSize);

            l.ReadStart = lo == long.MaxValue ? 0 : lo;
            l.ReadEnd = hi == long.MinValue ? 0 : hi;
            l.SinglePass = contiguous && direct && l.ReadStart >= wav.DataOffset && l.ReadEnd <= length;
            return l;
        }
    }

    private static ViewRendering SinglePass(FileBuffer buffer, WavFormat wav, Layout l, WaveformData? cachedOriginal, CancellationToken ct)
    {
        int buckets = l.Buckets, fs = l.FrameSize;
        bool original = cachedOriginal is null;
        var omin = new float[buckets];
        var omax = new float[buckets];
        var cmin = new float[buckets];
        var cmax = new float[buckets];
        var changed = new long[buckets];
        var cells = new byte[l.Columns * l.Rows];
        var samples = l.Plan is null ? [] : new byte[Spectrogram.FftSize * fs];

        // fenêtres de lecture calées sur les frames : chaque frame tombe entière dans une fenêtre
        long anchor = l.DataOffset + (l.ReadStart - l.DataOffset) / fs * fs;
        int cap = Math.Max(1, WindowBytes / fs) * fs;
        var a = ArrayPool<byte>.Shared.Rent(cap);
        var b = ArrayPool<byte>.Shared.Rent(cap);
        try
        {
            int bucket = 0;
            float olo = float.MaxValue, ohi = float.MinValue, clo = float.MaxValue, chi = float.MinValue;
            int firstDiff = 0, column = 0;
            long envelopeStart = l.DataOffset + l.FromFrame * fs;
            for (long p = anchor; p < l.ReadEnd; p += cap)
            {
                ct.ThrowIfCancellationRequested();
                int len = (int)Math.Min(cap, l.ReadEnd - p);
                var ra = a.AsSpan(0, len);
                var rb = b.AsSpan(0, len);
                buffer.Original.Read(p, ra);
                buffer.Current.Read(p, rb);
                long end = p + len;

                // diff : chaque case compte ce qui tombe dans la fenêtre
                for (int k = firstDiff; k < l.O0.Length && l.O0[k] < end; k++)
                {
                    long x0 = Math.Max(l.O0[k], p), x1 = Math.Min(l.O1[k], end);
                    if (x1 > x0) changed[k] += CountDifferences(ra.Slice((int)(x0 - p), (int)(x1 - x0)), rb.Slice((int)(x0 - p), (int)(x1 - x0)));
                    if (k == firstDiff && l.O1[k] <= end) firstDiff++;
                }

                // enveloppes : les frames de la fenêtre, colonne par colonne
                if (bucket < buckets)
                {
                    long f = Math.Max(0, (p - envelopeStart) / fs);
                    long stop = Math.Min(l.Frames, (end - envelopeStart) / fs);
                    if (end <= envelopeStart) stop = 0;
                    while (f < stop && bucket < buckets)
                    {
                        long until = Math.Min(l.F1[bucket], stop);
                        int count = (int)(until - f);
                        int at = (int)(envelopeStart + f * fs - p);
                        if (original) PcmFrames.MinMax(ra.Slice(at, count * fs), count, wav, ref olo, ref ohi);
                        PcmFrames.MinMax(rb.Slice(at, count * fs), count, wav, ref clo, ref chi);
                        f = until;
                        if (f < l.F1[bucket]) break;
                        Close(omin, omax, bucket, ref olo, ref ohi);
                        Close(cmin, cmax, bucket, ref clo, ref chi);
                        bucket++;
                    }
                }

                // spectrogramme : les colonnes dont la fenêtre d'analyse commence ici
                if (l.Plan is { } plan)
                {
                    for (; column < l.Columns; column++)
                    {
                        long start = l.DataOffset + plan.Start(column) * fs;
                        if (start >= end) break;
                        long stopAt = start + samples.Length;
                        if (start >= p && stopAt <= end)
                        {
                            plan.Column(rb.Slice((int)(start - p), samples.Length), cells.AsSpan(column * l.Rows, l.Rows));
                        }
                        else
                        {
                            // à cheval sur deux fenêtres : lue à part
                            ct.ThrowIfCancellationRequested();
                            buffer.Current.Read(start, samples);
                            plan.Column(samples, cells.AsSpan(column * l.Rows, l.Rows));
                        }
                    }
                }
            }

            // toutes les colonnes sont dans la plage lue ; une colonne restante voudrait dire une plage mal calculée
            if (bucket != buckets && l.Frames > 0) throw new InvalidOperationException($"Enveloppe incomplète : {bucket} colonnes sur {buckets}.");
            if (l.Plan is not null && column != l.Columns) throw new InvalidOperationException($"Spectrogramme incomplet : {column} colonnes sur {l.Columns}.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(a);
            ArrayPool<byte>.Shared.Return(b);
        }

        var diff = new float[buckets];
        for (int k = 0; k < l.O0.Length; k++)
            diff[k] = (float)changed[k] / (l.O1[k] - l.O0[k]);

        return new ViewRendering(
            cachedOriginal ?? new WaveformData(omin, omax),
            new WaveformData(cmin, cmax),
            diff,
            l.Plan is null ? SpectrogramData.Empty(l.Columns, l.Rows) : new SpectrogramData(cells, l.Columns, l.Rows));
    }

    /// <summary>Referme une colonne de l'enveloppe, comme <see cref="Waveform.Extract"/>.</summary>
    private static void Close(float[] min, float[] max, int bucket, ref float lo, ref float hi)
    {
        if (lo == float.MaxValue) { lo = 0f; hi = 0f; }
        min[bucket] = Math.Clamp(lo, -1f, 1f);
        max[bucket] = Math.Clamp(hi, -1f, 1f);
        lo = float.MaxValue;
        hi = float.MinValue;
    }

    /// <summary>Nombre de positions où deux plages de même longueur diffèrent, comme le compte <see cref="DiffMap"/>.</summary>
    private static long CountDifferences(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long count = 0;
        int i = 0;
        if (Vector128.IsHardwareAccelerated && a.Length >= Vector128<byte>.Count)
        {
            ref byte ra = ref MemoryMarshal.GetReference(a);
            ref byte rb = ref MemoryMarshal.GetReference(b);
            for (int last = a.Length - Vector128<byte>.Count; i <= last; i += Vector128<byte>.Count)
            {
                var equal = Vector128.Equals(Vector128.LoadUnsafe(ref ra, (nuint)i), Vector128.LoadUnsafe(ref rb, (nuint)i));
                count += Vector128<byte>.Count - BitOperations.PopCount(equal.ExtractMostSignificantBits());
            }
        }
        for (; i < a.Length; i++)
            if (a[i] != b[i]) count++;
        return count;
    }
}
