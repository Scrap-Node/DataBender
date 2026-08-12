namespace DataBender.Core;

/// <summary>
/// Ciblage fréquentiel d'une passe de destruction : la bande [<see cref="LowHz"/>,
/// <see cref="HighHz"/>] hors de laquelle la dégradation ne doit pas se voir.
///
/// Vivait autrefois comme trois membres de plus sur <c>DestructionOptions</c> ;
/// le cœur partagé (DataGlitchCore.Core.DestructionOptions) documente
/// explicitement que ce genre de ciblage — propre au domaine audio — se porte
/// en dehors du type générique, ici, dans le projet qui connaît le WAV.
/// </summary>
public sealed class BandSelection
{
    /// <summary>Bas de la bande touchée, en Hz.</summary>
    public double LowHz { get; set; } = FrequencyScale.MinHz;

    /// <summary>Haut de la bande touchée, en Hz.</summary>
    public double HighHz { get; set; } = double.PositiveInfinity;

    /// <summary>
    /// Vrai si la bande exclut une partie du spectre. Sur toute la bande, on laisse
    /// la destruction d'octets telle quelle : la repasser par une STFT ne changerait
    /// rien au son mais coûterait un aller-retour FFT sur tout le fichier.
    /// </summary>
    public bool RestrictsFrequency(double nyquist)
        => LowHz > FrequencyScale.MinHz + 0.5 || HighHz < nyquist - 0.5;

    public BandSelection Clone() => (BandSelection)MemberwiseClone();
}
