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

    // Traité par tranches : les tableaux de float du filtre coûtent 8 octets par
    // échantillon, et une tranche ne tient en mémoire que sa part du signal.
    private const int ChunkFrames = 1 << 19;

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
    /// </summary>
    /// <returns>La passe confinée, ou null si la passe brute reste telle quelle.</returns>
    private static DestructionBatch? ConfineToBand(FileBuffer buffer, WavFormat wav, DestructionBatch raw, BandSelection band)
    {
        if (raw.EditCount == 0) return null;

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

        var before = raw.Before;
        var after = raw.After;
        int windowFrames = ChunkFrames + 2 * margin;
        var baseBytes = new byte[windowFrames * frameSize];   // l'état avant la passe
        var destBytes = new byte[windowFrames * frameSize];   // la destruction brute
        var outBytes = new byte[ChunkFrames * frameSize];     // l'intérieur filtré

        using var builder = buffer.BeginPass();
        for (long chunk = 0; chunk < frames; chunk += ChunkFrames)
        {
            long lo = Math.Max(0, chunk - margin);
            long hi = Math.Min(frames, chunk + ChunkFrames + margin);
            long writeEnd = Math.Min(frames, chunk + ChunkFrames);
            int windowLength = (int)((hi - lo) * frameSize);
            before.Read(spanStart + lo * frameSize, baseBytes.AsSpan(0, windowLength));
            after.Read(spanStart + lo * frameSize, destBytes.AsSpan(0, windowLength));

            int inner = (int)((chunk - lo) * frameSize);
            int innerLength = (int)((writeEnd - chunk) * frameSize);
            var outInterior = outBytes.AsSpan(0, innerLength);
            baseBytes.AsSpan(inner, innerLength).CopyTo(outInterior);

            for (int ch = 0; ch < channels; ch++)
            {
                // de la longueur exacte de la fenêtre : le filtre en tire sa grille
                var delta = new float[hi - lo];
                for (long f = lo; f < hi; f++)
                {
                    int off = (int)((f - lo) * frameSize) + ch * bytesPerSample;
                    float b = PcmCodec.Read(baseBytes.AsSpan(off, bytesPerSample), wav);
                    float x = PcmCodec.Read(destBytes.AsSpan(off, bytesPerSample), wav);
                    delta[f - lo] = x - b;
                }

                BandFilter.ConfineToBand(delta, wav.SampleRate, lowHz, highHz);

                // n'écrire que l'intérieur : les bords servent d'amorce au filtre
                for (long f = chunk; f < writeEnd; f++)
                {
                    // Sous le demi-pas, l'entier ne bougerait pas : on garde l'octet
                    // d'origine. Loin des blocs détruits, le delta filtré vaut
                    // exactement 0 — le réécrire quand même faisait passer chaque
                    // échantillon par l'arrondi du float, et la diff s'allumait
                    // sur toute l'étendue de la passe.
                    float dv = delta[(int)(f - lo)];
                    if (dv == 0f || MathF.Abs(dv) < halfStep) continue;
                    int off = (int)((f - lo) * frameSize) + ch * bytesPerSample;
                    float b = PcmCodec.Read(baseBytes.AsSpan(off, bytesPerSample), wav);
                    PcmCodec.Write(outInterior.Slice((int)((f - chunk) * frameSize) + ch * bytesPerSample, bytesPerSample), wav, b + dv);
                }
            }

            // découpé en plages réellement modifiées, comme l'ancien ToRuns sur toute l'étendue
            builder.WriteDiff(spanStart + chunk * frameSize, baseBytes.AsSpan(inner, innerLength), outInterior);
        }
        return builder.Build(raw.Label);
    }
}
