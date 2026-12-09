# Sonos Tracker im Dauerbetrieb

Der Worker erfasst Sonos-Wiedergabe im LAN und speichert bestätigte
Trackwechsel atomar in SQLite. Die Statusdatei zeigt getrennt, wann der Worker
zuletzt eine Gruppe erfolgreich abgefragt und wann SQLite zuletzt bestätigt hat.

## Windows-Release bauen

Im Projektverzeichnis mit dem .NET-SDK aus `global.json` ausführen.

```powershell
dotnet restore SonosTrack.slnx --configfile NuGet.Config -m:1
dotnet test SonosTrack.slnx --no-restore -m:1 /nodeReuse:false
dotnet publish src/SonosTrack.Worker/SonosTrack.Worker.fsproj --no-restore -c Release -o artifacts/worker-publish -m:1
dotnet publish tools/LiveProbe/LiveProbe.fsproj --no-restore -c Release -o artifacts/live-publish -m:1
```

Das Windows-Publish benötigt die ASP.NET-Core-Runtime 10. Die EXE und ihre Begleitdateien
zusammenlassen. Der Worker lässt sich unter anderen Betriebssystemen für deren
Zielarchitektur erneut veröffentlichen.

## Einen Lauf starten

```powershell
$release = Resolve-Path ./artifacts/worker-publish
$worker = Join-Path $release sonos-worker.exe
$data = Join-Path $env:LOCALAPPDATA SonosTracker
$config = Join-Path $data worker.json
& $worker interfaces
# Einmalig in ein neues Datenverzeichnis kopieren.
New-Item -ItemType Directory -Path $data -Force
if (-not (Test-Path $config)) { Copy-Item ./worker.example.json $config }
# In worker.json die Kennung des Adapters eintragen, der das Sonos-LAN erreicht.
& $worker validate --config $config
& $worker run --config $config
```

Für den ersten Lauf ein leeres Datenverzeichnis verwenden. Relative Pfade
beziehen sich auf die Konfigurationsdatei. Bei einer DHCP-Adressänderung nutzt
der Worker die neue IPv4-Adresse desselben Adapters. Hat dieser mehrere
IPv4-Adressen oder fällt er aus, wird die Situation im Status sichtbar. Der
Worker erzeugt beim Start die benötigten Verzeichnisse und prüft Schreibrechte.

Die Beispielkonfiguration verwendet die Standardwerte. Optional lassen sich
`pollSeconds`, `discoverySeconds`, `discoveryWindowSeconds`,
`lanTimeoutSeconds`, `captureBudgetSeconds`, `backoffInitialSeconds`,
`backoffMaxSeconds`, `candidateDelaySeconds`, `sqliteTimeoutSeconds`,
`storageBudgetSeconds`, `shutdownSeconds`, `heartbeatSeconds`,
`logSizeBytes`, `logFiles` und `logLevel` einstellen. Änderung übernehmen
durch Stoppen und erneutes Starten. Für ausführliche Zyklen `"logLevel": "Debug"`
setzen. Der Standard speichert bis zu fünf JSON-Logdateien à rund 10 MiB.

## Status lesen und Prozess beenden

In einem zweiten Terminal dieselben Pfade verwenden.

```powershell
& $worker status --config $config
dotnet ./artifacts/live-publish/sonos-live.dll show (Join-Path $data tracking.sqlite)
```

`processActive` bestätigt den Prozess anhand von PID, Prozessstartzeit und
Heartbeat. `lastPollUtc` umfasst auch erfolgreich abgefragte pausierte oder
gestoppte Gruppen. `lastCommitUtc` beschreibt einen bestätigten
SQLite-Commit. `events` zählt die neuen fachlichen Ereignisse dieses Laufs.
`pendingBatch` zeigt einen noch ausstehenden Commit. Bei einem Fehler bleiben
verifizierte SQLite-Daten lesbar. Das Statuskommando schreibt keine Daten.

Strg+C im Terminal des Workers löst geordnetes Stoppen aus. Ein bereits
vollständig erfasstes Batch kann sein separates Speicherbudget nutzen.
Beim nächsten Start liest der Worker den gespeicherten Zustand. Einen aktiven
zweiten Writer für dieselbe Datenbank oder denselben Katalog lehnt er ab.

