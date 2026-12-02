# trueSIP

Schlankes Windows-Softphone für SIP-Konten. Getestet an einem Telekom-Privatanschluss; die Rufnummernaufbereitung ist auf deutsche Nummern (+49) ausgelegt.

![Vorschau](vorschau.png)

## Was es besonders macht

- **Richtige Rufnummer auch bei umgeleiteten Anrufen:** wertet mehrere SIP-Felder aus (From, P-Asserted-Identity, Diversion) und kann die eigene Firmendurchwahl ausblenden.
- **Geräuschfilter gegen Tastaturklappern:** Kombination aus DeepFilterNet und RNNoise, Stärke einstellbar.
- **Automatische Mikrofonlautstärke**, Anrufjournal, Kontakte, Halten, Wählen per Tastenfeld.
- Läuft auf dem in Windows 10/11 eingebauten .NET Framework 4.8, eine einzelne EXE ohne Installation.

## Andere SIP-Anbieter

Die Einstellungen sind ab Werk für die Telekom vorbelegt: Domain und Registrar `tel.t-online.de`, STUN-Server `stun.t-online.de`. Bei einem anderen Anbieter dessen Werte eintragen. Für STUN den Server des Anbieters nehmen; nennt er keinen, ein öffentlicher STUN-Server. Leer lassen nur, wenn der Anbieter es so vorsieht, sonst fehlt bei Gesprächen womöglich der Ton.

## Bauen

Siehe [BAUEN.md](BAUEN.md). Die fertigen nativen DLLs liegen in `app/native/`, für Änderungen an der Oberfläche reicht `dotnet build -c Release` im Ordner `app`.

## Hinweis

Privates Projekt, ohne Gewähr und ohne Support. Nicht getestet: TLS, SRTP, Standby.

## Lizenz

GPL-2.0, siehe [LICENSE](LICENSE). Verwendete Bausteine: [PJSIP](https://www.pjsip.org/) (GPLv2), [RNNoise](https://github.com/xiph/rnnoise) (BSD), [DeepFilterNet](https://github.com/Rikorose/DeepFilterNet) (MIT/Apache-2.0), [NAudio](https://github.com/naudio/NAudio) (MIT).
