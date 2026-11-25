using DataGlitchCore.Core;

namespace DataBender.Core.Tests.Reference;

// ORACLE — ne pas modifier.
//
// ConfineToBand de DataBender avant les lectures par ByteView (main,
// 0e97f53), recopié tel quel (spec dataglitchcore-buffer, §13.1 et §10.4),
// avec le ToRuns du cœur de la même époque. Seules ses entrées changent de
// type : l'état courant en octets et les écritures brutes de la passe, au
// lieu du FileBuffer et des ByteEdit, qui disparaissent au lot 2.
//
// Il filtre avec la copie du filtre d'avant (ReferenceBandFilter), et non
// avec BandFilter : l'oracle ne dépend pas du code qu'il vérifie.

/// <summary>Une écriture : son offset, les octets d'avant, ceux d'après.</summary>
// Depuis DataGlitchCore 0.4.0, WavFormat porte des offsets long : seules des
// conversions en int, sans effet sur des fichiers de moins de 2 Gio, ont été
// ajoutées pour que la copie compile.

internal readonly record struct ReferenceEdit(int Offset, byte[] OldBytes, byte[] NewBytes)
{
    public int Length => NewBytes.Length;
}

internal static class ReferenceAudioDestruction
{
    // Traité par tranches : les tableaux de float du filtre coûtent 8 octets par
    // échantillon, donc filtrer une zone de 200 Mo d'un coup ferait exploser la RAM.
    private const int ChunkFrames = 1 << 19;

