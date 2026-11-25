using DataGlitchCore.Core;

namespace DataBender.Core;

/// <summary>
/// Façade audio du moteur partagé (<see cref="DataGlitchCore.Core.DestructionEngine"/>) :
/// construit la passe générique agnostique au format, puis — si la sélection le
/// demande — la confine à une bande de fréquences. Remplace l'ancien
/// <c>DataBender.Core.DestructionEngine</c>, qui dupliquait tout le moteur
/// générique pour n'y ajouter que ce filtrage.
/// </summary>
public static class AudioDestruction
{
    /// <summary>
    /// La passe, prête à appliquer. Confinée à une bande, elle écrit deux
    /// segments : la passe brute, puis le résultat filtré, et la brute est
    /// supprimée (spec du buffer de DataGlitchCore, §6.4). Elle compte alors
    /// double face au budget disque du journal (§6.2).
    /// </summary>
    /// <exception cref="DiskBudgetExceededException">La passe ne tiendrait pas dans le budget
    /// disque de la session : rien n'a été écrit.</exception>
    public static DestructionBatch BuildBatch(FileBuffer buffer, DestructionOptions options, BandSelection band, WavHeader? header = null,
                                              OperationJournal? journal = null)
    {
        var mask = header?.ToMask(options.ProtectHeader) ?? DestructionMask.WholeBuffer;
        var wav = header?.Wav;
        bool confine = wav is not null && band.RestrictsFrequency(FrequencyScale.Nyquist(wav));
        if (confine) journal?.EnsureRoom(2 * DestructionEngine.EstimateSegmentBytes(buffer, options, mask));

        var raw = DestructionEngine.BuildBatch(buffer, options, mask);
        if (!confine) return raw;

        DestructionBatch? confined;
        try
        {
            confined = ConfineToBand(buffer, wav!, raw, band);
        }
        catch
        {
            raw.Dispose();
            throw;
        }
        if (confined is null) return raw;
        raw.Dispose();
        return confined;
    }

    /// <summary>
    /// Comment filtrer : la taille d'une tranche, combien de fils, et la mémoire
    /// qu'on s'autorise à prendre à la fois.
    /// </summary>
    /// <param name="ChunkFrames">Frames d'une tranche ; un multiple du pas du filtre (256), pour que la grille ne bouge pas.</param>
    /// <param name="MaxWorkers">Fils de calcul au plus.</param>
    /// <param name="BudgetBytes">Mémoire de travail au plus : les tranches en vol et les tableaux de chaque fil.</param>
    internal sealed record ConfineOptions(int ChunkFrames, int MaxWorkers, long BudgetBytes)
    {
        // Traité par tranches : les tableaux de float du filtre coûtent 8 octets par
        // échantillon, et une tranche ne tient en mémoire que sa part du signal.
        public static readonly ConfineOptions Default = new(1 << 19, Math.Clamp(Environment.ProcessorCount, 1, 4), 64L << 20);
    }

    /// <summary>Ce que le filtrage a fait : combien de tranches à la fois, combien de fils, et des fenêtres du filtre.</summary>
    internal sealed record ConfineStats(int ChunksInFlight, int Workers, long WindowsSkipped, long WindowsFiltered);

    private static DestructionBatch? ConfineToBand(FileBuffer buffer, WavFormat wav, DestructionBatch raw, BandSelection band) =>
        ConfineToBand(buffer, wav, raw, band, ConfineOptions.Default, out _);

