# Sonos Tracker

Sonos Tracker liest die gruppierte Sonos-Wiedergabe im lokalen Netzwerk. Für
verifizierte Deezer-Titel speichert er Albumfortschritt und Trackwechsel in
SQLite. Auf Wunsch setzt er ein Hörspiel beim Wechsel auf ein anderes Album
am zuletzt bestätigten Kapitel fort.

| Programm | Funktion |
| --- | --- |
| `sonos-track` | Momentaufnahme aller erreichbaren Sonos-Räume |
| `sonos-worker` | Dauerbetrieb, Status, manuelles und automatisches Fortsetzen |
| `sonos-live` | Gespeicherten Fortschritt mit `show` lesen oder begrenzt erfassen |

## Aus dem Quellcode starten

Das F#-Projekt verwendet .NET 10. Die SDK-Version steht in
[`global.json`](global.json). Der veröffentlichte Worker benötigt die
ASP.NET-Core-Runtime 10. Der PC und die Sonos-Geräte müssen sich im selben LAN
erreichen können.

```powershell
dotnet restore SonosTrack.slnx --configfile NuGet.Config
dotnet test SonosTrack.slnx -c Release --no-restore
dotnet run --project src/SonosTrack -c Release --no-restore -- --verbose
```

Die Momentaufnahme verwendet SSDP zur Gerätesuche und lokale HTTP-Abfragen
zur Wiedergabe. Die Ausgabe enthält Raum, Geräte-ID, Status und Titel.

## Fortschritt dauerhaft erfassen

Kopiere [`worker.example.json`](worker.example.json) als `worker.json`
in ein lokales Datenverzeichnis. Trage die LAN-Adapter-ID ein, die
`sonos-worker interfaces` meldet. Der Worker speichert SQLite-Daten,
Katalogcache, Status und Logs unter den in der Datei angegebenen Pfaden.

```powershell
New-Item -ItemType Directory -Path ./data -Force | Out-Null
if (-not (Test-Path ./data/worker.json)) { Copy-Item ./worker.example.json ./data/worker.json }
dotnet run --project src/SonosTrack.Worker -c Release -- interfaces
```

Nach dem Eintragen der Adapter-ID in `./data/worker.json` startest du den
Worker im Vordergrund. Strg+C beendet ihn geordnet.

```powershell
dotnet run --project src/SonosTrack.Worker -c Release -- run --config ./data/worker.json
```

In einem zweiten Terminal lässt sich der gespeicherte Fortschritt lesen.

```powershell
dotnet run --project tools/LiveProbe -c Release -- show ./data/tracking.sqlite
```

Deezer-Aufrufe verwenden ausschließlich öffentliche numerische Track-IDs.
Erfolgreich abgeglichene Katalogmetadaten werden lokal zwischengespeichert.

## Ein Hörspiel fortsetzen

Lade das Album in der Sonos-App in die Warteschlange des gewünschten Raums.
`sonos-live show` liefert die benötigte Deezer-Album-ID, `sonos-track`
die Geräte-ID des Raums.

```powershell
$playerId = 'RINCON_BEISPIEL01400'
$albumId = '123456'
dotnet run --project src/SonosTrack.Worker -c Release -- resume-check --config ./data/worker.json --player $playerId --album $albumId --debug
```

Ersetze beide Beispiel-IDs durch deine Werte. `resume-check` prüft die
Zuordnung rein lesend. Verwende stattdessen `resume`, um einmal zum
gespeicherten Kapitel zu springen.

Für automatisches Fortsetzen beim Wechsel auf ein anderes Deezer-Album
trägst du die gewünschten Geräte-IDs in `autoResumePlayers` ein.
Ein manueller Kapitelsprung sowie Pause und Fortsetzen bleiben gewöhnliche
Wiedergabevorgänge. Details zu Einrichtung, Status und Diagnose stehen in
der [Anleitung zum Dauerbetrieb](DAUERBETRIEB.md).

## Nachweise

- [Abnahme unter Windows und im Sonos-LAN](ACCEPTANCE.md)
- [Lokale Identitätsdiagnose](IDENTITY-CAPTURE.md)