    /// <summary>
    /// Ne garde de la destruction que ce qui tombe dans la bande choisie.
    /// On calcule le signal détruit, on en soustrait l'état de départ pour isoler
    /// la dégradation, on filtre cette différence, puis on la réinjecte. Les
    /// opérateurs d'octets gardent donc leur grain, mais seulement dans la bande.
    /// </summary>
    public static IReadOnlyList<ReferenceEdit> ConfineToBand(byte[] current, WavFormat wav, IReadOnlyList<ReferenceEdit> edits, BandSelection band)
    {
        if (edits.Count == 0) return edits;

        int frameSize = PcmCodec.FrameSize(wav);
        int bytesPerSample = PcmCodec.BytesPerSample(wav);
        int channels = Math.Max(1, wav.Channels);
        int dataStart = (int)wav.DataOffset;
        int dataEnd = (int)Math.Min(dataStart + wav.DataLength, current.Length);

        int spanStart = int.MaxValue, spanEnd = 0;
        foreach (var e in edits)
        {
            if (e.Offset < spanStart) spanStart = e.Offset;
            if (e.Offset + e.Length > spanEnd) spanEnd = e.Offset + e.Length;
        }
        spanStart = Math.Max(dataStart, spanStart);
        spanEnd = Math.Min(dataEnd, spanEnd);
        if (spanEnd <= spanStart) return edits;

        // Le filtre n'est pas causal : la dégradation filtrée déborde du bloc
        // détruit d'une fenêtre FFT de chaque côté. Sans cette marge, sa queue
        // était coupée net aux bords de l'étendue — un clic large bande, plus
        // d'un tiers de l'énergie hors de la bande visée sur un bloc isolé.
        long reach = (long)BandFilter.FftSize * frameSize;
        spanStart = (int)Math.Max(dataStart, spanStart - reach);
        spanEnd = (int)Math.Min(dataEnd, spanEnd + reach);

        // aligner sur des frames complètes, sinon on décale les canaux
        spanStart = dataStart + (spanStart - dataStart) / frameSize * frameSize;
        spanEnd = dataStart + (spanEnd - dataStart + frameSize - 1) / frameSize * frameSize;
        spanEnd = Math.Min(spanEnd, dataEnd);
        int spanLen = spanEnd - spanStart;
        int frames = spanLen / frameSize;
        if (frames <= 0) return edits;

        // État avant la passe. FileBuffer.Read est interne au cœur partagé —
        // Current, lui, est public : c'est la même chose ici, la fenêtre est
        // déjà bornée à [spanStart, spanEnd) donc ni copie ni offset en trop.
        var baseBytes = current.AsSpan(spanStart, spanLen).ToArray();
        var destBytes = (byte[])baseBytes.Clone();             // destruction brute d'octets
        foreach (var e in edits)
        {
            int rel = e.Offset - spanStart;
            int from = Math.Max(0, -rel);
            int len = Math.Min(e.Length - from, spanLen - Math.Max(0, rel));
            if (len > 0) Array.Copy(e.NewBytes, from, destBytes, Math.Max(0, rel), len);
        }
        var outBytes = (byte[])baseBytes.Clone();              // résultat filtré

        double nyquist = FrequencyScale.Nyquist(wav);
        double lowHz = Math.Clamp(band.LowHz, 0, nyquist);
        double highHz = Math.Clamp(double.IsInfinity(band.HighHz) ? nyquist : band.HighHz, lowHz, nyquist);
        int margin = BandFilter.FftSize;
        float halfStep = PcmCodec.HalfStep(wav);

        for (int ch = 0; ch < channels; ch++)
        {
            for (int chunk = 0; chunk < frames; chunk += ChunkFrames)
            {
                int lo = Math.Max(0, chunk - margin);
                int hi = Math.Min(frames, chunk + ChunkFrames + margin);
                var delta = new float[hi - lo];

                for (int f = lo; f < hi; f++)
                {
                    int off = f * frameSize + ch * bytesPerSample;
                    float b = PcmCodec.Read(baseBytes.AsSpan(off, bytesPerSample), wav);
                    float d = PcmCodec.Read(destBytes.AsSpan(off, bytesPerSample), wav);
                    delta[f - lo] = d - b;
                }

                ReferenceBandFilter.ConfineToBand(delta, wav.SampleRate, lowHz, highHz);

                // n'écrire que l'intérieur : les bords servent d'amorce au filtre
                int writeEnd = Math.Min(frames, chunk + ChunkFrames);
                for (int f = chunk; f < writeEnd; f++)
                {
                    // Sous le demi-pas, l'entier ne bougerait pas : on garde l'octet
                    // d'origine. Loin des blocs détruits, le delta filtré vaut
                    // exactement 0 — le réécrire quand même faisait passer chaque
                    // échantillon par l'arrondi du float, et la diff s'allumait
                    // sur toute l'étendue de la passe.
                    float d = delta[f - lo];
                    if (d == 0f || MathF.Abs(d) < halfStep) continue;
                    int off = f * frameSize + ch * bytesPerSample;
                    float b = PcmCodec.Read(baseBytes.AsSpan(off, bytesPerSample), wav);
                    PcmCodec.Write(outBytes.AsSpan(off, bytesPerSample), wav, b + d);
                }
            }
        }

        // Découpage en plages réellement modifiées : repris du moteur partagé
        // (DestructionEngine.ToRuns, rendu public exprès pour ce genre de
        // post-traitement) plutôt que dupliqué — sans lui, l'historique
        // stockerait toute la zone même là où le filtre n'a rien laissé passer.
        return ToRuns(spanStart, baseBytes, outBytes);
    }

    public static List<ReferenceEdit> ToRuns(int baseOffset, ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, int mergeGap = 64)
    {
        var runs = new List<ReferenceEdit>();
        int i = 0, n = before.Length;

        while (i < n)
        {
            while (i < n && before[i] == after[i]) i++;
            if (i >= n) break;

            int start = i, lastDiff = i, same = 0;
            while (i < n && same <= mergeGap)
            {
                if (before[i] == after[i]) same++;
                else { same = 0; lastDiff = i; }
                i++;
            }

            int len = lastDiff - start + 1;
            var oldSlice = before.Slice(start, len).ToArray();
            var newSlice = after.Slice(start, len).ToArray();
            runs.Add(new ReferenceEdit(baseOffset + start, oldSlice, newSlice));
        }

        return runs;
    }
}
