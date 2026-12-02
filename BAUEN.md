# trueSIP (früher Leitung) neu bauen

- `app/`: Oberfläche (WPF auf dem in Windows eingebauten .NET Framework 4.8, seit 2.12.2026; vorher .NET 10 mit 87 MB). `app/native/` enthält die fertigen DLLs. Nur Oberfläche geändert: dieser Schritt reicht:
  `dotnet build -c Release` → `app/bin/Release/net48/trueSIP.exe` (ca. 21 MB). Nur die EXE weitergeben; `.exe.config` wird nicht gebraucht.
  Alle DLLs (native und NuGet) liegen gepackt in der EXE (Ziel `EmbedDeps` in `Leitung.csproj`). `Deps.cs` lädt die .NET-DLLs aus dem Speicher und packt die nativen einmal je Version nach `%LOCALAPPDATA%\trueSIP\lib\<Version>` aus. Neue Befehle aus .NET 5+ fehlen; Ersatz in `Compat.cs`.
- `native/`: Telefon-Kern. Braucht VS 2022 Build Tools und PJSIP 2.18, RNNoise v0.2 (mit Modelldatei) in einem Ordner (`LEITUNG_DEPS`), `config_site.h` nach `pjlib/include/pj/`, `rnnoise.CMakeLists.txt` als `nc/CMakeLists.txt`.
- `nsfilter/`: DeepFilterNet v0.5.6 als DLL (Rust 1.80.1). Im DeepFilterNet-Workspace als Mitglied eintragen, hdf5/pyDF/ladspa/demo entfernen, `time` auf 0.3.36 anheben, `libDF/src/tract.rs` durch `nsfilter/libDF-tract.rs` ersetzen (leise Rahmen nicht überspringen).
- `test/`: `filtertest.py`, `e2e.py`, `coretest.py`, `nattest.py`, `gaintest.py`, `swallowtest.py`, `soak.py`; alle nur gegen localhost.

Kein langer Pfad (> 260 Zeichen) für ungepackte Builds: WPF startet dort nicht.
Lizenzen: PJSIP GPLv2, RNNoise BSD, DeepFilterNet MIT/Apache-2.0, NAudio MIT. Vor einer Weitergabe an andere GPL beachten.
