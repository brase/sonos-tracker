# Abnahme

## Automatisierte Prüfung

299 Release-Tests bestanden. Sie prüfen unter anderem Gruppenauflösung,
Deezer-Identität, SQLite-Fortschritt, Kapitelwechsel, Prozesswiederanlauf,
UPnP-Ereignislücken und die dauerhafte Markierung eines verbrauchten
Albumstarts.

```powershell
dotnet test SonosTrack.slnx -c Release
```

## Sonos-LAN

Der Worker wurde unter Windows mit einem realen Sonos-Gruppenkoordinator
und einer Deezer-Warteschlange geprüft.

- Die lesende Prüfung ordnete einen gespeicherten Titel seiner tatsächlichen
  Queue-Position zu.
- Ein manueller Fortsetzen-Aufruf sprang einmal zum gespeicherten Kapitel.
- Beim Wechsel auf ein anderes Deezer-Album sprang der opt-in Worker einmal
  zum zuvor bestätigten Kapitel.
- Nach einem manuellen Rücksprung blieb der gewählte Titel über drei Polls
  ausgewählt und wurde in SQLite gespeichert. Der Sprungzähler blieb bei 1.

Der automatische Start setzt einen bestätigten Albumwechsel voraus. Der
erneute Start eines bereits laufenden Albums und die Bereitstellung auf
anderen Betriebssystemen wurden in dieser LAN-Abnahme nicht geprüft.
