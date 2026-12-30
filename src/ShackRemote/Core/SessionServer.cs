using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using ShackRemote.Core.Media;
using ShackRemote.Core.Service;

namespace ShackRemote.Core;

/// <summary>
/// Server: nimmt TLS-Verbindungen auf TCP 47101 an – nur auf den ausdrücklich gewählten IPv4-Adressen.
/// Immer nur ein Client gleichzeitig.
/// </summary>
public sealed class SessionServer : IDisposable
{
    private readonly X509Certificate2 _cert;
    private readonly string _fingerprint;
    private readonly List<TcpListener> _listeners = new();
    private CancellationTokenSource _cts = new();
    private int _busy;

    // Sperre gegen Durchprobieren von Kopplungscodes: nach MaxPairingFailures falschen Codes
    // werden für PairingLockout keine neuen Kopplungen angenommen. Gekoppelte Geräte sind nicht betroffen.
    private const int MaxPairingFailures = 3;
    private static readonly TimeSpan PairingLockout = TimeSpan.FromMinutes(5);
    private static readonly object PairingGate = new();
    private static int _pairingFailures;
    private static DateTime _pairingLockedUntil = DateTime.MinValue;

    /// <summary>Bildrate der Aufnahme. 60 fps wurden in Stufe 0 auf dem N100 erreicht (54–57 fps).</summary>
    public int VideoFps { get; set; } = 60;

    /// <summary>Meldungen für Protokoll bzw. agent.log.</summary>
    public event Action<string>? Log;
    /// <summary>Neuer Kopplungscode für die Anzeige am Shack-PC (Code, Name des Clients).</summary>
    public event Action<string, string>? PairingCodeShown;
    /// <summary>Kopplungsversuch beendet (Code ausblenden).</summary>
    public event Action? PairingEnded;
    /// <summary>Client verbunden (Name und Adresse).</summary>
    public event Action<string>? ClientConnected;
    /// <summary>Client getrennt.</summary>
    public event Action? ClientDisconnected;

    public SessionServer(X509Certificate2 cert)
    {
        _cert = cert;
        _fingerprint = Identity.Fingerprint(cert);
    }

    /// <summary>Lauscht auf TCP 47101 an den angegebenen Adressen (vorherige Listener werden beendet).</summary>
    public void Start(IEnumerable<IPAddress> addresses)
    {
        Stop();
        foreach (var address in addresses)
        {
            try
            {
                var listener = new TcpListener(address, Protocol.SessionPort);
                listener.Start();
                _listeners.Add(listener);
                _ = AcceptLoopAsync(listener, _cts.Token);
                Log?.Invoke($"Sitzung: lausche auf {address}:{Protocol.SessionPort}");
            }
            catch (SocketException ex)
            {
                Log?.Invoke($"Kann nicht auf {address}:{Protocol.SessionPort} lauschen: {ex.Message}");
            }
        }
    }

