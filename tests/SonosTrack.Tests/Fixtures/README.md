# Herkunft der Fixtures

`device.xml` ist synthetisch. Weitere synthetische SOAP-/DIDL-Beispiele werden
in den Tests mit XML-APIs beziehungsweise kurzen XML-Strings aufgebaut.

Die sechs `lan-20260920-player*-*.xml` wurden am 20.09.2026 gegen 22:29 Uhr
(Europe/Berlin) aus echten, rein lesenden `GetTransportInfo`- und
`GetPositionInfo`-Abfragen mit `InstanceID=0` gewonnen. Alle Antworten hatten
HTTP-Status 200; der Parser meldete keine Warnungen.

| Fixture-Praefix | Modell | softwareVersion | Gemeldeter Zustand | Queue-Position |
|---|---|---|---|---|
| lan-20260920-player1 | Sonos Play:3 | 86.10-80260 | PLAYING | 20 |
| lan-20260920-player2 | Sonos Play:1 | 86.10-80260 | STOPPED | 1 |
| lan-20260920-player3 | Sonos Play:1 | 86.10-80260 | PAUSED_PLAYBACK | 718 |

Die Nummern der Player sind rein lokale Fixture-Bezeichner. Es wurden weder
Wiedergabesteuerung noch Gruppenaktionen ausgefuehrt. Die Gruppenzuordnung
wurde nicht geprueft, ein Abgleich mit der Sonos-App fand nicht statt.
Die Antworten belegen die Direktabfrage und Parser-Kompatibilitaet dieser
Modelle/Firmware; sie belegen noch keine korrekte Gruppenwiedergabe.

Anonymisierung vor dem Speichern: Item-/Parent-IDs und sonstige identifizierende
Attribute ersetzt; Titel, Album und Creator durch `Anonymisiert` ersetzt;
URI-Inhalte einschliesslich Pfaden, IDs und Query-Parametern entfernt.
URI-Schema, XML-Namensraeume, Elementstruktur, Leerwerte, `protocolInfo`,
Zustaende, Nummern und Zeiten bleiben erhalten. Die aeussere XML-Formatierung
wurde beim Serialisieren normalisiert. Rohe Antworten wurden nicht gespeichert.

Beobachtungen: In allen drei Antworten fehlt `upnp:originalTrackNumber`;
`Track` ist ausschliesslich die Queue-Position. Artist stammt aus `dc:creator`.
DIDL-Lite ist einmal in `TrackMetaData` escaped. Die Zeiten verwenden einstellige
Stunden (`0:03:09`). Auch `STOPPED` liefert geladene Track-Metadaten.
`x-sonos-http` wird hier nicht als Nachweis eines bestimmten Dienstes gewertet.

## M4-Topologie

`topology-components.xml` ist synthetisch. Sie deckt Stereo mit `ChannelMapSet`,
Surround mit verschachtelten `Satellite`-Elementen und `HTSatChanMapSet`, eine
Bridge sowie nicht mehr vorhandene Geraete ab. Strukturreferenz:
[SoCo zonegroupstate.py](https://github.com/SoCo/SoCo/blob/master/soco/zonegroupstate.py).

`lan-20261008-topology.xml` stammt aus einer echten, rein lesenden
`GetZoneGroupState`-Abfrage am 08.10.2026 (Europe/Berlin). Gespeichert wurde das
innere Topologie-XML nach SOAP-Decodierung und Anonymisierung. Es enthaelt vier
Player in drei Gruppen: eine Zweiergruppe mit Koordinator `RINCON_ANON01` und
Mitglied `RINCON_ANON04` sowie zwei Einzelplayer. Die bestehende reale Gruppe
wurde vom Nutzer bestaetigt. Satelliten, Stereo-Paare und Bridges waren nicht
Teil dieser Aufnahme. Ein Trackwechsel oder Gruppenumbau wurde nicht ausgefuehrt.

Das Skript `tools/CaptureTopology.fsx` ersetzt Geraete- und Gruppen-IDs, Raumnamen
und Locations durch konsistente Aliase und Dokumentationsadressen. Es behaelt
ausschliesslich strukturelle Elemente und die fuer Routing/Rollen benoetigten
Attribute; Firmware-, Boot-, Netzwerk- und sonstige Attribute entfallen.
Vorhandene Kanalzuordnungen werden ebenfalls auf Alias-IDs umgeschrieben.
Rohe Antworten werden nicht gespeichert. Die Aliasnummern sind nicht mit den
M3-Playernummern verknuepft.

## M5-Quellenerkennung

Die echten M3-PositionInfo-Fixtures belegen das Schema `x-sonos-http`. Daraus
wird nur der grobe Typ `Streaming` abgeleitet, kein Anbieter und keine Aussage,
ob es sich um Musik auf Abruf oder einen Radiosender handelt.

`source-reference-cases.xml` ist eine **synthetische Referenzfixture**, keine
weitere LAN-Aufnahme. Die Muster fuer Radio, lokale Bibliothek, Line-in und TV
orientieren sich an der URI-Dokumentation (`play_uri`) und den Zuordnungen
`SOURCES` in [SoCo core.py](https://github.com/SoCo/SoCo/blob/master/soco/core.py),
eingesehen am 12.10.2026. Die Beispieladressen, Pfade und IDs sind erfunden.
Diese Quellentypen sind hier nur durch Referenz- und Regressionstests abgedeckt,
nicht durch eine Abnahme mit entsprechenden Quellen im eigenen LAN.

Bewusst engere Regeln: HTTP(S), Queue-/Gruppen-URIs, unbekannte Schemas sowie
ungueltige/leere Angaben bleiben `Unbekannt`. `x-sonos-http` bleibt auch bei
anbieter- oder radioaehnlichem Payload allgemein `Streaming`. Titel, Album,
URI-Parameter und vermeintliche Service-IDs sind kein Dienstnachweis.
Es gibt derzeit keine Anbieterzuordnung, auch keine feste Deezer-ID.
