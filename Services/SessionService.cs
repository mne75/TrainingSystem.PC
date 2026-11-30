using TrainingSystem.PC.Models;

namespace TrainingSystem.PC.Services;

public sealed class SessionOutcome
{
    public required SessionRecord Session { get; init; }
    public required AnalysisResult Result { get; init; }

    public string? SavedPath { get; init; } //  // Hvor sessionen blev gemt. Null, hvis den ikke kunne gemmes.

    public string? SaveError { get; init; } // Fejlbesked, hvis sessionen ikke kunne gemmes
}

public sealed class SessionService : IAsyncDisposable // Styrer en sessions livscyklus: start, saml målinger, afslut, analysér og gem. Det er den eneste klasse, MainWindow taler med, og den kender ikke WPF.
                                                      // Derfor kan den testes uden skærm.
{
    public const int MaxStoredMessages = 200_000;

    private readonly UdpMeasurementReceiver _receiver; // Modtageren, der lytter på UDP-pakker fra Pi'en.
    private readonly Func<SessionRecord, string> _saveSession; // Hvordan en afsluttet session gemmes. Testene sender deres egen ind, så de ikke skriver i brugerens sessionsmappe.
    private readonly object _lock = new(); // Beskytter _startedAt, _route og _messages mod samtidige ændringer fra flere tråde. Låsen skal tages, før de læses eller skrives. Sikrer, at kun én tråd ad gangen er inde i de blokke.
    private readonly List<SensorMessage> _messages = new(); // De målinger, der er modtaget under den igangværende session. Renses ved start af sessionen.

    private Func<SensorMessage, Task>? _onMeasurement; 
    private DateTimeOffset? _startedAt;
    private ReferenceRoute? _route;

    public SessionService(UdpMeasurementReceiver? receiver = null,
                          Func<SessionRecord, string>? saveSession = null) 
    {
        _receiver = receiver ?? new UdpMeasurementReceiver();
        _saveSession = saveSession ?? SessionStore.SaveSession;
        // begge parametre er valgfri, så testene kan give deres egne implementeringer, der ikke skriver i brugerens sessionsmappe.
        // dependency injection: klassen får sine afhængigheder udefra i stedet for selv at bestemme dem.
    }

    public bool IsListening => _receiver.IsListening;

    public bool IsSessionActive
    {
        get { lock (_lock) return _startedAt.HasValue; }
    }

    // Den referencerute, den igangværende session måles mod
    public ReferenceRoute? ActiveRoute
    {
        get { lock (_lock) return _route; }
    }

    // Sand, når grænsen for antal målinger i én session er nået
    public bool IsBufferFull 
    {
        get { lock (_lock) return _messages.Count >= MaxStoredMessages; }
    }

    public static string RootFolder => SessionStore.RootFolder;
    public static string SessionsFolder => SessionStore.SessionsFolder;
    public static string RoutesFolder => SessionStore.RoutesFolder;

  
    // Modtagelse
    // Begynder at lytte efter målinger. <paramref name="onMeasurement"/> kaldes for hver
    // måling, også uden for en session, så præsentationslaget kan vise probens bevægelse.
    public Task StartListeningAsync(int port, Func<SensorMessage, Task> onMeasurement)
    {
        _onMeasurement = onMeasurement;
        return _receiver.StartAsync(port, HandleMeasurementAsync);
    }

    public Task StopListeningAsync() => _receiver.StopAsync();

    //  Internal, så testene kan kalde den direkte
    internal Task HandleMeasurementAsync(SensorMessage message) // kaldes af modtageren ved hver måling. Hvis der er en session i gang, gemmes målingen. Kalder også _onMeasurement, så UI kan opdateres.
    {
        // Mangler afsenderen et tidsstempel, sættes pc'ens modtagetid én gang. Det er en fælles tidsbase, men ikke det samme som synkroniserede sensorure (FR-04).
        if (!message.TimestampUtc.HasValue && !message.T.HasValue)
            message.TimestampUtc = DateTimeOffset.UtcNow;

        lock (_lock)
        {
            if (_startedAt.HasValue && _messages.Count < MaxStoredMessages)
                _messages.Add(message);
        }

        return _onMeasurement?.Invoke(message) ?? Task.CompletedTask; // ?.Invoke kalder kun, hvis der er en modtager.
                                                                      // ?? Task.CompletedTask returnerer en færdig opgave, hvis der ikke er.
    }

    // Session
    // Starter en session. Korridoren hører til ruten; angives en anden bredde, gælder den kun for denne session, og den gemte rute ændres ikke.
    public void StartSession(ReferenceRoute? route, double corridorMm)
    {
        if (!IsListening)
            throw new InvalidOperationException("Start modtagelsen, før du starter en session.");

        lock (_lock)
        {
            if (_startedAt.HasValue)
                throw new InvalidOperationException("Der kører allerede en session.");

            _messages.Clear();
            _route = route is null ? null : WithCorridor(route, corridorMm);
            _startedAt = DateTimeOffset.UtcNow;
        }
    }

    // Afslutter sessionen, analyserer den og gemmer rådata og analyse
    public SessionOutcome EndSession(FilterSettings filter)
    {
        DateTimeOffset startedAt, endedAt;
        ReferenceRoute? route;
        List<SensorMessage> messages;

        lock (_lock)
        {
            if (!_startedAt.HasValue)
                throw new InvalidOperationException("Der kører ingen session.");

            startedAt = _startedAt.Value;
            endedAt = DateTimeOffset.UtcNow;
            route = _route;
            messages = new List<SensorMessage>(_messages);
            _startedAt = null;
        }

        bool receiverStopped = !IsListening;
        var result = SessionAnalyzer.Analyze(startedAt, endedAt, messages, route, receiverStopped, filter);

        var session = new SessionRecord
        {
            StartedAtUtc = startedAt,
            EndedAtUtc = endedAt,
            ReferenceRouteId = route?.Id,
            ReferenceRouteName = route?.Name,
            ReferenceRoute = route,
            CorridorMm = result.CorridorMm,
            Measurements = messages,
            Analysis = result,
            Filter = filter,
            ReceiverStopped = receiverStopped
        };

        try
        {
            return new SessionOutcome { Session = session, Result = result, SavedPath = _saveSession(session) };
        }
        catch (Exception ex)
        {
            return new SessionOutcome { Session = session, Result = result, SaveError = ex.Message };
        }
    }


    /// Indlæser en gemt session. Analysen beregnes forfra ud fra rådata med den samme
    /// filterindstilling, sessionen blev optaget med. Giver den samme værdier som ved
    /// optagelsen, er FR-05 eftervist og ikke blot påstået.
    /// </summary>
    /// <param name="fallbackFilter">
    /// Bruges kun til sessioner gemt før filterindstillingen blev gemt med.
    /// </param>
    public (SessionRecord Session, AnalysisResult Result) OpenSession(string path, FilterSettings fallbackFilter)
    {
        if (IsSessionActive)
            throw new InvalidOperationException("Afslut den igangværende session, før du åbner en gemt session.");

        var session = SessionStore.LoadSession(path);
        var result = SessionAnalyzer.Analyze(
            session.StartedAtUtc, session.EndedAtUtc, session.Measurements,
            session.ReferenceRoute, session.ReceiverStopped, session.Filter ?? fallbackFilter);
        return (session, result);
    }


    // Referenceruter
    public List<ReferenceRoute> LoadRoutes() => SessionStore.LoadRoutes();

    /// <summary>
    /// Danner en referencerute ud fra en gennemført session (FR-07) og gemmer den.
    /// Returnerer null, hvis sessionen har for få positionsmålinger til en rute.
    /// </summary>
    public ReferenceRoute? SaveSessionAsRoute(SessionRecord session, string name, double corridorMm, string path)
    {
        var route = ReferenceRoute.FromMeasurements(name, session.Measurements, session.StartedAtUtc, corridorMm);
        if (!route.IsUsable) return null;

        SessionStore.SaveRoute(route, path);
        return route;
    }

    private static ReferenceRoute WithCorridor(ReferenceRoute route, double corridorMm) => new()
    {
        Id = route.Id,
        Name = route.Name,
        CreatedUtc = route.CreatedUtc,
        CorridorMm = corridorMm,
        Points = route.Points
    };

    public ValueTask DisposeAsync() => _receiver.DisposeAsync();
}
