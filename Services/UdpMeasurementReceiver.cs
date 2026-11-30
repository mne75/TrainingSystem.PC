using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using TrainingSystem.PC.Models;

namespace TrainingSystem.PC.Services;

public sealed class UdpMeasurementReceiver : IAsyncDisposable // Lytter på UDP-pakker fra Pi'en, laver hver pakke om til en SensorMessage og giver den videre. Den ved intet om sessioner.
{
    private UdpClient? _client; // UdpClient er en wrapper omkring en UDP-socket, der gør det nemmere at modtage pakker.
    private CancellationTokenSource? _cts; // afbryder modtagelsesloopet, når StopAsync() kaldes.

    public bool IsListening => _client is not null; // Returnerer true, hvis modtageren er i gang med at lytte på en port.

    // Starter modtageren på den angivne port og kalder onMessage for hver modtaget SensorMessage.
    // Func<SensorMessage, Task>: en delegate, altså en metode givet videre som parameter. Modtageren ved ikke, hvem der får beskederne.
    // Det bestemmer den, der kalder StartAsync. Det er det, der gør klassen uafhængig af resten.
    public async Task StartAsync(int port, Func<SensorMessage, Task> onMessage) //async men venter ikke på noget, da den kører i baggrunden. Den returnerer straks, så programmet kan fortsætte med at køre.
    {
        if (_client is not null)
            throw new InvalidOperationException("Receiver is already listening."); // Hvis modtageren allerede lytter, kastes en undtagelse.

        _client = new UdpClient(new IPEndPoint(IPAddress.Any, port)); // Opretter en ny UdpClient, der lytter på alle netværksinterfaces på den angivne port.
        _cts = new CancellationTokenSource(); // Opretter en ny CancellationTokenSource, der bruges til at afbryde modtagelsesloopet.
        _ = ReceiveLoopAsync(onMessage, _cts.Token); // Starter modtagelsesloopet i baggrunden. Det kører asynkront og kalder onMessage for hver modtaget SensorMessage.
        await Task.CompletedTask;
    }

    private async Task ReceiveLoopAsync(Func<SensorMessage, Task> onMessage, CancellationToken cancellationToken) // Modtager loopet, der kører i baggrunden og modtager UDP-pakker.
                                                                                                                  // For hver pakke kaldes onMessage med den deserialiserede SensorMessage.
    {
        UdpClient? client = _client;
        if (client is null) return; // Hvis client er null, returneres der straks. Dette kan ske, hvis StopAsync() kaldes, mens loopet kører.

        try
        {
            while (!cancellationToken.IsCancellationRequested) 
            {
                UdpReceiveResult result = await client.ReceiveAsync(cancellationToken); // venter på næste pakke uden at blokere programmet.
                try
                {
                    var message = JsonSerializer.Deserialize<SensorMessage>(result.Buffer,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); // bytes om til et objekt
                    if (message is not null)
                        // Pi'en sender quat/pos/force_n i undergrupper. Normalize() lægger
                        // dem over på de felter, resten af programmet kender.
                        await onMessage(message.Normalize());
                }
                catch (JsonException)
                {
                    // en ødelagt pakke springes over, og løkken fortsætter.
                }
            }
        }
        catch (OperationCanceledException) { } // Dette kastes, når cancellationToken annulleres.
        catch (ObjectDisposedException) { } // Dette kastes, når UdpClient er blevet disposed. 
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { } // Dette kastes, når UdpClient er blevet lukket, mens vi venter på en pakke. 
        // Vi ignorerer det, da det er forventet adfærd.
    }

    public async Task StopAsync() // Stopper modtageren og rydder op. Dette annullerer modtagelsesloopet og lukker UdpClient.
    {
        if (_client is null) return;
        _cts?.Cancel(); // Annullerer modtagelsesloopet. Dette vil få ReceiveLoopAsync til at kaste en OperationCanceledException
        _client.Dispose(); // Lukker UdpClient og frigiver ressourcer. Dette vil få ReceiveLoopAsync til at kaste en ObjectDisposedException
        _client = null;
        _cts?.Dispose();
        _cts = null;
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
