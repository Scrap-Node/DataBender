using DataGlitchCore.Core;

namespace DataBender.Server;

/// <summary>Bornes de la taille maximale proposée au chargement, en Mo.</summary>
public sealed record LimitsDto(int DefaultMaxMb, int MaxMbCeiling);

public sealed record FormatDto(int SampleRate, int Channels, int BitsPerSample);

/// <summary>Enveloppe d'une forme d'onde : un min et un max par colonne, dans [-1, 1].</summary>
public sealed record WaveDto(float[] Min, float[] Max);

/// <summary>Spectrogramme : colonnes × lignes, une intensité 0-255 par case, ligne 0 = grave.</summary>
public sealed record SpectroDto(byte[] Cells, int Columns, int Rows);

/// <summary>
/// État du journal, renvoyé après chaque changement des octets.
/// <see cref="Passes"/> compte les passes annulables ; <see cref="MergedPasses"/>,
/// celles qui ont fusionné au-delà de 20 (spec §7) : toujours appliquées, elles
/// ne s'annulent plus une à une, mais le retour à l'original les efface.
/// </summary>
public sealed record HistoryDto(int Passes, bool CanUndo, bool CanRedo, long TotalChanged, double ChangedPct, int Version, long MergedPasses);

/// <summary>Un fichier tout juste chargé.</summary>
public sealed record FileDto(
    string Id,
    string FileName,
    long Length,
    bool Truncated,
    int MaxMb,
    FormatDto Format,
    double DurationSeconds,
    long PayloadStart,
    double Nyquist,
    double MinViewSpan,
    WaveDto Overview,
    HistoryDto History);

/// <summary>Ce qu'il faut pour dessiner une fenêtre de temps, en fractions du signal.</summary>
public sealed record ViewDto(double Start, double End, WaveDto Original, WaveDto Current, float[] Diff, SpectroDto Spectro);

/// <summary>Une passe de destruction, telle que l'inspecteur la règle.</summary>
public sealed record PassRequest(
    DestructionOperator Operator,
    double Density,
    int BlockSize,
    int XorMask,
    int FixedValue,
    int BitRotate,
    int MaxShiftBlocks,
    int? Seed,
    bool ProtectHeader,
    double RegionStart,
    double RegionEnd,
    double BandLowHz,
    double BandHighHz,
    double PreRollSeconds);

public sealed record RangeDto(double Start, double End);

/// <summary>
/// Résultat d'une passe. <see cref="Loop"/> et <see cref="Seek"/> replacent la
/// lecture juste avant le premier octet détruit, en fractions du signal.
/// </summary>
public sealed record PassResult(
    bool Applied,
    string? Label,
    long EditCount,
    long BytesChanged,
    RangeDto? Loop,
    double Seek,
    double SeekSeconds,
    HistoryDto History);

/// <summary>Annuler, rétablir, revenir à l'original.</summary>
public sealed record StepResult(bool Changed, string? Label, HistoryDto History);

/// <summary>Ce que sait faire l'hôte : l'application native a un « Enregistrer sous ».</summary>
public sealed record HostDto(bool SaveDialog);

/// <summary>Résultat d'un « Enregistrer sous » : ni nom ni chemin si l'utilisateur a annulé.</summary>
public sealed record SavedDto(bool Saved, string? FileName, string? Path);