| Exitcode | Bedeutung |
| --- | --- |
| 0 | Geordnet beendet bzw. Befehl erfolgreich |
| 2 | Ungültiger Aufruf oder ungültige Konfiguration |
| 3 | Konkurrierender Writer oder belegter Status-/Logpfad |
| 4 | Persistenzfehler oder keine lesbare Statusdatei |
| 5 | Unerwarteter fataler Fehler |

## Deezer-Hörspiel fortsetzen

Das Album in der Sonos-App in die Warteschlange des gewünschten Raums laden.
Die Geräte-ID steht in der Ausgabe von `sonos-track`. In `sonos-live show`
steht die externe `albumId` beim Albumnamen. Für den Befehl muss der
Fortschritt dieses Deezer-Albums verifiziert gespeichert sein.

```powershell
& $worker resume-check --config $config --player $playerId --album $albumId
& $worker resume --config $config --player $playerId --album $albumId
```

`resume-check` prüft die Zuordnung rein lesend. `resume` liest den Stand zu
Beginn einmal aus der Datenbank, prüft die aktive lokale Warteschlange und
springt höchstens einmal. Die Folgetitel bleiben in der Queue. Ist das
Zielkapitel bereits ausgewählt, bleibt seine Zeitposition erhalten. Nach
einem bestätigten Sprung aus Pause oder Stop kann der Befehl einmal `Play`
senden. Bei aktiv laufender Wiedergabe reicht der Sprung.

Mit `--debug` erscheinen die Prüfschritte direkt im Terminal. Die Ausgabe
zeigt den aus SQLite gelesenen Titel, die aktive Quelle, Queue-Position, den
aktuellen Wiedergabestatus und gegebenenfalls den gesendeten Sonos-Befehl.
Die Diagnosezeilen gehen an stderr. Der abschließende JSON-Bericht steht
weiterhin auf stdout.

```powershell
& $worker resume-check --config $config --player $playerId --album $albumId --debug
& $worker resume --config $config --player $playerId --album $albumId --debug 2>&1 |
    Tee-Object -FilePath .\resume-debug.txt
```

Die JSON-Ausgabe enthält Ergebnis, Grund, Queue-Position, `seekAttempts` und
`playAttempts`. Ein paralleler Auftrag für denselben Koordinator erhält
Exitcode 3. Exitcode 4 meldet eine fehlgeschlagene Prüfung, einen abgewiesenen
Auftrag oder ein ausgewähltes Kapitel mit inaktiver Wiedergabe. Exitcode 6
meldet einen unklaren Ausgang. Sonos kann den Sprung in diesem Fall bereits
ausgeführt haben. Der Auftrag wiederholt keine Steuerbefehle.

Der laufende Worker erfasst danach wie gewohnt die in Sonos bestätigten
Titel, einschließlich manueller Rücksprünge.

## Automatisch beim Albumwechsel fortsetzen

Für die gewünschten Räume die Geräte-IDs in `autoResumePlayers` in
`worker.json` eintragen und den Worker neu starten. Eine leere Liste
deaktiviert die Automatik. Ersetze die folgende Beispiel-ID durch deine Geräte-ID.

```json
"autoResumePlayers": ["RINCON_BEISPIEL01400"]
```

In der Sonos-App zuerst ein verifiziertes Deezer-Album spielen lassen, bis
der Worker für diesen Raum eine Ausgangslage erfasst hat. Beim Start eines
anderen Deezer-Albums korreliert der Worker die geänderte Albumquelle mit
der neuen Queue-Version und prüft, ob die Wiedergabe beim ersten Titel
beginnt. Die Geräte-ID muss zu diesem Zeitpunkt der bestätigte
Gruppenkoordinator sein. Der Worker liest den gespeicherten Stand vor dem
Commit der Startbeobachtung und vermerkt den Start in SQLite, bevor er
höchstens einmal springt. Er beobachtet danach die tatsächlich gewählte
Wiedergabe. Bei einem bereits laufenden Album, Pause/Play und manuellen
Kapitelsprüngen bleibt es bei der Erfassung.

Die Automatik verwendet lokale Sonos-Ereignisse. Der Worker lauscht dafür
auf dem konfigurierten IPv4-Adapter. In `logs/worker.jsonl` zeigt
`auto_resume_subscribed` die Anmeldung an und `auto_resume` mit Status
`baseline` eine bestätigte Ausgangslage. Weitere `auto_resume`-Einträge
zeigen Album-ID, Queue-Version, Ergebnis und Sprungversuche.
