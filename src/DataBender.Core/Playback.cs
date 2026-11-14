namespace DataBender.Core;

/// <summary>
/// Conversions entre offsets d'octets et temps de lecture. Sert à replacer la tête
/// de lecture juste avant la destruction, pour entendre la transition propre → glitch.
/// </summary>
public static class Playback
{
    /// <summary>Position, en secondes, de l'octet <paramref name="offset"/> dans le signal.</summary>
    public static double OffsetToSeconds(WavFormat wav, long offset)
    {
        int bytesPerSecond = wav.SampleRate * Math.Max(1, wav.Channels) * Math.Max(1, wav.BitsPerSample / 8);
        if (bytesPerSecond <= 0) return 0;
        return Math.Max(0, (double)(offset - wav.DataOffset) / bytesPerSecond);
    }

    /// <summary>
    /// Où placer la tête de lecture pour démarrer <paramref name="preRollSeconds"/> avant
    /// le premier octet détruit. Ne descend jamais sous 0 : si la destruction commence
    /// plus tôt que le pré-roll demandé, on démarre au début du fichier.
    /// </summary>
    public static double PreRollPosition(WavFormat wav, long firstDestroyedOffset, double preRollSeconds)
    {
        double start = OffsetToSeconds(wav, firstDestroyedOffset);
        return Math.Max(0, start - Math.Max(0, preRollSeconds));
    }

    /// <summary>La même position, exprimée en fraction [0, 1] de la durée totale.</summary>
    public static double PreRollFraction(WavFormat wav, long firstDestroyedOffset, double preRollSeconds, double totalSeconds)
    {
        if (totalSeconds <= 0) return 0;
        double pos = PreRollPosition(wav, firstDestroyedOffset, preRollSeconds);
        return Math.Clamp(pos / totalSeconds, 0, 1);
    }

    /// <summary>Durée minimale d'une boucle : en dessous, elle serait inaudible.</summary>
    public const double MinLoopSeconds = 0.25;

    /// <summary>
    /// Fenêtre de boucle sur la zone détruite : du pré-roll jusqu'à la fin de la
    /// destruction, en fractions [0, 1]. La fin est repoussée si la zone est trop
    /// courte pour être entendue, et bornée à la fin du fichier.
    /// </summary>
    public static (double Start, double End) LoopFraction(
        WavFormat wav, long firstDestroyedOffset, long lastDestroyedOffset, double preRollSeconds, double totalSeconds)
    {
        if (totalSeconds <= 0) return (0, 1);

        double start = PreRollPosition(wav, firstDestroyedOffset, preRollSeconds);
        double end = OffsetToSeconds(wav, lastDestroyedOffset);

        if (end < start + MinLoopSeconds) end = start + MinLoopSeconds;
        if (end > totalSeconds)
        {
            end = totalSeconds;
            start = Math.Max(0, Math.Min(start, end - MinLoopSeconds));
        }

        return (Math.Clamp(start / totalSeconds, 0, 1), Math.Clamp(end / totalSeconds, 0, 1));
    }
}