    /// <summary>
    /// Ne garde de la destruction que ce qui tombe dans la bande choisie.
    /// On calcule le signal détruit, on en soustrait l'état de départ pour isoler
    /// la dégradation, on filtre cette différence, puis on la réinjecte. Les
    /// opérateurs d'octets gardent donc leur grain, mais seulement dans la bande.
    ///
    /// Tranche par tranche, puis canal par canal (spec §10.4) : chaque tranche
    /// lit l'avant de la passe brute (<c>base</c>) et son après (<c>dest</c>),
    /// marges comprises, filtre, puis écrit son intérieur par
    /// <see cref="PassBuilder.WriteDiff"/>. Le calcul d'un couple (canal,
    /// tranche) ne dépend que de <c>base</c> et de <c>dest</c> : l'ordre des
    /// boucles ne change rien aux octets, et la grille non plus, ancrée comme
    /// avant sur le début de l'étendue et alignée sur les frames.
    ///
    /// C'est ce qui permet de filtrer en parallèle : plusieurs tranches sont
    /// lues à la suite, leurs couples (canal, tranche) filtrés sur plusieurs
    /// fils, puis écrites dans l'ordre. Mêmes octets, quel que soit le nombre
    /// de fils. Le nombre de tranches en vol et de fils suit un budget mémoire :
    /// une tranche de WAV 16 canaux 32 bits pèse à elle seule plus de 100 Mio,
    /// et se filtre alors seule, sur un fil, comme avant.
    /// </summary>
    /// <returns>La passe confinée, ou null si la passe brute reste telle quelle.</returns>
    internal static DestructionBatch? ConfineToBand(FileBuffer buffer, WavFormat wav, DestructionBatch raw, BandSelection band,
                                                    ConfineOptions options, out ConfineStats stats)
    {
        stats = new ConfineStats(0, 0, 0, 0);
        if (raw.EditCount == 0) return null;
        if (options.ChunkFrames <= 0 || options.ChunkFrames % 256 != 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Une tranche fait un multiple de 256 frames, le pas du filtre.");

        int frameSize = PcmCodec.FrameSize(wav);
        int bytesPerSample = PcmCodec.BytesPerSample(wav);
        int channels = Math.Max(1, wav.Channels);
        long dataStart = wav.DataOffset;
        long dataEnd = Math.Min(dataStart + wav.DataLength, buffer.Length);

        long spanStart = Math.Max(dataStart, raw.FirstOffset);
        long spanEnd = Math.Min(dataEnd, raw.LastOffset);
        if (spanEnd <= spanStart) return null;

        // Le filtre n'est pas causal : la dégradation filtrée déborde du bloc
        // détruit d'une fenêtre FFT de chaque côté. Sans cette marge, sa queue
        // était coupée net aux bords de l'étendue — un clic large bande, plus
        // d'un tiers de l'énergie hors de la bande visée sur un bloc isolé.
        long reach = (long)BandFilter.FftSize * frameSize;
        spanStart = Math.Max(dataStart, spanStart - reach);
        spanEnd = Math.Min(dataEnd, spanEnd + reach);

        // aligner sur des frames complètes, sinon on décale les canaux
        spanStart = dataStart + (spanStart - dataStart) / frameSize * frameSize;
        spanEnd = dataStart + (spanEnd - dataStart + frameSize - 1) / frameSize * frameSize;
        spanEnd = Math.Min(spanEnd, dataEnd);
        long frames = (spanEnd - spanStart) / frameSize;
        if (frames <= 0) return null;

        double nyquist = FrequencyScale.Nyquist(wav);
        double lowHz = Math.Clamp(band.LowHz, 0, nyquist);
        double highHz = Math.Clamp(double.IsInfinity(band.HighHz) ? nyquist : band.HighHz, lowHz, nyquist);
        int margin = BandFilter.FftSize;
        float halfStep = PcmCodec.HalfStep(wav);
        int chunkFrames = options.ChunkFrames;
        long chunkCount = (frames + chunkFrames - 1) / chunkFrames;

        // Mémoire : une tranche en vol tient son avant, son après et son intérieur
        // filtré ; un fil, la dégradation d'un canal et les deux accumulateurs du filtre.
        int windowFrames = (int)Math.Min(chunkFrames + 2L * margin, frames);
        long chunkBytes = 2L * windowFrames * frameSize + (long)Math.Min(chunkFrames, frames) * frameSize;
        long workerBytes = 3L * windowFrames * sizeof(float);
        int inFlight = (int)Math.Clamp(options.MaxWorkers, 1, chunkCount);
        int workers = Math.Min(options.MaxWorkers, inFlight * channels);
        while (inFlight > 1 && inFlight * chunkBytes + workers * workerBytes > options.BudgetBytes)
        {
            inFlight--;
            workers = Math.Min(options.MaxWorkers, inFlight * channels);
        }
        while (workers > 1 && inFlight * chunkBytes + workers * workerBytes > options.BudgetBytes) workers--;
        workers = Math.Max(1, workers);

        var slots = new Chunk[inFlight];
        for (int i = 0; i < inFlight; i++) slots[i] = new Chunk(windowFrames * frameSize, (int)Math.Min(chunkFrames, frames) * frameSize);
        var scratches = new System.Collections.Concurrent.ConcurrentBag<Worker>();
        var all = new List<Worker>();
        for (int i = 0; i < workers; i++)
        {
            var w = new Worker(windowFrames);
            scratches.Add(w);
            all.Add(w);
        }

        var before = raw.Before;
        var after = raw.After;
        using var builder = buffer.BeginPass();
        for (long first = 0; first < chunkCount; first += inFlight)
        {
            int count = (int)Math.Min(inFlight, chunkCount - first);

            // les lectures, dans l'ordre, sur ce fil : une erreur d'entrée-sortie remonte telle quelle
            for (int j = 0; j < count; j++)
            {
                var c = slots[j];
                c.Start = (first + j) * chunkFrames;
                c.Lo = Math.Max(0, c.Start - margin);
                c.Hi = Math.Min(frames, c.Start + chunkFrames + margin);
                c.WriteEnd = Math.Min(frames, c.Start + chunkFrames);
                int windowLength = (int)((c.Hi - c.Lo) * frameSize);
                before.Read(spanStart + c.Lo * frameSize, c.Base.AsSpan(0, windowLength));
                after.Read(spanStart + c.Lo * frameSize, c.Dest.AsSpan(0, windowLength));
                c.Inner = (int)((c.Start - c.Lo) * frameSize);
                c.InnerLength = (int)((c.WriteEnd - c.Start) * frameSize);
                c.Base.AsSpan(c.Inner, c.InnerLength).CopyTo(c.Out);
            }

            // chaque couple (tranche, canal) ne touche qu'à ses octets de l'intérieur
            void Filter(int item)
            {
                var c = slots[item / channels];
                int ch = item % channels;
                if (!scratches.TryTake(out var w)) throw new InvalidOperationException("Plus de fils que de tableaux de travail.");
                try
                {
                    // de la longueur exacte de la fenêtre : le filtre en tire sa grille
                    int n = (int)(c.Hi - c.Lo);
                    var delta = w.Delta;
                    for (int f = 0; f < n; f++)
                    {
                        int off = f * frameSize + ch * bytesPerSample;
                        float b = PcmCodec.Read(c.Base.AsSpan(off, bytesPerSample), wav);
                        float x = PcmCodec.Read(c.Dest.AsSpan(off, bytesPerSample), wav);
                        delta[f] = x - b;
                    }

                    BandFilter.ConfineToBand(delta, n, wav.SampleRate, lowHz, highHz, w.Filter);

                    // n'écrire que l'intérieur : les bords servent d'amorce au filtre
                    for (long f = c.Start; f < c.WriteEnd; f++)
                    {
                        // Sous le demi-pas, l'entier ne bougerait pas : on garde l'octet
                        // d'origine. Loin des blocs détruits, le delta filtré vaut
                        // exactement 0 — le réécrire quand même faisait passer chaque
                        // échantillon par l'arrondi du float, et la diff s'allumait
                        // sur toute l'étendue de la passe.
                        float dv = delta[(int)(f - c.Lo)];
                        if (dv == 0f || MathF.Abs(dv) < halfStep) continue;
                        int off = (int)((f - c.Lo) * frameSize) + ch * bytesPerSample;
                        float b = PcmCodec.Read(c.Base.AsSpan(off, bytesPerSample), wav);
                        PcmCodec.Write(c.Out.AsSpan((int)((f - c.Start) * frameSize) + ch * bytesPerSample, bytesPerSample), wav, b + dv);
                    }
                }
                finally
                {
                    scratches.Add(w);
                }
            }

            int items = count * channels;
            if (workers == 1)
                for (int i = 0; i < items; i++) Filter(i);
            else
                Parallel.For(0, items, new ParallelOptions { MaxDegreeOfParallelism = workers }, Filter);

            // découpé en plages réellement modifiées, comme l'ancien ToRuns sur toute l'étendue
            for (int j = 0; j < count; j++)
            {
                var c = slots[j];
                builder.WriteDiff(spanStart + c.Start * frameSize, c.Base.AsSpan(c.Inner, c.InnerLength), c.Out.AsSpan(0, c.InnerLength));
            }
        }

        stats = new ConfineStats(inFlight, workers, all.Sum(w => w.Filter.Skipped), all.Sum(w => w.Filter.Filtered));
        return builder.Build(raw.Label);
    }

    /// <summary>Une tranche en vol : l'état avant la passe, la destruction brute, l'intérieur filtré.</summary>
    private sealed class Chunk(int windowBytes, int innerBytes)
    {
        public readonly byte[] Base = new byte[windowBytes];
        public readonly byte[] Dest = new byte[windowBytes];
        public readonly byte[] Out = new byte[innerBytes];
        public long Start, Lo, Hi, WriteEnd;
        public int Inner, InnerLength;
    }

    /// <summary>Les tableaux d'un fil : la dégradation d'un canal, et ceux du filtre.</summary>
    private sealed class Worker(int windowFrames)
    {
        public readonly float[] Delta = new float[windowFrames];
        public readonly BandFilter.Scratch Filter = new();
    }
}