    /// <summary>Alle Listener beenden.</summary>
    public void Stop()
    {
        _cts.Cancel();
        foreach (var l in _listeners) l.Stop();
        _listeners.Clear();
        _cts = new CancellationTokenSource();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (Exception) { return; } // Stop() oder Adapter weg
            _ = HandleAsync(client, ct);
        }
    }

    private async Task HandleAsync(TcpClient tcp, CancellationToken ct)
    {
        var remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            Log?.Invoke($"Verbindung von {remote} abgewiesen: bereits ein Client verbunden");
            tcp.Dispose();
            return;
        }

        bool pairingShown = false;
        bool connected = false;
        try
        {
            using (tcp)
            using (var ssl = new SslStream(tcp.GetStream(), false))
            {
                tcp.NoDelay = true;
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _cert,
                    ClientCertificateRequired = true,
                    // Selbst signierte Zertifikate: Vertrauen entsteht über die Kopplung, nicht über eine CA.
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null,
                }, ct);

                var clientFp = Identity.Fingerprint(ssl.RemoteCertificate!);
                var conn = new FramedConnection(ssl);

                var hello = await conn.ReadControlAsync(ct);
                if (hello.Type != "Hello") throw new InvalidDataException("Hello erwartet.");
                var name = string.IsNullOrWhiteSpace(hello.Name) ? remote : hello.Name;
                Log?.Invoke($"{name} ({remote}) meldet sich, Version {hello.Version}, Zertifikat {Identity.Short(clientFp)}");

                AppSettings.Reload();   // Kopplungen evtl. von außen geändert (Verwaltungsfenster)
                var trusted = AppSettings.Read(s => s.TrustedClients.Any(c => string.Equals(c.Fingerprint, clientFp, StringComparison.OrdinalIgnoreCase)));
                if (!trusted)
                {
                    TimeSpan lockedFor;
                    lock (PairingGate) lockedFor = _pairingLockedUntil - DateTime.Now;
                    if (lockedFor > TimeSpan.Zero)
                    {
                        int minutes = (int)Math.Ceiling(lockedFor.TotalMinutes);
                        Log?.Invoke($"Kopplungsversuch von {name} ({remote}) abgewiesen – Kopplung nach falschen Codes noch {minutes} Min. gesperrt");
                        await conn.SendControlAsync(new ControlMessage
                        {
                            Type = "PairResult", Ok = false,
                            Text = $"Kopplung ist nach mehreren falschen Codes vorübergehend gesperrt. Bitte in {minutes} Minute(n) erneut versuchen.",
                        }, ct);
                        return;
                    }

                    var code = Pairing.NewCode();
                    pairingShown = true;
                    PairingCodeShown?.Invoke(code, name);
                    await conn.SendControlAsync(new ControlMessage { Type = "PairRequired" }, ct);

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(2));
                    var proof = await conn.ReadControlAsync(timeout.Token);

                    var ok = proof.Type == "PairProof" && Pairing.Matches(Pairing.Proof(code, clientFp, _fingerprint), proof.Mac);
                    PairingEnded?.Invoke();
                    pairingShown = false;
                    await conn.SendControlAsync(new ControlMessage { Type = "PairResult", Ok = ok, Text = ok ? "Gekoppelt" : "Falscher Code" }, ct);
                    if (!ok)
                    {
                        int failures;
                        lock (PairingGate)
                        {
                            failures = ++_pairingFailures;
                            if (failures >= MaxPairingFailures)
                            {
                                _pairingLockedUntil = DateTime.Now + PairingLockout;
                                _pairingFailures = 0;
                            }
                        }
                        Log?.Invoke($"Kopplung mit {name} ({remote}) fehlgeschlagen (falscher Code)");
                        if (failures >= MaxPairingFailures)
                            Log?.Invoke($"⚠ WARNUNG: {MaxPairingFailures} falsche Kopplungscodes – neue Kopplungen für {PairingLockout.TotalMinutes:F0} Minuten gesperrt. " +
                                        "Waren das nicht Sie selbst, versucht womöglich jemand im Netz, sich zu koppeln.");
                        return;
                    }
                    lock (PairingGate) _pairingFailures = 0;

                    AppSettings.Update(s => s.TrustedClients.Add(new TrustedClient { Fingerprint = clientFp, Name = name, PairedAt = DateTime.Now }));
                    Log?.Invoke($"{name} gekoppelt");
                }

                List<MonitorInfo>? monitors = null;
                try
                {
                    monitors = DxgiOutputs.List();
                    Log?.Invoke("Monitore: " + string.Join(", ", monitors.Select(mo =>
                        $"Anzeige {mo.Display} = Grafikkarte {mo.Adapter} \"{mo.AdapterName}\" Ausgang {mo.Output} ({mo.Width}×{mo.Height} bei {mo.Left},{mo.Top})")));
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"Monitore können nicht ermittelt werden: {ex.Message}");
                }

                List<AudioDevice>? audioDevices = null;
                try { audioDevices = AudioCapture.ListDevices(); }
                catch (Exception ex) { Log?.Invoke($"Tongeräte können nicht ermittelt werden: {ex.Message}"); }

                await conn.SendControlAsync(new ControlMessage
                {
                    Type = "Welcome", Name = Environment.MachineName, Version = Protocol.Version, Monitors = monitors,
                    AudioDevices = audioDevices,
                }, ct);
                AudioCapture? audio = null;
                using var files = new FileService(conn, msg => Log?.Invoke(msg));
                connected = true;
                using var video = new VideoChannel(conn, VideoFps, monitors, msg => Log?.Invoke(msg));
                MonitorInfo? shown = null;   // Monitor, den der Client gerade sieht (für Mauskoordinaten)
                ClientConnected?.Invoke($"{name} ({remote})");

                // Monitore während der Sitzung beobachten (ein-/ausgesteckt, Auflösung/Anordnung geändert)
                using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = Task.Run(async () =>
                {
                    var signature = MonitorSignature(monitors);
                    while (!watchCts.IsCancellationRequested)
                    {
                        try { await Task.Delay(3000, watchCts.Token); } catch (OperationCanceledException) { return; }
                        List<MonitorInfo> now;
                        try { now = DxgiOutputs.List(); } catch { continue; }
                        if (now.Count == 0) continue;   // z. B. kurz beim Wechsel zum Anmeldebildschirm
                        var sig = MonitorSignature(now);
                        if (sig == signature) continue;
                        signature = sig;
                        monitors = now;
                        video.UpdateMonitors(now);
                        Log?.Invoke($"Monitore geändert: jetzt {now.Count} – " + string.Join(", ", now.Select(mo => $"Anzeige {mo.Display} {mo.Width}×{mo.Height} bei {mo.Left},{mo.Top}")));
                        try { await conn.SendControlAsync(new ControlMessage { Type = "Monitors", Monitors = now }, watchCts.Token); }
                        catch { return; }
                    }
                });

                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var (type, payload) = await conn.ReadAsync(ct);
                        if (type == MsgType.File)
                        {
                            await files.HandleAsync(payload);
                            continue;
                        }
                        if (type == MsgType.Input)
                        {
                            try { InputInjector.Apply(payload, shown); }
                            catch (Exception ex) { Log?.Invoke($"Eingabe fehlgeschlagen: {ex.Message}"); }
                            continue;
                        }
                        if (type != MsgType.Control) continue;
                        var m = System.Text.Json.JsonSerializer.Deserialize<ControlMessage>(payload);
                        switch (m?.Type)
                        {
                            case "Ping":
                                await conn.SendControlAsync(new ControlMessage { Type = "Pong", T = m.T }, ct);
                                break;
                            case "StartVideo":
                                video.Start(Math.Clamp(m.Monitor, 0, 15));
                                shown = monitors?.FirstOrDefault(mo => mo.Index == m.Monitor);
                                break;
                            case "SendSas":
                            case "Lock":
                            {
                                string result;
                                try { result = m.Type == "SendSas" ? SystemActions.SendCtrlAltDel() : SystemActions.Lock(); }
                                catch (Exception ex) { result = $"{m.Type} fehlgeschlagen: {ex.Message}"; }
                                Log?.Invoke(result);
                                await conn.SendControlAsync(new ControlMessage { Type = "Info", Text = result }, ct);
                                break;
                            }
                            case "StartAudio":
                            {
                                audio?.Dispose();
                                audio = null;
                                var a = new AudioCapture(m.Text ?? AudioCapture.DefaultPlaybackId);
                                a.Log += msg => Log?.Invoke(msg);
                                a.Failed += msg =>
                                {
                                    Log?.Invoke($"Ton: {msg}");
                                    _ = conn.SendControlAsync(new ControlMessage { Type = "Info", Text = $"Ton: {msg}" });
                                };
                                a.PacketReady += data =>
                                {
                                    try { conn.SendAsync(MsgType.Audio, data).GetAwaiter().GetResult(); }
                                    catch { /* Verbindung weg */ }
                                };
                                try
                                {
                                    a.Start();
                                    audio = a;
                                }
                                catch (Exception ex)
                                {
                                    a.Dispose();
                                    Log?.Invoke($"Ton kann nicht starten: {ex.Message}");
                                    await conn.SendControlAsync(new ControlMessage { Type = "Info", Text = $"Ton kann nicht starten: {ex.Message}" }, ct);
                                }
                                break;
                            }
                            case "StopAudio":
                                audio?.Dispose();
                                audio = null;
                                Log?.Invoke("Ton gestoppt");
                                break;
                            case "RequestKeyframe":
                                video.RequestKeyframe();
                                break;
                            case "StopVideo":
                                video.Stop();
                                Log?.Invoke("Video gestoppt");
                                break;
                        }
                    }
                }
                finally
                {
                    watchCts.Cancel();
                    video.Stop();
                    audio?.Dispose();
                    InputInjector.ReleaseAll();
                }
            }
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Verbindung {remote} beendet: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (pairingShown) PairingEnded?.Invoke();
            if (connected) ClientDisconnected?.Invoke();
            Interlocked.Exchange(ref _busy, 0);
        }
    }

    /// <summary>
    /// Bildkanal einer Sitzung. Verliert Windows die Bildschirmaufnahme (z. B. Sperrbildschirm, Monitor-Standby,
    /// Auflösungswechsel, UAC: DXGI_ERROR_ACCESS_LOST), wird sie neu aufgebaut, bis es wieder geht
    /// (die ersten drei Versuche nach 0,3 s, danach alle 2 s).
    /// </summary>
    private static string MonitorSignature(List<MonitorInfo>? list) =>
        list is null ? "" : string.Join("|", list.Select(m => $"{m.Adapter}/{m.Output}/{m.Left},{m.Top}/{m.Width}x{m.Height}/{m.Primary}"));

    private sealed class VideoChannel : IDisposable
    {
        private readonly FramedConnection _conn;
        private readonly int _fps;
        private readonly Action<string> _log;
        private readonly object _gate = new();
        private ScreenEncoder? _encoder;
        private int _output;
        private int _failures;
        private string? _lastError;

        private volatile List<MonitorInfo>? _monitors;

        /// <summary>Neue Monitorliste (Monitor ein-/ausgesteckt); gilt ab dem nächsten Start.</summary>
        public void UpdateMonitors(List<MonitorInfo> monitors) => _monitors = monitors;

        public VideoChannel(FramedConnection conn, int fps, List<MonitorInfo>? monitors, Action<string> log)
        {
            _monitors = monitors;
            _conn = conn;
            _fps = fps;
            _log = log;
        }

        /// <summary>Bildstrom für den Monitor mit dieser DXGI-Ausgangsnummer starten (ein laufender wird ersetzt).</summary>
        public void Start(int output)
        {
            lock (_gate)
            {
                StopLocked();
                _output = output;
                Interlocked.Exchange(ref _failures, 0);
                _lastError = null;
                InputInjector.WakeDisplays();   // Monitore könnten im Standby sein
                StartLocked();
            }
        }

        /// <summary>Nächstes Bild als Schlüsselbild kodieren.</summary>
        public void RequestKeyframe()
        {
            lock (_gate) _encoder?.RequestKeyframe();
        }

        /// <summary>Laufenden Bildstrom beenden.</summary>
        public void Stop()
        {
            lock (_gate) StopLocked();
        }

        /// <summary>Wie Stop.</summary>
        public void Dispose() => Stop();

        private void StopLocked()
        {
            _encoder?.Dispose();
            _encoder = null;
        }

        private void StartLocked()
        {
            int output = _output;
            _conn.SendControlAsync(new ControlMessage { Type = "VideoReset", Monitor = output }).GetAwaiter().GetResult();
            // Monitor zur Kennung; ohne Liste (Ermittlung fehlgeschlagen) erste Grafikkarte, Hersteller unbekannt
            var monitor = _monitors?.FirstOrDefault(m => m.Index == output)
                          ?? new MonitorInfo { Index = output, Adapter = 0, Output = output, Display = output + 1 };
            var encoder = new ScreenEncoder(monitor, _fps);
            encoder.Log += _log;
            encoder.Started += (w, h) =>
            {
                // Läuft im Aufnahme-Thread: hier KEIN lock(_gate) – Stop() hält ihn und wartet auf diesen Thread.
                _ = _conn.SendControlAsync(new ControlMessage
                {
                    Type = "VideoInfo", Monitor = output, Width = w, Height = h, Text = ScreenEncoder.Describe(encoder.Kind),
                });
            };
            encoder.Failed += msg => OnFailed(encoder, msg);
            encoder.PacketReady += (data, key) =>
            {
                // Läuft im Sende-Thread des Encoders; Warten aufs Netz bremst Aufnahme und Kodierung nicht.
                // Erst wenn wieder Bilder fließen, gilt die Unterbrechung als beendet.
                if (Volatile.Read(ref _failures) > 0)
                {
                    int failures = Interlocked.Exchange(ref _failures, 0);
                    if (failures > 0) _log($"Video: Aufnahme läuft wieder (nach {failures} Versuch(en))");
                    _lastError = null;
                }
                try { _conn.SendAsync(MsgType.Video, VideoPacket.Build(data, key)).GetAwaiter().GetResult(); }
                catch { /* Verbindung weg – Ende meldet die Leseschleife */ }
            };
            _encoder = encoder;
            try
            {
                encoder.Start();
            }
            catch (Exception ex)
            {
                OnFailed(encoder, ex.Message);
            }
        }

        private void OnFailed(ScreenEncoder encoder, string message)
        {
            // Läuft meist in einem Encoder-Thread: hier KEIN lock(_gate) (siehe Started).
            if (!ReferenceEquals(Volatile.Read(ref _encoder), encoder)) return;   // alter Encoder, schon ersetzt
            int failures = Interlocked.Increment(ref _failures);
            // Nicht bei jedem Versuch protokollieren: erste Meldung, neue Meldung, dann alle 30 Versuche (~1 min)
            if (message != _lastError || failures % 30 == 1)
            {
                _log($"Video unterbrochen: {message} – wird neu aufgebaut");
                _ = _conn.SendControlAsync(new ControlMessage { Type = "VideoError", Text = $"{message} – wird neu versucht" });
            }
            _lastError = message;
            InputInjector.WakeDisplays();   // häufigste Ursache ohne Desktopwechsel: Monitor-Standby

            _ = Task.Run(async () =>
            {
                // Erste Versuche schnell (Desktopwechsel nach Anmeldung/Sperren), danach alle 2 s
                await Task.Delay(failures <= 3 ? 300 : 2000);
                lock (_gate)
                {
                    if (!ReferenceEquals(_encoder, encoder)) return;   // inzwischen gestoppt oder anderer Monitor
                    encoder.Dispose();
                    _encoder = null;
                    try { StartLocked(); }
                    catch (Exception ex) { _log($"Video-Neustart fehlgeschlagen: {ex.Message}"); }
                }
            });
        }
    }

    /// <summary>Wie Stop.</summary>
    public void Dispose() => Stop();
}
