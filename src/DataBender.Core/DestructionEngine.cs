namespace DataBender.Core;

/// <summary>
/// Construit une passe de destruction (<see cref="DestructionBatch"/>) à partir
/// d'un <see cref="FileBuffer"/> et de <see cref="DestructionOptions"/>. Ne mute
/// pas le buffer : il lit l'état courant (état pré-passe cohérent) et renvoie les
/// écritures à appliquer via le <see cref="OperationJournal"/>. Avec une seed
/// fixée, la même config produit exactement le même rendu.
/// </summary>
public static class DestructionEngine
{
    public static DestructionBatch BuildBatch(FileBuffer buffer, DestructionOptions options, HeaderInfo? header = null)
    {
        int length = buffer.Length;
        int blockSize = Math.Max(1, options.BlockSize);

        // zone ciblée, en octets
        int start = (int)Math.Clamp(options.RegionStart * length, 0, length);
        int end = (int)Math.Clamp(options.RegionEnd * length, 0, length);
        if (options.ProtectHeader && header is not null)
            start = Math.Max(start, header.PayloadStart);
        if (end < start) (start, end) = (end, start);

        var rng = options.Seed is int s ? new Random(s) : new Random();
        int maxShift = Math.Max(1, options.MaxShiftBlocks);
        List<ByteEdit> edits = new();

        for (int off = start; off < end; off += blockSize)
        {
            int len = Math.Min(blockSize, end - off);
            if (len <= 0) break;
            if (rng.NextDouble() >= options.Density) continue;

            var oldBytes = buffer.Read(off, len);
            var newBytes = Apply(buffer, options, rng, off, len, start, maxShift);
            edits.Add(new ByteEdit(off, oldBytes, newBytes));
        }

        if (header?.Wav is WavFormat wav && options.RestrictsFrequency(FrequencyScale.Nyquist(wav)))
            edits = ConfineToBand(buffer, wav, edits, options);

        return new DestructionBatch(DescribeLabel(options), edits);
    }

    // Traité par tranches : les tableaux de float du filtre coûtent 8 octets par
    // échantillon, donc filtrer une zone de 200 Mo d'un coup ferait exploser la RAM.
    private const int ChunkFrames = 1 << 19;

