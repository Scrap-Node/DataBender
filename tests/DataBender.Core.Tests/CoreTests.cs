using System.Buffers.Binary;
using System.Text;
using DataBender.Core;
using DataGlitchCore.Core;
using Xunit;

namespace DataBender.Core.Tests;

public class CoreTests
{
    // ---- helpers ----

    /// <summary>Construit un WAV PCM 16 bits mono minimal avec N échantillons donnés.</summary>
    private static byte[] BuildWav(short[] samples, int sampleRate = 8000)
    {
        int dataLen = samples.Length * 2;
        var ms = new MemoryStream();
        void Ascii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        void I32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); ms.Write(b); }
        void I16(short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, v); ms.Write(b); }

        Ascii("RIFF"); I32(36 + dataLen); Ascii("WAVE");
        Ascii("fmt "); I32(16); I16(1); I16(1); I32(sampleRate); I32(sampleRate * 2); I16(2); I16(16);
        Ascii("data"); I32(dataLen);
        foreach (var s in samples) I16(s);
        return ms.ToArray();
    }

    /// <summary>Même WAV, mais avec un chunk "LIST INFO" (un "INAM" dedans) inséré
    /// entre "fmt " et "data" — le cas fréquent des WAV exportés par les DAW.</summary>
    private static byte[] BuildWavWithListInfo(short[] samples, int sampleRate = 8000)
    {
        int dataLen = samples.Length * 2;
        var ms = new MemoryStream();
        void Ascii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        void I32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); ms.Write(b); }
        void I16(short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16LittleEndian(b, v); ms.Write(b); }

        byte[] title = Encoding.ASCII.GetBytes("test\0"); // taille impaire → 1 octet de bourrage
        int inamSize = 8 + title.Length + (title.Length % 2);
        int listSize = 4 + inamSize; // FourCC de sous-type "INFO" + le chunk INAM

        Ascii("RIFF"); I32(4 + 24 + (8 + listSize) + 8 + dataLen); Ascii("WAVE");
        Ascii("fmt "); I32(16); I16(1); I16(1); I32(sampleRate); I32(sampleRate * 2); I16(2); I16(16);
        Ascii("LIST"); I32(listSize);
        Ascii("INFO");
        Ascii("INAM"); I32(title.Length); ms.Write(title); if (title.Length % 2 != 0) ms.WriteByte(0);
        Ascii("data"); I32(dataLen);
        foreach (var s in samples) I16(s);
        return ms.ToArray();
    }

    // ---- Playback / pré-roll ----

    // 8 kHz mono 16 bits => 16000 octets par seconde, data à l'offset 44
    private static WavFormat Fmt8k() => new(8000, 1, 16, 1, DataOffset: 44, DataLength: 160000);

    [Fact]
    public void PreRoll_Starts_The_Given_Delay_Before_Destruction()
    {
        var wav = Fmt8k();
        int offset = 44 + 16000 * 5;                       // destruction à 5 s
        var pos = Playback.PreRollPosition(wav, offset, 2.0);
        Assert.Equal(3.0, pos, precision: 3);
    }

    [Fact]
    public void PreRoll_Never_Goes_Before_The_Start()
    {
        var wav = Fmt8k();
        int offset = 44 + 16000 / 2;                       // destruction à 0,5 s
        // pré-roll de 3 s : on ne peut pas remonter avant le début du fichier
        Assert.Equal(0.0, Playback.PreRollPosition(wav, offset, 3.0));
        // et même en ciblant tout premier octet du payload
        Assert.Equal(0.0, Playback.PreRollPosition(wav, wav.DataOffset, 1.0));
    }

    [Fact]
    public void PreRoll_Handles_Offset_Inside_The_Header()
    {
        // header non protégé : l'offset détruit peut précéder le début des échantillons
        var wav = Fmt8k();
        Assert.Equal(0.0, Playback.PreRollPosition(wav, 10, 0.0));
    }

    [Fact]
    public void PreRollFraction_Stays_Within_Bounds()
    {
        var wav = Fmt8k();
        int offset = 44 + 16000 * 5;
        Assert.Equal(0.3, Playback.PreRollFraction(wav, offset, 2.0, totalSeconds: 10.0), precision: 3);
        Assert.Equal(0.0, Playback.PreRollFraction(wav, offset, 2.0, totalSeconds: 0));   // durée inconnue
        Assert.InRange(Playback.PreRollFraction(wav, offset, 0.0, totalSeconds: 1.0), 0, 1); // jamais > 1
    }

    [Fact]
    public void Batch_FirstOffset_Is_The_Earliest_Edit()
    {
        var buffer = FileBuffer.FromBytes("x", new byte[1000]);
        using var builder = buffer.BeginPass();
        foreach (int at in new[] { 120, 500, 900 }) builder.WriteDiff(at, [0], [1], mergeGap: 0);
        using var batch = builder.Build("t");
        Assert.Equal(120, batch.FirstOffset);
        Assert.Equal(901, batch.LastOffset);
    }

    // ---- Waveform / Spectrogram sur fenêtre zoomée (ViewWindow, partagé) ----

    [Fact]
    public void Waveform_Zoomed_Resolves_Detail_The_Full_View_Misses()
    {
        // clic isolé très court : noyé dans le fichier entier, net une fois zoomé
        var samples = new short[44100];
        for (int i = 0; i < samples.Length; i++) samples[i] = 0;
        for (int i = 22050; i < 22050 + 40; i++) samples[i] = 30000;
        var wav = BuildWav(samples, 44100);
        var fmt = MediaProbe.Probe(wav.View()).Wav!;

        var full = Waveform.Extract(wav.View(), fmt, 64, ViewWindow.Full);
        var zoom = Waveform.Extract(wav.View(), fmt, 64, new ViewWindow(0.49, 0.51));

        int fullHot = full.Max.Count(v => v > 0.5f);
        int zoomHot = zoom.Max.Count(v => v > 0.5f);
        Assert.True(zoomHot > fullHot, $"le zoom devrait détailler le transitoire : {fullHot} -> {zoomHot}");
    }

    [Fact]
    public void Waveform_Zoomed_Window_Sees_Only_Its_Window()
    {
        // signal fort seulement sur la première moitié
        var samples = new short[8000];
        for (int i = 0; i < 4000; i++) samples[i] = 25000;
        var wav = BuildWav(samples, 8000);
        var fmt = MediaProbe.Probe(wav.View()).Wav!;

        var firstHalf = Waveform.Extract(wav.View(), fmt, 32, new ViewWindow(0.0, 0.5));
        var secondHalf = Waveform.Extract(wav.View(), fmt, 32, new ViewWindow(0.5, 1.0));

        Assert.All(firstHalf.Max, v => Assert.True(v > 0.5f));
        Assert.All(secondHalf.Max, v => Assert.True(Math.Abs(v) < 0.01f));
    }

    [Fact]
    public void Spectrogram_Zoomed_Window_Follows_The_Signal()
    {
        // 5 kHz sur la première moitié, silence ensuite
        const int rate = 44100, n = 32768;
        var s = new short[n];
        for (int i = 0; i < n / 2; i++) s[i] = (short)(Math.Sin(2 * Math.PI * 5000 * i / rate) * 20000);
        var wav = BuildWav(s, rate);
        var fmt = MediaProbe.Probe(wav.View()).Wav!;

        double Energy(SpectrogramData sp)
        {
            int r = (int)(FrequencyScale.Position(5000, FrequencyScale.Nyquist(fmt)) * sp.Rows);
            int peak = 0;
            for (int c = 0; c < sp.Columns; c++)
                for (int d = -2; d <= 2; d++)
                {
                    int rr = r + d;
                    if (rr >= 0 && rr < sp.Rows) peak = Math.Max(peak, sp.Cells[c * sp.Rows + rr]);
                }
            return peak;
        }

        var onTone = Spectrogram.Compute(wav.View(), fmt, 32, 64, new ViewWindow(0.05, 0.40));
        var onSilence = Spectrogram.Compute(wav.View(), fmt, 32, 64, new ViewWindow(0.60, 0.95));
        Assert.True(Energy(onTone) > Energy(onSilence) * 2,
            $"la fenêtre zoomée doit suivre le signal : {Energy(onTone)} vs {Energy(onSilence)}");
    }

    // ---- Boucle ----

    [Fact]
    public void Loop_Spans_From_PreRoll_To_End_Of_Destruction()
    {
        var wav = Fmt8k();                                  // 16000 o/s, data à 44
        var (start, end) = Playback.LoopFraction(wav, 44 + 16000 * 4, 44 + 16000 * 6, preRollSeconds: 1.0, totalSeconds: 10.0);
        Assert.Equal(0.3, start, precision: 3);             // 4 s - 1 s = 3 s
        Assert.Equal(0.6, end, precision: 3);               // fin de destruction à 6 s
    }

    [Fact]
    public void Loop_Is_Widened_When_Destruction_Is_Tiny()
    {
        var wav = Fmt8k();
        int at = 44 + 16000 * 5;
        // destruction de quelques octets seulement : sans élargissement la boucle serait inaudible
        var (start, end) = Playback.LoopFraction(wav, at, at + 8, preRollSeconds: 0, totalSeconds: 10.0);
        Assert.True((end - start) * 10.0 >= Playback.MinLoopSeconds);
    }

    [Fact]
    public void Loop_Stays_Inside_The_File()
    {
        var wav = Fmt8k();
        // destruction jusqu'à la toute fin : la boucle ne doit pas déborder
        var (start, end) = Playback.LoopFraction(wav, 44 + 16000 * 9, 44 + 16000 * 20, preRollSeconds: 0.5, totalSeconds: 10.0);
        Assert.InRange(start, 0, 1);
        Assert.Equal(1.0, end, precision: 6);
        Assert.True(start < end);
    }

    // ---- FFT / bande de fréquences ----

    [Fact]
    public void Fft_RoundTrips_A_Signal()
    {
        int n = 256;
        var re = new float[n];
        var im = new float[n];
        var src = new float[n];
        for (int i = 0; i < n; i++) src[i] = re[i] = MathF.Sin(i * 0.37f) * 0.5f;

        Fft.Transform(re, im, inverse: false);
        Fft.Transform(re, im, inverse: true);

        for (int i = 0; i < n; i++) Assert.Equal(src[i], re[i], precision: 4);
    }

    [Fact]
    public void Fft_Locates_A_Pure_Tone_In_The_Right_Bin()
    {
        int n = 512, bin = 40;
        var re = new float[n];
        var im = new float[n];
        for (int i = 0; i < n; i++) re[i] = MathF.Cos(2 * MathF.PI * bin * i / n);

        Fft.Transform(re, im, inverse: false);

        int peak = 0;
        float best = -1;
        for (int k = 1; k < n / 2; k++)
        {
            float m = re[k] * re[k] + im[k] * im[k];
            if (m > best) { best = m; peak = k; }
        }
        Assert.Equal(bin, peak);
    }

    [Theory]
    // bande qui contient le 300 Hz mais pas le 9000 Hz : seul l'aigu doit tomber
    [InlineData(200.0, 6000.0, false, true)]
    // bande qui contient le 9000 Hz mais pas le 300 Hz : seul le grave doit tomber
    [InlineData(6000.0, 15000.0, true, false)]
    public void BandFilter_Keeps_Only_The_Selected_Band(double lowHz, double highHz, bool dropsLow, bool dropsHigh)
    {
        const int rate = 44100, n = 8192;
        var x = new float[n];
        for (int i = 0; i < n; i++)
            x[i] = 0.5f * MathF.Sin(2 * MathF.PI * 300f * i / rate)     // grave
                 + 0.5f * MathF.Sin(2 * MathF.PI * 9000f * i / rate);   // aigu

        BandFilter.ConfineToBand(x, rate, lowHz, highHz);

        // on mesure l'énergie restante autour de chaque tonalité, loin des bords
        double low = ToneEnergy(x, rate, 300f), high = ToneEnergy(x, rate, 9000f);
        if (dropsLow) Assert.True(low < high * 0.05, $"grave pas atténué : {low:E2} vs {high:E2}");
        if (dropsHigh) Assert.True(high < low * 0.05, $"aigu pas atténué : {high:E2} vs {low:E2}");
    }

    [Fact]
    public void BandFilter_On_Full_Range_Preserves_The_Signal()
    {
        const int rate = 44100, n = 4096;
        var x = new float[n];
        var src = new float[n];
        for (int i = 0; i < n; i++) src[i] = x[i] = 0.4f * MathF.Sin(2 * MathF.PI * 1000f * i / rate);

        BandFilter.ConfineToBand(x, rate, 20, rate / 2.0);

        // hors zone d'amorce, le signal doit revenir quasiment intact
        for (int i = 1024; i < n - 1024; i++) Assert.Equal(src[i], x[i], precision: 2);
    }

    /// <summary>Corrélation du signal avec une sinusoïde : proxy simple de l'énergie à une fréquence.</summary>
    private static double ToneEnergy(float[] x, int rate, float hz)
    {
        double re = 0, im = 0;
        int from = 1024, to = x.Length - 1024;
        for (int i = from; i < to; i++)
        {
            double a = 2 * Math.PI * hz * i / rate;
            re += x[i] * Math.Cos(a);
            im += x[i] * Math.Sin(a);
        }
        int n = to - from;
        return Math.Sqrt(re * re + im * im) / n;
    }

    // ---- Échelle de fréquences ----

    [Fact]
    public void FrequencyScale_RoundTrips_Slider_And_Hz()
    {
        double nyquist = 22050;
        foreach (int p in new[] { 0, 250, 500, 750, 1000 })
            Assert.Equal(p, FrequencyScale.HzToSlider(FrequencyScale.SliderToHz(p, nyquist), nyquist));
    }

    [Fact]
    public void FrequencyScale_Spreads_Octaves_Evenly()
    {
        double nyquist = 20480; // 10 octaves au-dessus de 20 Hz
        // chaque octave doit occuper la même hauteur : c'est tout l'intérêt du log
        double a = FrequencyScale.Position(40, nyquist) - FrequencyScale.Position(20, nyquist);
        double b = FrequencyScale.Position(1280, nyquist) - FrequencyScale.Position(640, nyquist);
        Assert.Equal(a, b, precision: 6);
    }

    [Fact]
    public void FrequencyScale_Pins_The_Ends()
    {
        double nyquist = 22050;
        Assert.Equal(0.0, FrequencyScale.Position(FrequencyScale.MinHz, nyquist), precision: 6);
        Assert.Equal(1.0, FrequencyScale.Position(nyquist, nyquist), precision: 6);
        Assert.Equal(0.0, FrequencyScale.Position(5, nyquist), precision: 6);        // sous le plancher
        Assert.Equal(1.0, FrequencyScale.Position(99999, nyquist), precision: 6);    // au-delà de Nyquist
    }

    // ---- PCM ----

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(32)]
    public void PcmCodec_RoundTrips_Sample_Values(int bits)
    {
        var fmt = new WavFormat(44100, 1, bits, 1, 44, 0);
        var buf = new byte[8];
        foreach (float v in new[] { 0f, 0.5f, -0.5f, 0.99f, -0.99f })
        {
            PcmCodec.Write(buf, fmt, v);
            Assert.Equal(v, PcmCodec.Read(buf, fmt), precision: bits >= 16 ? 3 : 1);
        }
    }

    [Fact]
    public void PcmCodec_Clamps_Out_Of_Range_Values()
    {
        var fmt = new WavFormat(44100, 1, 16, 1, 44, 0);
        var buf = new byte[4];
        PcmCodec.Write(buf, fmt, 5f);
        Assert.True(PcmCodec.Read(buf, fmt) <= 1f);
        PcmCodec.Write(buf, fmt, -5f);
        Assert.True(PcmCodec.Read(buf, fmt) >= -1f);
    }

    // ---- Destruction confinée à une bande (façade AudioDestruction, sur le moteur partagé) ----

    [Fact]
    public void Band_Confined_Destruction_Leaves_Untouched_Frequencies_Alone()
    {
        // signal à deux tons ; on ne détruit que la bande haute
        var wav = BuildToneWav(new[] { 300f, 9000f });
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.Original);
        var journal = new OperationJournal(buf);

        var opts = new DestructionOptions { Seed = 3, Density = 1.0, BlockSize = 64, Operator = DestructionOperator.Xor, XorMask = 0x0F };
        var band = new BandSelection { LowHz = 6000, HighHz = 15000 };
        journal.Apply(AudioDestruction.BuildBatch(buf, opts, band, header));

        var fmt = header.Wav!;
        var before = ReadMono(buf.Original.ReadAll(), fmt);
        var after = ReadMono(buf.Current.ReadAll(), fmt);

        double lowBefore = ToneEnergy(before, fmt.SampleRate, 300f);
        double lowAfter = ToneEnergy(after, fmt.SampleRate, 300f);
        double highBefore = ToneEnergy(before, fmt.SampleRate, 9000f);
        double highAfter = ToneEnergy(after, fmt.SampleRate, 9000f);

        // le grave doit être quasiment intact...
        Assert.Equal(lowBefore, lowAfter, precision: 2);
        // ...et la bande visée réellement abîmée
        Assert.True(Math.Abs(highAfter - highBefore) > highBefore * 0.05,
            $"la bande ciblée n'a pas bougé : {highBefore:E3} -> {highAfter:E3}");
    }

    [Fact]
    public void Band_Confined_Destruction_Is_Still_Undoable()
    {
        var wav = BuildToneWav(new[] { 440f, 5000f });
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.Original);
        var journal = new OperationJournal(buf);
        var opts = new DestructionOptions { Seed = 11, Density = 0.8, BlockSize = 128, Operator = DestructionOperator.Zero };
        var band = new BandSelection { LowHz = 2000, HighHz = 8000 };

        journal.Apply(AudioDestruction.BuildBatch(buf, opts, band, header));
        Assert.NotEqual(buf.Original.ReadAll(), buf.Current.ReadAll());

        journal.Undo();
        Assert.Equal(buf.Original.ReadAll(), buf.Current.ReadAll());
    }

    [Fact]
    public void A_Band_Confined_Pass_Counts_Twice_Against_The_Disk_Budget()
    {
        // deux segments écrits, la passe brute puis la filtrée (spec du buffer, §6.2 et §6.4)
        var wav = BuildToneWav(new[] { 300f, 9000f });
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.Original);
        var opts = new DestructionOptions { Seed = 3, Density = 1.0, BlockSize = 64, Operator = DestructionOperator.Xor, XorMask = 0x0F };
        long one = DestructionEngine.EstimateSegmentBytes(buf, opts, header.ToMask(opts.ProtectHeader));
        // ce que demande une passe d'un segment : la session, la passe, et la place de réécrire une base
        long single = Assert.Throws<DiskBudgetExceededException>(
            () => new OperationJournal(buf, new JournalOptions { DiskBudgetBytes = 0 }).EnsureRoom(one)).NeededBytes;
        var journal = new OperationJournal(buf, new JournalOptions { DiskBudgetBytes = single + one / 2 });

        var band = new BandSelection { LowHz = 6000, HighHz = 15000 };
        var refused = Assert.Throws<DiskBudgetExceededException>(() => AudioDestruction.BuildBatch(buf, opts, band, header, journal));
        Assert.Contains("Rien n'a été modifié", refused.Message);
        Assert.Equal(wav, buf.Current.ReadAll());

        // sur toute la bande, un seul segment : la même passe tient
        var full = new BandSelection { LowHz = FrequencyScale.MinHz, HighHz = FrequencyScale.Nyquist(header.Wav!) };
        journal.Apply(AudioDestruction.BuildBatch(buf, opts, full, header, journal));
        Assert.True(journal.CanUndo);
    }

    [Fact]
    public void Full_Band_Skips_Filtering_And_Keeps_Raw_Bytes()
    {
        var wav = BuildToneWav(new[] { 440f });
        var buf = FileBuffer.FromBytes("t.wav", wav);
        var header = MediaProbe.Probe(buf.Original);
        double nyquist = FrequencyScale.Nyquist(header.Wav!);
        var opts = new DestructionOptions { Seed = 5, Density = 1.0, BlockSize = 32, Operator = DestructionOperator.Fixed, FixedValue = 0xAB };
        var band = new BandSelection { LowHz = FrequencyScale.MinHz, HighHz = nyquist };
        Assert.False(band.RestrictsFrequency(nyquist));

        var batch = AudioDestruction.BuildBatch(buf, opts, band, header);
        // sur toute la bande on reste en databending pur : les octets valent la valeur fixe
        Assert.All(batch.Writes(), e => Assert.All(e.New, b => Assert.Equal(0xAB, b)));
    }

    /// <summary>WAV mono 16 bits contenant la somme des fréquences données.</summary>
    private static byte[] BuildToneWav(float[] freqs, int rate = 44100, int samples = 16384)
    {
        var s = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            double v = 0;
            foreach (var f in freqs) v += Math.Sin(2 * Math.PI * f * i / rate) / freqs.Length;
            s[i] = (short)(v * 20000);
        }
        return BuildWav(s, rate);
    }

    private static float[] ReadMono(ReadOnlySpan<byte> data, WavFormat fmt)
    {
        int frameSize = PcmCodec.FrameSize(fmt);
        int frames = (int)PcmCodec.FrameCount(Math.Min(fmt.DataLength, data.Length - fmt.DataOffset), fmt);
        var outp = new float[frames];
        for (int i = 0; i < frames; i++)
            outp[i] = PcmCodec.Read(data.Slice((int)fmt.DataOffset + i * frameSize, PcmCodec.BytesPerSample(fmt)), fmt);
        return outp;
    }

    // ---- Spectrogramme ----

    [Fact]
    public void Spectrogram_Puts_Energy_At_The_Right_Height()
    {
        var wav = BuildToneWav(new[] { 5000f }, samples: 32768);
        var info = MediaProbe.Probe(wav.View());
        var spec = Spectrogram.Compute(wav.View(), info.Wav!, columns: 40, rows: 64);

        Assert.Equal(40 * 64, spec.Cells.Length);

        // la ligne la plus chaude doit correspondre à 5 kHz sur l'échelle log
        int hottest = 0;
        for (int r = 1; r < spec.Rows; r++)
            if (spec.Cells[20 * spec.Rows + r] > spec.Cells[20 * spec.Rows + hottest]) hottest = r;

        int expected = (int)(FrequencyScale.Position(5000, FrequencyScale.Nyquist(info.Wav!)) * spec.Rows);
        Assert.InRange(hottest, expected - 3, expected + 3);
    }

    [Fact]
    public void Spectrogram_Handles_Files_Too_Short_To_Analyse()
    {
        var wav = BuildWav(new short[16]);
        var info = MediaProbe.Probe(wav.View());
        var spec = Spectrogram.Compute(wav.View(), info.Wav!, columns: 10, rows: 8);
        Assert.Equal(80, spec.Cells.Length);
        Assert.All(spec.Cells, c => Assert.Equal(0, c));
    }

    // ---- Probe + Waveform ----

    [Fact]
    public void Probe_Parses_Wav_Format()
    {
        var wav = BuildWav(new short[] { 0, 100, -100, 32767, -32768 }, sampleRate: 44100);
        var info = MediaProbe.Probe(wav.View());
        Assert.Equal("WAV PCM", info.Format);
        Assert.NotNull(info.Wav);
        Assert.Equal(44100, info.Wav!.SampleRate);
        Assert.Equal(1, info.Wav.Channels);
        Assert.Equal(16, info.Wav.BitsPerSample);
        Assert.Equal(10, info.Wav.DataLength);
    }

    [Theory]
    [InlineData(new byte[] { 0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A })] // MP3/ID3v2
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 })] // JPEG
    [InlineData(new byte[] { 1, 2, 3 })]                                                     // trop court
    public void Probe_Rejects_Everything_But_Wav(byte[] data)
    {
        var info = MediaProbe.Probe(data.View());
        Assert.Null(info.Wav);
        Assert.Equal("non supporté", info.Format);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-294967296)] // 4 000 000 000 Hz, lus en Int32
    public void Probe_Rejects_A_Wav_Without_Sample_Rate(int sampleRate)
    {
        var wav = BuildWav(new short[] { 0, 100, -100 }, sampleRate: 8000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), sampleRate);
        Assert.Null(MediaProbe.Probe(wav.View()).Wav);
    }

    [Fact]
    public void Probe_Reports_Duration()
    {
        // 8000 échantillons mono 16 bits à 8 kHz = 1 seconde
        var wav = BuildWav(new short[8000], sampleRate: 8000);
        var info = MediaProbe.Probe(wav.View());
        Assert.NotNull(info.Duration);
        Assert.Equal(1.0, info.Duration!.Value.TotalSeconds, precision: 3);
    }

    [Fact]
    public void Waveform_Extract_Captures_Peaks()
    {
        var wav = BuildWav(new short[] { 0, 0, 32767, 32767, -32768, -32768 });
        var info = MediaProbe.Probe(wav.View());
        var wf = Waveform.Extract(wav.View(), info.Wav!, buckets: 3);

        Assert.Equal(3, wf.Buckets);
        Assert.True(wf.Max[1] > 0.9f);   // pic positif
        Assert.True(wf.Min[2] < -0.9f);  // pic négatif
    }

    // ---- Probe : parcours à plat (LIST sauté, troncature tolérée) ----

    [Fact]
    public void Probe_Finds_The_Format_Past_A_List_Info_Chunk()
    {
        // le cas fréquent des WAV exportés par un DAW : un "LIST INFO" entre
        // "fmt " et "data", sauté comme un chunk opaque sur toute sa taille
        // (padding compris) sans s'y tromper de "data".
        var wav = BuildWavWithListInfo(new short[] { 100, -100, 32767, -32768 }, sampleRate: 22050);
        var info = MediaProbe.Probe(wav.View());

        Assert.NotNull(info.Wav);
        Assert.Equal(22050, info.Wav!.SampleRate);
        Assert.Equal(8, info.Wav.DataLength);
    }

    [Fact]
    public void Probe_Loads_A_Wav_Truncated_At_The_Ram_Cap_Instead_Of_Rejecting_It()
    {
        // C'est exactement ce que produit FileBuffer quand il tronque au cap :
        // le fichier s'arrête net, "data" continue d'annoncer sa taille
        // complète. Probe doit borner "data" à ce qui reste au lieu de
        // rejeter le fichier entier comme "non supporté".
        var whole = BuildWav(Enumerable.Repeat((short)1000, 5000).ToArray(), sampleRate: 44100);
        var truncated = whole.AsSpan(0, whole.Length - 3000).ToArray(); // coupé en plein milieu des échantillons

        var info = MediaProbe.Probe(truncated.View());

        Assert.NotNull(info.Wav);
        Assert.Equal(44100, info.Wav!.SampleRate);
        // borné à ce qui est réellement présent, pas à ce que "data" annonçait
        Assert.Equal(truncated.Length - info.Wav.DataOffset, info.Wav.DataLength);
    }

    [Fact]
    public void Probe_Rejects_A_File_Cut_Before_The_Format_Chunk()
    {
        // troncature trop sévère pour qu'il reste quoi que ce soit d'exploitable
        // (coupé avant même la fin de "fmt ") : ni format ni données, "non
        // supporté" reste la bonne réponse même en mode tolérant.
        var whole = BuildWav(new short[] { 1, 2, 3, 4 });
        var truncated = whole.AsSpan(0, 20).ToArray(); // en plein milieu de "fmt "

        var info = MediaProbe.Probe(truncated.View());

        Assert.Null(info.Wav);
    }
}
