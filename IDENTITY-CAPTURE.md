# M1: Identitaetsaufnahme

Stand: 03.11.2026. Diagnosefunktion implementiert, echte Deezer-Identitaet noch nicht verifiziert.

## Start

Im Verzeichnis mit SonosTrack.slnx (.NET SDK laut global.json):

```powershell
dotnet restore tests/SonosTrack.Tests/SonosTrack.Tests.fsproj -m:1
dotnet build SonosTrack.slnx --no-restore -m:1
dotnet run --project src/SonosTrack --no-build -- --identity-report identity-captures --discovery-timeout 6
```

Optional --interface mit der lokalen IPv4-Adresse des Rechners kombinieren. Die bisherige Konsolenausgabe bleibt erhalten. Jeder Aufruf legt im gewaehlten Verzeichnis eine neue identity-*.json-Datei an. Das Verzeichnis wird angelegt. Bestehende Berichte werden nicht ueberschrieben. --player ist mit dieser Option nicht erlaubt, weil Direktabfragen von Gruppenmitgliedern veraltete eigene Daten liefern koennen.

## Vergleichsaufnahmen

Alle Aufnahmen einer Vergleichsserie muessen dasselbe Verzeichnis verwenden. Wiedergabe wie gewohnt in der Sonos-App bedienen; das Tool liest nur.

1. Ein Deezer-Hoerbuch starten; erste Aufnahme erstellen und den gerade gehoerten Track notieren.
2. Nach einem Trackwechsel erneut aufnehmen; nach einem zweiten Wechsel noch einmal.
3. Einen bereits erfassten Track desselben Albums erneut laden und aufnehmen. Wenn moeglich Queue veraendern, um Queue-Position und Identitaet zu unterscheiden.
4. Dasselbe Album und denselben Track in einem anderen Raum spielen und aufnehmen.
5. Ein anderes Album, nach Moeglichkeit eine andere Ausgabe mit aehnlichem Namen, aufnehmen.
6. Dateinamen und ausgefuehrte Schritte notieren. Fuer die Auswertung JSON-Dateien und diese Zuordnung bereitstellen.

Aufnahmen bei Pause oder Fehlern sind als Diagnose moeglich, belegen aber keine laufende Wiedergabe. Leere observations bedeuten: keine Playback-Beobachtung vorhanden. Bei Ausfaellen enthalten die Berichte Fehlerkategorien und Zaehler. Eine gespeicherte JSON-Datei ist deshalb kein Nachweis einer erfolgreichen Sonos-Abfrage.

## Was wird gespeichert?

- HMAC-SHA256-Fingerprints von DIDL item-id, parentID, kompletter TrackURI, Album, Titel, Artists und Player-IDs.
- Zeitstempel in UTC, Status, getrennte Album-Tracknummer und Queue-Position, Position und Dauer, grober Quellentyp.
- Ein Eintrag pro Koordinator mit Fingerprints der Mitglieder. Netzwerkgeraete ohne Wiedergabefunktion werden ausgelassen.
- Fehlerkategorien und Warnungsanzahlen, keine rohen Fehlermeldungen oder DIDL-Dokumente.

Raumnamen, IP-Adressen, Klartexttitel, IDs und Stream-URLs werden nicht in den Bericht geschrieben. Normale CLI-Ausgabe zeigt weiterhin Titel und Raeume wie bisher. Die Berichte sind pseudonymisiert, nicht vollstaendig anonym: Zeitpunkte, Dauer und Zusammenhaenge bleiben sichtbar.

Der zufaellige 32-Byte-Schluessel liegt als .capture.key im Aufnahmeverzeichnis. Er bleibt lokal und wird nicht mit den JSON-Dateien weitergegeben. Die gleichbleibende sessionFingerprint zeigt, welche Berichte vergleichbar sind. Andere Verzeichnisse bekommen andere Schluessel und sind nicht direkt vergleichbar. Die .capture.lock-Datei verhindert parallele Schreibzugriffe; sie darf nach einem Lauf vorhanden bleiben.

Bei fehlendem Schluessel neben vorhandenen Berichten oder ungueltiger Schluessellaenge wird abgebrochen. Keine automatische Schluesselrotation. Fuer eine neue Serie ein neues Verzeichnis waehlen. Aufnahmeverzeichnis und Schluessel werden vom mitgelieferten .gitignore ausgeschlossen (bei anderem Verzeichnis dessen Ausschluss selbst ergaenzen).

## Interpretation und Grenzen

- Gleiche Fingerprints bedeuten gleiche unveraenderte Eingangswerte innerhalb derselben Serie. Es findet keine URI-Normalisierung und keine Deezer-ID-Extraktion statt.
- item-id und parentID bleiben unabhaengige Kandidaten. parentID kann z.B. einen Container statt eines Albums bezeichnen; auch der Wert 0 wird unveraendert als Kandidat behandelt.
- Eine URI kann sich wegen Tokens oder anderer fluechtiger Teile aendern. Daraus folgt noch nicht, dass es ein anderer Track ist.
- Albumtitel ist kein eindeutiger Albumschluessel. Wechselnde Artists koennen zu demselben Album gehoeren.
- Queue-Position wird nie als Kapitel- oder Album-Tracknummer verwendet.
- identityAssessment bleibt unverified-candidates. Auch beobachtete Gleichheit allein beweist noch keine globale Eindeutigkeit.
- Bestehende Status-/Positionsabfragen sind nicht atomar. Warnungen und Status muessen bei der Auswertung beruecksichtigt werden. Der Bericht ist noch kein Tracking-Ereignis.
- Fuer eine spaetere Extraktionsregel kann eine gezielte lokale Analyse der ID-Struktur erforderlich sein. Fingerprints allein zeigen keine internen URI-Teilfelder. Keine Regel aus den bisherigen anonymisierten Fixtures erraten.

## Nachweise am 03.11.2026

- Ausgangsstand: 151 Tests bestanden.
- Mit M1: 164 Tests bestanden; 13 neue Tests fuer Parsing, Gleichheit, Sessionwechsel, Rohdatenfreiheit, Gruppendeduplizierung, UTC, Ausfaelle, Dateipersistenz und Argumentvalidierung.
- Echtes CLI mit --identity-report und sechs Sekunden Discovery ausgefuehrt: Bericht erfolgreich geschrieben, keine Player entdeckt, Exitcode 3. Das ist nur ein Nachweis des Aufnahmewegs, kein LAN-/Deezer-Erfolg.

## Naechster Schritt

Vergleichsaufnahmen im erreichbaren Sonos-LAN auswerten. Erst dann Identitaetsstrategie festlegen und M2 (gemeinsame Sonos-Komponente und Tracking-Zustandsfunktion) beginnen. Die Diagnosefunktion setzt keine neue externe Bibliothek voraus.