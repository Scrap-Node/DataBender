namespace DataBender.Core;

/// <summary>
/// Échelle logarithmique pour les fréquences. En linéaire, les trois quarts d'un
/// curseur seraient occupés par des aigus où il ne se passe presque rien ; en log,
/// chaque octave occupe la même largeur, ce qui correspond à l'oreille.
/// Sert aussi à placer les repères de bande sur le spectrogramme, pour que le
/// curseur et l'affichage restent alignés.
/// </summary>
public static class FrequencyScale
{
    public const double MinHz = 20.0;
    public const int SliderMax = 1000;

    public static double Nyquist(WavFormat wav) => Math.Max(MinHz * 2, wav.SampleRate / 2.0);

    /// <summary>Position de curseur (0..1000) → Hz.</summary>
    public static double SliderToHz(int slider, double nyquist)
    {
        double t = Math.Clamp(slider / (double)SliderMax, 0, 1);
        return MinHz * Math.Pow(nyquist / MinHz, t);
    }

    /// <summary>Hz → position de curseur (0..1000).</summary>
    public static int HzToSlider(double hz, double nyquist)
        => (int)Math.Round(Math.Clamp(Position(hz, nyquist), 0, 1) * SliderMax);

    /// <summary>Hz → position verticale [0, 1] sur l'axe du spectrogramme.</summary>
    public static double Position(double hz, double nyquist)
    {
        if (nyquist <= MinHz) return 0;
        double clamped = Math.Clamp(hz, MinHz, nyquist);
        return Math.Log(clamped / MinHz) / Math.Log(nyquist / MinHz);
    }

    /// <summary>Position verticale [0, 1] → Hz. Réciproque de <see cref="Position"/>.</summary>
    public static double FromPosition(double position, double nyquist)
        => MinHz * Math.Pow(nyquist / MinHz, Math.Clamp(position, 0, 1));

    public static string Format(double hz)
        => hz >= 1000 ? $"{hz / 1000.0:0.#} kHz" : $"{hz:0} Hz";
}
