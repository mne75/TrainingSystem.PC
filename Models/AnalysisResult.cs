using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrainingSystem.PC.Models;


// Læser en liste af tekster, men accepterer også én enkelt tekst. 

public sealed class StringOrStringListConverter : JsonConverter<List<string>>
{
    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return new List<string>();
            case JsonTokenType.String:
                return new List<string> { reader.GetString() ?? "" };
            case JsonTokenType.StartArray:
                var list = new List<string>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    if (reader.TokenType == JsonTokenType.String) list.Add(reader.GetString() ?? "");
                return list;
            default:
                throw new JsonException($"Forventede tekst eller liste af tekster, fik {reader.TokenType}.");
        }
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var s in value) writer.WriteStringValue(s);
        writer.WriteEndArray();
    }
}

//Hvilken datakilde en måling eller et datagab hører til
public enum MeasurementSource
{
    Position,
    Orientation,
    ContactForce,
    Unknown,

    //Et hul i løbenumrene: beskeder, der blev sendt, men aldrig nåede frem 
    Transfer,

    //En periode, hvor der slet ikke kom beskeder: forbindelsen var afbrudt 
    Connection
}

public sealed class DataGap
{
    public MeasurementSource Source { get; set; }
    public DateTimeOffset StartUtc { get; set; }
    public DateTimeOffset EndUtc { get; set; }
    public double DurationSeconds { get; set; }
    public int MissingSequenceNumbers { get; set; }
    public string Reason { get; set; } = "";
}

public enum SessionStatus // status for, om sessionen kan vurderes, eller om datagrundlaget er for dårligt
{
    // Sessionen kan vurderes.
    Completed,

    // Data blev registreret, men sessionen blev afbrudt eller mangler målinger.    
    Partial,

    // Datagabene er så store, at et resultat ville være misvisende frem for upræcist.
    NotAssessable
}

// Probens hastighed mellem to kamerabilleder. Grundlaget for bevægelsesjævnheden 
public sealed class SpeedSample
{
    public double OffsetSeconds { get; set; }
    public double SpeedMmPerSecond { get; set; }
}

// positionsmåling holdt op mod referenceruten
public sealed class DeviationSample
{
    public double OffsetSeconds { get; set; }
    public double XMm { get; set; }
    public double YMm { get; set; }
    public double DistanceMm { get; set; }
    public bool InsideCorridor { get; set; }
}

// Resultatet af analysen efter en session. 
public sealed class AnalysisResult
{
    public SessionStatus Status { get; set; } = SessionStatus.Completed;
    public string StatusReason { get; set; } = "";

    public TimeSpan Duration { get; set; }
    public TimeSpan ValidDuration { get; set; }

    public int TotalMessages { get; set; }
    public int PositionSamples { get; set; }
    public int OrientationSamples { get; set; }

    // Positionsmaalinger, der var gentagelser af samme kamerabillede. Pi'en sender
    // hurtigere, end kameraet leverer, saa den samme position optraeder i flere beskeder.
    // De taeller kun én gang i analysen.
    public int RepeatedPositionSamples { get; set; }
    public int ContactForceSamples { get; set; }

    // de fem værdier i FR-09
    public double? MeanDeviationMm { get; set; }
    public double? MaxDeviationMm { get; set; }
    public double? TimeInCorridorRatio { get; set; }
    public double? SmoothnessSpeedCv { get; set; }
    // Varigheden er Duration ovenfor.

    // understøttende mål
    public double? PathLengthMm { get; set; }
    public double? StraightLineDisplacementMm { get; set; }
    public double? MeanSpeedMmPerSecond { get; set; }
    public double? MeanContactForceN { get; set; }
    public double? MaxContactForceN { get; set; }

    // datagrundlagets kvalitet
    public double GapSeconds { get; set; }
    public double GapRatio { get; set; }
    public int GapCount { get; set; }
    // Pakketab pr. datastroem (NFR-R-01). Pi'en sender alt i én stroem.
    public List<Services.GapDetector.StreamLoss> Loss { get; set; } = new();

    // Det hoejeste pakketab blandt stroemmene.
    public double MaxPacketLossRatio => Loss.Count == 0 ? 0 : Loss.Max(l => l.Ratio);

    // Antal gange en afsender blev genstartet midt i sessionen. 
    public int SenderRestarts => Loss.Sum(l => l.Restarts);

   
    // Sand, hvis forbindelsen var afbrudt undervejs: enten kom der slet ingen beskeder i over et sekund, eller modtagelsen blev stoppet under sessionen (NFR-R-02).
    public bool ConnectionLost { get; set; }

    // Samlet tid uden nogen beskeder overhovedet.
    public double ConnectionLossSeconds { get; set; }

    // Antal huller i løbenumrene, registreret som datagab af typen Transfer (NFR-R-01).
    public int PacketLossGapCount { get; set; }

    public double CorridorMm { get; set; }
    public string? ReferenceRouteName { get; set; }

    // Dokumentation af støjfiltreringen (FR-12). Null, hvis der ikke blev filtreret.
    public Services.FilterReport? Filter { get; set; }

    public List<DataGap> Gaps { get; set; } = new();
    public List<DeviationSample> Deviations { get; set; } = new();

    // Hastigheden over sessionen. Bevægelsesjævnheden (CV) beregnes ud fra den.
    public List<SpeedSample> Speeds { get; set; } = new();

    [JsonConverter(typeof(StringOrStringListConverter))]
    public List<string> Notes { get; set; } = new();

    // Feedback må kun vises, når sessionen kan vurderes (NFR-R-02).
    public bool MayShowFeedback => Status == SessionStatus.Completed;
}