    /// <summary>
    /// Ne garde de la destruction que ce qui tombe dans la bande choisie.
    /// On calcule le signal détruit, on en soustrait l'état de départ pour isoler
    /// la dégradation, on filtre cette différence, puis on la réinjecte. Les
    /// opérateurs d'octets gardent donc leur grain, mais seulement dans la bande.
    /// </summary>
    private static List<ByteEdit> ConfineToBand(FileBuffer buffer, WavFormat wav, List<ByteEdit> edits, DestructionOptions o)
    {
        if (edits.Count == 0) return edits;

        int frameSize = PcmCodec.FrameSize(wav);
        int bytesPerSample = PcmCodec.BytesPerSample(wav);
        int channels = Math.Max(1, wav.Channels);
        int dataStart = wav.DataOffset;
        int dataEnd = Math.Min(dataStart + wav.DataLength, buffer.Length);

        int spanStart = int.MaxValue, spanEnd = 0;
        foreach (var e in edits)
        {
            if (e.Offset < spanStart) spanStart = e.Offset;
            if (e.Offset + e.Length > spanEnd) spanEnd = e.Offset + e.Length;
        }
        spanStart = Math.Max(dataStart, spanStart);
        spanEnd = Math.Min(dataEnd, spanEnd);
        if (spanEnd <= spanStart) return edits;

        // aligner sur des frames complètes, sinon on décale les canaux
        spanStart = dataStart + (spanStart - dataStart) / frameSize * frameSize;
        spanEnd = dataStart + (spanEnd - dataStart + frameSize - 1) / frameSize * frameSize;
        spanEnd = Math.Min(spanEnd, dataEnd);
        int spanLen = spanEnd - spanStart;
        int frames = spanLen / frameSize;
        if (frames <= 0) return edits;

        var baseBytes = buffer.Read(spanStart, spanLen);       // état avant la passe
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
        double lowHz = Math.Clamp(o.LowHz, 0, nyquist);
        double highHz = Math.Clamp(double.IsInfinity(o.HighHz) ? nyquist : o.HighHz, lowHz, nyquist);
        int margin = BandFilter.FftSize;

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

                BandFilter.ConfineToBand(delta, wav.SampleRate, lowHz, highHz);

                // n'écrire que l'intérieur : les bords servent d'amorce au filtre
                int writeEnd = Math.Min(frames, chunk + ChunkFrames);
                for (int f = chunk; f < writeEnd; f++)
                {
                    int off = f * frameSize + ch * bytesPerSample;
                    float b = PcmCodec.Read(baseBytes.AsSpan(off, bytesPerSample), wav);
                    PcmCodec.Write(outBytes.AsSpan(off, bytesPerSample), wav, b + delta[f - lo]);
                }
            }
        }

        return ToRuns(spanStart, baseBytes, outBytes);
    }

    /// <summary>
    /// Découpe le résultat en plages réellement modifiées. Sans ça, l'historique
    /// stockerait toute la zone même là où le filtre n'a rien laissé passer, et le
    /// compteur d'octets modifiés serait faux.
    /// </summary>
    private static List<ByteEdit> ToRuns(int spanStart, byte[] baseBytes, byte[] outBytes)
    {
        const int MergeGap = 64; // recoller les plages séparées par quelques octets identiques
        var runs = new List<ByteEdit>();
        int i = 0, n = baseBytes.Length;

        while (i < n)
        {
            while (i < n && baseBytes[i] == outBytes[i]) i++;
            if (i >= n) break;

            int start = i, lastDiff = i, same = 0;
            while (i < n && same <= MergeGap)
            {
                if (baseBytes[i] == outBytes[i]) same++;
                else { same = 0; lastDiff = i; }
                i++;
            }

            int len = lastDiff - start + 1;
            var oldSlice = new byte[len];
            var newSlice = new byte[len];
            Array.Copy(baseBytes, start, oldSlice, 0, len);
            Array.Copy(outBytes, start, newSlice, 0, len);
            runs.Add(new ByteEdit(spanStart + start, oldSlice, newSlice));
        }

        return runs;
    }

    private static byte[] Apply(FileBuffer buffer, DestructionOptions o, Random rng, int off, int len, int rangeStart, int maxShift)
    {
        var dst = new byte[len];
        switch (o.Operator)
        {
            case DestructionOperator.Zero:
                // dst déjà à zéro
                break;

            case DestructionOperator.Fixed:
                Array.Fill(dst, o.FixedValue);
                break;

            case DestructionOperator.Xor:
            {
                buffer.ReadInto(off, dst);
                byte mask = o.XorMask;
                for (int i = 0; i < len; i++) dst[i] ^= mask;
                break;
            }

            case DestructionOperator.BitShift:
            {
                buffer.ReadInto(off, dst);
                int k = Math.Clamp(o.BitRotate, 1, 7);
                for (int i = 0; i < len; i++)
                {
                    byte b = dst[i];
                    dst[i] = (byte)((b << k) | (b >> (8 - k)));
                }
                break;
            }

            case DestructionOperator.Reverse:
            {
                var src = buffer.Read(off, len);
                for (int i = 0; i < len; i++) dst[i] = src[len - 1 - i];
                break;
            }

            case DestructionOperator.ShiftBlock:
            {
                int shift = rng.Next(1, maxShift + 1) * len;
                int srcOff = Math.Max(rangeStart, off - shift);
                buffer.ReadInto(srcOff, dst); // recopie des octets antérieurs (écho/traînée)
                break;
            }

            case DestructionOperator.DuplicateBlock:
            {
                var src = buffer.Read(off, len);
                int motif = Math.Min(4, len);
                for (int i = 0; i < len; i++) dst[i] = src[i % motif];
                break;
            }
        }
        return dst;
    }

    private static string DescribeLabel(DestructionOptions o)
    {
        string seed = o.Seed is int s ? s.ToString() : "aléatoire";
        return $"{o.Operator} · densité {o.Density:P0} · bloc {o.BlockSize}o · seed {seed}";
    }
}
